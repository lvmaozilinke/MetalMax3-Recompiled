using System.Globalization;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;

namespace MetalMax3.Features.StampShopSell;

/// <summary>顶部按钮的按住状态（由 Overlay 控制器根据当前按住的按键计算，用于按下视觉反馈）。</summary>
[Flags]
internal enum SellHeaderButtons
{
    None = 0,
    PrevVehicle = 1,  // 顶部 L 按钮（上一辆车）
    NextVehicle = 2,  // 顶部 R 按钮（下一辆车）
    PagePrev = 4,     // 红色左翻页三角
    PageNext = 8,     // 红色右翻页三角
}

/// <summary>1:1 复刻 <c>temp/出售物品demo.html</c> 的一行出售窗口数据（页面 ViewModel）。</summary>
internal sealed record SellPreviewRow(
    string Name,
    string RightText,
    string IconType,
    bool Sellable,
    bool Ok = false,
    bool Locked = false,
    bool Placeholder = false);

/// <summary>1:1 复刻 demo 的整屏出售窗口数据（768×576 = NDS 单屏 256×192 的 3 倍）。</summary>
internal sealed record SellPreviewFrame(
    string CategoryTitle,
    string CategoryIcon,
    bool IsTank,
    string TankNo,
    string TankName,
    int Page,
    int PageCount,
    IReadOnlyList<SellPreviewRow?> Rows,
    int Cursor,
    bool ShowCursor = true,
    SellHeaderButtons PressedButtons = SellHeaderButtons.None,
    int VehicleId = -1);

/// <summary>
/// 出售窗口“页面组装层”（类似 Java 的 Page/ViewModel）：把业务行数据转成页面模型，
/// 负责页码、行文字/图标键/OK 标记等显示判断；不做绘制、不改游戏状态。
/// 真正画图在 <see cref="StampShopSellRenderer"/>，贴图缓存在 <see cref="StampShopSellOverlayView"/>。
/// </summary>
internal static class StampShopSellPage
{
    internal const int ItemsPerPage = 9;
    internal const int EmptyRowId = -1;
    internal const int UnsellableRowId = -2;

    // 按原版 r1 类别顺序（0=道具 1=回复 2=战斗 3=装备）
    internal static readonly string[] BagCategoryTitles = ["道具", "回复", "战斗", "装备"];
    // 顶部大图标键（对应 StampShopSellIcons.HeaderIcons 的键名；道具键是 "items"）。
    internal static readonly string[] BagCategoryIcons = ["items", "recovery", "battle", "equip"];
    internal static readonly string[] BagRowIcons = ["bag", "med", "grenade", "equip"];
    internal static readonly string[] TankRowIcons = ["tankBox", "tankChain", "tankScrap", "tankShield"];

    /// <summary>战车装备页 9 个槽位的专属图标键：底盘 / C装置 / 引擎1 / 引擎2 / 装备1~5。</summary>
    internal static readonly string[] EquipmentSlotIcons =
    [
        "equip_chassis", "equip_cunit", "equip_engine1", "equip_engine2",
        "equip_1", "equip_2", "equip_3", "equip_4", "equip_5",
    ];

    /// <summary>构建背包或车辆的可卖行（业务服务输出，页面只读）。</summary>
    internal static IReadOnlyList<NativeShopService.SaleRow> BuildRows(bool vehicleMode, int codeOrCategory)
    {
        if (vehicleMode)
            return NativeShopService.BuildVehicleSaleRows(codeOrCategory);
        int bagCategory = NativeShopService.GameCategoryToItemCategory(codeOrCategory);
        return bagCategory >= 0
            ? NativeShopService.BuildBagSaleRows(NativeInventoryService.FromLiveRam(), bagCategory)
            : [];
    }

    /// <summary>
    /// 行图标：按物品静态目录 <see cref="NativeItemCatalog.Get"/> 的 Category 细分（页面显示规则，非售卖规则）。
    /// 装备：1 武器 / 2 头盔 / 3 衣服 / 4 鞋 / 5 手套 / 6 装饰品；
    /// 背包道具：7 普通道具 / 8 恢复 / 9 战斗；
    /// 战车：11 底盘 / 12 引擎 / 13 C装置 / 14 主炮 / 15 机枪 / 16 S-E / 17-19 固定型 / 20+ 货舱类 / 27 弹药。
    /// </summary>
    internal static string ItemIconKey(int itemId, bool vehicleMode, int bagCategory, int rowOffset)
    {
        // 战车特殊物品按 ID 单独给图标（它们目录 Category 也是 21/22/23/26，但用途/外观不同）：
        //   666-671 伪装迷彩 + 碱性/镜面/隐形/防火/耐寒防护膜 → film（防护膜）
        //   672-677 接地链/黑钢锁/毛绒兔兔/安全护符/邻居君/增值君 → auxx（战车辅助/接地类）
        //   699-702 铅化蘑菇/巨大铅化蘑菇/鸟粪/信件印章 → stain（粘在战车物品栏上的污物；游戏里无法自行取下，只能去洗车清除）
        string? specialIcon = itemId switch
        {
            >= 666 and <= 671 => "film",
            >= 672 and <= 677 => "auxx",
            >= 699 and <= 702 => "stain",
            _ => null,
        };
        if (specialIcon is not null) return specialIcon;
        int cat = NativeItemCatalog.Get(itemId)?.Category ?? -1;
        if (vehicleMode)
        {
            return cat switch
            {
                11 => "chassis",
                12 => "engine",
                13 => "cunit",
                14 => "mainGun",
                15 => "subGun",
                16 => "se",
                17 => "mainGun",
                18 => "subGun",
                19 => "se",
                20 or 21 or 22 or 23 or 26 => "cargo",
                25 => "scrap",
                27 => "ammo",
                _ => TankRowIcons[rowOffset % TankRowIcons.Length],
            };
        }
        return cat switch
        {
            1 => "weapon",
            2 => "helmet",
            3 => "clothes",
            4 => "shoes",
            5 => "gloves",
            6 => "accessory",
            7 => "bag",
            8 => "med",
            9 => "grenade",
            27 => "ammo",
            _ => BagRowIcons[Math.Clamp(bagCategory, 0, BagRowIcons.Length - 1)],
        };
    }

