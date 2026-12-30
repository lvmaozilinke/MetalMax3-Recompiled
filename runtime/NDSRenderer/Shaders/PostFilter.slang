// 画面后处理滤镜：在交换链尺寸的中间纹理上原地处理，UI 在滤镜之后绘制，不受影响。
// 上下屏可独立设置滤镜：着色器根据像素落在上屏/下屏矩形内选择对应模式与强度。
// 模式：0=直通，1=锐化，2=扫描线，3=LCD 子像素，4=NDS 色彩校正，5=亮度对比度，6=饱和度，
//       7=NTSC 渗色，8=强锐化，9=DMG 绿屏，10=高清增强。
// 强度滑条语义：50 为中性（亮度/对比度/饱和度），其余滤镜 0=关闭、100=最强。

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
    float TopOpacity;
    float BottomOpacity;
    uint OverlayActive;
    float BlackBgScale;
};

[[vk::push_constant]]
ConstantBuffer<FilterParameters> filter;

[[vk::binding(0, 0)]]
RWTexture2D<float4> image;

// 叠加布局下屏透明度需要与“下屏后面的上屏画面”做 alpha 混合；该纹理由只绘制上屏得到。
[[vk::binding(1, 0)]]
RWTexture2D<float4> underlay;

float3 LoadClamped(int2 p, bool fromUnderlay = false)
{
    int2 maxP = int2(int(filter.Width) - 1, int(filter.Height) - 1);
    int2 q = clamp(p, int2(0, 0), maxP);
    return fromUnderlay ? underlay[q].rgb : image[q].rgb;
}

bool InsideRect(uint x, uint y, uint x0, uint y0, uint x1, uint y1)
{
    return x >= x0 && x < x1 && y >= y0 && y < y1;
}

