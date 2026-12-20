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
        // 狗行开关跟随共乘开关：关掉共乘时乘降菜单退回原版 5 行布局。
        NTRModern.VehicleDogRowHooks.Enabled = NTRModern.VehiclePassengerHooks.Enabled;
        if (NTRModern.VehiclePassengerHooks.Enabled && inBattle != null)
        {
            // 狗座位：乘降菜单里的狗行写入内存，这里只负责每帧复核（车上没人就回步行）。
            VehicleDogSeat.Install(inBattle);
            // 狗行：把乘降面板扩成 6 个行元素，第 4 位插入狗行。
            VehicleDogRow.Install();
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
