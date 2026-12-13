using System.Runtime.CompilerServices;

namespace NTRModern;

/// <summary>
/// CPU 扫描线 2D 合成器的原型（BG/OBJ 在 CPU 合成，GPU 只负责 3D 与一次合成）。
/// <para>
/// 动机（2026-12-14 实测）：安卓 GPU 侧 DrawFrame 在 256x384 上要 67ms，其中 ~95% 是 VRAM 逐像素随机 gather；
/// 这是显存延迟受限（每线程长依赖随机读、占用率不足），不是算力不够。DS 的 2D 引擎本来就是 67MHz ARM7 的活，
/// 搬到 CPU 上做扫描线合成，数据已在托管内存、有缓存和乱序执行，成本应能降到毫秒级。
/// </para>
/// <para>
/// 性能要点（实测 91ms → 42ms → &lt;10ms 的路径）：
/// 1. 每行的 9-bank 目录只解析一次（<see cref="PrepareLine"/>），像素级复用；
/// 2. VRAM 字读取走 1 项直接映射缓存（同一行的图块/调色板几乎总在同一个 1KB 副本里），避免每次重建 span；
/// 3. BGxCNT/charBase/screenBase/滚动/图块表尺寸每行只算一次（<see cref="s_bgLine"/>）。
/// </para>
/// </summary>
public static class CpuScanline
{
    public const int EngineA = 0;
    public const int EngineB = 1;

    // 与 Common.slang / Engine2D 一致的寄存器布局
    private const int WordsPerLine = 70;
    private const int EngineWords = 33;
    private const int VramCntWord = 66;
    private const uint PalettesKilobyte = 64;
    private const int KilobyteSize = 0x400;

    private const uint DispCnt = 0x00;
    private const uint Bg0Cnt = 0x08;
    private const uint Bg0Hofs = 0x10;
    private const uint Bg0Vofs = 0x12;

    private const uint AreaEngineABG = 0;
    private const uint AreaEngineABG2 = 1;
    private const uint AreaEngineAOBJ = 2;
    private const uint AreaEngineAOBJ2 = 3;
    private const uint AreaTexture = 8;
    private const uint AreaTexturePalette = 9;
    private const uint NotMapped = 0xFFFF_FFFFu;

    private static readonly uint[] BankOffsets = [0x00000, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000];
    private static readonly uint[] BankSizes = [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000, 0x8000, 0x4000];
    private static readonly uint[] MstMasks = [3, 3, 7, 7, 7, 7, 7, 3, 3];
    private static readonly uint[] AreaMasks = [0x1FFFF, 0x1FFFF, 0x1FFFF, 0x1FFFF, 0x7FFF, 0x7FFF, 0x7FFF, 0x7FFF, 0x1FFFF, 0x1FFFF, 0xFFFF, 0xFFFF];

