namespace MetalMax3.NativeGame.Entity.Vehicle;

/// <summary>玩家当前能看到的一辆战车：显示名、车辆编号、载货上限、装备槽与容量道具。</summary>
internal sealed record NativeVehicleInfo
{
    /// <summary>菜单里的行号（1/3/5/7/9/11 为战车行）。</summary>
    public required int Row { get; init; }

    /// <summary>车辆内部编号（0..11），对应 <c>0x021A1B8C + id*0x256</c> 的记录。</summary>
    public required int Id { get; init; }

    /// <summary>显示名（如「狼一05」）。由字形码位解码，未覆盖字以 ? 占位。</summary>
    public required string Name { get; init; }

    /// <summary>原始字形码位序列，便于后续补全字库表。</summary>
    public required ushort[] NameGlyphs { get; init; }

    /// <summary>可载道具数量上限（记录 +0x20 的 u8）。</summary>
    public required int Capacity { get; init; }

    /// <summary>
    /// 9 个装备槽（含空槽），按槽号升序。
    /// 反编译 <c>FUN_0208B36C</c> 确认遍历范围为 slot=0..8、步长 0x14。
    /// </summary>
    public required IReadOnlyList<NativeVehicleEquipment> EquipmentSlots { get; init; }

    /// <summary>
    /// 按语义命名的整套装备：底盘、C装置、引擎1、引擎2、装备1..5。
    /// UI 可直接绑定 <see cref="VehicleLoadout.All"/> 或 <see cref="VehicleLoadout.Equipped"/>。
    /// </summary>
    public VehicleLoadout Loadout => new(
        Chassis: EquipmentSlots[0],
        ControlDevice: EquipmentSlots[1],
        Engine1: EquipmentSlots[2],
        Engine2: EquipmentSlots[3],
        Equipment1: EquipmentSlots[4],
        Equipment2: EquipmentSlots[5],
        Equipment3: EquipmentSlots[6],
        Equipment4: EquipmentSlots[7],
        Equipment5: EquipmentSlots[8]);

    /// <summary>按枚举取一个装备槽。</summary>
    public NativeVehicleEquipment GetEquipment(VehicleEquipmentSlot slot) => EquipmentSlots[(int)slot];

    /// <summary>底盘（槽 0）的物品编号，空槽返回 0。来源：BattleAttackMemory 已验证。</summary>
    public int ChassisItemId => EquipmentSlots[0].ItemId;

    /// <summary>C 装置（槽 1）的物品编号，空槽返回 0。来源：BattleAttackMemory 已验证。</summary>
    public int ControlDeviceItemId => EquipmentSlots[1].ItemId;

    /// <summary>
    /// 容量（载货槽）列表，长度等于 <see cref="Capacity"/>（最多 18 格），含空槽。
    /// 来源：反编译 <c>FUN_0203CD8C</c> / <c>FUN_020E2240</c> 确认
    /// 载货数组在 <c>record + 0xC8</c>、步长 0x14、固定 18 格；每格一个物品，无堆叠数量。
    /// </summary>
    public required IReadOnlyList<NativeVehicleCargoSlot> Cargo { get; init; }

    /// <summary>容量里只包含非空道具的列表，供 UI 直接显示。</summary>
    public IReadOnlyList<NativeVehicleCargoSlot> CargoItems =>
        Cargo.Where(slot => slot.ItemId != 0).ToList();

    /// <summary>已占用的容量格数。</summary>
    public int UsedCapacity => Cargo.Count(slot => slot.ItemId != 0);

    /// <summary>
    /// 炮弹携带表（13 组：弹种 + 数量，来自 <c>0x021A1DBC + id*0x256</c>）。
    /// 每项第一个字节是弹种 ID，第二个是数量；0 表示空槽。
    /// </summary>
    public required IReadOnlyList<NativeVehicleAmmo> Ammo { get; init; }
}
