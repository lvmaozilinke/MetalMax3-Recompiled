struct Hw3DFragmentInput
{
    [[vk::location(0)]] float4 color : TEXCOORD0;
    [[vk::location(1)]] float2 uv : TEXCOORD1;
    [[vk::location(2)]] float depth : TEXCOORD2;
    [[vk::location(3)]] nointerpolation uint4 texInfo : TEXCOORD3;
};

struct Hw3DUniforms
{
    uint disp3dcnt;
    uint alphaTestRef;
    uint fogColor;
    uint fogOffset;
    uint4 fogTable[8];
    uint4 toonTable[8];
};

[[vk::binding(0, 0)]] Texture2D<float4> atlasTex;
[[vk::binding(1, 0)]] ConstantBuffer<Hw3DUniforms> ubo;

struct Hw3DPushConstants
{
    uint debugMode;
};

[[vk::push_constant]] ConstantBuffer<Hw3DPushConstants> pc;

uint ReadTable32(uint4 tbl[8], uint idx)
{
    uint clamped = min(idx, 31u);
    uint4 v = tbl[clamped >> 2];
    uint lane = clamped & 3u;
    if (lane == 0u) return v.x;
    if (lane == 1u) return v.y;
    if (lane == 2u) return v.z;
    return v.w;
}

uint Expand5To6(uint c5)
{
    return c5 == 0u ? 0u : (c5 * 2u + 1u);
}

uint FogDensity(uint depth)
{
    uint shift = (ubo.disp3dcnt >> 8) & 0xFu;
    uint index = 0u;
    uint fraction = 0u;
    if (depth >= ubo.fogOffset)
    {
        uint diff = (depth - ubo.fogOffset) >> 2;
        if (shift >= 17u || (diff >> (17u - shift)) >= 32u)
        {
            index = 32u;
            fraction = 0u;
        }
        else
        {
            uint scaled = diff << shift;
            index = scaled >> 17;
            fraction = scaled & 0x1FFFFu;
        }
    }

    uint lowerIdx = index == 0u ? 0u : index - 1u;
    uint upperIdx = min(index, 31u);
    uint lower = ReadTable32(ubo.fogTable, lowerIdx) & 0x7Fu;
    uint upper = ReadTable32(ubo.fogTable, upperIdx) & 0x7Fu;
    uint density = (lower * (0x20000u - fraction) + upper * fraction) >> 17;
    return density >= 127u ? 128u : density;
}

