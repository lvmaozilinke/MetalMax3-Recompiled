using MetalMax3.Experimental.EncounterLure;
using MetalMax3.Ui;
using MetalMax3.Features.NpcDialog;

namespace MetalMax3.Experimental;

/// <summary>启动前固定需要重启的设置。即时设置在启动器和游戏中都可以更新。</summary>
internal sealed class ExperimentalFeatures
{
    [Flags]
    private enum DialogueMode
    {
        Ordinary = 1,
        ConfirmAndClearOrRetain = 2,
        Choices = 4,
        Story = 8,
        ConfirmAndClose = 16,
        NoFinalWait = 32,
        TimedBody = 64,
        AppendedBody = 128,
        StoryTypewriter = 256,
        AlternateStory = 512,
        InteractiveStory = 1024,
        MultilineBody = 2048,
        CenteredBody = 4096,
        IndexedChoices = 8192,
    }

    private readonly HostSettings _settings;
    private readonly bool _subjobs, _subjobDedup, _trial;
    private readonly bool _tankMenuY;
    private readonly bool _rmiWindowed;
    private readonly bool _rmiWindowedDebug;
    private readonly bool _vehiclePassengers;
    private readonly bool _allowDogVehicle;
    private readonly int[] _vehicleSeatLimits = new int[15];
    private static bool s_battleAttackMemorySupported;
    private static bool s_battleTransformControlSupported;

    public ExperimentalFeatures(HostSettings settings)
    {
        _settings = settings;
        _subjobs = settings.Subjobs;
        _subjobDedup = settings.SubjobDedup;
        _trial = !settings.SubjobsConfigured && Environment.GetEnvironmentVariable("MM3_SOLDIER_TRIAL") == "1";
        _tankMenuY = settings.TankMenuYSwitch;
        _rmiWindowed = settings.RmiWindowed;
        _rmiWindowedDebug = settings.RmiWindowedDebug;
        _vehiclePassengers = settings.VehiclePassengers;
        _allowDogVehicle = settings.AllowDogVehicle;
        Array.Copy(settings.VehicleSeatLimits, _vehicleSeatLimits, Math.Min(_vehicleSeatLimits.Length, settings.VehicleSeatLimits.Length));
        ApplyLiveSettings(settings);
    }

    private static int s_armWatchCount;

