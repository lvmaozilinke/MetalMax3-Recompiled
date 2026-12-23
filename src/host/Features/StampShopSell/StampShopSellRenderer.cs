using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 用 GDI+ 按 demo SVG 的精确坐标、配色、图标和字体绘制 768×576 RGBA 位图，
/// 交给 <c>mm3_ui_overlay_set_bitmap</c> 贴到下屏。渲染逻辑只属于出售功能包，
/// 图标素材在 <see cref="StampShopSellIcons"/>，数据模型见 <see cref="SellPreviewFrame"/>。
/// </summary>
internal static unsafe class StampShopSellRenderer
{
    internal const int Width = 768;
    internal const int Height = 576;
    private const int ItemsPerPage = 9;
    private const float TextBaselineRatio = 0.86f;
    private static readonly Color GreenText = StampShopSellTheme.Get("green-text");
    private static readonly Color GreenOutline = StampShopSellTheme.Get("green-outline");
    private static readonly Color PagerGreen = StampShopSellTheme.Get("pager-green");

    private static readonly Regex AttrRegex = new("([a-zA-Z_-]+)=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex ShapeRegex = new("<(rect|polygon|circle)\\b([^>]*)/?>", RegexOptions.Compiled);
    private static Bitmap? s_cursorBitmap;


    private static Bitmap GetCursorBitmap()
    {
        if (s_cursorBitmap is not null) return s_cursorBitmap;
        using var stream = typeof(StampShopSellRenderer).Assembly.GetManifestResourceStream("SellCursor.png");
        s_cursorBitmap = stream is null ? new Bitmap(46, 41) : new Bitmap(stream);
        return s_cursorBitmap;
    }

    /// <summary>返回 768×576 的 RGBA（R,G,B,A）字节数组，可直接上传到 Vulkan R8G8B8A8_UNORM 纹理。</summary>
    internal static byte[] Render(SellPreviewFrame frame)
    {
        using var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.SingleBitPerPixelGridFit;
            g.Clear(Color.Black);
            DrawHeader(g, frame);
            DrawPanel(g, frame);
            DrawFooter(g, frame.IsTank);
        }
        return ToRgba(bmp);
    }

    /// <summary>手指光标独立位图（46×41 透明底 RGBA），作为 overlay 槽 2 单独贴，动画只改偏移量不重绘整屏。</summary>
    internal static byte[] RenderCursor()
    {
        using var bmp = new Bitmap(46, 41, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            using var image = new Bitmap(GetCursorBitmap());
            g.DrawImage(image, 0, 0, 46, 41);
        }
        return ToRgba(bmp);
    }

    internal const int CursorWidth = 46;
    internal const int CursorHeight = 41;
    internal const int CursorBaseX = 58;
    internal const int CursorBaseY = 93;
    internal const int CursorRowStep = 48;

