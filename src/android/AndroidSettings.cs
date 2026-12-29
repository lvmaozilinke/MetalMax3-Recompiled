using MetalMax3.Experimental.EncounterLure;

namespace MetalMax3.Android;

/// <summary>
/// Minimal Android-side settings store (plan §8.1).
/// <para>
/// The desktop host uses <c>data/settings.ini</c> with a much larger schema (UI language, key bindings, PiP,
/// camera tweaks). Android keeps its own small <c>android.ini</c> in <c>filesDir</c> so the two can evolve
/// independently without a shared struct layout; the layout/filter/PiP values use the same encoding as the
/// desktop settings so they map straight onto <c>ScreenSizing</c>/<c>ViewOptions</c>.
/// </para>
/// </summary>
internal sealed class AndroidSettings
{
    /// <summary>
    /// 0=stacked, 1=top only, 2=bottom only, 3=auto 3D, 4=horizontal, 5=corner overlay.
    /// <para>
    /// Defaults to horizontal: phones are 16:9+ in landscape, and stacking two 256x192 screens leaves huge side
    /// bars, while side-by-side fills the panel much better. Cycle with the 布局 button.
    /// </para>
    /// </summary>
    public int Layout { get; set; } = 4;

    public bool SwapScreens { get; set; }

    public int MarginWidth { get; set; }

    /// <summary>0..12 (matches NDSRenderer.GraphicsFilter).</summary>
    public int Filter { get; set; }

    /// <summary>Top-screen post-filter strength (0..100).</summary>
    public int FilterStrength { get; set; } = 100;

    /// <summary>Bottom-screen independent filter (0..12, matches NDSRenderer.GraphicsFilter).</summary>
    public int BottomFilter { get; set; }

    /// <summary>Bottom-screen post-filter strength (0..100).</summary>
    public int BottomFilterStrength { get; set; } = 100;

    /// <summary>0=top-left, 1=top-right, 2=bottom-left, 3=bottom-right.</summary>
    public int PipCorner { get; set; }

    /// <summary>0..8, same table as the desktop PiP size setting.</summary>
    public int PipSize { get; set; } = 1;

    public bool PipPreferOutside { get; set; } = true;

    public bool BattleHudSplit { get; set; }

    /// <summary>Horizontal side-by-side split ratio (-150..150; 0 = equal, &lt;0 larger top, &gt;0 larger bottom).</summary>
    public int HorizontalSplit { get; set; }

    /// <summary>Vertical position of the smaller screen in horizontal split mode (0=top, 1=center, 2=bottom).</summary>
    public int HorizontalSmallPos { get; set; } = 1;

    /// <summary>
    /// Internal supersampling factor for the GPU rasterizer (1 = DS-native 256x192 per screen, 2 = 2x).
    /// The desktop default is driven by window size (up to 16x); a phone only needs a small factor. Defaults to 1
    /// because the fallback (-O0) shader path used by Adreno 6xx-class GPUs is pixel bound - 2x costs 4x the work
    /// for content that is only 256x192 to begin with.
    /// </summary>
    public int RenderScale { get; set; } = 1;

    /// <summary>
    /// 3D internal render scale (1..4): the compute rasterizer draws the 3D layer at 256*scale x 192*scale, which is
    /// what "4x / 1024x768 game resolution" means. Separate from <see cref="RenderScale"/> (the 2D composite
    /// supersampling factor) because they cost very different amounts and only this one affects 3D sharpness.
    /// </summary>
    public int RenderScale3D { get; set; } = 1;

    /// <summary>实验性 120FPS / 3D 帧间插值开关（默认关闭；某些场景会产生果冻感/黑块闪烁，可在设置中手动开启）。</summary>
    public bool Fps120Experimental { get; set; } = false;

    /// <summary>
    /// 游戏速度档位（索引到 <see cref="GameSpeedMultipliers"/>，默认 1 = 1x 原始速度）。
    /// 侧边抽屉切换后立即通过 <c>NTRModern.Video.SetSpeedMultiplier</c> 作用于帧节拍，并持久化到 android.ini。
    /// </summary>
    public int GameSpeed { get; set; } = 1;

