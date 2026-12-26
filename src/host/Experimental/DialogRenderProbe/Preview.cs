#if DEBUG
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using NDSRenderer;
using NTRModern;

namespace MetalMax3.Experimental.DialogRenderProbe;

internal static partial class BgCapture
{
    private static readonly bool Preview = OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("MM3_DIALOG_PREVIEW") == "1";
    private static readonly Dictionary<Point, string> pending = new();
    private static Dictionary<Point, string> submitted = new();
    internal static void ClearLabels() => pending.Clear();
    internal static void RecordLabel(int x, int y, string label)
    {
        if (Active && Preview && x is >= 0 and < 256 && y is >= 0 and < 48)
            pending[new Point(x, y)] = label;
    }

    // 实验只支持已验证的静止布局。拒绝跨扫描线换页、卷轴和其他图块排列。
    private static bool Supported(VideoFrame v)
    {
        if (result != -1 || target != 0x06001600 || VideoFrame.WordsPerLine != 70 ||
            (int)typeof(VideoFrame).GetProperty("LayoutCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(v)! != 1)
            return false;
        for (int y = 0; y < 192; y++)
        {
            var r = v.Lines.AsSpan(y * 70, 70);
            if (r[0] != 0x12F08 || r[3] != 0x02000101 || r[6] != 0 ||
                r[16] != 255 || r[17] != 0x90BF || r[18] != 0x2B002F ||
                r[66] != 0x93848B83 || r[67] != 0x82898183 || (r[68] & 255) != 0x82) return false;
        }
        if (!v.VRAM.Slice(0x91600, Length).SequenceEqual(Sent)) return false;
        for (int tile = 0; tile < 192; tile++)
            if ((BitConverter.ToUInt16(v.VRAM.Slice(0x90C80 + tile*2, 2)) & 4095) != 0x2F0 + tile) return false;
        return true;
    }

    private static void CompareRendering(VideoFrame video, long n)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1) || !Supported(video))
        {
            GameLogger.Info("DRAW-PROBE", $"preview skip f={n} diff={result}");
            return;
        }
        // 只改交给独立 Vulkan 渲染器的副本，不改 VideoFrame 或模拟器 VRAM。
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var copy = (VideoFrame)typeof(object).GetMethod("MemberwiseClone", flags)!.Invoke(video, null)!;
        var prop = typeof(VideoFrame).GetProperty("Copies", flags)!;
        byte[] bytes = (byte[])((byte[])prop.GetValue(video)!).Clone();
        prop.SetValue(copy, bytes);
        var selected = new HashSet<Point>();
        for (int y = 0; y < 47; y++)
        for (int x = 0; x < 255; x++)
        {
            if ((video.Lines[(144+y)*70+32] & 1) == 0) continue;
            int i = 0x4800 + (y/8*32+x/8)*32 + y%8*4 + x%8/2;
            int bits = 15 << (4*(x&1));
            if ((Sent[i] & bits) == 0 || (SentMask[i] & bits) == 0 || (SentBase[i] & bits) != 0) continue;
            selected.Add(new Point(x,y));
            bytes[0x91600+i] &= (byte)~bits;
        }
        if (selected.Count == 0) return;
        // FrameRenderer 构造会同步全局 GX 录制开关，不能让诊断渲染改变后续模拟帧。
        var recording = typeof(VideoFrame).Assembly.GetType("NTRModern.GeometryEngine", true)!
            .GetField("GxRecordingEnabled", BindingFlags.Static | BindingFlags.Public)!;
        var previous = recording.GetValue(null);
        FrameRenderer CreateRenderer()
        {
            try { return new FrameRenderer(); }
            finally { recording.SetValue(null, previous); }
        }
        using var renderer = CreateRenderer();
        const int scale = 3;
        const int width = 256*scale, height = 384*scale;
        Screenshot Render(VideoFrame frame)
        {
            renderer.Submit(frame, ScreenSizing.Even, new FrameMargins());
            renderer.Render(width,height);
            return renderer.TakeScreenshot() ?? throw new InvalidOperationException("No screenshot");
        }
        var original = Render(video);
        var clean = Render(copy);
        if (original.Width != width || original.Height != height) throw new InvalidOperationException($"size {original.Width}x{original.Height}");
        int top = (video.Lines[^1] & 0x8000) != 0 ? 144 : 336;
        var changed = new HashSet<Point>();
        int outside = 0;
        byte[] marked = (byte[])original.Pixels.Clone();
        for (int i = 0; i < marked.Length; i += 4)
        {
            if (original.Pixels.AsSpan(i,3).SequenceEqual(clean.Pixels.AsSpan(i,3))) continue;
            Point pos = new(i/4%width/scale, i/4/width/scale-top);
            if (!selected.Contains(pos)) outside++;
            changed.Add(pos);
            marked[i] = marked[i+2] = 255;
            marked[i+1] = 0;
        }
        GameLogger.Info("DRAW-PROBE", $"preview f={n} target={selected.Count} changed={changed.Count} outside={outside} labels={submitted.Count} top={top}");
        string dir = Path.Combine(AppContext.BaseDirectory,"bg-probe", Environment.ProcessId.ToString());
        string path = Path.Combine(dir, $"{n:D5}-");
        Bitmap Surface(byte[] pixels)
        {
            var bitmap = new Bitmap(width,height,PixelFormat.Format32bppArgb);
            var lockData = bitmap.LockBits(new Rectangle(0,0,width,height),ImageLockMode.WriteOnly,bitmap.PixelFormat);
            var bgra = (byte[])pixels.Clone();
            for (int i=0; i<bgra.Length; i+=4)
            {
                (bgra[i],bgra[i+2]) = (bgra[i+2],bgra[i]);
                bgra[i+3] = 255;
            }
            Marshal.Copy(bgra,0,lockData.Scan0,bgra.Length);
            bitmap.UnlockBits(lockData);
            return bitmap;
        }
        using var source = Surface(original.Pixels);
        using var highlight = Surface(marked);
        using var blank = Surface(clean.Pixels);
        source.Save(path+"original.png");
        highlight.Save(path+"marked.png");
        blank.Save(path+"hidden.png");
        if (outside != 0 || !changed.SetEquals(selected)) return;
        using var hd = (Bitmap)blank.Clone();
        using (var g = Graphics.FromImage(hd))
        using (var font = new Font("Microsoft YaHei", 11.5f*scale, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var uncovered = new HashSet<Point>(selected);
            int fallback = 0;
            foreach (var (p,text) in submitted)
            {
                Rectangle cell = new(p.X,p.Y,13,13);
                if (!uncovered.Any(a => cell.Contains(a))) continue;
                uncovered.RemoveWhere(a => cell.Contains(a));
                Rectangle box = new(p.X*scale,(p.Y+top)*scale,13*scale,13*scale);
                g.SetClip(box);
                if (text is "?" or "□" || text.Length != 1 || font.FontFamily.Name is not ("Microsoft YaHei" or "微软雅黑"))
                {
                    g.DrawImageUnscaled(source,0,0);
                    fallback++;
                    continue;
                }
                g.DrawString(text,font,Brushes.Black,box.X+2,box.Y-4,StringFormat.GenericTypographic);
                g.DrawString(text,font,Brushes.White,box.X,box.Y-6,StringFormat.GenericTypographic);
            }
            GameLogger.Info("DRAW-PROBE", $"hd f={n} uncovered={uncovered.Count} fallback={fallback} font={font.FontFamily.Name}");
            if (uncovered.Count != 0) return;
        }
        hd.Save(path+"hd.png");
    }
}
#endif
