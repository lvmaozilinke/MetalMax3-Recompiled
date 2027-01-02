namespace MetalMax3;

/// <summary>
/// Android 端最小化 HostSettings 兼容层，仅供共享 UI 模块（UiModuleRegistry / NgDifficulty /
/// ChassisRestoration / StampShopSell / StorageDeposit）使用。值从 AndroidSettings 同步。
/// </summary>
internal sealed class HostSettings
{
    internal const int MaxEnemyHpPct = 999999900;
    internal const int MaxEnemyStatPct = 6553500;

    public bool RmiWindowed { get; set; }
    public bool RmiWindowedDebug { get; set; }
    public bool StampShopSellUi { get; set; } = true;
    public bool StampShopSellUiDebug { get; set; }
    public bool NgDifficulty { get; set; } = true;

    internal static HostSettings FromAndroid(MetalMax3.Android.AndroidSettings s) => new()
    {
        RmiWindowed = s.RmiWindowed,
        RmiWindowedDebug = s.RmiWindowedDebug,
        StampShopSellUi = s.StampShopSellUi,
        StampShopSellUiDebug = s.StampShopSellUiDebug,
        NgDifficulty = s.NgDifficulty,
    };
}
