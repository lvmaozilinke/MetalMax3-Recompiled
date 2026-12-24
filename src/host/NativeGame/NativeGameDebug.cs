using System.Text;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Entity.Vehicle;
using MetalMax3.NativeGame.Service;
using NTRModern;

namespace MetalMax3.NativeGame;

/// <summary>
/// 背包 / 战车读取结果的调试辅助：把 Service 返回的快照格式化成可读文本，
/// 支持离线读取 .mm3state 与读取运行中主存两种方式。
/// </summary>
internal static class NativeGameDebug
{
    /// <summary>从 .mm3state 文件读取并格式化（不启动游戏）。</summary>
    /// <exception cref="InvalidDataException">文件不是有效的即时存档，或缺少 mainMemory 块。</exception>
    internal static string DumpStateFile(string path) =>
        Format(NativeInventoryService.FromStateFile(path), NativeVehicleService.FromStateFile(path));

    /// <summary>从当前运行中的游戏主存读取并格式化。</summary>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static string DumpLiveRam() =>
        Format(NativeInventoryService.FromLiveRam(), NativeVehicleService.FromLiveRam());

    /// <summary>
    /// 把当前运行中主存的快照写入日志（主存尚未就绪时静默跳过，不抛异常）。
    /// </summary>
    /// <param name="category">日志分类名。</param>
    /// <returns>成功写入返回 true；主存未就绪或读取失败返回 false。</returns>
    internal static bool TryLogLiveRam(string category = "NativeGame")
    {
        if (WanHooks.MainRam is null) return false;
        try
        {
            string dump = DumpLiveRam();
            foreach (string rawLine in dump.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length > 0) GameLogger.Info(category, line);
            }
            return true;
        }
        catch (Exception ex)
        {
            GameLogger.Warn(category, "读取原生数据失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 读取 FUN_020750A0 的 10 个名字缓存槽（0x0219F094 + i*0x1C），用于确认游戏当前加载的名字。
    /// </summary>
    internal static string DumpNameCache()
    {
        byte[] ram = NativeGameMemory.ReadLiveRam();
        var sb = new StringBuilder();
        for (int i = 0; i < 10; i++)
        {
            uint address = 0x0219F094u + (uint)i * 0x1Cu;
            int id = NativeGameMemory.ReadU16(ram, address);
            int used = NativeGameMemory.ReadU16(ram, address + 2);
            var glyphs = new ushort[12];
            for (int g = 0; g < glyphs.Length; g++)
                glyphs[g] = NativeGameMemory.ReadU16(ram, address + 4 + (uint)g * 2);
            sb.AppendLine($"槽{i} key=0x{id:X4} 引用={used} 字形=[{string.Join(",", glyphs.Select(x => $"0x{x:X4}"))}] " +
                          $"文本={NativeGlyphMap.Decode(glyphs)}");
        }
        return sb.ToString();
    }

    /// <summary>把一次背包 + 战车快照格式化为多行文本。</summary>
    internal static string Format(InventorySnapshot inventory, IReadOnlyList<NativeVehicleInfo> vehicles)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 背包 ===");
        AppendItems(sb, "恢复道具", inventory.Recovery);
        AppendItems(sb, "战斗道具", inventory.Battle);
        AppendItems(sb, "特殊/任务道具", inventory.Special);
        AppendItems(sb, "装备", inventory.Equipment);

        sb.AppendLine();
        sb.AppendLine($"=== 玩家可见战车（{vehicles.Count} 辆） ===");
        foreach (NativeVehicleInfo vehicle in vehicles)
        {
            sb.AppendLine($"行{vehicle.Row} ID={vehicle.Id} {vehicle.Name} 容量={vehicle.Capacity} 已用={vehicle.UsedCapacity}");
            foreach (NativeVehicleEquipment slot in vehicle.Loadout.All)
            {
                sb.AppendLine($"  装备 槽{slot.Slot} {slot.Label,-4} ID={slot.ItemId,4} 状态={slot.Status,3}" +
                              (slot.IsEmpty ? " (空)" : $" {slot.Name}"));
                // 诊断：装备槽 0x14 字节原始字段（用于对照游戏内属性：等级/弹药/耐久等）。
                if (!slot.IsEmpty)
                {
                    var words = new List<string>();
                    for (int off = 0; off + 2 <= slot.Raw.Count; off += 2)
                        words.Add($"+{off:X}:{slot.Raw[off] | (slot.Raw[off + 1] << 8):X4}");
                    sb.AppendLine("      原始字段 " + string.Join(" ", words));
                }
            }
            for (int i = 0; i < vehicle.Cargo.Count; i++)
            {
                NativeVehicleCargoSlot cargo = vehicle.Cargo[i];
                sb.AppendLine($"  容量 {i,2} {(cargo.IsEmpty ? "空" : $"ID={cargo.ItemId} {cargo.Name} {cargo.Info.WeightHundredths / 100.0f:0.00}t")}");
            }
            if (vehicle.Ammo.Count > 0)
            {
                sb.AppendLine("  炮弹 " + string.Join(", ", vehicle.Ammo.Select(a => $"弹种{a.ShellId}x{a.Quantity}")));
            }
        }
        return sb.ToString();
    }

    /// <summary>输出某一类道具的非空条目。</summary>
    private static void AppendItems(StringBuilder sb, string title, IReadOnlyList<NativeItem> items)
    {
        int filled = items.Count(item => item.ItemId != 0);
        sb.AppendLine($"--- {title}: {filled} 件 / {items.Count} 格 ---");
        foreach (NativeItem item in items)
        {
            if (item.ItemId == 0) continue;
            sb.AppendLine($"  槽{item.Slot,3} ID={item.ItemId,4} x{item.Quantity,-3} {item.Name}");
        }
    }
}
