using System.Runtime.InteropServices;
using System.Text;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Service;
using NTRModern;

namespace MetalMax3.NativeGame;

/// <summary>
/// 把背包 / 战车快照推送到原生 UI 的「调试 → 游戏数据」页。
/// 由宿主主循环每帧调用 <see cref="Update"/>，内部按 200ms 节流；
/// 只有快照内容变化时才递增 revision 并调用 <c>mm3_ui_set_native_game_data</c>。
/// </summary>
internal static unsafe class NativeGameUiData
{
    private const int PushIntervalMs = 200;
    private const int MaxItems = UiBridge.Mm3NativeGameData.MaxItems;
    private const int MaxVehicles = UiBridge.Mm3NativeGameData.MaxVehicles;
    private const int EquipSlots = UiBridge.Mm3NativeGameData.EquipSlots;
    private const int CargoSlots = UiBridge.Mm3NativeGameData.CargoSlots;
    private const int AmmoSlots = UiBridge.Mm3NativeGameData.AmmoSlots;
    private const int NameBytes = UiBridge.Mm3NativeGameData.NameBytes;

    private static UiBridge.Mm3NativeGameData s_last;
    private static bool s_hasLast;
    private static long s_lastPushMs;
    private static int s_revision;
    private static string? s_lastError;
    private static bool s_loggedFirstPush;
    private static bool s_forceRefresh;
    // 默认关闭自动刷新：只有点击「刷新数据」按钮（ForceRefresh）才读取主存并推送。
    // 这样编辑 ID / 数量时不会因为后台重绘把输入框销毁，也避免频繁读取干扰编辑。
    private static bool s_autoRefresh;

    /// <summary>请求下一次 Update 立即强制重读并推送（忽略节流与「数据未变化」判断），供刷新按钮使用。</summary>
    internal static void ForceRefresh() => s_forceRefresh = true;

    /// <summary>是否启用后台自动刷新（默认关闭，仅按钮触发）。</summary>
    internal static bool AutoRefresh
    {
        get => s_autoRefresh;
        set => s_autoRefresh = value;
    }

