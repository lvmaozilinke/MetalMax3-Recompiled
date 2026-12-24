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

    /// <summary>肉鸽模式动态敌方伤害缩放倍率。1.0f = 原版。</summary>
    internal static volatile float RoguelikeScale = 1.0f;

    /// <summary>肉鸽模式我方破防增伤倍率（用于早期遭遇原版高防怪物时保证伤害正常）。1.0f = 原版。</summary>
    internal static volatile float RoguelikePlayerBoost = 1.0f;

    /// <summary>肉鸽模式当前战区目标敌方攻击力（>0 时按每个实际出手敌人的原版攻击力逐怪缩放）。</summary>
    internal static volatile float RoguelikeTargetAtk;

    /// <summary>肉鸽模式当前战区目标敌方防御力（>0 时按每个实际受击敌人的原版防御力逐怪计算破防增伤）。</summary>
    internal static volatile float RoguelikeTargetDef;

    /// <summary>肉鸽模式 BS 战术芯片：我方伤害倍率。1.0f = 无芯片加成。</summary>
    internal static volatile float RoguelikeChipPlayerMult = 1.0f;

    /// <summary>肉鸽模式 BS 战术芯片：敌方伤害倍率。1.0f = 无芯片加成。</summary>
    internal static volatile float RoguelikeChipEnemyMult = 1.0f;

    /// <summary>肉鸽模式 BS 战术芯片：破甲保底伤害倍率。1.0f = 无芯片加成。</summary>
    internal static volatile float RoguelikeChipArmorPenMult = 1.0f;

#if MM3_ANDROID
    private static bool IsRoguelikeSession => false;
#else
    private static bool IsRoguelikeSession => MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession;
