using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using MetalMax3.Ui;
using NDSRenderer;

namespace MetalMax3;

/// <summary>
/// 交互式「自定义上下屏布局」编辑器（PC 端当前实现；坐标与拖拽状态机完全基于 0..1 归一化坐标，
/// 后续可直接复用于 Android 触控端）。
/// - 顶部工具栏（BitmapOverlay slot 1）：提供可点击的「重置」「取消」「保存」按钮。
/// - 线框与手柄层（BitmapOverlay slot 2）：实时显示上屏（蓝）与下屏（黄）边框、标签与四角缩放手柄。
/// - 交互：左键拖动屏内移动；左键拖动四角手柄（或右键拖动屏内）缩放；按住 Shift 解锁自由比例。
/// </summary>
internal static unsafe class CustomScreenLayoutEditor
{
    private const int ToolbarSlot = 1;
    private const int GuideSlot = 2;

    private const int ToolbarW = 760;
    private const int ToolbarH = 52;
    private const int HandleHitPx = 14;

    private enum DragTarget { None = 0, Top = 1, Bottom = 2 }
    private enum DragMode { None = 0, Move = 1, ResizeTL = 2, ResizeTR = 3, ResizeBL = 4, ResizeBR = 5 }

    private static bool s_active;
    private static OverlayLayout s_layout = CustomScreenLayoutStore.Default;
    private static OverlayLayout s_backupLayout = CustomScreenLayoutStore.Default;
    private static bool s_dirty = true;
    private static bool s_shiftDown;
    private static int s_renderSeq;
    private static int s_marginWidth;
    private static int s_lastWinW = 1280;
    private static int s_lastWinH = 720;

    private static DragTarget s_dragTarget;
    private static DragMode s_dragMode;
    private static float s_dragStartNx;
    private static float s_dragStartNy;
    private static OverlayLayout s_dragStartLayout;
    private static float s_dragStartAspect = 4f / 3f;

    private static OverlayRect s_toolbarRect;
    private static Rectangle s_btnReset;
    private static Rectangle s_btnCancel;
    private static Rectangle s_btnSave;

    private static Action<OverlayLayout>? s_onSave;
    private static Action? s_onChanged;
    private static Action? s_onClose;

    internal static bool IsActive => s_active;
    internal static OverlayLayout CurrentLayout => s_layout;

    internal static void Begin(OverlayLayout initial, int marginWidth, int winW, int winH, Action<OverlayLayout> onSave, Action onChanged, Action onClose)
    {
        s_marginWidth = Math.Max(0, marginWidth);
        if (winW > 0) s_lastWinW = winW;
        if (winH > 0) s_lastWinH = winH;
        s_layout = CustomScreenLayoutStore.Normalize(initial);
        s_backupLayout = s_layout;
        s_onSave = onSave;
        s_onChanged = onChanged;
        s_onClose = onClose;
        s_active = true;
        s_dragTarget = DragTarget.None;
        s_dragMode = DragMode.None;
        s_dirty = true;
        s_onChanged?.Invoke();
    }

    internal static void Cancel()
    {
        if (!s_active) return;
        s_layout = s_backupLayout;
        s_active = false;
        s_dragTarget = DragTarget.None;
        s_dragMode = DragMode.None;
        BitmapOverlay.Hide(ToolbarSlot);
        BitmapOverlay.Hide(GuideSlot);
        s_onChanged?.Invoke();
        s_onClose?.Invoke();
    }

    internal static void Commit()
    {
        if (!s_active) return;
        var saved = CustomScreenLayoutStore.Normalize(s_layout);
        s_active = false;
        s_dragTarget = DragTarget.None;
        s_dragMode = DragMode.None;
        BitmapOverlay.Hide(ToolbarSlot);
        BitmapOverlay.Hide(GuideSlot);
        s_onSave?.Invoke(saved);
        s_onChanged?.Invoke();
        s_onClose?.Invoke();
    }

    private static void ResetToDefault()
    {
        s_layout = CustomScreenLayoutStore.MakeDefault(s_lastWinW, s_lastWinH, s_marginWidth);
        s_dirty = true;
        s_onChanged?.Invoke();
    }

