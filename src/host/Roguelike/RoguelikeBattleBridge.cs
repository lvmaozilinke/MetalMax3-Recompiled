using MetalMax3.Experimental.BattleDebug;
using MetalMax3.NativeGame;
using LibRecomp;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
using Recomp = LibRecomp.ARM9.Recomp;

namespace MetalMax3.Roguelike;

/// <summary>
/// 原版遇敌入口的薄封装：把肉鸽选定的怪物编号交给原版遇敌队列，并读取原版战斗结果。
/// 不修改伤害、装甲、敌方 HP、掉落率、经验或金钱；没有自造结算。
/// </summary>
internal static class RoguelikeBattleBridge
{
    private static RogueBattlePlan? s_activePlan;
    private static RogueBattleCapture? s_capture;
    private static long s_requestTick;
    private static bool s_battleSeen;
    private static int s_peakEnemyTotal;
    private static int s_peakPartyTotal;
    private static int s_installTries;
    private static volatile bool s_installed;
    private static readonly object s_sampleLock = new();
    private static int s_fieldTickCount;
    private static bool s_fieldCanEncounter;
    private static int s_nativeMenuReturnCount;

    internal static bool HasPendingRequest => NativeEncounterLauncher.HasPending;
    internal static bool HasActivePlan => Volatile.Read(ref s_activePlan) != null;
    internal static int FieldTickCount => Volatile.Read(ref s_fieldTickCount);
    internal static bool FieldCanEncounter => Volatile.Read(ref s_fieldCanEncounter);