    /// <summary>优先显示槽内实际重量。只有没有实例快照的行才使用目录基础重量。</summary>
    internal static string FormatItemWeight(NativeShopService.SaleRow row)
    {
        int hundredths = row.WeightHundredths ?? NativeItemInfoService.Get(row.ItemId).WeightHundredths;
        return (hundredths / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + "t";
    }

    /// <summary>
    /// 组装一页出售列表页面数据。纯函数：不调用 overlay/不写主存。
    /// <paramref name="okQty"/> 的键是全局行号（page*9 + 行号）；类别预览传 null 且 showCursor=false。
    /// </summary>
    internal static SellPreviewFrame BuildFrame(bool vehicleMode, int codeOrCategory, int page, int pick,
        IReadOnlyDictionary<int, int>? okQty, bool showCursor, SellHeaderButtons pressedButtons = SellHeaderButtons.None) =>
        BuildFrameFromRows(BuildRows(vehicleMode, codeOrCategory), vehicleMode, codeOrCategory, page, pick,
            okQty, showCursor, pressedButtons);

    /// <summary>
    /// 用外部传入的行数据组装页面（仓库寄存等「战车道具」流程复用同一套绘制与页面模型：
    /// 行是否可用由业务服务按寄存规则计算，页面只读 <see cref="NativeShopService.SaleRow"/>）。
    /// </summary>
    internal static SellPreviewFrame BuildFrameFromRows(IReadOnlyList<NativeShopService.SaleRow> rows,
        bool vehicleMode, int codeOrCategory, int page, int pick,
        IReadOnlyDictionary<int, int>? okQty, bool showCursor, SellHeaderButtons pressedButtons = SellHeaderButtons.None)
    {
        int pageCount = Math.Max(1, (rows.Count + ItemsPerPage - 1) / ItemsPerPage);
        var frameRows = new List<SellPreviewRow?>(ItemsPerPage);
        for (int i = 0; i < ItemsPerPage; i++)
        {
            int index = page * ItemsPerPage + i;
            if (index >= rows.Count) { frameRows.Add(null); continue; }
            var row = rows[index];
            // 战车第 3 页（索引 18..26）为 9 个装备槽：每行固定显示对应槽位的专属图标（空槽也显示图标占位）。
            int equipSlot = vehicleMode && index >= 18 ? index - 18 : -1;
            string slotIcon = equipSlot is >= 0 and < 9 ? EquipmentSlotIcons[equipSlot] : "";
            if (row.ItemId == 0)
            {
                if (equipSlot >= 0)
                    frameRows.Add(new SellPreviewRow("", "", slotIcon, Sellable: false, Placeholder: true));
                else if (vehicleMode && row.BlockReason == NativeShopService.LockedSlotReason)
                    frameRows.Add(new SellPreviewRow("", "0.00t", "locked", Sellable: false, Locked: true));
                else
                    frameRows.Add(null);
                continue;
            }
            string icon = equipSlot >= 0 ? slotIcon : ItemIconKey(row.ItemId, vehicleMode, codeOrCategory, index);
            frameRows.Add(new SellPreviewRow(
                row.Name,
                // 背包列表右侧显示持有数量；战车列表右侧显示该物品重量（单位 t，如 0.05t）。
                vehicleMode ? FormatItemWeight(row) : $"{row.Quantity}",
                icon,
                row.Sellable,
                Ok: okQty?.ContainsKey(index) == true));
        }

        string title;
        string headerIcon;
        bool isTank = vehicleMode;
        string tankNo = "NO. 5";
        string tankName = "";
        if (vehicleMode)
        {
            (tankName, tankNo) = NativeShopService.ReadVehicleTitle(codeOrCategory);
            title = tankName;
            headerIcon = "";
        }
        else
        {
            int cat = Math.Clamp(codeOrCategory, 0, BagCategoryTitles.Length - 1);
            title = BagCategoryTitles[cat];
            headerIcon = BagCategoryIcons[cat];
        }

        return new SellPreviewFrame(title, headerIcon, isTank, tankNo, tankName, page, pageCount,
            frameRows, pick, showCursor, pressedButtons, vehicleMode ? codeOrCategory : -1);
    }
}