    internal static void RenderOverlay(int winW, int winH)
    {
        if (!s_active || winW <= 0 || winH <= 0) return;
        s_lastWinW = winW;
        s_lastWinH = winH;

        // 计算顶部工具栏在窗口像素坐标中的矩形（居中靠顶）
        int tbW = Math.Min(ToolbarW, Math.Max(320, winW - 24));
        int tbH = ToolbarH;
        int tbX = (winW - tbW) / 2;
        int tbY = 12;
        s_toolbarRect = new OverlayRect((uint)tbX, (uint)tbY, (uint)(tbX + tbW), (uint)(tbY + tbH));

        // 按钮区域（相对于工具栏位图）
        int btnW = 76;
        int btnH = 32;
        int btnY = (tbH - btnH) / 2;
        int gap = 8;
        int rightX = tbW - 12;
        s_btnSave = new Rectangle(rightX - btnW, btnY, btnW, btnH);
        s_btnCancel = new Rectangle(s_btnSave.Left - gap - btnW, btnY, btnW, btnH);
        s_btnReset = new Rectangle(s_btnCancel.Left - gap - btnW, btnY, btnW, btnH);

        if (!s_dirty) return;
        s_dirty = false;
        s_renderSeq++;

        // 1. 顶部工具栏（slot 1）
        byte[] tbRgba = RenderToolbarRgba(tbW, tbH);
        BitmapOverlay.ShowRgba(ToolbarSlot, $"csl-tb-{tbW}x{tbH}", tbRgba, s_toolbarRect, tbW, tbH);

        // 2. 全屏线框与手柄（slot 2）
        // 使用窗口尺寸（上限 1920x1080 保证性能与内存）
        int gw = Math.Clamp(winW, 256, 1920);
        int gh = Math.Clamp(winH, 192, 1080);
        byte[] gRgba = RenderGuidesRgba(gw, gh);
        BitmapOverlay.ShowRgba(GuideSlot, $"csl-g-{s_renderSeq}", gRgba, new OverlayRect(0, 0, (uint)winW, (uint)winH), gw, gh);
    }

