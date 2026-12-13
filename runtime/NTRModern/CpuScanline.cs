using System.Runtime.CompilerServices;

namespace NTRModern;

/// <summary>
/// CPU 扫描线 2D 合成器的原型（BG/OBJ 在 CPU 合成，GPU 只负责 3D 与一次合成）。
/// <para>
/// 动机（2026-12-14 实测）：安卓 GPU 侧 DrawFrame 在 256x384 上要 67ms，其中 ~95% 是 VRAM 逐像素随机 gather；
/// 这是**显存延迟受限**（每线程长依赖随机读、占用率不足），不是算力不够。DS 的 2D 引擎本来就是
/// 67MHz ARM7 干的活，搬到 CPU 上做扫描线合成，数据已经在托管内存里、有缓存和乱序执行，成本应在毫秒级。
/// </para>
/// <para>
/// 本类先移植与着色器完全一致的取址链（LineWord/Register/VRAMCNT/BankStart/VideoMemoryWord/VRAM16），
/// 再用它做文本 BG 的取像素与优先级合成；目的是先量出"CPU 到底有多快"，像素级正确性随后用对拍验证。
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
    private const uint PalettesKilobyte = 64;   // VRAM.Size / 1024
    private const int EngineKilobytes = 128;

    // 寄存器偏移（与 Frame.slang 用到的相同）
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VideoMemoryWord(VideoFrame frame, int line, uint kilobyte, uint word)
    {
        ReadOnlySpan<byte> span = frame.OnLine(line, (int)kilobyte);
        int off = (int)(word * 4);
        return (uint)(span[off] | (span[off + 1] << 8) | (span[off + 2] << 16) | (span[off + 3] << 24));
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

    private static uint VramWord(VideoFrame frame, int line, uint area, uint address)
    {
        address &= AreaMasks[area];
        uint value = 0;
        for (int bank = 0; bank < 9; bank++)
        {
            uint start = BankStart(frame, line, bank, area);
            if (start != NotMapped && address - start < BankSizes[bank])
            {
                value |= VideoMemoryWord(frame, line, (BankOffsets[bank] + ((address - start) & ~3u)) >> 10,
                    ((BankOffsets[bank] + ((address - start) & ~3u)) & 0x3FF) >> 2);
            }
        }

        return value;
    }

    // ---- 逐行 bank 目录缓存（CPU 侧优势：每行只解析一次，之后 256 个像素全部复用） -------------------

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

    /// <summary>VRAM read with the per-line bank directory cached (a bank match is unique, so it can return early).</summary>
    private static uint VramWordCached(VideoFrame frame, int line, uint area, uint address)
    {
        if (area >= 4)
        {
            return VramWord(frame, line, area, address);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CharacterBase(VideoFrame frame, int line, int engine, uint control)
    {
        uint dispcnt = Register32(frame, line, engine, DispCnt);
        return ((control >> 2) & 0xF) * 0x4000 + (engine == EngineA ? ((dispcnt >> 24) & 7) * 0x10000 : 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ScreenBase(VideoFrame frame, int line, int engine, uint control)
    {
        uint dispcnt = Register32(frame, line, engine, DispCnt);
        return ((control >> 8) & 0x1F) * 0x800 + (engine == EngineA ? ((dispcnt >> 27) & 7) * 0x10000 : 0);
    }

    // ---- 文本 BG 取像素（覆盖 BG 模式 0/1 的常规图块映射，不含 affine/mosaic/window） ----------------

    private static uint TextBackgroundPixel(VideoFrame frame, int line, int engine, int bg, int px, int py)
    {
        uint control = Register(frame, line, engine, Bg0Cnt + (uint)(bg * 2));
        return TextPixel(frame, line, engine, bg, control, px, py);
    }

    private static uint TextPixel(VideoFrame frame, int line, int engine, int bg, uint control, int px, int py)
    {
        uint characterBase = CharacterBase(frame, line, engine, control);
        uint screenBase = ScreenBase(frame, line, engine, control);
        uint size = control >> 14;
        bool palette256 = (control & 0x80) != 0;

        int scrollX = (int)(Register(frame, line, engine, Bg0Hofs + (uint)(bg * 4)) & 0x1FF);
        int scrollY = (int)(Register(frame, line, engine, Bg0Vofs + (uint)(bg * 4)) & 0x1FF);
        int mapX = (px + scrollX) & 0x1FF;
        int mapY = (py + scrollY) & 0x1FF;

        // 512x512 周期回绕的图块表寻址
        int tx = mapX >> 3;
        int ty = mapY >> 3;
        int tilesWide = 32 << ((int)size & 1);
        int tilesHigh = 32 << (((int)size >> 1) & 1);
        if (tx >= 512) tx -= 512;
        if (ty >= 512) ty -= 512;
        uint entryAddr = screenBase + (uint)(((ty / tilesHigh) * 0x800 + (tx / tilesWide) * 0x1000 +
                                              (ty % tilesHigh) * 32 * 2 + (tx % tilesWide) * 2) & 0x7FFFFFF);
        uint entry = Vram16(frame, line, AreaEngineABG + (uint)engine, entryAddr);
        uint tileIndex = entry & 0x3FF;
        bool flipX = (entry & 0x400) != 0;
        bool flipY = (entry & 0x800) != 0;
        uint palette = entry >> 12;

        int fx = mapX & 7;
        int fy = mapY & 7;
        if (flipX) fx = 7 - fx;
        if (flipY) fy = 7 - fy;

        uint color;
        if (palette256)
        {
            uint tileAddr = characterBase + tileIndex * 64 + (uint)(fy * 8 + fx);
            uint index = (VramWordCached(frame, line, AreaEngineABG + (uint)engine, tileAddr & ~3u) >>
                          (int)((tileAddr & 3) * 8)) & 0xFF;
            color = index == 0 ? 0u : PaletteColor(frame, line, engine, index) | 0x8000;
        }
        else
        {
            uint tileAddr = characterBase + tileIndex * 32 + (uint)(fy * 4 + (fx >> 1));
            uint half = (VramWordCached(frame, line, AreaEngineABG + (uint)engine, tileAddr & ~3u) >>
                         (int)((tileAddr & 3) * 8)) & 0xFF;
            uint index = (fx & 1) == 0 ? half & 0xF : half >> 4;
            color = index == 0 ? 0u : PaletteColor(frame, line, engine, palette * 16 + index) | 0x8000;
        }

        return color;
    }

    // ---- 合成（只做 4 个 BG 的优先级叠加，OBJ/窗口/混合待后续阶段） --------------------------------

    /// <summary>
    /// Composes one engine's 256x192 picture into <paramref name="destination"/> (0xRRGGBB in the DS 6-bit domain).
    /// Returns the number of non-backdrop pixels, which also serves as a cheap content checksum for regression tests.
    /// </summary>
    public static int Compose(VideoFrame frame, int engine, Span<uint> destination)
    {
        LastEnabledBgs = 0;
        LastPainted = 0;
        uint dispcnt = Register32(frame, 0, engine, DispCnt);
        int painted = 0;
        for (int y = 0; y < 192; y++)
        {
            // 每行寄存器可能不同:必须逐行取 DISPCNT/BGxCNT
            dispcnt = Register32(frame, y, engine, DispCnt);
            for (int x = 0; x < 256; x++)
            {
                uint best = 0;
                int bestPriority = 5;
                for (int bg = 0; bg < 4; bg++)
                {
                    if ((dispcnt & (0x100u << bg)) == 0)
                    {
                        continue;
                    }

                    int priority = (int)(Register(frame, y, engine, Bg0Cnt + (uint)(bg * 2)) & 3);
                    LastEnabledBgs++;
                    if (priority >= bestPriority)
                    {
                        continue;
                    }

                    uint color = TextBackgroundPixel(frame, y, engine, bg, x, y);
                    if (color == 0)
                    {
                        continue;
                    }

                    best = color & 0x7FFF;
                    bestPriority = priority;
                }

                uint rgb = ToRgb(best);
                destination[y * 256 + x] = rgb;
                if (rgb != 0)
                {
                    painted++;
                }
            }
        }

        LastPainted += painted;
        return painted;
    }

    /// <summary>Diagnostics: how many (enabled BG x pixel) slots were evaluated in the last compose call.</summary>
    public static int LastEnabledBgs { get; private set; }

    /// <summary>Diagnostics: painted (non-backdrop) pixels in the last compose call.</summary>
    public static int LastPainted { get; private set; }

    /// <summary>DS 15-bit BGR555 → 0xRRGGBB (6-bit per channel, same domain the shader blends in).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToRgb(uint color15) =>
        (uint)((((color15 & 0x1F) << 1) << 16) | ((((color15 >> 5) & 0x1F) << 1) << 8) | (((color15 >> 10) & 0x1F) << 1));

    /// <summary>Runs the compositor <paramref name="iterations"/> times and returns the average milliseconds.</summary>
    public static double Benchmark(VideoFrame frame, int iterations)
    {
        uint[] buffer = new uint[256 * 192];
        int checksum = 0;

        // Warm up (JIT + cache).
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
}
