using System.Buffers.Binary;
using MetalMax3.NativeGame.Entity.Item;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 背包数据访问服务：读取游戏原生的恢复/战斗/特殊/装备四类道具。
/// 接口说明、调用示例与返回字段见同目录 <c>README.Item.md</c>。
/// </summary>
internal static class NativeInventoryService
{
    // 分类数组地址：来自 Cheats.cs 全物品/全装备金手指，已用 slot1 快照验证。
    private const uint RecoveryBase = 0x0219F918u;
    private const int RecoveryCount = 18;   // 18 个 u32 = 36 个 u16 槽
    private const uint RecoveryTail = 0x0219F9B8u; // 额外的 1 个 u16 槽
    private const uint BattleBase = 0x0219F960u;
    private const int BattleCount = 22;     // 22 个 u32 = 44 个 u16 槽

    private const uint SpecialBase = 0x0219FC78u;
    private const int SpecialCount = 178;   // 5 个单独 u32 + 177 个连续 u32
    private const uint EquipmentBaseA = 0x0219FF6Cu;
    private const int EquipmentCountA = 185;
    private const uint EquipmentBaseB = 0x021A0250u;
    private const int EquipmentCountB = 112;

    /// <summary>从当前运行中的游戏主存读取背包。</summary>
    /// <returns>四类道具的完整槽位快照（空槽 ItemId=0）。</returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static InventorySnapshot FromLiveRam() => Parse(NativeGameMemory.ReadLiveRam());

    /// <summary>直接从一个 .mm3state 即时存档读取背包（无需启动游戏）。</summary>
    /// <param name="path">.mm3state 文件路径。</param>
    /// <returns>与 <see cref="FromLiveRam"/> 相同结构的快照。</returns>
    /// <exception cref="InvalidDataException">文件不是有效的即时存档，或缺少 mainMemory 块。</exception>
    internal static InventorySnapshot FromStateFile(string path) => Parse(NativeGameMemory.ReadStateFile(path));

    /// <summary>读取指定恢复道具格中的物品编号，没有库存时返回 0。</summary>
    internal static int ReadRecoveryItemId(byte[] ram, int slot)
    {
        if ((uint)slot > RecoveryCount * 2)
            return 0;
        uint address = slot == RecoveryCount * 2 ? RecoveryTail : RecoveryBase + (uint)slot * 2;
        ushort packed = NativeGameMemory.ReadU16(ram, address);
        return (packed >> 8) > 0 ? packed & 0xFF : 0;
    }

    /// <summary>把 4MB 主存解析成四类道具数组。</summary>
    private static InventorySnapshot Parse(byte[] ram)
    {
        var recovery = new List<NativeItem>();
        var battle = new List<NativeItem>();
        var special = new List<NativeItem>();
        var equipment = new List<NativeItem>();

        // 恢复/战斗道具：u16 = (数量 << 8) | 编号，连续槽位。
        // 18 个 u32 覆盖 36 个 u16，末尾还有一个独立 u16。
        ReadPackedBytes(ram, RecoveryBase, RecoveryCount * 2, ItemCategory.Recovery, recovery);
        ReadPackedBytes(ram, RecoveryTail, 1, ItemCategory.Recovery, recovery, startSlot: RecoveryCount * 2);
        ReadPackedBytes(ram, BattleBase, BattleCount * 2, ItemCategory.Battle, battle);

        // 特殊/任务道具：0x0219FC78..8B 是 5 个 u32，之后 C0000000 000000B0 连续 177 个 u32。
        // 每个 u32 = (数量 << 16) | 编号。
        ReadWordSlots(ram, SpecialBase, SpecialCount, ItemCategory.Special, special);

        // 装备：两段连续 u32，格式同上。
        ReadWordSlots(ram, EquipmentBaseA, EquipmentCountA, ItemCategory.Equipment, equipment);
        ReadWordSlots(ram, EquipmentBaseB, EquipmentCountB, ItemCategory.Equipment, equipment,
            startSlot: EquipmentCountA);

        return new InventorySnapshot(recovery, battle, special, equipment);
    }