    internal static bool TryHandleEvent(uint type, byte* ev, int winW, int winH, int logicalW, int logicalH)
    {
        if (!s_active) return false;
        if (winW <= 0 || winH <= 0 || logicalW <= 0 || logicalH <= 0) return true;

        const uint SDL_EVENT_KEY_DOWN = 0x300;
        const uint SDL_EVENT_KEY_UP = 0x301;
        const uint SDL_EVENT_MOUSE_MOTION = 0x400;
        const uint SDL_EVENT_MOUSE_BUTTON_DOWN = 0x401;
        const uint SDL_EVENT_MOUSE_BUTTON_UP = 0x402;
        const int KeyScancodeOff = 24;
        const int KeyModOff = 32;
        const int KeyRepeatOff = 37;
        const int MouseBtnOff = 24;
        const int MouseXOff = 28;
        const int MouseYOff = 32;
        const int ScancodeEscape = 41;
        const int ScancodeReturn = 40;
        const int ScancodeKpEnter = 88;
        const ushort KmodShift = 0x0003;

        if (type == SDL_EVENT_KEY_DOWN || type == SDL_EVENT_KEY_UP)
        {
            s_shiftDown = (*(ushort*)(ev + KeyModOff) & KmodShift) != 0;
            if (type == SDL_EVENT_KEY_UP) return true;
            int sc = *(int*)(ev + KeyScancodeOff);
            bool repeat = ev[KeyRepeatOff] != 0;
            if (!repeat && sc == ScancodeEscape)
            {
                Cancel();
                return true;
            }
            if (!repeat && (sc == ScancodeReturn || sc == ScancodeKpEnter))
            {
                Commit();
                return true;
            }
            return true;
        }

        if (type == SDL_EVENT_MOUSE_BUTTON_DOWN)
        {
            byte button = ev[MouseBtnOff];
            float px = *(float*)(ev + MouseXOff) * winW / logicalW;
            float py = *(float*)(ev + MouseYOff) * winH / logicalH;

            // 先命中顶部工具栏按钮
            if (button == 1 && px >= s_toolbarRect.X0 && px < s_toolbarRect.X1 && py >= s_toolbarRect.Y0 && py < s_toolbarRect.Y1)
            {
                int lx = (int)(px - s_toolbarRect.X0);
                int ly = (int)(py - s_toolbarRect.Y0);
                if (s_btnSave.Contains(lx, ly)) { Commit(); return true; }
                if (s_btnCancel.Contains(lx, ly)) { Cancel(); return true; }
                if (s_btnReset.Contains(lx, ly)) { ResetToDefault(); return true; }
                return true;
            }

            // 命中上下屏边框手柄或内部（下屏绘制在上层，优先检测）
            float nx = Math.Clamp(px / winW, 0f, 1f);
            float ny = Math.Clamp(py / winH, 0f, 1f);
            bool rightBtn = button == 3;
            float topAspect = (256f + 2f * s_marginWidth) / 192f;
            float botAspect = 256f / 192f;
            if (HitTest(px, py, winW, winH, s_layout.X, s_layout.Y, s_layout.Width, s_layout.Height, rightBtn, out DragMode bMode))
            {
                StartDrag(DragTarget.Bottom, bMode, nx, ny, botAspect);
                return true;
            }
            if (HitTest(px, py, winW, winH, s_layout.TopX, s_layout.TopY, s_layout.TopWidth, s_layout.TopHeight, rightBtn, out DragMode tMode))
            {
                StartDrag(DragTarget.Top, tMode, nx, ny, topAspect);
                return true;
            }
            return true;
        }

        if (type == SDL_EVENT_MOUSE_MOTION)
        {
            if (s_dragTarget == DragTarget.None || s_dragMode == DragMode.None)
                return true;

            float px = *(float*)(ev + MouseXOff) * winW / logicalW;
            float py = *(float*)(ev + MouseYOff) * winH / logicalH;
            float nx = Math.Clamp(px / winW, 0f, 1f);
            float ny = Math.Clamp(py / winH, 0f, 1f);
            float dx = nx - s_dragStartNx;
            float dy = ny - s_dragStartNy;
            bool lockAspect = !s_shiftDown;

            bool isTop = s_dragTarget == DragTarget.Top;
            float ox = isTop ? s_dragStartLayout.TopX : s_dragStartLayout.X;
            float oy = isTop ? s_dragStartLayout.TopY : s_dragStartLayout.Y;
            float ow = isTop ? s_dragStartLayout.TopWidth : s_dragStartLayout.Width;
            float oh = isTop ? s_dragStartLayout.TopHeight : s_dragStartLayout.Height;

            float x = ox, y = oy, w = ow, h = oh;
            static (float W, float H) ClampLocked(float rw, float rh, float maxW, float maxH, float aspect, int winW_, int winH_)
            {
                float minW = CustomScreenLayoutStore.MinSize;
                float minH = CustomScreenLayoutStore.MinSize;
                // 按像素宽高比同时约束宽和高，贴边时绝不压缩变形
                float w = Math.Max(rw, minW);
                float h = (w * winW_ / aspect) / winH_;
                if (h < minH) { h = minH; w = (h * aspect * winH_) / winW_; }
                if (w > maxW) { w = maxW; h = (w * winW_ / aspect) / winH_; }
                if (h > maxH) { h = maxH; w = (h * aspect * winH_) / winW_; }
                return (Math.Clamp(w, minW, maxW), Math.Clamp(h, minH, maxH));
            }
            switch (s_dragMode)
            {
                case DragMode.Move:
                    x = Math.Clamp(ox + dx, 0f, Math.Max(0f, 1f - ow));
                    y = Math.Clamp(oy + dy, 0f, Math.Max(0f, 1f - oh));
                    break;
                case DragMode.ResizeBR:
                    if (lockAspect) (w, h) = ClampLocked(ow + dx, oh + dy, 1f - ox, 1f - oy, s_dragStartAspect, winW, winH);
                    else { w = Math.Clamp(ow + dx, CustomScreenLayoutStore.MinSize, 1f - ox); h = Math.Clamp(oh + dy, CustomScreenLayoutStore.MinSize, 1f - oy); }
                    break;
                case DragMode.ResizeTL:
                    if (lockAspect) (w, h) = ClampLocked(ow - dx, oh - dy, ox + ow, oy + oh, s_dragStartAspect, winW, winH);
                    else { w = Math.Clamp(ow - dx, CustomScreenLayoutStore.MinSize, ox + ow); h = Math.Clamp(oh - dy, CustomScreenLayoutStore.MinSize, oy + oh); }
                    x = ox + ow - w;
                    y = oy + oh - h;
                    break;
                case DragMode.ResizeTR:
                    if (lockAspect) (w, h) = ClampLocked(ow + dx, oh - dy, 1f - ox, oy + oh, s_dragStartAspect, winW, winH);
                    else { w = Math.Clamp(ow + dx, CustomScreenLayoutStore.MinSize, 1f - ox); h = Math.Clamp(oh - dy, CustomScreenLayoutStore.MinSize, oy + oh); }
                    y = oy + oh - h;
                    break;
                case DragMode.ResizeBL:
                    if (lockAspect) (w, h) = ClampLocked(ow - dx, oh + dy, ox + ow, 1f - oy, s_dragStartAspect, winW, winH);
                    else { w = Math.Clamp(ow - dx, CustomScreenLayoutStore.MinSize, ox + ow); h = Math.Clamp(oh + dy, CustomScreenLayoutStore.MinSize, 1f - oy); }
                    x = ox + ow - w;
                    break;
            }

            var updated = isTop
                ? s_dragStartLayout with { TopX = x, TopY = y, TopWidth = w, TopHeight = h }
                : s_dragStartLayout with { X = x, Y = y, Width = w, Height = h };
            s_layout = CustomScreenLayoutStore.Normalize(updated);
            s_dirty = true;
            s_onChanged?.Invoke();
            return true;
        }

        if (type == SDL_EVENT_MOUSE_BUTTON_UP)
        {
            s_dragTarget = DragTarget.None;
            s_dragMode = DragMode.None;
            s_dirty = true;
            return true;
        }

        return false;
    }

