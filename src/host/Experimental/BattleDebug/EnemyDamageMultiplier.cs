using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental.BattleDebug;

/// <summary>
/// 战斗调试 · 敌方伤害倍率。
/// <para>
/// <b>HP 路径</b>：钩住 <c>FUN_0208A268</c>（把伤害结算到受击者身上的函数）。
/// 战斗状态 <c>+0x30</c> 存的是<b>减伤前</b>的原始伤害，原版流程是
/// 「<c>+0x30</c> × (100 - 装甲%) / 100 → 防御池吸收 → 从受击者当前 HP（战斗对象 +0x48）里扣掉
/// → 0x0208A70A 写回」，最后才做死亡 / 强制退车判定。
/// </para>
/// <para>
/// 这里有两条伤害来源：
/// <list type="number">
/// <item><b>路径 A</b>：<c>+0x30</c> 非 0，原版直接拿它当伤害用（0x0208A482 分支）。
/// 在函数入口把这个值按倍率放大即可，原版护甲、防御池、部件损坏、强制退车全部作用在放大后的数值上，
/// 流程完全不变。</item>
/// <item><b>路径 B</b>：<c>+0x30</c> 为 0，原版会走 0x0208A422 之后的兜底分支
/// （查表 0x020F01D8 重新算一个伤害）。这个值在函数内部算出来，入口放大不到，
/// 只能在函数返回后按实际掉血量补扣一次。</item>
/// </list>
/// </para>
/// <para>
/// <b>SP 路径</b>：战车 SP（战斗对象 +0x4C）是在 <c>FUN_0208BCA8</c> 内部的 0x0208C8DC 处按百分比扣的
/// （<c>SP = SP + SP * percent / 100</c>）。该函数体量太大，无法从内部挂钩，
/// 因此在它返回前后对比我方 0..6 号槽的 SP，把实际扣除量按倍率补齐：
/// 游戏原本扣掉多少，这里就扣掉多少 × 倍率。
/// </para>
/// <para>
/// <b>槽位解析</b>：受击者槽位（战斗状态 +0x64）在战车战斗里存的是载具槽位，
/// 原版会用 <c>FUN_02087808</c> 把它换算成对应的人类槽位（载具类 -4）。
/// 伤害与 HP 写在原始槽位上，SP 写在解析后的槽位上，这里两边都按原版来。
/// </para>
/// </summary>
internal static class EnemyDamageMultiplier
{
    /// <summary>UI 线程写入、ARM9 线程读取。1 = 原版。</summary>
    internal static volatile int Multiplier = 1;

    /// <summary>我方槽位数量（0..6），SP 快照只需要覆盖这些槽位。</summary>
    private const int PartySlotCount = 7;

    public static void Install()
    {
        var applyDamage = F.Patches.FUN_0208A268;
        F.Patches.FUN_0208A268 = ctx =>
        {
            int mult = Multiplier;
            bool ours = mult > 1 && IsEnemyAttackingParty();
            uint victimSlot = ours
                ? Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset)
                : 0;
            uint victimEntry = BattleSlots.Entry(victimSlot);
            int raw = ours
                ? Memory.Peek<int>(BattleSlots.BattleState + BattleSlots.DamageOffset)
                : 0;
            ushort hpBefore = ours
                ? Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset)
                : (ushort)0;

            // 路径 A：伤害值已经写在 +0x30 里且非 0，直接在入口放大。
            // 原版的护甲、防御池、部件损坏、强制退车流程会照常作用在放大后的数值上。
            if (ours && raw > 0)
            {
                long scaled = Math.Min((long)raw * mult, int.MaxValue);
                if (BattleDebugOptions.TraceEnabled)
                {
                    GameLogger.Info("BATTLEDBG",
                        $"damage mult attacker={Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset)} " +
                        $"victim={victimSlot} raw={raw} x{mult} -> {scaled}");
                }
                Memory.Poke<int>(BattleSlots.BattleState + BattleSlots.DamageOffset) = (int)scaled;
            }

