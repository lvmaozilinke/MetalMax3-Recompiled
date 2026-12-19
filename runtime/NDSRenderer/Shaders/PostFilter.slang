// 画面后处理滤镜：在交换链尺寸的中间纹理上原地处理，UI 在滤镜之后绘制，不受影响。
// 模式由宿主传入：0=直通，1=锐化(Sharp Bilinear)，2=扫描线(Scanline)，3=LCD 子像素。

struct FilterParameters
{
    uint Mode;          // 0=off, 1=sharp, 2=scanline, 3=lcd
    uint Width;         // 中间纹理宽度（交换链宽度）
    uint Height;        // 中间纹理高度
    uint Strength;      // 0..100 滤镜强度
    uint PixelScale;    // 单个逻辑像素覆盖的屏幕像素数（>=1）
};

[[vk::push_constant]]
ConstantBuffer<FilterParameters> filter;

[[vk::binding(0, 0)]]
RWTexture2D<float4> image;

float3 LoadClamped(int2 p)
{
    int2 maxP = int2(int(filter.Width) - 1, int(filter.Height) - 1);
    return image[clamp(p, int2(0, 0), maxP)].rgb;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= filter.Width || id.y >= filter.Height || filter.Mode == 0)
    {
        return;
    }

    int2 p = int2(id.xy);
    float3 color = image[p].rgb;
    float strength = clamp(float(filter.Strength) / 100.0, 0.0, 1.0);
    uint scale = max(filter.PixelScale, 1u);

    if (filter.Mode == 1)
    {
        // 锐化：3x3 拉普拉斯增强。在一个逻辑像素块内取中心与四邻，放大后消除阶梯感但不发糊。
        int step = max(int(scale) / 2, 1);
        float3 left = LoadClamped(p + int2(-step, 0));
        float3 right = LoadClamped(p + int2(step, 0));
        float3 up = LoadClamped(p + int2(0, -step));
        float3 down = LoadClamped(p + int2(0, step));
        float3 blur = (left + right + up + down) * 0.25;
        // 强度越高，锐化量越大；限制过冲避免色带。
        float3 sharpened = clamp(color + (color - blur) * strength * 1.2, float3(0, 0, 0), float3(1, 1, 1));
        image[p] = float4(sharpened, 1.0);
    }
    else if (filter.Mode == 2)
    {
        // 扫描线：每个逻辑像素块的下半行压暗，模拟 CRT 水平扫描线。
        uint rowInPixel = id.y % scale;
        bool darkLine = (scale >= 2) && (rowInPixel >= (scale >> 1));
        float factor = darkLine ? 1.0 - (0.35 * strength) : 1.0;
        image[p] = float4(color * factor, 1.0);
    }
    else if (filter.Mode == 3)
    {
        // LCD 子像素：按逻辑像素块内的水平位置施加 RGB 条纹掩码，提升边缘色感。
        uint colInPixel = id.x % scale;
        float3 mask = float3(1.0, 1.0, 1.0);
        if (scale >= 3)
        {
            uint third = scale / 3;
            if (colInPixel < third) mask = float3(1.0 + 0.25 * strength, 1.0 - 0.12 * strength, 1.0 - 0.12 * strength);
            else if (colInPixel < 2 * third) mask = float3(1.0 - 0.12 * strength, 1.0 + 0.25 * strength, 1.0 - 0.12 * strength);
            else mask = float3(1.0 - 0.12 * strength, 1.0 - 0.12 * strength, 1.0 + 0.25 * strength);
        }
        image[p] = float4(clamp(color * mask, float3(0, 0, 0), float3(1, 1, 1)), 1.0);
    }
}
