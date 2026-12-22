namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>
/// 一辆战车当前的全套装备，按游戏槽位语义命名，供 UI 直接绑定。
/// 顺序：底盘、C装置、引擎1、引擎2、装备1..5。
/// </summary>
internal sealed record VehicleLoadout(
    NativeVehicleEquipment Chassis,
    NativeVehicleEquipment ControlDevice,
    NativeVehicleEquipment Engine1,
    NativeVehicleEquipment Engine2,
    NativeVehicleEquipment Equipment1,
    NativeVehicleEquipment Equipment2,
    NativeVehicleEquipment Equipment3,
    NativeVehicleEquipment Equipment4,
    NativeVehicleEquipment Equipment5)
{
    /// <summary>按槽号 0..8 排列的全部 9 个槽。</summary>
    public IReadOnlyList<NativeVehicleEquipment> All =>
    [
        Chassis, ControlDevice, Engine1, Engine2,
        Equipment1, Equipment2, Equipment3, Equipment4, Equipment5,
    ];

    /// <summary>只返回非空槽。</summary>
    public IReadOnlyList<NativeVehicleEquipment> Equipped =>
        All.Where(slot => slot.ItemId != 0).ToList();
}
