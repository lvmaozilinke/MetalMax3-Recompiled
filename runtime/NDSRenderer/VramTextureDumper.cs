using System.Runtime.InteropServices;
using NTRModern;

namespace NDSRenderer;

/// <summary>
/// A2:战斗 3D 背景贴图无损导出器。
/// <para>
/// 严格镜像 <c>Shaders/Common.slang</c> 的 <c>VRAMWord / VRAM8 / VRAM16 / BankStart</c>
/// 与 <c>Shaders/Rasterize.slang</c> 的 <c>TextureLookup / Mix</c>,逐 texel 解码出 RGBA8,
/// 支持 <c>fmt = 1,2,3,4,5,6,7</c>(<c>fmt = 0</c> 无纹理,跳过)。
/// </para>
/// <para>
/// 与着色器一致的三处关键细节:
/// 1) 纹理区/调色板区都按 <c>line = 0</c> 的 VRAM 分页读取(<c>TextureByte/TextureHalf</c> 里写死 0);
/// 2) <c>TEXIMAGE_PARAM</c> 低 16 位以 8 字节为单位,字节地址 = <c>(param &amp; 0xFFFF) &lt;&lt; 3</c>;
/// 3) <c>fmt = 5</c> 的 texel 由 <c>(s,t)</c> 的 <c>&amp; 0x3FC</c> 位与 <c>&amp; 3</c> 位共同定位,
///    调色板索引与 4 种插值模式(paletteInfo &gt;&gt; 14)按原样复刻。
/// </para>
/// </summary>
public static class VramTextureDumper
{
    /// <summary>远景背景的深度阈值(与 GeometryEngine / FrameRenderer 保持一致)。</summary>
    public const long FarBackgroundDepth = 16_000_000;

    /// <summary>一条导出结果。<see cref="VramOfs"/> 为字节地址,可直接用于 tex_{vramOfs:X}_{w}x{h}.png 命名。</summary>
    public readonly record struct DumpedTexture(uint VramOfs, int Width, int Height, int Format, uint PaletteBase, byte[] Rgba);

    // ---- 与 Common.slang 完全一致的常量 ----
    private const int AreaTexture = 8;
    private const int AreaTexturePalette = 9;
    private const int Banks = 9;
    private const uint NotMapped = 0xFFFFFFFF;
    /// <summary>= 2 * Engine2D.WordsPerLine,与 Common.slang 的 VRAMCNTWord 相同。</summary>
    private const int VramcntWord = 66;
    private const int WordsPerKilobyte = 256;

    private static readonly uint[] AreaMasks =
        [0x7FFFF, 0x1FFFF, 0x3FFFF, 0x1FFFF, 0x7FFF, 0x7FFF, 0x1FFF, 0x1FFF, 0x7FFFF, 0x1FFFF];

    private static readonly uint[] BankOffsets =
        [0x00000, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000];

    private static readonly uint[] BankSizes =
        [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000, 0x8000, 0x4000];

    private static readonly uint[] MstMasks = [3, 3, 7, 7, 7, 7, 7, 3, 3];

    /// <summary>
    /// 解码当前帧中所有远景背景多边形(<c>Depths[0] &gt;= 16_000_000</c>)用到的贴图,
    /// 按 <c>(vramOfs, w, h, fmt, palBase)</c> 去重。
    /// </summary>
    public static List<DumpedTexture> DecodeBackgroundTextures(VideoFrame frame)
    {
        return DecodeTextures(frame, farBackgroundOnly: true);
    }

    /// <summary>
    /// 大世界(非战斗)远景背景贴图:同时包含主层多边形与 16:9 宽屏边距多边形。
    /// 主层是原始 256 列画面,边距是 <c>GeometryEngine.RenderingMarginPolygons</c> 的横向延伸;
    /// 两者都由着色器按 <c>isFarBackground</c> 走 HD 采样,所以按内容哈希匹配时必须一起统计。
    /// </summary>
    public static List<DumpedTexture> DecodeFieldTextures(VideoFrame frame)
    {
        return DecodeTextures(frame, farBackgroundOnly: true, includeMargins: true);
    }

