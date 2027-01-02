using System.Collections.Concurrent;
using Android.Graphics;

namespace MetalMax3.Features.StampShopSell;

/// <summary>Android 端配色表（与 PC 端 theme.css 默认值一致，无 System.Drawing 依赖）。</summary>
internal static class StampShopSellTheme
{
    private static readonly Dictionary<string, Color> Defaults = new(StringComparer.Ordinal)
    {
        ["panel-green"] = Color.Argb(0xff, 0x3a, 0x63, 0x26),
        ["panel-hi"] = Color.Argb(0xff, 0x63, 0x90, 0x45),
        ["panel-lo"] = Color.Argb(0xff, 0x21, 0x39, 0x15),
        ["border-dark"] = Color.Argb(0xff, 0x1d, 0x37, 0x16),
        ["border-hi"] = Color.Argb(0xff, 0x8f, 0xb7, 0x7a),
        ["list-bg"] = Color.Argb(0xff, 0x06, 0x08, 0x05),
        ["list-frame"] = Color.Argb(0xff, 0x18, 0x2b, 0x10),
        ["list-divider"] = Color.Argb(0xff, 0x19, 0x2a, 0x12),
        ["list-accent"] = Color.Argb(0xff, 0x58, 0x82, 0x3e),
        ["green-text"] = Color.Argb(0xff, 0x82, 0xee, 0x22),
        ["green-outline"] = Color.Argb(0xff, 0x10, 0x28, 0x04),
        ["pager-green"] = Color.Argb(0xff, 0x85, 0xf5, 0x27),
        ["pager-red-hi"] = Color.Argb(0xff, 0xe6, 0x00, 0x00),
        ["pager-red-lo"] = Color.Argb(0xff, 0xa8, 0x00, 0x00),
        ["qty-top-0"] = Color.Argb(0xff, 0x58, 0x7b, 0x44),
        ["qty-top-1"] = Color.Argb(0xff, 0x3e, 0x59, 0x30),
        ["qty-top-2"] = Color.Argb(0xff, 0x3d, 0x57, 0x2f),
        ["qty-top-3"] = Color.Argb(0xff, 0x5d, 0x86, 0x49),
        ["qty-box-0"] = Color.Argb(0xff, 0x56, 0x79, 0x42),
        ["qty-box-1"] = Color.Argb(0xff, 0x3d, 0x58, 0x2f),
        ["qty-box-2"] = Color.Argb(0xff, 0x3b, 0x55, 0x2e),
        ["qty-box-3"] = Color.Argb(0xff, 0x5c, 0x85, 0x48),
        ["bag-dark"] = Color.Argb(0xff, 0x7d, 0x84, 0x00),
        ["bag-hi"] = Color.Argb(0xff, 0xf2, 0xf8, 0x28),
        ["bag-mid"] = Color.Argb(0xff, 0xcd, 0xd4, 0x00),
        ["bag-lo"] = Color.Argb(0xff, 0x9e, 0xa6, 0x00),
        ["ok-border"] = Color.Argb(0xff, 0x9a, 0x32, 0x00),
        ["ok-bg"] = Color.Argb(0xff, 0xc8, 0x4c, 0x00),
        ["ok-hi"] = Color.Argb(0xff, 0xf0, 0x7e, 0x18),
        ["text-white"] = Color.Argb(0xff, 0xff, 0xff, 0xff),
        ["bg-black"] = Color.Argb(0xff, 0x00, 0x00, 0x00),
    };

    internal static Color Get(string key) => Defaults.TryGetValue(key, out var c) ? c : Color.Magenta;
    internal static string Hex(string key)
    {
        var c = Get(key);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}

/// <summary>Android 端图标加载器：优先从 user/icons 加载，否则从内嵌资源加载 PNG。</summary>
internal static class StampShopSellIconLoader
{
    internal const int BoxSize = 48;
    private static readonly ConcurrentDictionary<string, Bitmap?> s_cache = new(StringComparer.OrdinalIgnoreCase);

