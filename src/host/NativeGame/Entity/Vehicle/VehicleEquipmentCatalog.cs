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
/// <param name="TraitId">C 装置特性编号（0=无）。</param>
/// <param name="RangeLabel">范围中文标签（仅武器）。</param>
/// <param name="AttributeLabel">攻击属性中文标签（仅武器）。</param>
/// <param name="TraitLabel">C 装置特性中文标签。</param>
/// <param name="CategoryLabel">装备类型中文标签。</param>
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
    int LoadHundredths,
    int TraitId,
    string RangeLabel,
    string AttributeLabel,
    string TraitLabel,
    string CategoryLabel);

/// <summary>
/// 战车装备静态目录服务：按物品 ID 查询 ROM 基础属性。
/// 内嵌 vehicle-equipment-catalog.json，作为「基础值 vs 实例值」对照的基准。
/// </summary>
internal static class VehicleEquipmentCatalog
{
    private const string ResourceName = "VehicleEquipmentCatalog.json";

    private static readonly Lazy<Dictionary<int, VehicleEquipmentEntry>> s_items = new(Load);
    private static readonly Lazy<CatalogLabels> s_labels = new(LoadLabels);
    private static readonly Lazy<Dictionary<int, byte[]>> s_records = new(LoadRecords);
    internal static IReadOnlyDictionary<int,byte[]> Records => s_records.Value;
    private static readonly Lazy<Dictionary<int,byte[]>> s_chassis = new(() =>
        Records.Where(pair => Get(pair.Key)?.Kind=="chassis").ToDictionary(pair=>pair.Key,pair=>pair.Value));

    internal static IEnumerable<VehicleEquipmentEntry> Entries => s_items.Value.Values;
    internal static IReadOnlyDictionary<int, byte[]> ChassisRecords => s_chassis.Value;

    private static Dictionary<int, byte[]> LoadRecords()
    {
        using var stream = typeof(VehicleEquipmentCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Missing vehicle equipment catalog.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("itemsById").EnumerateObject()
            .Select(property => property.Value)
            .ToDictionary(item => item.GetProperty("itemId").GetInt32(), item =>
                Convert.FromHexString(item.GetProperty("source").GetProperty("equipmentRecordHex").GetString()!));
    }

    /// <summary>状态分界与卖价系数等随目录导出的标签常量。</summary>
    internal sealed record CatalogLabels(
        int[] StarPercent, int NormalMax, int DamagedMax, double SellPriceFactor);

    /// <summary>星级倍率表：索引 0..3 对应 0..3 星，值为百分比（100=100%）。</summary>
    internal static int[] StarPercent => s_labels.Value.StarPercent;

    /// <summary>卖价系数（原价格 × 此值）。</summary>
    internal static double SellPriceFactor => s_labels.Value.SellPriceFactor;

    /// <summary>按物品 ID 查询目录条目；未收录返回 null。</summary>
    internal static VehicleEquipmentEntry? Get(int itemId) =>
        s_items.Value.TryGetValue(itemId, out VehicleEquipmentEntry? entry) ? entry : null;

    /// <summary>按物品 ID 查询名称；未收录返回空串。</summary>
    internal static string GetName(int itemId) => Get(itemId)?.Name ?? "";

    /// <summary>星级倍率：star=0..3，返回百分比（如 110）。越界返回 100。</summary>
    internal static int GetStarPercent(int star) =>
        star >= 0 && star < s_labels.Value.StarPercent.Length ? s_labels.Value.StarPercent[star] : 100;

    /// <summary>按装备槽状态字节（+0x06 u8）判断显示状态：0=正常 1=损伤 2=破损。</summary>
    internal static int StatusLevel(int status) =>
        status <= s_labels.Value.NormalMax ? 0 : status <= s_labels.Value.DamagedMax ? 1 : 2;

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
            JsonElement labels = stats.TryGetProperty("labels", out JsonElement l) ? l : default;
            int GetStat(string name) => stats.TryGetProperty(name, out JsonElement v) ? v.GetInt32() : 0;
            string GetLabel(string name) => labels.ValueKind == JsonValueKind.Object &&
                labels.TryGetProperty(name, out JsonElement v) ? v.GetString() ?? "" : "";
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
                GetStat("loadCapacityHundredths"),
                GetStat("traitId"),
                GetLabel("range"),
                GetLabel("attribute"),
                GetLabel("trait"),
                GetLabel("category"));
        }
        return result;
    }

    private static CatalogLabels LoadLabels()
    {
        using var stream = typeof(VehicleEquipmentCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Missing vehicle equipment catalog.");
        using var document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        int[] starPercent = root.GetProperty("starPercent").EnumerateArray()
            .Select(v => v.GetInt32()).ToArray();
        JsonElement labels = root.GetProperty("labels");
        JsonElement status = labels.GetProperty("status");
        int normalMax = status.GetProperty("normalMax").GetInt32();
        int damagedMax = status.GetProperty("damagedMax").GetInt32();
        double sellFactor = labels.GetProperty("sellPriceFactor").GetDouble();
        return new CatalogLabels(starPercent, normalMax, damagedMax, sellFactor);
    }
}