    private static void StartDrag(DragTarget target, DragMode mode, float nx, float ny, float aspect)
    {
        s_dragTarget = target;
        s_dragMode = mode;
        s_dragStartNx = nx;
        s_dragStartNy = ny;
        s_dragStartLayout = s_layout;
        s_dragStartAspect = Math.Clamp(aspect, 0.3f, 4.0f);
        s_dirty = true;
    }

    private static bool HitTest(float px, float py, int winW, int winH, float nx, float ny, float nw, float nh, bool rightBtn, out DragMode mode)
    {
        float x0 = nx * winW;
        float y0 = ny * winH;
        float x1 = x0 + nw * winW;
        float y1 = y0 + nh * winH;

        if (!rightBtn)
        {
            if (MathF.Abs(px - x0) <= HandleHitPx && MathF.Abs(py - y0) <= HandleHitPx) { mode = DragMode.ResizeTL; return true; }
            if (MathF.Abs(px - x1) <= HandleHitPx && MathF.Abs(py - y0) <= HandleHitPx) { mode = DragMode.ResizeTR; return true; }
            if (MathF.Abs(px - x0) <= HandleHitPx && MathF.Abs(py - y1) <= HandleHitPx) { mode = DragMode.ResizeBL; return true; }
            if (MathF.Abs(px - x1) <= HandleHitPx && MathF.Abs(py - y1) <= HandleHitPx) { mode = DragMode.ResizeBR; return true; }
        }
        if (px >= x0 && px <= x1 && py >= y0 && py <= y1)
        {
            mode = rightBtn ? DragMode.ResizeBR : DragMode.Move;
            return true;
        }
        mode = DragMode.None;
        return false;
    }