    internal static void Install()
    {
        if (s_installed) return;
        try
        {
            var originalScene = F.Patches.FUN_02095720;
            F.Patches.FUN_02095720 = ctx =>
            {
                originalScene(ctx);
                if (Volatile.Read(ref s_activePlan) != null) Volatile.Write(ref s_battleSeen, true);
            };

            var originalCleanup = F.Patches.FUN_020955B4;
            F.Patches.FUN_020955B4 = ctx =>
            {
                RogueBattlePlan? plan = Volatile.Read(ref s_activePlan);
                if (plan != null && !Recomp.IsUnwinding)
                {
                    var c = Sample(plan);
                    if (c != null)
                    {
                        Volatile.Write(ref s_capture, c);
                        GameLogger.Info("ROGUELIKE", $"原版战斗终态采样：title={plan.Title}, enemy={c.EnemyAlive}/{c.EnemyTotal}, party={c.PartyAlive}/{c.PartyTotal}");
                    }
                }
                originalCleanup(ctx);
            };

            var originalMachine = F.Patches.FUN_02092A80;
            F.Patches.FUN_02092A80 = ctx =>
            {
                originalMachine(ctx);
                if (!Recomp.IsUnwinding && Volatile.Read(ref s_battleSeen)) Sample(Volatile.Read(ref s_activePlan));
            };

            var originalField = F.Patches.FUN_02065CBC;
            F.Patches.FUN_02065CBC = ctx =>
            {
                if (!Recomp.IsUnwinding)
                {
                    Interlocked.Increment(ref s_fieldTickCount);
                    try
                    {
                        Volatile.Write(ref s_fieldCanEncounter,
                            Memory.Peek<uint>(ctx.R4 + 0x2Cu) == 0 &&
                            Memory.Peek<uint>(ctx.R4 + 0x30u) == 0 &&
                            Memory.Peek<uint>(ctx.R4 + 0x58u) != 0);
                    }
                    catch
                    {
                        Volatile.Write(ref s_fieldCanEncounter, false);
                    }
                }
                originalField(ctx);
            };

            var originalNativeMenuReturn = F.Patches.FUN_020617E4;
            F.Patches.FUN_020617E4 = ctx =>
            {
                originalNativeMenuReturn(ctx);
                if (ctx.R14 == 0x020678A3u && !Recomp.IsUnwinding)
                    Interlocked.Increment(ref s_nativeMenuReturnCount);
            };

            var originalActionResolve = F.Patches.FUN_0208BCA8;
            F.Patches.FUN_0208BCA8 = ctx =>
            {
                RogueBattlePlan? plan = Volatile.Read(ref s_activePlan);
                bool guardFlee = plan is { PreventEnemyFlee: true } && !Recomp.IsUnwinding;
                Span<bool> aliveBefore = stackalloc bool[10];
                if (guardFlee)
                {
                    for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
                    {
                        uint entry = BattleSlots.Entry(slot);
                        if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                        aliveBefore[(int)(slot - BattleSlots.FirstEnemySlot)] =
                            Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) != 0 &&
                            Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset) > 0;
                    }
                }
                originalActionResolve(ctx);
                if (guardFlee && !Recomp.IsUnwinding)
                {
                    for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
                    {
                        if (!aliveBefore[(int)(slot - BattleSlots.FirstEnemySlot)]) continue;
                        uint entry = BattleSlots.Entry(slot);
                        byte active = Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset);
                        ushort hp = Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset);
                        if (active == 0 && hp > 0)
                        {
                            Memory.Poke<byte>(entry + BattleSlots.ActiveFlagOffset) = 1;
                            GameLogger.Info("ROGUELIKE", $"已阻止赏金首逃跑：slot={slot}, hp={hp}");
                        }
                    }
                }
            };
            s_installed = true;
            GameLogger.Info("ROGUELIKE", "原版遇敌桥已安装：仅注入指定怪群与读取原版结果，无伤害、装甲、掉落或结算补丁。");
        }
        catch (Exception ex)
        {
            s_installTries++;
            GameLogger.Error("ROGUELIKE", $"原版遇敌桥安装失败（第 {s_installTries} 次）：{ex.Message}", ex);
        }
    }

    internal static bool TryStartBattle(RogueBattlePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (Volatile.Read(ref s_activePlan) != null) return false;
        var groups = new List<EncounterEnemy>();
        int total = 0;
        foreach (int[] group in plan.Groups)
        {
            if (group.Length < 2 || group[0] <= 0 || group[1] <= 0) continue;
            groups.Add(new EncounterEnemy(group[0], group[1]));
            total += group[1];
        }
        if (groups.Count == 0 || total > NativeEncounterLauncher.MaxVisibleEnemies) return false;
        Volatile.Write(ref s_capture, null);
        Volatile.Write(ref s_battleSeen, false);
        Volatile.Write(ref s_peakEnemyTotal, 0);
        Volatile.Write(ref s_peakPartyTotal, 0);
        EnemyHpOverride.RoguelikeTargetHp = plan.TargetEnemyHp;
        EnemyHpOverride.RoguelikeInitialHp = plan.InitialEnemyHpOverride;
        EnemyDamageMultiplier.RoguelikeScale = plan.EnemyDamageScale;
        EnemyDamageMultiplier.RoguelikePlayerBoost = plan.PlayerDamageBoost;
        EnemyDamageMultiplier.RoguelikeTargetAtk = plan.TargetEnemyAtk;
        EnemyDamageMultiplier.RoguelikeTargetDef = plan.TargetEnemyDef;
        EnemyDamageMultiplier.RoguelikeChipPlayerMult = plan.ChipPlayerDamageMult;
        EnemyDamageMultiplier.RoguelikeChipEnemyMult = plan.ChipEnemyDamageMult;
        EnemyDamageMultiplier.RoguelikeChipArmorPenMult = plan.ChipArmorPenBonus;
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
                RoguelikeOriginalNative.SyncVehicleSeatsBeforeBattle(ram);
        }
        catch { }
        if (!NativeEncounterLauncher.TryRequest(groups.ToArray(), NativeEncounterLauncher.MaxVisibleEnemies, plan.BackgroundId, plan.BgmId))
        {
            EnemyHpOverride.RoguelikeTargetHp = 0;
            EnemyHpOverride.RoguelikeInitialHp = 0;
            EnemyDamageMultiplier.RoguelikeScale = 1.0f;
            EnemyDamageMultiplier.RoguelikePlayerBoost = 1.0f;
            EnemyDamageMultiplier.RoguelikeTargetAtk = 0f;
            EnemyDamageMultiplier.RoguelikeTargetDef = 0f;
            EnemyDamageMultiplier.RoguelikeChipPlayerMult = 1.0f;
            EnemyDamageMultiplier.RoguelikeChipEnemyMult = 1.0f;
            EnemyDamageMultiplier.RoguelikeChipArmorPenMult = 1.0f;
            return false;
        }
        Volatile.Write(ref s_requestTick, Environment.TickCount64);
        Volatile.Write(ref s_activePlan, plan);
        return true;
    }

    internal static void ResetActive()
    {
        Volatile.Write(ref s_activePlan, null);
        Volatile.Write(ref s_capture, null);
        Volatile.Write(ref s_requestTick, 0);
        Volatile.Write(ref s_battleSeen, false);
        Volatile.Write(ref s_peakEnemyTotal, 0);
        Volatile.Write(ref s_peakPartyTotal, 0);
        EnemyHpOverride.RoguelikeTargetHp = 0;
        EnemyHpOverride.RoguelikeInitialHp = 0;
        EnemyDamageMultiplier.RoguelikeScale = 1.0f;
        EnemyDamageMultiplier.RoguelikePlayerBoost = 1.0f;
        EnemyDamageMultiplier.RoguelikeTargetAtk = 0f;
        EnemyDamageMultiplier.RoguelikeTargetDef = 0f;
        EnemyDamageMultiplier.RoguelikeChipPlayerMult = 1.0f;
        EnemyDamageMultiplier.RoguelikeChipEnemyMult = 1.0f;
        EnemyDamageMultiplier.RoguelikeChipArmorPenMult = 1.0f;
    }

    internal static bool TryTakeResolution(out RogueBattlePlan? plan, out RogueBattleCapture? capture)
    {
        plan = null;
        capture = null;
        if (Volatile.Read(ref s_activePlan) == null || Volatile.Read(ref s_capture) == null)
            return false;
        plan = Interlocked.Exchange(ref s_activePlan, null);
        capture = Interlocked.Exchange(ref s_capture, null);
        Volatile.Write(ref s_requestTick, 0);
        Volatile.Write(ref s_battleSeen, false);
        Volatile.Write(ref s_peakEnemyTotal, 0);
        Volatile.Write(ref s_peakPartyTotal, 0);
        EnemyHpOverride.RoguelikeTargetHp = 0;
        EnemyHpOverride.RoguelikeInitialHp = 0;
        EnemyDamageMultiplier.RoguelikeScale = 1.0f;
        EnemyDamageMultiplier.RoguelikePlayerBoost = 1.0f;
        EnemyDamageMultiplier.RoguelikeTargetAtk = 0f;
        EnemyDamageMultiplier.RoguelikeTargetDef = 0f;
        EnemyDamageMultiplier.RoguelikeChipPlayerMult = 1.0f;
        EnemyDamageMultiplier.RoguelikeChipEnemyMult = 1.0f;
        EnemyDamageMultiplier.RoguelikeChipArmorPenMult = 1.0f;
        return plan != null && capture != null;
    }

    internal static void SampleBattleState()
    {
        var plan = Volatile.Read(ref s_activePlan);
        if (plan == null) return;
        if (!Volatile.Read(ref s_battleSeen)) Volatile.Write(ref s_battleSeen, true);
        Sample(plan);
    }

    internal static bool ConsumeNativeMenuReturn()
        => Interlocked.Exchange(ref s_nativeMenuReturnCount, 0) > 0;

    internal static RogueBattleCapture? Sample(RogueBattlePlan? plan)
    {
        if (plan == null) return null;
        try
        {
            int enemySlots = 0, enemyAlive = 0, partySlots = 0, partyAlive = 0;
            int leadRemainingHp = 0;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                enemySlots++;
                byte active = Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset);
                ushort hp = Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset);
                if (active != 0 && hp > 0)
                {
                    enemyAlive++;
                    if (hp > leadRemainingHp) leadRemainingHp = hp;
                }
            }
            int peakEnemy = Math.Max(Volatile.Read(ref s_peakEnemyTotal), enemySlots);
            if (peakEnemy <= 0) return null;
            Volatile.Write(ref s_peakEnemyTotal, peakEnemy);

            for (uint slot = 0; slot <= BattleSlots.LastPartySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                partySlots++;
                if (Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset) > 0) partyAlive++;
            }
            int peakParty = Math.Max(Volatile.Read(ref s_peakPartyTotal), partySlots);
            Volatile.Write(ref s_peakPartyTotal, peakParty);
            if (peakParty == 0)
            {
                var snap = RoguelikeOriginalNative.Snapshot();
                if (snap.Connected && snap.Party.Length > 0 && snap.Party[0] >= 0)
                {
                    var lead = snap.Humans.FirstOrDefault(h => h.Record == snap.Party[0]);
                    if (lead is { Hp: > 0 }) { peakParty = 1; partyAlive = 1; }
                }
            }
            var c = new RogueBattleCapture(peakEnemy, enemyAlive, peakParty, partyAlive, leadRemainingHp);
            lock (s_sampleLock) Volatile.Write(ref s_capture, c);
            return c;
        }
        catch { return null; }
    }
}
