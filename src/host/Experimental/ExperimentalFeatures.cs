namespace MetalMax3.Experimental;

/// <summary>启动前固定需要重启的设置。即时设置在启动器和游戏中都可以更新。</summary>
internal sealed class ExperimentalFeatures
{
    private readonly bool _tankMenuY;
    private readonly bool _vehiclePassengers;

    public ExperimentalFeatures(HostSettings settings)
    {
        _tankMenuY = settings.TankMenuYSwitch;
        _vehiclePassengers = settings.VehiclePassengers;
        ApplyLiveSettings(settings);
    }

    public void Install(string? romHash, Func<bool>? inBattle = null)
    {
        EncounterRate.Install();
        EnemyHp.Install();
        NTRModern.VehiclePassengerHooks.Enabled = _vehiclePassengers &&
            inBattle != null && romHash is (RomVersions.ChineseMerged or RomVersions.ChineseBase);
        if (NTRModern.VehiclePassengerHooks.Enabled && inBattle != null)
        {
            VehiclePassengerCombat.Install(inBattle);
            VehiclePassengerField.Install(inBattle);
        }
        if (_tankMenuY) TankMenuSwitch.Install(romHash);
    }

    public static void ApplyLiveSettings(HostSettings settings)
    {
        EncounterRate.Enabled = settings.EncounterRateOpt;
    }
}
