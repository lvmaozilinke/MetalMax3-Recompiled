#include "Common.slang"

static const uint DISPCNT = 0x00;
static const uint BG0CNT = 0x08;
static const uint BG0HOFS = 0x10;
static const uint BG0VOFS = 0x12;
static const uint BG2PA = 0x20;
static const uint WIN0H = 0x40;
static const uint WININ = 0x48;
static const uint WINOUT = 0x4A;
static const uint MOSAIC = 0x4C;
static const uint BLDCNT = 0x50;
static const uint BLDALPHA = 0x52;
static const uint BLDY = 0x54;
static const uint MASTER_BRIGHT = 0x6C;

static const uint BothLCDsEnable = 1u << 0;
static const uint DisplaySwap = 1u << 15;
static const uint EnginePower[2] = { 1u << 1, 1u << 9 };

static const uint EngineA = 0;
static const uint EngineB = 1;

static const uint SizingEven = 0;
static const uint SizingTopOnly = 1;
static const uint SizingScrolled = 4;
static const uint SizingCropped = 5;

static const uint LayerOBJ = 4;
static const uint LayerBackdrop = 5;
static const uint WindowEffects = 1u << 5;

static const uint Transparent = 0xFFFFFFFF;

uint PaletteColor(uint line, uint engine, uint index)
{
    return (VideoMemoryWord(line, PalettesKilobyte + engine, index >> 1) >> ((index & 1) * 16)) & 0x7FFF;
}

uint ExtendedPaletteColor(uint line, uint area, uint index)
{
    return VRAM16(line, area, index * 2) & 0x7FFF;
}

uint OAM16(uint line, uint engine, uint address)
{
    return (VideoMemoryWord(line, OAMKilobyte + engine, (address & 0x3FF) >> 2) >> ((address & 2) * 8)) & 0xFFFF;
}

uint ObjectsOnLine(uint line, uint engine, uint group)
{
    return frame[ObjectLinesStart + (line * 2 + engine) * ObjectGroups + group];
}

bool IsPastScreen(int x)
{
    return x < 0 || x >= 256;
}

uint SuppliedColumns(uint engine, uint bg)
{
    return frame[SuppliedColumnsStart + engine * 4 + bg];
}

uint MarginWindow(uint engine, uint window, uint line)
{
    return frame[MarginWindowsStart + (engine * 2 + window) * Lines + line];
}

uint MarginEntry(uint engine, uint bg, int column, int row)
{
    uint index = column <= 0 ? uint(-column) : uint(column - 32) + MarginColumnsPerSide;
    if (index >= 2 * MarginColumnsPerSide || (SuppliedColumns(engine, bg) & (1u << index)) == 0 || row < 0 || row >= int(MarginRows))
    {
        return Transparent;
    }

    uint entry = ((engine * 4 + bg) * 2 * MarginColumnsPerSide + index) * MarginRows + uint(row);
    return (frame[MarginTilesStart + (entry >> 1)] >> ((entry & 1) * 16)) & 0xFFFF;
}

uint CharacterBase(uint line, uint engine, uint control)
{
    uint dispcnt = Register32(line, engine, DISPCNT);
    return ((control >> 2) & 0xF) * 0x4000 + (engine == EngineA ? ((dispcnt >> 24) & 7) * 0x10000 : 0);
}

uint ScreenBase(uint line, uint engine, uint control)
{
    uint dispcnt = Register32(line, engine, DISPCNT);
    return ((control >> 8) & 0x1F) * 0x800 + (engine == EngineA ? ((dispcnt >> 27) & 7) * 0x10000 : 0);
}


bool Wrap(inout int2 texel, int2 size, uint control)
{
    if ((control & 0x2000) != 0)
    {
        texel = int2(Modulo(texel.x, uint(size.x)), Modulo(texel.y, uint(size.y)));
        return true;
    }

    return texel.x >= 0 && texel.x < size.x && texel.y >= 0 && texel.y < size.y;
}

static const uint KindNone = 0;
static const uint KindText = 1;
static const uint KindAffine = 2;
static const uint KindExtended = 3;
static const uint KindLarge = 4;
static const uint Kind3D = 5;