    /// <summary>每帧调用：节流读取当前主存并推送给 UI（数据未变化时不重复推送）。</summary>
    /// <param name="gameRunning">游戏是否正在运行；为 false 时推送「未运行」空快照。</param>
    internal static void Update(bool gameRunning)
    {
        bool force = s_forceRefresh;
        s_forceRefresh = false;
        // 关闭自动刷新时，除了首次推送（让界面有数据）外，只响应强制刷新。
        if (!force && !s_autoRefresh && s_hasLast) return;
        long now = Environment.TickCount64;
        if (!force && now - s_lastPushMs < PushIntervalMs) return;
        s_lastPushMs = now;

        UiBridge.Mm3NativeGameData data = default;
        if (gameRunning && WanHooks.MainRam is not null)
        {
            try
            {
                data.Running = 1;
                Fill(ref data);
                s_lastError = null;
            }
            catch (Exception ex)
            {
                // 启动 / 切换瞬间主存可能尚不可用：按未运行处理，下一轮再试。
                if (s_lastError != ex.Message)
                {
                    s_lastError = ex.Message;
                    GameLogger.Warn("NativeGame", "读取实时游戏数据失败: " + ex);
                }
                data = default;
            }
        }

        ReadOnlySpan<byte> newBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref data, 1));
        ReadOnlySpan<byte> oldBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref s_last, 1));
        if (!force && s_hasLast && newBytes.SequenceEqual(oldBytes)) return;

        data.Revision = ++s_revision;
        s_last = data;
        s_hasLast = true;
        UiBridge.mm3_ui_set_native_game_data(&data);
        if (!s_loggedFirstPush && (data.ItemCount > 0 || data.VehicleCount > 0))
        {
            s_loggedFirstPush = true;
            GameLogger.Info("NativeGame",
                $"实时游戏数据已推送: revision={data.Revision} items={data.ItemCount} vehicles={data.VehicleCount}");
        }
    }

    /// <summary>从当前主存读取背包与战车并写入扁平化的 UI 结构。</summary>
    private static void Fill(ref UiBridge.Mm3NativeGameData data)
    {
        InventorySnapshot bag = NativeInventoryService.FromLiveRam();
        IReadOnlyList<NativeVehicleInfo> vehicles = NativeVehicleService.FromLiveRam();

        fixed (byte* itemNames = data.ItemName)
        fixed (byte* equipNames = data.VehicleEquipName)
        fixed (byte* vehicleNames = data.VehicleName)
        fixed (byte* equipTags = data.VehicleEquipTags)
        fixed (byte* cargoNames = data.VehicleCargoName)
        {
            int count = 0;
            count = AddCategory(ref data, itemNames, bag.Recovery, 0, count);
            count = AddCategory(ref data, itemNames, bag.Battle, 1, count);
            count = AddCategory(ref data, itemNames, bag.Special, 2, count);
            count = AddCategory(ref data, itemNames, bag.Equipment, 3, count);
            data.ItemCount = count;

            int vehicleCount = Math.Min(vehicles.Count, MaxVehicles);
            data.VehicleCount = vehicleCount;
            for (int v = 0; v < vehicleCount; v++)
            {
                NativeVehicleInfo info = vehicles[v];
                data.VehicleRow[v] = info.Row;
                data.VehicleId[v] = info.Id;
                data.VehicleCapacity[v] = info.Capacity;
                data.VehicleUsedCapacity[v] = info.UsedCapacity;
                WriteFixedUtf8(vehicleNames + v * NameBytes, NameBytes, info.Name);

                int equipBase = v * EquipSlots;
                for (int s = 0; s < EquipSlots && s < info.EquipmentSlots.Count; s++)
                {
                    int itemId = info.EquipmentSlots[s].ItemId;
                    data.VehicleEquipItemId[equipBase + s] = (ushort)Math.Clamp(itemId, 0, ushort.MaxValue);
                    data.VehicleEquipStatus[equipBase + s] =
                        (ushort)Math.Clamp(info.EquipmentSlots[s].Status, 0, ushort.MaxValue);
                    // 装备槽 0x14 字节的 10 个 u16 原始字段，供对照游戏内属性。
                    IReadOnlyList<byte> raw = info.EquipmentSlots[s].Raw;
                    for (int w = 0; w < 10 && w * 2 + 1 < raw.Count; w++)
                        data.VehicleEquipRaw[(equipBase + s) * 10 + w] =
                            (ushort)(raw[w * 2] | (raw[w * 2 + 1] << 8));
                    for (int b = 0; b < 20 && b < raw.Count; b++)
                        data.VehicleEquipBytes[(equipBase + s) * 20 + b] = raw[b];
                    // ROM 静态目录基础属性，供 UI 对照「基础值 → 当前值（含星级/改造）」。
                    int eq = equipBase + s;
                    VehicleEquipmentEntry? baseEntry = VehicleEquipmentCatalog.Get(itemId);
                    if (baseEntry is not null)
                    {
                        data.VehicleEquipBaseAttack[eq] = (ushort)Math.Clamp(baseEntry.BaseAttack, 0, ushort.MaxValue);
                        data.VehicleEquipBaseDefense[eq] = (ushort)Math.Clamp(baseEntry.BaseDefense, 0, ushort.MaxValue);
                        data.VehicleEquipBaseAmmo[eq] = (ushort)Math.Clamp(baseEntry.BaseAmmo, 0, ushort.MaxValue);
                        data.VehicleEquipBaseWeight[eq] = (ushort)Math.Clamp(baseEntry.WeightHundredths, 0, ushort.MaxValue);
                        data.VehicleEquipRangeCode[eq] = (byte)Math.Clamp(baseEntry.RangeCode, 0, 255);
                        data.VehicleEquipAttributeCode[eq] = (byte)Math.Clamp(baseEntry.AttributeCode, 0, 255);
                        data.VehicleEquipKind[eq] = baseEntry.Kind switch
                        {
                            "weapon" => 1, "engine" => 2, "controlUnit" => 3, "chassis" => 4, _ => 0
                        };
                        // 类型/范围/属性/特性中文标签拼串
                        var tagParts = new List<string>();
                        if (!string.IsNullOrEmpty(baseEntry.CategoryLabel)) tagParts.Add(baseEntry.CategoryLabel);
                        if (!string.IsNullOrEmpty(baseEntry.RangeLabel)) tagParts.Add(baseEntry.RangeLabel);
                        if (!string.IsNullOrEmpty(baseEntry.AttributeLabel)) tagParts.Add(baseEntry.AttributeLabel);
                        if (!string.IsNullOrEmpty(baseEntry.TraitLabel)) tagParts.Add(baseEntry.TraitLabel);
                        WriteFixedUtf8(equipTags + eq * 96, 96, string.Join(" / ", tagParts));
                    }
                    // 状态等级（+0x06 u8 → 正常/损伤/破损）与卖价（原价 × 0.75）
                    data.VehicleEquipStatusLevel[eq] = (byte)VehicleEquipmentCatalog.StatusLevel(info.EquipmentSlots[s].Status);
                    NativeItemCatalogEntry? itemEntry = NativeItemCatalog.Get(itemId);
                    if (itemEntry is not null)
                        data.VehicleEquipSellPrice[eq] = (int)Math.Round(itemEntry.Price * VehicleEquipmentCatalog.SellPriceFactor);
                    WriteFixedUtf8(equipNames + eq * NameBytes, NameBytes,
                        itemEntry?.Name ?? "");
                }

                int cargoBase = v * CargoSlots;
                for (int c = 0; c < CargoSlots && c < info.Cargo.Count; c++)
                {
                    int cargoId = info.Cargo[c].ItemId;
                    data.VehicleCargo[cargoBase + c] = (ushort)Math.Clamp(cargoId, 0, ushort.MaxValue);
                    // 统一接口查询货舱道具：中文名 + 重量（0.01t）
                    NativeItemInfo cargoInfo = NativeItemInfoService.Get(cargoId);
                    data.VehicleCargoWeight[cargoBase + c] =
                        (ushort)Math.Clamp(cargoInfo.WeightHundredths, 0, ushort.MaxValue);
                    WriteFixedUtf8(cargoNames + (cargoBase + c) * NameBytes, NameBytes, cargoInfo.Name);
                }

                int ammoBase = v * AmmoSlots;
                for (int a = 0; a < AmmoSlots && a < info.Ammo.Count; a++)
                {
                    data.VehicleAmmoShell[ammoBase + a] = (byte)Math.Clamp(info.Ammo[a].ShellId, 0, byte.MaxValue);
                    data.VehicleAmmoQuantity[ammoBase + a] = (byte)Math.Clamp(info.Ammo[a].Quantity, 0, byte.MaxValue);
                }
            }
        }
    }

    /// <summary>追加一类背包道具的非空条目，返回新的条目总数。</summary>
    private static int AddCategory(ref UiBridge.Mm3NativeGameData data, byte* itemNames,
        IReadOnlyList<NativeItem> items, int category, int count)
    {
        int filled = 0;
        for (int i = 0; i < items.Count && count < MaxItems; i++)
        {
            NativeItem item = items[i];
            if (item.ItemId == 0) continue;
            data.ItemSlot[count] = (ushort)Math.Clamp(item.Slot, 0, ushort.MaxValue);
            data.ItemId[count] = (ushort)Math.Clamp(item.ItemId, 0, ushort.MaxValue);
            data.ItemQuantity[count] = (ushort)Math.Clamp(item.Quantity, 0, ushort.MaxValue);
            data.ItemCategory[count] = (ushort)category;
            WriteFixedUtf8(itemNames + count * NameBytes, NameBytes, NativeItemCatalog.GetName(item.ItemId));
            count++;
            filled++;
        }
        data.CategoryCount[category] = filled;
        data.CategorySlots[category] = items.Count;
        return count;
    }

    /// <summary>把 UTF-8 文本写入固定字节槽（NUL 结尾，截断时回退到字符边界）。</summary>
    private static void WriteFixedUtf8(byte* dest, int capacity, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
        int len = Math.Min(bytes.Length, capacity - 1);
        // 发生截断时回退到 UTF-8 字符边界；未截断时 len == bytes.Length，不需要检查 bytes[len]。
        while (len > 0 && len < bytes.Length && (bytes[len] & 0xC0) == 0x80) len--;
        for (int i = 0; i < len; i++) dest[i] = bytes[i];
        dest[len] = 0;
    }
}