    private static byte[] RenderToolbarRgba(int w, int h)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);

            using var bg = new SolidBrush(Color.FromArgb(228, 18, 24, 28));
            using var border = new Pen(Color.FromArgb(220, 72, 160, 210), 2f);
            using var path = RoundRect(new Rectangle(1, 1, w - 2, h - 2), 10);
            g.FillPath(bg, path);
            g.DrawPath(border, path);

            using var titleFont = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.FromArgb(240, 232, 244, 248));
            using var sf = new StringFormat { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Near };
            g.DrawString("自定义上下屏 · 拖动移动 / 拖四角缩放（Shift 自由比例）", titleFont, textBrush, new RectangleF(16, 0, s_btnReset.Left - 24, h), sf);

            DrawButton(g, s_btnReset, "重置", Color.FromArgb(230, 58, 70, 82), Color.FromArgb(240, 230, 238, 242));
            DrawButton(g, s_btnCancel, "取消", Color.FromArgb(230, 128, 48, 48), Color.FromArgb(250, 255, 238, 238));
            DrawButton(g, s_btnSave, "保存", Color.FromArgb(240, 34, 138, 86), Color.FromArgb(255, 240, 255, 246));
        }
        return BitmapToRgba(bmp);
    }

    private static void DrawButton(Graphics g, Rectangle r, string text, Color fill, Color fg)
    {
        using var b = new SolidBrush(fill);
        using var p = new Pen(Color.FromArgb(140, 255, 255, 255), 1f);
        using var path = RoundRect(r, 6);
        g.FillPath(b, path);
        g.DrawPath(p, path);
        using var f = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var tb = new SolidBrush(fg);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(text, f, tb, r, sf);
    }

    private static byte[] RenderGuidesRgba(int w, int h)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            DrawScreenBox(g, w, h, s_layout.TopX, s_layout.TopY, s_layout.TopWidth, s_layout.TopHeight,
                "上屏 TOP", Color.FromArgb(230, 56, 189, 248), s_dragTarget == DragTarget.Top);
            DrawScreenBox(g, w, h, s_layout.X, s_layout.Y, s_layout.Width, s_layout.Height,
                "下屏 BOTTOM", Color.FromArgb(235, 251, 191, 36), s_dragTarget == DragTarget.Bottom);
        }
        return BitmapToRgba(bmp);
    }

    private static void DrawScreenBox(Graphics g, int w, int h, float nx, float ny, float nw, float nh, string label, Color color, bool active)
    {
        int x = (int)MathF.Round(nx * w);
        int y = (int)MathF.Round(ny * h);
        int rw = Math.Max(8, (int)MathF.Round(nw * w));
        int rh = Math.Max(8, (int)MathF.Round(nh * h));
        var rect = new Rectangle(x, y, rw - 1, rh - 1);

        using var tint = new SolidBrush(Color.FromArgb(active ? 32 : 14, color.R, color.G, color.B));
        g.FillRectangle(tint, rect);

        using var pen = new Pen(color, active ? 3f : 2f);
        g.DrawRectangle(pen, rect);

        // 四角缩放手柄
        int hs = 10;
        using var hFill = new SolidBrush(color);
        g.FillRectangle(hFill, x, y, hs, hs);
        g.FillRectangle(hFill, x + rw - hs, y, hs, hs);
        g.FillRectangle(hFill, x, y + rh - hs, hs, hs);
        g.FillRectangle(hFill, x + rw - hs, y + rh - hs, hs, hs);

        // 左上角标签条
        using var font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        var sz = g.MeasureString(label, font);
        var tag = new RectangleF(x + 14, y + 6, sz.Width + 12, sz.Height + 4);
        using var tagBg = new SolidBrush(Color.FromArgb(200, 14, 18, 22));
        using var tagFg = new SolidBrush(color);
        g.FillRectangle(tagBg, tag);
        g.DrawString(label, font, tagFg, tag.X + 6, tag.Y + 2);
    }

    private static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private static byte[] BitmapToRgba(Bitmap bmp)
    {
        int w = bmp.Width, h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] rgba = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                IntPtr row = data.Scan0 + y * data.Stride;
                int dst = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int argb = Marshal.ReadInt32(row, x * 4);
                    rgba[dst + x * 4 + 0] = (byte)((argb >> 16) & 0xFF); // R
                    rgba[dst + x * 4 + 1] = (byte)((argb >> 8) & 0xFF);  // G
                    rgba[dst + x * 4 + 2] = (byte)(argb & 0xFF);         // B
                    rgba[dst + x * 4 + 3] = (byte)((argb >> 24) & 0xFF); // A
                }
            }
            return rgba;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
