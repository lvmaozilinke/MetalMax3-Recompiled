using MetalMax3.Experimental;

namespace MetalMax3;

internal static unsafe partial class Program
{
    internal static long GameFrame => MetalMax3.Android.AndroidHost.GameFrame;

    /// <summary>
    /// 安卓端补齐的战斗视觉状态复位入口（供 <see cref="WanNativeBattleDriver"/> 跨局清理使用）。
    /// 与桌面端 Program.ResetBattleVisualState 保持一致。
    /// </summary>
    internal static void ResetBattleVisualState()
    {
        Volatile.Write(ref s_inBattle, false);
        Volatile.Write(ref s_suppressBattleHud, false);
        NTRModern.ARM9.EnemyHealth.Clear();
        VehiclePassengerCombat.ResetTransfers();
        VehiclePassengerCombat.ResetPvpOpponentSeats();
        BattleAttackMemory.ResetBattle();
        BattleCommandBar.Reset();
    }
}
