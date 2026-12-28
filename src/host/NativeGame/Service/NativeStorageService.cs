using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 仓库（寄存处）数据访问与「战车 → 仓库」寄存规则，对应原版仓库管理员对话
/// <c>FUN_0204C3C8</c> 的「存东西 → 战车用道具 → 要寄存吗」分支（<c>0x0204C50C..0x0204C626</c>）：
/// <list type="bullet">
/// <item>仓库数组指针 <c>*(0x021324D0 + 0x20)</c>，容量 <c>*(0x021324D0 + 0x34)</c>（对话开始时写入 99）；</item>
/// <item>每格 0x14 字节，布局与背包/战车货舱物品记录相同（+0 u16 物品ID、+2 类别、+5 数量、+0xC 基础价、+0xE 现价、+0x12 重量），物品ID 为 0 表示空格；</item>
/// <item>可寄存判定复刻原版 <c>FUN_0203D2B4</c>：物品定义 <c>[+4]</c>（价格）等于 1 的不可寄存、
/// 类别 11（底盘）与 17/18/19（固定装备）不可寄存；</item>
/// <item>寄存写操作复刻原版 <c>0x0204C5C0..0x0204C614</c>：把战车槽位 0x14 字节整条记录拷到仓库第一个空格
/// （<c>FUN_0203DC00</c> 不合并堆叠），然后把战车槽位的物品ID 清零（<c>strh 0</c>）。</item>
/// </list>
/// </summary>
internal static class NativeStorageService
{
    /// <summary>仓库对话/菜单上下文（0x021324D0）：+0x20 仓库数组指针，+0x34 仓库容量。</summary>
    internal const uint StorageStateAddress = 0x021324D0u;
    internal const uint StoragePointerOffset = 0x20u;
    internal const uint StorageCapacityOffset = 0x34u;
    internal const uint StorageSlotStride = 0x14u;
    internal const int StorageSlotBytes = 0x14;

    private const uint VehicleBase = 0x021A1B8Cu;
    private const int VehicleStride = 0x256;
    private const int VehicleEquipSlots = 9;
    private const int VehicleCargoMax = 18;
    private const uint VehicleCapacityOffset = 0x20u;
    private const uint VehicleEquipOffset = 0x14u;
    private const uint VehicleCargoOffset = 0xC8u;
    private const uint RamStart = 0x02000000u;
    private const uint RamEnd = 0x02400000u;

    /// <summary>仓库数组布局（基址与容量）。</summary>
    internal sealed record StorageLayout(uint BaseAddress, int Capacity);

    /// <summary>批量寄存结果：本次占用格数、存入件数（按堆叠数量累计）、寄存后剩余空格、物品名列表。</summary>
    internal sealed record DepositResult(int DepositedSlots, int DepositedUnits, int RemainingFreeSlots, IReadOnlyList<string> Names);

    /// <summary>读取当前仓库数组指针与容量；尚未初始化时返回 null。</summary>
    internal static StorageLayout? ReadLayout(byte[] ram)
    {
        uint pointer = NativeGameMemory.ReadU32(ram, StorageStateAddress + StoragePointerOffset);
        uint rawCapacity = NativeGameMemory.ReadU32(ram, StorageStateAddress + StorageCapacityOffset);
        if (pointer < RamStart || pointer >= RamEnd) return null;
        if (rawCapacity == 0 || rawCapacity > 0x400) return null;
        int capacity = (int)rawCapacity;
        if (pointer + (uint)(capacity * StorageSlotBytes) > RamEnd) return null;
        return new StorageLayout(pointer, capacity);
    }

    /// <summary>仓库已占用格数（物品ID 非 0 的格数，对应原版 <c>FUN_0203DBD8</c>）。</summary>
    internal static int CountOccupied(byte[] ram, StorageLayout layout)
    {
        int count = 0;
        for (int i = 0; i < layout.Capacity; i++)
        {
            if (NativeGameMemory.ReadU16(ram, layout.BaseAddress + (uint)i * StorageSlotStride) != 0) count++;
        }
        return count;
    }

    /// <summary>仓库剩余空格数。</summary>
    internal static int CountFreeSlots(byte[] ram)
    {
        StorageLayout? layout = ReadLayout(ram);
        return layout is null ? 0 : Math.Max(0, layout.Capacity - CountOccupied(ram, layout));
    }