static const uint BitmapWidths[4] = { 128, 256, 512, 512 };
static const uint BitmapHeights[4] = { 128, 256, 256, 512 };


uint BackgroundKind(uint line, uint engine, uint bg)
{
    uint dispcnt = Register32(line, engine, DISPCNT);
    uint mode = dispcnt & 7;
    if (bg == 0 && engine == EngineA && ((dispcnt & 0x08) != 0 || mode == 6))
    {
        return Kind3D;
    }

    switch (mode)
    {
        case 0: return KindText;
        case 1: return bg == 3 ? KindAffine : KindText;
        case 2: return bg >= 2 ? KindAffine : KindText;
        case 3: return bg == 3 ? KindExtended : KindText;
        case 4: return bg == 3 ? KindExtended : bg == 2 ? KindAffine : KindText;
        case 5: return bg >= 2 ? KindExtended : KindText;
        case 6: return bg == 2 ? KindLarge : KindNone;
        default: return KindNone;
    }
}

uint TileColor256(uint line, uint engine, uint bg, uint index, uint palette)
{
    if (index == 0)
    {
        return Transparent;
    }

    if ((Register32(line, engine, DISPCNT) & (1u << 30)) == 0)
    {
        return PaletteColor(line, engine, index);
    }

    uint control = Register(line, engine, BG0CNT + bg * 2);
    uint slot = bg < 2 && (control & 0x2000) != 0 ? bg + 2 : bg;
    return ExtendedPaletteColor(line, EngineABGExtendedPalette + engine, slot * 0x1000 + palette * 256 + index);
}

MM3_NOINL uint BackgroundPixel(uint line, uint engine, uint bg, uint kind, int x)
{
    if (IsPastScreen(x))
    {
        if (kind != KindText)
        {
            return Transparent;
        }

        uint textControl = Register(line, engine, BG0CNT + bg * 2);
        uint textArea = EngineABG + engine;
        uint characterBase = CharacterBase(line, engine, textControl);
        int scrollX = int(Register(line, engine, BG0HOFS + bg * 4) & 0x1FF);
        int scrollY = int(Register(line, engine, BG0VOFS + bg * 4) & 0x1FF);
        int mapX = x + scrollX;
        int mapY = int(line) + scrollY;
        uint entry = MarginEntry(engine, bg, (mapX >> 3) - (scrollX >> 3), (mapY >> 3) - (scrollY >> 3));
        if (entry == Transparent)
        {
            return Transparent;
        }

        uint tx = uint(mapX) & 0x1FF;
        uint ty = uint(mapY) & 0x1FF;
        uint tile = entry & 0x3FF;
        uint tileX = (entry & 0x400) != 0 ? 7 - (tx & 7) : tx & 7;
        uint tileY = (entry & 0x800) != 0 ? 7 - (ty & 7) : ty & 7;
        if ((textControl & 0x80) != 0)
        {
            return TileColor256(line, engine, bg, VRAM8(line, textArea, characterBase + tile * 64 + tileY * 8 + tileX), entry >> 12);
        }

        uint index = (VRAM8(line, textArea, characterBase + tile * 32 + tileY * 4 + (tileX >> 1)) >> ((tileX & 1) * 4)) & 0xF;
        return index == 0 ? Transparent : PaletteColor(line, engine, (entry >> 12) * 16 + index);
    }

    uint packed = bgPlanes[((engine * 192u + line) * 1024u) + (bg * 256u) + uint(x)];
    uint alpha = packed >> 24;
    return alpha == 0 ? Transparent : (packed & 0x7FFFu);
}

struct ObjectPixel
{
    uint color;
    uint priority;
    bool isSemiTransparent;
    uint bitmapAlpha;
    bool isInObjectWindow;
};

ObjectPixel NoObject()
{
    ObjectPixel none;
    none.color = Transparent;
    none.priority = 4;
    none.isSemiTransparent = false;
    none.bitmapAlpha = 0;
    none.isInObjectWindow = false;
    return none;
}

