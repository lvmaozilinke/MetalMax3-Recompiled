namespace MetalMax3.Experimental;

/// <summary>启动前固定需要重启的设置。即时设置在启动器和游戏中都可以更新。</summary>
internal sealed class ExperimentalFeatures
{
    private readonly bool _tankMenuY;
    private readonly bool _vehiclePassengers;
    private readonly bool _allowDogVehicle;
    private readonly int[] _vehicleSeatLimits = new int[15];
    private static bool s_battleAttackMemorySupported;
    private static bool s_battleTransformControlSupported;

    public ExperimentalFeatures(HostSettings settings)
    {
        _tankMenuY = settings.TankMenuYSwitch;
        _vehiclePassengers = settings.VehiclePassengers;
        _allowDogVehicle = settings.AllowDogVehicle;
        Array.Copy(settings.VehicleSeatLimits, _vehicleSeatLimits, Math.Min(_vehicleSeatLimits.Length, settings.VehicleSeatLimits.Length));
        ApplyLiveSettings(settings);
    }

    public void Install(string? romHash, Func<bool>? inBattle = null)
    {
        EncounterRate.Install();
        EnemyHp.Install();
        // 战斗调试:敌人入场 HP 覆盖 + 敌方伤害倍率。两个钩子都只在战斗结算时读写战斗对象表,
        // 开关关闭时完全不动内存,随时可装卸。
        BattleDebug.EnemyHpOverride.Install();
        BattleDebug.EnemyDamageMultiplier.Install();
        NTRModern.VehiclePassengerHooks.Enabled = _vehiclePassengers &&
            inBattle != null && romHash is (RomVersions.ChineseMerged or RomVersions.ChineseBase or RomVersions.Japanese or RomVersions.JapaneseMerged);
        // 各车座位上限：按配置写入（重启生效），摩托固定 1 席、其余裁剪到 1..4。
        Console.Error.WriteLine($"[VEHICLE] hash={romHash ?? "(null)"} requested={_vehiclePassengers} enabled={NTRModern.VehiclePassengerHooks.Enabled}");
        NTRModern.VehiclePassengerHooks.SetSeatLimits(_vehicleSeatLimits);
        // 狗行开关跟随共乘开关：关掉共乘时乘降菜单退回原版 5 行布局。
        NTRModern.VehicleDogRowHooks.Enabled = NTRModern.VehiclePassengerHooks.Enabled;
        NTRModern.VehicleDogRowHooks.AllowDogVehicle = _allowDogVehicle;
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
        s_battleAttackMemorySupported = romHash is RomVersions.ChineseMerged or RomVersions.ChineseBase;
        s_battleTransformControlSupported = s_battleAttackMemorySupported;
        if (s_battleAttackMemorySupported && BattleAttackMemory.Mode != 0)
            BattleAttackMemory.Install();
        if (s_battleTransformControlSupported)
            BattleTransformControl.Install();
    }

    /// <param name="settings">当前宿主设置。</param>
    /// <param name="multiplayerActive">联机中时，战斗调试两个开关都会被强制关闭。</param>
    public static void ApplyLiveSettings(HostSettings settings, bool multiplayerActive = false)
    {
        EncounterRate.Enabled = settings.EncounterRateOpt;
        BattleAttackMemory.Mode = multiplayerActive ? 0 : settings.BattleAttackMemoryMode;
        // 首次启用时才安装钩子；关闭时保留原来的执行路径。
        if (s_battleAttackMemorySupported && BattleAttackMemory.Mode != 0)
            BattleAttackMemory.Install();
        // 变身优化：每帧维持变身角色的可控状态、武器清空和「解除变身」技能。
        BattleTransformControl.Enabled = !multiplayerActive && s_battleTransformControlSupported && settings.BattleTransformControl;
        BattleTransformControl.AutoRelease = settings.BattleTransformAutoRelease;
        BattleTransformControl.ReleaseHpPercent = settings.BattleTransformReleaseHpPercent;
        BattleTransformControl.RoarArmorPercent = settings.BattleRoarArmorPercent;
        BattleTransformControl.RoarExtraActionPercent = settings.BattleRoarExtraActionPercent;
        BattleTransformControl.SteelClawDamagePercent = settings.BattleSteelClawDamagePercent;
        BattleTransformControl.AtSlashDamagePercent = settings.BattleAtSlashDamagePercent;
        BattleTransformControl.HunterKillerDamagePercent = settings.BattleHunterKillerDamagePercent;
        BattleTransformControl.Update();
        BattleDebug.BattleDebugOptions.ApplyLiveSettings(settings, multiplayerActive);
    }
}
