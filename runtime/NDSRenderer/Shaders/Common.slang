static const uint Lines = 192;
static const uint WordsPerLine = 70;
static const uint EngineWords = 33;
static const uint ReferencePointsWord = 28;
static const uint ActiveWindowsWord = 32;
static const uint VRAMCNTWord = 66;
static const uint POWCNT1Word = 69;

static const uint LayoutOfLineStart = Lines * WordsPerLine;
static const uint ObjectLinesStart = LayoutOfLineStart + Lines;
static const uint ObjectGroups = 4;
static const uint SuppliedColumnsStart = ObjectLinesStart + Lines * 2 * ObjectGroups;
static const uint MarginColumnsPerSide = 12;
static const uint MarginRows = 32;
static const uint MarginTilesStart = SuppliedColumnsStart + 2 * 4;
static const uint MarginWindowsStart = MarginTilesStart + 2 * 4 * 2 * MarginColumnsPerSide * MarginRows / 2;
static const uint NoMarginWindow = 0x80008000;
static const uint InsetsStart = MarginWindowsStart + 2 * 2 * Lines;
static const uint MaxInsets = 4;
static const uint InsetWords = 8;
static const uint InsetCountWord = InsetsStart;
static const uint HiddenLayersStart = InsetsStart + 1;
static const uint CoveredLayersStart = InsetsStart + 3;
static const uint InsetListStart = InsetsStart + 5;
static const uint RenderingStart = InsetListStart + MaxInsets * InsetWords;
static const uint DISP3DCNTWord = RenderingStart;
static const uint PolygonCountWord = RenderingStart + 1;
static const uint PolygonsStartWord = RenderingStart + 2;
static const uint MarginPolygonCountWord = RenderingStart + 3;
static const uint MarginPolygonsStartWord = RenderingStart + 4;
static const uint ControlRegistersStart = RenderingStart + 5;
static const uint ControlRegistersWords = 0x90 / 4;
static const uint CopiesStartWord = ControlRegistersStart + ControlRegistersWords;
static const uint LayoutsStart = CopiesStartWord + 1;
static const uint VideoMemoryKilobytes = 660;
static const uint PalettesKilobyte = 656;
static const uint OAMKilobyte = 658;
static const uint WordsPerKilobyte = 0x400 / 4;

// 3D 内部渲染分辨率(IR)。scale3D == 1 时与原版 256x192 完全一致。
static const uint NativeWidth3D = 256;
static const uint LayersPerWindow = 7;
static const uint ScreenWindow = 0;
static const uint LeftWindow = 1;
static const uint RightWindow = 2;
static const int WindowOrigins[3] = { 0, -256, 256 };

struct DrawParameters
{
    uint scale;
    uint margin;
    uint sizing;
    uint window;
    uint scroll;
    // 3D 内部渲染倍率:1 / 2 / 4。0 视作 1,避免未初始化的 push constant 造成除零。
    uint scale3D;
    // 运行期诊断开关(默认 0):bit0 = 让 VRAMWord 直接返回 0。配合冻结场景可在不重建的前提下
    // 精确归因"VRAM 取址链占 DrawFrame 多少"。
    uint debugFlags;
    // DISPCAPCNT GPU 捕获槽位掩码:bit (bank * 4 + (offset >> 15)) 为 1 时从 vramCapture 读取。
    uint captureMask;
    // 当前帧触发的 DISPCAPCNT 寄存器值(仅 CaptureDisplay compute pass 使用)。
    uint captureCnt;
    uint nameTint;
};

[[vk::push_constant]]
ConstantBuffer<DrawParameters> parameters;