ObjectPixel UnpackObject(uint packed)
{
    if ((packed & (1u << 31)) == 0)
    {
        return NoObject();
    }
    ObjectPixel p;
    p.color = packed & 0x7FFFu;
    p.priority = (packed >> 15) & 7u;
    p.isSemiTransparent = ((packed >> 18) & 1u) != 0;
    p.bitmapAlpha = (packed >> 19) & 0x1Fu;
    p.isInObjectWindow = ((packed >> 24) & 1u) != 0;
    return p;
}

ObjectPixel ObjectPixelAt(uint line, uint engine, int x)
{
    return NoObject();
}

ObjectPixel ObjectPixelAt(uint line, uint engine, int x, int objectLine, bool startsOnScreen, bool continues)
{
    return NoObject();
}

bool IsInsideSpan(int x, int left, int right)
{
    return left <= right ? x >= left && x < right : x >= left || x < right;
}

bool IsInsideWindow(uint line, uint engine, uint window, int x)
{
    if ((LineWord(line, engine * EngineWords + ActiveWindowsWord) & (1u << window)) == 0)
    {
        return false;
    }

    int origX = x;
    bool isMargin = IsPastScreen(x);
    if (isMargin)
    {
        uint edges = MarginWindow(engine, window, line);
        if (edges != NoMarginWindow)
        {
            return IsInsideSpan(x, SignExtend(edges & 0xFFFF, 16), SignExtend(edges >> 16, 16));
        }
    }

    uint horizontal = Register(line, engine, WIN0H + window * 2);
    int x1 = int(horizontal >> 8);
    int x2 = int(horizontal & 0xFF);
    if (x1 == 0 && x2 == 0)
    {
        return false;
    }

    if (x2 == 0 || x1 > x2)
    {
        x2 = 256;
    }

    // 16:9 边距窗口判定的对称性:WIN0H 比全屏略窄时(如 [8,248] 或 [0,255]),过去 clamp 到
    // 0/255 会把左右边距判进 WINOUT(触发暗化/半透明滤镜或丢层),而中心 4:3 却在 WININ。
    // 按库的约定"窗口在屏边原样延续":左边界贴屏左就给整条左边距、右边界贴屏右就给整条右边距。
    if (isMargin)
    {
        if (x1 <= 16 && origX < 0)
        {
            return true;
        }

        if (x2 >= 240 && origX >= 256)
        {
            return true;
        }
    }

    x = clamp(x, 0, 255);
    return x >= x1 && x < x2;
}

MM3_NOINL uint WindowControl(uint line, uint engine, int x, bool isInObjectWindow)
{
    uint dispcnt = Register32(line, engine, DISPCNT);
    if ((dispcnt & 0xE000) == 0)
    {
        return 0x3F;
    }

    if ((dispcnt & 0x2000) != 0 && IsInsideWindow(line, engine, 0, x))
    {
        return Register(line, engine, WININ) & 0x3F;
    }

    if ((dispcnt & 0x4000) != 0 && IsInsideWindow(line, engine, 1, x))
    {
        return (Register(line, engine, WININ) >> 8) & 0x3F;
    }

    if ((dispcnt & 0x8000) != 0 && isInObjectWindow)
    {
        return (Register(line, engine, WINOUT) >> 8) & 0x3F;
    }

    return Register(line, engine, WINOUT) & 0x3F;
}

uint3 Channels(uint color)
{
    return uint3(color & 31, (color >> 5) & 31, (color >> 10) & 31);
}

struct LayerPixel
{
    uint3 color;
    uint layer;
    bool is3D;
    uint alpha;
};

LayerPixel TwoDPixel(uint color, uint layer)
{
    LayerPixel pixel;
    pixel.color = Channels(color) * 2;
    pixel.layer = layer;
    pixel.is3D = false;
    pixel.alpha = 31;
    return pixel;
}

