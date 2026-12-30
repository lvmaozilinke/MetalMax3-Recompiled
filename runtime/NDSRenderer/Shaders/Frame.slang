#include "Common.slang"
#include "CharacterArt.slang"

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

MM3_NOINL uint AffineBackgroundPixel(uint line, uint engine, uint bg, uint kind, int2 pixel)
{
    uint control = Register(line, engine, BG0CNT + bg * 2);
    uint area = EngineABG + engine;
    uint matrix = BG2PA + (bg - 2) * 0x10;
    int pa = SignExtend(Register(line, engine, matrix), 16);
    int pb = SignExtend(Register(line, engine, matrix + 2), 16);
    int pc = SignExtend(Register(line, engine, matrix + 4), 16);
    int pd = SignExtend(Register(line, engine, matrix + 6), 16);

    int down = pixel.y - int(line);
    int2 texel = int2(
        (ReferencePoint(line, engine, (bg - 2) * 2) + pa * pixel.x + pb * down) >> 8,
        (ReferencePoint(line, engine, (bg - 2) * 2 + 1) + pc * pixel.x + pd * down) >> 8);

    uint size = control >> 14;
    if (kind == KindLarge)
    {
        int2 largeSize = size == 0 ? int2(512, 1024) : int2(1024, 512);
        if (!Wrap(texel, largeSize, control))
        {
            return Transparent;
        }

        uint index = VRAM8(line, area, uint(texel.y * largeSize.x + texel.x));
        return index == 0 ? Transparent : PaletteColor(line, engine, index);
    }

    if (kind == KindExtended && (control & 0x80) != 0)
    {
        int2 bitmapSize = int2(int(BitmapWidths[size]), int(BitmapHeights[size]));
        if (!Wrap(texel, bitmapSize, control))
        {
            return Transparent;
        }

        uint bitmapBase = ((control >> 8) & 0x1F) * 0x4000;
        uint texelIndex = uint(texel.y * bitmapSize.x + texel.x);
        if ((control & 0x04) != 0)
        {
            uint color = VRAM16(line, area, bitmapBase + texelIndex * 2);
            return (color & 0x8000) != 0 ? color & 0x7FFF : Transparent;
        }

        uint index = VRAM8(line, area, bitmapBase + texelIndex);
        return index == 0 ? Transparent : PaletteColor(line, engine, index);
    }

    int mapSize = 128 << size;
    if (!Wrap(texel, int2(mapSize, mapSize), control))
    {
        return Transparent;
    }

    uint characterBase = CharacterBase(line, engine, control);
    uint screenBase = ScreenBase(line, engine, control);
    uint mapIndex = uint(texel.y >> 3) * uint(mapSize >> 3) + uint(texel.x >> 3);
    if (kind == KindExtended)
    {
        uint entry = VRAM16(line, area, screenBase + mapIndex * 2);
        uint tileX = (entry & 0x400) != 0 ? 7 - uint(texel.x & 7) : uint(texel.x & 7);
        uint tileY = (entry & 0x800) != 0 ? 7 - uint(texel.y & 7) : uint(texel.y & 7);
        return TileColor256(line, engine, bg, VRAM8(line, area, characterBase + (entry & 0x3FF) * 64 + tileY * 8 + tileX), entry >> 12);
    }

    uint tile = VRAM8(line, area, screenBase + mapIndex);
    uint index = VRAM8(line, area, characterBase + tile * 64 + uint(texel.y & 7) * 8 + uint(texel.x & 7));
    return index == 0 ? Transparent : PaletteColor(line, engine, index);
}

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