    /// <summary>把某个背包槽位的数量写入运行中主存（数量 &gt; 0 时 ID 保持不变；数量 0 表示清空该槽）。</summary>
    /// <param name="category">0=恢复 1=战斗 2=特殊 3=装备（与 UI 的 item_category 一致）。</param>
    /// <param name="slot">槽位下标（从 0 起，与 UI 的 item_slot 一致）。</param>
    /// <param name="quantity">新数量（0..255）；0 = 清空槽位（连物品编号一起清零）。</param>
    /// <returns>写入成功返回主存地址；参数非法返回 null。</returns>
    internal static uint? SetQuantity(int category, int slot, int quantity)
    {
        if (slot < 0 || quantity < 0 || quantity > 255) return null;
        byte[] ram = NativeGameMemory.ReadLiveRam();
        uint address;
        bool wordSlot;
        switch (category)
        {
            case 0: // 恢复：前 36 个 u16 + 末尾 1 个独立 u16
                if (slot < RecoveryCount * 2)
                {
                    address = RecoveryBase + (uint)slot * 2;
                    wordSlot = false;
                }
                else if (slot == RecoveryCount * 2)
                {
                    address = RecoveryTail;
                    wordSlot = false;
                }
                else return null;
                break;
            case 1: // 战斗：44 个 u16
                if (slot >= BattleCount * 2) return null;
                address = BattleBase + (uint)slot * 2;
                wordSlot = false;
                break;
            case 2: // 特殊：178 个 u32
                if (slot >= SpecialCount) return null;
                address = SpecialBase + (uint)slot * 4;
                wordSlot = true;
                break;
            case 3: // 装备：两段连续 u32
                if (slot < EquipmentCountA) address = EquipmentBaseA + (uint)slot * 4;
                else if (slot < EquipmentCountA + EquipmentCountB)
                    address = EquipmentBaseB + (uint)(slot - EquipmentCountA) * 4;
                else return null;
                wordSlot = true;
                break;
            default: return null;
        }

        // 数量为 0 视为清空该槽：编号一并置 0（否则会残留一个「数量 0 但物品还在」的幽灵条目）。
        if (wordSlot)
        {
            uint packed = NativeGameMemory.ReadU32(ram, address);
            uint id = quantity == 0 ? 0u : packed & 0xFFFFu;
            NativeGameMemory.WriteU32(ram, address, ((uint)quantity << 16) | id);
        }
        else
        {
            ushort packed = NativeGameMemory.ReadU16(ram, address);
            int id = quantity == 0 ? 0 : packed & 0xFF;
            NativeGameMemory.WriteU16(ram, address, (ushort)((quantity << 8) | id));
        }
        return address;
    }

    /// <summary>读取 u16 打包槽：<c>u16 = (数量 &lt;&lt; 8) | 编号</c>（恢复/战斗道具）。</summary>
    private static void ReadPackedBytes(byte[] ram, uint address, int slots, ItemCategory category,
        List<NativeItem> output, int startSlot = 0)
    {
        int offset = (int)(address - NativeGameMemory.MainMemoryBase);
        for (int i = 0; i < slots; i++)
        {
            ushort packed = BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(offset + i * 2, 2));
            int quantity = packed >> 8;
            int id = packed & 0xFF;
            output.Add(new NativeItem(id, quantity, category, startSlot + i));
        }
    }

    /// <summary>读取 u32 打包槽：<c>u32 = (数量 &lt;&lt; 16) | 编号</c>（特殊/装备）。</summary>
    private static void ReadWordSlots(byte[] ram, uint address, int slots, ItemCategory category,
        List<NativeItem> output, int startSlot = 0)
    {
        int offset = (int)(address - NativeGameMemory.MainMemoryBase);
        for (int i = 0; i < slots; i++)
        {
            uint packed = BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(offset + i * 4, 4));
            int quantity = (int)(packed >> 16);
            int id = (int)(packed & 0xFFFF);
            output.Add(new NativeItem(id, quantity, category, startSlot + i));
        }
    }
}
