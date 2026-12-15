struct Hw3DFragmentInput
{
    [[vk::location(0)]] float4 color : TEXCOORD0;
    [[vk::location(1)]] float2 uv : TEXCOORD1;
    [[vk::location(2)]] float depth : TEXCOORD2;
};

struct Hw3DPushConstants
{
    uint debugMode;
};

[[vk::push_constant]] ConstantBuffer<Hw3DPushConstants> pc;

[shader("fragment")]
float4 main(Hw3DFragmentInput input) : SV_Target0
{
    uint mode = pc.debugMode;
    if (mode == 1u)
    {
        return float4(input.depth, input.depth, input.depth, 1.0);
    }
    if (mode == 2u)
    {
        float2 checker = floor(input.uv * 16.0);
        float c = (checker.x + checker.y) - 2.0 * floor((checker.x + checker.y) * 0.5);
        return float4(c, c, c, 1.0);
    }
    if (mode == 3u)
    {
        return float4(1.0, 1.0, 1.0, 1.0);
    }
    // 3D intermediate bytes are NDS 6-bit RGB and 5-bit alpha stored directly
    // in R8G8B8A8_UNORM (divide by 255 so UNORM stores the exact low bits).
    return outputColor(input.color);
}

float4 outputColor(float4 color)
{
    return color / 255.0;
}
