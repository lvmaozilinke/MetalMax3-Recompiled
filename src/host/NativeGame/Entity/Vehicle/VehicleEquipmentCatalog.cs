using System.Text.Json;

namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>
/// ROM 静态目录里的战车装备基础属性（不含星级/改造等实例加成）。
/// 数据来自 tools/export_vehicle_equipment.py 导出的 vehicle-equipment-catalog.json。
/// </summary>
/// <param name="ItemId">物品 ID，用于和装备槽里的 ID 关联。</param>
/// <param name="Name">装备名称（缺字以 ? 占位）。</param>
/// <param name="Kind">导出器类别：weapon / engine / controlUnit / chassis。</param>
/// <param name="Category">游戏原始物品类别编号。</param>
/// <param name="BaseAttack">基础攻击（仅武器）。</param>
/// <param name="BaseDefense">基础防御（武器/C装置/引擎）。</param>
/// <param name="BaseAmmo">基础弹仓上限（仅武器）。</param>
/// <param name="RangeCode">攻击范围原版编号（仅武器）。</param>
/// <param name="AttributeCode">攻击属性显示码（仅武器）。</param>
/// <param name="WeightHundredths">基础重量，单位 0.01 t。</param>
/// <param name="LoadHundredths">基础载重，单位 0.01 t（仅引擎）。</param>
internal sealed record VehicleEquipmentEntry(
    int ItemId,
    string Name,
    string Kind,
    int Category,
    int BaseAttack,
    int BaseDefense,
    int BaseAmmo,
    int RangeCode,
    int AttributeCode,
    int WeightHundredths,
    int LoadHundredths);

/// <summary>
/// 战车装备静态目录服务：按物品 ID 查询 ROM 基础属性。
/// 内嵌 vehicle-equipment-catalog.json，作为「基础值 vs 实例值」对照的基准。
/// </summary>
internal static class VehicleEquipmentCatalog
{
    private const string ResourceName = "VehicleEquipmentCatalog.json";

    private static readonly Lazy<Dictionary<int, VehicleEquipmentEntry>> s_items = new(Load);
    private static readonly Lazy<int[]> s_starPercent = new(LoadStarPercent);

    /// <summary>星级倍率表：索引 0..3 对应 0..3 星，值为百分比（100=100%）。</summary>
    internal static int[] StarPercent => s_starPercent.Value;

    /// <summary>按物品 ID 查询目录条目；未收录返回 null。</summary>
    internal static VehicleEquipmentEntry? Get(int itemId) =>
        s_items.Value.TryGetValue(itemId, out VehicleEquipmentEntry? entry) ? entry : null;

    /// <summary>按物品 ID 查询名称；未收录返回空串。</summary>
    internal static string GetName(int itemId) => Get(itemId)?.Name ?? "";

    /// <summary>星级倍率：star=0..3，返回百分比（如 110）。越界返回 100。</summary>
    internal static int GetStarPercent(int star) =>
        star >= 0 && star < s_starPercent.Value.Length ? s_starPercent.Value[star] : 100;

    private static Dictionary<int, VehicleEquipmentEntry> Load()
    {
        using var stream = typeof(VehicleEquipmentCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Missing vehicle equipment catalog.");
        using var document = JsonDocument.Parse(stream);
        var itemsById = document.RootElement.GetProperty("itemsById");
        var result = new Dictionary<int, VehicleEquipmentEntry>();
        foreach (JsonProperty prop in itemsById.EnumerateObject())
        {
            JsonElement row = prop.Value;
            JsonElement stats = row.GetProperty("baseStats");
            int GetStat(string name) => stats.TryGetProperty(name, out JsonElement v) ? v.GetInt32() : 0;
            result[int.Parse(prop.Name)] = new VehicleEquipmentEntry(
                row.GetProperty("itemId").GetInt32(),
                row.GetProperty("name").GetString() ?? "",
                row.GetProperty("kind").GetString() ?? "",
                row.GetProperty("category").GetInt32(),
                GetStat("attack"),
                GetStat("defense"),
                GetStat("ammoCapacity"),
                GetStat("rangeCode"),
                GetStat("attributeCode"),
                GetStat("weightHundredths"),
                GetStat("loadCapacityHundredths"));
        }
        return result;
    }

    private static int[] LoadStarPercent()
    {
        using var stream = typeof(VehicleEquipmentCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Missing vehicle equipment catalog.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("starPercent").EnumerateArray()
            .Select(v => v.GetInt32()).ToArray();
    }
}
