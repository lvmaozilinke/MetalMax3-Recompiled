using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>战车容量（载货槽）中的一个槽位。</summary>
/// <param name="Slot">容量槽下标（从 0 开始，最多 18 格）。</param>
/// <param name="ItemId">游戏内部物品编号（0 表示空槽）。</param>
/// <param name="Address">该槽在 ARM9 主存中的绝对地址。</param>
/// <param name="Raw">槽起始处的 0x14 字节原始数据。</param>
internal sealed record NativeVehicleCargoSlot(
    int Slot,
    int ItemId,
    uint Address,
    IReadOnlyList<byte> Raw)
{
    /// <summary>是否为空槽。</summary>
    public bool IsEmpty => ItemId == 0;

    /// <summary>按物品 ID 从统一目录查询到的中文名；空槽返回空串。</summary>
    public string Name => IsEmpty ? "" : NativeItemInfoService.Get(ItemId).Name;

    /// <summary>按物品 ID 从统一目录查询到的完整信息（ID/中文名/重量/类型等）。</summary>
    public NativeItemInfo Info => NativeItemInfoService.Get(ItemId);
}