MM3_NOINL uint BackgroundPixel(uint line, uint engine, uint bg, uint kind, int x, float2 subpixel = float2(0.5, 0.5))
{
    // 混合 2D 方案(debugFlags bit3):BG 层已由宿主 CPU 合成好，这里只取一次平面样本。
    // 只接管"文字 BG + 屏幕内 + 未开马赛克"的情形；仿射 / 位图 / 边距列 / 马赛克都走原路径。
    if ((parameters.debugFlags & 8u) != 0 && kind == KindText && x >= 0 && x < 256 && line < 192u &&
        (Register(line, engine, BG0CNT + bg * 2) & 0x40) == 0)
    {
        // 平面布局与 CpuScanline.ComposeBgPlanes 一致：下标 = (engine*192 + 行) * 1024 + bg*256 + x。
        uint packed = bgPlanes[((engine * 192u + line) * 1024u) + (bg * 256u) + uint(x)];
        uint alpha = packed >> 24;
        if (alpha != 0xFFu)
        {
            return alpha == 0 ? Transparent : (packed & 0x7FFFu);
        }
    }

    // 原路径直接并在同一个函数里:省掉每层每像素一次函数调用(Adreno 不允许再加内联,
    // 但可以用源码合并的方式少一层调用)。
    int2 pixel = int2(x, int(line));
    if ((Register(line, engine, BG0CNT + bg * 2) & 0x40) != 0)
    {
        uint mosaic = Register(line, engine, MOSAIC);
        pixel.x -= Modulo(pixel.x, (mosaic & 0xF) + 1);
        pixel.y -= Modulo(pixel.y, ((mosaic >> 4) & 0xF) + 1);
    }

    if (kind == KindText)
    {
        // 原 TextBackgroundPixel 的函数体并入:每层每像素省一次调用(Adreno 不允许再加内联)。
        // 边距列只认宿主 Supply() 的图块(原生库约定)。文本图块映射是 512x512 周期性回绕的,
        // 若对未供应的边距列回落标准卷轴映射,就会把中心 4:3 的对话文字整块复制到右侧扩展区。
        uint textControl = Register(line, engine, BG0CNT + bg * 2);
        uint textArea = EngineABG + engine;
        uint characterBase = CharacterBase(line, engine, textControl);
        uint screenBase = ScreenBase(line, engine, textControl);
        uint textSize = textControl >> 14;
        int scrollX = int(Register(line, engine, BG0HOFS + bg * 4) & 0x1FF);
        int scrollY = int(Register(line, engine, BG0VOFS + bg * 4) & 0x1FF);
        int mapX = pixel.x + scrollX;
        int mapY = pixel.y + scrollY;
        uint tx = uint(mapX) & 0x1FF;
        uint ty = uint(mapY) & 0x1FF;
        uint entry = Transparent;
        if (IsPastScreen(pixel.x))
        {
            entry = MarginEntry(engine, bg, (mapX >> 3) - (scrollX >> 3), (mapY >> 3) - (scrollY >> 3));
            if (entry == Transparent)
            {
                return Transparent;
            }
        }
        else
        {
            uint blockX = (textSize & 1) != 0 ? (tx >> 8) & 1 : 0;
            uint blockY = (textSize & 2) != 0 ? (ty >> 8) & 1 : 0;
            uint block = textSize == 3 ? blockY * 2 + blockX : blockX + blockY;
            entry = VRAM16(line, textArea, screenBase + block * 0x800 + (((ty >> 3) & 31) * 32 + ((tx >> 3) & 31)) * 2);
        }

        uint tile = entry & 0x3FF;
        uint tileX = (entry & 0x400) != 0 ? 7 - (tx & 7) : tx & 7;
        uint tileY = (entry & 0x800) != 0 ? 7 - (ty & 7) : ty & 7;
        if ((textControl & 0x80) != 0)
        {
            uint refId = CharacterEntry(line, textArea, characterBase + tile * 64);
            if (refId != 0 && (characterAtlas[(refId >> 8) + 3] & 256) != 0)
            {
                uint part = refId & 255;
                if ((entry & 0x400) != 0) subpixel.x = 1 - subpixel.x;
                if ((entry & 0x800) != 0) subpixel.y = 1 - subpixel.y;
                uint rgba = characterAtlas[CharacterSample(refId >> 8, part % 11 * 8 + tileX, part / 11 * 8 + tileY, subpixel)];
                return (rgba >> 24) < 128 ? Transparent : CharacterColor(rgba);
            }
            return TileColor256(line, engine, bg, VRAM8(line, textArea, characterBase + tile * 64 + tileY * 8 + tileX), entry >> 12);
        }

        uint index = (VRAM8(line, textArea, characterBase + tile * 32 + tileY * 4 + (tileX >> 1)) >> ((tileX & 1) * 4)) & 0xF;
        return index == 0 ? Transparent : PaletteColor(line, engine, (entry >> 12) * 16 + index);
    }

    // 仿射/扩展/大型 BG 在边距列一律透明:这些 BG 的采样坐标(参照点 + 仿射矩阵)对屏幕外 x 是连续的,
    // 走同一条路径就会把背景层渗进右侧扩展区(与上面的文字复制同源)。边距内容只由 Supply() 提供。
    if (IsPastScreen(x))
    {
        return Transparent;
    }

    return AffineBackgroundPixel(line, engine, bg, kind, pixel);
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

static const uint ObjectSizes[12] =
{
    0x0808, 0x1010, 0x2020, 0x4040,
    0x0810, 0x0820, 0x1020, 0x2040,
    0x1008, 0x2008, 0x2010, 0x4020,
};

static const uint ModeSemiTransparent = 1;
static const uint ModeWindow = 2;
static const uint ModeBitmap = 3;

MM3_NOINL uint ObjectTexel(uint line, uint engine, uint attribute0, uint attribute2, uint width, uint2 texel)
{
    uint dispcnt = Register32(line, engine, DISPCNT);
    uint area = EngineAOBJ + engine;
    uint tile = attribute2 & 0x3FF;

    if (((attribute0 >> 10) & 3) == ModeBitmap)
    {
        uint address;
        if ((dispcnt & 0x40) != 0)
        {
            address = tile * ((dispcnt & (1u << 22)) != 0 ? 256 : 128) + (texel.y * width + texel.x) * 2;
        }
        else
        {
            bool isWide = (dispcnt & 0x20) != 0;
            uint maskX = isWide ? 0x1F : 0x0F;
            address = (tile & maskX) * 0x10 + (tile & ~maskX) * 0x80 + (texel.y * (isWide ? 256 : 128) + texel.x) * 2;
        }

        uint color = VRAM16(line, area, address);
        return (color & 0x8000) != 0 ? color & 0x7FFF : Transparent;
    }

    bool is8Bit = (attribute0 & 0x2000) != 0;
    uint2 tileOffset = texel >> 3;
    uint2 pixel = texel & 7;
    uint inTile = is8Bit ? pixel.y * 8 + pixel.x : pixel.y * 4 + (pixel.x >> 1);

    uint address;
    if ((dispcnt & 0x10) != 0)
    {
        uint boundary = 32u << ((dispcnt >> 20) & 3);
        address = tile * boundary + (tileOffset.y * (width >> 3) + tileOffset.x) * (is8Bit ? 64 : 32) + inTile;
    }
    else
    {
        uint firstTile = is8Bit ? tile & ~1u : tile;
        address = ((firstTile + tileOffset.y * 32 + tileOffset.x * (is8Bit ? 2 : 1)) * 32 + inTile) & 0x7FFF;
    }

    if (is8Bit)
    {
        uint index = VRAM8(line, area, address);
        if (index == 0)
        {
            return Transparent;
        }

        return (dispcnt & (1u << 31)) != 0
            ? ExtendedPaletteColor(line, EngineAOBJExtendedPalette + engine, (attribute2 >> 12) * 256 + index)
            : PaletteColor(line, engine, 256 + index);
    }

    uint index = (VRAM8(line, area, address) >> ((pixel.x & 1) * 4)) & 0xF;
    return index == 0 ? Transparent : PaletteColor(line, engine, 256 + (attribute2 >> 12) * 16 + index);
}

ObjectPixel ObjectPixelAt(uint line, uint engine, int x)
{
    return ObjectPixelAt(line, engine, x, int(line), false, false);
}

MM3_NOINL ObjectPixel ObjectPixelAt(uint line, uint engine, int x, int objectLine, bool startsOnScreen, bool continues)
{
    ObjectPixel result = NoObject();
    uint bestRank = 0xFFFFFFFF;

    uint dispcnt = Register32(line, engine, DISPCNT);
    bool findsObjectWindow = (dispcnt & 0x8000) != 0;
    uint mosaic = Register(line, engine, MOSAIC);

    for (uint group = 0; group < ObjectGroups; group++)
    {
        uint objects = ObjectsOnLine(line, engine, group);
        while (objects != 0)
        {
            uint n = group * 32 + firstbitlow(objects);
            objects &= objects - 1;

            uint attribute0 = OAM16(line, engine, n * 8);
            uint attribute1 = OAM16(line, engine, n * 8 + 2);
            uint attribute2 = OAM16(line, engine, n * 8 + 4);
            uint mode = (attribute0 >> 10) & 3;
            uint rank = ((attribute2 >> 10) & 3) * 128 + n;
            if (mode == ModeWindow ? !findsObjectWindow || result.isInObjectWindow : rank >= bestRank)
            {
                continue;
            }

            if (mode == ModeBitmap && (attribute2 >> 12) == 0)
            {
                continue;
            }

            if ((startsOnScreen && (attribute0 & 0xFF) >= Lines) || (continues && mode == ModeWindow))
            {
                continue;
            }

            bool isAffine = (attribute0 & 0x100) != 0;
            bool isDoubleSize = isAffine && (attribute0 & 0x200) != 0;
            uint size = ObjectSizes[(attribute0 >> 14) * 4 + (attribute1 >> 14)];
            int width = int(size & 0xFF);
            int height = int(size >> 8);
            int boundsWidth = isDoubleSize ? width * 2 : width;
            int boundsHeight = isDoubleSize ? height * 2 : height;

            int left = int(attribute1 & 0x1FF);
            if (left >= 384)
            {
                left -= 512;
            }

            int2 texel = int2(x - left, continues ? objectLine - int(attribute0 & 0xFF) : int((line - (attribute0 & 0xFF)) & 0xFF));
            if (texel.x < 0 || texel.x >= boundsWidth || texel.y < 0 || texel.y >= boundsHeight)
            {
                continue;
            }

            if ((attribute0 & 0x1000) != 0)
            {
                texel.x = max(texel.x - Modulo(x, ((mosaic >> 8) & 0xF) + 1), 0);
                texel.y = max(texel.y - Modulo(objectLine, (mosaic >> 12) + 1), 0);
            }

            if (isAffine)
            {
                uint parameterGroup = ((attribute1 >> 9) & 0x1F) * 32;
                int pa = SignExtend(OAM16(line, engine, parameterGroup + 6), 16);
                int pb = SignExtend(OAM16(line, engine, parameterGroup + 14), 16);
                int pc = SignExtend(OAM16(line, engine, parameterGroup + 22), 16);
                int pd = SignExtend(OAM16(line, engine, parameterGroup + 30), 16);

                int2 fromCenter = texel - int2(boundsWidth, boundsHeight) / 2;
                texel = int2((pa * fromCenter.x + pb * fromCenter.y) >> 8, (pc * fromCenter.x + pd * fromCenter.y) >> 8) + int2(width, height) / 2;
                if (texel.x < 0 || texel.x >= width || texel.y < 0 || texel.y >= height)
                {
                    continue;
                }
            }
            else
            {
                if ((attribute1 & 0x1000) != 0) texel.x = width - 1 - texel.x;
                if ((attribute1 & 0x2000) != 0) texel.y = height - 1 - texel.y;
            }

            uint color = ObjectTexel(line, engine, attribute0, attribute2, uint(width), uint2(texel));
            if (color == Transparent)
            {
                continue;
            }

            if (mode == ModeWindow)
            {
                result.isInObjectWindow = true;
            }
            else
            {
                result.color = color;
                result.priority = (attribute2 >> 10) & 3;
                result.isSemiTransparent = mode == ModeSemiTransparent || mode == ModeBitmap;
                result.bitmapAlpha = mode == ModeBitmap ? (attribute2 >> 12) : 0;
                bestRank = rank;
            }
        }
    }

    return result;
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

uint BodyPlaneStart(uint tail, uint flags)
{
    return tail + ((flags & 1) != 0 ? 2 + 768 * 144 / 4 : 1) + ((flags & 64) != 0 ? ArtMapWords : 0);
}

// Replacement bodies share BG0 with the original GX scene. Keep closer fragments (damage digits) intact.
uint BodyPixel(uint rendered, uint tail, uint flags, float2 position, int2 pixel3D, uint line, int x)
{
    uint density = flags >> 24;
    uint start = BodyPlaneStart(tail, flags);
    uint2 pos = min(uint2(position * density), uint2(256, 192) * density - 1);
    uint rgba = frame[start + 256 * 192 + pos.y * 256 * density + pos.x];
    uint a = rgba >> 24;
    if (a == 0) return rendered;
    uint col = uint(x + int(Register(line, EngineA, BG0HOFS))) & 511;
    uint index = uint(pixel3D.y) * Width3D() + col * Scale3D() + uint(pixel3D.x) % Scale3D();
    if (col < 256 && (rendered >> 24) != 0 && rendering[DepthLayers() + index] < frame[start + line * 256 + uint(x)])
        return rendered;
    uint3 src = uint3(rgba, rgba >> 8, rgba >> 16) & 255;
    uint3 dst = uint3(rendered, rendered >> 8, rendered >> 16) & 63;
    uint3 rgb = ((src >> 2) * a + dst * (255 - a) + 127) / 255;
    return rgb.x | (rgb.y << 8) | (rgb.z << 16) | (31u << 24);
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
    // 只移动经过宿主核对的正文。按源坐标保留 WIN0、滚动和未解码字格。
    uint dialogStart = frame[MarginPolygonsStartWord] + frame[MarginPolygonCountWord] * 55;
    uint placement = engine == EngineA ? frame[dialogStart] : 0;
    if ((placement & 4) != 0)
    {
        if (line >= 144 && line < 191) window &= ~4u;
        if (x >= 4 && x < 92 && line >= 115 && line < 139) window &= ~2u;
    }
    int sourceX = x - (int((placement >> 8) & 255) - 4);
    int sourceY = int(line) - (int((placement >> 16) & 255) - 137);
    if ((placement & 1) != 0 && (sourceX != x || sourceY != int(line)))
    {
        window &= ~4u;
        if (sourceY >= 144 && sourceY < 191 && sourceX >= 0 && sourceX < 255 && x >= 0 && x < 256)
            window |= 4u;
    }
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
                if ((placement & 128) != 0 && !IsPastScreen(x))
                    rendered = BodyPixel(rendered, dialogStart, placement, position, pixel3D, line, x);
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
                uint color;
                if ((parameters.debugFlags & 4u) != 0)
                {
                    // 运行期诊断(debugFlags bit2 = 跳过 BG):整条 BG 取址链不执行，只剩 OBJ / 3D 层。
                    color = Transparent;
                }
                else if (bg == 2 && (placement & 1) != 0 && sourceY >= 144 && sourceY < 191 && sourceX >= 0 && sourceX < 255)
                {
                    color = BackgroundPixel(uint(sourceY), engine, bg, kind, sourceX);
                    uint2 sub = min(uint2(frac(position) * 3.0), uint2(2, 2));
                    uint i = ((uint(sourceY) - 144) * 3 + sub.y) * 768 + uint(sourceX) * 3 + sub.x;
                    uint ink = (frame[dialogStart + 2 + (i >> 2)] >> ((i & 3) * 8)) & 255;
                    if (ink == 1) color = Transparent;
                    else if (ink >= 2)
                    {
                        uint rgb = frame[dialogStart + 1];
                        uint level = (ink-2)*31/253;
                        color = (((rgb>>16)&255)*level/255) | ((((rgb>>8)&255)*level/255)<<5) | (((rgb&255)*level/255)<<10);
                    }
                }
                else if (bg == 1 && (placement & 2) != 0)
                {
                    int labelY = sourceY - (((placement >> 16) & 255) < 23 ? 76 : 0);
                    if (sourceX >= 4 && sourceX < 92 && labelY >= 115 && labelY < 139)
                        color = BackgroundPixel(uint(labelY), engine, bg, kind, sourceX);
                    else if (x >= 4 && x < 92 && line >= 115 && line < 139)
                        color = Transparent;
                    else color = BackgroundPixel(line, engine, bg, kind, x,frac(position));
                }
                else color = BackgroundPixel(line, engine, bg, kind, x,frac(position));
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
    int x = int(id.x / parameters.scale) - int(parameters.margin);
    uint y = id.y / parameters.scale;
    if (x >= 256 + int(parameters.margin) || y >= (parameters.sizing == SizingEven ? 2 * Lines : Lines))
    {
        return;
    }

    bool isScrolled = parameters.sizing == SizingScrolled || parameters.sizing == SizingCropped;
    bool isStacked = parameters.sizing == SizingEven || isScrolled;
    y = isScrolled ? (id.y + parameters.scroll) / parameters.scale : y;
    uint line = y % Lines;
    // Resolve the per-line VRAM bank configuration once per pixel (see PrepareVram in Common.slang).
    PrepareVram(line);
    bool isTop = isStacked ? y < Lines : parameters.sizing == SizingTopOnly;
    bool isEngineAOnTop = (LineWord(line, POWCNT1Word) & DisplaySwap) != 0;
    uint engine = isEngineAOnTop == isTop ? EngineA : EngineB;
    bool showsBothScreens = isScrolled && parameters.scroll < Lines * parameters.scale;
    float2 view = (float2(id.xy) + 0.5) / float(parameters.scale);
    float lineY = isScrolled ? (float(id.y + parameters.scroll) + 0.5) / float(parameters.scale) : view.y;
    float2 position = float2(view.x - float(parameters.margin), fmod(lineY, float(Lines)));

    // 输出像素直接映射到 3D 内部渲染坐标:列按 256 宽屏幕缩放,行按 192 行屏幕缩放。
    // 2D BG / OBJ 依旧使用上面的原版 256x192 坐标,只有 3D 层走这条高分辨率路径。
    uint scale3D = Scale3D();
    uint rowSource = isScrolled ? id.y + parameters.scroll : id.y;
    int column3D = int(id.x * scale3D / parameters.scale) - int(parameters.margin * scale3D);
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
    float3 rgb = float3(color) / 63.0;
    if (isTop && x >= 0 && x < 256)
    {
        uint tail = frame[MarginPolygonsStartWord] + frame[MarginPolygonCountWord] * 55;
        uint flags = frame[tail];
        if ((flags & 8) != 0)
        {
            uint start = BodyPlaneStart(tail, flags);
            uint bodyDensity = flags >> 24;
            if ((flags & 128) != 0) start += 256 * 192 * (1 + bodyDensity * bodyDensity);
            uint density = 1 + ((flags >> 4) & 3);
            uint2 samplePos = min(uint2(position * float(density)), uint2(256, 192) * density - 1);
            uint rgba = frame[start + samplePos.y * 256 * density + samplePos.x];
            rgb = lerp(rgb, float3(rgba & 255, (rgba >> 8) & 255, (rgba >> 16) & 255) / 255.0, float(rgba >> 24) / 255.0);
        }
    }
    // Tint only the white glyphs, before layout scaling or split HUD cropping.
    uint tint = parameters.nameTint;
    if (!isTop && tint != 0)
    {
        uint slot = tint >> 30;
        int left = (slot & 1) != 0 ? 164 : 4;
        uint top = (slot >> 1) * 96 + ((slot & 1) != 0 ? 76 : 2);
        if (x >= left && x < left + 88 && line >= top && line < top + 16)
        {
            float mask = smoothstep(0.75, 0.95, min(rgb.r, min(rgb.g, rgb.b)));
            float3 target = float3((tint >> 16) & 255, (tint >> 8) & 255, tint & 255) / 255.0;
            rgb = lerp(rgb, target, mask * float((tint >> 24) & 63) / 63.0);
        }
    }
    output[id.xy] = float4(rgb, 1);
}

uint3 CaptureSourceColor(uint line, uint x, uint capCnt, uint capW)
{
    uint captureSource = (capCnt >> 29) & 3u;
    uint eva = min(capCnt & 0x1Fu, 16u);
    uint evb = min((capCnt >> 8) & 0x1Fu, 16u);
    uint dispcnt = Register32(line, EngineA, DISPCNT);

    uint3 colorA = uint3(0, 0, 0);
    if (captureSource != 1u)
    {
        if (((capCnt >> 24) & 1u) != 0u)
        {
            uint scale3D = Scale3D();
            uint rendered = rendering[Output3D() + (line * scale3D) * Width3D() + (x * scale3D)];
            if ((rendered >> 24) != 0u)
            {
                colorA = uint3(rendered & 0x3Fu, (rendered >> 8) & 0x3Fu, (rendered >> 16) & 0x3Fu) >> 1;
            }
        }
        else
        {
            uint powcnt1 = LineWord(line, POWCNT1Word);
            uint3 raw;
            if ((powcnt1 & BothLCDsEnable) == 0u || (powcnt1 & EnginePower[EngineA]) == 0u)
            {
                raw = Black;
            }
            else if (((dispcnt >> 16) & 3u) == 0u || (dispcnt & 0x80u) != 0u)
            {
                raw = White;
            }
            else
            {
                int scale3D = int(Scale3D());
                raw = GraphicsColor(line, EngineA, int(x), 0u, false, float2(float(x), float(line)), int2(int(x) * scale3D, int(line) * scale3D));
            }
            colorA = ApplyMasterBrightness(raw, Register(line, EngineA, MASTER_BRIGHT)) >> 1;
        }
    }

    if (captureSource == 0u)
    {
        return colorA;
    }

    uint3 colorB = uint3(0, 0, 0);
    if (((capCnt >> 25) & 1u) == 0u)
    {
        uint readBank = (dispcnt >> 18) & 3u;
        uint readOffset = (((capCnt >> 26) & 3u) * 0x8000u + (line * capW + x) * 2u) & 0x1FFFFu;
        uint word = BankWord(line, readBank, readOffset & ~3u);
        uint c = (word >> ((readOffset & 2u) * 8u)) & 0x7FFFu;
        colorB = Channels(c);
    }

    if (captureSource == 1u)
    {
        return colorB;
    }

    return min((colorA * eva + colorB * evb) >> 4, uint3(31u, 31u, 31u));
}

uint PackRGB555(uint3 color)
{
    return 0x8000u | (color.x & 31u) | ((color.y & 31u) << 5) | ((color.z & 31u) << 10);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void CaptureDisplay(uint3 id : SV_DispatchThreadID)
{
    uint capCnt = parameters.captureCnt;
    uint sizeMode = (capCnt >> 20) & 3u;
    uint capW = sizeMode == 0u ? 128u : 256u;
    uint capH = sizeMode == 0u ? 128u : sizeMode == 1u ? 64u : sizeMode == 2u ? 128u : 192u;
    uint x0 = id.x * 2u;
    uint y = id.y;
    if (x0 >= capW || y >= capH)
    {
        return;
    }

    uint bank = (capCnt >> 16) & 3u;
    uint writeOffset = ((capCnt >> 18) & 3u) * 0x8000u;
    uint c0 = PackRGB555(CaptureSourceColor(y, x0, capCnt, capW));
    uint c1 = PackRGB555(CaptureSourceColor(y, x0 + 1u, capCnt, capW));
    uint dstByte = (writeOffset + (y * capW + x0) * 2u) & 0x1FFFCu;
    vramCapture[bank * 0x8000u + (dstByte >> 2)] = c0 | (c1 << 16);
}
