using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental.BattleDebug;

/// <summary>
/// 战斗槽表的公共地址定义。
/// <para>
/// 战斗对象表：<c>0x021A5EE8 + 槽位 * 0xB0</c>。槽位 0..6 属于我方，7..16 属于敌方
/// （沿用 <c>EnemyHp.cs</c> 已验证的判定）。战斗状态结构在 <c>0x021A5C98</c>：
/// <c>+0x64</c> 是本次受击者槽位，<c>+0x68</c> 是攻击方槽位，<c>+0x30</c> 是最终伤害值。
/// </para>
/// </summary>
internal static class BattleSlots
{
    // 同一地址在战车对象中是 SP，以下定义仅供敌方使用。
    public const uint AttackOffset = 0x4C, DefenseOffset = 0x4E, SpeedOffset = 0x54;

    /// <summary>战斗对象表基址。</summary>
    public const uint TableBase = 0x021A5EE8u;

    /// <summary>单个战斗对象的长度（0xB0 字节）。</summary>
    public const uint EntrySize = 0xB0u;

    /// <summary>战斗状态结构基址。</summary>
    public const uint BattleState = 0x021A5C98u;

    /// <summary>战斗状态里受击者槽位的偏移。</summary>
    public const uint VictimSlotOffset = 0x64u;

    /// <summary>战斗状态里攻击方槽位的偏移。</summary>
    public const uint AttackerSlotOffset = 0x68u;

    /// <summary>战斗状态里最终伤害值的偏移。</summary>
    public const uint DamageOffset = 0x30u;

    /// <summary>敌方槽位下界（7）。</summary>
    public const uint FirstEnemySlot = 7u;

    /// <summary>敌方槽位上界（16）。</summary>
    public const uint LastEnemySlot = 16u;

    /// <summary>我方槽位上界（6）。</summary>
    public const uint LastPartySlot = 6u;

    /// <summary>战斗对象里「当前 HP」的偏移（+0x48，FUN_020882B4 的 0x02088358 写入）。</summary>
    public const uint CurrentHpOffset = 0x48u;

    /// <summary>战斗对象里「最大 HP」的偏移（+0x4A，FUN_020882B4 的 0x02088360 写入）。</summary>
    public const uint MaxHpOffset = 0x4Au;

    /// <summary>战斗对象里「当前 SP」的偏移（+0x4C，只有战车这类单位才有值）。</summary>
    public const uint CurrentSpOffset = 0x4Cu;

    /// <summary>战斗对象里「已激活」标记的偏移（+0x6，非 0 才算在场）。</summary>
    public const uint ActiveFlagOffset = 0x06u;

    /// <summary>战斗对象里「怪物编号」的偏移（+0x2，-1 表示空槽）。</summary>
    public const uint MonsterIndexOffset = 0x02u;

    /// <summary>战斗对象里「阵营 / 席位类型」的偏移（+0xD，FUN_02087808 据此做槽位压缩）。</summary>
    public const uint SlotTypeOffset = 0x0Du;

    /// <summary>战斗对象里「阵营」的偏移（+0xE）。</summary>
    public const uint SideOffset = 0x0Eu;

    /// <summary>战斗对象里「class id」的偏移（+0x44）。</summary>
    public const uint ClassIdOffset = 0x44u;

    /// <summary>战斗对象里「最大 SP」的偏移（+0x4E）。</summary>
    public const uint MaxSpOffset = 0x4Eu;

    /// <summary>取某个槽位的战斗对象地址。</summary>
    public static uint Entry(uint slot) => TableBase + slot * EntrySize;

    /// <summary>是否敌方槽位（7..16）。</summary>
    public static bool IsEnemySlot(uint slot) => slot >= FirstEnemySlot && slot <= LastEnemySlot;

    /// <summary>是否我方槽位（0..6）。</summary>
    public static bool IsPartySlot(uint slot) => slot <= LastPartySlot;

    /// <summary>
    /// 复刻原版 <c>FUN_02087808</c> 的槽位解析：读 <c>entry[slot].+0xD</c>，
    /// 为 1 或 2（载具类）时把槽位减去 4，换成对应的我方人类序号。
    /// <para>
    /// 战车战斗里 <c>battleState[0x64]</c> 存的是载具槽位（例如 4/5/6），
    /// 但伤害与 SP 实际落在解析后的人类槽位（例如 0/1/2）上，
    /// 所以任何按受击者槽位读写战斗对象的地方都必须先过这一层。
    /// </para>
    /// </summary>
    public static uint ResolveSlot(uint slot)
    {
        if (slot > LastEnemySlot) return slot;
        byte type = Memory.Peek<byte>(Entry(slot) + SlotTypeOffset);
        if (type != 1 && type != 2) return slot;
        return slot >= 4 ? slot - 4 : slot;
    }

    /// <summary>
    /// 诊断用：把 0..16 号槽的战斗对象关键字段全部打出来，用来核对
    /// 「人类 / 战车」的槽位布局，以及敌人 HP 是否真的被改成了设定值。
    /// </summary>
    public static string DumpTable()
    {
        var sb = new System.Text.StringBuilder();
        for (uint slot = 0; slot <= LastEnemySlot; slot++)
        {
            uint entry = Entry(slot);
            var (hp, max) = IsEnemySlot(slot) ? NTRModern.ARM9.EnemyHealth.Get(slot) :
                ((uint)Memory.Peek<ushort>(entry + CurrentHpOffset), (uint)Memory.Peek<ushort>(entry + MaxHpOffset));
            sb.Append(
                $"[{slot}] mon={(short)Memory.Peek<ushort>(entry + MonsterIndexOffset)} " +
                $"act={Memory.Peek<byte>(entry + ActiveFlagOffset)} " +
                $"tD={Memory.Peek<byte>(entry + SlotTypeOffset)} " +
                $"tE={Memory.Peek<byte>(entry + SideOffset)} " +
                $"cls={Memory.Peek<byte>(entry + ClassIdOffset)} " +
                $"hp={hp}/{max} " +
                (IsEnemySlot(slot)
                    ? $"atk={Memory.Peek<ushort>(entry + AttackOffset)} def={Memory.Peek<ushort>(entry + DefenseOffset)} spd={Memory.Peek<ushort>(entry + SpeedOffset)} | "
                    : $"sp={Memory.Peek<ushort>(entry + CurrentSpOffset)}/{Memory.Peek<ushort>(entry + MaxSpOffset)} | "));
        }
        return sb.ToString();
    }
}