    /// <summary>可选速度档位：0.5x 慢放、1x 原始、1.5x、2x、3x、4x 快进。</summary>
    public static readonly float[] GameSpeedMultipliers = [0.5f, 1.0f, 1.5f, 2.0f, 3.0f, 4.0f];

    public float GameSpeedMultiplier =>
        GameSpeedMultipliers[Math.Clamp(GameSpeed, 0, GameSpeedMultipliers.Length - 1)];

    public string GameSpeedLabel => $"{GameSpeedMultiplier:0.#}x";

    /// <summary>战斗 3D 高清背景材质包开关（重启后生效）。含高清素材包的整合包默认开启。</summary>
#if HD_PACK_DEFAULT
    public bool HdBattleBg { get; set; } = true;
#else
    public bool HdBattleBg { get; set; } = false;
#endif

    // ---- experimental features (persisted to android.ini so UI toggles survive restart) ------------------------
    public int FieldCameraDist { get; set; }
    public int BattleCameraZoom { get; set; }
    public bool TankMenuYSwitch { get; set; }
    public int EnemyHpScope { get; set; }
    public int EnemyHpStyle { get; set; }
    public bool EncounterRateOpt { get; set; }

    // ---- 1.9.2 主分支合并：战斗转场 / 图鉴与赏金首诱敌 / 攻击记忆 / 变身控制（与 PC 端默认值一致） ----
    /// <summary>遇敌转场样式（0..9；0=关闭，ToNative 时 +1 以兼容旧版原生 UI 的 0 占位）。</summary>
    public int BattleTransitionMode { get; set; } = 3;

    /// <summary>遇敌转场强度（1..100）。</summary>
    public int BattleTransitionStrength { get; set; } = 70;

    public bool GuideEncounter { get; set; } = true;

    public bool BountyEncounter { get; set; } = true;

    public bool GuideEncounterMixNeighbors { get; set; }

    public int GuideEncounterMaxEnemies { get; set; } = 1;

    /// <summary>0=关闭，1=快捷攻击记忆，2=手动展开也同步光标。</summary>
    public int BattleAttackMemoryMode { get; set; } = 1;

    public bool BattleTransformControl { get; set; } = true;

    public bool BattleTransformAutoRelease { get; set; }

    public int BattleTransformReleaseHpPercent { get; set; }

    public int BattleRoarArmorPercent { get; set; } = 100;

    public int BattleRoarExtraActionPercent { get; set; }

    public int BattleSteelClawDamagePercent { get; set; } = 100;

    public int BattleAtSlashDamagePercent { get; set; } = 100;

    public int BattleHunterKillerDamagePercent { get; set; } = 100;
    // ---- 金手指（与 PC 端 Settings.cs 同名同默认值；持久化到 android.ini 的 cheats.flags） ----
    /// <summary>
    /// 金手指 64 位位掩码（默认全关，仅 bit0..bit54 有效）。持久化到 <c>cheats.flags</c>（十进制 ulong，
    /// 兼容旧版 uint 值），联机激活时宿主绝不执行任何一条。
    /// </summary>
    public ulong CheatFlags { get; set; } = 0UL;

    /// <summary>
    /// 金手指有效位掩码：bit0..bit54（共 55 位），与 <c>settings_window.cpp</c> / <c>mm3_ui_api.h</c> 严格一致。
    /// bit41 = 按住 B 键行走立刻遇敌；bit42..44 = 经验倍率；bit45..47 = 金钱倍率；bit48..49 = 移动速度倍率。
    /// </summary>
    public const ulong CheatFlagsMask = 0x7FFFFF_FFFFFFFFUL;

    /// <summary>金手指高 32 位有效掩码（bit32..bit54 共 23 位）。</summary>
    public const uint CheatFlagsHiMask = 0x7FFFFFu;