/// 3D 层从内部高分辨率缓冲采样。<paramref name="pixel3D"/> 是由输出像素直接映射出的 3D 坐标
/// (x 为窗口内 3D 列并带子像素余量,y 为 3D 行),不再先整除回落到 256x192。
/// 2D BG1..3 / OBJ 仍然走各自的原版 256x192 采样路径,只有 3D 层享受内部高分辨率。
uint RenderedPixel(uint line, int x, int2 pixel3D)
{
    if (IsPastScreen(x))
    {
        int rendered = x + SignExtend(Register(line, EngineA, BG0HOFS) & 0x1FF, 9);
        uint window = rendered < 0 ? LeftWindow : rendered >= int(NativeWidth3D) ? RightWindow : ScreenWindow;
        int column = pixel3D.x - WindowOrigin3D(window);
        return column >= 0 && column < int(Width3D())
            ? rendering[window * WindowSize3D() + Output3D() + uint(pixel3D.y) * Width3D() + uint(column)]
            : 0;
    }

    uint scrolled = uint(x + int(Register(line, EngineA, BG0HOFS))) & 0x1FF;
    if (scrolled >= NativeWidth3D)
    {
        return 0;
    }

    int scale = int(Scale3D());
    // 取子像素列必须用真正的取模：以前用 `pixel3D.x & (scale - 1)` 只对 2 的幂成立，
    // 6× (1536x1152) 下会取到错误的内部列，故改为通用的 `% uint(scale)`。
    // 该分支 IsPastScreen(x) 为 false，pixel3D.x 必然 >= 0，uint 强转安全。
    uint column3D = scrolled * uint(scale) + uint(pixel3D.x) % uint(scale);
    return rendering[Output3D() + uint(pixel3D.y) * Width3D() + column3D];
}

uint3 Blend(LayerPixel top, LayerPixel under, uint eva, uint evb)
{
    if (!top.is3D && !under.is3D)
    {
        return min(((top.color >> 1) * eva + (under.color >> 1) * evb) >> 4, uint3(31, 31, 31)) * 2;
    }

    return min((top.color * eva + under.color * evb) >> 4, uint3(63, 63, 63));
}

uint3 Brighten(LayerPixel top, uint evy)
{
    uint brightest = top.is3D ? 63 : 31;
    uint3 color = top.is3D ? top.color : top.color >> 1;
    color += ((brightest - color) * evy) >> 4;
    return top.is3D ? color : color * 2;
}

uint3 Darken(LayerPixel top, uint evy)
{
    uint3 color = top.is3D ? top.color : top.color >> 1;
    color -= (color * evy) >> 4;
    return top.is3D ? color : color * 2;
}

bool IsShownBackground(uint line, uint engine, uint bg, uint dispcnt, uint window)
{
    return (dispcnt & (0x100u << bg)) != 0 && (window & (1u << bg)) != 0 && BackgroundKind(line, engine, bg) != KindNone;
}

MM3_NOINL LayerPixel CoverPixel(uint engine, uint layers, float2 position)
{
    float scale = (256.0 + 2.0 * float(parameters.margin)) / 256.0;
    float2 center = float2(128.0, float(Lines) / 2.0);
    int2 pixel = clamp(int2(floor((position - center) / scale + center)), int2(0, 0), int2(255, int(Lines) - 1));
    uint line = uint(pixel.y);
    uint dispcnt = Register32(line, engine, DISPCNT);
    for (uint priority = 0; priority < 4; priority++)
    {
        for (uint bg = 0; bg < 4; bg++)
        {
            uint kind = BackgroundKind(line, engine, bg);
            if ((layers & (1u << bg)) == 0 || (dispcnt & (0x100u << bg)) == 0 || kind == KindNone || kind == Kind3D || (Register(line, engine, BG0CNT + bg * 2) & 3) != priority)
            {
                continue;
            }

            uint color = BackgroundPixel(line, engine, bg, kind, pixel.x);
            if (color != Transparent)
            {
                return TwoDPixel(color, bg);
            }
        }
    }

    return TwoDPixel(PaletteColor(line, engine, 0), LayerBackdrop);
}

