namespace MetalMax3.NativeGame.Entity.Item;

/// <summary>背包的一个物品条目：物品 ID、数量、来源分类与槽位下标。</summary>
/// <param name="ItemId">游戏内部物品编号（0 表示空格）。</param>
/// <param name="Quantity">数量；装备/特殊道具通常为 1。</param>
/// <param name="Category">所属分类。</param>
/// <param name="Slot">在分类数组中的下标。</param>
internal sealed record NativeItem(int ItemId, int Quantity, ItemCategory Category, int Slot)
{
    /// <summary>字库码位序列（游戏用 2 字节自定义字形，不是 Unicode）。</summary>
    public ushort[] NameGlyphs { get; init; } = [];

    /// <summary>尽力还原的中文名；字库未覆盖的字以「?」占位。</summary>
    public string Name { get; init; } = "";

    /// <summary>是否为空槽。</summary>
    public bool IsEmpty => ItemId == 0;
}
