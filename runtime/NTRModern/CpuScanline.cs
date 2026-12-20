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
    private const uint PalettesKilobyte = 656;   // 与 Common.slang 的 PalettesKilobyte 一致（VRAM 656KB 之后是调色板）
    private const int KilobyteSize = 0x400;

    private const uint DispCnt = 0x00;
    private const uint Bg0Cnt = 0x08;
    private const uint Bg0Hofs = 0x10;
    private const uint Bg0Vofs = 0x12;

    private const uint AreaEngineABG = 0;
    private const uint AreaEngineABG2 = 1;
    private const uint AreaEngineAOBJ = 2;
    private const uint AreaEngineAOBJ2 = 3;
    private const uint AreaEngineABGExtendedPalette = 4;
    private const uint AreaEngineABGExtendedPalette2 = 5;
    private const uint AreaEngineAOBJExtendedPalette = 6;
    private const uint AreaEngineAOBJExtendedPalette2 = 7;
    private const uint AreaTexture = 8;
    private const uint AreaTexturePalette = 9;
    private const uint NotMapped = 0xFFFF_FFFFu;

    private static readonly uint[] BankOffsets = [0x00000, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000];
    private static readonly uint[] BankSizes = [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000, 0x8000, 0x4000];
    private static readonly uint[] MstMasks = [3, 3, 7, 7, 7, 7, 7, 3, 3];
    private static readonly uint[] AreaMasks = [0x7FFFF, 0x1FFFF, 0x3FFFF, 0x1FFFF, 0x7FFF, 0x7FFF, 0x1FFF, 0x1FFF, 0x7FFFF, 0x1FFFF];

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
    // 4 路直接映射缓存:图块表、tile 数据、调色板、OAM 分属不同的 1KB 副本，1 路缓存会被它们互相挤爆
    // （调色板按行预取反而变慢就是这个原因）。按 kilobyte & 3 分槽后各自都能命中。
    private static readonly byte[][] s_copyBuffers = [[], [], [], []];
    private static readonly int[] s_copyKeys = [-1, -1, -1, -1];
    private static readonly int[] s_copyBases = new int[4];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VideoMemoryWord(VideoFrame frame, int line, uint kilobyte, uint word)
    {
        int slot = (int)kilobyte & 3;
        int key = (line << 12) | (int)kilobyte;
        if (key != s_copyKeys[slot])
        {
            s_copyKeys[slot] = key;
            s_copyBases[slot] = frame.CopyOffsetFor(line, (int)kilobyte);
            s_copyBuffers[slot] = frame.CopyBuffer;
        }

        int off = s_copyBases[slot] + (int)(word * 4);
        byte[] buffer = s_copyBuffers[slot];
        return Unsafe.ReadUnaligned<uint>(ref buffer[off]);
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
        // 注意:Common.slang 里小 bank 是 BankF=5 / BankG=6（不是 6/7）。
        // 这个偏移写错会让所有走小 bank 的取址错位，CPU 侧读到的图块全是透明，
        // 而 GPU 侧还在正常画 —— 正是"CPU 平面和 GPU 画面不一致"的根因（自比对发现不了，因为两边都是 CPU）。
        bool isSmallBank = bank == 5 || bank == 6;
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
            // 扩展调色板(4..7)与 Common.slang 的 BankStart 逐条对齐 ——
            // 之前没写这几个 case，256 色 BG 的扩展调色板读出来全是 0（黑）。
            case AreaEngineABGExtendedPalette:
                if (mst == 4 && bank == 4) return 0;
                if (mst == 4 && isSmallBank) return 0x4000 * (offset & 1);
                return NotMapped;
            case AreaEngineABGExtendedPalette2:
                return mst == 2 && bank == 7 ? 0 : NotMapped;
            case AreaEngineAOBJExtendedPalette:
                return mst == 5 && isSmallBank ? 0 : NotMapped;
            case AreaEngineAOBJExtendedPalette2:
                return mst == 3 && bank == 8 ? 0 : NotMapped;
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

    // ---- 逐行 bank 目录与 16KB 页表缓存（O(1) 查址，覆盖 BG/OBJ 及扩展调色板 0..5） ------------

    private const int PageShift = 14;
    private const int PagesPerArea = 32; // 最大区域 AreaEngineABG = 512KB = 32 x 16KB
    private static VideoFrame? s_cacheFrame;
    private static int s_cacheLine = -1;
    private static readonly uint[] s_bankStarts = new uint[6 * 9];
    private static readonly int[] s_areaPageOffsets = new int[6 * PagesPerArea];
    private static readonly bool[] s_areaHasOverlap = new bool[6];
    private static readonly uint[] s_bankCntWords = new uint[3];
    private static bool s_hasBankCntCache;

    private static void EnsureThreadState() { }

    private static void PrepareLine(VideoFrame frame, int line)
    {
        EnsureThreadState();
        if (ReferenceEquals(s_cacheFrame, frame) && s_cacheLine == line)
        {
            return;
        }

        // VRAMCNT 只由行首的 3 个字决定；与上一行相同就直接复用页表与 s_bankStarts，省掉全部重建。
        uint w0 = LineWord(frame, line, VramCntWord);
        uint w1 = LineWord(frame, line, VramCntWord + 1);
        uint w2 = LineWord(frame, line, VramCntWord + 2);
        if (ReferenceEquals(s_cacheFrame, frame) && s_hasBankCntCache &&
            s_bankCntWords[0] == w0 && s_bankCntWords[1] == w1 && s_bankCntWords[2] == w2)
        {
            s_cacheLine = line;
            return;
        }

        Array.Fill(s_areaPageOffsets, -1);
        Array.Clear(s_areaHasOverlap);
        for (int area = 0; area < 6; area++)
        {
            uint areaPages = (AreaMasks[area] + 1u) >> PageShift;
            int areaPageBase = area * PagesPerArea;
            for (int bank = 0; bank < 9; bank++)
            {
                uint start = BankStart(frame, line, bank, (uint)area);
                s_bankStarts[area * 9 + bank] = start;
                if (start == NotMapped)
                {
                    continue;
                }

                uint firstPage = start >> PageShift;
                uint pageCount = BankSizes[bank] >> PageShift;
                uint bankOff = BankOffsets[bank];
                for (uint p = 0; p < pageCount; p++)
                {
                    uint page = firstPage + p;
                    if (page >= areaPages)
                    {
                        break;
                    }

                    int idx = areaPageBase + (int)page;
                    if (s_areaPageOffsets[idx] >= 0)
                    {
                        s_areaHasOverlap[area] = true;
                    }
                    else
                    {
                        s_areaPageOffsets[idx] = (int)(bankOff + (p << PageShift));
                    }
                }
            }
        }

        s_cacheFrame = frame;
        s_cacheLine = line;
        s_bankCntWords[0] = w0;
        s_bankCntWords[1] = w1;
        s_bankCntWords[2] = w2;
        s_hasBankCntCache = true;
    }

    private static uint VramWordOverlap(VideoFrame frame, int line, uint area, uint address)
    {
        uint value = 0;
        int baseIndex = (int)area * 9;
        for (int bank = 0; bank < 9; bank++)
        {
            uint start = s_bankStarts[baseIndex + bank];
            if (start != NotMapped && address - start < BankSizes[bank])
            {
                uint resolved = BankOffsets[bank] + ((address - start) & ~3u);
                value |= VideoMemoryWord(frame, line, resolved >> 10, (resolved & 0x3FF) >> 2);
            }
        }

        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VramWordPrepared(VideoFrame frame, int line, uint area, uint address)
    {
        address &= AreaMasks[area];
        if (!s_areaHasOverlap[area])
        {
            int pageBase = s_areaPageOffsets[((int)area << 5) + (int)(address >> PageShift)];
            if (pageBase < 0)
            {
                return 0;
            }

            uint resolved = (uint)pageBase + (address & 0x3FFCu);
            return VideoMemoryWord(frame, line, resolved >> 10, (resolved & 0x3FF) >> 2);
        }

        return VramWordOverlap(frame, line, area, address);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Vram16Prepared(VideoFrame frame, int line, uint area, uint address) =>
        (VramWordPrepared(frame, line, area, address) >> (int)((address & 2) * 8)) & 0xFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint VramWordCached(VideoFrame frame, int line, uint area, uint address)
    {
        if (area >= 6)
        {
            return VramWordUncached(frame, line, area, address);
        }

        PrepareLine(frame, line);
        return VramWordPrepared(frame, line, area, address);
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

    // 调色板按行预取（每行 256 条 = 128 次字读取，替代每像素一次查表）
    private static readonly uint[] s_palette = new uint[256];

    /// <summary>当前行的 DISPCNT bit30 = 扩展调色板（256 色 BG 从 VRAM 的扩展调色板区取色）。</summary>
    private static bool s_extendedPalette;

    /// <summary>
    /// 256 色 BG 的取色。和 <c>Frame.slang</c> 的 <c>TileColor256()</c> 必须逐字对应：
    /// 扩展调色板关闭时用主调色板的 0..255；打开时用
    /// <c>slot * 0x1000 + palette * 256 + index</c>（slot 由 BGxCNT bit13 决定，palette = 图块表条目 &gt;&gt; 12），
    /// 每项 2 字节。
    /// </summary>
    private static uint PaletteColor256(VideoFrame frame, int line, int engine, int bg, uint index, uint palette)
    {
        if (!s_extendedPalette)
        {
            return s_palette[index];
        }

        uint control = Register(frame, line, engine, Bg0Cnt + (uint)(bg * 2));
        uint slot = bg < 2 && (control & 0x2000) != 0 ? (uint)(bg + 2) : (uint)bg;
        return Vram16(frame, line, AreaEngineABGExtendedPalette + (uint)engine,
                      (slot * 0x1000 + palette * 256 + index) * 2) & 0x7FFF;
    }

    private static VideoFrame? s_paletteFrame;
    private static int s_paletteEngine = -1;
    private static int s_paletteOffset = -1;

    private static void PreparePalette(VideoFrame frame, int line, int engine)
    {
        int offset = frame.CopyOffsetFor(line, (int)(PalettesKilobyte + (uint)engine));
        if (ReferenceEquals(s_paletteFrame, frame) && s_paletteEngine == engine && s_paletteOffset == offset)
        {
            return;
        }

        s_paletteFrame = frame;
        s_paletteEngine = engine;
        s_paletteOffset = offset;

        byte[] buffer = frame.CopyBuffer;
        if ((uint)(offset + 512) <= (uint)buffer.Length)
        {
            ref byte src = ref buffer[offset];
            for (int w = 0; w < 128; w++)
            {
                uint word = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, w * 4));
                s_palette[w * 2] = word & 0x7FFF;
                s_palette[(w * 2) + 1] = (word >> 16) & 0x7FFF;
            }
        }
        else
        {
            for (int i = 0; i < 256; i++)
            {
                s_palette[i] = (VideoMemoryWord(frame, line, PalettesKilobyte + (uint)engine, (uint)(i >> 1)) >>
                                ((i & 1) * 16)) & 0x7FFF;
            }
        }
    }

    private static void PrepareBackgrounds(VideoFrame frame, int line, int engine, uint dispcnt)
    {
        s_extendedPalette = (dispcnt & (1u << 30)) != 0;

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

    // ---- 按图块跨度渲染（每 8 像素只取一次图块表条目 + 一行 tile 数据） ------------------------------
    //
    // 这是把 CPU 合成压到个位数毫秒的关键：逐像素取址时每像素要做 2~3 次 VRAM 访问（每次还要走 9-bank 目录），
    // 而图块跨度渲染里同一个 tile 的 8 个像素共享一次条目 + 一行像素数据，VRAM 访问量直接降到 1/8。

    private static readonly uint[] s_layerColor = new uint[4 * 256];
    private static readonly byte[] s_layerPriority = new byte[4 * 256];

    private static void PaintBackgroundLine(VideoFrame frame, int line, int engine, int bg, ref BgLine info)
    {
        int layerBase = bg * 256;
        uint area = AreaEngineABG + (uint)engine;
        int mapY = (line + info.ScrollY) & 0x1FF;
        int tileY = mapY >> 3;
        int fy = mapY & 7;
        byte priority = (byte)(info.Priority + 1);

        int screenX = -(info.ScrollX & 7);
        while (screenX < 256)
        {
            int mapX = (screenX + info.ScrollX) & 0x1FF;
            int tileX = mapX >> 3;
            int fx0 = mapX & 7;
            int count = Math.Min(8 - fx0, 256 - Math.Max(screenX, 0));
            if (count <= 0)
            {
                break;
            }

            int blockX = tileX / info.TilesWide;
            int blockY = tileY / info.TilesHigh;
            int localX = tileX - blockX * info.TilesWide;
            int localY = tileY - blockY * info.TilesHigh;
            uint entryAddr = info.ScreenBase +
                             (uint)(blockY * 0x800 + blockX * 0x1000 + localY * info.TilesWide * 2 + localX * 2);
            uint entry = Vram16(frame, line, area, entryAddr);

            uint tileIndex = entry & 0x3FF;
            bool flipX = (entry & 0x400) != 0;
            bool flipY = (entry & 0x800) != 0;
            uint paletteBank = entry >> 12;
            int row = flipY ? 7 - fy : fy;

            uint pixels;      // 16 色:4 字节覆盖 8 像素;256 色:用两个 32 位字
            uint pixelsHigh = 0;

            if (info.Palette256)
            {
                uint addr = info.CharacterBase + tileIndex * 64 + (uint)(row * 8);
                pixels = VramWordCached(frame, line, area, addr);
                pixelsHigh = VramWordCached(frame, line, area, addr + 4);
            }
            else
            {
                uint addr = info.CharacterBase + tileIndex * 32 + (uint)(row * 4);
                pixels = VramWordCached(frame, line, area, addr);
            }

            for (int i = 0; i < count; i++)
            {
                int px = screenX + i;
                if (px < 0)
                {
                    continue;
                }

                int fx = fx0 + i;
                if (flipX)
                {
                    fx = 7 - fx;
                }

                uint color;
                if (info.Palette256)
                {
                    uint index = fx < 4
                        ? (pixels >> (fx * 8)) & 0xFF
                        : (pixelsHigh >> ((fx - 4) * 8)) & 0xFF;
                    color = index == 0 ? 0u : PaletteColor256(frame, line, engine, bg, index, paletteBank);
                }
                else
                {
                    uint packed = (pixels >> (((fx >> 1) & 3) * 8)) & 0xFF;
                    uint index = (fx & 1) == 0 ? packed & 0xF : packed >> 4;
                    color = index == 0 ? 0u : s_palette[(paletteBank * 16 + index) & 0xFF];
                }

                if (color == 0)
                {
                    continue;
                }

                int slot = layerBase + px;
                if (s_layerPriority[slot] == 0 || priority < s_layerPriority[slot])
                {
                    s_layerPriority[slot] = priority;
                    s_layerColor[slot] = color;
                }
            }

            screenX += count;
        }
    }

    /// <summary>Composes one engine's 256x192 picture into <paramref name="destination"/> (0xRRGGBB, DS 6-bit domain).</summary>
    public static int Compose(VideoFrame frame, int engine, Span<uint> destination)
    {
        EnsureThreadState();
        LastEnabledBgs = 0;
        LastPainted = 0;
        int painted = 0;

        for (int y = 0; y < 192; y++)
        {
            uint dispcnt = Register32(frame, y, engine, DispCnt);
            PrepareLine(frame, y);
            PrepareBackgrounds(frame, y, engine, dispcnt);
            PreparePalette(frame, y, engine);

            Array.Clear(s_layerPriority, 0, s_layerPriority.Length);

            int rowBase = y * 256;
            for (int bg = 0; bg < 4; bg++)
            {
                ref BgLine info = ref s_bgLine[bg];
                if (!info.Enabled)
                {
                    continue;
                }

                LastEnabledBgs++;
                PaintBackgroundLine(frame, y, engine, bg, ref info);
            }

            for (int x = 0; x < 256; x++)
            {
                uint best = 0;
                int bestPriority = 5;
                for (int bg = 0; bg < 4; bg++)
                {
                    int slot = (bg * 256) + x;
                    byte priority = s_layerPriority[slot];
                    if (priority == 0)
                    {
                        continue;
                    }

                    if (priority - 1 < bestPriority)
                    {
                        bestPriority = priority - 1;
                        best = s_layerColor[slot];
                    }
                }

                uint rgb = ToRgb(best);
                destination[rowBase + x] = rgb;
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
        EnsureThreadState();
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

            // 再往下追一层:图块数据本身能否读到、第一个像素的索引是多少。
            uint tileIndex = entry & 0x3FF;
            bool flipYTile = (entry & 0x800) != 0;
            int fyLine = (line + info.ScrollY) & 7;
            int row = flipYTile ? 7 - fyLine : fyLine;
            uint tileAddr = info.Palette256
                ? info.CharacterBase + tileIndex * 64 + (uint)(row * 8)
                : info.CharacterBase + tileIndex * 32 + (uint)(row * 4);
            uint tileWord = VramWordCached(frame, line, AreaEngineABG + (uint)engine, tileAddr);
            uint firstIndex = info.Palette256
                ? tileWord & 0xFF
                : (tileWord & 0xF);
            uint paletteEntry = firstIndex == 0 ? 0u : PaletteColor(frame, line, engine, firstIndex);
            text.Append($" tile@0x{tileAddr:X}=0x{tileWord:X8} idx0={firstIndex} pal=0x{paletteEntry:X4}");
        }

        return text.ToString();
    }

    /// <summary>Diagnostics: how many (enabled BG x pixel) slots were evaluated in the last compose call.</summary>
    public static int LastEnabledBgs { get; private set; }

    /// <summary>Diagnostics: painted (non-backdrop) pixels in the last compose call.</summary>
    public static int LastPainted { get; private set; }

    /// <summary>BG 平面的宽度约定:x = bg * 256 + 像素。</summary>
    public const int BgPlaneWidth = 1024;

    /// <summary>BG 平面的高度约定:y = engine * 192 + 扫描行。</summary>
    public const int BgPlaneHeight = 384;

    /// <summary>BG 平面里的"无 CPU 结果"哨兵:该层这一帧没有可用数据，着色器回落 VRAM 路径。</summary>
    public const uint BgPlaneInvalid = 0xFF000000u;

    /// <summary>诊断:最近一帧每个 (engine, bg) 的 BackgroundKind()，下标 = engine*4 + bg。</summary>
    public static readonly uint[] LastKinds = new uint[8];

    /// <summary>诊断:最近一帧两个引擎的 DISPCNT 低 8 位（含 mode 与 BG 总开关）。</summary>
    public static readonly uint[] LastDispControl = new uint[2];

    /// <summary>诊断:最近一帧有多少条"整行没画出一个像素"的层被标成"无 CPU 数据"（回落 VRAM）。</summary>
    public static int LastLineFallbacks { get; private set; }


    /// <summary>
    /// 诊断（第 33 轮":A 的 BG1/2/3 全透明"排查用）：把平面里的结果与**逐像素精确版**
    /// <see cref="TextPixel"/> 逐点对比，返回前若干处不一致。
    /// <para>
    /// 这是纯 CPU 自比对，不依赖 GPU、不依赖肉眼：如果两边一致，说明平面数据是对的，
    /// 问题在着色器取平面的下标；如果不一致，报告里的 (engine,bg,y,x,plane,exact) 直接指出错在哪。
    /// </para>
    /// </summary>
    public static string ComparePlaneAgainstExact(VideoFrame frame, uint[] planes, int maxReport = 6)
    {
        EnsureThreadState();
        var text = new System.Text.StringBuilder();
        int checkedPixels = 0;
        int mismatches = 0;
        int[] lines = [40, 96, 150];
        for (int engine = 0; engine < 2 && mismatches < maxReport; engine++)
        {
            foreach (int y in lines)
            {
                uint dispcnt = Register32(frame, y, engine, DispCnt);
                s_extendedPalette = (dispcnt & (1u << 30)) != 0;
                PrepareLine(frame, y);
                for (int bg = 0; bg < 4 && mismatches < maxReport; bg++)
                {
                    if ((dispcnt & (0x100u << bg)) == 0 || BackgroundKind(dispcnt, engine, bg) != KindText)
                    {
                        continue;
                    }

                    uint control = Register(frame, y, engine, Bg0Cnt + (uint)(bg * 2));
                    uint priority = (control & 3) + 1;
                    int planeBase = (((engine * 192) + y) * BgPlaneWidth) + (bg * 256);
                    for (int x = 0; x < 256 && mismatches < maxReport; x++)
                    {
                        uint expected = TextPixel(frame, y, engine, bg, control, x);
                        uint actual = planes[planeBase + x];
                        checkedPixels++;
                        bool ok;
                        if (actual == BgPlaneInvalid)
                        {
                            ok = true;   // 回落素材，不算错
                        }
                        else if (expected == Transparent)
                        {
                            ok = actual == 0;
                        }
                        else
                        {
                            ok = (actual & 0x7FFF) == expected && (actual >> 24) == priority;
                        }

                        if (!ok)
                        {
                            mismatches++;
                            text.Append($"\n  mismatch e{engine} bg{bg} y{y} x{x}: " +
                                        $"plane=0x{actual:X8} exact=0x{expected:X8} prio={priority}");
                        }
                    }
                }
            }
        }

        return $"plane-vs-exact: checked={checkedPixels} mismatches={mismatches}{text}";
    }

    private const uint Transparent = 0xFFFF_FFFFu;
    private const uint KindNone = 0;
    private const uint KindText = 1;
    private const uint KindAffine = 2;
    private const uint KindExtended = 3;
    private const uint KindLarge = 4;
    private const uint Kind3D = 5;

    /// <summary>
    /// 逐字移植自 <c>Frame.slang</c> 的 <c>BackgroundKind()</c>。
    /// 注意:BG0 = 3D 的条件是 <c>DISPCNT bit3</c> 或 <c>mode == 6</c>，**不是**"mode != 0"。
    /// </summary>
    private static uint BackgroundKind(uint dispcnt, int engine, int bg)
    {
        uint mode = dispcnt & 7;
        if (bg == 0 && engine == EngineA && ((dispcnt & 0x08) != 0 || mode == 6))
        {
            return Kind3D;
        }

        return mode switch
        {
            0 => KindText,
            1 => bg == 3 ? KindAffine : KindText,
            2 => bg >= 2 ? KindAffine : KindText,
            3 => bg == 3 ? KindExtended : KindText,
            4 => bg == 3 ? KindExtended : bg == 2 ? KindAffine : KindText,
            5 => bg >= 2 ? KindExtended : KindText,
            6 => bg == 2 ? KindLarge : KindNone,
            _ => KindNone,
        };
    }

    private static uint CharacterBase(VideoFrame frame, int line, int engine, uint control)
    {
        uint dispcnt = Register32(frame, line, engine, DispCnt);
        return ((control >> 2) & 0xF) * 0x4000 + (engine == EngineA ? ((dispcnt >> 24) & 7) * 0x10000 : 0);
    }

    private static uint ScreenBase(VideoFrame frame, int line, int engine, uint control)
    {
        uint dispcnt = Register32(frame, line, engine, DispCnt);
        return ((control >> 8) & 0x1F) * 0x800 + (engine == EngineA ? ((dispcnt >> 27) & 7) * 0x10000 : 0);
    }

    private static uint Vram8Exact(VideoFrame frame, int line, uint area, uint address) =>
        (VramWordUncached(frame, line, area, address) >> (int)((address & 3) * 8)) & 0xFF;

    private static uint Vram16Exact(VideoFrame frame, int line, uint area, uint address) =>
        (VramWordUncached(frame, line, area, address) >> (int)((address & 2) * 8)) & 0xFFFF;

    /// <summary>逐字移植自 <c>Frame.slang</c> 的 <c>TileColor256()</c>。</summary>
    private static uint TileColor256Exact(VideoFrame frame, int line, int engine, int bg, uint index, uint palette)
    {
        if (index == 0)
        {
            return Transparent;
        }

        if ((Register32(frame, line, engine, DispCnt) & (1u << 30)) == 0)
        {
            return PaletteColor(frame, line, engine, index);
        }

        uint control = Register(frame, line, engine, Bg0Cnt + (uint)(bg * 2));
        uint slot = bg < 2 && (control & 0x2000) != 0 ? (uint)(bg + 2) : (uint)bg;
        return Vram16Exact(frame, line, AreaEngineABGExtendedPalette + (uint)engine,
                           (slot * 0x1000 + palette * 256 + index) * 2) & 0x7FFF;
    }

    /// <summary>
    /// 逐字移植自 <c>Frame.slang</c> 的 <c>TextBackgroundPixel()</c>（只处理屏幕内 x，边距列由宿主 Supply() 负责）。
    /// 之所以整段重写而不复用本文件里那套"按图块跨度"的合成：那套的 block 偏移算错了
    /// （`blockX * 0x1000 + blockY * 0x800`），对 size==3 是 X/Y 互换、对 size 1/2 是多块布局错位，
    /// 大尺寸地图 BG 会整片错位 —— 这就是混合方案画面"明显坏了"的根因。
    /// </summary>
    private static uint TextPixel(VideoFrame frame, int line, int engine, int bg, uint control, int px)
    {
        uint area = AreaEngineABG + (uint)engine;
        uint characterBase = CharacterBase(frame, line, engine, control);
        uint screenBase = ScreenBase(frame, line, engine, control);
        uint size = control >> 14;
        int scrollX = (int)(Register(frame, line, engine, Bg0Hofs + (uint)(bg * 4)) & 0x1FF);
        int scrollY = (int)(Register(frame, line, engine, Bg0Vofs + (uint)(bg * 4)) & 0x1FF);

        uint x = (uint)(px + scrollX) & 0x1FF;
        uint y = (uint)(line + scrollY) & 0x1FF;
        uint blockX = (size & 1) != 0 ? (x >> 8) & 1 : 0;
        uint blockY = (size & 2) != 0 ? (y >> 8) & 1 : 0;
        uint block = size == 3 ? (blockY * 2) + blockX : blockX + blockY;
        uint entry = Vram16Exact(frame, line, area,
                                 screenBase + (block * 0x800) + ((((y >> 3) & 31) * 32) + ((x >> 3) & 31)) * 2);

        uint tile = entry & 0x3FF;
        uint tileX = (entry & 0x400) != 0 ? 7 - (x & 7) : x & 7;
        uint tileY = (entry & 0x800) != 0 ? 7 - (y & 7) : y & 7;

        if ((control & 0x80) != 0)
        {
            uint index = Vram8Exact(frame, line, area, characterBase + (tile * 64) + (tileY * 8) + tileX);
            return TileColor256Exact(frame, line, engine, bg, index, entry >> 12);
        }

        uint low = (Vram8Exact(frame, line, area, characterBase + (tile * 32) + (tileY * 4) + (tileX >> 1))
                    >> (int)((tileX & 1) * 4)) & 0xF;
        return low == 0 ? Transparent : PaletteColor(frame, line, engine, ((entry >> 12) * 16) + low);
    }

    /// <summary>
    /// 把两个引擎的 4 个 BG 层合成成一张"每层颜色 + 优先级"平面，供 GPU 端作为低成本的 BG 源。
    /// <para>
    /// 混合 2D 方案的由来(2026-12-14 实测,见 docs/ANDROID_PERF.md §9.2):2D 合成里 BG 取址链占约 2/3
    /// (≈67ms/140ms)，OBJ 只有 ≈17ms。所以只把 BG 交给 CPU，OBJ / 窗口 / 混合 / 3D 仍由 GPU 做，
    /// 分层逻辑完全不变，只把 <c>BackgroundPixel()</c> 换成一次图像取样。
    /// </para>
    /// <para>
    /// 打包格式(每 texel 一个 uint):低 15 位 = BGR555(与 shader 的 <c>Channels()</c> 同一域，
    /// 不要换成 6-bit RGB)，bit24..31 = 优先级 + 1(1..4 有效 / 0 透明)，
    /// <see cref="BgPlaneInvalid"/> 表示这一层没有 CPU 结果。
    /// </para>
    /// <para>
    /// 只在文字模式(模式 0)的 BG 上产出结果:仿射 / 位图 / 扩展调色板之外的复杂路径、
    /// 以及模式 1~6 下作为 3D 层的 BG0，都留空让着色器自己处理（它比这里完整）。
    /// </para>
    /// </summary>
    public static void ComposeBgPlanes(VideoFrame frame, Span<uint> destination)
    {
        EnsureThreadState();
        LastLineFallbacks = 0;
        ComposeEngine(frame, 0, destination);
        ComposeEngine(frame, 1, destination);
    }

    /// <summary>合成一个引擎的 4 个 BG 层到 destination 中该引擎的 192 行区域。</summary>
    public static void ComposeEngine(VideoFrame frame, int engine, Span<uint> destination)
    {
        EnsureThreadState();
        if (destination.Length < BgPlaneWidth * BgPlaneHeight)
        {
            return;
        }

        int engineBase = engine * 192 * BgPlaneWidth;
        for (int y = 0; y < 192; y++)
            {
                int rowBase = engineBase + y * BgPlaneWidth;
                uint dispcnt = Register32(frame, y, engine, DispCnt);
                LastDispControl[engine] = dispcnt & 0xFF;
                for (int kindIndex = 0; kindIndex < 4; kindIndex++)
                {
                    LastKinds[(engine * 4) + kindIndex] =
                        (dispcnt & (0x100u << kindIndex)) == 0 ? 0 : BackgroundKind(dispcnt, engine, kindIndex);
                }

                s_extendedPalette = (dispcnt & (1u << 30)) != 0;
                for (int bg = 0; bg < 4; bg++)
                {
                    if ((dispcnt & (0x100u << bg)) == 0 || BackgroundKind(dispcnt, engine, bg) != KindText)
                    {
                        destination.Slice(rowBase + (bg * 256), 256).Fill(BgPlaneInvalid);
                    }
                    else
                    {
                        // 只清零实际启用的文字 BG 层；非文字层已填 Invalid，不需要先整行 Clear。
                        destination.Slice(rowBase + (bg * 256), 256).Clear();
                    }
                }
                // 9-bank 目录按行解析一次（与着色器的 PrepareVram 同构），之后每次取址只做数组查表。
                PrepareLine(frame, y);
                // 主调色板 256 条按行预取一次（每行 128 次字读取），供 16 色与 256 色基础路径复用；
                // 逐像素去读 VRAM 的话这里是最大的一笔开销。
                PreparePalette(frame, y, engine);

                for (int bg = 0; bg < 4; bg++)
                {
                    // BG 总开关 + 只要文字 BG（仿射/位图/扩展/大型 BG 由着色器自己处理，它更完整）。
                    if ((dispcnt & (0x100u << bg)) == 0 || BackgroundKind(dispcnt, engine, bg) != KindText)
                    {
                        continue;
                    }

                    uint control = Register(frame, y, engine, Bg0Cnt + (uint)(bg * 2));
                    uint priority = (control & 3) + 1;
                    int planeBase = rowBase + (bg * 256);
                    int painted = 0;

                    // ---- 每行只算一次的量（逐像素重算曾是 75~131ms 的主因之一） ----
                    uint area = AreaEngineABG + (uint)engine;
                    uint characterBase = CharacterBase(frame, y, engine, control);
                    uint screenBase = ScreenBase(frame, y, engine, control);
                    uint size = control >> 14;
                    bool palette256 = (control & 0x80) != 0;
                    bool extendedPalette = s_extendedPalette;
                    int scrollX = (int)(Register(frame, y, engine, Bg0Hofs + (uint)(bg * 4)) & 0x1FF);
                    int scrollY = (int)(Register(frame, y, engine, Bg0Vofs + (uint)(bg * 4)) & 0x1FF);
                    uint mapY = (uint)(y + scrollY) & 0x1FF;
                    uint blockY = (size & 2) != 0 ? (mapY >> 8) & 1 : 0;
                    uint tileRow = (mapY >> 3) & 31;
                    uint tileYInTile = mapY & 7;
                    // 扩展调色板的 slot 只跟 BG 编号与 BGxCNT bit13 有关
                    uint extendedSlot = bg < 2 && (control & 0x2000) != 0 ? (uint)(bg + 2) : (uint)bg;

                    // ---- 按图块跨度渲染：同一个图块的 8 个像素共享一次图块表读取 ----
                    int screenX = -(scrollX & 7);
                    while (screenX < 256)
                    {
                        int count = Math.Min(8, 256 - Math.Max(screenX, 0));
                        if (count <= 0)
                        {
                            break;
                        }

                        uint mapX = (uint)(screenX + scrollX) & 0x1FF;
                        uint blockX = (size & 1) != 0 ? (mapX >> 8) & 1 : 0;
                        uint block = size == 3 ? (blockY * 2) + blockX : blockX + blockY;
                        uint entry = Vram16Prepared(frame, y, area,
                                                 screenBase + (block * 0x800) + ((tileRow * 32) + ((mapX >> 3) & 31)) * 2);

                        uint tile = entry & 0x3FF;
                        bool flipX = (entry & 0x400) != 0;
                        bool flipY = (entry & 0x800) != 0;
                        uint tileY = flipY ? 7 - tileYInTile : tileYInTile;
                        uint paletteBank = entry >> 12;
                        int i0 = Math.Max(0, -screenX);

                        if (palette256)
                        {
                            uint addr = characterBase + (tile * 64) + (tileY * 8);
                            uint low = VramWordPrepared(frame, y, area, addr);
                            uint high = VramWordPrepared(frame, y, area, addr + 4);
                            if ((low | high) != 0)
                            {
                                uint extArea = AreaEngineABGExtendedPalette + (uint)engine;
                                uint extBase = (extendedSlot * 0x1000) + (paletteBank * 256);
                                for (int i = i0; i < count; i++)
                                {
                                    uint fx = flipX ? (uint)(7 - i) : (uint)i;
                                    uint index = fx < 4
                                        ? (low >> (int)(fx * 8)) & 0xFF
                                        : (high >> (int)((fx - 4) * 8)) & 0xFF;
                                    if (index == 0)
                                    {
                                        continue;
                                    }

                                    uint color = extendedPalette
                                        ? Vram16Prepared(frame, y, extArea, (extBase + index) * 2) & 0x7FFF
                                        : s_palette[index];
                                    destination[planeBase + screenX + i] = color | (priority << 24);
                                    painted++;
                                }
                            }
                        }
                        else
                        {
                            uint word = VramWordPrepared(frame, y, area, characterBase + (tile * 32) + (tileY * 4));
                            if (word != 0)
                            {
                                uint palBase = paletteBank * 16;
                                for (int i = i0; i < count; i++)
                                {
                                    uint fx = flipX ? (uint)(7 - i) : (uint)i;
                                    uint packed = (word >> (int)((fx >> 1) * 8)) & 0xFF;
                                    uint index = (fx & 1) == 0 ? packed & 0xF : packed >> 4;
                                    if (index == 0)
                                    {
                                        continue;
                                    }

                                    destination[planeBase + screenX + i] =
                                        s_palette[(palBase + index) & 0xFF] | (priority << 24);
                                    painted++;
                                }
                            }
                        }

                        screenX += count;
                    }

                    // 注意:这里不再因为 painted==0 就把整层标成 BgPlaneInvalid。
                    // 实测引擎 A 的 BG1/2/3 在很多场景里就是整层透明的文字 BG(每帧 576 行/层回落),
                    // 把它们标 Invalid 会让着色器回落到整条 VRAM 取址链 —— 135ms 的 BG 成本全保留,
                    // 混合方案等于没做。既然"整行透明"本身就是有效结果,就应该当成透明(平面里是 0)。
                }
        }
    }
}
