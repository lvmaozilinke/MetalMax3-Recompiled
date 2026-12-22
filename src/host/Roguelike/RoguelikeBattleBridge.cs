using System.Runtime.CompilerServices;
using MetalMax3.Experimental.BattleDebug;
using MetalMax3.NativeGame;
using LibRecomp;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
using Recomp = LibRecomp.ARM9.Recomp;

namespace MetalMax3.Roguelike;

/// <summary>
/// 肉鸽战斗桥。UI 线程调用 TryStartBattle / Tick；ARM9 线程只读取不可变的 RogueBattlePlan 快照。
/// 职责：
///   1. 用 NativeEncounterLauncher 把肉鸽生成的敌群注入原版遇敌；
///   2. 战斗场景建立后校验敌人编号，并施加开场炮击（直接削当前 HP，至少留 1）；
///   3. 敌方攻击我方时通过 FUN_0208A268 外层包装提供额外装甲减伤；
///   4. 终局清理前采样双方存活，供 UI 线程结算胜负。
/// </summary>
internal static class RoguelikeBattleBridge
{
    private static RogueBattlePlan? s_activePlan;
    private static RogueBattleCapture? s_capture;
    private static long s_requestTick;
    private static int s_bombardDealt;
    private static int s_installTries;
    private static volatile bool s_installed;
    private static bool s_battleReady;
    private static readonly object s_sampleLock = new();
    private static int s_lastEnemyTotal;
    private static int s_lastEnemyAlive;
    private static int s_lastPartyTotal;
    private static int s_lastPartyAlive;
    private static int s_initialEnemyTotal;
    private static bool s_hasSample;
    private static bool s_sampleErrorLogged;

    internal static bool HasActivePlan => Volatile.Read(ref s_activePlan) != null;

    /// <summary>遇敌请求是否仍在队列里、尚未被原版流程取走。取走后无法安全撤回。</summary>
    internal static bool HasPendingRequest => NativeEncounterLauncher.HasPending;

    internal static long WaitingMilliseconds
    {
        get
        {
            long start = Volatile.Read(ref s_requestTick);
            return start <= 0 ? 0 : Math.Max(0, Environment.TickCount64 - start);
        }
    }

    internal static void Install()
    {
        if (s_installed) return;
        try
        {
            InstallCore();
            s_installed = true;
            GameLogger.Info("ROGUELIKE", "战斗桥已安装（遇敌注入外层包装 / 开场炮击 / 装甲减伤 / 终局采样）。");
        }
        catch (Exception ex)
        {
            s_installTries++;
            GameLogger.Error("ROGUELIKE", $"战斗桥安装失败（第 {s_installTries} 次）：{ex.Message}", ex);
        }
    }