    private static void DrawHeader(Graphics g, SellPreviewFrame frame)
    {
        // headerFrame
        FillPoly(g, "#566b2d", "27,15 753,15 756,18 756,66 24,66 24,18");
        FillRect(g, "#7c964e", 27, 15, 726, 3);
        FillRect(g, "#2f3d17", 24, 18, 3, 45);
        FillRect(g, "#2f3d17", 753, 18, 3, 45);
        FillRect(g, "#1d280e", 24, 63, 732, 3);
        FillRect(g, "#000000", 24, 66, 732, 3);

        if (frame.IsTank)
        {
            // L 按钮
            FillPoly(g, "#000000", "33,18 69,18 72,21 72,57 69,60 33,60 30,57 30,21");
            FillRect(g, "#cbc6aa", 33, 21, 36, 36);
            FillRect(g, "#efecd8", 33, 21, 36, 3);
            FillRect(g, "#efecd8", 33, 21, 3, 36);
            FillRect(g, "#6d6952", 33, 54, 36, 3);
            FillRect(g, "#6d6952", 66, 21, 3, 36);
            DrawText(g, "L", 45, 47, 22, Color.FromArgb(0x2c, 0x2b, 0x22));
            DrawText(g, "L", 44, 46, 22, Color.White);

            // 战车剪影 (translate 75,18)
            FillRect(g, "#000000", 75 + 33, 18 + 0, 24, 6);
            FillRect(g, "#000000", 75 + 57, 18 + 9, 36, 6);
            FillPoly(g, "#000000", "21,6 60,6 66,18 15,18", 75, 18);
            FillPoly(g, "#000000", "6,18 87,18 93,27 93,36 84,42 9,42 0,36 0,24", 75, 18);
            DrawText(g, frame.TankNo, 75 + 18, 18 + 34, 16, Color.White);

            DrawText(g, frame.TankName, 188, 53, 32, Color.Black);
            DrawText(g, frame.TankName, 186, 51, 32, Color.White);

            // R 按钮
            FillPoly(g, "#000000", "495,18 531,18 534,21 534,57 531,60 495,60 492,57 492,21");
            FillRect(g, "#cbc6aa", 495, 21, 36, 36);
            FillRect(g, "#efecd8", 495, 21, 36, 3);
            FillRect(g, "#efecd8", 495, 21, 3, 36);
            FillRect(g, "#6d6952", 495, 54, 36, 3);
            FillRect(g, "#6d6952", 528, 21, 3, 36);
            DrawText(g, "R", 506, 47, 22, Color.FromArgb(0x2c, 0x2b, 0x22));
            DrawText(g, "R", 505, 46, 22, Color.White);
        }
        else
        {
            if (StampShopSellIconLoader.TryGet(frame.CategoryIcon, out var overrideIcon))
                g.DrawImageUnscaled(overrideIcon, 123, 12);
            else if (StampShopSellIcons.HeaderIcons.TryGetValue(frame.CategoryIcon, out var icon))
                DrawSvg(g, icon, 123, 12);
            DrawText(g, frame.CategoryTitle, 180, 53, 32, Color.Black);
            DrawText(g, frame.CategoryTitle, 178, 51, 32, Color.White);
        }

        // pagerWidget 左三角
        FillPoly(g, "#000000", "546,39 567,24 567,54");
        FillPoly(g, "#e60000", "549,39 564,28 564,50");
        FillPoly(g, "#a80000", "549,39 564,39 564,50");
        // 页码框
        FillRect(g, "#000000", 573, 21, 132, 39);
        FillRect(g, "#46573b", 576, 21, 129, 3);
        FillRect(g, "#46573b", 576, 21, 3, 36);
        FillRect(g, "#9eb48c", 576, 57, 129, 3);
        FillRect(g, "#9eb48c", 702, 24, 3, 36);
        FillRect(g, "#000000", 579, 24, 123, 33);
        DrawText(g, $"{frame.Page + 1}/{Math.Max(1, frame.PageCount)}", 640, 49, 22, PagerGreen, middle: true);
        // 右三角
        FillPoly(g, "#000000", "735,39 714,24 714,54");
        FillPoly(g, "#e60000", "732,39 717,28 717,50");
        FillPoly(g, "#a80000", "732,39 717,39 717,50");
    }