// 下面这批派生量必须由同一处计算,保证 3 个窗口 x 7 层下标永远一致。
uint Scale3D() { return parameters.scale3D < 1u ? 1u : parameters.scale3D; }
uint Width3D() { return NativeWidth3D * Scale3D(); }
uint Lines3D() { return Lines * Scale3D(); }
uint BufferSize3D() { return Width3D() * Lines3D(); }
uint ColorLayers() { return 0; }
uint DepthLayers() { return 2 * BufferSize3D(); }
uint AttributeLayers() { return 4 * BufferSize3D(); }
uint Output3D() { return 6 * BufferSize3D(); }
uint WindowSize3D() { return LayersPerWindow * BufferSize3D(); }

int WindowOrigin3D(uint window)
{
    if (window == LeftWindow) return -int(Width3D());
    if (window == RightWindow) return int(Width3D());
    return 0;
}

[[vk::binding(0, 0)]]
StructuredBuffer<uint> frame;

[[vk::binding(1, 0)]]
[[vk::image_format("rgba8")]]
RWTexture2D<float4> output;

[[vk::binding(2, 0)]]
RWStructuredBuffer<uint> rendering;

// 混合 2D 方案(debugFlags bit3 = 8):宿主 CPU 预先合成好的 BG 平面。
// x = bg * 256 + 像素，y = engine * 192 + 行；每个 texel 低 15 位是 BGR555，
// bit24..31 是优先级+1(1..4 有效 / 0 透明 / 0xFF = 这一层没有 CPU 结果，回落 VRAM 路径)。
// 动机:实测 BG 取址链占 2D 合成约 2/3(≈67ms/140ms)，而 OBJ 只有 ≈17ms，
// 所以只把 BG 搬到 CPU、把 OBJ/窗口/混合/3D 留给 GPU，分层逻辑完全不动。
[[vk::binding(4, 0)]]
StructuredBuffer<uint> bgPlanes;

// 诊断记录区(debugFlags bit7 = 128):BG 快速路径与原始 VRAM 路径不一致时追加一条记录。
// [0] = 已记录条数(InterlockedAdd)，随后每条 8 个字：window, line, engine, bg, x, fast, slow, kind。
[[vk::binding(5, 0)]]
RWStructuredBuffer<uint> diagRecords;

static const uint DiagRecordWords = 8;
static const uint DiagMaxRecords = 24;

static const uint BgPlaneInvalid = 0xFF000000u;

[[vk::binding(6, 0)]]
RWStructuredBuffer<uint> vramCapture;

static const uint NotMapped = 0xFFFFFFFF;

static const uint EngineABG = 0;
static const uint EngineAOBJ = 2;
static const uint EngineABGExtendedPalette = 4;
static const uint EngineAOBJExtendedPalette = 6;
static const uint Texture = 8;
static const uint TexturePalette = 9;
static const uint AreaMasks[10] = { 0x7FFFF, 0x1FFFF, 0x3FFFF, 0x1FFFF, 0x7FFF, 0x7FFF, 0x1FFF, 0x1FFF, 0x7FFFF, 0x1FFFF };

static const uint BankA = 0;
static const uint BankB = 1;
static const uint BankC = 2;
static const uint BankD = 3;
static const uint BankE = 4;
static const uint BankF = 5;
static const uint BankG = 6;
static const uint BankH = 7;
static const uint BankI = 8;
static const uint Banks = 9;
static const uint BankOffsets[9] = { 0x00000, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000 };
static const uint BankSizes[9] = { 0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000, 0x8000, 0x4000 };
static const uint MSTMasks[9] = { 3, 3, 7, 7, 7, 7, 7, 3, 3 };

#if defined(MM3_OPT_WITH_NOINLINE)
#define MM3_NOINL [noinline]
#else
#if MM3_INLINE_SCREENCOLOR
// 实验:只把 ScreenColor（每像素一次的分层循环入口）放开内联，其余上层函数保持 noinline。
#define MM3_INL_SCREEN [ForceInline]
#else
#define MM3_INL_SCREEN MM3_NOINL
#endif

#define MM3_NOINL
#endif

