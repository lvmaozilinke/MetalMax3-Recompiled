using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

internal static class DifficultyPreview
{
    private const int Slot = 1, Width = 44, Height = 148, Scale = 4;
    private static readonly string[] names = ["", "", ""];
    private static string? signature;
    private static uint window;
    private static bool single, visible;
    private const int ListFadeFrames = 21, CardSlideFrames = 12;
    private static int framesToWait;

    internal static void Set(uint index, string name, bool list)
    {
        if (!list || index == 0) Array.Fill(names, "");
        names[list ? index : 0] = name;
        single = !list;
        signature = names.Any(x => x.Length > 0) ? $"ng:{single}:" + string.Join('|', names) : null;
    }

    private static void Hide()
    {
        if (visible) BitmapOverlay.Hide(Slot);
        visible = false;
    }

    internal static void Clear()
    {
        Hide();
        window = 0;
        Array.Fill(names, "");
        signature = null;
    }

    internal static void Install()
    {
        // 两套菜单共用原版窗口开关。单槽打开后列表才关闭，按窗口地址区分。
        var display = F.Patches.FUN_0206A638;
        F.Patches.FUN_0206A638 = c =>
        {
            if (!LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                if (c.R1 == 0 && window != 0 && c.R0 == window) Clear();
                else if (c.R1 == 1 && c.R14 is 0x020D9353 or 0x02043245 or 0x020D94D3 or 0x020433E5 or 0x02046625)
                {
                    Hide();
                    window = c.R0;
                    // 先让原版完成开窗和单槽上移动画，再显示文字。
                    framesToWait = single ? CardSlideFrames : ListFadeFrames;
                }
            }
            display(c);
        };
        NTRModern.Video.VBlank += DrawFrame;
    }

    internal static OverlayRect CardArea(OverlayRect screen)
    {
        if (!screen.IsValid) return default;
        // 宽屏扩展仅增加两侧背景。原版菜单仍按 256×192 居中。
        uint width = screen.X1 - screen.X0;
        uint content = Math.Min(width, ((screen.Y1 - screen.Y0) * 4 + 1) / 3);
        uint left = screen.X0 + (width - content) / 2;
        return new(left, screen.Y0, left + content, screen.Y1);
    }

    private static void DrawFrame()
    {
        if (window == 0) return;
        if (framesToWait > 0) { framesToWait--; return; }
        var r = CardArea(OverlayViewport.MainScreen);
        if (signature == null || !r.IsValid || WanMultiplayer.IsActive) { Hide(); return; }
        // 单槽卡片从选中的行平移到 y=10。只绘制一行，避免透明区越过上屏。
        uint offset = single ? NTRModern.ARM9.Memory.Peek<uint>(window + 0x1C) : 0;
        uint height = single ? 20u : Height;
        if (offset > 192 - height - 4) { Hide(); return; }
        uint X(uint x) => r.X0 + (r.X1 - r.X0) * x / 256;
        uint Y(uint y) => r.Y0 + (r.Y1 - r.Y0) * (y + offset) / 192;
        BitmapOverlay.Show(Slot, signature, new(X(156), Y(4), X(156 + Width), Y(4 + height)),
            Width * Scale, (int)height * Scale, Draw);
        visible = true;
    }

    private static byte[] Draw()
    {
        using var bitmap = new Bitmap(Width * Scale, (single ? 20 : Height) * Scale, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        using (var font = new Font("Microsoft YaHei", 11 * Scale, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i].Length == 0) continue;
                var box = new RectangleF(Scale, (2 + 64 * i) * Scale, bitmap.Width - Scale, 18 * Scale);
                g.DrawString(names[i], font, Brushes.Black, box, format);
                box.Offset(-Scale, -Scale);
                g.DrawString(names[i], font, Brushes.White, box, format);
            }
        }
        // 仅黑白像素，BGRA 与 RGBA 相同。
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        var bytes = new byte[data.Stride * bitmap.Height];
        Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
        bitmap.UnlockBits(data);
        return bytes;
    }
}