MM3_NOINL uint3 CompositeLayers(uint line, uint engine, LayerPixel top, LayerPixel under, uint window, ObjectPixel object)
{
    uint blend = Register(line, engine, BLDCNT);
    bool underIsSecondTarget = (blend & (0x100u << under.layer)) != 0;
    if (top.is3D && underIsSecondTarget)
    {
        uint eva = top.alpha + 1;
        return eva == 32 ? top.color : ((top.color * eva) + (under.color * (32 - eva)) + 16) >> 5;
    }

    if ((window & WindowEffects) == 0)
    {
        return top.color;
    }

    uint effect = (blend >> 6) & 3;
    bool isSemiTransparent = top.layer == LayerOBJ && object.isSemiTransparent;
    bool topIsFirstTarget = isSemiTransparent || (blend & (1u << top.layer)) != 0;

    if (underIsSecondTarget && (isSemiTransparent || (effect == 1 && topIsFirstTarget)))
    {
        uint alpha = Register(line, engine, BLDALPHA);
        uint eva = min(alpha & 0x1F, 16);
        uint evb = min((alpha >> 8) & 0x1F, 16);
        if (top.layer == LayerOBJ && object.bitmapAlpha != 0)
        {
            eva = object.bitmapAlpha + 1;
            evb = 16 - eva;
        }

        return Blend(top, under, eva, evb);
    }

    if (effect == 2 && topIsFirstTarget)
    {
        return Brighten(top, min(Register(line, engine, BLDY) & 0x1F, 16));
    }

    if (effect == 3 && topIsFirstTarget)
    {
        return Darken(top, min(Register(line, engine, BLDY) & 0x1F, 16));
    }

    return top.color;
}

MM3_NOINL void Resolve2D(uint line, uint engine, int x, uint hiddenLayers, float2 position, uint objPacked,
    out LayerPixel top2D, out LayerPixel under2D, out uint topPrio, out uint underPrio, out uint window, out ObjectPixel object)
{
    uint covered = frame[CoveredLayersStart + engine];
    uint dispcnt = Register32(line, engine, DISPCNT) & ~((hiddenLayers | covered) << 8);

    object = UnpackObject(objPacked);
    window = WindowControl(line, engine, x, object.isInObjectWindow);
    if ((window & (1u << LayerOBJ)) == 0)
    {
        object.color = Transparent;
    }

    top2D = covered != 0 ? CoverPixel(engine, covered, position) : TwoDPixel(PaletteColor(line, engine, 0), LayerBackdrop);
    under2D = top2D;
    topPrio = 4u;
    underPrio = 4u;
    uint found = 0;

    uint bgKind[4];
    uint bgPrio[4];
    bool bgShown[4];
    bool onScreen = !IsPastScreen(x);
    bool skipBg = (parameters.debugFlags & 4u) != 0;
    uint bgPlaneRow = (engine * 192u + line) * 1024u;
    for (uint bg = 0; bg < 4; bg++)
    {
        uint kind = BackgroundKind(line, engine, bg);
        bgKind[bg] = kind;
        bgShown[bg] = (kind != Kind3D) && (kind != KindNone) && ((dispcnt & (0x100u << bg)) != 0) && ((window & (1u << bg)) != 0);
        bgPrio[bg] = bgShown[bg] ? (Register(line, engine, BG0CNT + bg * 2) & 3u) : 4u;
    }

    for (uint priority = 0; priority < 4 && found < 2; priority++)
    {
        if (object.color != Transparent && object.priority == priority)
        {
            if (found == 0) { top2D = TwoDPixel(object.color, LayerOBJ); topPrio = priority; }
            else { under2D = TwoDPixel(object.color, LayerOBJ); underPrio = priority; }
            found++;
        }

        for (uint bg = 0; bg < 4 && found < 2; bg++)
        {
            if (!bgShown[bg] || bgPrio[bg] != priority)
            {
                continue;
            }

            uint color;
            if (skipBg)
            {
                color = Transparent;
            }
            else if (onScreen)
            {
                uint packed = bgPlanes[bgPlaneRow + (bg * 256u) + uint(x)];
                color = (packed >> 24) == 0 ? Transparent : (packed & 0x7FFFu);
            }
            else
            {
                color = BackgroundPixel(line, engine, bg, bgKind[bg], x);
            }
            if (color == Transparent)
            {
                continue;
            }

            LayerPixel pixel = TwoDPixel(color, bg);
            if (found == 0) { top2D = pixel; topPrio = priority; }
            else { under2D = pixel; underPrio = priority; }
            found++;
        }
    }
}