    // ---- 战斗调试（与 PC 端 Settings.cs 同名同默认值；联机中强制关闭，见 BattleDebugOptions） ----
    /// <summary>敌人入场 HP 覆盖：0 = 关闭（原版），1..65535 = 入场后统一设为该值（battle.enemy_hp_override）。</summary>
    public int EnemyHpOverride { get; set; } = 0;

    /// <summary>敌方伤害倍率：1 = 原版，2..5 = 我方受到的敌方伤害乘以该倍率（battle.enemy_damage_multiplier）。</summary>
    public int EnemyDamageMultiplier { get; set; } = 1;

    /// <summary>战斗中在性能叠加小窗显示高清场景资产加载状态（video.hd_status_overlay，默认关闭）。</summary>
    public bool HdStatusOverlay { get; set; } = false;
    // ---- 载具共乘（与 PC 端 Settings.cs 同名同默认值，重启后生效） ----
    /// <summary>允许同一辆战车乘坐多名人类乘员（gameplay.vehicle_passengers，1.9.2 起默认开启）。</summary>
    public bool VehiclePassengers { get; set; } = true;

    /// <summary>允许狗乘坐已有人类乘员的可共乘车辆（gameplay.allow_dog_vehicle，默认关闭）。</summary>
    public bool AllowDogVehicle { get; set; } = false;

    /// <summary>各车座位上限（内部车辆槽位 0..14，取值 1..4，默认 4；摩托固定 1 席）。</summary>
    public int[] VehicleSeatLimits { get; set; } = Enumerable.Repeat(4, 15).ToArray();

    // ---- WAN 联机 (与 PC 端 Settings.WanServerUrl / WanUdpPort / WanNickname 同名同默认值) ----------------------
    /// <summary>信令服务器 URL (默认同 PC: WanMultiplayer.DefaultServerUrl)。</summary>
    public string WanServerUrl { get; set; } = WanMultiplayer.DefaultServerUrl;

    /// <summary>UDP 端口 (1..65535, 默认同 PC: WanMultiplayer.DefaultUdpPort)。</summary>
    public int WanUdpPort { get; set; } = WanMultiplayer.DefaultUdpPort;

    /// <summary>聊天昵称 (默认同 PC: WanMultiplayer.DefaultNickname)。</summary>
    public string WanNickname { get; set; } = WanMultiplayer.DefaultNickname;

    /// <summary>强制走中继 (PC 端为运行期开关, Android 端持久化以便重启后保持)。</summary>
    public bool WanForceRelay { get; set; }

    public int Volume { get; set; } = 100;

    public bool Muted { get; set; }

    // ---- on-screen pad (虚拟键盘) ------------------------------------------------------------------------------
    // Percentages rather than float so they round-trip through the ini cleanly.

    /// <summary>Control size as a percentage of the default (60..180).</summary>
    public int PadScalePercent { get; set; } = 100;

    /// <summary>Opacity percentage of the pad artwork (20..100).</summary>
    public int PadAlphaPercent { get; set; } = 100;

    /// <summary>0 = both sides, 1 = stick only, 2 = buttons only, 3 = hidden.</summary>
    public int PadAnchor { get; set; }

    /// <summary>Vertical position: 100 = bottom edge (default), 0 = top edge.</summary>
    public int PadVerticalPercent { get; set; } = 100;

    /// <summary>
    /// Swap physical gamepad A/B and X/Y mapping across native game, sidebar drawer, and external RmlUi UI.
    /// false = NDS positional layout (East=A confirm / South=B cancel, matches PC input_defs.hpp);
    /// true  = Xbox label layout (South=A confirm / East=B cancel).
    /// </summary>
    public bool GamepadSwapAbXy { get; set; }

    // ---- per-group free-drag offsets (in dp relative to default layout) ----------------------------------------
    public int PadDpadOffsetX { get; set; }
    public int PadDpadOffsetY { get; set; }
    public int PadFaceOffsetX { get; set; }
    public int PadFaceOffsetY { get; set; }
    public int PadLOffsetX { get; set; }
    public int PadLOffsetY { get; set; }
    public int PadROffsetX { get; set; }
    public int PadROffsetY { get; set; }
    public int PadPillOffsetX { get; set; }
    public int PadPillOffsetY { get; set; }
    public int PadMenuOffsetX { get; set; }
    public int PadMenuOffsetY { get; set; }

