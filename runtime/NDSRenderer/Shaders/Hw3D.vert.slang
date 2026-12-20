struct Hw3DVertexInput
{
    [[vk::location(0)]] float2 position : POSITION;
    [[vk::location(1)]] float depth : TEXCOORD0;
    [[vk::location(2)]] float w : TEXCOORD1;
    [[vk::location(3)]] float4 color : COLOR0;
    [[vk::location(4)]] float2 uv : TEXCOORD2;
    [[vk::location(5)]] uint4 texInfo : TEXCOORD3;
};

struct Hw3DVertexOutput
{
    float4 position : SV_Position;
    [[vk::location(0)]] float4 color : TEXCOORD0;
    [[vk::location(1)]] float2 uv : TEXCOORD1;
    [[vk::location(2)]] float depth : TEXCOORD2;
    [[vk::location(3)]] nointerpolation uint4 texInfo : TEXCOORD3;
};

[shader("vertex")]
Hw3DVertexOutput main(Hw3DVertexInput input)
{
    Hw3DVertexOutput output;
    // input.position is already NDC for the 256x192 offscreen target.
    // Multiplying by w produces the clip-space form so the fixed-function
    // perspective interpolation (1/w) matches the NDS normalizedW semantics.
    output.position = float4(input.position * input.w, input.depth * input.w, input.w);
    output.color = input.color;
    output.uv = input.uv;
    output.depth = input.depth;
    output.texInfo = input.texInfo;
    return output;
}
