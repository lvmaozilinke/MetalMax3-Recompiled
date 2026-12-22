using System.Buffers.Binary;
using System.Text.Json;
using NTRModern;

namespace MetalMax3.NativeGame;

/// <summary>一辆战车上的装备/载货条目。</summary>
/// <param name="ItemId">游戏内部物品编号（0 表示空）。</param>
/// <param name="Slot">武器槽下标（0..2）。</param>
/// <param name="Durability">耐久字节；&gt;=100 表示未装备/损坏。</param>
internal sealed record NativeVehicleItem(int ItemId, int Slot, int Durability);

/// <summary>玩家当前能看到的一辆战车：显示名、车辆编号、载货上限与已装备武器。</summary>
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

    /// <summary>可载道具数量上限（记录 +0x20 的 u16）。</summary>
    public required int Capacity { get; init; }

    /// <summary>已装备的武器槽（主炮/副炮/特殊），非空的条目。</summary>
    public required IReadOnlyList<NativeVehicleItem> Weapons { get; init; }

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
    private const uint WeaponBase = 0x021A1BA0u;  // = record + 0x14
    private const uint WeaponStride = 0x14u;
    private const int WeaponSlots = 3;
    private const uint CapacityOffset = 0x20u;
    private const uint DurabilityOffset = 0x6u;
    private const uint AmmoBase = 0x021A1DBCu;    // = 0x021A1B8C + 0x430
    private const int AmmoEntries = 13;
    private const int NameGlyphCount = 8;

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

            var weapons = new List<NativeVehicleItem>();
            for (int slot = 0; slot < WeaponSlots; slot++)
            {
                uint weapon = WeaponBase + id * VehicleRecordStride + (uint)slot * WeaponStride;
                int itemId = ReadU16(ram, weapon);
                int durability = ReadU8(ram, weapon + DurabilityOffset);
                if (itemId != 0 && durability < 100)
                    weapons.Add(new NativeVehicleItem(itemId, slot, durability));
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
                Capacity = ReadU16(ram, record + CapacityOffset),
                Weapons = weapons,
                Ammo = ammo,
            });
        }
        return result;
    }

    private static int ReadU8(byte[] ram, uint address) => ram[(int)(address - MainMemoryBase)];

    private static ushort ReadU16(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 2));

    private static uint ReadU32(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 4));
}