// Adreno 6xx rejects the fully optimized (-O1) variants: everything gets inlined and the shader exceeds the
// driver's register budget ("No spillable register?"). -O0 accepts them but disables inlining entirely, and the
// VRAM access chain (VRAMWord -> 9x BankStart -> BankWord -> VideoMemoryWord -> LineWord) then costs ~200 real
// function calls per pixel. So the build selects a per-shader inlining level: the rasterizer can take the whole
// chain (level 3), DrawFrame only the cheap leaves (level 1).
#ifndef MM3_INLINE_LEVEL
#define MM3_INLINE_LEVEL 0
#endif
#if MM3_INLINE_LEVEL >= 1
#define MM3_INL_TINY [ForceInline]
#else
#define MM3_INL_TINY
#endif
#if MM3_INLINE_LEVEL >= 2
#define MM3_INL_MID [ForceInline]
#else
#define MM3_INL_MID
#endif
#if MM3_INLINE_LEVEL >= 3
#define MM3_INL_BIG [ForceInline]
#else
#define MM3_INL_BIG
#endif
MM3_INL_TINY uint LineWord(uint line, uint word)
{
    return frame[line * WordsPerLine + word];
}

MM3_INL_TINY uint Register(uint line, uint engine, uint offset)
{
    return (LineWord(line, engine * EngineWords + (offset >> 2)) >> ((offset & 2) * 8)) & 0xFFFF;
}

MM3_INL_TINY uint Register32(uint line, uint engine, uint offset)
{
    return LineWord(line, engine * EngineWords + (offset >> 2));
}

MM3_INL_TINY int ReferencePoint(uint line, uint engine, uint index)
{
    return int(LineWord(line, engine * EngineWords + ReferencePointsWord + index));
}

// VRAMCNT is a per-line snapshot that BankStart() reads nine times per VRAMWord() call, and VRAMWord() runs several
// times per pixel. Each of those reads was an independent uncoalesced fetch from the big frame buffer, which profiling
// showed to be ~95% of DrawFrame's GPU time (stubbing VRAMWord took present from 9 fps to 110 fps). Cache the nine
// bytes in registers once per invocation instead, keyed by line: callers that ask for a different line (the engine
// join line at Lines-1) transparently fall back to the direct read.
static uint g_vramCntLine = 0xFFFFFFFFu;
static uint g_vramCnt[9];
static uint g_vramLayout;
static uint g_vramCopiesBase;

MM3_INL_TINY void PrepareVram(uint line)
{
    if (line == g_vramCntLine)
    {
        return;
    }

    uint base = VRAMCNTWord;
    [unroll]
    for (uint i = 0; i < 9; i++)
    {
        g_vramCnt[i] = (LineWord(line, base + i / 4) >> ((i & 3) * 8)) & 0xFF;
    }

    g_vramLayout = frame[LayoutOfLineStart + line];
    g_vramCopiesBase = frame[CopiesStartWord];
    g_vramCntLine = line;
}

MM3_INL_TINY uint VRAMCNT(uint line, uint bank)
{
    if (line == g_vramCntLine)
    {
        return g_vramCnt[bank];
    }

    return (LineWord(line, VRAMCNTWord + bank / 4) >> ((bank & 3) * 8)) & 0xFF;
}

MM3_INL_MID uint VideoMemoryWord(uint line, uint kilobyte, uint word)
{
#ifdef MM3_DEBUG_NO_VRAM_READ
    // 仅测时:保留 BankStart/9-bank 循环的全部 ALU,只去掉最后那次 frame 随机读。
    return 0u;
#endif
    uint layout = line == g_vramCntLine ? g_vramLayout : frame[LayoutOfLineStart + line];
    uint entry = LayoutsStart + layout * (VideoMemoryKilobytes / 2) + kilobyte / 2;
    uint copy = (frame[entry] >> ((kilobyte & 1) * 16)) & 0xFFFF;
    uint copiesBase = line == g_vramCntLine ? g_vramCopiesBase : frame[CopiesStartWord];
    return frame[copiesBase + copy * WordsPerKilobyte + word];
}

