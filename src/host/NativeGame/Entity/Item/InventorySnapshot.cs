namespace MetalMax3.NativeGame.Entity.Item;

/// <summary>一次完整的背包读取结果，按游戏分类组织，全是已解码的强类型条目。</summary>
internal sealed record InventorySnapshot(
    IReadOnlyList<NativeItem> Recovery,
    IReadOnlyList<NativeItem> Battle,
    IReadOnlyList<NativeItem> Special,
    IReadOnlyList<NativeItem> Equipment)
{
    /// <summary>只返回非空格子。</summary>
    public IEnumerable<NativeItem> Filled => Recovery.Concat(Battle).Concat(Special).Concat(Equipment)
        .Where(item => item.ItemId != 0);

    /// <summary>按分类返回非空格子。</summary>
    public IEnumerable<NativeItem> ByCategory(ItemCategory category) => category switch
    {
        ItemCategory.Recovery => Recovery.Where(i => i.ItemId != 0),
        ItemCategory.Battle => Battle.Where(i => i.ItemId != 0),
        ItemCategory.Special => Special.Where(i => i.ItemId != 0),
        ItemCategory.Equipment => Equipment.Where(i => i.ItemId != 0),
        _ => [],
    };
}