    // ---- per-group scale (60..180%, relative to global PadScalePercent) ----------------------------------------
    public int PadDpadScalePercent { get; set; } = 100;
    public int PadFaceScalePercent { get; set; } = 100;
    public int PadLScalePercent { get; set; } = 100;
    public int PadRScalePercent { get; set; } = 100;
    public int PadPillScalePercent { get; set; } = 100;
    public int PadMenuScalePercent { get; set; } = 100;

    // ---- per-group opacity (20..100%, relative to global PadAlphaPercent) --------------------------------------
    public int PadDpadAlphaPercent { get; set; } = 100;
    public int PadFaceAlphaPercent { get; set; } = 100;
    public int PadLAlphaPercent { get; set; } = 100;
    public int PadRAlphaPercent { get; set; } = 100;
    public int PadPillAlphaPercent { get; set; } = 100;
    public int PadMenuAlphaPercent { get; set; } = 100;

    public void ResetPadOffsets()
    {
        PadDpadOffsetX = 0;
        PadDpadOffsetY = 0;
        PadFaceOffsetX = 0;
        PadFaceOffsetY = 0;
        PadLOffsetX = 0;
        PadLOffsetY = 0;
        PadROffsetX = 0;
        PadROffsetY = 0;
        PadPillOffsetX = 0;
        PadPillOffsetY = 0;
        PadMenuOffsetX = 0;
        PadMenuOffsetY = 0;
    }

    public void ResetPadGroupStyles()
    {
        PadDpadScalePercent = 100;
        PadFaceScalePercent = 100;
        PadLScalePercent = 100;
        PadRScalePercent = 100;
        PadPillScalePercent = 100;
        PadMenuScalePercent = 100;
        PadDpadAlphaPercent = 100;
        PadFaceAlphaPercent = 100;
        PadLAlphaPercent = 100;
        PadRAlphaPercent = 100;
        PadPillAlphaPercent = 100;
        PadMenuAlphaPercent = 100;
    }

    public int PipPercent => PipSize switch
    {
        0 => 25,
        1 => 33,
        2 => 42,
        3 => 52,
        4 => 62,
        5 => 72,
        6 => 12,
        7 => 16,
        8 => 20,
        _ => 33,
    };