    internal static Bitmap? Load(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        return s_cache.GetOrAdd(key, k =>
        {
            string fileName = k + ".png";
            try
            {
                string ext = System.IO.Path.Combine(MetalMax3.Android.AndroidPaths.UserDir, "icons", fileName);
                if (File.Exists(ext))
                {
                    return BitmapFactory.DecodeFile(ext);
                }
            }
            catch { }

            try
            {
                using var stream = typeof(StampShopSellIconLoader).Assembly
                    .GetManifestResourceStream($"StampShopIcon.{fileName}");
                if (stream is not null)
                {
                    return BitmapFactory.DecodeStream(stream);
                }
            }
            catch { }

            return null;
        });
    }
}

/// <summary>
/// Android 端原生 Canvas/Bitmap 渲染器，替代 PC 端 GDI+（System.Drawing），
/// 输出 768×576 / 768×216 / 208×44 / 46×41 RGBA 像素缓冲交给 Vulkan overlay 槽显示。
/// </summary>
internal static class StampShopSellRenderer
{
    internal const int Width = 768;
    internal const int Height = 576;
    internal const int QtyPickWidth = 768;
    internal const int QtyPickHeight = 216;
    internal const int StampHudWidth = 208;
    internal const int StampHudHeight = 44;
    internal const int CursorWidth = 46;
    internal const int CursorHeight = 41;
    internal const int CursorBaseX = 58;
    internal const int CursorBaseY = 93;
    internal const int CursorRowStep = 48;

    private const int ItemsPerPage = 9;
    private static readonly Color GreenText = StampShopSellTheme.Get("green-text");
    private static readonly Color GreenOutline = StampShopSellTheme.Get("green-outline");
    private static readonly Color PagerGreen = StampShopSellTheme.Get("pager-green");
    private static readonly Color PanelGreen = StampShopSellTheme.Get("panel-green");
    private static readonly Color PanelHi = StampShopSellTheme.Get("panel-hi");
    private static readonly Color PanelLo = StampShopSellTheme.Get("panel-lo");
    private static readonly Color BorderDark = StampShopSellTheme.Get("border-dark");
    private static readonly Color BorderHi = StampShopSellTheme.Get("border-hi");
    private static readonly Color ListBg = StampShopSellTheme.Get("list-bg");
    private static readonly Color ListDivider = StampShopSellTheme.Get("list-divider");
    private static readonly Color ListAccent = StampShopSellTheme.Get("list-accent");
    private static readonly Color OkBorder = StampShopSellTheme.Get("ok-border");
    private static readonly Color OkBg = StampShopSellTheme.Get("ok-bg");
    private static readonly Color OkHi = StampShopSellTheme.Get("ok-hi");
    private static readonly Color White = Color.White;
    private static readonly Typeface BoldTypeface = Typeface.Create(Typeface.Default, TypefaceStyle.Bold)!;

    internal static string VehicleBackgroundTypeKey(int vehicleId) =>
        vehicleId is 0 or 2 or 8 ? "vehicle_bg_moto" : "vehicle_bg_tank";

