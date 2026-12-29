namespace MetalMax3.Experimental.BattleDebug;

/// <summary>
/// 战斗调试选项的统一入口：把宿主设置同步给 ARM9 钩子，并处理联机禁用。
/// </summary>
internal static class BattleDebugOptions
{
    /// <summary>
    /// 敌人入场 HP 的上限。游戏里敌人 HP 用 u16 存（战斗对象 +0x48/+0x4A），
    /// 超过原生上限的敌人使用独立的扩展血量。
    /// </summary>
#if !MM3_ANDROID
    public const int MaxHpOverride = HostSettings.MaxEnemyHpOverride;
#else
    public const int MaxHpOverride = 65535;
#endif

    /// <summary>敌方伤害倍率的取值范围（1 = 原版）。</summary>
    public const int MinDamageMultiplier = 1;

    /// <summary>敌方伤害倍率的取值范围（1 = 原版）。</summary>
    public const int MaxDamageMultiplier = 5;

    /// <summary>
    /// 诊断开关：设 <c>MM3_BATTLE_DEBUG_TRACE=1</c> 才会往日志里写战斗调试细节。
    /// 默认关闭，正常游玩时不会产生任何额外日志。
    /// </summary>
    internal static readonly bool TraceEnabled =
        Environment.GetEnvironmentVariable("MM3_BATTLE_DEBUG_TRACE") is "1" or "true" or "TRUE";

    /// <summary>
    /// 把设置同步到 ARM9 钩子。<paramref name="multiplayerActive"/> 为真时全部强制关闭：
    /// 联机时任何一端改数值都会造成状态不一致，因此与金手指一样整体跳过。
    /// </summary>
#if !MM3_ANDROID
    public static void ApplyLiveSettings(HostSettings settings, bool multiplayerActive)
    {
        ApplyLiveSettings(settings.EnemyHpOverride, settings.EnemyDamageMultiplier, multiplayerActive);
        EnemyEntryStats.Configure(settings, multiplayerActive);
    }
#endif

    /// <summary>
    /// 平台无关重载（Android 宿主没有桌面端的 HostSettings，直接传数值）：
    /// 把设置同步到 ARM9 钩子；<paramref name="multiplayerActive"/> 为真时两项都强制关闭。
    /// </summary>
    public static void ApplyLiveSettings(int enemyHpOverride, int enemyDamageMultiplier, bool multiplayerActive)
    {
        EnemyHpOverride.OverrideHp = multiplayerActive
            ? 0
            : Math.Clamp(enemyHpOverride, 0, MaxHpOverride);
        EnemyDamageMultiplier.Multiplier = multiplayerActive
            ? 1
            : Math.Clamp(enemyDamageMultiplier, MinDamageMultiplier, MaxDamageMultiplier);
    }

    /// <summary>诊断用：战斗中每隔若干帧把战斗对象表整张打一次。</summary>
    private static int s_dumpCounter;

    /// <summary>
    /// 诊断用：战斗状态机每帧都会调到这里，借此定期转储战斗对象表，
    /// 用来确认「人类 / 战车」的槽位布局，以及敌人 HP 是否真的保持在设定值。
    /// </summary>
    public static void TickBattleDump()
    {
        if (!TraceEnabled) return;
        if (++s_dumpCounter % 180 != 0) return;
        GameLogger.Info("BATTLEDBG", $"table {BattleSlots.DumpTable()}");
    }
}
