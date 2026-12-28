using MetalMax3.NativeGame.Entity.Vehicle;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 战车数据访问服务：读取玩家可见战车、每辆车的 9 个装备槽与容量道具。
/// 接口说明、调用示例与返回字段见同目录 <c>README.Vehicle.md</c>。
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
    private const uint AmmoBase = 0x021A1DBCu;       // = 0x021A1B8C + 0x230
    private const int AmmoEntries = 14;
    private const int NameGlyphCount = 8;

    /// <summary>把指定战车的装备槽或容量槽物品 ID 写入运行中主存。</summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <param name="kind">'E'=装备槽，'C'=容量道具槽。</param>
    /// <param name="slot">槽下标。</param>
    /// <param name="itemId">新物品 ID（0=清空）。</param>
    /// <returns>写入成功返回新的主存地址；参数非法返回 null。</returns>
    internal static uint? SetItemId(int vehicleId, char kind, int slot, int itemId)
    {
        if (vehicleId < 0 || vehicleId >= 20 || slot < 0 || itemId < 0 || itemId > ushort.MaxValue)
            return null;
        if (kind == 'E' && slot >= EquipmentSlotCount) return null;
        if (kind == 'C' && slot >= MaxCargoSlots) return null;

        byte[] ram = NativeGameMemory.ReadLiveRam();
        uint record = VehicleRecordBase + (uint)vehicleId * VehicleRecordStride;
        uint address = kind == 'E'
            ? EquipmentBase + (uint)vehicleId * VehicleRecordStride + (uint)slot * EquipmentStride
            : record + CargoOffset + (uint)slot * CargoStride;
        if (address + 2 > NativeGameMemory.MainMemoryBase + NativeGameMemory.MainMemorySize)
            return null;
        NativeGameMemory.WriteU16(ram, address, (ushort)itemId);
        return address;
    }

    /// <summary>把指定战车装备槽的某个 u16 字段写入运行中主存。</summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <param name="slot">装备槽下标 0..8。</param>
    /// <param name="wordIndex">u16 字偏移 0..9（对应字节偏移 +0/+2/.../+12）。</param>
    /// <param name="value">新值 0..65535。</param>
    /// <returns>写入成功返回主存地址；参数非法返回 null。</returns>
    internal static uint? SetRawField(int vehicleId, int slot, int wordIndex, int value)
    {
        if (vehicleId < 0 || vehicleId >= 20 || slot < 0 || slot >= EquipmentSlotCount ||
            wordIndex < 0 || wordIndex >= 10 || value < 0 || value > ushort.MaxValue)
            return null;
        byte[] ram = NativeGameMemory.ReadLiveRam();
        uint address = EquipmentBase + (uint)vehicleId * VehicleRecordStride
                       + (uint)slot * EquipmentStride + (uint)wordIndex * 2;
        NativeGameMemory.WriteU16(ram, address, (ushort)value);
        return address;
    }

    /// <summary>把指定战车装备槽的某个字节写入运行中主存。</summary>
    internal static uint? SetByte(int vehicleId, int slot, int byteOffset, int value)
    {
        if (vehicleId < 0 || vehicleId >= 20 || slot < 0 || slot >= EquipmentSlotCount ||
            byteOffset < 0 || byteOffset >= EquipmentStride || value < 0 || value > 255)
            return null;
        byte[] ram = NativeGameMemory.ReadLiveRam();
        uint address = EquipmentBase + (uint)vehicleId * VehicleRecordStride
                       + (uint)slot * EquipmentStride + (uint)byteOffset;
        NativeGameMemory.WriteU8(ram, address, (byte)value);
        return address;
    }

    /// <summary>从当前运行中的游戏主存读取可见战车列表。</summary>
    /// <returns>按菜单行号升序的可见战车列表。</returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> FromLiveRam() => Parse(NativeGameMemory.ReadLiveRam());

    /// <summary>直接从一个 .mm3state 即时存档读取可见战车（无需启动游戏）。</summary>
    /// <param name="path">.mm3state 文件路径。</param>
    /// <returns>与 <see cref="FromLiveRam"/> 相同结构的可见战车列表。</returns>
    /// <exception cref="InvalidDataException">文件不是有效的即时存档，或缺少 mainMemory 块。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> FromStateFile(string path) =>
        Parse(NativeGameMemory.ReadStateFile(path));

    /// <summary>获取当前玩家可见的战车列表（<see cref="FromLiveRam"/> 的语义化别名）。</summary>
    /// <returns>可见战车列表；没有时返回空列表。</returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static IReadOnlyList<NativeVehicleInfo> GetVehicleList() => FromLiveRam();

    /// <summary>按车辆 ID 获取当前可见的一辆车。</summary>
    /// <param name="vehicleId">车辆内部 ID（0..11）。</param>
    /// <returns>找到时返回车辆信息；不可见或不存在时返回 null。</returns>
    internal static NativeVehicleInfo? GetVehicle(int vehicleId) =>
        FromLiveRam().FirstOrDefault(vehicle => vehicle.Id == vehicleId);

    /// <summary>获取指定可见战车当前的整套装备。</summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <returns>9 槽装备；车辆不可见时返回 null。</returns>
    internal static VehicleLoadout? GetVehicleEquipment(int vehicleId) =>
        GetVehicle(vehicleId)?.Loadout;

    /// <summary>获取指定可见战车的容量（载货槽）道具列表。</summary>
    /// <param name="vehicleId">车辆内部 ID。</param>
    /// <returns>长度等于该车 Capacity 的容量槽列表（含空槽）；车辆不可见时返回空列表。</returns>
    internal static IReadOnlyList<NativeVehicleCargoSlot> GetVehicleCargo(int vehicleId) =>
        GetVehicle(vehicleId)?.Cargo ?? [];

    /// <summary>返回该车当前可用的货舱格数。不可见时返回 null。</summary>
    internal static int? GetVehicleCargoCapacity(int vehicleId) =>
        GetVehicle(vehicleId)?.Cargo.Count;

    /// <summary>
    /// 在 ARM9 菜单回调中调用，交换同一辆战车的两个货舱格。
    /// 槽索引从 0 开始。若目标为空则相当于移动。返回 false 时没有写入。
    /// </summary>
    /// <remarks>
    /// 原版 0x020821A8、0x020821C4、0x020821D6 用 FUN_02080A40
    /// 复制完整部件记录。这里按同一布局交换主存，调用方负责刷新列表。
    /// </remarks>
    internal static bool TrySwapVehicleCargoSlots(int vehicleId, int fromSlot, int toSlot) =>
        TrySwapVehicleCargoSlots(NativeGameMemory.ReadLiveRam(), vehicleId, fromSlot, toSlot);

    internal static bool TrySwapVehicleCargoSlots(byte[] ram, int vehicleId, int fromSlot, int toSlot) =>
        Swap(ram, vehicleId, fromSlot, toSlot, false);

    /// <summary>兼容旧入口。逐件入舱，并核对重量。</summary>
    internal static bool AddFieldItems(int vehicleId,int itemId,int count) =>
        NativeVehicleWorkshop.AddCargo(vehicleId,itemId,count).Ok;

    /// <summary>地图中菜单临时表可能为空，只允许当前乘坐或牵引的车辆。</summary>
    internal static bool SwapFieldCargo(int vehicleId, int fromSlot, int toSlot) =>
        Swap(NativeGameMemory.ReadLiveRam(),vehicleId,fromSlot,toSlot,true);

    private static bool Swap(byte[] ram, int vehicleId, int fromSlot, int toSlot, bool field)
    {
        if ((uint)vehicleId >= 20 || fromSlot < 0 || toSlot < 0 || fromSlot == toSlot)
            return false;

        if (field ? !Enumerable.Range(0,4).Any(i => NativeGameMemory.ReadU8(ram,0x0219F804u+(uint)i)==vehicleId)
                  : !Enumerable.Range(0, Rows).Any(row =>
            NativeGameMemory.ReadU32(ram, Types + (uint)row * 4) == 2 &&
            NativeGameMemory.ReadU32(ram, Vehicles + (uint)row * 4) == vehicleId))
            return false;

        uint record = VehicleRecordBase + (uint)vehicleId * VehicleRecordStride;
        int capacity = Math.Min(MaxCargoSlots, NativeGameMemory.ReadU8(ram, record + CapacityOffset));
        if (fromSlot >= capacity || toSlot >= capacity)
            return false;

        int cargo = (int)(record + CargoOffset - NativeGameMemory.MainMemoryBase);
        Span<byte> from = ram.AsSpan(cargo + fromSlot * (int)CargoStride, (int)CargoStride);
        Span<byte> to = ram.AsSpan(cargo + toSlot * (int)CargoStride, (int)CargoStride);
        if ((from[0] | from[1]) == 0)
            return false;

        Span<byte> previous = stackalloc byte[(int)CargoStride];
        from.CopyTo(previous);
        to.CopyTo(from);
        previous.CopyTo(to);
        return true;
    }

    /// <summary>把 4MB 主存解析成可见战车列表（车辆记录 + 装备槽 + 容量 + 炮弹）。</summary>
    internal static IReadOnlyList<NativeVehicleInfo> Parse(byte[] ram)
        => ParseVehicles(ram,false);

    /// <summary>从驾驶位和牵引位读取车辆，不依赖尚未打开的装备菜单，合并同车成员。</summary>
    internal static IReadOnlyList<NativeVehicleInfo> FieldVehicles(byte[] ram) => ParseVehicles(ram,true);

    private static IReadOnlyList<NativeVehicleInfo> ParseVehicles(byte[] ram,bool field)
    {
        var result = new List<NativeVehicleInfo>();
        for (int row = 0; row < (field ? 4 : Rows); row++)
        {
            if (!field && NativeGameMemory.ReadU32(ram, Types + (uint)row * 4) != 2) continue;
            uint id = field ? (uint)NativeGameMemory.ReadU8(ram,0x0219F804u+(uint)row)
                            : NativeGameMemory.ReadU32(ram, Vehicles + (uint)row * 4);
            if (id >= 20 || (field && result.Any(v=>v.Id==id))) continue;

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