    internal static byte[] Render(SellPreviewFrame frame)
    {
        using var bmp = Bitmap.CreateBitmap(Width, Height, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        canvas.DrawColor(Color.Black);

        DrawHeader(canvas, frame);
        DrawPanel(canvas, frame);
        DrawFooter(canvas, frame.IsTank);

        return ToRgba(bmp);
    }

    internal static byte[] RenderCursor()
    {
        using var bmp = Bitmap.CreateBitmap(CursorWidth, CursorHeight, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        canvas.DrawColor(Color.Transparent);

        // 右指三角形光标（白底黄边黑描边）
        using var path = new global::Android.Graphics.Path();
        path.MoveTo(4, 6);
        path.LineTo(38, 20.5f);
        path.LineTo(4, 35);
        path.Close();

        using var fill = new Paint(PaintFlags.AntiAlias) { Color = Color.Rgb(0xf8, 0xf8, 0x38) };
        fill.SetStyle(Paint.Style.Fill);
        canvas.DrawPath(path, fill);

        using var stroke = new Paint(PaintFlags.AntiAlias) { Color = Color.Rgb(0x20, 0x20, 0x00), StrokeWidth = 3f };
        stroke.SetStyle(Paint.Style.Stroke);
        canvas.DrawPath(path, stroke);

        return ToRgba(bmp);
    }

    internal static byte[] RenderQtyPick(string name, int qty, int maxQty, int unitPrice, bool tens)
    {
        using var bmp = Bitmap.CreateBitmap(QtyPickWidth, QtyPickHeight, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        canvas.DrawColor(Color.Transparent);

        DrawBox(canvas, 24, 18, QtyPickWidth - 48, QtyPickHeight - 36, PanelGreen, BorderHi, BorderDark);
        DrawText(canvas, name, QtyPickWidth / 2f, 68, 30, White, Color.Black, Paint.Align.Center);

        string qtyText = $"{qty:D2} / {maxQty:D2}";
        DrawText(canvas, qtyText, QtyPickWidth / 2f, 128, 44, PagerGreen, GreenOutline, Paint.Align.Center);
        DrawText(canvas, $"({(tens ? "十位" : "个位")})  单价 {unitPrice:N0} G  合计 {(long)qty * unitPrice:N0} G",
            QtyPickWidth / 2f, 174, 22, White, Color.Black, Paint.Align.Center);

        return ToRgba(bmp);
    }

    internal static byte[] RenderConfirm(int count, int total, bool countsStamps)
    {
        string line = countsStamps
            ? $"共 {count} 件   {total:N0} G   可得印章 {total / 100}"
            : $"共 {count} 件   合计 {total:N0} G";
        return RenderConfirmPanel("确认出售", line);
    }

    internal static byte[] RenderConfirmDeposit(int count, int remainingSlots) =>
        RenderConfirmPanel("确认寄存", $"共 {count} 件   仓库剩余 {remainingSlots} 格");

    private static byte[] RenderConfirmPanel(string title, string line)
    {
        using var bmp = Bitmap.CreateBitmap(QtyPickWidth, QtyPickHeight, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        canvas.DrawColor(Color.Transparent);

        DrawBox(canvas, 48, 22, QtyPickWidth - 96, QtyPickHeight - 44, PanelGreen, BorderHi, BorderDark);
        DrawText(canvas, title, QtyPickWidth / 2f, 82, 34, PagerGreen, GreenOutline, Paint.Align.Center);
        DrawText(canvas, line, QtyPickWidth / 2f, 134, 26, White, Color.Black, Paint.Align.Center);
        DrawText(canvas, "A/Y 确认     B 取消", QtyPickWidth / 2f, 176, 20, GreenText, GreenOutline, Paint.Align.Center);

        return ToRgba(bmp);
    }

    internal static byte[] RenderStampProgress(int total)
    {
        using var bmp = Bitmap.CreateBitmap(StampHudWidth, StampHudHeight, Bitmap.Config.Argb8888!)!;
        using var canvas = new Canvas(bmp);
        canvas.DrawColor(Color.Transparent);

        DrawBox(canvas, 2, 2, StampHudWidth - 4, StampHudHeight - 4, PanelLo, BorderHi, BorderDark);
        DrawText(canvas, $"印章 {total:N0}", StampHudWidth / 2f, 30, 22, PagerGreen, GreenOutline, Paint.Align.Center);

        return ToRgba(bmp);
    }

    private static void DrawHeader(Canvas canvas, SellPreviewFrame frame)
    {
        FillRect(canvas, 0, 0, Width, 86, PanelGreen);
        FillRect(canvas, 0, 0, Width, 4, PanelHi);
        FillRect(canvas, 0, 82, Width, 4, BorderDark);

        if (frame.IsTank)
        {
            string bgKey = VehicleBackgroundTypeKey(frame.VehicleId);
            var bg = StampShopSellIconLoader.Load($"vehicle_bg_{frame.VehicleId}")
                ?? StampShopSellIconLoader.Load(bgKey)
                ?? StampShopSellIconLoader.Load("vehicle_bg_tank");
            if (bg is not null)
            {
                DrawBitmapContain(canvas, bg, 13, 4, 210, 78);
            }
            DrawText(canvas, frame.TankNo, 98, 48, 20, White, Color.Black, Paint.Align.Left);
            DrawText(canvas, frame.TankName, 186, 52, 32, White, Color.Black, Paint.Align.Left);

            // L / R 切换战车提示
            DrawButton(canvas, "L", 500, 18, 56, 46, (frame.PressedButtons & SellHeaderButtons.PrevVehicle) != 0);
            DrawButton(canvas, "R", 564, 18, 56, 46, (frame.PressedButtons & SellHeaderButtons.NextVehicle) != 0);
        }
        else
        {
            var icon = StampShopSellIconLoader.Load(frame.CategoryIcon);
            if (icon is not null)
            {
                DrawBitmapContain(canvas, icon, 32, 11, 64, 64);
            }
            DrawText(canvas, frame.CategoryTitle, 112, 54, 34, White, Color.Black, Paint.Align.Left);
        }

        // 翻页指示
        DrawButton(canvas, "<", 632, 18, 36, 46, (frame.PressedButtons & SellHeaderButtons.PagePrev) != 0);
        DrawText(canvas, $"{frame.Page + 1}/{Math.Max(1, frame.PageCount)}", 698, 50, 24, PagerGreen, GreenOutline, Paint.Align.Center);
        DrawButton(canvas, ">", 726, 18, 36, 46, (frame.PressedButtons & SellHeaderButtons.PageNext) != 0);
    }

    private static void DrawPanel(Canvas canvas, SellPreviewFrame frame)
    {
        const int top = 88;
        const int rowH = 48;
        FillRect(canvas, 0, top, Width, rowH * ItemsPerPage + 4, ListBg);

        for (int i = 0; i < ItemsPerPage; i++)
        {
            int y = top + i * rowH;
            FillRect(canvas, 48, y + rowH - 2, Width - 72, 2, ListDivider);

            if (i >= frame.Rows.Count || frame.Rows[i] is not { } row) continue;

            if (row.Ok)
            {
                DrawBox(canvas, 62, y + 6, 48, 34, OkBg, OkHi, OkBorder);
                DrawText(canvas, "OK", 86, y + 31, 18, White, OkBorder, Paint.Align.Center);
            }

            if (!string.IsNullOrEmpty(row.IconType))
            {
                int ix = frame.IsTank ? 118 : 123;
                var icon = StampShopSellIconLoader.Load(row.IconType);
                if (icon is not null)
                {
                    DrawBitmapContain(canvas, icon, ix, y + 2, 44, 44);
                }
            }

            Color textColor = row.Sellable ? GreenText : Color.Rgb(0x78, 0x80, 0x72);
            Color outline = row.Sellable ? GreenOutline : Color.Black;
            DrawText(canvas, row.Name, 190, y + 34, 30, textColor, outline, Paint.Align.Left);

            if (!string.IsNullOrEmpty(row.RightText))
            {
                DrawText(canvas, row.RightText, Width - 42, y + 34, 24, textColor, outline, Paint.Align.Right);
            }
        }
    }

    private static void DrawFooter(Canvas canvas, bool isTank)
    {
        const int top = 524;
        FillRect(canvas, 0, top, Width, Height - top, PanelLo);
        FillRect(canvas, 0, top, Width, 3, ListAccent);
        string hint = isTank
            ? "A 标记/取消   L/R 切车   Y 确认   B 返回"
            : "A 标记/调整数量   ←/→ 翻页   Y 确认   B 返回";
        DrawText(canvas, hint, Width / 2f, top + 34, 22, White, Color.Black, Paint.Align.Center);
    }

    private static void DrawButton(Canvas canvas, string label, int x, int y, int w, int h, bool pressed)
    {
        DrawBox(canvas, x, y, w, h, pressed ? BorderDark : PanelLo, BorderHi, BorderDark);
        DrawText(canvas, label, x + w / 2f, y + h / 2f + 9, 22, White, Color.Black, Paint.Align.Center);
    }

    private static void DrawBox(Canvas canvas, float x, float y, float w, float h, Color bg, Color hi, Color dark)
    {
        FillRect(canvas, x, y, w, h, bg);
        using var border = new Paint { Color = hi, StrokeWidth = 2f };
        border.SetStyle(Paint.Style.Stroke);
        canvas.DrawRect(x + 1, y + 1, x + w - 1, y + h - 1, border);
        using var outer = new Paint { Color = dark, StrokeWidth = 2f };
        outer.SetStyle(Paint.Style.Stroke);
        canvas.DrawRect(x, y, x + w, y + h, outer);
    }

    private static void FillRect(Canvas canvas, float x, float y, float w, float h, Color color)
    {
        using var paint = new Paint { Color = color };
        paint.SetStyle(Paint.Style.Fill);
        canvas.DrawRect(x, y, x + w, y + h, paint);
    }

    private static void DrawText(Canvas canvas, string text, float x, float y, float size,
        Color color, Color shadow, Paint.Align align)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var paint = new Paint(PaintFlags.AntiAlias)
        {
            TextSize = size,
            TextAlign = align,
        };
        paint.SetTypeface(BoldTypeface);
        paint.Color = shadow;
        canvas.DrawText(text, x + 2, y + 2, paint);
        paint.Color = color;
        canvas.DrawText(text, x, y, paint);
    }

    private static void DrawBitmapContain(Canvas canvas, Bitmap src, int x, int y, int w, int h)
    {
        if (src.Width <= 0 || src.Height <= 0) return;
        float scale = Math.Min((float)w / src.Width, (float)h / src.Height);
        float dw = src.Width * scale;
        float dh = src.Height * scale;
        float dx = x + (w - dw) / 2f;
        float dy = y + (h - dh) / 2f;
        using var dst = new RectF(dx, dy, dx + dw, dy + dh);
        using var paint = new Paint(PaintFlags.FilterBitmap);
        canvas.DrawBitmap(src, null, dst, paint);
    }

    private static byte[] ToRgba(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int[] argb = new int[w * h];
        bmp.GetPixels(argb, 0, w, 0, 0, w, h);
        byte[] rgba = new byte[w * h * 4];
        for (int i = 0; i < argb.Length; i++)
        {
            int px = argb[i];
            int o = i * 4;
            rgba[o] = (byte)((px >> 16) & 0xff);
            rgba[o + 1] = (byte)((px >> 8) & 0xff);
            rgba[o + 2] = (byte)(px & 0xff);
            rgba[o + 3] = (byte)((px >> 24) & 0xff);
        }
        return rgba;
    }
}
