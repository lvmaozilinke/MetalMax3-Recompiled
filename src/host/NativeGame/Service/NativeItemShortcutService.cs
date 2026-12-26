using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Service;

/// <summary>读取和修改原版道具快捷栏的登记记录。</summary>
internal static class NativeItemShortcutService
{
    private const uint ShortcutBase = 0x0219F816;
    private const uint ShortcutVehicleSources = 0x0219F804;
    internal const int SlotCount = 6;

    /// <summary>按槽号返回六个物品 ID，0 表示未登记。</summary>
    internal static IReadOnlyList<int> GetRegisteredItemIds() =>
        ReadRegisteredItemIds(NativeGameMemory.ReadLiveRam());

    /// <summary>在 ARM9 菜单回调内提交背包恢复格的快捷登记。槽索引从 0 开始。</summary>
    internal static bool TryRegisterRecoveryItem(int shortcutSlot, int recoverySlot) =>
        TryRegisterRecoveryItem(NativeGameMemory.ReadLiveRam(), shortcutSlot, recoverySlot);

    /// <summary>在 ARM9 菜单回调内提交可用战车道具的快捷登记。槽索引从 0 开始。</summary>
    internal static bool TryRegisterVehicleCargoItem(int shortcutSlot, int vehicleId, int cargoSlot) =>
        TryRegisterVehicleCargoItem(NativeGameMemory.ReadLiveRam(), shortcutSlot, vehicleId, cargoSlot);

    internal static bool TryRegisterRecoveryItem(byte[] ram, int shortcutSlot, int recoverySlot)
    {
        int itemId = NativeInventoryService.ReadRecoveryItemId(ram, recoverySlot);
        return NativeItemCatalog.Get(itemId) is { Category: >= 1 and <= 9 } &&
            TryWriteRegistration(ram, shortcutSlot, itemId);
    }

    internal static bool TryRegisterVehicleCargoItem(byte[] ram, int shortcutSlot, int vehicleId, int cargoSlot)
    {
        // FUN_0207CDCC 根据登记的 ID 搜索这四个车辆来源来构建快捷菜单。
        if ((uint)vehicleId >= 20 || cargoSlot < 0 || (uint)shortcutSlot >= SlotCount ||
            !Enumerable.Range(0, 4).Any(slot =>
                NativeGameMemory.ReadU8(ram, ShortcutVehicleSources + (uint)slot) == vehicleId))
            return false;

        var cargo = NativeVehicleService.FieldVehicles(ram).FirstOrDefault(vehicle => vehicle.Id == vehicleId)?.Cargo;
        if (cargo is null || cargoSlot >= cargo.Count)
            return false;
        int itemId = cargo[cargoSlot].ItemId;
        return NativeItemCatalog.Get(itemId) is { Category: >= 20 and <= 23 } &&
            TryWriteRegistration(ram, shortcutSlot, itemId);
    }

    private static bool TryWriteRegistration(byte[] ram, int slot, int itemId)
    {
        if ((uint)slot >= SlotCount || itemId <= 0 || itemId > ushort.MaxValue)
            return false;
        NativeGameMemory.WriteU16(ram, ShortcutBase + (uint)slot * sizeof(ushort), (ushort)itemId);
        return true;
    }

    internal static IReadOnlyList<int> ReadRegisteredItemIds(byte[] ram)
    {
        // 02076D7E 初始化六个 u16。02081A48 读取当前选中的快捷格。
        var ids = new int[SlotCount];
        for (int slot = 0; slot < ids.Length; slot++)
            ids[slot] = NativeGameMemory.ReadU16(ram, ShortcutBase + (uint)slot * sizeof(ushort));
        return ids;
    }
}
