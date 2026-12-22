using System.Buffers.Binary;
using System.Text.Json;
using NTRModern;

namespace MetalMax3.NativeGame;

/// <summary>战车 9 个装备槽的固定语义（下标即槽号 0..8）。</summary>
internal enum VehicleEquipmentSlot
{
    /// <summary>槽 0：底盘（<c>record + 0x14</c>）。</summary>
    Chassis = 0,

    /// <summary>槽 1：C 装置（<c>record + 0x28</c>）。</summary>
    ControlDevice = 1,

    /// <summary>槽 2：引擎 1。</summary>
    Engine1 = 2,

    /// <summary>槽 3：引擎 2（双重引擎时使用）。</summary>
    Engine2 = 3,

    /// <summary>槽 4：装备 1（武器类，具体标签待 ROM 字库确认）。</summary>
    Equipment1 = 4,

    /// <summary>槽 5：装备 2。</summary>
    Equipment2 = 5,

    /// <summary>槽 6：装备 3。</summary>
    Equipment3 = 6,

    /// <summary>槽 7：装备 4。</summary>
    Equipment4 = 7,

    /// <summary>槽 8：装备 5。</summary>
    Equipment5 = 8,
}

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
}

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
}

/// <summary>玩家当前能看到的一辆战车：显示名、车辆编号、载货上限与 9 个装备槽。</summary>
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

/// <summary>战车携带的一种炮弹：弹种 ID 与数量。</summary>
internal sealed record NativeVehicleAmmo(int ShellId, int Quantity);

/// <summary>
/// 从主存或即时存档中读取「玩家当前能看到哪些战车、每辆车装了什么」的通用接口。
/// <para>
/// 可见车辆列表来自战车菜单状态：<c>Menu(0x021A47F0)+0x98</c> 是行→车辆编号表，
/// <c>Menu+0xC8</c> 是行类型表（type==2 表示这一行是战车）。这两个地址由项目现有的
/// <c>TankMenuSwitch</c>（战车菜单 Y 切换功能）实际使用并验证过。
/// </para>
/// </summary>
internal static class NativeVehicles
{
    private const uint MainMemoryBase = 0x02000000u;
    private const int MainMemorySize = 4 * 1024 * 1024;

    private const uint Menu = 0x021A47F0u;
    private const uint Vehicles = Menu + 0x98u;   // 行 -> 车辆编号 (u32)
    private const uint Types = Menu + 0xC8u;      // 行 -> 类型 (u32, 2=战车)
    private const int Rows = 12;

    private const uint VehicleRecordBase = 0x021A1B8Cu;
    private const uint VehicleRecordStride = 0x256u;
    private const uint EquipmentBase = 0x021A1BA0u;  // = record + 0x14
    private const uint EquipmentStride = 0x14u;
    private const int EquipmentSlotCount = 9;         // FUN_0208B36C: cmp r0,#9 / blt
    private const uint CapacityOffset = 0x20u;
    private const uint StatusOffset = 0x6u;          // 槽结构内 +6 的状态字节
    private const uint AmmoBase = 0x021A1DBCu;    // = 0x021A1B8C + 0x430
    private const int AmmoEntries = 13;
    private const int NameGlyphCount = 8;

    private const uint CargoOffset = 0xC8u;       // 载货数组相对车辆记录的偏移
    private const uint CargoStride = 0x14u;
    private const int MaxCargoSlots = 18;         // FUN_0203CD8C: cmp r4,#0x12 / blt

    /// <summary>从当前运行中的游戏读取可见战车。</summary>
    internal static IReadOnlyList<NativeVehicleInfo> FromLiveRam()
    {
        byte[]? ram = WanHooks.MainRam;
        if (ram is null || ram.Length < MainMemorySize)
            throw new InvalidDataException("游戏主存尚未初始化。");
        return Parse(ram);
    }

    /// <summary>直接从一个 .mm3state 快照读取可见战车（无需启动游戏）。</summary>
    internal static IReadOnlyList<NativeVehicleInfo> FromStateFile(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (!LibRecomp.Savestate.TryRead(file, out byte[] machine, out _, out _, out _, out _, out string error))
            throw new InvalidDataException($"不是有效的即时存档: {error}");
        if (!NativeInventory.TryExtractMainMemory(machine, out byte[]? ram) || ram is null)
            throw new InvalidDataException("快照中缺少 mainMemory 块。");
        return Parse(ram);
    }

    /// <summary>
    /// 获取当前玩家可见的战车列表（等价于 <see cref="FromLiveRam"/>，语义更直白）。
    /// 每一辆都带名称、ID、容量、9 个装备槽与容量道具。
    /// </summary>
    internal static IReadOnlyList<NativeVehicleInfo> GetVehicleList() => FromLiveRam();

