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
    return false;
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

MM3_NOINL uint BackgroundPixel(uint line, uint engine, uint bg, uint kind, int x)
{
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

MM3_NOINL uint3 GraphicsColor(uint line, uint engine, int x, uint hiddenLayers, bool isBelowJoin, float2 position, int2 pixel3D)
{
    uint covered = frame[CoveredLayersStart + engine];
    uint dispcnt = Register32(line, engine, DISPCNT) & ~((hiddenLayers | covered) << 8);

    // 运行期诊断(debugFlags bit1 = 跳过 OBJ):把整条 OBJ 取址链从 2D 合成里摘掉，
    // 用来在冻结场景里量"BG 占多少 / OBJ 占多少"，不重建。
    bool objectsEnabled = (parameters.debugFlags & 2u) == 0;
    ObjectPixel object = NoObject();
    if (objectsEnabled && (dispcnt & 0x1000) != 0)
    {
        object = ObjectPixelAt(line, engine, x, int(line), isBelowJoin, false);
    }

    if (objectsEnabled && isBelowJoin && (Register32(Lines - 1, engine ^ 1, DISPCNT) & 0x1000) != 0)
    {
        ObjectPixel above = ObjectPixelAt(Lines - 1, engine ^ 1, x, int(Lines + line), true, true);
        if (above.color != Transparent && (object.color == Transparent || above.priority <= object.priority))
        {
            above.isInObjectWindow = object.isInObjectWindow;
            object = above;
        }
    }

    uint window = WindowControl(line, engine, x, object.isInObjectWindow);
    if ((window & (1u << LayerOBJ)) == 0)
    {
        object.color = Transparent;
    }

    // Bug 2 根因(已修复):16:9 左右 Margin 区以前有两条"边距快捷路径",都让两侧和中心 4:3 走了不同的合成:
    //   A. 只要该列没有供应 2D tile 就直接返回 UnsuppliedColor()(3D 颜色 * 自身 alpha >> 5)——
    //      丢掉 2D BG 层、丢掉 BLDCNT 的 Blend/Brighten/Darken 与 WIN bit5,并把 3D 像素强行乘 alpha,
    //      半透明处整片变暗,看起来就是"给两侧盖了一层黑色半透明滤镜";
    //   B. 有 Cover 层时提前 return Under3D(...),同样绕过 WIN/BLDCNT。
    // 现在两条快捷路径都已删除:边距像素(含 Cover 层)与中心走完全同一条合成路径,亮度/色彩由构造保证一致。
    LayerPixel top = covered != 0 ? CoverPixel(engine, covered, position) : TwoDPixel(PaletteColor(line, engine, 0), LayerBackdrop);
    LayerPixel under = top;
    uint found = 0;

    for (uint priority = 0; priority < 4 && found < 2; priority++)
    {
        if (object.color != Transparent && object.priority == priority)
        {
            if (found == 0) top = TwoDPixel(object.color, LayerOBJ);
            else under = TwoDPixel(object.color, LayerOBJ);
            found++;
        }

        for (uint bg = 0; bg < 4 && found < 2; bg++)
        {
            uint kind = BackgroundKind(line, engine, bg);
            bool isShown = (dispcnt & (0x100u << bg)) != 0 && (window & (1u << bg)) != 0 && kind != KindNone;
            if (!isShown || (Register(line, engine, BG0CNT + bg * 2) & 3) != priority)
            {
                continue;
            }

            LayerPixel pixel;
            if (kind == Kind3D)
            {
                uint rendered = RenderedPixel(line, x, pixel3D);
                if ((rendered >> 24) == 0)
                {
                    continue;
                }

                pixel.color = uint3(rendered & 0x3F, (rendered >> 8) & 0x3F, (rendered >> 16) & 0x3F);
                pixel.layer = bg;
                pixel.is3D = true;
                pixel.alpha = (rendered >> 24) & 0x1F;
            }
            else
            {
                // 运行期诊断(debugFlags bit2 = 跳过 BG):整条 BG 取址链不执行，只剩 OBJ / 3D 层。
                uint color = (parameters.debugFlags & 4u) != 0
                                 ? Transparent
                                 : BackgroundPixel(line, engine, bg, kind, x);
                if (color == Transparent)
                {
                    continue;
                }

                pixel = TwoDPixel(color, bg);
            }

            if (found == 0) top = pixel;
            else under = pixel;
            found++;
        }
    }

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

static const uint InsetObjects = 1u << 4;

MM3_NOINL uint3 Under3D(uint line, uint engine, int x, uint3 color, int2 pixel3D)
{
    if ((Register32(line, engine, DISPCNT) & 0x100) == 0 || BackgroundKind(line, engine, 0) != Kind3D)
    {
        return color;
    }

    uint rendered = RenderedPixel(line, x, pixel3D);
    uint eva = ((rendered >> 24) & 0x1F) + 1;
    uint3 over = uint3(rendered & 0x3F, (rendered >> 8) & 0x3F, (rendered >> 16) & 0x3F);
    return (rendered >> 24) == 0 ? color : eva == 32 ? over : ((over * eva) + (color * (32 - eva)) + 16) >> 5;
}

MM3_NOINL bool TryInsetColor(uint line, uint engine, int x, uint layers, out uint3 color, int2 pixel3D)
{
    color = Black;
    uint dispcnt = Register32(line, engine, DISPCNT);
    ObjectPixel object = NoObject();
    if ((layers & InsetObjects) != 0 && (dispcnt & 0x1000) != 0)
    {
        object = ObjectPixelAt(line, engine, x);
    }

    for (uint priority = 0; priority < 4; priority++)
    {
        bool isFound = false;
        if (object.color != Transparent && object.priority == priority)
        {
            color = Channels(object.color) * 2;
            isFound = true;
        }

        for (uint bg = 0; bg < 4 && !isFound; bg++)
        {
            uint kind = BackgroundKind(line, engine, bg);
            if ((layers & (1u << bg)) == 0 || (dispcnt & (0x100u << bg)) == 0 || kind == KindNone || kind == Kind3D || (Register(line, engine, BG0CNT + bg * 2) & 3) != priority)
            {
                continue;
            }

            uint pixel = BackgroundPixel(line, engine, bg, kind, x);
            if (pixel != Transparent)
            {
                color = Channels(pixel) * 2;
                isFound = true;
            }
        }

        if (!isFound)
        {
            continue;
        }

        if ((Register(line, engine, BG0CNT) & 3) <= priority)
        {
            color = Under3D(line, engine, x, color, pixel3D);
        }

        return true;
    }

    return false;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void DrawFrame(uint3 id : SV_DispatchThreadID)
{
    int x = int(id.x / parameters.scale);
    uint y = id.y / parameters.scale;
    if (x >= 256 || y >= (parameters.sizing == SizingEven ? 2 * Lines : Lines))
    {
        return;
    }

    bool isScrolled = parameters.sizing == SizingScrolled || parameters.sizing == SizingCropped;
    bool isStacked = parameters.sizing == SizingEven || isScrolled;
    y = isScrolled ? (id.y + parameters.scroll) / parameters.scale : y;
    uint line = y % Lines;
    // Resolve the per-line VRAM bank configuration once per pixel (see PrepareVram in Common.slang).
    bool isTop = isStacked ? y < Lines : parameters.sizing == SizingTopOnly;
    bool isEngineAOnTop = (LineWord(line, POWCNT1Word) & DisplaySwap) != 0;
    uint engine = isEngineAOnTop == isTop ? EngineA : EngineB;
    bool rowHasObjects = (ObjectsOnLine(line, engine, 0u) | ObjectsOnLine(line, engine, 1u) | ObjectsOnLine(line, engine, 2u) | ObjectsOnLine(line, engine, 3u)) != 0u;
    bool showsBothScreens = isScrolled && parameters.scroll < Lines * parameters.scale;
    float2 view = (float2(id.xy) + 0.5) / float(parameters.scale);
    float lineY = isScrolled ? (float(id.y + parameters.scroll) + 0.5) / float(parameters.scale) : view.y;
    float2 position = float2(view.x, fmod(lineY, float(Lines)));

    // 输出像素直接映射到 3D 内部渲染坐标:列按 256 宽屏幕缩放,行按 192 行屏幕缩放。
    // 2D BG / OBJ 依旧使用上面的原版 256x192 坐标,只有 3D 层走这条高分辨率路径。
    uint scale3D = Scale3D();
    uint rowSource = isScrolled ? id.y + parameters.scroll : id.y;
    int column3D = int(id.x * scale3D / parameters.scale);
    int row3D = int(rowSource * scale3D / parameters.scale) % int(Lines3D());
    int2 pixel3D = int2(column3D, row3D);

    // ScreenColor 的函数体并入(唯一热调用点)：每像素再省一次函数调用。
    uint hiddenLayers = frame[HiddenLayersStart + engine];
    bool isBelowJoin = showsBothScreens && !isTop;
    uint3 color;
    {
        uint powcnt1 = LineWord(line, POWCNT1Word);
        if ((powcnt1 & BothLCDsEnable) == 0)
        {
            color = Black;
        }
        else
        {
            uint dispcnt = Register32(line, engine, DISPCNT);
            uint displayMode = (dispcnt >> 16) & 3;
            if (displayMode == 0)
            {
                color = White;
            }
            else
            {
                if (displayMode == 2)
                {
                    color = VRAMDisplayColor(line, dispcnt, x);
                }
                else if ((powcnt1 & EnginePower[engine]) == 0)
                {
                    color = engine == EngineA ? Black : White;
                }
                else if ((dispcnt & 0x80) != 0)
                {
                    color = White;
                }
                else
                {
                    color = GraphicsColor(line, engine, x, hiddenLayers, isBelowJoin, position, pixel3D);
                }

                color = ApplyMasterBrightness(color, Register(line, engine, MASTER_BRIGHT));
            }
        }
    }
    // InsetsOver 的函数体并入(唯一调用点)：每像素再省一次函数调用。
    {
        uint count = frame[InsetCountWord];
        for (uint index = 0; index < count; index++)
        {
            uint start = InsetListStart + index * InsetWords;
            uint insetEngine = frame[start] & 0xFF;
            uint layers = frame[start] >> 8;
            int2 source = int2(int(frame[start + 1]), int(frame[start + 2]));
            int2 size = int2(int(frame[start + 3]), int(frame[start + 4]));
            float2 corner = float2(asfloat(frame[start + 5]), asfloat(frame[start + 6]));
            float scale = asfloat(frame[start + 7]);
            int2 texel = int2(floor((view - corner) / scale));
            if (any(texel < int2(0, 0)) || any(texel >= size))
            {
                continue;
            }

            int2 pixel = source + texel;
            uint3 insetColor;
            if (pixel.y >= 0 && pixel.y < int(Lines) && TryInsetColor(uint(pixel.y), insetEngine, pixel.x, layers, insetColor, pixel3D))
            {
                color = insetEngine == engine
                    ? ApplyMasterBrightness(insetColor, Register(uint(pixel.y), insetEngine, MASTER_BRIGHT))
                    : ApplyMasterBrightness(Under3D(line, engine, x, insetColor, pixel3D), Register(line, engine, MASTER_BRIGHT));
            }
        }
    }
    output[id.xy] = float4(float3(color) / 63.0, 1);
}