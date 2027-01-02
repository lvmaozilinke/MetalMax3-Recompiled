#if !MM3_ANDROID
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 图标/按钮图片的 PNG 覆盖加载器：
/// 在 exe 同目录 <c>icons/&lt;键&gt;.png</c> 查找，任意尺寸都会等比缩放（contain）并居中到目标画布，缓存后使用；
/// 找不到 PNG 时回退到 <see cref="StampShopSellIcons"/> 的内置 SVG 片段/内置绘制。
/// 普通图标目标画布 48×48；顶部按钮用 <see cref="TryGetButton"/> 按按钮矩形取图：
/// 若存在 <c>&lt;键&gt;_pressed.png</c> 则按住时用它，否则由代码自动变黑（不需要另做按下图）。
/// </summary>
internal static class StampShopSellIconLoader
{
    internal const int BoxSize = 48;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Bitmap?> s_cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Bitmap> s_darkCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>普通行/顶部图标：任意尺寸 PNG → 48×48 透明画布居中。</summary>
    internal static bool TryGet(string key, out Bitmap bitmap) =>
        TryGetScaled(key, BoxSize, BoxSize, out bitmap);

    /// <summary>按指定目标矩形加载 PNG（任意尺寸 contain + 居中）。</summary>
    internal static bool TryGetScaled(string key, int width, int height, out Bitmap bitmap)
    {
        lock (Gate)
        {
            string cacheKey = $"{key}|{width}x{height}";
            if (s_cache.TryGetValue(cacheKey, out var cached))
            {
                bitmap = cached!;
                return cached is not null;
            }
            Bitmap? loaded = LoadScaled(key, width, height);
            s_cache[cacheKey] = loaded;
            bitmap = loaded!;
            return loaded is not null;
        }
    }

    /// <summary>
    /// 顶部按钮图片：优先用 <c>key_pressed.png</c>（按住时）；没有则用 <c>key.png</c> 并由代码变黑。
    /// 都没有返回 false（调用方回退内置矢量绘制）。
    /// </summary>
    internal static bool TryGetButton(string key, bool pressed, int width, int height, out Bitmap bitmap)
    {
        lock (Gate)
        {
            if (pressed && TryGetScaled(key + "_pressed", width, height, out bitmap))
                return true;
            if (!TryGetScaled(key, width, height, out var normal))
            {
                bitmap = null!;
                return false;
            }
            if (!pressed)
            {
                bitmap = normal;
                return true;
            }
            string darkKey = $"{key}|{width}x{height}";
            if (!s_darkCache.TryGetValue(darkKey, out var darkened))
            {
                darkened = Darken(normal, width, height);
                s_darkCache[darkKey] = darkened;
            }
            bitmap = darkened;
            return true;
        }
    }

    private static Bitmap? LoadScaled(string key, int width, int height)
    {
        if (string.IsNullOrEmpty(key) || !IsSafeKey(key) || width <= 0 || height <= 0) return null;
        string fileName = key + ".png";
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "icons", fileName),
            Path.Combine(Environment.CurrentDirectory, "icons", fileName),
        ];
        string? path = candidates.FirstOrDefault(File.Exists);
        if (path is null) return null;
        try
        {
            using var source = new Bitmap(path);
            return Fit(source, width, height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException)
        {
            Console.Error.WriteLine($"[STAMP-SELL] 图标加载失败 icons/{fileName}: {ex.Message}");
            return null;
        }
    }

    /// <summary>把任意尺寸原图等比缩放到目标画布（透明底居中）；尺寸完全一致则 1:1 拷贝。</summary>
    private static Bitmap Fit(Bitmap source, int width, int height)
    {
        var dest = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dest);
        g.Clear(Color.Transparent);
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (source.Width == width && source.Height == height)
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
            return dest;
        }
        float scale = Math.Min((float)width / source.Width, (float)height / source.Height);
        int w = Math.Max(1, (int)Math.Round(source.Width * scale));
        int h = Math.Max(1, (int)Math.Round(source.Height * scale));
        int x = (width - w) / 2;
        int y = (height - h) / 2;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(source, new Rectangle(x, y, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
        return dest;
    }

    /// <summary>把图片按比例压暗（保留透明通道），用作“按下变黑”的默认效果。</summary>
    private static Bitmap Darken(Bitmap source, int width, int height)
    {
        const float factor = 0.12f;
        var dest = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dest);
        g.Clear(Color.Transparent);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix(
        [
            [factor, 0f, 0f, 0f, 0f],
            [0f, factor, 0f, 0f, 0f],
            [0f, 0f, factor, 0f, 0f],
            [0f, 0f, 0f, 1f, 0f],
            [0f, 0f, 0f, 0f, 1f],
        ]));
        g.DrawImage(source, new Rectangle(0, 0, width, height), 0, 0, width, height, GraphicsUnit.Pixel, attributes);
        return dest;
    }

    private static bool IsSafeKey(string key)
    {
        foreach (char c in key)
            if (!(char.IsLetterOrDigit(c) || c is '_' or '-'))
                return false;
        return true;
    }
}
#endif