    /// <summary>
    /// 按车辆 ID 获取当前可见战车；不可见或不存在时返回 null。
    /// </summary>
    internal static NativeVehicleInfo? GetVehicle(int vehicleId) =>
        FromLiveRam().FirstOrDefault(vehicle => vehicle.Id == vehicleId);

    /// <summary>
    /// 获取指定可见战车当前的整套装备（底盘、C装置、引擎1、引擎2、装备1..5）。
    /// 车辆不可见时返回 null。
    /// </summary>
    internal static VehicleLoadout? GetVehicleEquipment(int vehicleId) =>
        GetVehicle(vehicleId)?.Loadout;

    /// <summary>
    /// 获取指定可见战车的容量道具列表（含空槽，长度等于该车 Capacity）。
    /// 车辆不可见时返回空列表。
    /// </summary>
    internal static IReadOnlyList<NativeVehicleCargoSlot> GetVehicleCargo(int vehicleId) =>
        GetVehicle(vehicleId)?.Cargo ?? [];

    private static IReadOnlyList<NativeVehicleInfo> Parse(byte[] ram)
    {
        var result = new List<NativeVehicleInfo>();
        for (int row = 0; row < Rows; row++)
        {
            uint type = ReadU32(ram, Types + (uint)row * 4);
            if (type != 2) continue; // 只有 type==2 的行是战车

            uint id = ReadU32(ram, Vehicles + (uint)row * 4);
            if (id >= 20) continue; // 与 TankMenuSwitch 相同的合法范围校验

            uint record = VehicleRecordBase + id * VehicleRecordStride;
            var glyphs = new ushort[NameGlyphCount];
            for (int i = 0; i < glyphs.Length; i++)
                glyphs[i] = ReadU16(ram, record + (uint)i * 2);

            var equipment = new List<NativeVehicleEquipment>(EquipmentSlotCount);
            for (int slot = 0; slot < EquipmentSlotCount; slot++)
            {
                uint address = EquipmentBase + id * VehicleRecordStride + (uint)slot * EquipmentStride;
                equipment.Add(new NativeVehicleEquipment(
                    Slot: slot,
                    ItemId: ReadU16(ram, address),
                    Status: ReadU8(ram, address + StatusOffset),
                    Label: SlotLabel(slot),
                    Address: address,
                    Raw: ram.AsSpan((int)(address - MainMemoryBase), (int)EquipmentStride).ToArray()));
            }

            int capacity = ReadU8(ram, record + CapacityOffset);
            int cargoSlots = Math.Clamp(capacity, 0, MaxCargoSlots);
            var cargo = new List<NativeVehicleCargoSlot>(cargoSlots);
            for (int slot = 0; slot < cargoSlots; slot++)
            {
                uint address = record + CargoOffset + (uint)slot * CargoStride;
                cargo.Add(new NativeVehicleCargoSlot(
                    Slot: slot,
                    ItemId: ReadU16(ram, address),
                    Address: address,
                    Raw: ram.AsSpan((int)(address - MainMemoryBase), (int)CargoStride).ToArray()));
            }

            var ammo = new List<NativeVehicleAmmo>();
            uint ammoBase = AmmoBase + id * VehicleRecordStride;
            for (int i = 0; i < AmmoEntries; i++)
            {
                int shellId = ReadU8(ram, ammoBase + (uint)i * 2);
                int quantity = ReadU8(ram, ammoBase + (uint)i * 2 + 1);
                if (shellId != 0)
                    ammo.Add(new NativeVehicleAmmo(shellId, quantity));
            }

            result.Add(new NativeVehicleInfo
            {
                Row = row,
                Id = (int)id,
                Name = NativeGlyphMap.Decode(glyphs),
                NameGlyphs = glyphs,
                Capacity = capacity,
                EquipmentSlots = equipment,
                Cargo = cargo,
                Ammo = ammo,
            });
        }
        return result;
    }

    private static string SlotLabel(int slot) => slot switch
    {
        0 => "底盘",
        1 => "C装置",
        2 => "引擎1",
        3 => "引擎2",
        4 => "装备1",
        5 => "装备2",
        6 => "装备3",
        7 => "装备4",
        8 => "装备5",
        _ => $"槽{slot}",
    };

    private static int ReadU8(byte[] ram, uint address) => ram[(int)(address - MainMemoryBase)];

    private static ushort ReadU16(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 2));

    private static uint ReadU32(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 4));
}