MM3_INL_MID uint BankWord(uint line, uint bank, uint offset)
{
    if (bank <= BankD)
    {
        uint slot = bank * 4u + (offset >> 15);
        if ((parameters.captureMask & (1u << slot)) != 0u)
        {
            return vramCapture[bank * 0x8000u + (offset >> 2)];
        }
    }

    uint address = BankOffsets[bank] + offset;
    return VideoMemoryWord(line, address >> 10, (address & 0x3FF) >> 2);
}

MM3_INL_BIG uint BankStart(uint line, uint bank, uint area)
{
    uint control = VRAMCNT(line, bank);
    if ((control & 0x80) == 0)
    {
        return NotMapped;
    }

    uint mst = control & MSTMasks[bank];
    uint offset = (control >> 3) & 3;
    uint smallBankOffset = 0x4000 * (offset & 1) + 0x10000 * (offset >> 1);
    bool isSmallBank = bank == BankF || bank == BankG;
    switch (area)
    {
        case EngineABG:
            if (mst == 1 && bank <= BankD) return 0x20000 * offset;
            if (mst == 1 && bank == BankE) return 0;
            if (mst == 1 && isSmallBank) return smallBankOffset;
            return NotMapped;
        case EngineABG + 1:
            if (mst == 4 && bank == BankC) return 0;
            if (mst == 1 && bank == BankH) return 0;
            if (mst == 1 && bank == BankI) return 0x8000;
            return NotMapped;
        case EngineAOBJ:
            if (mst == 2 && (bank == BankA || bank == BankB)) return 0x20000 * (offset & 1);
            if (mst == 2 && bank == BankE) return 0;
            if (mst == 2 && isSmallBank) return smallBankOffset;
            return NotMapped;
        case EngineAOBJ + 1:
            if (mst == 4 && bank == BankD) return 0;
            if (mst == 2 && bank == BankI) return 0;
            return NotMapped;
        case EngineABGExtendedPalette:
            if (mst == 4 && bank == BankE) return 0;
            if (mst == 4 && isSmallBank) return 0x4000 * (offset & 1);
            return NotMapped;
        case EngineABGExtendedPalette + 1:
            return mst == 2 && bank == BankH ? 0 : NotMapped;
        case EngineAOBJExtendedPalette:
            return mst == 5 && isSmallBank ? 0 : NotMapped;
        case EngineAOBJExtendedPalette + 1:
            return mst == 3 && bank == BankI ? 0 : NotMapped;
        case Texture:
            return mst == 3 && bank <= BankD ? 0x20000 * offset : NotMapped;
        case TexturePalette:
            if (mst == 3 && bank == BankE) return 0;
            if (mst == 3 && isSmallBank) return 0x4000 * ((offset & 1) + (offset >> 1) * 4);
            return NotMapped;
        default:
            return NotMapped;
    }
}