    private static List<DumpedTexture> DecodeTextures(VideoFrame frame, bool farBackgroundOnly, bool includeMargins = false)
    {
        var results = new List<DumpedTexture>();
        var seen = new HashSet<(uint VramOfs, int Width, int Height, int Format, uint PaletteBase)>();
        var vram = new VramReader(frame);

        // 先主层、后边距层:同一个 (vramOfs,w,h,fmt,palBase) 只解一次。
        // (VramReader 是 ref struct,不能捕获进局部函数,所以用 layer 循环而不是 lambda。)
        int layers = includeMargins ? 2 : 1;
        for (int layer = 0; layer < layers; layer++)
        {
            var polygons = layer == 0 ? frame.Rendering.Polygons : frame.Rendering.MarginPolygons;
            foreach (var polygon in polygons)
            {
                if (farBackgroundOnly)
                {
                    if (polygon.Depths.Length == 0)
                    {
                        continue;
                    }
                    bool isFarBackground = true;
                    foreach (int depth in polygon.Depths)
                    {
                        if (depth < FarBackgroundDepth)
                        {
                            isFarBackground = false;
                            break;
                        }
                    }
                    if (!isFarBackground)
                    {
                        continue;
                    }
                }

                uint parameters = polygon.TextureParameters;
                int format = (int)((parameters >> 26) & 7);
                if (format == 0)
                {
                    continue; // 未开启纹理映射
                }

                int width = 8 << (int)((parameters >> 20) & 7);
                int height = 8 << (int)((parameters >> 23) & 7);
                uint vramOfs = (parameters & 0xFFFF) << 3;
                uint paletteBase = polygon.PaletteBase;
                if (!seen.Add((vramOfs, width, height, format, paletteBase)))
                {
                    continue;
                }

                results.Add(new DumpedTexture(vramOfs, width, height, format, paletteBase, Decode(vram, parameters, paletteBase, width, height)));
            }
        }

        return results;
    }

    /// <summary>逐 texel 解码一张贴图为 RGBA8。</summary>
    private static byte[] Decode(VramReader vram, uint parameters, uint paletteBase, int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int t = 0; t < height; t++)
        {
            for (int s = 0; s < width; s++)
            {
                Lookup(vram, parameters, paletteBase, s, t, out uint color, out uint alpha);

                // BGR555 -> RGB888:5 位按位复制扩展到 8 位,0->0、31->255,与硬件显示一致。
                byte red = Expand5(color & 0x1F);
                byte green = Expand5((color >> 5) & 0x1F);
                byte blue = Expand5((color >> 10) & 0x1F);
                byte alpha8 = Expand5(alpha & 0x1F);

                int offset = ((t * width) + s) * 4;
                rgba[offset] = red;
                rgba[offset + 1] = green;
                rgba[offset + 2] = blue;
                rgba[offset + 3] = alpha8;
            }
        }

