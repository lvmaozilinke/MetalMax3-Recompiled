using System.Buffers.Binary;
using System.Text.Json;
using NTRModern;

namespace MetalMax3.NativeGame;

/// <summary>背包的一个物品条目：物品 ID、数量、来源分类与槽位下标。</summary>
/// <param name="ItemId">游戏内部物品编号（0 表示空格）。</param>
/// <param name="Quantity">数量；装备/特殊道具通常为 1。</param>
/// <param name="Category">所属分类。</param>
/// <param name="Slot">在分类数组中的下标。</param>
internal sealed record NativeItem(int ItemId, int Quantity, ItemCategory Category, int Slot)
{
    /// <summary>字库码位序列（游戏用 2 字节自定义字形，不是 Unicode）。</summary>
    public ushort[] NameGlyphs { get; init; } = [];

    /// <summary>尽力还原的中文名；字库未覆盖的字以 「?」 占位。</summary>
    public string Name { get; init; } = "";
}

internal enum ItemCategory
{
    /// <summary>恢复道具（0x0219F918，18 格，u16 = 数量&lt;&lt;8 | 编号）。</summary>
    Recovery,

    /// <summary>战斗道具（0x0219F960，22 格，格式同上）。</summary>
    Battle,

    /// <summary>特殊/任务道具（0x0219FC78 起，u32 = 数量&lt;&lt;16 | 编号）。</summary>
    Special,

    /// <summary>装备（0x0219FF6C 起 185 格 + 0x021A0250 起 112 格）。</summary>
    Equipment,
}

/// <summary>
/// 从「怪物图鉴/地图」字库表派生的 2 字节字形码位 → 汉字映射。
/// 只对已出现过的字形有定义；物品专属字形未覆盖时保持 「?」。
/// </summary>
internal static class NativeGlyphMap
{
    private static readonly Lazy<Dictionary<ushort, string>> s_map = new(() =>
    {
        using var stream = typeof(NativeGlyphMap).Assembly.GetManifestResourceStream("NativeGlyphMap.json")
            ?? throw new InvalidDataException("Missing native glyph map.");
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidDataException("Empty native glyph map.");
        var map = new Dictionary<ushort, string>(raw.Count);
        foreach (var (key, value) in raw)
            if (ushort.TryParse(key, out ushort code) && !string.IsNullOrEmpty(value))
                map[code] = value;
        return map;
    });

    internal static string Decode(ReadOnlySpan<ushort> glyphs)
    {
        var text = new System.Text.StringBuilder(glyphs.Length);
        foreach (ushort glyph in glyphs)
        {
            if (glyph == 0) break;
            text.Append(s_map.Value.TryGetValue(glyph, out string? ch) ? ch : "?");
        }
        return text.ToString();
    }
}

/// <summary>
/// 从主存或即时存档中读取背包与装备的通用接口。
/// <para>
/// 数据来源是游戏自己的持久数组，golden cheat 表与反编译代码交叉验证过地址，
/// 与「光标停在分类上才生成」的二屏列表是同一份数据，不必去抓屏幕像素。
/// </para>
/// <para>
/// 两个入口：<see cref="FromLiveRam"/> 读当前运行中的游戏；
/// <see cref="FromStateFile"/> 直接读一个 .mm3state 快照，无需启动游戏。
/// </para>
/// </summary>
internal static class NativeInventory
{
    private const uint MainMemoryBase = 0x02000000u;
    private const int MainMemorySize = 4 * 1024 * 1024;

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

    /// <summary>物品名表入口（FUN_020750A0 的分类索引表），用于取字库码位。</summary>
    private const uint NameTableBase = 0x0219F094u;
    private const int NameTableStride = 0x1C;
    private const int NameTableCount = 10;

    /// <summary>从当前运行中的游戏主存读取背包。</summary>
    internal static InventorySnapshot FromLiveRam()
    {
        byte[]? ram = WanHooks.MainRam;
        if (ram is null || ram.Length < MainMemorySize)
            throw new InvalidDataException("游戏主存尚未初始化。");
        return Parse(ram);
    }

    /// <summary>直接从一个 .mm3state 快照读取背包（无需启动游戏）。</summary>
    internal static InventorySnapshot FromStateFile(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (!LibRecomp.Savestate.TryRead(file, out byte[] machine, out _, out _, out _, out _, out string error))
            throw new InvalidDataException($"不是有效的即时存档: {error}");
        if (!TryExtractMainMemory(machine, out byte[]? ram) || ram is null)
            throw new InvalidDataException("快照中缺少 mainMemory 块。");
        return Parse(ram);
    }

    /// <summary>从 MachineState 块中解出 4MB 主存（按 key 分块格式）。</summary>
    internal static bool TryExtractMainMemory(ReadOnlySpan<byte> machine, out byte[]? mainMemory)
    {
        mainMemory = null;
        try
        {
            int offset = 0;
            uint magic = ReadU32(machine, ref offset);
            if (magic != 0x4D4D3353u) return false; // "MM3S" little-endian = S3MM
            offset += 4; // version
            int count = ReadI32(machine, ref offset);
            for (int i = 0; i < count; i++)
            {
                int length = 0, shift = 0;
                while (true)
                {
                    byte b = machine[offset++];
                    length |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                }
                string key = System.Text.Encoding.UTF8.GetString(machine.Slice(offset, length));
                offset += length;
                int payloadLength = ReadI32(machine, ref offset);
                if (key == "mainMemory")
                {
                    mainMemory = machine.Slice(offset, payloadLength).ToArray();
                    return mainMemory.Length >= MainMemorySize;
                }
                offset += payloadLength;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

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
        int offset = (int)(address - MainMemoryBase);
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
        int offset = (int)(address - MainMemoryBase);
        for (int i = 0; i < slots; i++)
        {
            uint packed = BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(offset + i * 4, 4));
            int quantity = (int)(packed >> 16);
            int id = (int)(packed & 0xFFFF);
            output.Add(new NativeItem(id, quantity, category, startSlot + i));
        }
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }

    private static int ReadI32(ReadOnlySpan<byte> data, ref int offset)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }
}

/// <summary>一次完整的背包读取结果，按游戏分类组织，全是已解码的强类型条目。</summary>
internal sealed record InventorySnapshot(
    IReadOnlyList<NativeItem> Recovery,
    IReadOnlyList<NativeItem> Battle,
    IReadOnlyList<NativeItem> Special,
    IReadOnlyList<NativeItem> Equipment)
{
    /// <summary>只返回非空格子。</summary>
    public IEnumerable<NativeItem> Filled => Recovery.Concat(Battle).Concat(Special).Concat(Equipment)
        .Where(item => item.ItemId != 0);

    public IEnumerable<NativeItem> ByCategory(ItemCategory category) => category switch
    {
        ItemCategory.Recovery => Recovery.Where(i => i.ItemId != 0),
        ItemCategory.Battle => Battle.Where(i => i.ItemId != 0),
        ItemCategory.Special => Special.Where(i => i.ItemId != 0),
        ItemCategory.Equipment => Equipment.Where(i => i.ItemId != 0),
        _ => [],
    };
}