    // ---- 取址链（逐行对齐着色器语义） -------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LineWord(VideoFrame frame, int line, int word) => frame.Lines[line * WordsPerLine + word];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Register(VideoFrame frame, int line, int engine, uint offset) =>
        (LineWord(frame, line, engine * EngineWords + (int)(offset >> 2)) >> (int)((offset & 2) * 8)) & 0xFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Register32(VideoFrame frame, int line, int engine, uint offset) =>
        LineWord(frame, line, engine * EngineWords + (int)(offset >> 2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VramCnt(VideoFrame frame, int line, int bank) =>
        (LineWord(frame, line, VramCntWord + (bank / 4)) >> ((bank & 3) * 8)) & 0xFF;

    // 1 项直接映射缓存:同一行里连续的图块/调色板访问几乎都落在同一个 1KB 副本内。
    private static byte[] s_copyBuffer = [];
    private static int s_copyKey = -1;
    private static int s_copyBase;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VideoMemoryWord(VideoFrame frame, int line, uint kilobyte, uint word)
    {
        int key = (line << 12) | (int)kilobyte;
        if (key != s_copyKey)
        {
            s_copyKey = key;
            s_copyBase = frame.CopyOffsetFor(line, (int)kilobyte);
            s_copyBuffer = frame.CopyBuffer;
        }

        int off = s_copyBase + (int)(word * 4);
        byte[] buffer = s_copyBuffer;
        return (uint)(buffer[off] | (buffer[off + 1] << 8) | (buffer[off + 2] << 16) | (buffer[off + 3] << 24));
    }

    private static uint BankStart(VideoFrame frame, int line, int bank, uint area)
    {
        uint control = VramCnt(frame, line, bank);
        if ((control & 0x80) == 0)
        {
            return NotMapped;
        }

        uint mst = control & MstMasks[bank];
        uint offset = (control >> 3) & 3;
        uint smallBankOffset = 0x4000 * (offset & 1) + 0x10000 * (offset >> 1);
        bool isSmallBank = bank == 6 || bank == 7;
        switch (area)
        {
            case AreaEngineABG:
                if (mst == 1 && bank <= 3) return 0x20000 * offset;
                if (mst == 1 && bank == 4) return 0;
                if (mst == 1 && isSmallBank) return smallBankOffset;
                return NotMapped;
            case AreaEngineABG2:
                if (mst == 4 && bank == 2) return 0;
                if (mst == 1 && bank == 7) return 0;
                if (mst == 1 && bank == 8) return 0x8000;
                return NotMapped;
            case AreaEngineAOBJ:
                if (mst == 2 && (bank == 0 || bank == 1)) return 0x20000 * (offset & 1);
                if (mst == 2 && bank == 4) return 0;
                if (mst == 2 && isSmallBank) return smallBankOffset;
                return NotMapped;
            case AreaEngineAOBJ2:
                if (mst == 4 && bank == 3) return 0;
                if (mst == 2 && bank == 8) return 0;
                return NotMapped;
            case AreaTexture:
                return mst == 3 && bank <= 3 ? 0x20000 * offset : NotMapped;
            case AreaTexturePalette:
                if (mst == 3 && bank == 4) return 0;
                if (mst == 3 && isSmallBank) return 0x4000 * ((offset & 1) + (offset >> 1) * 4);
                return NotMapped;
            default:
                return NotMapped;
        }
    }

    private static uint VramWordUncached(VideoFrame frame, int line, uint area, uint address)
    {
        address &= AreaMasks[area];
        uint value = 0;
        for (int bank = 0; bank < 9; bank++)
        {
            uint start = BankStart(frame, line, bank, area);
            if (start != NotMapped && address - start < BankSizes[bank])
            {
                uint resolved = BankOffsets[bank] + ((address - start) & ~3u);
                value |= VideoMemoryWord(frame, line, resolved >> 10, (resolved & 0x3FF) >> 2);
            }
        }

        return value;
    }

    // ---- 逐行 bank 目录缓存 -----------------------------------------------------------------------

    private static VideoFrame? s_cacheFrame;
    private static int s_cacheLine = -1;
    private static readonly uint[] s_bankStarts = new uint[4 * 9];

    private static void PrepareLine(VideoFrame frame, int line)
    {
        if (ReferenceEquals(s_cacheFrame, frame) && s_cacheLine == line)
        {
            return;
        }

        for (int area = 0; area < 4; area++)
        {
            for (int bank = 0; bank < 9; bank++)
            {
                s_bankStarts[area * 9 + bank] = BankStart(frame, line, bank, (uint)area);
            }
        }

        s_cacheFrame = frame;
        s_cacheLine = line;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VramWordCached(VideoFrame frame, int line, uint area, uint address)
    {
        if (area >= 4)
        {
            return VramWordUncached(frame, line, area, address);
        }

        PrepareLine(frame, line);
        address &= AreaMasks[area];
        int baseIndex = (int)area * 9;
        for (int bank = 0; bank < 9; bank++)
        {
            uint start = s_bankStarts[baseIndex + bank];
            if (start != NotMapped && address - start < BankSizes[bank])
            {
                uint resolved = BankOffsets[bank] + ((address - start) & ~3u);
                return VideoMemoryWord(frame, line, resolved >> 10, (resolved & 0x3FF) >> 2);
            }
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Vram16(VideoFrame frame, int line, uint area, uint address) =>
        (VramWordCached(frame, line, area, address) >> (int)((address & 2) * 8)) & 0xFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PaletteColor(VideoFrame frame, int line, int engine, uint index) =>
        (VideoMemoryWord(frame, line, PalettesKilobyte + (uint)engine, index >> 1) >> (int)((index & 1) * 16)) & 0x7FFF;

    // ---- 逐行 BG 参数（每行算一次，256 像素复用） ---------------------------------------------------

    private struct BgLine
    {
        public bool Enabled;
        public int Priority;
        public uint CharacterBase;
        public uint ScreenBase;
        public int ScrollX;
        public int ScrollY;
        public int TilesWide;
        public int TilesHigh;
        public bool Palette256;
        public uint PaletteBank;
    }

    private static readonly BgLine[] s_bgLine = new BgLine[4];

    private static void PrepareBackgrounds(VideoFrame frame, int line, int engine, uint dispcnt)
    {
        for (int bg = 0; bg < 4; bg++)
        {
            ref BgLine info = ref s_bgLine[bg];
            if ((dispcnt & (0x100u << bg)) == 0)
            {
                info.Enabled = false;
                continue;
            }

            uint control = Register(frame, line, engine, Bg0Cnt + (uint)(bg * 2));
            uint charBase = ((control >> 2) & 0xF) * 0x4000 +
                            (engine == EngineA ? ((dispcnt >> 24) & 7) * 0x10000 : 0);
            uint screenBase = ((control >> 8) & 0x1F) * 0x800 +
                              (engine == EngineA ? ((dispcnt >> 27) & 7) * 0x10000 : 0);
            uint size = control >> 14;

            info.Enabled = true;
            info.Priority = (int)(control & 3);
            info.CharacterBase = charBase;
            info.ScreenBase = screenBase;
            info.ScrollX = (int)(Register(frame, line, engine, Bg0Hofs + (uint)(bg * 4)) & 0x1FF);
            info.ScrollY = (int)(Register(frame, line, engine, Bg0Vofs + (uint)(bg * 4)) & 0x1FF);
            info.TilesWide = 32 << ((int)size & 1);
            info.TilesHigh = 32 << (((int)size >> 1) & 1);
            info.Palette256 = (control & 0x80) != 0;
            info.PaletteBank = 0;  // 16 色模式时由图块表条目给出
        }
    }

    private static uint TextPixel(VideoFrame frame, int line, int engine, ref BgLine info, int px, int py)
    {
        int mapX = (px + info.ScrollX) & 0x1FF;
        int mapY = (py + info.ScrollY) & 0x1FF;

        int tx = mapX >> 3;
        int ty = mapY >> 3;
        int blockX = tx / info.TilesWide;
        int blockY = ty / info.TilesHigh;
        int localX = tx - blockX * info.TilesWide;
        int localY = ty - blockY * info.TilesHigh;
        uint entryAddr = info.ScreenBase +
                         (uint)(blockY * 0x800 + blockX * 0x1000 + localY * info.TilesWide * 2 + localX * 2);
        uint entry = Vram16(frame, line, AreaEngineABG + (uint)engine, entryAddr);
        if (entry == 0xFFFFu)
        {
            return 0;
        }

        uint tileIndex = entry & 0x3FF;
        bool flipX = (entry & 0x400) != 0;
        bool flipY = (entry & 0x800) != 0;
        uint paletteBank = entry >> 12;

        int fx = mapX & 7;
        int fy = mapY & 7;
        if (flipX) fx = 7 - fx;
        if (flipY) fy = 7 - fy;

        if (info.Palette256)
        {
            uint tileAddr = info.CharacterBase + tileIndex * 64 + (uint)(fy * 8 + fx);
            uint index = (VramWordCached(frame, line, AreaEngineABG + (uint)engine, tileAddr & ~3u) >>
                          (int)((tileAddr & 3) * 8)) & 0xFF;
            return index == 0 ? 0u : PaletteColor(frame, line, engine, index) | 0x8000;
        }
        else
        {
            uint tileAddr = info.CharacterBase + tileIndex * 32 + (uint)(fy * 4 + (fx >> 1));
            uint packed = (VramWordCached(frame, line, AreaEngineABG + (uint)engine, tileAddr & ~3u) >>
                           (int)((tileAddr & 3) * 8)) & 0xFF;
            uint index = (fx & 1) == 0 ? packed & 0xF : packed >> 4;
            return index == 0 ? 0u : PaletteColor(frame, line, engine, paletteBank * 16 + index) | 0x8000;
        }
    }

    // ---- 合成（只做 4 个 BG 的优先级叠加，OBJ/窗口/混合待后续阶段） --------------------------------

    /// <summary>Composes one engine's 256x192 picture into <paramref name="destination"/> (0xRRGGBB, DS 6-bit domain).</summary>
    public static int Compose(VideoFrame frame, int engine, Span<uint> destination)
    {
        LastEnabledBgs = 0;
        LastPainted = 0;
        int painted = 0;

        for (int y = 0; y < 192; y++)
        {
            uint dispcnt = Register32(frame, y, engine, DispCnt);
            PrepareLine(frame, y);
            PrepareBackgrounds(frame, y, engine, dispcnt);

            for (int x = 0; x < 256; x++)
            {
                uint best = 0;
                int bestPriority = 5;
                for (int bg = 0; bg < 4; bg++)
                {
                    ref BgLine info = ref s_bgLine[bg];
                    if (!info.Enabled)
                    {
                        continue;
                    }

                    LastEnabledBgs++;
                    if (info.Priority >= bestPriority)
                    {
                        continue;
                    }

                    uint color = TextPixel(frame, y, engine, ref info, x, y);
                    if (color == 0)
                    {
                        continue;
                    }

                    best = color & 0x7FFF;
                    bestPriority = info.Priority;
                }

                uint rgb = ToRgb(best);
                destination[y * 256 + x] = rgb;
                if (rgb != 0)
                {
                    painted++;
                }
            }
        }

        LastPainted = painted;
        return painted;
    }

    /// <summary>DS 15-bit BGR555 → 0xRRGGBB (6-bit per channel, same domain the shader blends in).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToRgb(uint color15) =>
        (uint)((((color15 & 0x1F) << 1) << 16) | ((((color15 >> 5) & 0x1F) << 1) << 8) | (((color15 >> 10) & 0x1F) << 1));

    /// <summary>Runs the compositor <paramref name="iterations"/> times and returns the average milliseconds per frame.</summary>
    public static double Benchmark(VideoFrame frame, int iterations)
    {
        uint[] buffer = new uint[256 * 192];
        int checksum = 0;

        checksum += Compose(frame, EngineA, buffer);
        checksum += Compose(frame, EngineB, buffer);

        long start = Environment.TickCount64;
        for (int i = 0; i < iterations; i++)
        {
            checksum += Compose(frame, EngineA, buffer);
            checksum += Compose(frame, EngineB, buffer);
        }

        double totalMs = Environment.TickCount64 - start;
        LastChecksum = checksum;
        return iterations > 0 ? totalMs / iterations : 0;
    }

    public static int LastChecksum { get; private set; }

    /// <summary>Diagnostics: dumps the per-line BG state and the first tile-map entry of each enabled BG.</summary>
    public static string DumpLine(VideoFrame frame, int engine, int line)
    {
        uint dispcnt = Register32(frame, line, engine, DispCnt);
        PrepareLine(frame, line);
        PrepareBackgrounds(frame, line, engine, dispcnt);
        var text = new System.Text.StringBuilder();
        text.Append($"eng{engine} line{line} dispcnt=0x{dispcnt:X8}");
        for (int bg = 0; bg < 4; bg++)
        {
            ref BgLine info = ref s_bgLine[bg];
            if (!info.Enabled)
            {
                continue;
            }

            int scrollX = info.ScrollX;
            int scrollY = info.ScrollY;
            int mapX = scrollX;
            int mapY = (line + scrollY) & 0x1FF;
            int tx = mapX >> 3;
            int ty = mapY >> 3;
            int blockX = tx / info.TilesWide;
            int blockY = ty / info.TilesHigh;
            int localX = tx - blockX * info.TilesWide;
            int localY = ty - blockY * info.TilesHigh;
            uint entryAddr = info.ScreenBase +
                             (uint)(blockY * 0x800 + blockX * 0x1000 + localY * info.TilesWide * 2 + localX * 2);
            uint entry = Vram16(frame, line, AreaEngineABG + (uint)engine, entryAddr);
            text.Append($" | bg{bg} pri={info.Priority} char=0x{info.CharacterBase:X} screen=0x{info.ScreenBase:X} " +
                        $"scroll={scrollX},{scrollY} entry@0x{entryAddr:X}=0x{entry:X4}");
        }

        return text.ToString();
    }

    /// <summary>Diagnostics: how many (enabled BG x pixel) slots were evaluated in the last compose call.</summary>
    public static int LastEnabledBgs { get; private set; }

    /// <summary>Diagnostics: painted (non-backdrop) pixels in the last compose call.</summary>
    public static int LastPainted { get; private set; }
}