float3 ApplyFilter(uint mode, float3 color, uint2 pos, float strength, uint scale, bool fromUnderlay = false)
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
        float3 left = LoadClamped(p + int2(-step, 0), fromUnderlay);
        float3 right = LoadClamped(p + int2(step, 0), fromUnderlay);
        float3 up = LoadClamped(p + int2(0, -step), fromUnderlay);
        float3 down = LoadClamped(p + int2(0, step), fromUnderlay);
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
        lcd *= float3(1.0 - 0.06 * strength, 1.0 + 0.01 * strength, 1.0 + 0.07 * strength);
        lcd = (lcd - 0.5) * (1.0 - 0.10 * strength) + 0.5;
        lcd = lcd + float3(0.02 * strength);
        return clamp(lcd, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 5)
    {
        // 亮度/对比度：strength 0..1 映射到 -0.15..+0.15 亮度、0.8..1.3 对比度（50 为中性）。
        float t = strength * 2.0 - 1.0;
        float brightness = t * 0.15;
        float contrast = 1.0 + t * 0.3;
        return clamp((color - 0.5) * contrast + 0.5 + brightness, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 6)
    {
        // 饱和度：strength 0..1 映射到 0..2 倍（50 为原始，0 灰度，100 双倍饱和）。
        float sat = strength * 2.0;
        float luma = dot(color, float3(0.2126, 0.7152, 0.0722));
        return clamp(float3(luma) + (color - float3(luma)) * sat, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 7)
    {
        // NTSC 渗色：水平方向色度混合 + 相邻行轻微渗色，模拟复合视频信号。
        int2 p = int2(pos);
        float3 left = LoadClamped(p + int2(-int(scale), 0), fromUnderlay);
        float3 right = LoadClamped(p + int2(int(scale), 0), fromUnderlay);
        float3 above = LoadClamped(p + int2(0, -int(scale)), fromUnderlay);
        float3 chroma = (left + right + above) / 3.0;
        float lumaC = dot(color, float3(0.299, 0.587, 0.114));
        float lumaOther = dot(chroma, float3(0.299, 0.587, 0.114));
        // 只混合色度，保留亮度，避免画面整体糊掉。
        float3 bled = color + ((chroma - float3(lumaOther)) - (color - float3(lumaC))) * strength * 0.4;
        return clamp(bled, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 8)
    {
        // 强锐化：8 邻域非锐化掩模，比基础锐化更强，用于低分辨率贴图增强。
        int2 p = int2(pos);
        int step = max(int(scale) / 2, 1);
        float3 sum = float3(0, 0, 0);
        sum += LoadClamped(p + int2(-step, 0), fromUnderlay);
        sum += LoadClamped(p + int2(step, 0), fromUnderlay);
        sum += LoadClamped(p + int2(0, -step), fromUnderlay);
        sum += LoadClamped(p + int2(0, step), fromUnderlay);
        sum += LoadClamped(p + int2(-step, -step), fromUnderlay) * 0.5;
        sum += LoadClamped(p + int2(step, -step), fromUnderlay) * 0.5;
        sum += LoadClamped(p + int2(-step, step), fromUnderlay) * 0.5;
        sum += LoadClamped(p + int2(step, step), fromUnderlay) * 0.5;
        float3 blur = sum / 6.0;
        return clamp(color + (color - blur) * strength * 2.0, float3(0, 0, 0), float3(1, 1, 1));
    }
    else if (mode == 9)
    {
        // DMG 绿屏：初代 Game Boy 四阶绿色映射，strength 控制与原色的混合比例。
        float luma = dot(color, float3(0.299, 0.587, 0.114));
        float3 dmg;
        if (luma > 0.75) dmg = float3(0.61, 0.74, 0.06);
        else if (luma > 0.5) dmg = float3(0.35, 0.53, 0.04);
        else if (luma > 0.25) dmg = float3(0.18, 0.34, 0.03);
        else dmg = float3(0.05, 0.11, 0.02);
        return lerp(color, dmg, strength);
    }
    else if (mode == 10)
    {
        // 高清增强：对比度自适应锐化（CAS 思路）——平坦区增强细节，强边缘处收敛避免光晕。
        int2 p = int2(pos);
        int step = max(int(scale) / 2, 1);
        float3 n = LoadClamped(p + int2(0, -step), fromUnderlay);
        float3 s = LoadClamped(p + int2(0, step), fromUnderlay);
        float3 e = LoadClamped(p + int2(step, 0), fromUnderlay);
        float3 w = LoadClamped(p + int2(-step, 0), fromUnderlay);
        float3 blur = (n + s + e + w) * 0.25;
        float3 diff = color - blur;
        float localContrast = max(max(abs(diff.r), abs(diff.g)), abs(diff.b));
        float adaptive = 1.0 - clamp(localContrast * 1.5, 0.0, 0.75);
        return clamp(color + diff * strength * 1.8 * adaptive, float3(0, 0, 0), float3(1, 1, 1));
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
    float opacity;
    uint scale = max(filter.PixelScale, 1u);
    // 叠加布局下，下屏的“不透明度”是真正的 alpha 混合：半透明/透明时露出后面的上屏，
    // 而不是把下屏区域简单压黑。上屏先应用自己的滤镜和 TopOpacity，再作为下屏的底图。
    if (filter.OverlayActive != 0)
    {
        if (InsideRect(pos.x, pos.y, filter.BottomX0, filter.BottomY0, filter.BottomX1, filter.BottomY1))
        {
            float3 bottom = image[int2(pos)].rgb;
            float3 top = underlay[int2(pos)].rgb;
            if (filter.TopMode != 0 && filter.TopStrength != 0)
            {
                top = ApplyFilter(filter.TopMode, top, pos,
                    clamp(float(filter.TopStrength) / 100.0, 0.0, 1.0), scale, true);
            }
            top *= clamp(filter.TopOpacity, 0.0, 1.0);
            // 叠加布局下，纯黑底色（rgb ≈ 0）按设置的 BlackBgScale 保留中心区域，
            // 外圈向内收缩的部分变为透明（露出上屏）：1.0=保留全部黑底，0.8=向内收 20%，0.0=全透明。
            if (max(bottom.r, max(bottom.g, bottom.b)) <= 0.004)
            {
                float bgScale = clamp(filter.BlackBgScale, 0.0, 1.0);
                float bw = float(filter.BottomX1 - filter.BottomX0);
                float bh = float(filter.BottomY1 - filter.BottomY0);
                float padX = bw * (1.0 - bgScale) * 0.5;
                float padY = bh * (1.0 - bgScale) * 0.5;
                float fx = float(pos.x) + 0.5;
                float fy = float(pos.y) + 0.5;
                bool keepBlack = bgScale >= 1.0 || (
                    bgScale > 0.0 &&
                    fx >= float(filter.BottomX0) + padX &&
                    fx < float(filter.BottomX1) - padX &&
                    fy >= float(filter.BottomY0) + padY &&
                    fy < float(filter.BottomY1) - padY);
                if (!keepBlack)
                {
                    image[int2(pos)] = float4(top, 1.0);
                    return;
                }
            }
            if (filter.BottomMode != 0 && filter.BottomStrength != 0)
            {
                bottom = ApplyFilter(filter.BottomMode, bottom, pos,
                    clamp(float(filter.BottomStrength) / 100.0, 0.0, 1.0), scale);
            }
            float bottomAlpha = clamp(filter.BottomOpacity, 0.0, 1.0);
            image[int2(pos)] = float4(bottom * bottomAlpha + top * (1.0 - bottomAlpha), 1.0);
            return;
        }
        if (InsideRect(pos.x, pos.y, filter.TopX0, filter.TopY0, filter.TopX1, filter.TopY1))
        {
            float3 top = image[int2(pos)].rgb;
            if (filter.TopMode != 0 && filter.TopStrength != 0)
            {
                top = ApplyFilter(filter.TopMode, top, pos,
                    clamp(float(filter.TopStrength) / 100.0, 0.0, 1.0), scale);
            }
            image[int2(pos)] = float4(top * clamp(filter.TopOpacity, 0.0, 1.0), 1.0);
        }
        return;
    }

    // 先判断下屏：画中画布局下 PiP 矩形落在上屏主画面内部，必须优先命中，否则下屏滤镜永远不生效。
    if (InsideRect(pos.x, pos.y, filter.BottomX0, filter.BottomY0, filter.BottomX1, filter.BottomY1))
    {
        mode = filter.BottomMode;
        strength = filter.BottomStrength;
        opacity = 1.0;
    }
    else if (InsideRect(pos.x, pos.y, filter.TopX0, filter.TopY0, filter.TopX1, filter.TopY1))
    {
        mode = filter.TopMode;
        strength = filter.TopStrength;
        opacity = 1.0;
    }
    else
    {
        // 黑边区域不处理。
        return;
    }

    float3 color = image[int2(pos)].rgb;
    if (mode != 0 && strength != 0)
    {
        uint scale = max(filter.PixelScale, 1u);
        color = ApplyFilter(mode, color, pos, clamp(float(strength) / 100.0, 0.0, 1.0), scale);
    }

    color *= clamp(opacity, 0.0, 1.0);
    image[int2(pos)] = float4(color, 1.0);
}