    /// <summary>仓库第一个空格下标，没有空格返回 -1（对应原版 <c>FUN_0203DB64</c>）。</summary>
    internal static int FindFirstEmptySlot(byte[] ram, StorageLayout layout)
    {
        for (int i = 0; i < layout.Capacity; i++)
        {
            if (NativeGameMemory.ReadU16(ram, layout.BaseAddress + (uint)i * StorageSlotStride) == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// 判断物品能否寄存到仓库（复刻原版 <c>FUN_0203D2B4</c>）。
    /// 不可寄存：物品定义 <c>+4</c>（u32，价格）等于 1 的（鸟粪等粘车污物/特殊道具）、
    /// 类别 11（底盘）、类别 17/18/19（固定装备）。
    /// </summary>
    internal static bool IsDepositable(int itemId, out string? reason)
    {
        reason = null;
        NativeItemCatalogEntry? item = NativeItemCatalog.Get(itemId);
        if (item is null) { reason = "未知物品"; return false; }
        if (item.Price == 1) { reason = "无法寄存"; return false; }
        if (item.Category == 11) { reason = "底盘"; return false; }
        if (item.Category is 17 or 18 or 19) { reason = "固定装备"; return false; }
        return true;
    }

    /// <summary>
    /// 按车辆索引构建寄存列表的 27 行（18 货舱 + 9 装备），布局与原版战车物品选择器一致：
    /// <c>SelectionCode</c> 低字节为槽位、高字节 0=装备 / 1=货舱。
    /// 行复用 <see cref="NativeShopService.SaleRow"/>：<c>Sellable</c> 表示「可寄存」，
    /// <c>BlockReason</c> 为不可寄存原因（空栏位/未开启/底盘/固定装备/无法寄存）。
    /// </summary>
    internal static IReadOnlyList<NativeShopService.SaleRow> BuildVehicleDepositRows(byte[] ram, int vehicleId)
    {
        var rows = new List<NativeShopService.SaleRow>(VehicleCargoMax + VehicleEquipSlots);
        if (vehicleId is < 0 or >= 12) return rows;
        uint baseAddr = VehicleBase + (uint)vehicleId * VehicleStride;
        int cargoCapacity = Math.Clamp(NativeGameMemory.ReadU8(ram, baseAddr + VehicleCapacityOffset), 0, VehicleCargoMax);
        for (int slot = 0; slot < VehicleCargoMax; slot++)
        {
            if (slot >= cargoCapacity)
            {
                rows.Add(new NativeShopService.SaleRow(NativeShopService.SaleSourceKind.Vehicle, vehicleId, slot,
                    0x100 | slot, 0, "", 0, 0, 0, 0, false, NativeShopService.LockedSlotReason));
                continue;
            }
            AddVehicleRow(rows, ram, baseAddr + VehicleCargoOffset + (uint)slot * StorageSlotStride, vehicleId, 0x100 | slot, slot);
        }
        for (int slot = 0; slot < VehicleEquipSlots; slot++)
            AddVehicleRow(rows, ram, baseAddr + VehicleEquipOffset + (uint)slot * StorageSlotStride, vehicleId, slot, slot);
        return rows;
    }

    private static void AddVehicleRow(List<NativeShopService.SaleRow> rows, byte[] ram, uint addr,
        int vehicleId, int selectionCode, int slot)
    {
        int itemId = NativeGameMemory.ReadU16(ram, addr);
        if (itemId == 0)
        {
            rows.Add(new NativeShopService.SaleRow(NativeShopService.SaleSourceKind.Vehicle, vehicleId, slot,
                selectionCode, 0, "", 0, 0, 0, 0, false, NativeShopService.EmptySlotReason));
            return;
        }
        NativeItemCatalogEntry? entry = NativeItemCatalog.Get(itemId);
        // 货舱格 +5 为堆叠数量；装备槽 +5 是「已装备」标记，固定按 1 件计。
        int quantity = (selectionCode & 0x100) != 0 ? Math.Max(1, NativeGameMemory.ReadU8(ram, addr + 5)) : 1;
        bool depositable = IsDepositable(itemId, out string? reason);
        rows.Add(new NativeShopService.SaleRow(
            NativeShopService.SaleSourceKind.Vehicle,
            vehicleId,
            slot,
            selectionCode,
            itemId,
            entry?.Name ?? NativeItemInfoService.Get(itemId).Name,
            quantity,
            0, 0, 0,
            depositable,
            depositable ? null : reason,
            NativeGameMemory.ReadU16(ram, addr + 0x12)));
    }

    /// <summary>寄存的物品是否为战车装备槽里的引擎(12)/C装置(13)：原版寄存前会额外确认（拆下后战车不能行驶）。</summary>
    internal static bool IsDriveEquipment(NativeShopService.SaleRow row)
    {
        if (row.ItemId == 0 || (row.SelectionCode & 0x100) != 0) return false;
        int category = NativeItemCatalog.Get(row.ItemId)?.Category ?? -1;
        return category is 12 or 13;
    }

    /// <summary>
    /// 批量寄存：把选中行对应的战车槽位整条记录依次拷入仓库第一个空格，并清空战车槽位物品ID。
    /// 每行占用 1 个仓库格（与原版一致，不合并同 ID 堆叠）；仓库空格用尽时停止。
    /// </summary>
    internal static DepositResult DepositVehicleSlots(IReadOnlyList<NativeShopService.SaleRow> picked)
    {
        byte[] ram = NativeGameMemory.ReadLiveRam();
        StorageLayout? layout = ReadLayout(ram);
        if (layout is null) return new DepositResult(0, 0, 0, []);
        int depositedSlots = 0, depositedUnits = 0;
        var names = new List<string>();
        foreach (NativeShopService.SaleRow row in picked)
        {
            if (row.ItemId == 0 || !row.Sellable || row.SourceKind != NativeShopService.SaleSourceKind.Vehicle) continue;
            int empty = FindFirstEmptySlot(ram, layout);
            if (empty < 0) break;
            uint sourceAddress = NativeShopService.GetVehicleSaleRecordAddress(row);
            byte[] record = NativeGameMemory.ReadBytes(ram, sourceAddress, StorageSlotBytes);
            int quantity = Math.Max(1, row.Quantity);
            uint destinationAddress = layout.BaseAddress + (uint)empty * StorageSlotStride;
            NativeGameMemory.WriteBytes(ram, destinationAddress, record);
            // 原版寄存后只把战车槽位的物品ID 清零（strh 0,[slot]），其余字节保留。
            NativeGameMemory.WriteU16(ram, sourceAddress, 0);
            depositedSlots++;
            depositedUnits += quantity;
            names.Add(row.Name);
        }
        return new DepositResult(depositedSlots, depositedUnits,
            Math.Max(0, layout.Capacity - CountOccupied(ram, layout)), names);
    }
}