#endif

    private static double EffectiveScale => Multiplier > 1 ? Multiplier : (IsRoguelikeSession ? (double)RoguelikeScale : 1.0);

    /// <summary>破甲防刮痧保底：高防目标受到的低伤害至少抬到该值。</summary>
    private static int ComputeArmorPenFloor(float targetDef, float nativeDef)
        => Math.Clamp((int)Math.Round(targetDef * 0.55f + Math.Min(Math.Max(0f, nativeDef - targetDef), 250f) * 0.12f), 20, 240);

    private static double ComputePerAttackerEnemyScale(uint attackerSlot)
    {
        if (!IsRoguelikeSession) return Multiplier > 1 ? Multiplier : 1.0;
        double chip = Math.Clamp((double)RoguelikeChipEnemyMult, 0.35, 2.5);
        if (Multiplier > 1) return Multiplier * chip;
        float targetAtk = RoguelikeTargetAtk;
#if !MM3_ANDROID
        if (targetAtk > 0f && BattleSlots.IsEnemySlot(attackerSlot))
        {
            short monId = (short)Memory.Peek<ushort>(BattleSlots.Entry(attackerSlot) + BattleSlots.MonsterIndexOffset);
            var mon = MetalMax3.Roguelike.RoguelikeOriginalData.Monster(monId);
            if (mon != null)
            {
                float nativeAtk = Math.Max(15f, mon.Atk);
                return Math.Clamp((double)(targetAtk / nativeAtk), 0.12, 4.0) * chip;
            }
        }
#endif
        return EffectiveScale * chip;
    }

    private static double ComputePerVictimPlayerBoost(uint victimSlot)
    {
        if (!IsRoguelikeSession) return 1.0;
        float targetDef = RoguelikeTargetDef;
#if !MM3_ANDROID
        if (targetDef > 0f && BattleSlots.IsEnemySlot(victimSlot))
        {
            short monId = (short)Memory.Peek<ushort>(BattleSlots.Entry(victimSlot) + BattleSlots.MonsterIndexOffset);
            var mon = MetalMax3.Roguelike.RoguelikeOriginalData.Monster(monId);
            if (mon != null)
            {
                return mon.Defense > targetDef * 1.25f
                    ? Math.Clamp((double)(mon.Defense / Math.Max(15f, targetDef)), 1.0, 2.8)
                    : 1.0;
            }
        }
#endif
        return (double)RoguelikePlayerBoost;
    }

    /// <summary>
    /// 破防补偿只在被高防压制的低伤害区间生效：raw ≤ 100 全额补偿；
    /// 100 &lt; raw &lt; 360 线性衰减到 1.0；raw ≥ 360（已打穿防御）强制回到原版倍率。
    /// 该衰减只作用于队伍破防增伤（defBoost）；BS 芯片增伤（chipMult）独立相乘，不被衰减清零。
    /// </summary>
    private static double AttenuatePlayerBoost(double boost, int raw)
        => raw >= 360 ? 1.0
            : raw <= 100 ? boost
            : 1.0 + (boost - 1.0) * (360 - raw) / 260.0;

    /// <summary>我方槽位数量（0..6），SP 快照只需要覆盖这些槽位。</summary>
    private const int PartySlotCount = 7;

    public static void Install()
    {
        var applyDamage = F.Patches.FUN_0208A268;
        F.Patches.FUN_0208A268 = ctx =>
        {
            bool rogueActive = IsRoguelikeSession;
            uint attackerSlot = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
            uint curVictimSlot = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset);
            bool enemyAttack = BattleSlots.IsEnemySlot(attackerSlot) && BattleSlots.IsPartySlot(curVictimSlot);
            bool playerHitEnemy = rogueActive && BattleSlots.IsPartySlot(attackerSlot) && BattleSlots.IsEnemySlot(curVictimSlot);
            bool playerAttack = !enemyAttack && playerHitEnemy;
            int armorPenFloor = 0;
#if !MM3_ANDROID
            if (playerHitEnemy && RoguelikeTargetDef > 0f)
            {
                short monId = (short)Memory.Peek<ushort>(BattleSlots.Entry(curVictimSlot) + BattleSlots.MonsterIndexOffset);
                var mon = MetalMax3.Roguelike.RoguelikeOriginalData.Monster(monId);
                if (mon != null && mon.Defense > RoguelikeTargetDef * 1.25f)
                {
                    armorPenFloor = ComputeArmorPenFloor(RoguelikeTargetDef, mon.Defense);
                    if (armorPenFloor > 0)
                    {
                        armorPenFloor = Math.Clamp(
                            (int)Math.Round(armorPenFloor * Math.Clamp(RoguelikeChipArmorPenMult, 1.0f, 2.5f)),
                            20, 360);
                    }
                }
            }
#endif
            bool armorPen = armorPenFloor > 0;
            double enemyScale = enemyAttack ? ComputePerAttackerEnemyScale(attackerSlot) : 1.0;
            double defBoost = playerAttack ? ComputePerVictimPlayerBoost(curVictimSlot) : 1.0;
            double chipMult = rogueActive ? Math.Clamp((double)RoguelikeChipPlayerMult, 0.5, 2.0) : 1.0;
            double basePlayerBoost = playerAttack ? defBoost * chipMult : 1.0;
            enemyAttack = enemyAttack && Math.Abs(enemyScale - 1.0) > 0.001;
            bool basePlayerBoosted = playerAttack && Math.Abs(basePlayerBoost - 1.0) > 0.001;
            bool ours = enemyAttack || basePlayerBoosted || armorPen;
            double playerBoost = basePlayerBoost;
            uint victimSlot = ours ? curVictimSlot : 0;
            uint victimEntry = BattleSlots.Entry(victimSlot);
            int raw = ours
                ? Memory.Peek<int>(BattleSlots.BattleState + BattleSlots.DamageOffset)
                : 0;
            // 只对队伍破防增伤（defBoost）做衰减，BS 芯片增伤（chipMult）独立相乘，永不被衰减清零。
            if (ours && playerAttack && raw > 0)
                playerBoost = AttenuatePlayerBoost(defBoost, raw) * chipMult;
            bool playerBoosted = playerAttack && Math.Abs(playerBoost - 1.0) > 0.001;
            double scale = enemyAttack ? enemyScale : (playerBoosted || armorPen ? playerBoost : 1.0);
            uint resultPtr = ours ? ctx.R0 : 0;
            ushort hpBefore = ours
                ? Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset)
                : (ushort)0;

            // 路径 A：伤害值已经写在 +0x30 里且非 0，直接在入口按倍率缩放。
            if (ours && raw > 0)
            {
                int scaled = (int)Math.Clamp(Math.Round(raw * scale), 1, int.MaxValue);
                if (armorPen && raw <= 15) scaled = Math.Max(scaled, armorPenFloor);
                if (BattleDebugOptions.TraceEnabled)
                {
                    GameLogger.Info("BATTLEDBG",
                        $"damage mult attacker={Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset)} " +
                        $"victim={victimSlot} raw={raw} x{scale:0.##} -> {scaled}");
                }
                Memory.Poke<int>(BattleSlots.BattleState + BattleSlots.DamageOffset) = scaled;
            }

            applyDamage(ctx);

            if (Recomp.IsUnwinding) return;
            if (!ours) return;
            if (raw > 0) return;

            // 路径 B：+0x30 为 0，原版走兜底伤害分支，按实际掉血量重新应用倍率。
            ushort hpAfter = Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset);
            if (hpAfter >= hpBefore) return;
            int loss = hpBefore - hpAfter;
            double fallbackScale = scale;
            if (playerAttack)
            {
                // 路径 B 同理：用实际掉血量 loss 替代 raw 做相同的破防补偿衰减；芯片增伤独立相乘，永不被衰减清零。
                double fallbackBoost = AttenuatePlayerBoost(defBoost, loss) * chipMult;
                fallbackScale = enemyAttack ? enemyScale : (Math.Abs(fallbackBoost - 1.0) > 0.001 || armorPen ? fallbackBoost : 1.0);
            }
            int scaledLoss = Math.Max(1, (int)Math.Round(loss * fallbackScale));
            if (armorPen && loss <= 15) scaledLoss = Math.Max(scaledLoss, armorPenFloor);
            int targetHp = Math.Clamp(hpBefore - scaledLoss, 0, ushort.MaxValue);
            int actualLoss = hpBefore - targetHp;
            if (BattleDebugOptions.TraceEnabled)
            {
                GameLogger.Info("BATTLEDBG",
                    $"fallback damage victim={victimSlot} loss={loss} x{fallbackScale:0.##} -> hp {hpAfter}->{targetHp}");
            }
            Memory.Poke<ushort>(victimEntry + BattleSlots.CurrentHpOffset) = (ushort)targetHp;
            // 同步原生伤害数字：FUN_0208A268 结束时会把 BattleState+0x30 写入结果包 resultPtr+0x10 供跳字显示；
            // 若只改 CurrentHp 不同步这两处，就会出现“跳字显示 0/1，但敌人血条大幅下降甚至直接死亡”的错位。
            Memory.Poke<int>(BattleSlots.BattleState + BattleSlots.DamageOffset) = actualLoss;
            if (resultPtr != 0)
            {
                ushort shown = Memory.Peek<ushort>(resultPtr + 0x10u);
                if (shown <= loss)
                {
                    Memory.Poke<ushort>(resultPtr + 0x10u) = (ushort)Math.Clamp(actualLoss, 0, ushort.MaxValue);
                }
            }
            // 若原版兜底伤害未击杀、但补扣后 HP 归零，补调原版死亡结算 FUN_02089F90(resultPtr)。
            if (playerAttack && targetHp == 0 && hpAfter > 0 && resultPtr != 0)
            {
                uint savedR0 = ctx.R0;
                uint savedR14 = ctx.R14;
                ctx.R0 = resultPtr;
                F.FUN_02089F90(ctx);
                if (!Recomp.IsUnwinding)
                {
                    ctx.R0 = savedR0;
                    ctx.R14 = savedR14;
                }
            }
        };

        var resolveAttack = F.Patches.FUN_0208BCA8;
        F.Patches.FUN_0208BCA8 = ctx =>
        {
            bool track = Multiplier > 1 || (IsRoguelikeSession && (
                RoguelikeTargetAtk > 0f || Math.Abs((double)RoguelikeScale - 1.0) > 0.001
                || Math.Abs((double)RoguelikeChipEnemyMult - 1.0) > 0.001));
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
            uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
            double scale = ComputePerAttackerEnemyScale(attacker);
            ScaleSpDrain(before, scale);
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
    private static void ScaleSpDrain(ReadOnlySpan<ushort> before, double scale)
    {
        if (Math.Abs(scale - 1.0) <= 0.001) return;

        uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
        if (!BattleSlots.IsEnemySlot(attacker)) return;

        for (uint slot = 0; slot <= BattleSlots.LastPartySlot; slot++)
        {
            ushort was = before[(int)slot];
            ushort now = Memory.Peek<ushort>(BattleSlots.Entry(slot) + BattleSlots.CurrentSpOffset);
            if (now >= was) continue;

            int drain = was - now;
            int scaledDrain = Math.Max(1, (int)Math.Round(drain * scale));
            ushort result = (ushort)Math.Clamp(was - scaledDrain, 0, ushort.MaxValue);
            if (BattleDebugOptions.TraceEnabled)
            {
                GameLogger.Info("BATTLEDBG",
                    $"sp mult attacker={attacker} slot={slot} drain={drain} x{scale:0.##} -> {result}");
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

    /// <summary>当前这一次结算是否是「我方攻击敌方」。</summary>
    private static bool IsPartyAttackingEnemy()
    {
        uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
        if (!BattleSlots.IsPartySlot(attacker)) return false;
        uint victim = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset);
        return BattleSlots.IsEnemySlot(victim);
    }
}
