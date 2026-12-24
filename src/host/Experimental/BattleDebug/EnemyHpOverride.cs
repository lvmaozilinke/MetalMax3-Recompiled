using LibRecomp;
using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental.BattleDebug;

/// <summary>
/// 战斗调试 · 敌人入场 HP 覆盖。
/// <para>
/// 敌人战斗对象由 <c>FUN_02095720</c>（战斗开场/场景建立）创建：函数返回后，
/// 敌方槽位 7..16 的「当前 HP」（战斗对象 +0x48）与「最大 HP」（+0x4A）已经写好。
/// 我们在这个时机统一改写这两个字段，因此之后入场的敌人同样会被覆盖。
/// </para>
/// <para>
/// 另一个入口 <c>FUN_020882B4</c>（战斗槽组初始化）负责初始化我方队伍，
/// 但部分战斗会用 <c>FUN_020882B4(7, …)</c> 这条敌方分支补充敌人，两个钩子都保留。
/// 读入战斗中的即时存档不会重新执行初始化，快照里的血量会原样保留。
/// </para>
/// </summary>
internal static class EnemyHpOverride
{
    /// <summary>UI 线程写入、ARM9 线程读取。0 = 关闭，其它值 = 入场后统一设置的 HP。</summary>
    internal static volatile int OverrideHp;

    /// <summary>肉鸽模式动态层数缩放目标 HP（以本场最高原版 MaxHp 敌人为基准按比例缩放）。0 = 关闭。</summary>
    internal static volatile int RoguelikeTargetHp;

    /// <summary>肉鸽赏金首逃跑后的残余当前 HP，开战时继承到主槽位（不缩小 MaxHp）。0 = 关闭。</summary>
    internal static volatile int RoguelikeInitialHp;

    /// <summary>当前战斗中已被缩放过的敌方槽位（7..16）位掩码，防止增援触发时把受伤敌人回满血。</summary>
    private static uint s_scaledEnemyMask;

    public static void Install()
    {
        var originalScene = F.Patches.FUN_02095720;
        F.Patches.FUN_02095720 = ctx =>
        {
            originalScene(ctx);
            if (Recomp.IsUnwinding) return;
            s_scaledEnemyMask = 0;
            ApplyToAllEnemies(isBattleStart: true);
        };

        var originalInit = F.Patches.FUN_020882B4;
        F.Patches.FUN_020882B4 = ctx =>
        {
            originalInit(ctx);
            if (Recomp.IsUnwinding) return;
            ApplyToAllEnemies(isBattleStart: false);
        };
    }

    /// <summary>把当前在场的敌人（槽位 7..16）的当前 HP 与最大 HP 一起改成设定值，或按肉鸽目标 HP 比例缩放。</summary>
    private static void ApplyToAllEnemies(bool isBattleStart)
    {
        int hp = OverrideHp;
        if (hp > 0)
        {
            ushort value = (ushort)Math.Clamp(hp, 1, ushort.MaxValue);
            bool any = false;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                // 怪物编号为 -1 说明这一格没有敌人（初始化时被跳过）；
                // +0x6 非 0 才表示敌人已经在场。
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                Memory.Poke<ushort>(entry + BattleSlots.CurrentHpOffset) = value;
                Memory.Poke<ushort>(entry + BattleSlots.MaxHpOffset) = value;
                if (BattleDebugOptions.TraceEnabled)
                {
                    GameLogger.Info("BATTLEDBG", $"hp override slot={slot} hp={value}");
                }
                any = true;
            }
            if (any && BattleDebugOptions.TraceEnabled)
            {
                GameLogger.Info("BATTLEDBG", $"table after override {BattleSlots.DumpTable()}");
            }
            return;
        }

#if MM3_ANDROID
        return;
#else
        if (!MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession) return;
#endif
        int targetHp = RoguelikeTargetHp;
        if (targetHp <= 0) return;

        if (isBattleStart)
        {
            int maxNativeHp = 0;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                int nativeMax = Memory.Peek<ushort>(entry + BattleSlots.MaxHpOffset);
                if (nativeMax > maxNativeHp) maxNativeHp = nativeMax;
            }
            if (maxNativeHp <= 0) return;

            double ratio = (double)targetHp / maxNativeHp;
            int leadSlot = -1;
            for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
            {
                uint entry = BattleSlots.Entry(slot);
                if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
                if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
                int nativeMax = Math.Max(1, (int)Memory.Peek<ushort>(entry + BattleSlots.MaxHpOffset));
                ushort scaled = (ushort)Math.Clamp((int)Math.Round(nativeMax * ratio), 1, ushort.MaxValue);
                Memory.Poke<ushort>(entry + BattleSlots.CurrentHpOffset) = scaled;
                Memory.Poke<ushort>(entry + BattleSlots.MaxHpOffset) = scaled;
                if (RoguelikeInitialHp > 0 && leadSlot < 0 && nativeMax == maxNativeHp)
                {
                    leadSlot = (int)slot;
                    int inherited = Math.Clamp(RoguelikeInitialHp, 1, (int)scaled);
                    Memory.Poke<ushort>(entry + BattleSlots.CurrentHpOffset) = (ushort)inherited;
                }
                s_scaledEnemyMask |= 1u << (int)(slot - BattleSlots.FirstEnemySlot);
            }
            return;
        }

        // 中途增援：仅缩放尚未处理过的新敌方槽位，绝不把已受伤的敌人回满血，且上限不超过 targetHp。
        for (uint slot = BattleSlots.FirstEnemySlot; slot <= BattleSlots.LastEnemySlot; slot++)
        {
            uint bit = 1u << (int)(slot - BattleSlots.FirstEnemySlot);
            if ((s_scaledEnemyMask & bit) != 0) continue;
            uint entry = BattleSlots.Entry(slot);
            if ((short)Memory.Peek<ushort>(entry + BattleSlots.MonsterIndexOffset) == -1) continue;
            if (Memory.Peek<byte>(entry + BattleSlots.ActiveFlagOffset) == 0) continue;
            int nativeMax = Math.Max(1, (int)Memory.Peek<ushort>(entry + BattleSlots.MaxHpOffset));
            if (nativeMax > targetHp)
            {
                ushort capped = (ushort)Math.Clamp(targetHp, 1, ushort.MaxValue);
                Memory.Poke<ushort>(entry + BattleSlots.CurrentHpOffset) = capped;
                Memory.Poke<ushort>(entry + BattleSlots.MaxHpOffset) = capped;
            }
            s_scaledEnemyMask |= bit;
        }
    }
}