    private static void DrawPanel(Graphics g, SellPreviewFrame frame)
    {
        // mainPanel
        FillRect(g, "#3a6326", 24, 69, 732, 489);
        FillRect(g, "#639045", 24, 69, 732, 3);
        FillRect(g, "#639045", 24, 69, 3, 489);
        FillRect(g, "#213915", 27, 555, 729, 3);
        FillRect(g, "#213915", 753, 72, 3, 486);

        // 黑色列表容器
        FillRect(g, "#182b10", 111, 84, 558, 447);
        FillRect(g, "#58823e", 114, 528, 555, 3);
        FillRect(g, "#58823e", 666, 87, 3, 444);
        FillRect(g, "#060805", 114, 87, 552, 441);

        for (int i = 1; i <= 8; i++)
            FillRect(g, "#192a12", 117, 90 + i * 48, 546, 3);

        int count = Math.Min(ItemsPerPage, frame.Rows.Count);
        for (int i = 0; i < count; i++)
        {
            SellPreviewRow? row = frame.Rows[i];
            if (row is null) continue;
            int yTop = 90 + i * 48;
            // 图标：标记 OK → 橙黄 OK 徽章；不可出售 → 红色叉号；否则常规类别图标。
            string iconType = row.Ok ? "ok" : !row.Sellable ? "cross" : row.IconType;
            if (StampShopSellIconLoader.TryGet(iconType, out var overrideIcon))
                g.DrawImageUnscaled(overrideIcon, 123, yTop + 6);
            else if (StampShopSellIcons.RowIcons.TryGetValue(iconType, out var icon))
                DrawSvg(g, icon, 123, yTop + 6);

            // 不可出售行：名称与数量文字改为灰色（后端 Sellable=false 驱动）。
            Color textColor = row.Sellable ? GreenText : Color.FromArgb(0x8c, 0x96, 0x84);
            Color outlineColor = row.Sellable ? GreenOutline : Color.FromArgb(0x0c, 0x10, 0x0a);
            DrawText(g, row.Name, 180, yTop + 36, 31, outlineColor);
            DrawText(g, row.Name, 178, yTop + 34, 31, textColor);

            // demo qty 模式：x=606 处的 ":" 与右对齐数量。
            DrawText(g, ":", 608, yTop + 36, 28, outlineColor);
            DrawText(g, ":", 606, yTop + 34, 28, textColor);
            DrawText(g, row.RightText, 656, yTop + 36, 28, outlineColor, end: true, shadowDx: 2, shadowDy: 2);
            DrawText(g, row.RightText, 654, yTop + 34, 28, textColor, end: true);
        }
    }

    private static void DrawFooter(Graphics g, bool isTank)
    {
        // SELECT / 整理 / Y 切换 / X 说明 均已移除；战车模式仅保留 L/R 切车提示（背包模式底栏留空）。
        if (!isTank) return;
        const int circle = 250;
        const int box = 271;
        FillEllipse(g, "#000000", circle - 18, 555 - 18, 36, 36);
        FillEllipse(g, "#4b5247", circle - 15, 555 - 15, 30, 30);
        DrawText(g, "L", circle, 563, 21, Color.White, middle: true);
        FillRect(g, "#000000", box, 537, 60, 36);
        FillRect(g, "#192117", box + 3, 540, 54, 30);
        FillRect(g, "#88a27b", box + 3, 540, 54, 3);
        DrawText(g, "前车", box + 30, 564, 22, Color.White, middle: true);

        const int rCircle = 386;
        const int rBox = 407;
        FillEllipse(g, "#000000", rCircle - 18, 555 - 18, 36, 36);
        FillEllipse(g, "#4b5247", rCircle - 15, 555 - 15, 30, 30);
        DrawText(g, "R", rCircle, 563, 21, Color.White, middle: true);
        FillRect(g, "#000000", rBox, 537, 60, 36);
        FillRect(g, "#192117", rBox + 3, 540, 54, 30);
        FillRect(g, "#88a27b", rBox + 3, 540, 54, 3);
        DrawText(g, "后车", rBox + 30, 564, 22, Color.White, middle: true);
    }

    internal const int QtyPickWidth = 768;
    internal const int QtyPickHeight = 216;

