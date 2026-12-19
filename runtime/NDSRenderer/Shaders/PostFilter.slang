// 画面后处理滤镜：在交换链尺寸的中间纹理上原地处理，UI 在滤镜之后绘制，不受影响。
// 上下屏可独立设置滤镜：着色器根据像素落在上屏/下屏矩形内选择对应模式与强度。
// 模式：0=直通，1=锐化(Sharp)，2=扫描线(Scanline)，3=LCD 子像素，4=NDS LCD 色彩校正。

struct FilterParameters
{
    uint TopMode;           // 上屏模式 0..4
    uint BottomMode;        // 下屏模式 0..4
    uint Width;             // 中间纹理宽度（交换链宽度）
    uint Height;            // 中间纹理高度
    uint TopStrength;       // 上屏强度 0..100
    uint BottomStrength;    // 下屏强度 0..100
    uint PixelScale;        // 单个逻辑像素覆盖的屏幕像素数（>=1）
    uint TopX0;             // 上屏矩形（中间纹理像素坐标）
    uint TopY0;
    uint TopX1;
    uint TopY1;
    uint BottomX0;          // 下屏矩形
    uint BottomY0;
    uint BottomX1;
    uint BottomY1;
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

bool InsideRect(uint x, uint y, uint x0, uint y0, uint x1, uint y1)
{
    return x >= x0 && x < x1 && y >= y0 && y < y1;
}

float3 ApplyFilter(uint mode, float3 color, uint2 pos, float strength, uint scale)
{
    if (mode == 0 || strength <= 0.0)
    {
        return color;
    }

    if (mode == 1)
    {
        // 锐化：3x3 拉普拉斯增强。在一个逻辑像素块内取中心与四邻，放大后消除阶梯感但不发糊。
        int step = max(int(scale) / 2, 1);
        int2 p = int2(pos);
        float3 left = LoadClamped(p + int2(-step, 0));
        float3 right = LoadClamped(p + int2(step, 0));
        float3 up = LoadClamped(p + int2(0, -step));
        float3 down = LoadClamped(p + int2(0, step));
        float3 blur = (left + right + up + down) * 0.25;
        return clamp(color + (color - blur) * strength * 1.2, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 2)
    {
        // 扫描线：每个逻辑像素块的下半行压暗，模拟 CRT 水平扫描线。
        uint rowInPixel = pos.y % scale;
        bool darkLine = (scale >= 2) && (rowInPixel >= (scale >> 1));
        return color * (darkLine ? 1.0 - (0.35 * strength) : 1.0);
    }
    else if (mode == 3)
    {
        // LCD 子像素：按逻辑像素块内的水平位置施加 RGB 条纹掩码，提升边缘色感。
        uint colInPixel = pos.x % scale;
        float3 mask = float3(1.0, 1.0, 1.0);
        if (scale >= 3)
        {
            uint third = scale / 3;
            if (colInPixel < third) mask = float3(1.0 + 0.25 * strength, 1.0 - 0.12 * strength, 1.0 - 0.12 * strength);
            else if (colInPixel < 2 * third) mask = float3(1.0 - 0.12 * strength, 1.0 + 0.25 * strength, 1.0 - 0.12 * strength);
            else mask = float3(1.0 - 0.12 * strength, 1.0 - 0.12 * strength, 1.0 + 0.25 * strength);
        }
        return clamp(color * mask, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 4)
    {
        // NDS LCD 色彩校正：模拟真实 NDS 屏幕的偏冷色温 + 略低对比度特性。
        // 参考掌机色彩空间思路：轻微提升蓝绿、降低红、压一点对比度，还原掌机屏幕观感。
        float3 lcd = color;
        // 色温：偏冷（蓝绿略升、红略降）
        lcd *= float3(1.0 - 0.06 * strength, 1.0 + 0.01 * strength, 1.0 + 0.07 * strength);
        // 对比度：NDS 屏幕灰阶偏软，轻微压缩动态范围
        lcd = (lcd - 0.5) * (1.0 - 0.10 * strength) + 0.5;
        // 亮度：略微提亮暗部
        lcd = lcd + float3(0.02 * strength);
        return clamp(lcd, float3(0, 0, 0), float3(1, 1, 1));
    }
    return color;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= filter.Width || id.y >= filter.Height)
    {
        return;
    }

    uint2 pos = id.xy;
    uint mode;
    uint strength;
    // 先判断下屏：画中画布局下 PiP 矩形落在上屏主画面内部，必须优先命中，否则下屏滤镜永远不生效。
    if (InsideRect(pos.x, pos.y, filter.BottomX0, filter.BottomY0, filter.BottomX1, filter.BottomY1))
    {
        mode = filter.BottomMode;
        strength = filter.BottomStrength;
    }
    else if (InsideRect(pos.x, pos.y, filter.TopX0, filter.TopY0, filter.TopX1, filter.TopY1))
    {
        mode = filter.TopMode;
        strength = filter.TopStrength;
    }
    else
    {
        // 黑边区域不处理。
        return;
    }

    if (mode == 0 || strength == 0)
    {
        return;
    }

    uint scale = max(filter.PixelScale, 1u);
    float3 color = image[int2(pos)].rgb;
    float3 result = ApplyFilter(mode, color, pos, clamp(float(strength) / 100.0, 0.0, 1.0), scale);
    image[int2(pos)] = float4(result, 1.0);
}
