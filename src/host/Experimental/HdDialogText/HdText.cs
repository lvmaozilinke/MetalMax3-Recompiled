using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using NTRModern;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental.HdDialogText;

/// <summary>只读跟随当前中文版的 BG2 正文。字形和掩码作为同一帧的数据提交。</summary>
internal static class HdText
{
    private const int Cell = 13, Scale = 3, Side = Cell * Scale, Width = 256 * Scale;
    private const uint Canvas = 0x02195A60, Buffer = 0x0219A840;
    private static readonly Dictionary<Point, Glyph> glyphs = new();
    private static volatile Dictionary<Point, Glyph> submitted = new();
    private static readonly bool Trace = Environment.GetEnvironmentVariable("MM3_HD_TEXT_TRACE") == "1";
    private static long frameNumber;
    private static bool dirty;
    private static readonly Dictionary<ushort, byte[]> atlas = new();
    private static readonly byte[] plane = new byte[Width * 48 * Scale];
    private static bool installed, enabled, announced;
    [ThreadStatic] private static ushort? wrapper;
    private static Point? shadow;
    private sealed record Glyph(byte[] Original, byte[] Ink, bool[]? Cut = null);

    private static string family = "Microsoft YaHei";
    private static float size = 11.5f;
    private static bool relocated;

    internal static void Install(int fontIndex, int sizeIndex, DialogSkin skin)
    {
        relocated = skin.Left != 4 || skin.Top != 137;
        family = fontIndex switch { 1 => "SimSun", 2 => "SimHei", 3 => "KaiTi", _ => "Microsoft YaHei" };
        size = sizeIndex switch { 1 => 10, 2 => 11, 3 => 12, 4 => 13, _ => 11.5f };
        family = skin.Font ?? family;
        size = skin.Size ?? size;
        if (OperatingSystem.IsWindowsVersionAtLeast(6,1))
        {
            try
            {
                using var probe = new Font(family, size, FontStyle.Bold, GraphicsUnit.Pixel);
                var name = probe.FontFamily.GetName(1033);
                family = new[] { name, probe.Name, probe.FontFamily.GetName(2052) }.Contains(family,StringComparer.OrdinalIgnoreCase)
                    ? name : "Microsoft YaHei";
            }
            catch (ArgumentException) { family = "Microsoft YaHei"; }
            GameLogger.Info("HD-TEXT", $"font={family} size={size}");
        }
        atlas.Clear();
        glyphs.Clear();
        submitted = new();
        dirty = false;
        frameNumber = 0;
        shadow = null;
        if (installed || !OperatingSystem.IsWindowsVersionAtLeast(6,1)) return;
        installed = enabled = true;
        GameLogger.Info("HD-TEXT", "已启用 BG2 正文渲染");
        var outer = F.Patches.FUN_0205BAA8;
        F.Patches.FUN_0205BAA8 = c =>
        {
            var old = wrapper;
            wrapper = Ready() ? (ushort)c.R2 : null;
            try { outer(c); } finally { wrapper = old; }
        };
        var draw = F.Patches.FUN_0201BAF4;
        F.Patches.FUN_0201BAF4 = c =>
        {
            Point? position = null;
            ushort? code = null;
            if (enabled && c.R0 == Canvas && Ready())
            {
                try { (position,code) = StartGlyph(c); }
                catch (Exception e) { Disable(e); }
            }
            draw(c);
            if (position is Point p && code is ushort id && Ready())
            {
                try { FinishGlyph(p,id); }
                catch (Exception e) { Disable(e); }
            }
        };
        WatchClear(ref F.Patches.FUN_0201BD5C, Canvas);
        WatchClear(ref F.Patches.FUN_020251DC, Canvas-4);
        WatchClear(ref F.Patches.FUN_0201BDF0, Canvas, true);
        var dma = F.Patches.FUN_02004DA4;
        F.Patches.FUN_02004DA4 = c =>
        {
            bool publish = enabled && dirty && Ready() && c.R1 == 0x02196040 && c.R2 == 0x06001600 && c.R3 == 0x6000;
            dma(c);
            if (!publish || !Ready()) return;
            // 传输结束才发布新页，渲染线程持有的旧页和字形不再原地修改。
            submitted = new(glyphs);
            dirty = false;
        };
    }

    private static bool Ready() => !Recomp.IsUnwinding && !Recomp.HasPendingResume;
    private static void WatchClear(ref RecompFunc hook, uint address, bool rectangle = false)
    {
        var original = hook;
        hook = c =>
        {
            if (enabled && c.R0 == address && Ready())
            {
                shadow = null;
                dirty = true;
                try
                {
                    if (!rectangle)
                    {
                        if (Trace) GameLogger.Info("HD-PAGE", $"f={frameNumber} clear lr={c.R14:X8} before={glyphs.Count}");
                        glyphs.Clear();
                    }
                    else
                    {
                        var area = new Rectangle((int)c.R2,(int)c.R3,(int)Memory.Peek<uint>(c.R13),(int)Memory.Peek<uint>(c.R13+4));
                        // 0202549E 在 RAM 行搬移完成后调用画布的底部填充，此时再移动字格。
                        bool moved = c.R14 == 0x020254A1 && area.X == 0 && area.Width == 256 &&
                            area.Height is > 0 and <= 48 && area.Bottom == 48;
                        int before = glyphs.Count;
                        if (moved) MoveRows(area.Height);
                        else ClearArea(area);
                        if (Trace) GameLogger.Info("HD-PAGE", $"f={frameNumber} rect={area} move={moved} before={before} after={glyphs.Count}");
                    }
                }
                catch (Exception e) { Disable(e); }
            }
            original(c);
        };
    }