MM3_INL_BIG uint VRAMWord(uint line, uint area, uint address)
{
#ifdef MM3_DEBUG_NO_VRAM
    return 0;
#endif
    if ((parameters.debugFlags & 1u) != 0)
    {
        return 0;   // 运行期诊断:关掉所有 VRAM 读（冻结场景 A/B 用）。
    }
    address &= AreaMasks[area];
    uint value = 0;
#if MM3_FLAT_VRAM
    // 手工展平:把 BankStart 的分支直接写在循环里，代价是每次 VRAMWord 少 9 次函数调用。
    // Adreno 只能吃 -O0，函数调用是主要开销；展开后只有 1 次调用（VRAMWord 自己）。
    uint layout = line == g_vramCntLine ? g_vramLayout : frame[LayoutOfLineStart + line];
    uint copiesBase = line == g_vramCntLine ? g_vramCopiesBase : frame[CopiesStartWord];
    [unroll]
    for (uint bank = 0; bank < Banks; bank++)
    {
        uint control = line == g_vramCntLine ? g_vramCnt[bank]
                                             : (LineWord(line, VRAMCNTWord + bank / 4) >> ((bank & 3) * 8)) & 0xFF;
        if ((control & 0x80) == 0)
        {
            continue;
        }

        uint mst = control & MSTMasks[bank];
        uint offset = (control >> 3) & 3;
        uint smallBankOffset = 0x4000 * (offset & 1) + 0x10000 * (offset >> 1);
        bool isSmallBank = bank == BankF || bank == BankG;
        uint start = NotMapped;
        switch (area)
        {
            case EngineABG:
                if (mst == 1 && bank <= BankD) start = 0x20000 * offset;
                else if (mst == 1 && bank == BankE) start = 0;
                else if (mst == 1 && isSmallBank) start = smallBankOffset;
                break;
            case EngineABG + 1:
                if (mst == 4 && bank == BankC) start = 0;
                else if (mst == 1 && bank == BankH) start = 0;
                else if (mst == 1 && bank == BankI) start = 0x8000;
                break;
            case EngineAOBJ:
                if (mst == 2 && (bank == BankA || bank == BankB)) start = 0x20000 * (offset & 1);
                else if (mst == 2 && bank == BankE) start = 0;
                else if (mst == 2 && isSmallBank) start = smallBankOffset;
                break;
            case EngineAOBJ + 1:
                if (mst == 4 && bank == BankD) start = 0;
                else if (mst == 2 && bank == BankI) start = 0;
                break;
            case EngineABGExtendedPalette:
                if (mst == 4 && bank == BankE) start = 0;
                else if (mst == 4 && isSmallBank) start = 0x4000 * (offset & 1);
                break;
            case EngineABGExtendedPalette + 1:
                if (mst == 2 && bank == BankH) start = 0;
                break;
            case EngineAOBJExtendedPalette:
                if (mst == 5 && isSmallBank) start = 0;
                break;
            case EngineAOBJExtendedPalette + 1:
                if (mst == 3 && bank == BankI) start = 0;
                break;
            case Texture:
                if (mst == 3 && bank <= BankD) start = 0x20000 * offset;
                break;
            case TexturePalette:
                if (mst == 3 && bank == BankE) start = 0;
                else if (mst == 3 && isSmallBank) start = 0x4000 * ((offset & 1) + (offset >> 1) * 4);
                break;
            default:
                break;
        }

        if (start != NotMapped && address - start < BankSizes[bank])
        {
            // BankWord/VideoMemoryWord 已在档 2 被内联，这里直接写展开形式，避免再回落到调用。
            uint vramAddress = BankOffsets[bank] + ((address - start) & ~3u);
            uint kilobyte = vramAddress >> 10;
            uint entry = LayoutsStart + layout * (VideoMemoryKilobytes / 2) + kilobyte / 2;
            uint copy = (frame[entry] >> ((kilobyte & 1) * 16)) & 0xFFFF;
            value |= frame[copiesBase + copy * WordsPerKilobyte + ((vramAddress & 0x3FF) >> 2)];
        }
    }
#else
    for (uint bank = 0; bank < Banks; bank++)
    {
        uint start = BankStart(line, bank, area);
        if (start != NotMapped && address - start < BankSizes[bank])
        {
            value |= BankWord(line, bank, (address - start) & ~3u);
        }
    }
#endif

    return value;
}

MM3_INL_BIG uint VRAM8(uint line, uint area, uint address)
{
    return (VRAMWord(line, area, address) >> ((address & 3) * 8)) & 0xFF;
}

MM3_INL_BIG uint VRAM16(uint line, uint area, uint address)
{
    return (VRAMWord(line, area, address) >> ((address & 2) * 8)) & 0xFFFF;
}

MM3_INL_TINY int SignExtend(uint value, uint bits)
{
    return int(value << (32 - bits)) >> (32 - bits);
}

MM3_INL_TINY int Modulo(int value, uint divisor)
{
    return int(uint(value % int(divisor) + int(divisor)) % divisor);
}