[shader("fragment")]
float4 main(Hw3DFragmentInput input) : SV_Target0
{
    uint dbg = pc.debugMode;
    if (dbg == 1u)
    {
        return float4(input.depth, input.depth, input.depth, 1.0);
    }
    if (dbg == 2u)
    {
        float2 checker = floor(input.uv * 0.25);
        float c = (checker.x + checker.y) - 2.0 * floor((checker.x + checker.y) * 0.5);
        return float4(c, c, c, 1.0);
    }
    if (dbg == 3u)
    {
        return float4(1.0, 1.0, 1.0, 1.0);
    }

    uint3 vcol = uint3(clamp(floor(input.color.rgb + 0.5), 0.0, 63.0));
    uint polyAlpha = uint(clamp(floor(input.color.a + 0.5), 0.0, 31.0));
    uint flags = input.texInfo.z;
    uint mode = (flags >> 5) & 3u;
    bool isShaded = (mode == 2u);
    bool isHighlight = isShaded && ((ubo.disp3dcnt & 2u) != 0u);

    uint3 shade = uint3(0u, 0u, 0u);
    if (isShaded)
    {
        uint toonPacked = ReadTable32(ubo.toonTable, vcol.x >> 1);
        shade = uint3(toonPacked & 0x3Fu, (toonPacked >> 8) & 0x3Fu, (toonPacked >> 16) & 0x3Fu);
        if (!isHighlight)
        {
            vcol = shade;
        }
    }

    uint3 finalRgb;
    uint finalAlpha;
    if ((flags & 1u) == 0u || (ubo.disp3dcnt & 1u) == 0u)
    {
        if (isHighlight)
        {
            finalRgb = min(uint3(vcol.x, vcol.x, vcol.x) + shade, uint3(63u, 63u, 63u));
        }
        else
        {
            finalRgb = vcol;
        }
        finalAlpha = polyAlpha;
    }
    else
    {
        int texW = max(int(input.texInfo.y & 0xFFFFu), 1);
        int texH = max(int(input.texInfo.y >> 16), 1);
        int s = int(floor(input.uv.x));
        int t = int(floor(input.uv.y));

        if ((flags & 2u) != 0u)
        {
            int sm = s & (texW - 1);
            s = ((flags & 8u) != 0u && (s & texW) != 0) ? (texW - 1 - sm) : sm;
        }
        else
        {
            s = clamp(s, 0, texW - 1);
        }

        if ((flags & 4u) != 0u)
        {
            int tm = t & (texH - 1);
            t = ((flags & 16u) != 0u && (t & texH) != 0) ? (texH - 1 - tm) : tm;
        }
        else
        {
            t = clamp(t, 0, texH - 1);
        }

        int atlasX = clamp(int(input.texInfo.x & 0xFFFFu) + s, 0, 1023);
        int atlasY = clamp(int(input.texInfo.x >> 16) + t, 0, 1023);
        float4 rawTex = atlasTex.Load(int3(atlasX, atlasY, 0));
        uint3 texRgb = uint3(rawTex.rgb * 255.0 + 0.5);
        uint texA = uint(rawTex.a * 255.0 + 0.5);

        uint texA6 = Expand5To6(texA);
        uint polyA6 = Expand5To6(polyAlpha);
        uint modA = ((texA6 + 1u) * (polyA6 + 1u) - 1u) >> 7;

        if (isHighlight)
        {
            finalRgb = min((((texRgb + 1u) * (shade + 1u) - 1u) >> 6) + shade, uint3(63u, 63u, 63u));
            finalAlpha = modA;
        }
        else if ((mode & 1u) != 0u)
        {
            finalRgb = texA == 0u ? vcol
                : (texA == 31u ? texRgb
                : ((texRgb * texA6 + vcol * (63u - texA6)) >> 6));
            finalAlpha = polyAlpha;
        }
        else
        {
            finalRgb = ((texRgb + 1u) * (vcol + 1u) - 1u) >> 6;
            finalAlpha = modA;
        }
    }

    // NDS discards pixels with alpha <= alphaTestRef (including alpha == 0 when AlphaTest is off).
    if (finalAlpha <= ubo.alphaTestRef)
    {
        discard;
    }

    // NDS per-pixel Fog when DISP3DCNT bit7 (FogEnable) and polygon bit15 (FogFlag) are set.
    if ((ubo.disp3dcnt & 0x80u) != 0u && (flags & 0x80u) != 0u)
    {
        uint depth24 = uint(clamp(input.depth, 0.0, 1.0) * 16777215.0 + 0.5);
        uint shift = (ubo.disp3dcnt >> 8) & 0xFu;
        uint firstBoundary = ubo.fogOffset + (0x80000u >> shift);
        uint fogAlpha = depth24 < firstBoundary ? 31u : ((ubo.fogColor >> 16) & 0x1Fu);
        uint density = FogDensity(depth24);
        if ((ubo.disp3dcnt & 0x40u) == 0u)
        {
            uint3 fogRgb = uint3(
                Expand5To6(ubo.fogColor & 0x1Fu),
                Expand5To6((ubo.fogColor >> 5) & 0x1Fu),
                Expand5To6((ubo.fogColor >> 10) & 0x1Fu));
            finalRgb = (fogRgb * density + finalRgb * (128u - density)) >> 7;
        }
        finalAlpha = (fogAlpha * density + finalAlpha * (128u - density)) >> 7;
    }

    // Full [0, 1] output so hardware SrcAlpha/InvSrcAlpha blending works at full NDS dynamic range.
    return float4(float3(finalRgb) / 63.0, float(finalAlpha) / 31.0);
}