            applyDamage(ctx);

            if (!ours) return;
            if (raw > 0) return;

            // 路径 B：+0x30 为 0，原版走兜底伤害分支，那个值在函数内部算出来，
            // 入口放大不到，这里按实际掉血量把差额补扣回去。
            ushort hpAfter = Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset);
            if (hpAfter >= hpBefore) return;
            int loss = hpBefore - hpAfter;
            int hp = hpAfter - loss * (mult - 1);
            if (BattleDebugOptions.TraceEnabled)
            {
                GameLogger.Info("BATTLEDBG",
                    $"fallback damage victim={victimSlot} loss={loss} x{mult} -> hp {hpAfter}->{hp}");
            }
            Memory.Poke<ushort>(victimEntry + BattleSlots.CurrentHpOffset) = (ushort)Math.Max(hp, 0);
        };

        var resolveAttack = F.Patches.FUN_0208BCA8;
        F.Patches.FUN_0208BCA8 = ctx =>
        {
            bool track = BattleDebugOptions.TraceEnabled && Multiplier > 1;
            Span<ushort> before = stackalloc ushort[PartySlotCount];
            if (track)
            {
                for (int i = 0; i < PartySlotCount; i++)
                {
                    before[i] = Memory.Peek<ushort>(
                        BattleSlots.Entry((uint)i) + BattleSlots.CurrentSpOffset);
                }
            }

            resolveAttack(ctx);

            if (Recomp.IsUnwinding || !track) return;
            ScaleSpDrain(before);
        };
    }

    /// <summary>
    /// 把战车 SP 的实际扣除量按倍率补齐。
    /// <para>
    /// 原版在 <c>FUN_0208BCA8</c> 内部的 0x0208C8DC 处扣 SP：
    /// <c>SP = SP + SP * percent / 100</c>，而受击者槽位先经过 <c>FUN_02087808</c> 解析
    /// （载具槽位会映射回我方人类序号），所以扣的是解析后那个槽位的 <c>+0x4C</c>。
    /// 该函数体量太大没法从内部挂钩，因此这里在它返回前后对我方 0..6 号槽做差，
    /// 把实际减少的那部分按倍率补扣回去；SP 没减少（普通攻击、回血）时不动手。
    /// </para>
    /// </summary>
    private static void ScaleSpDrain(ReadOnlySpan<ushort> before)
    {
        int mult = Multiplier;
        if (mult <= 1) return;

        uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
        if (!BattleSlots.IsEnemySlot(attacker)) return;

        for (uint slot = 0; slot <= BattleSlots.LastPartySlot; slot++)
        {
            ushort was = before[(int)slot];
            ushort now = Memory.Peek<ushort>(BattleSlots.Entry(slot) + BattleSlots.CurrentSpOffset);
            if (now >= was) continue;

            int drain = was - now;
            long scaled = (long)was - (long)drain * mult;
            ushort result = (ushort)Math.Clamp(scaled, 0, ushort.MaxValue);
            if (BattleDebugOptions.TraceEnabled)
            {
                GameLogger.Info("BATTLEDBG",
                    $"sp mult attacker={attacker} slot={slot} drain={drain} x{mult} -> {result}");
            }
            Memory.Poke<ushort>(BattleSlots.Entry(slot) + BattleSlots.CurrentSpOffset) = result;
        }
    }

    /// <summary>当前这一次结算是否是「敌方攻击我方」。</summary>
    private static bool IsEnemyAttackingParty()
    {
        uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
        if (!BattleSlots.IsEnemySlot(attacker)) return false;
        // 受击者槽位用原始值即可判定敌我：战车战斗里 0x64 存的是载具槽位（4/5/6），
        // 解析后是人类槽位（0/1/2），两者都属我方。
        uint victim = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset);
        return BattleSlots.IsPartySlot(victim);
    }
}