    private static void MoveRows(int height)
    {
        var old = glyphs.ToArray();
        glyphs.Clear();
        foreach (var (p,g) in old)
            if (p.Y + Cell > height) glyphs[new Point(p.X,p.Y-height)] = g;
    }

    private static void ClearArea(Rectangle area)
    {
        foreach (var (p,g) in glyphs.ToArray())
        {
            var cell = new Rectangle(p.X,p.Y,Cell,Cell);
            if (!area.IntersectsWith(cell)) continue;
            if (area.Contains(cell)) { glyphs.Remove(p); continue; }
            var cut = g.Cut?.ToArray() ?? new bool[Cell*Cell];
            bool remains = false;
            for (int i=0; i<cut.Length; i++)
            {
                cut[i] |= area.Contains(p.X+i%Cell,p.Y+i/Cell);
                remains |= !cut[i] && g.Original[i] != 0;
            }
            if (remains) glyphs[p] = g with { Cut = cut };
            else glyphs.Remove(p);
        }
    }
    private static void Disable(Exception error)
    {
        enabled = false;
        glyphs.Clear();
        GameLogger.Info("HD-TEXT", $"恢复原画 {error.Message}");
    }

    // 每个 8×8 图块 32 字节，两个像素共用一个字节。
    private static int Offset(int x, int y) => ((y / 8 * 32 + x / 8) * 32) + y % 8 * 4 + x % 8 / 2;
    private static byte Pixel(ReadOnlySpan<byte> data, int x, int y) =>
        (byte)((data[Offset(x,y)] >> (4 * (x & 1))) & 15);
    private static ReadOnlySpan<byte> Surface => MemoryMarshal.CreateReadOnlySpan(in Memory.Peek<byte>(Buffer), 6144);

    private static (Point?,ushort?) StartGlyph(RecompContext c)
    {
        bool shade = c.R14 is 0x0205BAF1 or 0x0205D40F;
        var p = new Point((int)c.R2 - (shade ? 1 : 0), (int)c.R3 - (shade ? 1 : 0));
        var previous = shadow;
        shadow = null;
        if (p.X < 0 || p.X > 255-Cell || p.Y < 0 || p.Y > 47-Cell ||
            Memory.Peek<uint>(Canvas) != Buffer || Memory.Peek<byte>(Canvas+12) != 4) return default;
        if (shade)
        {
            dirty |= glyphs.Remove(p);
            var data = Surface;
            for (int j=0; j<Cell; j++)
                for (int i=0; i<Cell; i++)
                    if (Pixel(data,p.X+i,p.Y+j) != 0) return default;
            // 窄标点和数字的步长小于 13。新格已确认全透明，旧格不能再占用重叠的空白。
            if (glyphs.Keys.Any(q => q.Y == p.Y && q.X < p.X && q.X + Cell > p.X))
            {
                ClearArea(new Rectangle(p.X,p.Y,Cell,Cell));
                dirty = true;
            }
            shadow = p;
            return default;
        }
        if (previous != p || Memory.Peek<uint>(c.R13) != 1) return default;
        if (c.R14 == 0x0205BB0F) return (p,wrapper);
        if (c.R14 == 0x0205D42B)
        {
            uint ptr = Memory.Peek<uint>(c.R13+0x4C);
            if (ptr is >= 0x02000000 and <= 0x02FFFFFE) return (p,Memory.Peek<ushort>(ptr));
        }
        return default;
    }

