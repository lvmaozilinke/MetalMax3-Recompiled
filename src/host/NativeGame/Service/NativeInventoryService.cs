using System.Buffers.Binary;
using MetalMax3.NativeGame.Entity;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 背包数据访问服务：从主存或即时存档读取游戏原生的恢复/战斗/特殊/装备四类道具。
/// <para>
/// 数据来源是游戏自己的持久数组，金手指表与反编译代码交叉验证过地址，
/// 与「光标停在分类上才生成」的二屏列表是同一份数据，不必去抓屏幕像素。
/// </para>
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
    internal static InventorySnapshot FromLiveRam() => Parse(NativeGameMemory.ReadLiveRam());

    /// <summary>直接从一个 .mm3state 快照读取背包（无需启动游戏）。</summary>
    internal static InventorySnapshot FromStateFile(string path) => Parse(NativeGameMemory.ReadStateFile(path));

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
