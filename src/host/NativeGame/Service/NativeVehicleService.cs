using MetalMax3.NativeGame.Entity.Vehicle;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 战车数据访问服务（Service 层）：读取「玩家当前能看到哪些战车、每辆车的装备与容量道具」。
///
/// <para><b>怎么调用：</b></para>
/// <code>
/// using MetalMax3.NativeGame.Entity.Vehicle;
/// using MetalMax3.NativeGame.Service;
///
/// // 1) 右侧车列表（只含当前玩家可见的战车）
/// IReadOnlyList&lt;NativeVehicleInfo&gt; vehicles = NativeVehicleService.GetVehicleList();
///
/// // 2) 某一辆车的整套装备：底盘、C装置、引擎1、引擎2、装备1..5
/// VehicleLoadout? loadout = NativeVehicleService.GetVehicleEquipment(4);
/// NativeVehicleEquipment chassis = loadout.Chassis;   // 槽 0
/// NativeVehicleEquipment cDevice = loadout.ControlDevice; // 槽 1
/// NativeVehicleEquipment engine1 = loadout.Engine1;   // 槽 2
/// NativeVehicleEquipment engine2 = loadout.Engine2;   // 槽 3
/// NativeVehicleEquipment equip1 = loadout.Equipment1; // 槽 4 .. Equipment5 槽 8
/// foreach (NativeVehicleEquipment slot in loadout.All) { ... }      // 9 槽含空
/// foreach (NativeVehicleEquipment slot in loadout.Equipped) { ... } // 只含非空
///
/// // 3) 某一辆车的容量道具（长度 = 该车 Capacity，最多 18 格，含空槽）
/// IReadOnlyList&lt;NativeVehicleCargoSlot&gt; cargo = NativeVehicleService.GetVehicleCargo(4);
/// foreach (NativeVehicleCargoSlot slot in cargo) { ... }
///
/// // 4) 直接取某辆车对象（一次拿到上面所有数据）
/// NativeVehicleInfo? v = NativeVehicleService.GetVehicle(4);
/// // v.Id / v.Name / v.Capacity / v.UsedCapacity / v.Loadout / v.Cargo / v.CargoItems / v.Ammo
///
/// // 离线验证：不启动游戏，直接读 .mm3state
/// IReadOnlyList&lt;NativeVehicleInfo&gt; offline = NativeVehicleService.FromStateFile(path);
/// </code>
///
/// <para><b>能获取到什么：</b></para>
/// <list type="bullet">
/// <item><see cref="NativeVehicleInfo.Id"/>：车辆内部 ID（0..11，如 4 / 10 / 5）。</item>
/// <item><see cref="NativeVehicleInfo.Name"/>：车名（如「狼一05」），由字形码位解码。</item>
/// <item><see cref="NativeVehicleInfo.Capacity"/> / <see cref="NativeVehicleInfo.UsedCapacity"/>：容量与已用格数。</item>
/// <item><see cref="NativeVehicleInfo.Loadout"/>：9 个装备槽（底盘/C装置/引擎1/引擎2/装备1..5）。</item>
/// <item><see cref="NativeVehicleInfo.Cargo"/> / <see cref="NativeVehicleInfo.CargoItems"/>：容量格全部 / 仅非空。</item>
/// <item><see cref="NativeVehicleInfo.Ammo"/>：13 组炮弹（弹种 + 数量）。</item>
/// </list>
///
/// <para>
/// 可见车辆列表来自战车菜单状态：<c>Menu(0x021A47F0)+0x98</c> 是行→车辆编号表，
/// <c>Menu+0xC8</c> 是行类型表（type==2 表示这一行是战车）。这两个地址由项目现有的
/// <c>TankMenuSwitch</c>（战车菜单 Y 切换功能）实际使用并验证过。
/// </para>
/// </summary>
internal static class NativeVehicleService
{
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
    private const uint CargoOffset = 0xC8u;          // 载货数组相对车辆记录的偏移
    private const uint CargoStride = 0x14u;
    private const int MaxCargoSlots = 18;            // FUN_0203CD8C: cmp r4,#0x12 / blt
    private const uint AmmoBase = 0x021A1DBCu;       // = 0x021A1B8C + 0x430
    private const int AmmoEntries = 13;
    private const int NameGlyphCount = 8;

    /// <summary>
    /// 从当前运行中的游戏主存读取当前玩家可见的战车列表。
    /// </summary>
    /// <returns>
    /// 可见战车列表（按菜单行号升序）。每辆 <see cref="NativeVehicleInfo"/> 含
    /// Row、Id、Name、NameGlyphs、Capacity、UsedCapacity、Loadout、EquipmentSlots、Cargo、CargoItems、Ammo。
    /// </returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> FromLiveRam() => Parse(NativeGameMemory.ReadLiveRam());

    /// <summary>
    /// 直接从一个 .mm3state 即时存档读取可见战车（无需启动游戏）。
    /// </summary>
    /// <param name="path">.mm3state 文件路径。</param>
    /// <returns>与 <see cref="FromLiveRam"/> 相同结构的可见战车列表。</returns>
    /// <exception cref="InvalidDataException">文件不是有效的即时存档，或缺少 mainMemory 块。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> FromStateFile(string path) =>
        Parse(NativeGameMemory.ReadStateFile(path));