    public void Load(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                int split = line.IndexOf('=');
                if (split <= 0)
                {
                    continue;
                }

                string key = line[..split].Trim();
                string value = line[(split + 1)..].Trim();
                switch (key)
                {
                    case "layout": Layout = Int(value, Layout); break;
                    case "swap_screens": SwapScreens = Bool(value, SwapScreens); break;
                    case "margin_width": MarginWidth = Int(value, MarginWidth); break;
                    case "filter": Filter = Math.Clamp(Int(value, Filter), 0, 12); break;
                    case "filter_strength": FilterStrength = Math.Clamp(Int(value, FilterStrength), 0, 100); break;
                    case "bottom_filter": BottomFilter = Math.Clamp(Int(value, BottomFilter), 0, 12); break;
                    case "bottom_filter_strength": BottomFilterStrength = Math.Clamp(Int(value, BottomFilterStrength), 0, 100); break;
                    case "pip_corner": PipCorner = Int(value, PipCorner); break;
                    case "pip_size": PipSize = Int(value, PipSize); break;
                    case "pip_prefer_outside": PipPreferOutside = Bool(value, PipPreferOutside); break;
                    case "battle_hud_split": BattleHudSplit = Bool(value, BattleHudSplit); break;
                    case "horizontal_split": HorizontalSplit = Math.Clamp(Int(value, HorizontalSplit), -150, 150); break;
                    case "horizontal_small_pos": HorizontalSmallPos = Math.Clamp(Int(value, HorizontalSmallPos), 0, 2); break;
                    case "volume": Volume = Int(value, Volume); break;
                    case "muted": Muted = Bool(value, Muted); break;
                    case "render_scale": RenderScale = Int(value, RenderScale); break;
                    case "render_scale_3d": RenderScale3D = Int(value, RenderScale3D); break;
                    case "fps_120_experimental": Fps120Experimental = Bool(value, Fps120Experimental); break;
                    case "game_speed": GameSpeed = Math.Clamp(Int(value, GameSpeed), 0, GameSpeedMultipliers.Length - 1); break;
                    case "hd_battle_bg": HdBattleBg = Bool(value, HdBattleBg); break;
                    case "field_camera_dist": FieldCameraDist = Math.Clamp(Int(value, FieldCameraDist), 0, 3); break;
                    case "battle_camera_zoom": BattleCameraZoom = Math.Clamp(Int(value, BattleCameraZoom), 0, 3); break;
                    case "tank_menu_y_switch": TankMenuYSwitch = Bool(value, TankMenuYSwitch); break;
                    case "enemy_hp_scope": EnemyHpScope = Math.Clamp(Int(value, EnemyHpScope), 0, 3); break;
                    case "enemy_hp_style": EnemyHpStyle = Math.Clamp(Int(value, EnemyHpStyle), 0, 2); break;
                    case "encounter_rate_opt": EncounterRateOpt = Bool(value, EncounterRateOpt); break;
                    case "battle_transition_mode": BattleTransitionMode = Math.Clamp(Int(value, BattleTransitionMode), 0, 9); break;
                    case "battle_transition_strength": BattleTransitionStrength = Math.Clamp(Int(value, BattleTransitionStrength), 1, 100); break;
                    case "guide_encounter": GuideEncounter = Bool(value, GuideEncounter); break;
                    case "bounty_encounter": BountyEncounter = Bool(value, BountyEncounter); break;
                    case "guide_encounter_mix_neighbors": GuideEncounterMixNeighbors = Bool(value, GuideEncounterMixNeighbors); break;
                    case "guide_encounter_max_enemies": GuideEncounterMaxEnemies = Math.Clamp(Int(value, GuideEncounterMaxEnemies), 1, GuideEncounterInput.MaxCatalogEnemies); break;
                    case "battle_attack_memory": BattleAttackMemoryMode = Math.Clamp(Int(value, BattleAttackMemoryMode), 0, 2); break;
                    case "battle_transform_control": BattleTransformControl = Bool(value, BattleTransformControl); break;
                    case "battle_transform_auto_release": BattleTransformAutoRelease = Bool(value, BattleTransformAutoRelease); break;
                    case "battle_transform_release_hp_percent": BattleTransformReleaseHpPercent = Math.Clamp(Int(value, BattleTransformReleaseHpPercent), 0, 99); break;
                    case "battle_roar_armor_percent": BattleRoarArmorPercent = Math.Clamp(Int(value, BattleRoarArmorPercent), 0, 100); break;
                    case "battle_roar_extra_action_percent": BattleRoarExtraActionPercent = Math.Clamp(Int(value, BattleRoarExtraActionPercent), 0, 100); break;
                    case "battle_steel_claw_damage_percent": BattleSteelClawDamagePercent = Math.Clamp(Int(value, BattleSteelClawDamagePercent), 10, 300); break;
                    case "battle_at_slash_damage_percent": BattleAtSlashDamagePercent = Math.Clamp(Int(value, BattleAtSlashDamagePercent), 10, 300); break;
                    case "battle_hunter_killer_damage_percent": BattleHunterKillerDamagePercent = Math.Clamp(Int(value, BattleHunterKillerDamagePercent), 10, 300); break;
                    case "cheats.flags":
                        if (TryParseCheatFlags(value, out ulong cheatFlags))
                        {
                            CheatFlags = cheatFlags & CheatFlagsMask;
                        }
                        break;
                    case "battle_enemy_hp_override": EnemyHpOverride = Math.Clamp(Int(value, EnemyHpOverride), 0, 65535); break;
                    case "battle_enemy_damage_multiplier": EnemyDamageMultiplier = Math.Clamp(Int(value, EnemyDamageMultiplier), 1, 5); break;
                    case "hd_status_overlay": HdStatusOverlay = Bool(value, HdStatusOverlay); break;
                    case "vehicle_passengers": VehiclePassengers = Bool(value, VehiclePassengers); break;
                    case "allow_dog_vehicle": AllowDogVehicle = Bool(value, AllowDogVehicle); break;
                    case "vehicle_seat_limits": ParseVehicleSeatLimits(value, VehicleSeatLimits); break;
                    case "wan_server_url":
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            // 旧版默认地址 http://ffzsws.top:8787 已下线, 读到它时自动迁移到新的 HTTPS 入口。
                            WanServerUrl = WanMultiplayer.MigrateLegacyServerUrl(value);
                        }
                        break;
                    case "wan_udp_port": WanUdpPort = Math.Clamp(Int(value, WanUdpPort), 1, 65535); break;
                    case "wan_nickname":
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            WanNickname = value;
                        }
                        break;
                    case "wan_force_relay": WanForceRelay = Bool(value, WanForceRelay); break;
                    case "pad_scale": PadScalePercent = Int(value, PadScalePercent); break;
                    case "pad_alpha": PadAlphaPercent = Int(value, PadAlphaPercent); break;
                    case "pad_anchor": PadAnchor = Int(value, PadAnchor); break;
                    case "pad_vertical": PadVerticalPercent = Int(value, PadVerticalPercent); break;
                    case "gamepad_swap_abxy": GamepadSwapAbXy = Bool(value, GamepadSwapAbXy); break;
                    case "pad_dpad_ox": PadDpadOffsetX = Int(value, PadDpadOffsetX); break;
                    case "pad_dpad_oy": PadDpadOffsetY = Int(value, PadDpadOffsetY); break;
                    case "pad_face_ox": PadFaceOffsetX = Int(value, PadFaceOffsetX); break;
                    case "pad_face_oy": PadFaceOffsetY = Int(value, PadFaceOffsetY); break;
                    case "pad_l_ox": PadLOffsetX = Int(value, PadLOffsetX); break;
                    case "pad_l_oy": PadLOffsetY = Int(value, PadLOffsetY); break;
                    case "pad_r_ox": PadROffsetX = Int(value, PadROffsetX); break;
                    case "pad_r_oy": PadROffsetY = Int(value, PadROffsetY); break;
                    case "pad_pill_ox": PadPillOffsetX = Int(value, PadPillOffsetX); break;
                    case "pad_pill_oy": PadPillOffsetY = Int(value, PadPillOffsetY); break;
                    case "pad_menu_ox": PadMenuOffsetX = Int(value, PadMenuOffsetX); break;
                    case "pad_menu_oy": PadMenuOffsetY = Int(value, PadMenuOffsetY); break;
                    case "pad_dpad_scale": PadDpadScalePercent = Int(value, PadDpadScalePercent); break;
                    case "pad_face_scale": PadFaceScalePercent = Int(value, PadFaceScalePercent); break;
                    case "pad_l_scale": PadLScalePercent = Int(value, PadLScalePercent); break;
                    case "pad_r_scale": PadRScalePercent = Int(value, PadRScalePercent); break;
                    case "pad_pill_scale": PadPillScalePercent = Int(value, PadPillScalePercent); break;
                    case "pad_menu_scale": PadMenuScalePercent = Int(value, PadMenuScalePercent); break;
                    case "pad_dpad_alpha": PadDpadAlphaPercent = Int(value, PadDpadAlphaPercent); break;
                    case "pad_face_alpha": PadFaceAlphaPercent = Int(value, PadFaceAlphaPercent); break;
                    case "pad_l_alpha": PadLAlphaPercent = Int(value, PadLAlphaPercent); break;
                    case "pad_r_alpha": PadRAlphaPercent = Int(value, PadRAlphaPercent); break;
                    case "pad_pill_alpha": PadPillAlphaPercent = Int(value, PadPillAlphaPercent); break;
                    case "pad_menu_alpha": PadMenuAlphaPercent = Int(value, PadMenuAlphaPercent); break;
                }
            }
        }
        catch (IOException)
        {
        }
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path,
            [
                $"layout={Layout}",
                $"swap_screens={(SwapScreens ? 1 : 0)}",
                $"margin_width={MarginWidth}",
                $"filter={Math.Clamp(Filter, 0, 12)}",
                $"filter_strength={Math.Clamp(FilterStrength, 0, 100)}",
                $"bottom_filter={Math.Clamp(BottomFilter, 0, 12)}",
                $"bottom_filter_strength={Math.Clamp(BottomFilterStrength, 0, 100)}",
                $"pip_corner={PipCorner}",
                $"pip_size={PipSize}",
                $"pip_prefer_outside={(PipPreferOutside ? 1 : 0)}",
                $"battle_hud_split={(BattleHudSplit ? 1 : 0)}",
                $"horizontal_split={Math.Clamp(HorizontalSplit, -150, 150)}",
                $"horizontal_small_pos={Math.Clamp(HorizontalSmallPos, 0, 2)}",
                $"volume={Volume}",
                $"muted={(Muted ? 1 : 0)}",
                $"render_scale={RenderScale}",
                $"render_scale_3d={RenderScale3D}",
                $"fps_120_experimental={(Fps120Experimental ? 1 : 0)}",
                $"game_speed={Math.Clamp(GameSpeed, 0, GameSpeedMultipliers.Length - 1)}",
                $"hd_battle_bg={(HdBattleBg ? 1 : 0)}",
                $"field_camera_dist={Math.Clamp(FieldCameraDist, 0, 3)}",
                $"battle_camera_zoom={Math.Clamp(BattleCameraZoom, 0, 3)}",
                $"tank_menu_y_switch={(TankMenuYSwitch ? 1 : 0)}",
                $"enemy_hp_scope={Math.Clamp(EnemyHpScope, 0, 3)}",
                $"enemy_hp_style={Math.Clamp(EnemyHpStyle, 0, 2)}",
                $"encounter_rate_opt={(EncounterRateOpt ? 1 : 0)}",
                $"battle_transition_mode={Math.Clamp(BattleTransitionMode, 0, 9)}",
                $"battle_transition_strength={Math.Clamp(BattleTransitionStrength, 1, 100)}",
                $"guide_encounter={(GuideEncounter ? 1 : 0)}",
                $"bounty_encounter={(BountyEncounter ? 1 : 0)}",
                $"guide_encounter_mix_neighbors={(GuideEncounterMixNeighbors ? 1 : 0)}",
                $"guide_encounter_max_enemies={Math.Clamp(GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies)}",
                $"battle_attack_memory={Math.Clamp(BattleAttackMemoryMode, 0, 2)}",
                $"battle_transform_control={(BattleTransformControl ? 1 : 0)}",
                $"battle_transform_auto_release={(BattleTransformAutoRelease ? 1 : 0)}",
                $"battle_transform_release_hp_percent={Math.Clamp(BattleTransformReleaseHpPercent, 0, 99)}",
                $"battle_roar_armor_percent={Math.Clamp(BattleRoarArmorPercent, 0, 100)}",
                $"battle_roar_extra_action_percent={Math.Clamp(BattleRoarExtraActionPercent, 0, 100)}",
                $"battle_steel_claw_damage_percent={Math.Clamp(BattleSteelClawDamagePercent, 10, 300)}",
                $"battle_at_slash_damage_percent={Math.Clamp(BattleAtSlashDamagePercent, 10, 300)}",
                $"battle_hunter_killer_damage_percent={Math.Clamp(BattleHunterKillerDamagePercent, 10, 300)}",
                $"cheats.flags={CheatFlags & CheatFlagsMask}",
                $"battle_enemy_hp_override={Math.Clamp(EnemyHpOverride, 0, 65535)}",
                $"battle_enemy_damage_multiplier={Math.Clamp(EnemyDamageMultiplier, 1, 5)}",
                $"hd_status_overlay={(HdStatusOverlay ? 1 : 0)}",
                $"vehicle_passengers={(VehiclePassengers ? 1 : 0)}",
                $"allow_dog_vehicle={(AllowDogVehicle ? 1 : 0)}",
                $"vehicle_seat_limits={string.Join(",", VehicleSeatLimits.Select(v => Math.Clamp(v, 1, 4)))}",
                $"wan_server_url={(string.IsNullOrWhiteSpace(WanServerUrl) ? WanMultiplayer.DefaultServerUrl : WanServerUrl.Trim())}",
                $"wan_udp_port={Math.Clamp(WanUdpPort, 1, 65535)}",
                $"wan_nickname={(string.IsNullOrWhiteSpace(WanNickname) ? WanMultiplayer.DefaultNickname : WanNickname.Trim())}",
                $"wan_force_relay={(WanForceRelay ? 1 : 0)}",
                $"pad_scale={PadScalePercent}",
                $"pad_alpha={PadAlphaPercent}",
                $"pad_anchor={PadAnchor}",
                $"pad_vertical={PadVerticalPercent}",
                $"gamepad_swap_abxy={(GamepadSwapAbXy ? 1 : 0)}",
                $"pad_dpad_ox={PadDpadOffsetX}",
                $"pad_dpad_oy={PadDpadOffsetY}",
                $"pad_face_ox={PadFaceOffsetX}",
                $"pad_face_oy={PadFaceOffsetY}",
                $"pad_l_ox={PadLOffsetX}",
                $"pad_l_oy={PadLOffsetY}",
                $"pad_r_ox={PadROffsetX}",
                $"pad_r_oy={PadROffsetY}",
                $"pad_pill_ox={PadPillOffsetX}",
                $"pad_pill_oy={PadPillOffsetY}",
                $"pad_menu_ox={PadMenuOffsetX}",
                $"pad_menu_oy={PadMenuOffsetY}",
                $"pad_dpad_scale={PadDpadScalePercent}",
                $"pad_face_scale={PadFaceScalePercent}",
                $"pad_l_scale={PadLScalePercent}",
                $"pad_r_scale={PadRScalePercent}",
                $"pad_pill_scale={PadPillScalePercent}",
                $"pad_menu_scale={PadMenuScalePercent}",
                $"pad_dpad_alpha={PadDpadAlphaPercent}",
                $"pad_face_alpha={PadFaceAlphaPercent}",
                $"pad_l_alpha={PadLAlphaPercent}",
                $"pad_r_alpha={PadRAlphaPercent}",
                $"pad_pill_alpha={PadPillAlphaPercent}",
                $"pad_menu_alpha={PadMenuAlphaPercent}",
            ]);
        }
        catch (IOException)
        {
        }
    }

    private static int Int(string text, int fallback) => int.TryParse(text, out int value) ? value : fallback;

    /// <summary>解析 <c>cheats.flags</c>：优先十进制 ulong（兼容旧版 uint 值），也接受 <c>0x</c> 十六进制写法。</summary>
    private static bool TryParseCheatFlags(string text, out ulong value)
    {
        value = 0UL;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string raw = text.Trim();
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(raw[2..], System.Globalization.NumberStyles.HexNumber,
                                  System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        return ulong.TryParse(raw, System.Globalization.NumberStyles.Integer,
                              System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static bool Bool(string text, bool fallback) => text switch
    {
        "1" => true,
        "0" => false,
        _ => fallback,
    };

    private static void ParseVehicleSeatLimits(string text, int[] target)
    {
        string[] parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length && i < target.Length; i++)
        {
            if (int.TryParse(parts[i], out int limit))
            {
                target[i] = Math.Clamp(limit, 1, 4);
            }
        }
    }
}
