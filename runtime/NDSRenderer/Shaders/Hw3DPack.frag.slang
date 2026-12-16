[[vk::binding(0, 0)]] Texture2D<float4> sceneColor;

struct PackFragIn
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 uv : TEXCOORD0;
};

[shader("fragment")]
float4 main(PackFragIn input) : SV_Target0
{
    int2 coord = clamp(int2(input.position.xy), int2(0, 0), int2(255, 191));
    float4 c = sceneColor.Load(int3(coord, 0));
    float3 rgb6 = floor(clamp(c.rgb, 0.0, 1.0) * 63.0 + 0.5);
    float a5 = floor(clamp(c.a, 0.0, 1.0) * 31.0 + 0.5);
    return float4(rgb6 / 255.0, a5 / 255.0);
}
