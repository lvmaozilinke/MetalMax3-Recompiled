struct PackVertOut
{
    float4 position : SV_Position;
    [[vk::location(0)]] float2 uv : TEXCOORD0;
};

[shader("vertex")]
PackVertOut main(uint vertexId : SV_VertexID)
{
    PackVertOut o;
    float2 uv = float2(float((vertexId << 1) & 2u), float(vertexId & 2u));
    o.uv = uv;
    o.position = float4(uv * 2.0 - 1.0, 0.0, 1.0);
    return o;
}