    private static void InstallArmWatch()
    {
        string? spec = Environment.GetEnvironmentVariable("MM3_ARM9_WATCH");
        if (string.IsNullOrWhiteSpace(spec)) return;
        string[] parts = spec.Split('-', 2);
        if (!uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint start)) return;
        uint end = parts.Length > 1 && uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint e) ? e : start + 4;
        NTRModern.ARM9.Memory.WatchStart = start;
        NTRModern.ARM9.Memory.WatchEnd = end;
        var lastWord = new System.Collections.Concurrent.ConcurrentDictionary<uint, uint>();
        NTRModern.ARM9.Memory.WatchCallback = (kind, addr, val, size) =>
        {
            uint key = addr & ~3u;
            uint mask = size == 4 ? 0xFFFFFFFFu : size == 2 ? 0xFFFFu : 0xFFu;
            int shift = size == 4 ? 0 : (int)(addr - key) * 8;
            uint old = lastWord.TryGetValue(key, out uint lw) ? lw : 0;
            uint cur = (old & ~(mask << shift)) | ((val & mask) << shift);
            if (cur == old) return;
            lastWord[key] = cur;
            int n = Interlocked.Increment(ref s_armWatchCount);
            if (n <= 600)
                Console.Error.WriteLine($"[ARM9WATCH] #{n} {kind}{size} 0x{addr:X8} = 0x{val:X} (word 0x{cur:X8}) pc=0x{LibRecomp.ARM9.Recomp.LastPC:X8}");
        };
        if (Environment.GetEnvironmentVariable("MM3_ARM9_WATCH_READ") == "1")
        {
            uint lastPc = 0;
            int n = 0;
            NTRModern.ARM9.Memory.ReadWatchCallback = (kind, addr, val, size) =>
            {
                ushort peek = NTRModern.ARM9.Memory.Peek<ushort>(addr & ~1u);
                if (peek == 0) return;
                uint pc = LibRecomp.ARM9.Recomp.LastPC;
                if (pc == lastPc) return;
                lastPc = pc;
                if (Interlocked.Increment(ref n) <= 300)
                    Console.Error.WriteLine($"[ARM9WATCH-R] {kind}{size} 0x{addr:X8} peek={peek} pc=0x{pc:X8}");
            };
        }
        Console.Error.WriteLine($"[ARM9WATCH] watching 0x{start:X8}-0x{end:X8}");
    }

    public void Install(string? romHash, Func<bool>? inBattle = null)
    {
        if (romHash == RomVersions.ChineseMerged) SoldierTrial.InstallLevelText();
        BattleIntroWait.Install(romHash);
        BattleTempo.Install(romHash, inBattle);
        NativeUiTest.Install();
        NativeTextProbe.Install(romHash);
        bool glyphDebug = _settings.NpcDialogueGlyphDebug &&
            romHash is (RomVersions.ChineseMerged or RomVersions.ChineseBase);
        var disabledModes = (DialogueMode)_settings.DisabledNpcDialogueModes;
        if (_rmiWindowed) NativeNpcDialogue.Install(romHash, _rmiWindowedDebug, glyphDebug,
            ordinary: !disabledModes.HasFlag(DialogueMode.Ordinary),
            scriptBody: !disabledModes.HasFlag(DialogueMode.ConfirmAndClearOrRetain),
            confirmAndClose: !disabledModes.HasFlag(DialogueMode.ConfirmAndClose),
            noFinalWait: !disabledModes.HasFlag(DialogueMode.NoFinalWait),
            timedBody: !disabledModes.HasFlag(DialogueMode.TimedBody),
            appendedBody: !disabledModes.HasFlag(DialogueMode.AppendedBody));
        bool story = !disabledModes.HasFlag(DialogueMode.Story);
        if (_rmiWindowed && story) NativeScriptDialogue.Install(romHash, _rmiWindowedDebug,
            interactive: !disabledModes.HasFlag(DialogueMode.InteractiveStory),
            typewriter: !disabledModes.HasFlag(DialogueMode.StoryTypewriter),
            alternate: !disabledModes.HasFlag(DialogueMode.AlternateStory));
        if (_rmiWindowed && !disabledModes.HasFlag(DialogueMode.Choices)) NativeNpcChoices.Install(romHash, _rmiWindowedDebug);
        if (_rmiWindowed) ConfiguredNpcDialogs.Install(romHash, _rmiWindowedDebug);
        StampShopDialog.Install(romHash, _rmiWindowed, _rmiWindowedDebug);
        // 自动扫描并安装所有标了 [UiModule] 的功能包（出售窗口等），新增功能不再改这里。
        UiModuleRegistry.InstallAll(new UiModuleContext(romHash, _rmiWindowedDebug, _settings));
        NativeNpcChoices.InstallTracking(_rmiWindowedDebug);
        if (romHash == RomVersions.ChineseMerged && (DeveloperTools.Enabled || Environment.GetCommandLineArgs().Contains("--inspect-npc")))
            DialogueEvents.NpcInspector.Install();
        if (romHash == RomVersions.ChineseMerged && DeveloperTools.Enabled) DeveloperTools.InstallLimits();
        // 在通用 RmlUi 选择器外层匹配猎人扩展。仅命中完整指纹时消费菜单，否则转交原选择器。
        if (romHash == RomVersions.ChineseMerged)
            DialogueEvents.HunterOffice.Install();
        if (romHash == RomVersions.ChineseMerged && DeveloperTools.Enabled) DialogueEvents.CustomNpcRegistry.Install();
        bool supportedRom = romHash is RomVersions.ChineseMerged or RomVersions.ChineseBase;
        if (supportedRom && (_rmiWindowed || _rmiWindowedDebug))
        {
            NativeSpecialDialogue.Install(_rmiWindowedDebug,
                _rmiWindowed && !disabledModes.HasFlag(DialogueMode.MultilineBody),
                _rmiWindowed && !disabledModes.HasFlag(DialogueMode.CenteredBody));
            NativeIndexedChoices.Install(_rmiWindowed && !disabledModes.HasFlag(DialogueMode.IndexedChoices), _rmiWindowedDebug);
        }
        if (glyphDebug) NativeDialogTrace.InstallGlyphs();
        // 调试钩子最后安装，原版与已接管的对话、选择结果都能记录。
        if (_rmiWindowedDebug) NativeDialogTrace.Install(romHash, _rmiWindowed,
            choicesEnabled: !disabledModes.HasFlag(DialogueMode.Choices),
            storyEnabled: story);
        MetalMax3.NativeGame.NativeEncounterLauncher.Reset();
        if (supportedRom) MetalMax3.NativeGame.NativeEncounterLauncher.Install();
        bool guideEncounter = supportedRom &&
            Environment.GetEnvironmentVariable("MM3_GUIDE_ENCOUNTER") != "0";
        if (guideEncounter) GuideEncounter.Install();
        if (Environment.GetEnvironmentVariable("MM3_ENC_PROBE") == "1")
            EncounterProbe.Install(guideEncounter);
        InstallArmWatch();
        EncounterRate.Install();
        EnemyHp.Install();
        // 单敌初始化时缩放属性，伤害倍率在结算时独立处理；保留 EnemyHpOverride 供肉鸽模式动态层数血量缩放使用。
        BattleDebug.EnemyEntryStats.Install();
        BattleDebug.EnemyHpOverride.Install();
        BattleDebug.EnemyDamageMultiplier.Install();
        NTRModern.VehiclePassengerHooks.Enabled = _vehiclePassengers &&
            inBattle != null && romHash is (RomVersions.ChineseMerged or RomVersions.ChineseBase);
        // 各车座位上限：按配置写入（重启生效），摩托固定 1 席、其余裁剪到 1..4。
        NTRModern.VehiclePassengerHooks.SetSeatLimits(_vehicleSeatLimits);
        // 狗行开关跟随共乘开关：关掉共乘时乘降菜单退回原版 5 行布局。
        NTRModern.VehicleDogRowHooks.Enabled = NTRModern.VehiclePassengerHooks.Enabled;
        NTRModern.VehicleDogRowHooks.AllowDogVehicle = _allowDogVehicle;
        // 联机 PvP 共乘对称适配与 0x020A22B1 防崩溃守卫始终安装，不受本地开关影响。
        if (supportedRom && inBattle != null)
            VehiclePassengerCombat.Install(inBattle);
        if (NTRModern.VehiclePassengerHooks.Enabled && inBattle != null)
        {
            // 狗座位：乘降菜单里的狗行写入内存，这里只负责每帧复核（车上没人就回步行）。
            VehicleDogSeat.Install(inBattle);
            // 狗行：把乘降面板扩成 6 个行元素，第 4 位插入狗行。
            VehicleDogRow.Install();
            VehiclePassengerField.Install(inBattle);
        }
        if (_tankMenuY) TankMenuSwitch.Install(romHash);
        if (supportedRom) TankReplaceConfirm.Install();
        s_battleAttackMemorySupported = romHash is RomVersions.ChineseMerged or RomVersions.ChineseBase;
        s_battleTransformControlSupported = s_battleAttackMemorySupported;
        BattleActorHighlight.Supported = s_battleAttackMemorySupported;
        if (s_battleAttackMemorySupported) BattleCommandBar.Install();
        if (s_battleAttackMemorySupported && BattleAttackMemory.Mode != 0)
            BattleAttackMemory.Install();
        if (s_battleTransformControlSupported)
            BattleTransformControl.Install();
        if (romHash == RomVersions.ChineseMerged &&
            (_subjobs || _trial))
            SoldierTrial.Install(_subjobs, _subjobDedup);
        if (romHash == RomVersions.ChineseMerged)
        {
            SoldierTrial.InstallNativeRecords();
            SoldierTrial.InstallEffectPacks();
        }
        if (romHash == RomVersions.ChineseMerged) BattleSettlement.Install();
        if (romHash == RomVersions.ChineseMerged && _settings.NgDifficulty) NgDifficulty.Install();
        if (romHash == RomVersions.ChineseMerged && _settings.ScrapTransfer) ScrapTransfer.Install();
    }

    /// <param name="settings">当前宿主设置。</param>
    /// <param name="multiplayerActive">联机中时，战斗调试两个开关都会被强制关闭。</param>
    public static void ApplyLiveSettings(HostSettings settings, bool multiplayerActive = false)
    {
        SoldierTrial.Multiplayer = multiplayerActive;
        ScrapTransfer.Multiplayer = multiplayerActive;
        GuideEncounter.CatalogEnabled = settings.GuideEncounter;
        GuideEncounter.BountyEnabled = settings.BountyEncounter;
        TankReplaceConfirm.Enabled = settings.TankReplaceConfirm;
        GuideEncounter.MixNeighbors = settings.GuideEncounterMixNeighbors;
        GuideEncounter.MaxCatalogEnemies = Math.Clamp(settings.GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
        EncounterRate.Enabled = settings.EncounterRateOpt;
        BattleCommandBar.Enabled = !multiplayerActive && settings.BattleCommands;
        BattleAttackMemory.Mode = multiplayerActive ? 0 : settings.BattleAttackMemoryMode;
        BattleSettlement.Enabled = !multiplayerActive && settings.BattleSettlement;
        BattleTempo.ActionGap = multiplayerActive ? 1 : settings.BattleActionGap;
        BattleTempo.AnimationSpeed = multiplayerActive ? 1 : settings.BattleAnimationSpeed;
        BattleTempo.MessageSpeed = multiplayerActive ? 1 : settings.BattleMessageSpeed;
        // 首次启用时才安装钩子；关闭时保留原来的执行路径。
        if (s_battleAttackMemorySupported && BattleAttackMemory.Mode != 0)
            BattleAttackMemory.Install();
        NTRModern.BattleBikeSkills.Enabled = !multiplayerActive && s_battleAttackMemorySupported && settings.BattleBikeSkills;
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