MM3_NOINL void Merge3D(uint bg0Prio, uint rendered, LayerPixel top2D, LayerPixel under2D, uint topPrio, uint underPrio,
    out LayerPixel top, out LayerPixel under)
{
    top = top2D;
    under = under2D;
    if ((rendered >> 24) == 0)
    {
        return;
    }
    LayerPixel p3d;
    p3d.color = uint3(rendered & 0x3F, (rendered >> 8) & 0x3F, (rendered >> 16) & 0x3F);
    p3d.layer = 0u;
    p3d.is3D = true;
    p3d.alpha = (rendered >> 24) & 0x1F;
    if (bg0Prio < topPrio || (bg0Prio == topPrio && top2D.layer != LayerOBJ))
    {
        under = top2D;
        top = p3d;
    }
    else if (bg0Prio < underPrio || (bg0Prio == underPrio && under2D.layer != LayerOBJ))
    {
        under = p3d;
    }
}

static const uint3 Black = uint3(0, 0, 0);
static const uint3 White = uint3(63, 63, 63);

MM3_NOINL uint3 VRAMDisplayColor(uint line, uint dispcnt, int x)
{
    uint bank = (dispcnt >> 18) & 3;
    uint control = VRAMCNT(line, bank);
    if (IsPastScreen(x) || (control & 0x80) == 0 || (control & MSTMasks[bank]) != 0)
    {
        return Black;
    }

    uint offset = (line * 256 + uint(x)) * 2;
    return Channels(BankWord(line, bank, offset & ~3u) >> ((offset & 2) * 8)) * 2;
}

uint3 ApplyMasterBrightness(uint3 color, uint masterBright)
{
    uint factor = min(masterBright & 0x1F, 16);
    switch (masterBright >> 14)
    {
        case 1: return color + (63 - color) * factor / 16;
        case 2: return color - color * factor / 16;
        default: return color;
    }
}