    private static void InstallCore()
    {
        var originalScene = F.Patches.FUN_02095720;
        F.Patches.FUN_02095720 = ctx =>
        {
            RogueBattlePlan? plan = Volatile.Read(ref s_activePlan);
            originalScene(ctx);
            // 只有原版流程已经建立好战斗场景、且这次仍是我们调度的那份计划时才施加炮击。
            if (plan != null && !Recomp.IsUnwinding
                && ReferenceEquals(Volatile.Read(ref s_activePlan), plan))
                ApplyBombardment(plan);
        };

        var originalCleanup = F.Patches.FUN_020955B4;
        F.Patches.FUN_020955B4 = ctx =>
        {
            RogueBattlePlan? plan = Volatile.Read(ref s_activePlan);
            if (plan != null && !Recomp.IsUnwinding)
                CaptureBeforeCleanup(plan);
            originalCleanup(ctx);
        };

        // 战斗状态机每帧都会经过这里。原版在退出战斗前会先清空敌方槽位，
        // 因此必须在清理前持续记录“最后一个有效战斗帧”的双方存活数。
        var originalMachine = F.Patches.FUN_02092A80;
        F.Patches.FUN_02092A80 = ctx =>
        {
            if (!Recomp.IsUnwinding) SampleBattleState();
            originalMachine(ctx);
            if (!Recomp.IsUnwinding) SampleBattleState();
        };

        var originalDamage = F.Patches.FUN_0208A268;
        F.Patches.FUN_0208A268 = ctx =>
        {
            RogueBattlePlan? plan = Volatile.Read(ref s_activePlan);
            if (plan == null || plan.ArmorPercent <= 0 || Recomp.IsUnwinding || !IsEnemyAttackingParty())
            {
                originalDamage(ctx);
                if (!Recomp.IsUnwinding) SampleBattleState();
                return;
            }

            int armor = Math.Clamp(plan.ArmorPercent, 0, 90);
            uint victimSlot = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset);
            uint victimEntry = BattleSlots.Entry(victimSlot);
            int raw = Memory.Peek<int>(BattleSlots.BattleState + BattleSlots.DamageOffset);
            if (raw > 0)
            {
                // 路径 A：+0x30 已是即将结算的伤害，先按远征装甲减伤，再交给原版护甲/防御池流程。
                int scaled = Math.Max(1, raw * (100 - armor) / 100);
                Memory.Poke<int>(BattleSlots.BattleState + BattleSlots.DamageOffset) = scaled;
                originalDamage(ctx);
                if (!Recomp.IsUnwinding) SampleBattleState();
                return;
            }

            // 路径 B：伤害在函数内部算，返回后按实际掉血回补装甲减伤的比例。
            ushort hpBefore = Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset);
            originalDamage(ctx);
            if (Recomp.IsUnwinding) return;
            SampleBattleState();
            ushort hpAfter = Memory.Peek<ushort>(victimEntry + BattleSlots.CurrentHpOffset);
            if (hpAfter == 0 || hpAfter >= hpBefore) return;
            int loss = hpBefore - hpAfter;
            int healed = loss * armor / 100;
            if (healed <= 0) return;
            ushort maxHp = Memory.Peek<ushort>(victimEntry + BattleSlots.MaxHpOffset);
            int restored = (int)hpAfter + healed;
            if (maxHp > 0) restored = Math.Min(restored, maxHp);
            Memory.Poke<ushort>(victimEntry + BattleSlots.CurrentHpOffset) = (ushort)Math.Clamp(restored, 1, ushort.MaxValue);
        };
    }

    private static bool IsEnemyAttackingParty()
    {
        uint attacker = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.AttackerSlotOffset);
        if (!BattleSlots.IsEnemySlot(attacker)) return false;
        uint victim = Memory.Peek<uint>(BattleSlots.BattleState + BattleSlots.VictimSlotOffset);
        return BattleSlots.IsPartySlot(victim);
    }

    internal static bool TryStartBattle(RogueBattlePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (Volatile.Read(ref s_activePlan) != null) return false;
        var groups = new List<EncounterEnemy>();
        int total = 0;
        foreach (int[] group in plan.Groups)
        {
            if (group.Length < 2 || group[1] <= 0) continue;
            groups.Add(new EncounterEnemy(group[0], group[1]));
            total += group[1];
        }
        if (groups.Count == 0 || total > NativeEncounterLauncher.MaxVisibleEnemies)
        {
            GameLogger.Error("ROGUELIKE", $"无法出击：敌群为空或人数超限（total={total}）。");
            return false;
        }

        Volatile.Write(ref s_capture, null);
        Volatile.Write(ref s_bombardDealt, 0);
        ResetSamples();
        if (!NativeEncounterLauncher.TryRequest(groups.ToArray(), NativeEncounterLauncher.MaxVisibleEnemies))
        {
            GameLogger.Warn("ROGUELIKE", "NativeEncounterLauncher.TryRequest 返回 false（已有挂起请求或未安装）。");
            return false;
        }
        Volatile.Write(ref s_requestTick, Environment.TickCount64);
        Volatile.Write(ref s_activePlan, plan);
        return true;
    }

    internal static void CancelActive()
    {
        NativeEncounterLauncher.CancelPending();
        Volatile.Write(ref s_activePlan, null);
        Volatile.Write(ref s_capture, null);
        Volatile.Write(ref s_requestTick, 0);
        ResetSamples();
    }

    internal static void ResetActive()
    {
        Volatile.Write(ref s_activePlan, null);
        Volatile.Write(ref s_capture, null);
        Volatile.Write(ref s_requestTick, 0);
        Volatile.Write(ref s_bombardDealt, 0);
        ResetSamples();
    }

    internal static bool TryTakeResolution(out RogueBattlePlan? plan, out RogueBattleCapture? capture)
    {
        plan = Interlocked.Exchange(ref s_activePlan, null);
        capture = Interlocked.Exchange(ref s_capture, null);
        Volatile.Write(ref s_requestTick, 0);
        ResetSamples();
        return plan != null && capture != null;
    }

    private static void ResetSamples()
    {
        Volatile.Write(ref s_battleReady, false);
        lock (s_sampleLock)
        {
            s_lastEnemyTotal = 0;
            s_lastEnemyAlive = 0;
            s_lastPartyTotal = 0;
            s_lastPartyAlive = 0;
            s_initialEnemyTotal = 0;
            s_hasSample = false;
        }
    }

    /// <summary>
    /// 记录当前战斗帧的双方存活数。只在战斗场景已建立且敌方槽位仍有效时更新；
    /// 原版清理开始后槽位会被清空，此时保留最后一次有效采样供终局结算回退。
    /// </summary>
    internal static void SampleBattleState()
    {
        if (!Volatile.Read(ref s_battleReady) || Volatile.Read(ref s_activePlan) == null) return;
        try
        {
            int enemyTotal = 0, enemyAlive = 0, partyTotal = 0, partyAlive = 0;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                enemyTotal++;
                if (Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset) > 0) enemyAlive++;
            }
            if (enemyTotal <= 0) return;
            for (uint slot = 0; slot <= BattleSlots.LastPartySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                partyTotal++;
                if (Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset) > 0) partyAlive++;
            }
            lock (s_sampleLock)
            {
                if (s_initialEnemyTotal == 0) s_initialEnemyTotal = enemyTotal;
                s_lastEnemyTotal = enemyTotal;
                s_lastEnemyAlive = enemyAlive;
                s_lastPartyTotal = partyTotal;
                s_lastPartyAlive = partyAlive;
                s_hasSample = true;
            }
        }
        catch (Exception ex)
        {
            if (!s_sampleErrorLogged)
            {
                s_sampleErrorLogged = true;
                GameLogger.Error("ROGUELIKE", "战斗存活采样异常：" + ex.Message, ex);
            }
        }
    }

    private static bool ReadEnemySlots(out List<int> actualIds)
    {
        actualIds = new List<int>();
        for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
        {
            uint entry = BattleSlots.Entry(slot);
            if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
            if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
            actualIds.Add((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset));
        }
        return actualIds.Count > 0;
    }

    private static void ApplyBombardment(RogueBattlePlan plan)
    {
        try
        {
            if (Interlocked.Exchange(ref s_bombardDealt, 0) != 0) return;
            bool hasEnemies = ReadEnemySlots(out var actualIds);
            var expected = plan.EnemyIds;
            bool matches = hasEnemies && actualIds.Count > 0 && actualIds.All(expected.Contains) && actualIds.Count <= expected.Length;
            if (!matches)
            {
                // 不是我们调度的战斗：撤掉计划，交给 Tick 识别为外部战斗，绝不误改普通遭遇。
                // 同时撤回尚未被取走的请求，避免它在之后的某场普通遇敌里被意外消费。
                NativeEncounterLauncher.CancelPending();
                Volatile.Write(ref s_activePlan, null);
                GameLogger.Warn("ROGUELIKE", $"遇敌校验不一致，已放弃炮击。expected=[{string.Join(",", expected)}], actual=[{string.Join(",", actualIds)}]");
                return;
            }

            int damage = Math.Clamp(plan.BombardDamage, 0, 9999);
            Volatile.Write(ref s_battleReady, true);
            lock (s_sampleLock)
            {
                if (s_initialEnemyTotal == 0) s_initialEnemyTotal = actualIds.Count;
            }
            SampleBattleState();
            if (damage <= 0) return;
            int dealtTotal = 0;
            int hitCount = 0;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                ushort hp = Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset);
                if (hp <= 1) continue;
                int newHp = Math.Max(1, hp - damage);
                Memory.Poke<ushort>(entry + BattleSlots.CurrentHpOffset) = (ushort)newHp;
                dealtTotal += hp - newHp;
                hitCount++;
            }
            Volatile.Write(ref s_bombardDealt, dealtTotal);
            SampleBattleState();
            GameLogger.Info("ROGUELIKE", $"开场炮击：damage={damage}/敌, 命中={hitCount}, 合计削血={dealtTotal}, title={plan.Title}");
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "开场炮击异常：" + ex.Message, ex);
        }
    }

    private static void CaptureBeforeCleanup(RogueBattlePlan plan)
    {
        try
        {
            int enemyTotal = 0, enemyAlive = 0, partyTotal = 0, partyAlive = 0;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                ushort hp = Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset);
                enemyTotal++;
                if (hp > 0) enemyAlive++;
            }
            for (uint slot = 0; slot <= BattleSlots.LastPartySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                ushort hp = Memory.Peek<ushort>(entry + BattleSlots.CurrentHpOffset);
                partyTotal++;
                if (hp > 0) partyAlive++;
            }
            bool usedFallback = false;
            int initialEnemyTotal;
            lock (s_sampleLock)
            {
                initialEnemyTotal = s_initialEnemyTotal;
                if (s_hasSample && (enemyTotal == 0 || partyTotal == 0))
                {
                    if (partyTotal == 0)
                    {
                        partyTotal = s_lastPartyTotal;
                        partyAlive = s_lastPartyAlive;
                    }
                    if (enemyTotal == 0)
                    {
                        enemyTotal = s_lastEnemyTotal;
                        // 原版在终局清理前会先清空敌方槽位；此时若我方仍有存活，
                        // 说明敌人已被全歼，不能沿用上一帧“还有 1 个敌人”的旧采样。
                        enemyAlive = partyAlive > 0 ? 0 : s_lastEnemyAlive;
                    }
                    usedFallback = true;
                }
            }
            // 敌方槽位在死亡后会被原版清空；终局采样时不能把“剩余槽位数”当作总敌数。
            // 用战斗开场确认过的敌群总数作为分母，剩余存活数按当前槽位统计。
            if (initialEnemyTotal > 0)
            {
                enemyTotal = initialEnemyTotal;
                if (enemyTotal > 0 && enemyAlive > enemyTotal) enemyAlive = enemyTotal;
            }
            var capture = new RogueBattleCapture
            {
                EnemyAlive = enemyAlive,
                EnemyTotal = enemyTotal,
                PartyAlive = partyAlive,
                PartyTotal = partyTotal,
                BombardDamage = Volatile.Read(ref s_bombardDealt),
            };
            Volatile.Write(ref s_capture, capture);
            sbyte resultCode = Memory.Peek<sbyte>(BattleSlots.BattleState + 2);
            GameLogger.Info("ROGUELIKE", $"终局采样：enemyAlive={enemyAlive}/{enemyTotal}, partyAlive={partyAlive}/{partyTotal}, bombardDealt={capture.BombardDamage}, fallback={usedFallback}, resultCode={resultCode}");
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "终局采样异常：" + ex.Message, ex);
        }
    }
}
