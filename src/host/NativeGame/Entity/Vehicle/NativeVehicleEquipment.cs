using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>一辆战车上的一个装备槽（游戏实际使用 9 个槽，下标 0..8）。</summary>
/// <param name="Slot">装备槽下标（0..8）。</param>
/// <param name="ItemId">游戏内部物品编号（0 表示空槽）。</param>
/// <param name="Status">槽结构 +6 的状态字节；&gt;=100 表示未装备/损坏。</param>
/// <param name="Label">槽位显示名：底盘 / C装置 / 引擎1 / 引擎2 / 装备1..5。</param>
/// <param name="Address">该槽在 ARM9 主存中的绝对地址，便于调试。</param>
/// <param name="Raw">槽起始处的 0x14 字节原始数据（部分字段语义尚未确认）。</param>
internal sealed record NativeVehicleEquipment(
    int Slot,
    int ItemId,
    int Status,
    string Label,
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