    /// <summary>
    /// 1:1 复刻 <c>number_switch.html</c> 的数量选择器（768×216 透明底），贴到上屏中央。
    /// 坐标/配色/字体均取自该 HTML 的 SVG 定义。
    /// </summary>
    internal static byte[] RenderQtyPick(string name, int qty, int maxQty, int unitPrice, bool tens)
    {
        maxQty = Math.Max(1, Math.Min(99, maxQty));
        qty = Math.Max(0, Math.Min(maxQty, qty));
        string qStr = qty.ToString("00");
        string mStr = maxQty.ToString("00");

        using var bmp = new Bitmap(QtyPickWidth, QtyPickHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.Clear(Color.Transparent);

        // ===== 1. 顶部道具名称与价格栏 (x: 18..756, y: 8..88) =====
        FillPoly(g, "#000000", "27,8 747,8 756,17 756,79 747,88 27,88 18,79 18,17");
        FillPoly(g, StampShopSellTheme.Hex("border-dark"), "28,10 746,10 754,18 754,78 746,86 28,86 20,78 20,18");
        FillPoly(g, StampShopSellTheme.Hex("border-hi"), "29,12 745,12 752,19 752,77 745,84 29,84 22,77 22,19");
        FillPolyGradient(g, "30,14 744,14 750,20 750,76 744,82 30,82 24,76 24,20",
            [0f, 0.16f, 0.82f, 1f],
            [StampShopSellTheme.Hex("qty-top-0"), StampShopSellTheme.Hex("qty-top-1"), StampShopSellTheme.Hex("qty-top-2"), StampShopSellTheme.Hex("qty-top-3")],
            14f, 82f);

        // 黄色像素道具袋图标 translate(120, 26)
        FillRect(g, "#7d8400", 135, 26, 21, 6);
        FillRect(g, "#eef018", 138, 29, 15, 3);
        FillRect(g, "#6b7200", 132, 32, 27, 3);
        FillPoly(g, "#828a00", "129,35 162,35 165,44 165,62 159,68 132,68 126,62 126,44");
        FillPoly(g, "#cdd400", "132,38 159,38 162,47 162,59 156,65 135,65 129,59 129,47");
        FillRect(g, "#f2f828", 135, 41, 18, 6);
        FillRect(g, "#9ea600", 132, 53, 24, 3);

        // 道具名称（阴影 + 正文）
        DrawText(g, name, 218, 61, 32, Color.Black);
        DrawText(g, name, 216, 59, 32, Color.White);
        // 右侧价格
        string price = unitPrice.ToString();
        DrawText(g, price, 728, 61, 32, Color.Black, end: true);
        DrawText(g, price, 726, 59, 32, Color.White, end: true);

        // ===== 2. 下方数量选择器框 (x: 264..516, y: 88..204) =====
        FillPoly(g, "#000000", "273,88 507,88 516,97 516,195 507,204 273,204 264,195 264,97");
        FillPoly(g, StampShopSellTheme.Hex("border-dark"), "274,90 506,90 514,98 514,194 506,202 274,202 266,194 266,98");
        FillPoly(g, StampShopSellTheme.Hex("border-hi"), "275,92 505,92 512,99 512,193 505,200 275,200 268,193 268,99");
        FillPolyGradient(g, "276,94 504,94 510,100 510,192 504,198 276,198 270,192 270,100",
            [0f, 0.16f, 0.84f, 1f],
            [StampShopSellTheme.Hex("qty-box-0"), StampShopSellTheme.Hex("qty-box-1"), StampShopSellTheme.Hex("qty-box-2"), StampShopSellTheme.Hex("qty-box-3")],
            96f, 196f);

        // 十位 / 个位 / 斜杠 / 上限（阴影 + 正文，Consolas 等宽）
        DrawDigit(g, qStr[0].ToString(), 336, 157, middle: true);
        DrawDigit(g, qStr[0].ToString(), 334, 155, middle: true);
        DrawDigit(g, qStr[1].ToString(), 364, 157, middle: true);
        DrawDigit(g, qStr[1].ToString(), 362, 155, middle: true);
        DrawDigit(g, "/", 392, 157, middle: true);
        DrawDigit(g, "/", 390, 155, middle: true);
        DrawDigit(g, mStr[0].ToString(), 420, 157, middle: true);
        DrawDigit(g, mStr[0].ToString(), 418, 155, middle: true);
        DrawDigit(g, mStr[1].ToString(), 448, 157, middle: true);
        DrawDigit(g, mStr[1].ToString(), 446, 155, middle: true);

        // 上下选择三角箭头组：根据选中「十位 334」或「个位 362」水平移动
        float ax = tens ? 334f : 362f;
        FillPoly(g, "#000000", "0,101 15,116 -15,116", ax, 0);
        FillPoly(g, "#ffffff", "0,104 11,114 -11,114", ax, 0);
        FillPoly(g, "#000000", "-15,172 15,172 0,187", ax, 0);
        FillPoly(g, "#ffffff", "-11,174 11,174 0,184", ax, 0);

        return ToRgba(bmp);
    }

    /// <summary>
    /// Y 卖出前的二次确认面板（768×216 透明底），贴到上屏中央：
    /// 显示件数、总价与可得印章，A 确认 / B 返回列表。
    /// </summary>
    internal static byte[] RenderConfirm(int count, int total)
    {
        int stamps = total / 100;
        using var bmp = new Bitmap(QtyPickWidth, QtyPickHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.Clear(Color.Transparent);

        // 外框（沿用列表标题栏的像素切角与配色）
        FillPoly(g, "#000000", "135,22 633,22 645,34 645,182 633,194 135,194 123,182 123,34");
        FillPoly(g, StampShopSellTheme.Hex("border-dark"), "136,24 632,24 643,35 643,181 632,192 136,192 125,181 125,35");
        FillPoly(g, StampShopSellTheme.Hex("border-hi"), "137,26 631,26 641,36 641,180 631,190 137,190 127,180 127,36");
        FillPolyGradient(g, "138,28 630,28 639,37 639,179 630,188 138,188 129,179 129,37",
            [0f, 0.16f, 0.82f, 1f],
            [StampShopSellTheme.Hex("qty-top-0"), StampShopSellTheme.Hex("qty-top-1"), StampShopSellTheme.Hex("qty-top-2"), StampShopSellTheme.Hex("qty-top-3")],
            28f, 188f);

        // 标题
        DrawText(g, "确认卖出", 384, 76, 32, Color.Black, middle: true);
        DrawText(g, "确认卖出", 382, 74, 32, Color.White, middle: true);
        // 分隔线
        FillRect(g, "#000000", 160, 92, 448, 3);
        FillRect(g, "#9eb48c", 160, 95, 448, 3);

        // 件数与总价
        string line = $"共 {count} 件   合计 {total} G   印章 +{stamps}";
        DrawText(g, line, 384, 138, 28, Color.Black, middle: true);
        DrawText(g, line, 382, 136, 28, StampShopSellTheme.Get("green-text"), middle: true);

        // 操作提示
        string hint = "A 确认    B 取消";
        DrawText(g, hint, 384, 178, 24, Color.Black, middle: true);
        DrawText(g, hint, 382, 176, 24, Color.FromArgb(0xd9, 0xf2, 0xc7), middle: true);

        return ToRgba(bmp);
    }

    private static void DrawDigit(Graphics g, string text, float x, float y, bool middle)
    {
        using var font = new Font("Consolas", 32f, FontStyle.Regular, GraphicsUnit.Pixel);
        using var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap;
        float width = g.MeasureString(text, font, 4096, sf).Width;
        float left = middle ? x - width / 2f : x;
        float top = y - 32f * TextBaselineRatio;
        using var brush = new SolidBrush(Color.White);
        g.DrawString(text, font, brush, left, top, sf);
    }

    private static void FillPolyGradient(Graphics g, string points, float[] offsets, string[] colors,
        float yTop, float yBottom)
    {
        var pts = new List<PointF>();
        foreach (var pair in points.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var xy = pair.Split(',');
            if (xy.Length == 2)
                pts.Add(new PointF(float.Parse(xy[0], CultureInfo.InvariantCulture),
                                   float.Parse(xy[1], CultureInfo.InvariantCulture)));
        }
        if (pts.Count < 3) return;
        var blend = new ColorBlend
        {
            Positions = offsets,
            Colors = colors.Select(ParseColor).ToArray(),
        };
        using var brush = new LinearGradientBrush(new PointF(0, yTop), new PointF(0, yBottom),
            Color.Black, Color.White) { InterpolationColors = blend };
        g.FillPolygon(brush, pts.ToArray());
    }

    private static void DrawSvg(Graphics g, string svg, float ox, float oy)
    {
        foreach (Match m in ShapeRegex.Matches(svg))
        {
            var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match a in AttrRegex.Matches(m.Groups[2].Value))
                attrs[a.Groups[1].Value] = a.Groups[2].Value;
            if (!attrs.TryGetValue("fill", out var fill)) continue;
            Color color = ParseColor(fill);
            using var brush = new SolidBrush(color);
            switch (m.Groups[1].Value)
            {
                case "rect":
                    float x = ox + F(attrs, "x"), y = oy + F(attrs, "y");
                    g.FillRectangle(brush, x, y, F(attrs, "width"), F(attrs, "height"));
                    break;
                case "polygon":
                    var pts = new List<PointF>();
                    foreach (var pair in attrs["points"].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var xy = pair.Split(',');
                        if (xy.Length == 2)
                            pts.Add(new PointF(ox + float.Parse(xy[0], CultureInfo.InvariantCulture),
                                               oy + float.Parse(xy[1], CultureInfo.InvariantCulture)));
                    }
                    if (pts.Count >= 3) g.FillPolygon(brush, pts.ToArray());
                    break;
                case "circle":
                    float cx = ox + F(attrs, "cx"), cy = oy + F(attrs, "cy"), r = F(attrs, "r");
                    g.FillEllipse(brush, cx - r, cy - r, r * 2, r * 2);
                    break;
            }
        }
    }

    private static float F(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var v) ? float.Parse(v, CultureInfo.InvariantCulture) : 0f;

    private static void DrawText(Graphics g, string text, float x, float y, float size, Color color,
        Color? shadow = null, bool middle = false, bool end = false, float shadowDx = 2, float shadowDy = 2)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var font = new Font("SimHei", size, FontStyle.Regular, GraphicsUnit.Pixel);
        using var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap;
        float width = g.MeasureString(text, font, 4096, sf).Width;
        float left = end ? x - width : middle ? x - width / 2f : x;
        float top = y - size * TextBaselineRatio;
        if (shadow.HasValue)
        {
            using var sb = new SolidBrush(shadow.Value);
            g.DrawString(text, font, sb, left + shadowDx, top + shadowDy, sf);
        }
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, left, top, sf);
    }

    private static void FillRect(Graphics g, string hex, float x, float y, float w, float h)
    {
        using var b = new SolidBrush(ParseColor(hex));
        g.FillRectangle(b, x, y, w, h);
    }

    private static void FillEllipse(Graphics g, string hex, float x, float y, float w, float h)
    {
        using var b = new SolidBrush(ParseColor(hex));
        g.FillEllipse(b, x, y, w, h);
    }

    private static void FillPoly(Graphics g, string hex, string points, float ox = 0, float oy = 0)
    {
        var pts = new List<PointF>();
        foreach (var pair in points.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var xy = pair.Split(',');
            if (xy.Length == 2)
                pts.Add(new PointF(ox + float.Parse(xy[0], CultureInfo.InvariantCulture),
                                   oy + float.Parse(xy[1], CultureInfo.InvariantCulture)));
        }
        using var b = new SolidBrush(ParseColor(hex));
        g.FillPolygon(b, pts.ToArray());
    }

    private static Color ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 3)
            hex = $"{hex[0]}{hex[0]}{hex[1]}{hex[1]}{hex[2]}{hex[2]}";
        return Color.FromArgb(255,
            Convert.ToInt32(hex[..2], 16),
            Convert.ToInt32(hex[2..4], 16),
            Convert.ToInt32(hex[4..6], 16));
    }

    private static byte[] ToRgba(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rgba = new byte[bmp.Width * bmp.Height * 4];
            byte* scan = (byte*)data.Scan0;
            for (int y = 0; y < bmp.Height; y++)
            {
                byte* src = scan + y * data.Stride;
                int dst = y * bmp.Width * 4;
                for (int x = 0; x < bmp.Width; x++)
                {
                    rgba[dst + x * 4 + 0] = src[x * 4 + 2]; // R
                    rgba[dst + x * 4 + 1] = src[x * 4 + 1]; // G
                    rgba[dst + x * 4 + 2] = src[x * 4 + 0]; // B
                    rgba[dst + x * 4 + 3] = src[x * 4 + 3]; // A
                }
            }
            return rgba;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
