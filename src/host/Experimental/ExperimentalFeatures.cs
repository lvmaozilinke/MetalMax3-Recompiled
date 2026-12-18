namespace MetalMax3.Experimental;

/// <summary>启动前固定需要重启的设置。即时设置在启动器和游戏中都可以更新。</summary>
internal sealed class ExperimentalFeatures
{
    private readonly bool _tankMenuY;

    public ExperimentalFeatures(HostSettings settings)
    {
        _tankMenuY = settings.TankMenuYSwitch;
        ApplyLiveSettings(settings);
    }

    public void Install(string? romHash)
    {
        EncounterRate.Install();
        EnemyHp.Install();
        if (_tankMenuY) TankMenuSwitch.Install(romHash);
    }

    public static void ApplyLiveSettings(HostSettings settings)
    {
        EncounterRate.Enabled = settings.EncounterRateOpt;
    }
}
