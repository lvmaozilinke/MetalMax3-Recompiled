struct HwCompLineInfo
{
    uint dispcnt;
    uint bg01Cnt;
    uint bg23Cnt;
    uint bldCntAlpha;
    uint bldYMaster;
    uint win01H;
    uint winInOut;
    uint activeWinBg0H;
    uint backdropPowcnt;
    uint marginWin0;
    uint marginWin1;
    uint bgKinds;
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

[[vk::binding(0, 0)]] Texture2D<float4> rt0;
[[vk::binding(1, 0)]] Texture2D<float4> rt1;
[[vk::binding(2, 0)]] Texture2D<float4> hw3dScreen;
[[vk::binding(3, 0)]] Texture2D<float4> hw3dLeft;
[[vk::binding(4, 0)]] Texture2D<float4> hw3dRight;
[[vk::binding(5, 0)]] StructuredBuffer<HwCompLineInfo> lineInfo;

[[vk::push_constant]] ConstantBuffer<HwCompPushConstants> pc;

struct PackFragIn
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 uv : TEXCOORD0;
};

uint3 ApplyMasterBrightness(uint3 color, uint masterBright)
{
    uint factor = min(masterBright & 0x1Fu, 16u);
    uint mode = masterBright >> 14;
    if (mode == 1u) return color + ((63u - color) * factor) / 16u;
    if (mode == 2u) return color - (color * factor) / 16u;
    return color;
}

[shader("fragment")]
float4 main(PackFragIn input) : SV_Target0
{
    uint2 outPos = uint2(input.position.xy);
    uint2 nativePos = outPos / pc.scale;
    float4 r0 = rt0.Load(int3(int2(nativePos), 0));
    uint mode = uint(r0.a * 255.0 + 0.5);
    if (mode == 0u)
    {
        return float4(r0.rgb, 1.0);
    }

    uint line = nativePos.y % 192u;
    int x = int(nativePos.x) - int(pc.margin);
    HwCompLineInfo li = lineInfo[line];
    uint bg0Hofs = li.activeWinBg0H >> 16;

    uint row3D = (outPos.y * pc.scale3D / pc.scale) % pc.lines3D;
    int marginScaled = int(pc.margin * pc.scale);
    int col3DRaw = (pc.scale == pc.scale3D)
        ? (int(outPos.x) - marginScaled)
        : int(floor(float(int(outPos.x) - marginScaled) * float(pc.scale3D) / float(pc.scale)));

    float4 c3dRaw = float4(0.0, 0.0, 0.0, 0.0);
    if (x < 0 || x >= 256)
    {
        int hofsSigned = int((bg0Hofs & 0x1FFu) << 23) >> 23;
        int rendered = x + hofsSigned;
        int w3d = int(pc.width3D);
        if (rendered < 0)
        {
            int col = col3DRaw + w3d;
            if (col >= 0 && col < w3d)
            {
                c3dRaw = hw3dLeft.Load(int3(col, int(row3D), 0));
            }
        }
        else if (rendered >= 256)
        {
            int col = col3DRaw - w3d;
            if (col >= 0 && col < w3d)
            {
                c3dRaw = hw3dRight.Load(int3(col, int(row3D), 0));
            }
        }
        else
        {
            if (col3DRaw >= 0 && col3DRaw < w3d)
            {
                c3dRaw = hw3dScreen.Load(int3(col3DRaw, int(row3D), 0));
            }
        }
    }
    else
    {
        uint scrolled = uint(x + int(bg0Hofs)) & 0x1FFu;
        if (scrolled >= 256u)
        {
            return float4(r0.rgb, 1.0);
        }
        uint col3d = scrolled * pc.scale3D + (uint(col3DRaw) % pc.scale3D);
        c3dRaw = hw3dScreen.Load(int3(int(col3d), int(row3D), 0));
    }

    uint a3d = uint(clamp(c3dRaw.a, 0.0, 1.0) * 31.0 + 0.5);
    if (a3d == 0u)
    {
        return float4(r0.rgb, 1.0);
    }

    uint3 c3d = uint3(clamp(c3dRaw.rgb, 0.0, 1.0) * 63.0 + 0.5);
    uint3 outColor = c3d;

    if (mode == 2u)
    {
        float4 r1 = rt1.Load(int3(int2(nativePos), 0));
        uint3 under2d = uint3(r1.rgb * 255.0 + 0.5);
        uint eva = a3d + 1u;
        outColor = (eva == 32u) ? c3d : (((c3d * eva) + (under2d * (32u - eva)) + 16u) >> 5);
    }
    else if (mode == 3u)
    {
        float4 r1 = rt1.Load(int3(int2(nativePos), 0));
        uint evy = uint(r1.a * 255.0 + 0.5);
        outColor = c3d + (((63u - c3d) * evy) >> 4);
    }
    else if (mode == 4u)
    {
        float4 r1 = rt1.Load(int3(int2(nativePos), 0));
        uint evy = uint(r1.a * 255.0 + 0.5);
        outColor = c3d - ((c3d * evy) >> 4);
    }
    else if (mode == 5u)
    {
        float4 r1 = rt1.Load(int3(int2(nativePos), 0));
        uint3 top2d = uint3(r1.rgb * 255.0 + 0.5);
        uint alpha = li.bldCntAlpha >> 16;
        uint eva = min(alpha & 0x1Fu, 16u);
        uint evb = min((alpha >> 8) & 0x1Fu, 16u);
        outColor = min(((top2d * eva) + (c3d * evb)) >> 4, uint3(63u, 63u, 63u));
    }
    else if (mode == 6u)
    {
        float4 r1 = rt1.Load(int3(int2(nativePos), 0));
        uint3 top2d = uint3(r1.rgb * 255.0 + 0.5);
        uint eva = min(uint(r1.a * 255.0 + 0.5), 16u);
        uint evb = 16u - eva;
        outColor = min(((top2d * eva) + (c3d * evb)) >> 4, uint3(63u, 63u, 63u));
    }

    uint masterBright = li.bldYMaster >> 16;
    if ((masterBright >> 14) != 0u)
    {
        outColor = ApplyMasterBrightness(outColor, masterBright);
    }
    return float4(float3(outColor) / 63.0, 1.0);
}