        return rgba;
    }

    private static byte Expand5(uint value) => (byte)((value << 3) | (value >> 2));

    /// <summary>
    /// 与 <c>Rasterize.slang</c> 的 <c>TextureLookup</c> 逐行对应。
    /// 调用方保证 <paramref name="s"/> / <paramref name="t"/> 已落在 [0,width) / [0,height),
    /// 因此 wrap / clamp 分支此时等价于恒等,可安全省略(导出需要的就是完整贴图本身)。
    /// </summary>
    private static void Lookup(VramReader vram, uint parameters, uint paletteBase, int s, int t, out uint color, out uint alpha)
    {
        uint address = (parameters & 0xFFFF) << 3;
        int width = 8 << (int)((parameters >> 20) & 7);
        uint alpha0 = (parameters & (1u << 29)) != 0 ? 0u : 31u;
        uint texel = (uint)((t * width) + s);
        color = 0;
        alpha = alpha0;

        switch ((parameters >> 26) & 7)
        {
            case 1: // A3I5:5 位调色板索引 + 3 位 alpha
            {
                uint value = vram.TextureByte(address + texel);
                color = vram.TexturePaletteColor((paletteBase << 4) + ((value & 0x1F) << 1));
                alpha = ((value >> 3) & 0x1C) + (value >> 6);
                return;
            }

            case 2: // 4 色,2bpp
            {
                uint value = (vram.TextureByte(address + (texel >> 2)) >> ((s & 3) << 1)) & 3;
                color = vram.TexturePaletteColor((paletteBase << 3) + (value << 1));
                alpha = value == 0 ? alpha0 : 31;
                return;
            }

            case 3: // 16 色,4bpp
            {
                uint value = (vram.TextureByte(address + (texel >> 1)) >> ((s & 1) * 4)) & 0xF;
                color = vram.TexturePaletteColor((paletteBase << 4) + (value << 1));
                alpha = value == 0 ? alpha0 : 31;
                return;
            }

            case 4: // 256 色,8bpp
            {
                uint value = vram.TextureByte(address + texel);
                color = vram.TexturePaletteColor((paletteBase << 4) + (value << 1));
                alpha = value == 0 ? alpha0 : 31;
                return;
            }

            case 5: // 4x4 压缩纹理
            {
                address += ((uint)(t & 0x3FC) * (uint)(width >> 2)) + (uint)(s & 0x3FC) + (uint)(t & 3);
                address &= 0x7FFFF;
                uint slot1 = 0x20000u + ((address & 0x1FFFC) >> 1) + (address >= 0x40000u ? 0x10000u : 0u);
                uint value = address >= 0x20000u && address < 0x40000u
                    ? 0u
                    : vram.TextureByte(address) >> ((s & 3) * 2);
                uint paletteInfo = vram.TextureHalf(slot1);
                uint palette = (paletteBase << 4) + ((paletteInfo & 0x3FFF) << 2);
                uint mode = paletteInfo >> 14;
                alpha = 31;
                switch (value & 3)
                {
                    case 0:
                        color = vram.TexturePaletteColor(palette);
                        return;
                    case 1:
                        color = vram.TexturePaletteColor(palette + 2);
                        return;
                    case 2:
                        color = mode == 1
                            ? Mix(vram.TexturePaletteColor(palette), vram.TexturePaletteColor(palette + 2), 1, 1, 1)
                            : mode == 3
                                ? Mix(vram.TexturePaletteColor(palette), vram.TexturePaletteColor(palette + 2), 5, 3, 3)
                                : vram.TexturePaletteColor(palette + 4);
                        return;
                    default:
                        if (mode == 2)
                        {
                            color = vram.TexturePaletteColor(palette + 6);
                        }
                        else if (mode == 3)
                        {
                            color = Mix(vram.TexturePaletteColor(palette), vram.TexturePaletteColor(palette + 2), 3, 5, 3);
                        }
                        else
                        {
                            color = 0;
                            alpha = 0;
                        }

                        return;
                }
            }

            case 6: // A5I3:3 位调色板索引 + 5 位 alpha
            {
                uint value = vram.TextureByte(address + texel);
                color = vram.TexturePaletteColor((paletteBase << 4) + ((value & 7) << 1));
                alpha = value >> 3;
                return;
            }

            default: // 7 = 直接颜色,BGR555 + bit15 作为 alpha 键
            {
                color = vram.TextureHalf(address + (texel << 1));
                alpha = (color & 0x8000) != 0 ? 31u : 0u;
                return;
            }
        }
    }

    /// <summary>镜像 Rasterize.slang 的 <c>Mix</c>(fmt 5 的插值模式)。</summary>
    private static uint Mix(uint color0, uint color1, uint weight0, uint weight1, int shift)
    {
        uint red = (((color0 & 0x001F) * weight0) + ((color1 & 0x001F) * weight1)) >> shift;
        uint green = ((((color0 & 0x03E0) * weight0) + ((color1 & 0x03E0) * weight1)) >> shift) & 0x03E0;
        uint blue = ((((color0 & 0x7C00) * weight0) + ((color1 & 0x7C00) * weight1)) >> shift) & 0x7C00;
        return red | green | blue;
    }

    /// <summary>镜像 Common.slang 的 VRAM 分页寻址(纹理固定读 line 0)。</summary>
    private readonly ref struct VramReader
    {
        private readonly ReadOnlySpan<uint> _lines;
        private readonly ReadOnlySpan<uint> _copies;
        private readonly ReadOnlySpan<byte> _layoutOfLine;
        private readonly ReadOnlySpan<ushort> _layouts;
        private readonly int _wordsPerLine;
        private readonly int _videoMemoryKilobytes;

        public VramReader(VideoFrame frame)
        {
            _lines = frame.Lines;
            _copies = MemoryMarshal.Cast<byte, uint>(frame.Copies);
            _layoutOfLine = frame.LayoutOfLine;
            _layouts = frame.Layouts;
            _wordsPerLine = VideoFrame.WordsPerLine;
            _videoMemoryKilobytes = VideoFrame.VideoMemoryKilobytes;
        }

        public uint TextureByte(uint address) => (Word(AreaTexture, address) >> (int)((address & 3) * 8)) & 0xFF;

        public uint TextureHalf(uint address) => (Word(AreaTexture, address) >> (int)((address & 2) * 8)) & 0xFFFF;

        public uint TexturePaletteColor(uint address) => (Word(AreaTexturePalette, address) >> (int)((address & 2) * 8)) & 0xFFFF;

        private uint Word(int area, uint address)
        {
            address &= AreaMasks[area];
            uint value = 0;
            for (int bank = 0; bank < Banks; bank++)
            {
                uint start = BankStart(bank, area);
                if (start != NotMapped && unchecked(address - start) < BankSizes[bank])
                {
                    value |= BankWord(bank, unchecked(address - start) & ~3u);
                }
            }

            return value;
        }

        private uint BankWord(int bank, uint offset)
        {
            uint address = BankOffsets[bank] + offset;
            return VideoMemoryWord((int)(address >> 10), (int)((address & 0x3FF) >> 2));
        }

        private uint VideoMemoryWord(int kilobyte, int word)
        {
            int layout = _layoutOfLine[0];
            ushort copy = _layouts[(layout * _videoMemoryKilobytes) + kilobyte];
            return _copies[(copy * WordsPerKilobyte) + word];
        }

        private uint Vramcnt(int bank) => (LineWord(0, VramcntWord + (bank / 4)) >> ((bank & 3) * 8)) & 0xFF;

        private uint LineWord(int line, int word) => _lines[(line * _wordsPerLine) + word];

        private uint BankStart(int bank, int area)
        {
            uint control = Vramcnt(bank);
            if ((control & 0x80) == 0)
            {
                return NotMapped;
            }

            uint mst = control & MstMasks[bank];
            uint offset = (control >> 3) & 3;
            uint smallBankOffset = (0x4000 * (offset & 1)) + (0x10000 * (offset >> 1));
            bool isSmallBank = bank is 5 or 6; // BankF / BankG

            return area switch
            {
                0 => mst == 1u && bank <= 3 ? 0x20000u * offset
                    : mst == 1u && bank == 4 ? 0u
                    : mst == 1u && isSmallBank ? smallBankOffset
                    : NotMapped,
                1 => mst == 4u && bank == 2 ? 0u
                    : mst == 1u && bank == 7 ? 0u
                    : mst == 1u && bank == 8 ? 0x8000u
                    : NotMapped,
                2 => mst == 2u && (bank == 0 || bank == 1) ? 0x20000u * (offset & 1u)
                    : mst == 2u && bank == 4 ? 0u
                    : mst == 2u && isSmallBank ? smallBankOffset
                    : NotMapped,
                3 => mst == 4u && bank == 3 ? 0u
                    : mst == 2u && bank == 8 ? 0u
                    : NotMapped,
                4 => mst == 4u && bank == 4 ? 0u
                    : mst == 4u && isSmallBank ? 0x4000u * (offset & 1u)
                    : NotMapped,
                5 => mst == 2u && bank == 7 ? 0u : NotMapped,
                6 => mst == 5u && isSmallBank ? 0u : NotMapped,
                7 => mst == 3u && bank == 8 ? 0u : NotMapped,
                AreaTexture => mst == 3u && bank <= 3 ? 0x20000u * offset : NotMapped,
                AreaTexturePalette => mst == 3u && bank == 4 ? 0u
                    : mst == 3u && isSmallBank ? 0x4000u * ((offset & 1u) + ((offset >> 1) * 4u))
                    : NotMapped,
                _ => NotMapped,
            };
        }
    }
}