    private static void FinishGlyph(Point p, ushort id)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6,1)) return;
        if (!atlas.TryGetValue(id, out var ink))
        {
            // 合并中文版 537F 在共享表中为占位符，已用“明奇博士”的原始点阵核对。
            string text = id == 0x537F ? "博" : NativeGlyphMap.Decode([id]);
            if (text.Length != 1 || string.IsNullOrWhiteSpace(text) || text is "□" or "?") return;
            ink = Rasterize(text);
            atlas[id] = ink;
        }
        if (ink.Length == 0) return;
        var pixels = new byte[Cell*Cell];
        var data = Surface;
        bool visible = false;
        for (int j=0; j<Cell; j++)
        for (int i=0; i<Cell; i++)
        {
            byte value = Pixel(data,p.X+i,p.Y+j);
            if (value is not (0 or 1 or 15)) return;
            visible |= value == 1;
            pixels[j*Cell+i] = value;
        }
        if (visible) { glyphs[p] = new Glyph(pixels,FitNarrow(pixels,ink)); dirty = true; }
    }

    // 全角字体的居中圆点可能落在下个字格内。按原墨迹定位，避免后续裁剪吞掉标点。
    private static byte[] FitNarrow(byte[] pixels, byte[] ink)
    {
        int left = Cell, right = -1;
        for (int i=0; i<pixels.Length; i++)
        {
            if (pixels[i] == 0) continue;
            left = Math.Min(left,i%Cell);
            right = Math.Max(right,i%Cell);
        }
        int width = (right-left+1)*Scale;
        if (width > 7*Scale || width <= 0) return ink;
        int start = Side, end = -1;
        for (int i=0; i<ink.Length; i++)
        {
            if (ink[i] <= 1) continue;
            start = Math.Min(start,i%Side);
            end = Math.Max(end,i%Side);
        }
        if (end < start) return ink;
        int source = end-start+1;
        int target = Math.Min(width,source);
        int dest = left*Scale+(width-target)/2;
        if (source == target && start == dest) return ink;
        var result = new byte[ink.Length];
        Array.Fill(result,(byte)1);
        for (int y=0; y<Side; y++)
        for (int x=0; x<target; x++)
            result[y*Side+dest+x] = ink[y*Side+start+(2*x+1)*source/(2*target)];
        return result;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows6.1")]
    private static byte[] Rasterize(string text)
    {
        using var bmp = new Bitmap(Side,Side,PixelFormat.Format32bppArgb);
        using var font = new Font(family,size*Scale,FontStyle.Bold,GraphicsUnit.Pixel);
        if (font.FontFamily.GetName(1033) != family) return [];
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float x = Math.Max(0,(11.5f-size)*Scale/2);
            float y = family == "Microsoft YaHei" ? -6+(11.5f-size)*Scale/2 : (Side-font.GetHeight(g))/2-1;
            g.DrawString(text,font,Brushes.Black,x+2,y+2,StringFormat.GenericTypographic);
            g.DrawString(text,font,Brushes.White,x,y,StringFormat.GenericTypographic);
        }
        var ink = new byte[Side*Side];
        bool visible = false;
        for (int i=0; i<ink.Length; i++)
        {
            Color color = bmp.GetPixel(i%Side,i/Side);
            visible |= color.A > 128;
            ink[i] = color.A < 80 ? (byte)1 : (byte)(2 + color.R * color.A * 253 / 65025);
        }
        return visible ? ink : [];
    }

    internal static ReadOnlySpan<byte> Prepare(VideoFrame frame)
    {
        if (!enabled || VideoFrame.WordsPerLine != 70) return default;
        frameNumber++;
        var page = submitted;
        if (page.Count == 0 && !relocated) return default;
        int scroll = (int)(frame.Lines[144*70+6] >> 16) & 511;
        if (scroll >= 48) return default;
        for (int y=144; y<191; y++)
        {
            var r = frame.Lines.AsSpan(y*70,70);
            if (r[0] != 0x12F08 || r[3] != 0x02000101 || (r[6]&0x01FF01FF) != (uint)scroll << 16 || r[16] != 255 ||
                r[17] != 0x90BF || r[18] != 0x2B002F || (r[32]&1)==0 ||
                r[66] != 0x93848B83 || r[67] != 0x82898183 || (r[68]&255) != 0x82) return default;
        }
        for (int tile=0; tile<192; tile++)
            if ((BitConverter.ToUInt16(frame.VRAM.Slice(0x90C80+tile*2,2)) & 4095) != 0x2F0+tile) return default;
        var vram = frame.VRAM.Slice(0x95E00,6144);
        Array.Clear(plane);
        int count = Paint(page,vram,scroll);
        if (Trace) GameLogger.Info("HD-PAGE", $"f={frameNumber} scroll={scroll} ram={glyphs.Count} sent={page.Count} drawn={count}");
        // 空白翻页帧也要跟随原版框。零值平面保留未识别的 BG2 字形。
        if (count == 0) return relocated ? plane : default;
        if (!announced) { GameLogger.Info("HD-TEXT", $"首帧匹配 {count} 字"); announced = true; }
        return plane;
    }

    private static int Paint(Dictionary<Point,Glyph> page, ReadOnlySpan<byte> vram, int scroll)
    {
        int count = 0;
        foreach (var (p,glyph) in page)
        {
            int first = Math.Max(0,scroll-p.Y);
            if (first >= Cell) continue;
            bool matches = true;
            bool visible = false;
            for (int i=first*Cell; i<Cell*Cell; i++)
            {
                if (glyph.Cut?[i] == true) continue;
                if (Pixel(vram,p.X+i%Cell,p.Y+i/Cell) != glyph.Original[i]) { matches=false; break; }
                visible |= glyph.Original[i] != 0;
            }
            if (!matches || !visible) continue;
            for (int y=first*Scale; y<Side; y++)
            {
                var row = plane.AsSpan(((p.Y-scroll)*Scale+y)*Width+p.X*Scale,Side);
                var ink = glyph.Ink.AsSpan(y*Side,Side);
                if (glyph.Cut == null) ink.CopyTo(row);
                else for (int x=0; x<Side; x++)
                    if (!glyph.Cut[y/Scale*Cell+x/Scale]) row[x] = ink[x];
            }
            count++;
        }
        return count;
    }
}
