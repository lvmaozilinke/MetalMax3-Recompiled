#if !MM3_ANDROID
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
    // 图标 PNG 的目标绘制尺寸（像素）：改这里即可放大/缩小（源图任意尺寸，会自动等比缩放居中）。
    internal const int HeaderIconSize = 64;          // 顶部“当前道具类型”大图标
    internal const int RowIconSize = 48;             // 背包/普通列表每行左侧图标
    internal const int VehicleCargoIconSize = 64;    // 战车道具（货舱 18 格，第 1~2 页）行图标
    internal const int VehicleEquipIconSize = 64;    // 战车装备（9 槽，第 3 页）槽位图标
    // 行图标位置（X 为绝对坐标；Y 是相对行顶部 yTop 的偏移）。PNG 覆盖图标按 yTop + Y偏移 绘制；
    // 内置 SVG 图标的 Y 基准是 yTop + 6，再加 Y偏移。
    internal const int RowIconX = 123;               // 背包/普通列表图标 X
    internal const int RowIconYOffset = 0;           // 背包/普通列表图标 Y 偏移
    internal const int VehicleCargoIconX = 118;      // 战车道具（货舱）图标 X
    internal const int VehicleCargoIconYOffset = -8;  // 战车道具（货舱）图标 Y 偏移
    internal const int VehicleEquipIconX = 118;      // 战车装备（9 槽）图标 X
    internal const int VehicleEquipIconYOffset = -8;  // 战车装备（9 槽）图标 Y 偏移
    // 仅“不可出售叉号（cross）”额外偏移：叠加在上面各页的行图标 X / YOffset 上，只影响叉号，
    // 不会挪动任何正常物品图标。三套独立，方便各页叉号分别对齐。
    // 三页叉号统一到同一屏幕位置（以背包页为准）：
    //   背包：123 + (-5) = 118，yTop + 6 + 0 + (-5) = yTop + 1
    //   战车：118 + 0 = 118，yTop + 6 + (-8) + 3 = yTop + 1
    internal const int CrossBagOffsetX = -5;           // 背包/道具页叉号额外偏移
    internal const int CrossBagOffsetY = -5;
    internal const int CrossVehicleCargoOffsetX = 0;  // 战车货舱页叉号额外偏移
    internal const int CrossVehicleCargoOffsetY = 3;
    internal const int CrossVehicleEquipOffsetX = 0;  // 战车装备页叉号额外偏移
    internal const int CrossVehicleEquipOffsetY = 3;
    private const int ItemsPerPage = 9;
    private const float TextBaselineRatio = 0.86f;
    private static readonly Color GreenText = StampShopSellTheme.Get("green-text");
    private static readonly Color GreenOutline = StampShopSellTheme.Get("green-outline");
    private static readonly Color PagerGreen = StampShopSellTheme.Get("pager-green");

    private static readonly Regex AttrRegex = new("([a-zA-Z_-]+)=\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex ShapeRegex = new("<(rect|polygon|circle)\\b([^>]*)/?>", RegexOptions.Compiled);
    private static Bitmap? s_cursorBitmap;


    // 行内物品名文字（战车道具/装备页、背包页通用；描边=主文字右/下各 +2 像素）。
    internal const int RowNameX = 190;             // 物品名文字 X
    internal const int RowNameYOffset = 34;        // 物品名文字 Y（相对行顶部 yTop）
    internal const float RowNameFontSize = 31f;    // 物品名字号

    // 战车页顶部：编号（NO.xx）与车名文字。
    internal const int TankNoX = 98;               // 编号文字 X（原 75+18）
    internal const int TankNoY = 52;               // 编号文字 Y（原 18+34）
    internal const float TankNoFontSize = 20f;     // 编号字号
    internal const int TankNameX = 186;            // 车名文字 X
    internal const int TankNameY = 51;             // 车名文字 Y
    internal const float TankNameFontSize = 34f;   // 车名字号

    internal const int CursorWidth = 46;
    internal const int CursorHeight = 41;
    internal const int CursorBaseX = 58;
    internal const int CursorBaseY = 93;
    internal const int CursorRowStep = 48;

    // 战车头部左侧背景（TankNo 后面的剪影区域）位置与目标尺寸。
    internal const int VehicleBgX = 13;
    internal const int VehicleBgY = -15;
    internal const int VehicleBgWidth = 220;
    internal const int VehicleBgHeight = 112;


    private static Bitmap GetCursorBitmap()
    {
        if (s_cursorBitmap is not null) return s_cursorBitmap;
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "icons", "sell_cursor.png"),
            Path.Combine(AppContext.BaseDirectory, "data", "resources", "static", "icons", "sell_cursor.png"),
            Path.Combine(AppContext.BaseDirectory, "data", "resources", "sell_cursor.png"),
        ];
        string? external = candidates.FirstOrDefault(File.Exists);
        if (external is not null)
        {
            s_cursorBitmap = new Bitmap(external);
            return s_cursorBitmap;
        }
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
            // L 按钮：有 icons/btn_L.png 用图片（按住时按钮变黑：btn_L_pressed.png 或代码压暗）；否则内置绘制。
            bool lPressed = frame.PressedButtons.HasFlag(SellHeaderButtons.PrevVehicle);
            if (!TryDrawButtonImage(g, "btn_L", lPressed, 30, 18, 42, 42))
            {
                FillPoly(g, "#000000", "33,18 69,18 72,21 72,57 69,60 33,60 30,57 30,21");
                FillRect(g, "#cbc6aa", 33, 21, 36, 36);
                FillRect(g, "#efecd8", 33, 21, 36, 3);
                FillRect(g, "#efecd8", 33, 21, 3, 36);
                FillRect(g, "#6d6952", 33, 54, 36, 3);
                FillRect(g, "#6d6952", 66, 21, 3, 36);
                DrawText(g, "L", 45, 47, 22, Color.FromArgb(0x2c, 0x2b, 0x22));
                DrawText(g, "L", 44, 46, 22, Color.White);
                if (lPressed) DimRect(g, 30, 18, 42, 42);
            }

            // 战车背景剪影 (translate 75,18)：优先 icons/vehicle_bg_<车辆ID>.png → vehicle_bg_<类型>.png；
            // 都没有时回退内置黑色战车剪影。背景图在 TankNo 文字下面。
            if (!TryDrawVehicleBackground(g, frame.VehicleId))
            {
                FillRect(g, "#000000", 75 + 33, 18 + 0, 24, 6);
                FillRect(g, "#000000", 75 + 57, 18 + 9, 36, 6);
                FillPoly(g, "#000000", "21,6 60,6 66,18 15,18", 75, 18);
                FillPoly(g, "#000000", "6,18 87,18 93,27 93,36 84,42 9,42 0,36 0,24", 75, 18);
            }
            DrawText(g, frame.TankNo, TankNoX, TankNoY, TankNoFontSize, Color.White);

            DrawText(g, frame.TankName, TankNameX + 2, TankNameY + 2, TankNameFontSize, Color.Black);
            DrawText(g, frame.TankName, TankNameX, TankNameY, TankNameFontSize, Color.White);

            // R 按钮：有 icons/btn_R.png 用图片，按住时变黑；否则内置绘制。
            bool rPressed = frame.PressedButtons.HasFlag(SellHeaderButtons.NextVehicle);
            if (!TryDrawButtonImage(g, "btn_R", rPressed, 492, 18, 42, 42))
            {
                FillPoly(g, "#000000", "495,18 531,18 534,21 534,57 531,60 495,60 492,57 492,21");
                FillRect(g, "#cbc6aa", 495, 21, 36, 36);
                FillRect(g, "#efecd8", 495, 21, 36, 3);
                FillRect(g, "#efecd8", 495, 21, 3, 36);
                FillRect(g, "#6d6952", 495, 54, 36, 3);
                FillRect(g, "#6d6952", 528, 21, 3, 36);
                DrawText(g, "R", 506, 47, 22, Color.FromArgb(0x2c, 0x2b, 0x22));
                DrawText(g, "R", 505, 46, 22, Color.White);
                if (rPressed) DimRect(g, 492, 18, 42, 42);
            }
        }
        else
        {
            // 顶部“当前道具类型”大图标的位置
            if (StampShopSellIconLoader.TryGetScaled(frame.CategoryIcon, HeaderIconSize, HeaderIconSize, out var overrideIcon))
                g.DrawImageUnscaled(overrideIcon, 111, 10);  // PNG 覆盖：改这里的 X/Y；大小改 HeaderIconSize
            else if (StampShopSellIcons.HeaderIcons.TryGetValue(frame.CategoryIcon, out var icon))
                DrawSvg(g, icon, 123, 12);  // 内置 SVG：改这里的 X/Y（内置矢量不随 HeaderIconSize 变）
            DrawText(g, frame.CategoryTitle, 180, 53, 32, Color.Black);
            DrawText(g, frame.CategoryTitle, 178, 51, 32, Color.White);
        }

        // pagerWidget 左三角：有 icons/btn_page_prev.png 用图片，按住时变黑；否则内置绘制。
        bool prevPressed = frame.PressedButtons.HasFlag(SellHeaderButtons.PagePrev);
        if (!TryDrawButtonImage(g, "btn_page_prev", prevPressed, 546, 24, 21, 30))
        {
            FillPoly(g, "#000000", "546,39 567,24 567,54");
            FillPoly(g, "#e60000", "549,39 564,28 564,50");
            FillPoly(g, "#a80000", "549,39 564,39 564,50");
            if (prevPressed) DimRect(g, 546, 24, 21, 30);
        }
        // 页码框
        FillRect(g, "#000000", 573, 21, 132, 39);
        FillRect(g, "#46573b", 576, 21, 129, 3);
        FillRect(g, "#46573b", 576, 21, 3, 36);
        FillRect(g, "#9eb48c", 576, 57, 129, 3);
        FillRect(g, "#9eb48c", 702, 24, 3, 36);
        FillRect(g, "#000000", 579, 24, 123, 33);
        DrawText(g, $"{frame.Page + 1}/{Math.Max(1, frame.PageCount)}", 640, 49, 22, PagerGreen, middle: true);
        // 右三角：有 icons/btn_page_next.png 用图片，按住时变黑；否则内置绘制。
        bool nextPressed = frame.PressedButtons.HasFlag(SellHeaderButtons.PageNext);
        if (!TryDrawButtonImage(g, "btn_page_next", nextPressed, 714, 24, 21, 30))
        {
            FillPoly(g, "#000000", "735,39 714,24 714,54");
            FillPoly(g, "#e60000", "732,39 717,28 717,50");
            FillPoly(g, "#a80000", "732,39 717,39 717,50");
            if (nextPressed) DimRect(g, 714, 24, 21, 30);
        }
    }

    /// <summary>
    /// 战车头部背景类型（按车辆 ID）：0/2/8 号为摩托（与 VehiclePassengers 的固定摩托槽位一致），
    /// 其余默认普通战车。想细分单座/多座/多人战车等类型时改这里并新增对应图标键即可；
    /// 也可以直接按车辆 ID 放 icons/vehicle_bg_&lt;ID&gt;.png 精确覆盖。
    /// </summary>
    internal static string VehicleBackgroundTypeKey(int vehicleId) =>
        vehicleId is 0 or 2 or 8 ? "vehicle_bg_moto" : "vehicle_bg_tank";

    private static bool TryDrawVehicleBackground(Graphics g, int vehicleId)
    {
        if (vehicleId < 0) return false;
        string perIdKey = $"vehicle_bg_{vehicleId}";
        if (StampShopSellIconLoader.TryGetScaled(perIdKey, VehicleBgWidth, VehicleBgHeight, out var perId))
        {
            g.DrawImageUnscaled(perId, VehicleBgX, VehicleBgY);
            return true;
        }
        string perTypeKey = VehicleBackgroundTypeKey(vehicleId);
        if (StampShopSellIconLoader.TryGetScaled(perTypeKey, VehicleBgWidth, VehicleBgHeight, out var perType))
        {
            g.DrawImageUnscaled(perType, VehicleBgX, VehicleBgY);
            return true;
        }
        return false;
    }

    /// <summary>尝试用 icons/&lt;key&gt;.png（或按住时的 &lt;key&gt;_pressed.png）绘制按钮；没有则返回 false 回退内置绘制。</summary>
    private static bool TryDrawButtonImage(Graphics g, string key, bool pressed, int x, int y, int width, int height)
    {
        if (!StampShopSellIconLoader.TryGetButton(key, pressed, width, height, out var bitmap)) return false;
        g.DrawImageUnscaled(bitmap, x, y);
        return true;
    }

    /// <summary>按钮按下时叠一层半透明黑（内置矢量按钮用；图片按钮默认由加载器直接压暗图片像素）。</summary>
    private static void DimRect(Graphics g, int x, int y, int width, int height, int alpha = 160)
    {
        using var brush = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
        g.FillRectangle(brush, x, y, width, height);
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
            int globalRow = frame.Page * ItemsPerPage + i;
            int rowIconSize, iconX, iconYOffset;
            if (frame.IsTank && globalRow >= 18)
            {
                rowIconSize = VehicleEquipIconSize; iconX = VehicleEquipIconX; iconYOffset = VehicleEquipIconYOffset;
            }
            else if (frame.IsTank)
            {
                rowIconSize = VehicleCargoIconSize; iconX = VehicleCargoIconX; iconYOffset = VehicleCargoIconYOffset;
            }
            else
            {
                rowIconSize = RowIconSize; iconX = RowIconX; iconYOffset = RowIconYOffset;
            }
            // 图标：未开启格 → 居中的灰色链条；装备空槽占位 → 槽位专属图标；标记 OK → 橙黄 OK 徽章；
            // 不可出售 → 红色叉号；否则常规图标。
            string iconType = row.Locked ? "locked"
                : row.Placeholder ? row.IconType
                : row.Ok ? "ok"
                : !row.Sellable ? "cross"
                : row.IconType;
            // 叉号有自己的额外偏移，独立于正常物品图标位置（按背包/货舱/装备页分别取）。
            if (iconType == "cross")
            {
                if (frame.IsTank && globalRow >= 18)
                {
                    iconX += CrossVehicleEquipOffsetX; iconYOffset += CrossVehicleEquipOffsetY;
                }
                else if (frame.IsTank)
                {
                    iconX += CrossVehicleCargoOffsetX; iconYOffset += CrossVehicleCargoOffsetY;
                }
                else
                {
                    iconX += CrossBagOffsetX; iconYOffset += CrossBagOffsetY;
                }
            }
            if (row.Locked)
            {
                // 未开启的容量格没有物品名，链条图标放在列表行中央（PNG 覆盖按 48×48 居中，SVG 为 96×30 居中）。
                if (StampShopSellIconLoader.TryGet(iconType, out var lockedPng))
                    g.DrawImageUnscaled(lockedPng, 366, yTop + 6);
                else if (StampShopSellIcons.RowIcons.TryGetValue(iconType, out var lockedIcon))
                    DrawSvg(g, lockedIcon, 342, yTop + 8);
            }
            else if (StampShopSellIconLoader.TryGetScaled(iconType, rowIconSize, rowIconSize, out var overrideIcon))
                g.DrawImageUnscaled(overrideIcon, iconX, yTop + iconYOffset);
            else if (StampShopSellIcons.RowIcons.TryGetValue(iconType, out var icon))
                DrawSvg(g, icon, iconX + 10, yTop + 12 + iconYOffset);

            // 不可出售行文字改为灰色（后端 Sellable=false 驱动）；未开启格保持绿色。
            bool positive = row.Sellable || row.Locked;
            Color textColor = positive ? GreenText : Color.FromArgb(0x8c, 0x96, 0x84);
            Color outlineColor = positive ? GreenOutline : Color.FromArgb(0x0c, 0x10, 0x0a);
            DrawText(g, row.Name, RowNameX + 2, yTop + RowNameYOffset + 2, RowNameFontSize, outlineColor);
            DrawText(g, row.Name, RowNameX, yTop + RowNameYOffset, RowNameFontSize, textColor);

            // 右列：背包=「: 数量」；战车=无冒号重量，数字放大、单位「t」保持原字号。
            if (frame.IsTank)
            {
                const float weightNumberSize = 36f;
                const float weightUnitSize = 28f;
                string weightText = row.RightText;
                bool hasUnit = weightText.EndsWith('t') || weightText.EndsWith('T');
                if (hasUnit)
                {
                    string number = weightText[..^1];
                    string unit = weightText[^1..];
                    float unitWidth = MeasureTextWidth(g, unit, weightUnitSize);
                    // 数字部分右边缘贴在单位左边；单位右对齐在原数量列的位置。
                    DrawText(g, number, 656f - unitWidth, yTop + 36, weightNumberSize, outlineColor, end: true, shadowDx: 2, shadowDy: 2);
                    DrawText(g, number, 654f - unitWidth, yTop + 34, weightNumberSize, textColor, end: true);
                    DrawText(g, unit, 656, yTop + 36, weightUnitSize, outlineColor, end: true, shadowDx: 2, shadowDy: 2);
                    DrawText(g, unit, 654, yTop + 34, weightUnitSize, textColor, end: true);
                }
                else
                {
                    DrawText(g, weightText, 656, yTop + 36, weightNumberSize, outlineColor, end: true, shadowDx: 2, shadowDy: 2);
                    DrawText(g, weightText, 654, yTop + 34, weightNumberSize, textColor, end: true);
                }
            }
            else
            {
                // 背包/普通列表：':' + 右对齐数量（数量最多两位，位置保持原样）。
                const float rightTextSize = 28f;
                float rightTextWidth = MeasureTextWidth(g, row.RightText, rightTextSize);
                float colonX = Math.Max(540f, 650f - rightTextWidth - 14f);
                DrawText(g, ":", colonX + 2, yTop + 36, rightTextSize, outlineColor);
                DrawText(g, ":", colonX, yTop + 34, rightTextSize, textColor);
                DrawText(g, row.RightText, 656, yTop + 36, rightTextSize, outlineColor, end: true, shadowDx: 2, shadowDy: 2);
                DrawText(g, row.RightText, 654, yTop + 34, rightTextSize, textColor, end: true);
            }
        }
    }

    private static void DrawFooter(Graphics g, bool isTank)
    {
        // SELECT / 整理 / Y 切换 / X 说明 均已移除；战车模式仅保留 L/R 切车提示（背包模式底栏留空）。
        if (!isTank) return;
//         const int circle = 250;
//         const int box = 271;
//         FillEllipse(g, "#000000", circle - 18, 555 - 18, 36, 36);
//         FillEllipse(g, "#4b5247", circle - 15, 555 - 15, 30, 30);
//         DrawText(g, "L", circle, 563, 21, Color.White, middle: true);
//         FillRect(g, "#000000", box, 537, 60, 36);
//         FillRect(g, "#192117", box + 3, 540, 54, 30);
//         FillRect(g, "#88a27b", box + 3, 540, 54, 3);
//         DrawText(g, "前车", box + 30, 564, 22, Color.White, middle: true);
//
//         const int rCircle = 386;
//         const int rBox = 407;
//         FillEllipse(g, "#000000", rCircle - 18, 555 - 18, 36, 36);
//         FillEllipse(g, "#4b5247", rCircle - 15, 555 - 15, 30, 30);
//         DrawText(g, "R", rCircle, 563, 21, Color.White, middle: true);
//         FillRect(g, "#000000", rBox, 537, 60, 36);
//         FillRect(g, "#192117", rBox + 3, 540, 54, 30);
//         FillRect(g, "#88a27b", rBox + 3, 540, 54, 3);
//         DrawText(g, "后车", rBox + 30, 564, 22, Color.White, middle: true);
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
    /// 显示件数、总价；仅印章店额外显示可得印章，A 确认 / B 返回列表。
    /// </summary>
    internal static byte[] RenderConfirm(int count, int total, bool countsStamps)
    {
        string line = countsStamps
            ? $"共 {count} 件   合计 {total} G   印章 +{total / 100}"
            : $"共 {count} 件   合计 {total} G";
        return RenderConfirmPanel("确认卖出", line);
    }

    /// <summary>
    /// 仓库寄存（战车道具批量存入）的二次确认面板（768×216 透明底），贴到上屏中央：
    /// 显示选中格数与仓库剩余空格，A 确认 / B 返回列表。
    /// </summary>
    internal static byte[] RenderConfirmDeposit(int count, int remainingSlots) =>
        RenderConfirmPanel("确认寄存", $"共 {count} 件   仓库剩余 {remainingSlots} 格");

    private static byte[] RenderConfirmPanel(string title, string line)
    {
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
        DrawText(g, title, 384, 76, 32, Color.Black, middle: true);
        DrawText(g, title, 382, 74, 32, Color.White, middle: true);
        // 分隔线
        FillRect(g, "#000000", 160, 92, 448, 3);
        FillRect(g, "#9eb48c", 160, 95, 448, 3);

        // 汇总行
        DrawText(g, line, 384, 138, 28, Color.Black, middle: true);
        DrawText(g, line, 382, 136, 28, StampShopSellTheme.Get("green-text"), middle: true);

        // 操作提示
        string hint = "A 确认    B 取消";
        DrawText(g, hint, 384, 178, 24, Color.Black, middle: true);
        DrawText(g, hint, 382, 176, 24, Color.FromArgb(0xd9, 0xf2, 0xc7), middle: true);

        return ToRgba(bmp);
    }

    internal const int StampHudWidth = 208;
    internal const int StampHudHeight = 44;

    /// <summary>
    /// 集换印章店选物时上屏常驻的小型 HUD（208×44 透明底，类似右上角金币栏大小）：
    /// 只显示「当前积分 xxxx」。
    /// </summary>
    internal static byte[] RenderStampProgress(int total)
    {
        using var bmp = new Bitmap(StampHudWidth, StampHudHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.None;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.Clear(Color.Transparent);

        // 小型切角边框 + 深绿底（与列表标题栏/金币栏风格接近）
        FillPoly(g, "#000000", "8,2 200,2 206,8 206,36 200,42 8,42 2,36 2,8");
        FillPoly(g, StampShopSellTheme.Hex("border-hi"), "9,5 199,5 203,9 203,35 199,39 9,39 5,35 5,9");
        FillPoly(g, "#1d3716", "9,7 199,7 201,10 201,34 199,37 9,37 7,34 7,10");
        FillRect(g, StampShopSellTheme.Hex("qty-top-0"), 10, 8, 188, 2);

        string text = $"当前积分 {total}";
        DrawText(g, text, 104, 30, 22, Color.Black, middle: true, shadowDx: 2, shadowDy: 2);
        DrawText(g, text, 104, 28, 22, Color.White, middle: true);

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

    private static float MeasureTextWidth(Graphics g, string text, float size)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        return g.MeasureString(text, GetFont(size), 4096, s_noWrapFormat).Width;
    }

    // 字体/StringFormat 复用：原来每次 DrawText 都 new Font + new StringFormat + Dispose（GDI+ 原生对象分配很贵，
    // 一整页要点几十次文字，翻页时累计成十几毫秒）；按字号缓存后无分配。字体对象不再 Dispose（生命周期=进程）。
    private static readonly Dictionary<float, Font> s_fontCache = [];
    private static readonly StringFormat s_noWrapFormat = CreateNoWrapFormat();

    private static StringFormat CreateNoWrapFormat()
    {
        var sf = new StringFormat(StringFormat.GenericTypographic);
        sf.FormatFlags |= StringFormatFlags.NoWrap;
        return sf;
    }

    private static Font GetFont(float size)
    {
        lock (s_fontCache)
        {
            if (!s_fontCache.TryGetValue(size, out var font))
            {
                font = new Font("SimHei", size, FontStyle.Regular, GraphicsUnit.Pixel);
                s_fontCache[size] = font;
            }
            return font;
        }
    }

    private static void DrawText(Graphics g, string text, float x, float y, float size, Color color,
        Color? shadow = null, bool middle = false, bool end = false, float shadowDx = 2, float shadowDy = 2)
    {
        if (string.IsNullOrEmpty(text)) return;
        var font = GetFont(size);
        // 只有需要右对齐/居中时才测宽；左对齐直接按 x 画，省一次 MeasureString。
        float left = x;
        if (end || middle)
        {
            float width = g.MeasureString(text, font, 4096, s_noWrapFormat).Width;
            left = end ? x - width : x - width / 2f;
        }
        float top = y - size * TextBaselineRatio;
        if (shadow.HasValue)
        {
            using var sb = new SolidBrush(shadow.Value);
            g.DrawString(text, font, sb, left + shadowDx, top + shadowDy, s_noWrapFormat);
        }
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, left, top, s_noWrapFormat);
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
#endif