    /// <summary>
    /// 获取当前玩家可见的战车列表（<see cref="FromLiveRam"/> 的语义化别名）。
    /// <para>返回每辆车的：ID、车名、容量、已用容量格数、9 个装备槽、容量道具、炮弹。</para>
    /// </summary>
    /// <returns>可见战车列表；没有可见战车时返回空列表。</returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> GetVehicleList() => FromLiveRam();

    /// <summary>
    /// 按车辆 ID 获取当前可见的一辆车。
    /// </summary>
    /// <param name="vehicleId">车辆内部 ID（0..11，例如 slot1 中的 4 / 10 / 5）。</param>
    /// <returns>找到时返回 <see cref="NativeVehicleInfo"/>；该车当前不可见或 ID 不存在时返回 null。</returns>
    internal static NativeVehicleInfo? GetVehicle(int vehicleId) =>
        FromLiveRam().FirstOrDefault(vehicle => vehicle.Id == vehicleId);

    /// <summary>
    /// 获取指定可见战车当前的整套装备。
    /// </summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <returns>
    /// <see cref="VehicleLoadout"/>（Chassis / ControlDevice / Engine1 / Engine2 / Equipment1..5，
    /// 另有 All 与 Equipped）；车辆不可见时返回 null。
    /// </returns>
    internal static VehicleLoadout? GetVehicleEquipment(int vehicleId) =>
        GetVehicle(vehicleId)?.Loadout;

    /// <summary>
    /// 获取指定可见战车的容量（载货槽）道具列表。
    /// </summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <returns>
    /// 容量槽列表，长度等于该车 Capacity（最多 18），含空槽（ItemId=0）；
    /// 每项带 Slot、ItemId、Address、Raw、IsEmpty。车辆不可见时返回空列表。
    /// </returns>
    internal static IReadOnlyList<NativeVehicleCargoSlot> GetVehicleCargo(int vehicleId) =>
        GetVehicle(vehicleId)?.Cargo ?? [];

    /// <summary>把 4MB 主存解析成可见战车列表（车辆记录 + 装备槽 + 容量 + 炮弹）。</summary>
    private static IReadOnlyList<NativeVehicleInfo> Parse(byte[] ram)
    {
        var result = new List<NativeVehicleInfo>();
        for (int row = 0; row < Rows; row++)
        {
            uint type = NativeGameMemory.ReadU32(ram, Types + (uint)row * 4);
            if (type != 2) continue; // 只有 type==2 的行是战车

            uint id = NativeGameMemory.ReadU32(ram, Vehicles + (uint)row * 4);
            if (id >= 20) continue; // 与 TankMenuSwitch 相同的合法范围校验

            uint record = VehicleRecordBase + id * VehicleRecordStride;
            var glyphs = new ushort[NameGlyphCount];
            for (int i = 0; i < glyphs.Length; i++)
                glyphs[i] = NativeGameMemory.ReadU16(ram, record + (uint)i * 2);

            var equipment = new List<NativeVehicleEquipment>(EquipmentSlotCount);
            for (int slot = 0; slot < EquipmentSlotCount; slot++)
            {
                uint address = EquipmentBase + id * VehicleRecordStride + (uint)slot * EquipmentStride;
                equipment.Add(new NativeVehicleEquipment(
                    Slot: slot,
                    ItemId: NativeGameMemory.ReadU16(ram, address),
                    Status: NativeGameMemory.ReadU8(ram, address + StatusOffset),
                    Label: SlotLabel(slot),
                    Address: address,
                    Raw: NativeGameMemory.ReadBytes(ram, address, (int)EquipmentStride)));
            }

            int capacity = NativeGameMemory.ReadU8(ram, record + CapacityOffset);
            int cargoSlots = Math.Clamp(capacity, 0, MaxCargoSlots);
            var cargo = new List<NativeVehicleCargoSlot>(cargoSlots);
            for (int slot = 0; slot < cargoSlots; slot++)
            {
                uint address = record + CargoOffset + (uint)slot * CargoStride;
                cargo.Add(new NativeVehicleCargoSlot(
                    Slot: slot,
                    ItemId: NativeGameMemory.ReadU16(ram, address),
                    Address: address,
                    Raw: NativeGameMemory.ReadBytes(ram, address, (int)CargoStride)));
            }

            var ammo = new List<NativeVehicleAmmo>();
            uint ammoBase = AmmoBase + id * VehicleRecordStride;
            for (int i = 0; i < AmmoEntries; i++)
            {
                int shellId = NativeGameMemory.ReadU8(ram, ammoBase + (uint)i * 2);
                int quantity = NativeGameMemory.ReadU8(ram, ammoBase + (uint)i * 2 + 1);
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

    /// <summary>把槽号 0..8 转成中文标签（底盘 / C装置 / 引擎1 / 引擎2 / 装备1..5）。</summary>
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
}
