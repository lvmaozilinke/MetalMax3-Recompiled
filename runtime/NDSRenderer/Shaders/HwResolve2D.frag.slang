struct HwCompLineInfo
{
    uint dispcnt;         // hiddenLayers << 8 already masked out
    uint bg01Cnt;         // bg0Cnt | (bg1Cnt << 16)
    uint bg23Cnt;         // bg2Cnt | (bg3Cnt << 16)
    uint bldCntAlpha;     // bldcnt | (bldalpha << 16)
    uint bldYMaster;      // bldy | (masterBright << 16)
    uint win01H;          // win0h | (win1h << 16)
    uint winInOut;        // winin | (winout << 16)
    uint activeWinBg0H;   // (activeWindows & 0xFFFF) | ((bg0Hofs & 0xFFFF) << 16)
    uint backdropPowcnt;  // backdropBgr555 | ((powcnt1 & 0xFFFF) << 16)
    uint marginWin0;
    uint marginWin1;
    uint bgKinds;         // 4 x 4-bit BackgroundKind for BG 0..3
};

struct HwCompPushConstants
{
    uint scale;
    uint margin;
    uint sizing;
    uint scale3D;
    uint hasMarginBg;
    uint debugFlags;
    uint width3D;
    uint lines3D;
};

[[vk::binding(0, 0)]] StructuredBuffer<HwCompLineInfo> lineInfo;
[[vk::binding(1, 0)]] StructuredBuffer<uint> bgPlanes;
[[vk::binding(2, 0)]] StructuredBuffer<uint> objPlane;
[[vk::binding(3, 0)]] StructuredBuffer<uint> marginBg;

[[vk::push_constant]] ConstantBuffer<HwCompPushConstants> pc;

struct PackFragIn
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 uv : TEXCOORD0;
};

struct ResolveOut
{
    float4 rt0 : SV_Target0; // (flat2D / 63, mode / 255)
    float4 rt1 : SV_Target1; // (top2D / 255, param / 255)
};

static const uint Lines = 192u;
static const uint MarginSpan = 96u;
static const uint BothLCDsEnable = 1u << 0;
static const uint DisplaySwap = 1u << 15;
static const uint LayerOBJ = 4u;
static const uint LayerBackdrop = 5u;
static const uint WindowEffects = 1u << 5;
static const uint Transparent = 0xFFFFFFFFu;
static const uint NoMarginWindow = 0x80008000u;
static const uint KindNone = 0u;
static const uint Kind3D = 5u;
static const uint3 Black = uint3(0u, 0u, 0u);
static const uint3 White = uint3(63u, 63u, 63u);

struct ObjectPixel
{
    uint color;
    uint priority;
    bool isSemiTransparent;
    uint bitmapAlpha;
    bool isInObjectWindow;
};

struct LayerPixel
{
    uint3 color;
    uint layer;
};

uint3 Channels(uint color)
{
    return uint3(color & 31u, (color >> 5) & 31u, (color >> 10) & 31u);
}

LayerPixel TwoDPixel(uint color, uint layer)
{
    LayerPixel p;
    p.color = Channels(color) * 2u;
    p.layer = layer;
    return p;
}

uint BgCnt(HwCompLineInfo li, uint bg)
{
    if (bg == 0u) return li.bg01Cnt & 0xFFFFu;
    if (bg == 1u) return li.bg01Cnt >> 16;
    if (bg == 2u) return li.bg23Cnt & 0xFFFFu;
    return li.bg23Cnt >> 16;
}

uint BgKind(uint bgKinds, uint bg)
{
    return (bgKinds >> (bg * 4u)) & 0xFu;
}

int SignExtend16(uint v)
{
    return int(v << 16) >> 16;
}

bool IsInsideSpan(int x, int left, int right)
{
    return left <= right ? (x >= left && x < right) : (x >= left || x < right);
}

