using System.Globalization;
using NDSRenderer;

namespace MetalMax3;

/// <summary>
/// 跨平台（PC / Android 共用格式）自定义上下屏归一化布局存储。
/// 格式：topX,topY,topW,topH,botX,botY,botW,botH（相对完整窗口/视口的 0..1 归一化浮点，
/// 使用 InvariantCulture，不依赖分辨率、DPI 或横竖屏方向，方便未来直接同步到 Android 端）。
/// </summary>
internal static class CustomScreenLayoutStore
{
    public const float MinSize = 0.08f;

    /// <summary>默认自定义布局：上屏居左较大，下屏居右下。</summary>
    public static OverlayLayout Default { get; } = Normalize(new OverlayLayout(
        X: 0.56f, Y: 0.44f, Width: 0.40f, Height: 0.50f,
        BottomOpacity: 1f, TopOpacity: 1f,
        TopX: 0.04f, TopY: 0.06f, TopWidth: 0.52f, TopHeight: 0.65f));

    /// <summary>
    /// 按当前窗口宽高与上屏扩展边距（marginWidth，决定 4:3 / 16:9 等真实比例）生成零畸变的默认自定义布局。
    /// </summary>
    public static OverlayLayout MakeDefault(int winW, int winH, int marginWidth)
    {
        if (winW <= 0 || winH <= 0) return Default;
        float topAspect = (256f + 2f * Math.Max(0, marginWidth)) / 192f;
        float botAspect = 256f / 192f;
        float winAspect = winW / (float)winH;

        // 上屏占左侧约 58% 宽度（最多 86% 高度），下屏占右侧约 36% 宽度（最多 58% 高度），保持真实像素比例
        float topW = 0.58f;
        float topH = (topW * winAspect) / topAspect;
        if (topH > 0.84f)
        {
            topH = 0.84f;
            topW = (topH * topAspect) / winAspect;
        }
        float topX = 0.02f;
        float topY = Math.Clamp((1f - topH) * 0.5f, 0.08f, Math.Max(0.08f, 1f - topH - 0.02f));

        float availRight = Math.Max(MinSize, 0.98f - (topX + topW) - 0.02f);
        float botW = Math.Clamp(availRight, 0.24f, 0.40f);
        float botH = (botW * winAspect) / botAspect;
        if (botH > 0.62f)
        {
            botH = 0.62f;
            botW = (botH * botAspect) / winAspect;
        }
        float botX = Math.Clamp(0.98f - botW, 0f, 1f - botW);
        float botY = Math.Clamp(0.96f - botH, 0.08f, 1f - botH);

        return Normalize(new OverlayLayout(botX, botY, botW, botH, 1f, 1f, topX, topY, topW, topH));
    }

    /// <summary>
    /// 当用户修改上屏扩展边距（如 4:3 ↔ 16:9 ↔ 21:9）后，保持上屏中心位置不变，
    /// 按新的真实像素比例 (256 + 2*marginWidth) / 192 同步调整上屏绘制视口宽高，避免裁剪或拉伸变形。
    /// </summary>
    public static OverlayLayout FitTopAspect(OverlayLayout layout, int winW, int winH, int marginWidth)
    {
        var n = Normalize(layout);
        if (winW <= 0 || winH <= 0) return n;

        float topAspect = (256f + 2f * Math.Max(0, marginWidth)) / 192f;
        float winAspect = winW / (float)winH;
        float cx = n.TopX + n.TopWidth * 0.5f;
        float cy = n.TopY + n.TopHeight * 0.5f;

        float newH = n.TopHeight;
        float newW = (newH * topAspect) / winAspect;
        if (newW > 1f)
        {
            newW = 1f;
            newH = (newW * winAspect) / topAspect;
        }
        if (newH > 1f)
        {
            newH = 1f;
            newW = (newH * topAspect) / winAspect;
        }

        float newX = Math.Clamp(cx - newW * 0.5f, 0f, Math.Max(0f, 1f - newW));
        float newY = Math.Clamp(cy - newH * 0.5f, 0f, Math.Max(0f, 1f - newH));
        return Normalize(n with { TopX = newX, TopY = newY, TopWidth = newW, TopHeight = newH });
    }

    public static OverlayLayout Normalize(OverlayLayout layout)
    {
        static (float X, float Y, float W, float H) ClampRect(float x, float y, float w, float h)
        {
            w = Math.Clamp(float.IsFinite(w) ? w : 0.4f, MinSize, 1f);
            h = Math.Clamp(float.IsFinite(h) ? h : 0.4f, MinSize, 1f);
            x = Math.Clamp(float.IsFinite(x) ? x : 0f, 0f, Math.Max(0f, 1f - w));
            y = Math.Clamp(float.IsFinite(y) ? y : 0f, 0f, Math.Max(0f, 1f - h));
            return (x, y, w, h);
        }

        var (bx, by, bw, bh) = ClampRect(layout.X, layout.Y, layout.Width, layout.Height);
        var (tx, ty, tw, th) = ClampRect(layout.TopX, layout.TopY, layout.TopWidth, layout.TopHeight);
        return new OverlayLayout(bx, by, bw, bh, 1f, 1f, tx, ty, tw, th);
    }

    public static OverlayLayout Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Default;

        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8)
            return Default;

        Span<float> v = stackalloc float[8];
        for (int i = 0; i < 8; i++)
        {
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]))
                return Default;
        }

        return Normalize(new OverlayLayout(
            X: v[4], Y: v[5], Width: v[6], Height: v[7],
            BottomOpacity: 1f, TopOpacity: 1f,
            TopX: v[0], TopY: v[1], TopWidth: v[2], TopHeight: v[3]));
    }

    public static string Serialize(OverlayLayout layout)
    {
        var n = Normalize(layout);
        return string.Join(',',
            n.TopX.ToString("0.####", CultureInfo.InvariantCulture),
            n.TopY.ToString("0.####", CultureInfo.InvariantCulture),
            n.TopWidth.ToString("0.####", CultureInfo.InvariantCulture),
            n.TopHeight.ToString("0.####", CultureInfo.InvariantCulture),
            n.X.ToString("0.####", CultureInfo.InvariantCulture),
            n.Y.ToString("0.####", CultureInfo.InvariantCulture),
            n.Width.ToString("0.####", CultureInfo.InvariantCulture),
            n.Height.ToString("0.####", CultureInfo.InvariantCulture));
    }
}
