using System.Text.Json;
using MetalMax3.NativeGame.Service;

namespace MetalMax3.NativeGame.Entity.Item;

/// <summary>从 ROM 归档导出的物品目录条目：名称字形、价格、分类等。</summary>
internal sealed record NativeItemCatalogEntry(
    int ItemId,
    string Name,
    ushort[] NameGlyphs,
    int Category,
    int Price,
    int Flags);

/// <summary>物品静态目录服务：按 ID 查询物品名/价格，数据来自内嵌的 NativeItemCatalog.json。</summary>
internal static class NativeItemCatalog
{
    private const string ResourceName = "NativeItemCatalog.json";

    private static readonly Lazy<Dictionary<int, NativeItemCatalogEntry>> s_items = new(Load);

    /// <summary>按物品 ID 查询目录条目；未收录返回 null。</summary>
    internal static NativeItemCatalogEntry? Get(int itemId) =>
        s_items.Value.TryGetValue(itemId, out NativeItemCatalogEntry? entry) ? entry : null;

    /// <summary>按物品 ID 查询中文名（字库缺字以 ? 占位）；未收录返回空串。</summary>
    internal static string GetName(int itemId) => Get(itemId)?.Name ?? "";

    internal static IEnumerable<NativeItemCatalogEntry> Entries => s_items.Value.Values;

    private static Dictionary<int, NativeItemCatalogEntry> Load()
    {
        using var stream = typeof(NativeItemCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Missing native item catalog.");
        using var document = JsonDocument.Parse(stream);
        var result = new Dictionary<int, NativeItemCatalogEntry>();
        foreach (JsonElement row in document.RootElement.EnumerateArray())
        {
            int id = row.GetProperty("Id").GetInt32();
            var glyphs = row.GetProperty("NameGlyphs").EnumerateArray()
                .Select(g => (ushort)g.GetInt32()).ToArray();
            result[id] = new NativeItemCatalogEntry(
                id,
                NativeGlyphMap.Decode(glyphs),
                glyphs,
                row.GetProperty("Category").GetInt32(),
                row.GetProperty("Price").GetInt32(),
                row.GetProperty("Flags").GetInt32());
        }
        return result;
    }
}
