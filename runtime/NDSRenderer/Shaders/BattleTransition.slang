// 战斗进入转场：把原始帧渲染到独立目标纹理，避免与后续后处理 / 滤镜互相覆盖。
// 模式：1=漩涡，2=波纹，3=折镜，4=故障撕裂。Amount 同时含“强度 × 平滑包络”。

struct BattleTransitionParameters
{
    uint Mode;
    uint Width;
    uint Height;
    uint Reserved0;
    float Progress;
    float Amount;
    float Aspect;
    float Reserved1;
};

[[vk::push_constant]]
ConstantBuffer<BattleTransitionParameters> transition;

[[vk::binding(0, 0)]]
RWTexture2D<float4> sourceImage;

[[vk::binding(1, 0)]]
RWTexture2D<float4> targetImage;

float4 LoadClamped(int2 p)
{
    int2 maxP = int2(int(transition.Width) - 1, int(transition.Height) - 1);
    return sourceImage[uint2(clamp(p, int2(0, 0), maxP))];
}

float4 SampleBilinear(float2 uv)
{
    float2 pixel = uv * float2(float(transition.Width), float(transition.Height)) - 0.5;
    float2 base = floor(pixel);
    float2 f = pixel - base;
    int2 p = int2(base);
    float4 c00 = LoadClamped(p);
    float4 c10 = LoadClamped(p + int2(1, 0));
    float4 c01 = LoadClamped(p + int2(0, 1));
    float4 c11 = LoadClamped(p + int2(1, 1));
    return lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y);
}

float Hash(float x)
{
    return frac(sin(x * 91.3458 + 47.123) * 43758.5453);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= transition.Width || id.y >= transition.Height)
    {
        return;
    }

    uint2 pos = id.xy;
    float2 dims = float2(float(transition.Width), float(transition.Height));
    float2 uv = (float2(pos) + 0.5) / dims;
    float amount = saturate(transition.Amount);
    float aspect = max(transition.Aspect, 0.001);
    float2 q = (uv - 0.5) * float2(aspect, 1.0);
    float maxR = max(length(float2(aspect * 0.5, 0.5)), 0.001);
    float r = length(q);
    float norm = r / maxR;
    float2 dir = q / max(r, 0.00001);
    float2 sampleUv = uv;
    uint mode = transition.Mode;

    if (mode == 1)
    {
        // 漩涡：中心扭转最大，向边缘指数衰减并伴随轻微向心收缩。
        float twist = amount * 5.2 * exp(-norm * norm * 3.2);
        float cs = cos(twist);
        float sn = sin(twist);
        float2 rotated = float2(dir.x * cs - dir.y * sn, dir.x * sn + dir.y * cs);
        float pull = 1.0 - 0.22 * amount * exp(-norm * norm * 3.5);
        float2 warped = rotated * (r * pull);
        sampleUv = 0.5 + warped / float2(aspect, 1.0);
    }
    else if (mode == 2)
    {
        // 波纹：中心向外推进的同心涟漪，边缘渐隐避免采样到画外。
        float edge = 1.0 - smoothstep(0.0, 1.0, norm);
        float phase = r * 58.0 + transition.Progress * 24.0;
        float radial = r + sin(phase) * amount * 0.032 * edge;
        float2 warped = dir * radial;
        sampleUv = 0.5 + warped / float2(aspect, 1.0);
    }
    else if (mode == 3)
    {
        // 折镜：把画面六等分成镜像扇区，随进度缓慢旋转并逐步完成折叠。
        float period = 1.0471975512;
        float angle = atan2(q.y, q.x) + transition.Progress * 1.2;
        float t = angle / period;
        float ft = t - floor(t);
        float foldedAngle = (abs(ft * 2.0 - 1.0) - 0.5) * period;
        float2 folded = float2(cos(foldedAngle), sin(foldedAngle)) * r;
        float mixAmount = smoothstep(0.0, 0.55, amount);
        float2 warped = lerp(q, folded, mixAmount);
        sampleUv = 0.5 + warped / float2(aspect, 1.0);
    }
    else if (mode == 4)
    {
        // 故障撕裂：按横向带状区域随机偏移 + RGB 色散，带状区域随时间跳动。
        float rows = max(24.0, floor(dims.y / 6.0));
        float band = floor(uv.y * rows);
        float tick = floor(transition.Progress * 32.0);
        float h = Hash(band * 12.9898 + tick * 78.233);
        float gate = step(0.62, h);
        float shift = (h * 2.0 - 1.0) * 0.045 * amount * gate;
        shift += sin(uv.y * 173.0 + transition.Progress * 48.0) * 0.0018 * amount;
        float2 warped = uv + float2(shift, 0.0);
        float chroma = 0.006 * amount * (0.35 + gate);
        float4 center = SampleBilinear(warped);
        float red = SampleBilinear(warped + float2(chroma, 0.0)).r;
        float blue = SampleBilinear(warped - float2(chroma, 0.0)).b;
        targetImage[pos] = float4(red, center.g, blue, 1.0);
        return;
    }

    float4 color = SampleBilinear(sampleUv);
    targetImage[pos] = float4(color.rgb, 1.0);
}