[shader("compute")]
[numthreads(8, 8, 1)]
void DrawFrame(uint3 id : SV_DispatchThreadID)
{
    uint scale = max(parameters.scale, 1u);
    int margin = int(parameters.margin);
    int totalW = 256 + 2 * margin;
    uint y = id.y;
    if (int(id.x) >= totalW || y >= (parameters.sizing == SizingEven ? 2u * Lines : Lines))
    {
        return;
    }

    uint2 outBase = uint2(id.x * scale, id.y * scale);
    int x = int(id.x) - margin;

    bool isScrolled = parameters.sizing == SizingScrolled || parameters.sizing == SizingCropped;
    bool isStacked = parameters.sizing == SizingEven || isScrolled;
    uint scrollNative = parameters.scroll / scale;
    y = isScrolled ? (y + scrollNative) : y;
    uint line = y % Lines;
    // Resolve the per-line VRAM bank configuration once per pixel (see PrepareVram in Common.slang).
    bool isTop = isStacked ? y < Lines : parameters.sizing == SizingTopOnly;
    bool isEngineAOnTop = (LineWord(line, POWCNT1Word) & DisplaySwap) != 0;
    uint engine = isEngineAOnTop == isTop ? EngineA : EngineB;
    bool showsBothScreens = isScrolled && parameters.scroll < Lines * scale;
    bool isBelowJoin = showsBothScreens && !isTop;
    float2 position = float2(float(x) + 0.5, float(line) + 0.5);
    uint scale3D = Scale3D();
    uint objPacked = (x >= 0 && x < 256) ? diagRecords[id.y * 256u + uint(x)] : 0u;

    uint powcnt1 = LineWord(line, POWCNT1Word);
    uint dispcnt = Register32(line, engine, DISPCNT);
    uint displayMode = (dispcnt >> 16) & 3u;
    uint masterBright = Register(line, engine, MASTER_BRIGHT);
    uint hiddenLayers = frame[HiddenLayersStart + engine];

    bool canDisplayGraphics = (powcnt1 & BothLCDsEnable) != 0 && displayMode == 1u &&
                              (powcnt1 & EnginePower[engine]) != 0 && (dispcnt & 0x80u) == 0;
    if (!canDisplayGraphics)
    {
        uint3 color;
        if ((powcnt1 & BothLCDsEnable) == 0) color = Black;
        else if (displayMode == 0u) color = White;
        else
        {
            if (displayMode == 2u) color = VRAMDisplayColor(line, dispcnt, x);
            else if ((powcnt1 & EnginePower[engine]) == 0) color = engine == EngineA ? Black : White;
            else color = White;
            color = ApplyMasterBrightness(color, masterBright);
        }

        float4 outPx = float4(float3(color) / 63.0, 1.0);
        for (uint dy = 0; dy < scale; dy++)
        {
            for (uint dx = 0; dx < scale; dx++)
            {
                output[outBase + uint2(dx, dy)] = outPx;
            }
        }
        return;
    }

    LayerPixel top2D, under2D;
    uint topPrio, underPrio, window;
    ObjectPixel object;
    Resolve2D(line, engine, x, hiddenLayers, position, objPacked, top2D, under2D, topPrio, underPrio, window, object);

    uint covered = frame[CoveredLayersStart + engine];
    bool bg0Shown = (engine == EngineA) && (dispcnt & 0x100u) != 0 && BackgroundKind(line, engine, 0) == Kind3D &&
                    (((hiddenLayers | covered) & 1u) == 0u) && ((window & 1u) != 0u);
    uint bg0Prio = bg0Shown ? (Register(line, engine, BG0CNT) & 3u) : 4u;
    bool canHave3D = bg0Shown && (bg0Prio < underPrio || (bg0Prio == underPrio && under2D.layer != LayerOBJ));

    if (!canHave3D || scale == 1u || scale3D == 1u)
    {
        LayerPixel top = top2D;
        LayerPixel under = under2D;
        if (canHave3D)
        {
            uint rendered = RenderedPixel(line, x, int2(x * int(scale3D), int(line * scale3D)));
            Merge3D(bg0Prio, rendered, top2D, under2D, topPrio, underPrio, top, under);
        }
        uint3 c = ApplyMasterBrightness(CompositeLayers(line, engine, top, under, window, object), masterBright);
        float4 outPx = float4(float3(c) / 63.0, 1.0);
        for (uint dy = 0; dy < scale; dy++)
        {
            for (uint dx = 0; dx < scale; dx++)
            {
                output[outBase + uint2(dx, dy)] = outPx;
            }
        }
        return;
    }

    uint rowBase = isScrolled ? outBase.y + parameters.scroll : outBase.y;
    uint lines3D = Lines3D();
    uint bldcnt = Register(line, engine, BLDCNT);
    bool simpleOpaque3D = (bg0Prio < topPrio || (bg0Prio == topPrio && top2D.layer != LayerOBJ)) &&
                          (((bldcnt & 0xC0u) == 0u) || ((window & 0x20u) == 0u));
    bool hasMasterBright = (masterBright >> 14) != 0u;
    bool hasFlat = false;
    float4 flat2D = float4(0.0, 0.0, 0.0, 1.0);
    for (uint dy = 0; dy < scale; dy++)
    {
        int row3D = int((rowBase + dy) * scale3D / scale) % int(lines3D);
        for (uint dx = 0; dx < scale; dx++)
        {
            int col3D = int(floor(float(x * int(scale) + int(dx)) * float(scale3D) / float(scale)));
            uint rendered = RenderedPixel(line, x, int2(col3D, row3D));
            uint alpha = (rendered >> 24) & 0x1Fu;
            if (simpleOpaque3D && alpha == 31u)
            {
                uint3 c = uint3(rendered & 0x3Fu, (rendered >> 8) & 0x3Fu, (rendered >> 16) & 0x3Fu);
                if (hasMasterBright) c = ApplyMasterBrightness(c, masterBright);
                output[outBase + uint2(dx, dy)] = float4(float3(c) / 63.0, 1.0);
            }
            else if (alpha == 0u && hasFlat)
            {
                output[outBase + uint2(dx, dy)] = flat2D;
            }
            else
            {
                LayerPixel top, under;
                Merge3D(bg0Prio, rendered, top2D, under2D, topPrio, underPrio, top, under);
                uint3 c = ApplyMasterBrightness(CompositeLayers(line, engine, top, under, window, object), masterBright);
                float4 px = float4(float3(c) / 63.0, 1.0);
                if (alpha == 0u)
                {
                    flat2D = px;
                    hasFlat = true;
                }
                output[outBase + uint2(dx, dy)] = px;
            }
        }
    }
}
