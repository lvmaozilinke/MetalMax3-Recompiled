using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 行/顶部图标的 PNG 覆盖加载器：
/// 程序启动/首次用到某图标时，在 exe 同目录 <c>icons/&lt;图标键&gt;.png</c> 查找，
/// 任意尺寸都会等比缩放（contain）到 48×48 透明画布并居中（不变形、不裁切），缓存后使用；
/// 找不到 PNG 时回退到 <see cref="StampShopSellIcons"/> 的内置 SVG 片段。
/// 图标键见 <see cref="StampShopSellPage.ItemIconKey"/> 与 <see cref="StampShopSellPage.BagCategoryIcons"/>。
/// </summary>
internal static class StampShopSellIconLoader
{
    internal const int BoxSize = 48;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Bitmap?> s_cache = new(StringComparer.OrdinalIgnoreCase);

    internal static bool TryGet(string key, out Bitmap bitmap)
    {
        lock (Gate)
        {
            if (s_cache.TryGetValue(key, out var cached))
            {
                bitmap = cached!;
                return cached is not null;
            }
            Bitmap? loaded = Load(key);
            s_cache[key] = loaded;
            bitmap = loaded!;
            return loaded is not null;
        }
    }

    private static Bitmap? Load(string key)
    {
        if (string.IsNullOrEmpty(key) || !IsSafeKey(key)) return null;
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
            return Fit(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException)
        {
            Console.Error.WriteLine($"[STAMP-SELL] 图标加载失败 icons/{fileName}: {ex.Message}");
            return null;
        }
    }

    /// <summary>把任意尺寸原图等比缩放到 48×48（透明底居中）；原图本身 48×48 则 1:1 拷贝。</summary>
    private static Bitmap Fit(Bitmap source)
    {
        var dest = new Bitmap(BoxSize, BoxSize, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(dest);
        g.Clear(Color.Transparent);
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        if (source.Width == BoxSize && source.Height == BoxSize)
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(source, new Rectangle(0, 0, BoxSize, BoxSize), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel);
            return dest;
        }
        float scale = Math.Min((float)BoxSize / source.Width, (float)BoxSize / source.Height);
        int w = Math.Max(1, (int)Math.Round(source.Width * scale));
        int h = Math.Max(1, (int)Math.Round(source.Height * scale));
        int x = (BoxSize - w) / 2;
        int y = (BoxSize - h) / 2;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(source, new Rectangle(x, y, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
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