bool IsInsideWindow(HwCompLineInfo li, uint win, int x)
{
    uint activeWindows = li.activeWinBg0H & 0xFFFFu;
    if ((activeWindows & (1u << win)) == 0u)
    {
        return false;
    }

    int origX = x;
    bool isMargin = (x < 0 || x >= 256);
    if (isMargin)
    {
        uint edges = (win == 0u) ? li.marginWin0 : li.marginWin1;
        if (edges != NoMarginWindow)
        {
            return IsInsideSpan(x, SignExtend16(edges & 0xFFFFu), SignExtend16(edges >> 16));
        }
    }

    uint horizontal = (win == 0u) ? (li.win01H & 0xFFFFu) : (li.win01H >> 16);
    int x1 = int(horizontal >> 8);
    int x2 = int(horizontal & 0xFFu);
    if (x1 == 0 && x2 == 0)
    {
        return false;
    }

    if (x2 == 0 || x1 > x2)
    {
        x2 = 256;
    }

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

uint WindowControl(HwCompLineInfo li, int x, bool isInObjectWindow)
{
    uint dispcnt = li.dispcnt;
    if ((dispcnt & 0xE000u) == 0u)
    {
        return 0x3Fu;
    }
    if ((dispcnt & 0x2000u) != 0u && IsInsideWindow(li, 0u, x))
    {
        return li.winInOut & 0x3Fu;
    }
    if ((dispcnt & 0x4000u) != 0u && IsInsideWindow(li, 1u, x))
    {
        return (li.winInOut >> 8) & 0x3Fu;
    }
    if ((dispcnt & 0x8000u) != 0u && isInObjectWindow)
    {
        return (li.winInOut >> 24) & 0x3Fu;
    }
    return (li.winInOut >> 16) & 0x3Fu;
}

uint3 ApplyMasterBrightness(uint3 color, uint masterBright)
{
    uint factor = min(masterBright & 0x1Fu, 16u);
    uint mode = masterBright >> 14;
    if (mode == 1u) return color + ((63u - color) * factor) / 16u;
    if (mode == 2u) return color - (color * factor) / 16u;
    return color;
}

uint3 CompositeLayers2D(HwCompLineInfo li, LayerPixel top, LayerPixel under, uint window, ObjectPixel object)
{
    if ((window & WindowEffects) == 0u)
    {
        return top.color;
    }

    uint blend = li.bldCntAlpha & 0xFFFFu;
    uint effect = (blend >> 6) & 3u;
    bool underIsSecondTarget = (blend & (0x100u << under.layer)) != 0u;
    bool isSemiTransparent = (top.layer == LayerOBJ) && object.isSemiTransparent;
    bool topIsFirstTarget = isSemiTransparent || ((blend & (1u << top.layer)) != 0u);

    if (underIsSecondTarget && (isSemiTransparent || (effect == 1u && topIsFirstTarget)))
    {
        uint alpha = li.bldCntAlpha >> 16;
        uint eva = min(alpha & 0x1Fu, 16u);
        uint evb = min((alpha >> 8) & 0x1Fu, 16u);
        if (top.layer == LayerOBJ && object.bitmapAlpha != 0u)
        {
            eva = object.bitmapAlpha + 1u;
            evb = 16u - eva;
        }
        return min((((top.color >> 1) * eva) + ((under.color >> 1) * evb)) >> 4, uint3(31u, 31u, 31u)) * 2u;
    }

    uint bldy = li.bldYMaster & 0xFFFFu;
    if (effect == 2u && topIsFirstTarget)
    {
        uint evy = min(bldy & 0x1Fu, 16u);
        uint3 c = top.color >> 1;
        c += ((31u - c) * evy) >> 4;
        return c * 2u;
    }

    if (effect == 3u && topIsFirstTarget)
    {
        uint evy = min(bldy & 0x1Fu, 16u);
        uint3 c = top.color >> 1;
        c -= (c * evy) >> 4;
        return c * 2u;
    }

    return top.color;
}

[shader("fragment")]
ResolveOut main(PackFragIn input)
{
    ResolveOut o;
    uint2 id = uint2(input.position.xy);
    int x = int(id.x) - int(pc.margin);
    uint line = id.y % Lines;
    bool isTop = (pc.sizing == 0u) ? (id.y < Lines) : (pc.sizing == 1u);
    uint powcnt1 = lineInfo[line].backdropPowcnt >> 16;
    bool isEngineAOnTop = (powcnt1 & DisplaySwap) != 0u;
    uint engine = (isEngineAOnTop == isTop) ? 0u : 1u;

    HwCompLineInfo li = lineInfo[engine * Lines + line];
    uint dispcnt = li.dispcnt;
    uint displayMode = (dispcnt >> 16) & 3u;
    uint masterBright = li.bldYMaster >> 16;
    uint enginePowerMask = (engine == 0u) ? (1u << 1) : (1u << 9);

    bool canDisplayGraphics = (powcnt1 & BothLCDsEnable) != 0u && displayMode == 1u &&
                              (powcnt1 & enginePowerMask) != 0u && (dispcnt & 0x80u) == 0u;
    if (!canDisplayGraphics)
    {
        uint3 color;
        if ((powcnt1 & BothLCDsEnable) == 0u) color = Black;
        else if (displayMode == 0u) color = White;
        else
        {
            if ((powcnt1 & enginePowerMask) == 0u) color = (engine == 0u) ? Black : White;
            else color = White;
            color = ApplyMasterBrightness(color, masterBright);
        }
        o.rt0 = float4(float3(color) / 63.0, 0.0);
        o.rt1 = float4(0.0, 0.0, 0.0, 0.0);
        return o;
    }

    ObjectPixel object;
    object.color = Transparent;
    object.priority = 4u;
    object.isSemiTransparent = false;
    object.bitmapAlpha = 0u;
    object.isInObjectWindow = false;

    bool onScreen = (x >= 0 && x < 256);
    if (onScreen)
    {
        uint packed = objPlane[id.y * 256u + uint(x)];
        if ((packed & (1u << 31)) != 0u)
        {
            object.color = packed & 0x7FFFu;
            object.priority = (packed >> 15) & 7u;
            object.isSemiTransparent = ((packed >> 18) & 1u) != 0u;
            object.bitmapAlpha = (packed >> 19) & 0x1Fu;
            object.isInObjectWindow = ((packed >> 24) & 1u) != 0u;
        }
    }

    uint window = WindowControl(li, x, object.isInObjectWindow);
    if ((window & (1u << LayerOBJ)) == 0u)
    {
        object.color = Transparent;
    }

    LayerPixel top2D = TwoDPixel(li.backdropPowcnt & 0x7FFFu, LayerBackdrop);
    LayerPixel under2D = top2D;
    uint topPrio = 4u;
    uint underPrio = 4u;
    uint found = 0u;

    uint bgPrio[4];
    bool bgShown[4];
    bool skipBg = (pc.debugFlags & 4u) != 0u;
    uint bgPlaneRow = (engine * Lines + line) * 1024u;
    uint marginRowBase = (engine * Lines + line) * 4u * (MarginSpan * 2u);
    uint mCol = 0u;
    bool inMarginBounds = !onScreen && x >= -int(MarginSpan) && x < 256 + int(MarginSpan);
    if (inMarginBounds)
    {
        mCol = (x < 0) ? uint(x + int(MarginSpan)) : uint(x - 256 + int(MarginSpan));
    }

    [unroll]
    for (uint bg = 0u; bg < 4u; bg++)
    {
        uint kind = BgKind(li.bgKinds, bg);
        bool shown = (kind != Kind3D) && (kind != KindNone) && ((dispcnt & (0x100u << bg)) != 0u) && ((window & (1u << bg)) != 0u);
        bgShown[bg] = shown;
        bgPrio[bg] = shown ? (BgCnt(li, bg) & 3u) : 4u;
    }

    for (uint priority = 0u; priority < 4u && found < 2u; priority++)
    {
        if (object.color != Transparent && object.priority == priority)
        {
            if (found == 0u) { top2D = TwoDPixel(object.color, LayerOBJ); topPrio = priority; }
            else { under2D = TwoDPixel(object.color, LayerOBJ); underPrio = priority; }
            found++;
        }

        for (uint bg = 0u; bg < 4u && found < 2u; bg++)
        {
            if (!bgShown[bg] || bgPrio[bg] != priority)
            {
                continue;
            }

            uint color = Transparent;
            if (!skipBg)
            {
                if (onScreen)
                {
                    uint packed = bgPlanes[bgPlaneRow + (bg * 256u) + uint(x)];
                    color = (packed >> 24) == 0u ? Transparent : (packed & 0x7FFFu);
                }
                else if (inMarginBounds && (pc.hasMarginBg & (1u << (engine * 4u + bg))) != 0u)
                {
                    color = marginBg[marginRowBase + bg * (MarginSpan * 2u) + mCol];
                }
            }
            if (color == Transparent)
            {
                continue;
            }

            LayerPixel pixel = TwoDPixel(color, bg);
            if (found == 0u) { top2D = pixel; topPrio = priority; }
            else { under2D = pixel; underPrio = priority; }
            found++;
        }
    }

    uint3 flat2D = ApplyMasterBrightness(CompositeLayers2D(li, top2D, under2D, window, object), masterBright);
    o.rt0 = float4(float3(flat2D) / 63.0, 0.0);
    o.rt1 = float4(0.0, 0.0, 0.0, 0.0);

    bool bg0Shown = (engine == 0u) && ((dispcnt & 0x100u) != 0u) && (BgKind(li.bgKinds, 0u) == Kind3D) && ((window & 1u) != 0u);
    uint bg0Prio = bg0Shown ? (li.bg01Cnt & 3u) : 4u;
    bool canHave3D = bg0Shown && (bg0Prio < underPrio || (bg0Prio == underPrio && under2D.layer != LayerOBJ));
    if (!canHave3D)
    {
        return o;
    }

    uint blend = li.bldCntAlpha & 0xFFFFu;
    uint effect = (blend >> 6) & 3u;
    bool winFx = (window & WindowEffects) != 0u;
    uint bldy = li.bldYMaster & 0xFFFFu;

    bool threeDInFront = (bg0Prio < topPrio) || (bg0Prio == topPrio && top2D.layer != LayerOBJ);
    uint mode = 0u;
    if (threeDInFront)
    {
        if ((blend & (0x100u << top2D.layer)) != 0u)
        {
            mode = 2u;
            o.rt1 = float4(float3(top2D.color) / 255.0, 0.0);
        }
        else if (winFx && effect == 2u && (blend & 1u) != 0u)
        {
            mode = 3u;
            o.rt1 = float4(0.0, 0.0, 0.0, float(min(bldy & 0x1Fu, 16u)) / 255.0);
        }
        else if (winFx && effect == 3u && (blend & 1u) != 0u)
        {
            mode = 4u;
            o.rt1 = float4(0.0, 0.0, 0.0, float(min(bldy & 0x1Fu, 16u)) / 255.0);
        }
        else
        {
            mode = 1u;
        }
    }
    else
    {
        bool isSemiTransparent = (top2D.layer == LayerOBJ) && object.isSemiTransparent;
        bool topIsFirstTarget = isSemiTransparent || ((blend & (1u << top2D.layer)) != 0u);
        if (winFx && ((blend & 0x100u) != 0u) && (isSemiTransparent || (effect == 1u && topIsFirstTarget)))
        {
            if (top2D.layer == LayerOBJ && object.bitmapAlpha != 0u)
            {
                mode = 6u;
                o.rt1 = float4(float3(top2D.color) / 255.0, float(object.bitmapAlpha + 1u) / 255.0);
            }
            else
            {
                mode = 5u;
                o.rt1 = float4(float3(top2D.color) / 255.0, 0.0);
            }
        }
    }

    o.rt0.a = float(mode) / 255.0;
    return o;
}
