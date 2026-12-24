using System.Text.Json;
using MetalMax3.NativeGame.Entity.Vehicle;

namespace MetalMax3.NativeGame.Entity.Item;

/// <summary>
/// 统一的物品信息查询结果：无论道具、战车装备还是战车货舱道具，
/// 按物品 ID 查询后都得到同一组字段（ID / 中文名 / 重量 / 类型 / 价格）。
/// 这是界面显示物品名的通用入口，屏蔽了底层多张 ROM 目录的差异。
/// </summary>
/// <param name="ItemId">物品 ID。</param>
/// <param name="Name">中文名（字库缺字以 ? 占位）。</param>
/// <param name="Kind">来源类别：item / weapon / engine / controlUnit / chassis / cargo。</param>
/// <param name="KindLabel">中文类别标签（如「主炮」「战车道具」）。</param>
/// <param name="WeightHundredths">基础重量，单位 0.01 t；无重量数据为 0。</param>
/// <param name="PriceField">物品表价格原值。</param>
/// <param name="SellPrice">卖价（原价 × 0.75，四舍五入）。</param>
/// <param name="RangeLabel">武器范围中文标签。</param>
/// <param name="AttributeLabel">武器攻击属性中文标签。</param>
/// <param name="TraitLabel">C 装置特性中文标签。</param>
/// <param name="Found">是否在任一目录中找到。</param>
internal sealed record NativeItemInfo(
    int ItemId,
    string Name,
    string Kind,
    string KindLabel,
    int WeightHundredths,
    int PriceField,
    int SellPrice,
    string RangeLabel,
    string AttributeLabel,
    string TraitLabel,
    bool Found);

/// <summary>
/// 统一物品信息查询服务：按物品 ID 依次查询战车装备目录、战车货舱目录、通用物品目录，
/// 返回包含 ID、中文名、重量等字段的 <see cref="NativeItemInfo"/>。
/// 字库缺字由各目录的 nameGlyphs 在导出/纠正时用 NativeGlyphMap 解码，这里直接读取 name。
/// </summary>
internal static class NativeItemInfoService
{
    private const string CargoResourceName = "VehicleCargoCatalog.json";
    private static readonly Lazy<Dictionary<int, CargoEntry>> s_cargo = new(LoadCargo);

    private sealed record CargoEntry(int ItemId, string Name, int WeightHundredths, int PriceField);

    /// <summary>
    /// 按物品 ID 查询统一信息；三张目录都查不到时返回 Found=false 且 Name 为空。
    /// 查询优先级：战车装备 → 战车货舱道具 → 通用物品目录。
    /// </summary>
    internal static NativeItemInfo Get(int itemId)
    {
        // 1) 战车装备目录（武器/引擎/C装置/底盘）
        VehicleEquipmentEntry? eq = VehicleEquipmentCatalog.Get(itemId);
        if (eq is not null)
        {
            int price = NativeItemCatalog.Get(itemId)?.Price ?? 0;
            return new NativeItemInfo(
                itemId, eq.Name, eq.Kind, eq.CategoryLabel, eq.WeightHundredths,
                price, (int)Math.Round(price * VehicleEquipmentCatalog.SellPriceFactor),
                eq.RangeLabel, eq.AttributeLabel, eq.TraitLabel, true);
        }

        // 2) 战车货舱道具目录
        if (s_cargo.Value.TryGetValue(itemId, out CargoEntry? cargo))
        {
            return new NativeItemInfo(
                itemId, cargo.Name, "cargo", "战车道具", cargo.WeightHundredths,
                cargo.PriceField, (int)Math.Round(cargo.PriceField * VehicleEquipmentCatalog.SellPriceFactor),
                "", "", "", true);
        }

        // 3) 通用物品目录（恢复/战斗/特殊道具等，无重量数据）
        NativeItemCatalogEntry? item = NativeItemCatalog.Get(itemId);
        if (item is not null)
        {
            return new NativeItemInfo(
                itemId, item.Name, "item", "道具", 0,
                item.Price, (int)Math.Round(item.Price * VehicleEquipmentCatalog.SellPriceFactor),
                "", "", "", true);
        }

        return new NativeItemInfo(itemId, "", "", "", 0, 0, 0, "", "", "", false);
    }

    /// <summary>按物品 ID 查询中文名；找不到返回空串。</summary>
    internal static string GetName(int itemId) => Get(itemId).Name;

    private static Dictionary<int, CargoEntry> LoadCargo()
    {
        using var stream = typeof(NativeItemInfoService).Assembly.GetManifestResourceStream(CargoResourceName)
            ?? throw new InvalidDataException("Missing vehicle cargo catalog.");
        using var document = JsonDocument.Parse(stream);
        var result = new Dictionary<int, CargoEntry>();
        foreach (JsonProperty prop in document.RootElement.GetProperty("itemsById").EnumerateObject())
        {
            JsonElement row = prop.Value;
            int weight = row.GetProperty("baseStats").TryGetProperty("weightHundredths", out JsonElement w)
                ? w.GetInt32() : 0;
            result[int.Parse(prop.Name)] = new CargoEntry(
                row.GetProperty("itemId").GetInt32(),
                row.GetProperty("name").GetString() ?? "",
                weight,
                row.GetProperty("priceField").GetInt32());
        }
        return result;
    }
}
