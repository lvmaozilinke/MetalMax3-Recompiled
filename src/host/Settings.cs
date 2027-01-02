using System.Text;
using MetalMax3.Experimental.EncounterLure;
using NDSRenderer;
using NTRModern;

namespace MetalMax3;

internal enum AppLanguage
{
    ZhCn = 0,
    ZhTw = 1,
    En = 2,
    Ja = 3,
}

internal enum ScreenLayoutMode
{
    Stacked = 0,
    TopOnly = 1,
    BottomOnly = 2,
    Auto3D = 3,
    Horizontal = 4,
    CornerOverlay = 5,
    Custom = 6,
}

internal enum ControlSlot
{
    Up = 0,
    Down = 1,
    Left = 2,
    Right = 3,
    A = 4,
    B = 5,
    X = 6,
    Y = 7,
    L = 8,
    R = 9,
    Select = 10,
    Start = 11,
    OpenMenu = 12,
    Fullscreen = 13,
    FastForward = 14,
    SlotSave = 15,
    SlotLoad = 16,
    SlotPrev = 17,
    SlotNext = 18,
    OpenCheats = 19,
    DeveloperTools = 20,
}

internal sealed unsafe class HostSettings
{
    public AppLanguage Language { get; set; } = AppLanguage.ZhCn;
    public ScreenLayoutMode Layout { get; set; } = ScreenLayoutMode.Horizontal;
    /// <summary>
    /// 左右并排（横屏）模式下上下屏比例偏移：-150=上屏最大（3:1），0=两屏等大，150=下屏最大（1:3）。
    /// 仅对 <see cref="ScreenLayoutMode.Horizontal"/> 生效；持久化在 <c>[display]</c> 段的 <c>horizontal_split</c>。
    /// </summary>
    public int HorizontalSplit { get; set; } = 0;
    /// <summary>横屏时较小那块屏幕的垂直位置：0=居上，1=居中（默认），2=居下。</summary>
    public int HorizontalSmallPos { get; set; } = 1;
    public bool SwapScreens { get; set; } = false;
    public int Scale { get; set; } = 2;
    public bool Fullscreen { get; set; } = false;
    public int MarginWidth { get; set; } = 43;
    public int Volume { get; set; } = 100;
    public bool Muted { get; set; } = false;
    public bool SkipLauncher { get; set; } = false;
    public float UiScale { get; set; } = 0.0f;
    public PipCorner PipCorner { get; set; } = PipCorner.TopLeft;
    public int PipSize { get; set; } = 1; // 0=25%, 1=33%, 2=42%, 3=52%, 4=62%, 5=72%, 6=12%, 7=16%, 8=20%
    /// <summary>画中画副屏黑边宽度（物理像素）：负值向内裁剪源画面并铺满原区域，0 无黑边，正值向外扩。</summary>
    public int PipBorderWidth { get; set; } = ViewOptions.DefaultPipBorderWidth;
    public bool PipPreferOutside { get; set; } = false;
    public GraphicsFilter Filter { get; set; } = GraphicsFilter.Auto;
    /// <summary>后处理滤镜强度（0..100），仅对锐化/扫描线/LCD/NDS 色彩校正生效；默认 100。</summary>
    public int FilterStrength { get; set; } = 100;
    /// <summary>下屏独立滤镜（默认自动，即与上屏一致地不额外处理）。</summary>
    public GraphicsFilter BottomFilter { get; set; } = GraphicsFilter.Auto;
    /// <summary>下屏滤镜强度（0..100），默认 100。</summary>
    public int BottomFilterStrength { get; set; } = 100;
    public int FastForwardSpeed { get; set; } = 0; // 0=2x, 1=4x, 2=Unlimited
    public bool PauseUnfocused { get; set; } = false;
    public int FieldCameraDist { get; set; } = 0; // 0=100%, 1=115%, 2=130%, 3=145%
    public int BattleCameraZoom { get; set; } = 0; // 0=100%, 1=115%, 2=125%, 3=135%
    public bool BattleHudSplit { get; set; } = true;
    /// <summary>进入战斗时的画面过渡：0=关闭，1..9=九种动态转场效果。</summary>
    public int BattleTransitionMode { get; set; } = 3;
    /// <summary>进入战斗过渡效果强度（1..100）。</summary>
    public int BattleTransitionStrength { get; set; } = 70;
    public bool TankMenuYSwitch { get; set; } = true;
    /// <summary>战车装载列表覆盖已有物品时先询问是否替换；默认开启，可即时关闭。</summary>
    public bool TankReplaceConfirm { get; set; } = true;
    /// <summary>界面风格：1=荒原终端（新版），2=经典版。可即时切换并保存。</summary>
    public int UiStyle { get; set; } = 1;
    public bool RmiWindowed { get; set; }
    public bool RmiWindowedDebug { get; set; }
    public bool NpcDialogueGlyphDebug { get; set; }
    public int DisabledNpcDialogueModes { get; set; }
    public bool HdDialogText { get; set; }
    public int HdDialogFont { get; set; }
    public int HdDialogSize { get; set; }
    public int HdDialogTint { get; set; }
    /// <summary>优化售出界面：用 1:1 下屏像素窗口显示商店批量出售（重启后生效）。</summary>
    public bool StampShopSellUi { get; set; } = true;
    /// <summary>优化售出界面 Debug：输出 [STAMP-SELL] 日志（重启后生效）。</summary>
    public bool StampShopSellUiDebug { get; set; }
    public bool GuideEncounter { get; set; } = true;
    public bool BountyEncounter { get; set; } = true;
    public bool GuideEncounterMixNeighbors { get; set; }
    public int GuideEncounterMaxEnemies { get; set; } = 1;
    /// <summary>多人载具（允许同一辆战车乘坐多名人类乘员）。1.9.2 起默认开启，关闭后需重启恢复原版单席行为。</summary>
    public bool VehiclePassengers { get; set; } = true;
    /// <summary>允许狗乘坐战车。默认关闭，需要玩家自己在设置里打开。</summary>
    public bool AllowDogVehicle { get; set; } = false;
    /// <summary>
    /// 各车座位上限（按内部车辆槽位 0..14）。默认 4；摩托固定 1 席，牵引车不占席。
    /// 固定长度与 <c>Mm3UiSettings.VehicleSeatLimits</c> 保持一致。
    /// </summary>
    public int[] VehicleSeatLimits { get; } = Enumerable.Repeat(4, 15).ToArray();
    public int EnemyHpScope { get; set; } = 1;
    public int EnemyHpStyle { get; set; }
    /// <summary>
    /// 敌人入场 HP 覆盖的上限。游戏里敌人 HP 用 u16 存（战斗对象 +0x48/+0x4A），
    /// 超过 65535 的真实值存入 EnemyHealth。
    /// </summary>
    public const int MaxEnemyHpOverride = NTRModern.ARM9.EnemyHealth.Limit;
    /// <summary>
    /// 战斗调试 · 敌人入场 HP 覆盖值。0 = 关闭；>0 时敌人入场后当前 HP 与最大 HP 都重置为该值。
    /// 只对之后入场的敌人生效，联机时强制为 0（关闭）。
    /// </summary>
    public int EnemyHpOverride { get; set; } = 0;
    /// <summary>
    /// 战斗调试 · 敌方对我方的伤害倍率。1 = 原版，2 = ×2，5 = ×5。
    /// 联机时强制为 1（关闭）。
    /// </summary>
    public int BattleAttackMemoryMode { get; set; } = 1;
    public int BattleActionGap { get; set; } = 1;
    public int BattleAnimationSpeed { get; set; } = 1;
    public bool SubjobDedup { get; set; } = true;
    public bool ScrapTransfer { get; set; } = true;
    public bool Subjobs { get; set; } = true;
    internal bool SubjobsConfigured { get; private set; }
    public bool BattleSettlement { get; set; } = true;
    public int BattleMessageSpeed { get; set; } = 1;
    public const int MaxEnemyStatPct = ushort.MaxValue * 100;
    public const int MaxEnemyHpPct = MaxEnemyHpOverride * 100;
    public bool NgDifficulty { get; set; } = true;
    public bool EnemyForceDefaults { get; set; }
    public int EnemyHpPct { get; set; } = 100;
    public int EnemyAttackPct { get; set; } = 100;
    public int EnemyDefensePct { get; set; } = 100;
    public int EnemySpeedPct { get; set; } = 100;
    public bool EnemyStatsHud { get; set; }
    public int EnemyDamageMultiplier { get; set; } = 1;
    public bool BattleBikeSkills { get; set; }
    public bool BattleActorHighlight { get; set; } = true;
    public bool BattleCommands { get; set; } = true;
    public int ActorColor { get; set; } = 0;
    public int ActorSpeed { get; set; } = 100;
    public int ActorWidth { get; set; } = 100;
    public int ActorRed { get; set; } = 255;
    public int ActorGreen { get; set; } = 180;
    public int ActorBlue { get; set; } = 40;
    /// <summary>战斗优化 · 变身可控（变身优化）：开启后变身形态仍由玩家下指令。默认关闭，联机时强制关闭。</summary>
    public bool BattleTransformControl { get; set; } = true;
    public bool BattleTransformAutoRelease { get; set; }
    public int BattleTransformReleaseHpPercent { get; set; }
    public int BattleRoarArmorPercent { get; set; } = 100;
    public int BattleRoarExtraActionPercent { get; set; }
    public int BattleSteelClawDamagePercent { get; set; } = 100;
    public int BattleAtSlashDamagePercent { get; set; } = 100;
    public int BattleHunterKillerDamagePercent { get; set; } = 100;
    /// <summary>遇敌率优化(低遇敌)。默认关闭;开启后由宿主侧挂载 ARM9 遇敌曲线补丁。</summary>
    public bool EncounterRateOpt { get; set; } = false;
    public bool ShowPerfOverlay { get; set; } = false;
    /// <summary>战斗高清贴图加载状态叠加层(显示匹配数/缓存命中/解码耗时/缓存占用)。默认关闭。</summary>
    public bool HdStatusOverlay { get; set; } = false;
    /// <summary>3D 内部渲染分辨率倍率。仅允许 1(原版 256x192) / 2(512x384) / 4(1024x768) / 6(1536x1152)。默认 4。</summary>
    public int RenderScale3D { get; set; } = 4;
    /// <summary>模拟 CPU 周期预算档位(旧 INI 兼容字段)。0=原版(1.0x), 1=流畅(1.5x), 2=满速60帧(2.0x)。
    /// 现在宿主在 <c>InjectSettingsEnvDefaults()</c> 里恒按满速 2.0x 注入,不再由设置菜单控制。</summary>
    public int CpuBudgetMode { get; set; } = 0;
    /// <summary>战斗 3D 高清背景材质包开关(默认关闭)。</summary>
    public bool HdBattleBg { get; set; } = false;
    /// <summary>
    /// 实验性 120FPS 模式(默认开启):开启 3D 帧间插值 + 高刷新呈现模式(Mailbox/Immediate),
    /// 并由宿主主循环的 120Hz 软限帧 Pacer 控速。持久化在 <c>[video]</c> 段的 <c>fps_120_experimental</c>。
    /// </summary>
    public bool Fps120Experimental { get; set; } = true;
    /// <summary>性能叠加层位掩码(默认 0x0F:全部显示)。位序与 <c>mm3_ui_api.h</c> 的 <c>overlay_flags</c> 一致。</summary>
    public int OverlayFlags { get; set; } = 0x0F;
    /// <summary>
    /// 金手指 64 位位掩码(默认全关,仅 bit0..bit54 有效)。持久化到 <c>cheats.flags</c>(十进制 ulong,
    /// 兼容旧版 uint 值),但联机激活时宿主绝不执行任何一条。
    /// </summary>
    public ulong CheatFlags { get; set; } = 0UL;

    /// <summary>
    /// 金手指有效位掩码:bit0..bit54(共 55 位),与 <c>settings_window.cpp</c> / <c>mm3_ui_api.h</c> 严格一致。
    /// bit41 = 按住 B 键行走立刻遇敌;bit42..44 = 经验倍率;bit45..47 = 金钱倍率;bit48..49 = 移动速度倍率。
    /// </summary>
    public const ulong CheatFlagsMask = 0x7FFFFF_FFFFFFFFUL;

    /// <summary>金手指高 32 位有效掩码(bit32..bit54 共 23 位)。</summary>
    public const uint CheatFlagsHiMask = 0x7FFFFFu;
    /// <summary>广域网中继服务器地址(默认 <see cref="WanMultiplayer.DefaultServerUrl"/>)。</summary>
    public string WanServerUrl { get; set; } = WanMultiplayer.DefaultServerUrl;
    /// <summary>广域网 UDP 端口(默认 <see cref="WanMultiplayer.DefaultUdpPort"/>)。</summary>
    public int WanUdpPort { get; set; } = WanMultiplayer.DefaultUdpPort;
    /// <summary>联机昵称(默认「猎人」)。</summary>
    public string WanNickname { get; set; } = WanMultiplayer.DefaultNickname;
    public string? CustomRomPath { get; set; }
    /// <summary>叠加视口下屏布局录制（F12 保存）。空字符串表示尚未录制任何聚焦布局。</summary>
    public string OverlayLayouts { get; set; } = "";
    /// <summary>自定义上下屏归一化布局（topX,topY,topW,topH,botX,botY,botW,botH，跨平台兼容 Android）。</summary>
    public string CustomScreenLayout { get; set; } = "";

    /// <summary><c>wan_server_url</c> 固定缓冲容量(必须与 ABI 的 <c>char[128]</c> 一致)。</summary>
    public const int WanServerUrlCapacity = 128;

    /// <summary><c>wan_nickname</c> 固定缓冲容量(必须与 ABI 的 <c>char[32]</c> 一致)。</summary>
    public const int WanNicknameCapacity = 32;

    public int[] KeyScancodes { get; } = CreateDefaultScancodes();
    public int[] PadBindings { get; } = new int[UiBridge.ControlCount];

    public static int[] CreateDefaultScancodes() =>
    [
        Sdl3Native.SDL_SCANCODE_W,   // Up
        Sdl3Native.SDL_SCANCODE_S,   // Down
        Sdl3Native.SDL_SCANCODE_A,   // Left
        Sdl3Native.SDL_SCANCODE_D,   // Right
        Sdl3Native.SDL_SCANCODE_K,   // A
        Sdl3Native.SDL_SCANCODE_J,   // B
        Sdl3Native.SDL_SCANCODE_U,   // X
        Sdl3Native.SDL_SCANCODE_I,   // Y
        Sdl3Native.SDL_SCANCODE_Q,   // L
        Sdl3Native.SDL_SCANCODE_E,   // R
        Sdl3Native.SDL_SCANCODE_1,   // Select
        Sdl3Native.SDL_SCANCODE_2,   // Start
        Sdl3Native.SDL_SCANCODE_F1,  // OpenMenu
        Sdl3Native.SDL_SCANCODE_F11, // Fullscreen
        Sdl3Native.SDL_SCANCODE_TAB, // FastForward
        Sdl3Native.SDL_SCANCODE_F5,  // SlotSave
        Sdl3Native.SDL_SCANCODE_F8,  // SlotLoad
        Sdl3Native.SDL_SCANCODE_F6,  // SlotPrev
        Sdl3Native.SDL_SCANCODE_F7,  // SlotNext
        0,                          // OpenCheats (unbound)
        Sdl3Native.SDL_SCANCODE_F8,  // DeveloperTools (--dev-tools only)
    ];

    public static Buttons ButtonForSlot(int slot) => (ControlSlot)slot switch
    {
        ControlSlot.Up => Buttons.Up,
        ControlSlot.Down => Buttons.Down,
        ControlSlot.Left => Buttons.Left,
        ControlSlot.Right => Buttons.Right,
        ControlSlot.A => Buttons.A,
        ControlSlot.B => Buttons.B,
        ControlSlot.X => Buttons.X,
        ControlSlot.Y => Buttons.Y,
        ControlSlot.L => Buttons.L,
        ControlSlot.R => Buttons.R,
        ControlSlot.Select => Buttons.Select,
        ControlSlot.Start => Buttons.Start,
        _ => Buttons.None,
    };

    public UiBridge.Mm3UiSettings ToNative()
    {
        var n = new UiBridge.Mm3UiSettings
        {
            Language = (int)Language,
            ScreenLayout = (int)Layout,
            SwapScreens = SwapScreens ? 1 : 0,
            WindowScale = Scale,
            Fullscreen = Fullscreen ? 1 : 0,
            MarginWidth = MarginWidth,
            Volume = Volume,
            Muted = Muted ? 1 : 0,
            SkipLauncher = SkipLauncher ? 1 : 0,
            UiScale = UiScale,
            PipCorner = (int)PipCorner,
            PipSize = PipSize,
            // 偏移编码：0 留给旧版 mm3_ui.dll（未写该字段），1 对应 -32，33 为默认 0，65 对应 +32。
            PipBorderWidthBias = Math.Clamp(PipBorderWidth, ViewOptions.MinPipBorderWidth, ViewOptions.MaxPipBorderWidth)
                - ViewOptions.MinPipBorderWidth + 1,
            PipPreferOutside = PipPreferOutside ? 1 : 0,
            GraphicsFilter = (int)Filter,
            FilterStrength = Math.Clamp(FilterStrength, 0, 100),
            BottomFilter = (int)BottomFilter,
            BottomFilterStrength = Math.Clamp(BottomFilterStrength, 0, 100),
            FastForwardSpeed = FastForwardSpeed,
            PauseUnfocused = PauseUnfocused ? 1 : 0,
            FieldCameraDist = FieldCameraDist,
            BattleCameraZoom = BattleCameraZoom,
            BattleHudSplit = BattleHudSplit ? 1 : 0,
            // 偏移编码:0 留给旧版 mm3_ui.dll(未写该字段),1 表示关闭。
            BattleTransitionMode = Math.Clamp(BattleTransitionMode, 0, 9) + 1,
            BattleTransitionStrength = Math.Clamp(BattleTransitionStrength, 1, 100),
            TankReplaceConfirm = TankReplaceConfirm ? 1 : 0,
            UiStyle = UiStyle == 2 ? 2 : 1,
            TankMenuYSwitch = TankMenuYSwitch ? 1 : 0,
            RmiWindowed = RmiWindowed ? 1 : 0,
            RmiWindowedDebug = RmiWindowedDebug ? 1 : 0,
            NpcDialogueGlyphDebug = NpcDialogueGlyphDebug ? 1 : 0,
            DisabledNpcDialogueModes = DisabledNpcDialogueModes,
            HdDialogText = HdDialogText ? 1 : 0,
            HdDialogFont = HdDialogFont,
            HdDialogSize = HdDialogSize,
            HdDialogTint = HdDialogTint,
            StampShopSellUi = StampShopSellUi ? 1 : 0,
            StampShopSellUiDebug = StampShopSellUiDebug ? 1 : 0,
            GuideEncounter = GuideEncounter ? 1 : 0,
            BountyEncounter = BountyEncounter ? 1 : 0,
            GuideEncounterMixNeighbors = GuideEncounterMixNeighbors ? 1 : 0,
            GuideEncounterMaxEnemies = Math.Clamp(GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies),
            VehiclePassengers = VehiclePassengers ? 1 : 0,
            AllowDogVehicle = AllowDogVehicle ? 1 : 0,
            HdStatusOverlay = HdStatusOverlay ? 1 : 0,
            EnemyHpScope = EnemyHpScope,
            EnemyHpStyle = EnemyHpStyle,
            BattleEnemyHpOverride = Math.Clamp(EnemyHpOverride, 0, MaxEnemyHpOverride),
            NgDifficulty = NgDifficulty ? 1 : 0,
            EnemyForceDefaults = EnemyForceDefaults ? 1 : 0,
            EnemyHpPct = Math.Clamp(EnemyHpPct, 1, MaxEnemyHpPct),
            EnemyAttackPct = Math.Clamp(EnemyAttackPct, 1, MaxEnemyStatPct),
            EnemyDefensePct = Math.Clamp(EnemyDefensePct, 1, MaxEnemyStatPct),
            EnemySpeedPct = Math.Clamp(EnemySpeedPct, 1, MaxEnemyStatPct),
            EnemyStatsHud = EnemyStatsHud ? 1 : 0,
            BattleEnemyDamageMult = Math.Clamp(EnemyDamageMultiplier, 1, 5),
            BattleAttackMemoryMode = BattleAttackMemoryMode,
            BattleActionGap = BattleActionGap,
            BattleAnimationSpeed = BattleAnimationSpeed,
            SubjobDedup = SubjobDedup ? 1 : 0,
            ScrapTransfer = ScrapTransfer ? 1 : 0,
            Subjobs = Subjobs ? 1 : 0,
            BattleSettlement = BattleSettlement ? 1 : 0,
            BattleMessageSpeed = BattleMessageSpeed,
            BattleBikeSkills = BattleBikeSkills ? 1 : 0,
            BattleActorHighlight = BattleActorHighlight ? 1 : 0,
            BattleCommands = BattleCommands ? 1 : 0,
            AllowUnsafeSavestate = AllowUnsafeSavestate ? 1 : 0,
            ActorColor = ActorColor,
            ActorSpeed = ActorSpeed,
            ActorWidth = ActorWidth,
            ActorRed = ActorRed,
            ActorGreen = ActorGreen,
            ActorBlue = ActorBlue,
            BattleTransformControl = BattleTransformControl ? 1 : 0,
            BattleTransformAutoRelease = BattleTransformAutoRelease ? 1 : 0,
            BattleTransformReleaseHpPercent = Math.Clamp(BattleTransformReleaseHpPercent, 0, 99),
            BattleRoarArmorPercent = Math.Clamp(BattleRoarArmorPercent, 0, 100),
            BattleRoarExtraActionPercent = Math.Clamp(BattleRoarExtraActionPercent, 0, 100),
            BattleSteelClawDamagePercent = Math.Clamp(BattleSteelClawDamagePercent, 10, 300),
            BattleAtSlashDamagePercent = Math.Clamp(BattleAtSlashDamagePercent, 10, 300),
            BattleHunterKillerDamagePercent = Math.Clamp(BattleHunterKillerDamagePercent, 10, 300),
            // 偏移编码:0 留给旧版 mm3_ui.dll(未写该字段),151 表示两屏等大。
            HorizontalSplitBias = Math.Clamp(HorizontalSplit + 151, 1, 301),
            HorizontalSmallPosBias = Math.Clamp(HorizontalSmallPos + 1, 1, 3),
            EncounterRateOpt = EncounterRateOpt ? 1 : 0,
            ShowPerfOverlay = ShowPerfOverlay ? 1 : 0,
            RenderScale3D = RenderScale3D,
            CpuBudgetMode = CpuBudgetMode,
            HdBattleBg = HdBattleBg ? 1 : 0,
            Fps120Experimental = Fps120Experimental ? 1 : 0,
            OverlayFlags = OverlayFlags & 0x0F,
            CheatFlags = (uint)(CheatFlags & 0xFFFFFFFFUL),
            CheatFlagsHi = (uint)((CheatFlags >> 32) & CheatFlagsHiMask),
            WanUdpPort = Math.Clamp(WanUdpPort, 1, 65535),
        };
        for (int i = 0; i < VehicleSeatLimits.Length; i++)
            n.VehicleSeatLimits[i] = Math.Clamp(VehicleSeatLimits[i], 1, 4);
        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            n.KeyBindings[i] = KeyScancodes[i];
            n.PadBindings[i] = PadBindings[i];
        }

        // fixed byte[] 只能在可寻址变量上隐式取指针(n 为局部变量,编译器自动固定),写入保证末尾补 0。
        WriteFixedUtf8(n.WanServerUrl, WanServerUrlCapacity, WanServerUrl, WanMultiplayer.DefaultServerUrl);
        WriteFixedUtf8(n.WanNickname, WanNicknameCapacity, WanNickname, WanMultiplayer.DefaultNickname);
        return n;
    }

    public void FromNative(in UiBridge.Mm3UiSettings n)
    {
        Language = (AppLanguage)Math.Clamp(n.Language, 0, 3);
        Layout = (ScreenLayoutMode)Math.Clamp(n.ScreenLayout, 0, 6);
        SwapScreens = n.SwapScreens != 0;
        Scale = Math.Clamp(n.WindowScale, 1, 6);
        Fullscreen = n.Fullscreen != 0;
        MarginWidth = Math.Clamp(n.MarginWidth, 0, 64);
        Volume = Math.Clamp(n.Volume, 0, 100);
        Muted = n.Muted != 0;
        SkipLauncher = n.SkipLauncher != 0;
        UiScale = n.UiScale;
        PipCorner = (PipCorner)Math.Clamp(n.PipCorner, 0, 3);
        PipSize = Math.Clamp(n.PipSize, 0, 8);
        if (n.PipBorderWidthBias is >= 1 and <= 65)
        {
            PipBorderWidth = n.PipBorderWidthBias + ViewOptions.MinPipBorderWidth - 1;
        }
        PipPreferOutside = n.PipPreferOutside != 0;
        Filter = (GraphicsFilter)Math.Clamp(n.GraphicsFilter, 0, 12);
        // 0 = 旧版 mm3_ui.dll 未写该字段，保留 settings.ini 已加载值。
        if (n.FilterStrength is >= 1 and <= 100)
        {
            FilterStrength = n.FilterStrength;
        }
        BottomFilter = (GraphicsFilter)Math.Clamp(n.BottomFilter, 0, 12);
        if (n.BottomFilterStrength is >= 1 and <= 100)
        {
            BottomFilterStrength = n.BottomFilterStrength;
        }
        FastForwardSpeed = Math.Clamp(n.FastForwardSpeed, 0, 2);
        PauseUnfocused = n.PauseUnfocused != 0;
        FieldCameraDist = Math.Clamp(n.FieldCameraDist, 0, 3);
        BattleCameraZoom = Math.Clamp(n.BattleCameraZoom, 0, 3);
        BattleHudSplit = n.BattleHudSplit != 0;
        // 0 = 旧版 mm3_ui.dll 未写该字段，保留 settings.ini 已加载值。
        if (n.BattleTransitionMode is >= 1 and <= 10)
            BattleTransitionMode = n.BattleTransitionMode - 1;
        if (n.BattleTransitionStrength is >= 1 and <= 100)
            BattleTransitionStrength = n.BattleTransitionStrength;
        TankReplaceConfirm = n.TankReplaceConfirm != 0;
        // 0 = 旧版 mm3_ui.dll 未写该字段，保留 settings.ini 已加载值。
        if (n.UiStyle is 1 or 2)
            UiStyle = n.UiStyle;
        TankMenuYSwitch = n.TankMenuYSwitch != 0;
        RmiWindowed = n.RmiWindowed != 0;
        RmiWindowedDebug = n.RmiWindowedDebug != 0;
        NpcDialogueGlyphDebug = n.NpcDialogueGlyphDebug != 0;
        DisabledNpcDialogueModes = n.DisabledNpcDialogueModes;
        HdDialogText = n.HdDialogText != 0;
        HdDialogFont = Math.Clamp(n.HdDialogFont, 0, 3);
        HdDialogSize = Math.Clamp(n.HdDialogSize, 0, 4);
        HdDialogTint = Math.Clamp(n.HdDialogTint, 0, 4);
        StampShopSellUi = n.StampShopSellUi != 0;
        StampShopSellUiDebug = n.StampShopSellUiDebug != 0;
        GuideEncounter = n.GuideEncounter != 0;
        BountyEncounter = n.BountyEncounter != 0;
        GuideEncounterMixNeighbors = n.GuideEncounterMixNeighbors != 0;
        GuideEncounterMaxEnemies = Math.Clamp(n.GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
        VehiclePassengers = n.VehiclePassengers != 0;
        // 载具乘坐调整子项:全 0 表示旧版 mm3_ui.dll 没有写这两个字段,保留 settings.ini 已加载的值。
        // 新 UI 写入的每个上限都在 1..4,不会全 0,所以不会把「允许狗上车=关」误判成旧版。
        var vehicleNative = n; // 局部可寻址副本,fixed 缓冲区才能隐式取指针。
        bool legacyVehicleOptions = true;
        for (int i = 0; i < VehicleSeatLimits.Length; i++)
            if (vehicleNative.VehicleSeatLimits[i] != 0) { legacyVehicleOptions = false; break; }
        if (!legacyVehicleOptions)
        {
            AllowDogVehicle = vehicleNative.AllowDogVehicle != 0;
            for (int i = 0; i < VehicleSeatLimits.Length; i++)
                VehicleSeatLimits[i] = Math.Clamp(vehicleNative.VehicleSeatLimits[i], 1, 4);
        }
        BattleAttackMemoryMode = Math.Clamp(n.BattleAttackMemoryMode, 0, 2);
        BattleActionGap = Math.Clamp(n.BattleActionGap, 1, 4);
        BattleAnimationSpeed = n.BattleAnimationSpeed == 2 ? 2 : 1;
        SubjobDedup = n.SubjobDedup != 0;
        ScrapTransfer = n.ScrapTransfer != 0;
        Subjobs = n.Subjobs != 0;
        BattleSettlement = n.BattleSettlement != 0;
        BattleMessageSpeed = n.BattleMessageSpeed == -1 ? -1 : Math.Clamp(n.BattleMessageSpeed, 1, 4);
        BattleBikeSkills = n.BattleBikeSkills != 0;
        BattleActorHighlight = n.BattleActorHighlight != 0;
        BattleCommands = n.BattleCommands != 0;
        unsafeSavestate = n.AllowUnsafeSavestate != 0;
        ActorColor = Math.Clamp(n.ActorColor, 0, 7);
        ActorSpeed = Math.Clamp(n.ActorSpeed, 0, 200);
        ActorWidth = Math.Clamp(n.ActorWidth, 50, 200);
        ActorRed = Math.Clamp(n.ActorRed, 0, 255);
        ActorGreen = Math.Clamp(n.ActorGreen, 0, 255);
        ActorBlue = Math.Clamp(n.ActorBlue, 0, 255);
        BattleTransformControl = n.BattleTransformControl != 0;
        BattleTransformAutoRelease = n.BattleTransformAutoRelease != 0;
        BattleTransformReleaseHpPercent = Math.Clamp(n.BattleTransformReleaseHpPercent, 0, 99);
        BattleRoarArmorPercent = Math.Clamp(n.BattleRoarArmorPercent, 0, 100);
        BattleRoarExtraActionPercent = Math.Clamp(n.BattleRoarExtraActionPercent, 0, 100);
        BattleSteelClawDamagePercent = Math.Clamp(n.BattleSteelClawDamagePercent, 10, 300);
        BattleAtSlashDamagePercent = Math.Clamp(n.BattleAtSlashDamagePercent, 10, 300);
        BattleHunterKillerDamagePercent = Math.Clamp(n.BattleHunterKillerDamagePercent, 10, 300);
        EnemyHpScope = Math.Clamp(n.EnemyHpScope, 0, 3);
        EnemyHpStyle = Math.Clamp(n.EnemyHpStyle, 0, 2);
        // 战斗调试两个字段是追加在末尾的:旧版 mm3_ui.dll 不会写它们(整块留 0),
        // 这时保留 settings.ini 里已加载的值,避免把「关闭 / ×1」误判成旧版。
        NgDifficulty = n.NgDifficulty != 0;
        EnemyForceDefaults = n.EnemyForceDefaults != 0;
        if (n.EnemyHpPct > 0) EnemyHpPct = Math.Clamp(n.EnemyHpPct, 1, MaxEnemyHpPct);
        if (n.EnemyAttackPct > 0) EnemyAttackPct = Math.Clamp(n.EnemyAttackPct, 1, MaxEnemyStatPct);
        if (n.EnemyDefensePct > 0) EnemyDefensePct = Math.Clamp(n.EnemyDefensePct, 1, MaxEnemyStatPct);
        if (n.EnemySpeedPct > 0) EnemySpeedPct = Math.Clamp(n.EnemySpeedPct, 1, MaxEnemyStatPct);
        if (n.EnemyHpPct > 0) EnemyStatsHud = n.EnemyStatsHud != 0;
        if (n.BattleEnemyHpOverride != 0 || n.BattleEnemyDamageMult != 0)
        {
            EnemyHpOverride = Math.Clamp(n.BattleEnemyHpOverride, 0, MaxEnemyHpOverride);
            EnemyDamageMultiplier = Math.Clamp(n.BattleEnemyDamageMult, 1, 5);
        }
        // 新 UI 写入 0/1;旧版 mm3_ui.dll 该字段落在未初始化区,默认 0(关),直接读即可。
        HdStatusOverlay = n.HdStatusOverlay != 0;
        // 0 = 旧版 mm3_ui.dll 没有该字段,保留 settings.ini 里已加载的比例,避免被清零。
        if (n.HorizontalSplitBias is >= 1 and <= 301)
        {
            HorizontalSplit = n.HorizontalSplitBias - 151;
        }
        if (n.HorizontalSmallPosBias is >= 1 and <= 3)
        {
            HorizontalSmallPos = n.HorizontalSmallPosBias - 1;
        }
        EncounterRateOpt = n.EncounterRateOpt != 0;
        ShowPerfOverlay = n.ShowPerfOverlay != 0;
        RenderScale3D = TryNormalizeRenderScale3D(n.RenderScale3D, out int renderScale) ? renderScale : 4;
        CpuBudgetMode = Math.Clamp(n.CpuBudgetMode, 0, 2);
        HdBattleBg = n.HdBattleBg != 0;
        Fps120Experimental = n.Fps120Experimental != 0;

        // 追加字段:旧版 mm3_ui.dll 不认识 overlay_flags / cheat_flags / wan_* 时会把整块留成 0,
        // 这时保持宿主已保存的配置,避免把服务器地址 / 端口 / 昵称 / 叠加层位掩码清空。
        var wan = n;
        string incomingUrl = ReadFixedUtf8(wan.WanServerUrl, WanServerUrlCapacity);
        string incomingNick = ReadFixedUtf8(wan.WanNickname, WanNicknameCapacity);
        bool legacyWanBlock = wan.OverlayFlags == 0
                              && wan.CheatFlags == 0u
                              && wan.CheatFlagsHi == 0u
                              && wan.WanUdpPort == 0
                              && incomingUrl.Length == 0
                              && incomingNick.Length == 0;
        if (!legacyWanBlock)
        {
            OverlayFlags = wan.OverlayFlags & 0x0F;
            // 低 32 位来自 cheat_flags,高 23 位来自 cheat_flags_hi,合成 55 位 ulong 位掩码。
            CheatFlags = ((ulong)wan.CheatFlags) | (((ulong)(wan.CheatFlagsHi & CheatFlagsHiMask)) << 32);
            CheatFlags &= CheatFlagsMask;
            if (wan.WanUdpPort is >= 1 and <= 65535)
            {
                WanUdpPort = wan.WanUdpPort;
            }

            if (incomingUrl.Length > 0)
            {
                WanServerUrl = incomingUrl;
            }

            if (incomingNick.Length > 0)
            {
                WanNickname = incomingNick;
            }
        }

        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            KeyScancodes[i] = n.KeyBindings[i];
            PadBindings[i] = n.PadBindings[i];
        }
    }

    /// <summary>把文本写入定长 <c>fixed byte[]</c>(UTF-8),保证 NUL 结尾且不截断多字节字符。</summary>
    private static void WriteFixedUtf8(byte* dest, int capacity, string? value, string fallback)
    {
        if (dest is null || capacity <= 0)
        {
            return;
        }

        string text = string.IsNullOrWhiteSpace(value) ? fallback : value!.Trim();
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int written = Math.Min(utf8.Length, capacity - 1);
        if (written < utf8.Length)
        {
            // 截断点落在多字节字符中间时回退到字符边界,避免写出非法 UTF-8。
            while (written > 0 && (utf8[written] & 0xC0) == 0x80)
            {
                written--;
            }
        }

        for (int i = 0; i < written; i++)
        {
            dest[i] = utf8[i];
        }

        dest[written] = 0;
    }

    /// <summary>从定长 <c>fixed byte[]</c> 读取 UTF-8 文本(遇 NUL 或容量上限即停)。</summary>
    private static string ReadFixedUtf8(byte* src, int capacity)
    {
        if (src is null || capacity <= 0)
        {
            return "";
        }

        int len = 0;
        while (len < capacity && src[len] != 0)
        {
            len++;
        }

        return len == 0 ? "" : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(src, len));
    }

    /// <summary>
    /// 解析 <c>cheats.flags</c>:优先十进制 ulong(兼容旧版 uint 值),也接受 <c>0x</c> 十六进制写法。
    /// </summary>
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

    /// <summary>3D 内部渲染倍率是否合法：只接受 1 / 2 / 3 / 4（与 mm3_ui_api.h 的 render_scale_3d 一致）。</summary>
    public static bool IsValidRenderScale3D(int scale) => scale is 1 or 2 or 3 or 4;

    /// <summary>
    /// 归一化 3D 内部渲染倍率：1 / 2 / 3 / 4 原样接受；
    /// 旧配置里的 6×/8× 兼容降级为 4×(1024×768 推荐)，其它非法值返回 false 回退默认 4×。
    /// </summary>
    public static bool TryNormalizeRenderScale3D(int raw, out int scale)
    {
        switch (raw)
        {
            case 1: scale = 1; return true;
            case 2: scale = 2; return true;
            case 3: scale = 3; return true;
            default:
                // 4×(1024×768 推荐)及以上（含旧配置的 6×/8×）统一归一化为 4×。
                if (raw >= 4)
                {
                    scale = 4;
                    return true;
                }
                scale = 4;
                return false;
        }
    }

    public int GetPipPercent() => PipSize switch
    {
        6 => 12,
        7 => 16,
        8 => 20,
        0 => 25,
        2 => 42,
        3 => 52,
        4 => 62,
        5 => 72,
        _ => 33,
    };

    public float GetFieldCameraScale() => FieldCameraDist switch
    {
        1 => 1.15f,
        2 => 1.30f,
        3 => 1.45f,
        _ => 1.00f,
    };

    public double GetBattleCameraZoom() => BattleCameraZoom switch
    {
        1 => 1.15,
        2 => 1.25,
        3 => 1.35,
        _ => 1.00,
    };

    public float GetFastForwardMultiplier() => FastForwardSpeed switch
    {
        1 => 4.0f,
        2 => 0.0f,
        _ => 2.0f,
    };

    // 默认关闭(半即时存档安全模式)；在即时存档界面切换或手动配置时写入 settings.ini。
    private const string UnsafeSaveKey = "debug.allow_unsafe_savestate";
    private const string AutoSaveEnabledKey = "savestate.auto_enabled";
    private const string AutoSaveIntervalKey = "savestate.auto_interval_min";
    private bool? unsafeSavestate;
    internal bool AllowUnsafeSavestate
    {
        get => unsafeSavestate == true;
        set => unsafeSavestate = value;
    }

    /// <summary>后台自动即时存档开关（默认开启，不占用 Mm3UiSettings ABI）。</summary>
    internal bool AutoSaveEnabled { get; set; } = true;
    /// <summary>后台自动即时存档间隔（分钟，默认 10，范围 1..60）。</summary>
    internal int AutoSaveIntervalMinutes { get; set; } = 10;

    /// <summary>
    /// 分层加载配置：代码默认值 -> 随包默认 (<paramref name="defaultsPath"/>) -> 玩家覆盖 (<paramref name="userPath"/>)。
    /// 若 <paramref name="userPath"/> 尚不存在且存在旧版 <paramref name="legacyUserPath"/>，则自动回退读取旧配置。
    /// </summary>
    public static (HostSettings Effective, HostSettings Defaults) LoadLayered(
        string defaultsPath, string userPath, string? legacyUserPath = null)
    {
        var defaults = Load(defaultsPath);
        string activeUserPath = File.Exists(userPath)
            ? userPath
            : (!string.IsNullOrWhiteSpace(legacyUserPath) && File.Exists(legacyUserPath) ? legacyUserPath : userPath);
        if (!File.Exists(activeUserPath))
        {
            return (Load(defaultsPath), defaults);
        }

        // 先加载 defaults 作为基底，再用玩家文件覆盖其上的已配置键。
        var effective = Load(defaultsPath);
        ApplyFile(effective, activeUserPath);
        return (effective, defaults);
    }

    public static HostSettings Load(string path)
    {
        var s = new HostSettings();
        ApplyFile(s, path);
        return s;
    }

    private static void ApplyFile(HostSettings s, string path)
    {
        if (!File.Exists(path)) return;

        bool? bountyEncounterOverride = null;
        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "ui.language":
                    s.Language = val switch
                    {
                        "zh-CN" => AppLanguage.ZhCn,
                        "zh-TW" => AppLanguage.ZhTw,
                        "en" => AppLanguage.En,
                        "ja" => AppLanguage.Ja,
                        _ => s.Language,
                    };
                    break;
                case "ui.skip_launcher":
                    if (bool.TryParse(val, out bool sl)) s.SkipLauncher = sl;
                    break;
                case "ui.scale":
                    if (float.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, out float us)) s.UiScale = us;
                    break;
                case "rom.path":
                    if (!string.IsNullOrWhiteSpace(val)) s.CustomRomPath = val;
                    break;
                case "display.layout":
                    s.Layout = val switch
                    {
                        "stacked" => ScreenLayoutMode.Stacked,
                        "top" => ScreenLayoutMode.TopOnly,
                        "bottom" => ScreenLayoutMode.BottomOnly,
                        "auto" => ScreenLayoutMode.Auto3D,
                        "horizontal" => ScreenLayoutMode.Horizontal,
                        "corner" => ScreenLayoutMode.CornerOverlay,
                        "custom" => ScreenLayoutMode.Custom,
                        _ => s.Layout,
                    };
                    break;
                case "display.horizontal_split":
                    if (int.TryParse(val, out int hsplit)) s.HorizontalSplit = Math.Clamp(hsplit, -150, 150);
                    break;
                case "display.horizontal_small_pos":
                    if (int.TryParse(val, out int hpos)) s.HorizontalSmallPos = Math.Clamp(hpos, 0, 2);
                    break;
                case "display.pip_corner":
                    s.PipCorner = val switch
                    {
                        "topleft" => PipCorner.TopLeft,
                        "topright" => PipCorner.TopRight,
                        "bottomleft" => PipCorner.BottomLeft,
                        "bottomright" => PipCorner.BottomRight,
                        _ => s.PipCorner,
                    };
                    break;
                case "display.pip_size":
                    s.PipSize = val switch
                    {
                        "tiny" => 6,
                        "xsmall" => 7,
                        "mini" => 8,
                        "small" => 0,
                        "large" => 2,
                        "xlarge" => 3,
                        "2xlarge" => 4,
                        "max" => 5,
                        "medium" => 1,
                        _ => s.PipSize,
                    };
                    break;
                case "display.pip_border_width":
                    if (int.TryParse(val, out int pipBorderWidth))
                    {
                        s.PipBorderWidth = Math.Clamp(pipBorderWidth, ViewOptions.MinPipBorderWidth, ViewOptions.MaxPipBorderWidth);
                    }
                    break;
                case "display.pip_prefer_outside":
                    if (bool.TryParse(val, out bool ppo)) s.PipPreferOutside = ppo;
                    break;
                case "display.filter":
                    s.Filter = val switch
                    {
                        "pixel" => GraphicsFilter.Pixel,
                        "smooth" => GraphicsFilter.Smooth,
                        "sharp" => GraphicsFilter.Sharp,
                        "scanline" => GraphicsFilter.Scanline,
                        "lcd" => GraphicsFilter.Lcd,
                        "nds" => GraphicsFilter.NdsColor,
                        "brightness" => GraphicsFilter.Brightness,
                        "saturation" => GraphicsFilter.Saturation,
                        "ntsc" => GraphicsFilter.Ntsc,
                        "ultrasharp" => GraphicsFilter.UltraSharp,
                        "dmg" => GraphicsFilter.Dmg,
                        "hd" => GraphicsFilter.HdEnhance,
                        "auto" => GraphicsFilter.Auto,
                        _ => s.Filter,
                    };
                    break;
                case "display.filter_strength":
                    if (int.TryParse(val, out int fstrength)) s.FilterStrength = Math.Clamp(fstrength, 0, 100);
                    break;
                case "display.bottom_filter":
                    s.BottomFilter = val switch
                    {
                        "pixel" => GraphicsFilter.Pixel,
                        "smooth" => GraphicsFilter.Smooth,
                        "sharp" => GraphicsFilter.Sharp,
                        "scanline" => GraphicsFilter.Scanline,
                        "lcd" => GraphicsFilter.Lcd,
                        "nds" => GraphicsFilter.NdsColor,
                        "brightness" => GraphicsFilter.Brightness,
                        "saturation" => GraphicsFilter.Saturation,
                        "ntsc" => GraphicsFilter.Ntsc,
                        "ultrasharp" => GraphicsFilter.UltraSharp,
                        "dmg" => GraphicsFilter.Dmg,
                        "hd" => GraphicsFilter.HdEnhance,
                        "auto" => GraphicsFilter.Auto,
                        _ => s.BottomFilter,
                    };
                    break;
                case "display.bottom_filter_strength":
                    if (int.TryParse(val, out int bstrength)) s.BottomFilterStrength = Math.Clamp(bstrength, 0, 100);
                    break;
                case "display.swap":
                    if (bool.TryParse(val, out bool swap)) s.SwapScreens = swap;
                    break;
                case "display.scale":
                    if (int.TryParse(val, out int scale)) s.Scale = Math.Clamp(scale, 1, 6);
                    break;
                case "display.fullscreen":
                    if (bool.TryParse(val, out bool fs)) s.Fullscreen = fs;
                    break;
                case "display.margin_width":
                    if (int.TryParse(val, out int mw)) s.MarginWidth = Math.Clamp(mw, 0, 64);
                    break;
                case "display.field_camera_dist":
                    if (int.TryParse(val, out int fcd)) s.FieldCameraDist = Math.Clamp(fcd, 0, 3);
                    break;
                case "display.battle_camera_zoom":
                    if (int.TryParse(val, out int bcz)) s.BattleCameraZoom = Math.Clamp(bcz, 0, 3);
                    break;
                case "display.battle_hud_split":
                    if (bool.TryParse(val, out bool bhs)) s.BattleHudSplit = bhs;
                    break;
                case "display.battle_transition_mode":
                    if (int.TryParse(val, out int btm) && btm is >= 0 and <= 9) s.BattleTransitionMode = btm;
                    break;
                case "display.battle_transition_strength":
                    if (int.TryParse(val, out int bts)) s.BattleTransitionStrength = Math.Clamp(bts, 1, 100);
                    break;
                case "display.overlay_layouts":
                    s.OverlayLayouts = val ?? "";
                    break;
                case "display.custom_screen_layout":
                    s.CustomScreenLayout = val ?? "";
                    break;
                case "display.enemy_hp_scope":
                    if (int.TryParse(val, out int scope) && scope is >= 0 and <= 3) s.EnemyHpScope = scope;
                    break;
                case "display.enemy_hp_style":
                    if (int.TryParse(val, out int style) && style is >= 0 and <= 2) s.EnemyHpStyle = style;
                    break;
                case "battle.enemy_hp_override":
                    // 0 关闭，正数使用宿主的扩展血量上限。
                    if (int.TryParse(val, out int hpOverride)) s.EnemyHpOverride = Math.Clamp(hpOverride, 0, MaxEnemyHpOverride);
                    break;
                case "battle.action_gap":
                    if (int.TryParse(val, out int actionGap) && actionGap is >= 1 and <= 4) s.BattleActionGap = actionGap;
                    break;
                case "battle.animation_speed":
                    if (int.TryParse(val, out int animationSpeed) && animationSpeed is 1 or 2)
                        s.BattleAnimationSpeed = animationSpeed;
                    break;
                case "gameplay.subjob_dedup":
                    if (bool.TryParse(val, out bool dedup)) s.SubjobDedup = dedup;
                    break;
                case "gameplay.scrap_transfer":
                    if (bool.TryParse(val, out bool scrap)) s.ScrapTransfer = scrap;
                    break;
                case "gameplay.subjobs":
                    if (bool.TryParse(val, out bool subjobs))
                    {
                        s.Subjobs = subjobs;
                        s.SubjobsConfigured = true;
                    }
                    break;
                case "battle.settlement":
                    if (bool.TryParse(val, out bool settlement)) s.BattleSettlement = settlement;
                    break;
                case "battle.message_speed":
                    if (int.TryParse(val, out int messageSpeed) && messageSpeed is -1 or >= 1 and <= 4) s.BattleMessageSpeed = messageSpeed;
                    break;
                case "battle.attack_memory":
                    if (int.TryParse(val, out int memoryMode)) s.BattleAttackMemoryMode = Math.Clamp(memoryMode, 0, 2);
                    break;
                case "battle.steel_claw_damage_percent":
                    if (int.TryParse(val, out int steelclawDamage)) s.BattleSteelClawDamagePercent = Math.Clamp(steelclawDamage, 10, 300);
                    break;
                case "battle.at_slash_damage_percent":
                    if (int.TryParse(val, out int atslashDamage)) s.BattleAtSlashDamagePercent = Math.Clamp(atslashDamage, 10, 300);
                    break;
                case "battle.hunter_killer_damage_percent":
                    if (int.TryParse(val, out int hunterkillerDamage)) s.BattleHunterKillerDamagePercent = Math.Clamp(hunterkillerDamage, 10, 300);
                    break;
                case "battle.roar_extra_action_percent":
                    if (int.TryParse(val, out int extraActionPercent)) s.BattleRoarExtraActionPercent = Math.Clamp(extraActionPercent, 0, 100);
                    break;
                case "battle.roar_armor_percent":
                    if (int.TryParse(val, out int roarArmorPercent)) s.BattleRoarArmorPercent = Math.Clamp(roarArmorPercent, 0, 100);
                    break;
                case "battle.transform_release_hp_percent":
                    if (int.TryParse(val, out int releaseHpPercent)) s.BattleTransformReleaseHpPercent = Math.Clamp(releaseHpPercent, 0, 99);
                    break;
                case "battle.transform_auto_release":
                    if (bool.TryParse(val, out bool autoRelease)) s.BattleTransformAutoRelease = autoRelease;
                    break;
                case "battle.actor_color":
                    if (int.TryParse(val, out int actorColor)) s.ActorColor = Math.Clamp(actorColor, 0, 7);
                    break;
                case "battle.actor_speed":
                    if (int.TryParse(val, out int actorSpeed)) s.ActorSpeed = Math.Clamp(actorSpeed, 0, 200);
                    break;
                case "battle.actor_width":
                    if (int.TryParse(val, out int actorWidth)) s.ActorWidth = Math.Clamp(actorWidth, 50, 200);
                    break;
                case "battle.actor_red":
                    if (int.TryParse(val, out int actorRed)) s.ActorRed = Math.Clamp(actorRed, 0, 255);
                    break;
                case "battle.actor_green":
                    if (int.TryParse(val, out int actorGreen)) s.ActorGreen = Math.Clamp(actorGreen, 0, 255);
                    break;
                case "battle.actor_blue":
                    if (int.TryParse(val, out int actorBlue)) s.ActorBlue = Math.Clamp(actorBlue, 0, 255);
                    break;
                case "battle.commands":
                    if (bool.TryParse(val, out bool commands)) s.BattleCommands = commands;
                    break;
                case "battle.actor_highlight":
                    if (bool.TryParse(val, out bool highlight)) s.BattleActorHighlight = highlight;
                    break;
                case "battle.bike_skills":
                    if (bool.TryParse(val, out bool bikeSkills)) s.BattleBikeSkills = bikeSkills;
                    break;
                case "battle.transform_control":
                    if (bool.TryParse(val, out bool transformControl)) s.BattleTransformControl = transformControl;
                    break;
                case "experimental.ng_difficulty":
                    if (bool.TryParse(val, out bool ng)) s.NgDifficulty = ng;
                    break;
                case "battle.enemy_force_defaults":
                    if (bool.TryParse(val, out bool forceStats)) s.EnemyForceDefaults = forceStats;
                    break;
                case "battle.enemy_hp_pct":
                    if (int.TryParse(val, out int enemyHp)) s.EnemyHpPct = Math.Clamp(enemyHp, 1, MaxEnemyHpPct);
                    break;
                case "battle.enemy_attack_pct":
                    if (int.TryParse(val, out int enemyAttack)) s.EnemyAttackPct = Math.Clamp(enemyAttack, 1, MaxEnemyStatPct);
                    break;
                case "battle.enemy_defense_pct":
                    if (int.TryParse(val, out int enemyDefense)) s.EnemyDefensePct = Math.Clamp(enemyDefense, 1, MaxEnemyStatPct);
                    break;
                case "battle.enemy_speed_pct":
                    if (int.TryParse(val, out int enemySpeed)) s.EnemySpeedPct = Math.Clamp(enemySpeed, 1, MaxEnemyStatPct);
                    break;
                case "battle.enemy_stats_hud":
                    if (bool.TryParse(val, out bool statsHud)) s.EnemyStatsHud = statsHud;
                    break;
                case "battle.enemy_damage_multiplier":
                    // 倍率范围 1..5(1 = 原版),非法值回落到 1。
                    if (int.TryParse(val, out int mult)) s.EnemyDamageMultiplier = Math.Clamp(mult, 1, 5);
                    break;
                case "gameplay.vehicle_passengers":
                    if (bool.TryParse(val, out bool passengers)) s.VehiclePassengers = passengers;
                    break;
                case "gameplay.allow_dog_vehicle":
                    // 旧配置缺键时保持默认 true(允许狗上车)。
                    if (bool.TryParse(val, out bool allowDog)) s.AllowDogVehicle = allowDog;
                    break;
                case "gameplay.vehicle_seat_limits":
                    // 缺键 / 项数不足时保持默认 4；每项裁剪到 1..4。
                    string[] limitParts = val.Split(',', StringSplitOptions.TrimEntries);
                    for (int i = 0; i < limitParts.Length && i < s.VehicleSeatLimits.Length; i++)
                        if (int.TryParse(limitParts[i], out int seatLimit))
                            s.VehicleSeatLimits[i] = Math.Clamp(seatLimit, 1, 4);
                    break;
                case "gameplay.hd_dialog_text":
                    if (bool.TryParse(val, out bool hdText)) s.HdDialogText = hdText;
                    break;
                case "gameplay.hd_dialog_font":
                    if (int.TryParse(val, out int vHdDialogFont) && vHdDialogFont is >= 0 and <= 3) s.HdDialogFont = vHdDialogFont;
                    break;
                case "gameplay.hd_dialog_size":
                    if (int.TryParse(val, out int vHdDialogSize) && vHdDialogSize is >= 0 and <= 4) s.HdDialogSize = vHdDialogSize;
                    break;
                case "gameplay.hd_dialog_tint":
                    if (int.TryParse(val, out int vHdDialogTint) && vHdDialogTint is >= 0 and <= 4) s.HdDialogTint = vHdDialogTint;
                    break;
                case "gameplay.rmi_windowed":
                    if (bool.TryParse(val, out bool rmiWindowed)) s.RmiWindowed = rmiWindowed;
                    break;
                case "gameplay.npc_dialogue_glyph_debug":
                    if (bool.TryParse(val, out bool glyphDebug)) s.NpcDialogueGlyphDebug = glyphDebug;
                    break;
                case "gameplay.disabled_npc_dialogue_modes":
                    if (int.TryParse(val, out int disabledModes) && disabledModes >= 0)
                        s.DisabledNpcDialogueModes = disabledModes;
                    break;
                case "gameplay.rmi_windowed_debug":
                    if (bool.TryParse(val, out bool rmiDebug)) s.RmiWindowedDebug = rmiDebug;
                    break;
                case "gameplay.stamp_shop_sell_ui":
                    if (bool.TryParse(val, out bool sellUi)) s.StampShopSellUi = sellUi;
                    break;
                case "gameplay.stamp_shop_sell_ui_debug":
                    if (bool.TryParse(val, out bool sellUiDebug)) s.StampShopSellUiDebug = sellUiDebug;
                    break;
                case "gameplay.tank_menu_y_switch":
                    if (bool.TryParse(val, out bool tankY)) s.TankMenuYSwitch = tankY;
                    break;
                case "gameplay.tank_replace_confirm":
                    if (bool.TryParse(val, out bool tankReplaceConfirm)) s.TankReplaceConfirm = tankReplaceConfirm;
                    break;
                case "ui.style":
                    if (val.Equals("classic", StringComparison.OrdinalIgnoreCase) || val == "2")
                        s.UiStyle = 2;
                    else if (val.Equals("terminal", StringComparison.OrdinalIgnoreCase) || val == "1")
                        s.UiStyle = 1;
                    break;
                case "gameplay.guide_encounter":
                    if (bool.TryParse(val, out bool guideEncounter)) s.GuideEncounter = guideEncounter;
                    break;
                case "gameplay.bounty_encounter":
                    if (bool.TryParse(val, out bool bountyEncounter)) bountyEncounterOverride = bountyEncounter;
                    break;
                case "gameplay.guide_encounter_mix_neighbors":
                    if (bool.TryParse(val, out bool mixNeighbors)) s.GuideEncounterMixNeighbors = mixNeighbors;
                    break;
                case "gameplay.guide_encounter_max_enemies":
                    if (int.TryParse(val, out int maxEnemies))
                        s.GuideEncounterMaxEnemies = Math.Clamp(maxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies);
                    break;
                case "gameplay.encounter_rate_opt":
                    if (bool.TryParse(val, out bool ero)) s.EncounterRateOpt = ero;
                    break;
                case "display.perf_overlay":
                    if (bool.TryParse(val, out bool po)) s.ShowPerfOverlay = po;
                    break;
                case "video.hd_status_overlay":
                    if (bool.TryParse(val, out bool hso)) s.HdStatusOverlay = hso;
                    break;
                case "video.render_scale_3d":
                    // 旧 INI 里的 8× 兼容降级映射为 6×，其它非法值保持默认。
                    if (int.TryParse(val, out int rs3) && TryNormalizeRenderScale3D(rs3, out int nrs3)) s.RenderScale3D = nrs3;
                    break;
                case UnsafeSaveKey:
                    s.unsafeSavestate = val == "1";
                    break;
                case AutoSaveEnabledKey:
                    if (bool.TryParse(val, out bool ase)) s.AutoSaveEnabled = ase;
                    break;
                case AutoSaveIntervalKey:
                    if (int.TryParse(val, out int asi)) s.AutoSaveIntervalMinutes = Math.Clamp(asi, 1, 60);
                    break;
                case "performance.cpu_budget_mode":
                    if (int.TryParse(val, out int cbm)) s.CpuBudgetMode = Math.Clamp(cbm, 0, 2);
                    break;
                case "video.hd_battle_bg":
                    if (bool.TryParse(val, out bool hdbg)) s.HdBattleBg = hdbg;
                    break;
                case "video.fps_120_experimental":
                    // 实验性 120FPS 模式:缺键 / 非布尔值时保持默认 false(100% 原版基线)。
                    if (bool.TryParse(val, out bool fps120)) s.Fps120Experimental = fps120;
                    break;
                case "video.overlay_flags":
                    // 叠加层位掩码:只保留低 4 位(与 mm3_ui_api.h 的 overlay_flags 约定一致)。
                    if (int.TryParse(val, out int oflags)) s.OverlayFlags = oflags & 0x0F;
                    break;
                case "cheats.flags":
                    // 金手指 64 位位掩码:按 ulong 读写,兼容旧版仅 uint 的十进制值(也接受 0x 前缀)。
                    if (TryParseCheatFlags(val, out ulong cflags)) s.CheatFlags = cflags & CheatFlagsMask;
                    break;
                case "wan.server_url":
                    // 旧版默认地址 http://ffzsws.top:8787 已下线, 读到它时自动迁移到新的 HTTPS 入口。
                    if (!string.IsNullOrWhiteSpace(val)) s.WanServerUrl = WanMultiplayer.MigrateLegacyServerUrl(val);
                    break;
                case "wan.udp_port":
                    // 非法 / 越界端口保持默认 8788,保证旧 ini 或缺键时行为不变。
                    if (int.TryParse(val, out int wport) && wport is >= 1 and <= 65535) s.WanUdpPort = wport;
                    break;
                case "wan.nickname":
                    if (!string.IsNullOrWhiteSpace(val)) s.WanNickname = val.Trim();
                    break;
                case "emulation.ff_speed":
                    s.FastForwardSpeed = val switch
                    {
                        "4x" => 1,
                        "max" => 2,
                        "2x" => 0,
                        _ => s.FastForwardSpeed,
                    };
                    break;
                case "emulation.pause_unfocused":
                    if (bool.TryParse(val, out bool pu)) s.PauseUnfocused = pu;
                    break;
                case "audio.volume":
                    if (int.TryParse(val, out int vol)) s.Volume = Math.Clamp(vol, 0, 100);
                    break;
                case "audio.muted":
                    if (bool.TryParse(val, out bool muted)) s.Muted = muted;
                    break;
                default:
                    if (key.StartsWith("controls.scancode.", StringComparison.Ordinal) &&
                        Enum.TryParse<ControlSlot>(key["controls.scancode.".Length..], true, out var scSlot) &&
                        int.TryParse(val, out int sc) && sc >= 0 && sc < 512)
                    {
                        s.KeyScancodes[(int)scSlot] = sc;
                    }
                    else if (key.StartsWith("controls.pad.", StringComparison.Ordinal) &&
                             Enum.TryParse<ControlSlot>(key["controls.pad.".Length..], true, out var pSlot) &&
                             int.TryParse(val, out int pb))
                    {
                        s.PadBindings[(int)pSlot] = pb;
                    }
                    break;
            }
        }
        // 旧配置的图鉴诱敌开关曾同时控制两个入口。
        s.BountyEncounter = bountyEncounterOverride ?? s.GuideEncounter;
    }

    private static string FilterName(GraphicsFilter filter) => filter switch
    {
        GraphicsFilter.Pixel => "pixel",
        GraphicsFilter.Smooth => "smooth",
        GraphicsFilter.Sharp => "sharp",
        GraphicsFilter.Scanline => "scanline",
        GraphicsFilter.Lcd => "lcd",
        GraphicsFilter.NdsColor => "nds",
        GraphicsFilter.Brightness => "brightness",
        GraphicsFilter.Saturation => "saturation",
        GraphicsFilter.Ntsc => "ntsc",
        GraphicsFilter.UltraSharp => "ultrasharp",
        GraphicsFilter.Dmg => "dmg",
        GraphicsFilter.HdEnhance => "hd",
        _ => "auto",
    };

    public void Save(string path) => Save(path, defaults: null);

    /// <summary>
    /// 保存配置。传入 <paramref name="defaults"/> 时仅写出与默认基底不同的键（稀疏覆盖），
    /// 便于玩家迁移 <c>user/settings.ini</c> 到新版本时自动继承新版默认选项。
    /// </summary>
    public void Save(string path, HostSettings? defaults)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lines = BuildIniLines();
        if (defaults is not null)
        {
            var baseMap = ToKeyValueMap(defaults.BuildIniLines());
            var filtered = new List<string>
            {
                "# Metal Max 3 Static Recompilation User Overrides",
                "# 仅保存与随包默认 (data/defaults.ini) 不同的设置，更新版本时可直接复制 user/ 目录迁移。",
            };
            foreach (string line in lines)
            {
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                if (!baseMap.TryGetValue(key, out string? baseVal) || !string.Equals(val, baseVal, StringComparison.Ordinal))
                {
                    filtered.Add(line);
                }
            }
            File.WriteAllLines(path, filtered);
            return;
        }
        File.WriteAllLines(path, lines);
    }

    private static Dictionary<string, string> ToKeyValueMap(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in lines)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            map[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return map;
    }

    private List<string> BuildIniLines()
    {
        var lines = new List<string>
        {
            "# Metal Max 3 Static Recompilation Settings",
            $"ui.language = {Language switch { AppLanguage.ZhCn => "zh-CN", AppLanguage.ZhTw => "zh-TW", AppLanguage.En => "en", AppLanguage.Ja => "ja", _ => "zh-CN" }}",
            $"ui.skip_launcher = {(SkipLauncher ? "true" : "false")}",
            $"ui.scale = {UiScale.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"display.layout = {Layout switch { ScreenLayoutMode.Stacked => "stacked", ScreenLayoutMode.TopOnly => "top", ScreenLayoutMode.BottomOnly => "bottom", ScreenLayoutMode.Auto3D => "auto", ScreenLayoutMode.Horizontal => "horizontal", ScreenLayoutMode.CornerOverlay => "corner", ScreenLayoutMode.Custom => "custom", _ => "horizontal" }}",
            $"display.horizontal_split = {Math.Clamp(HorizontalSplit, -150, 150)}",
            $"display.horizontal_small_pos = {Math.Clamp(HorizontalSmallPos, 0, 2)}",
            $"display.pip_corner = {PipCorner switch { PipCorner.TopRight => "topright", PipCorner.BottomLeft => "bottomleft", PipCorner.BottomRight => "bottomright", _ => "topleft" }}",
            $"display.pip_size = {PipSize switch { 6 => "tiny", 7 => "xsmall", 8 => "mini", 0 => "small", 2 => "large", 3 => "xlarge", 4 => "2xlarge", 5 => "max", _ => "medium" }}",
            $"display.pip_border_width = {Math.Clamp(PipBorderWidth, ViewOptions.MinPipBorderWidth, ViewOptions.MaxPipBorderWidth)}",
            $"display.pip_prefer_outside = {(PipPreferOutside ? "true" : "false")}",
            $"display.filter = {FilterName(Filter)}",
            $"display.filter_strength = {Math.Clamp(FilterStrength, 0, 100)}",
            $"display.bottom_filter = {FilterName(BottomFilter)}",
            $"display.bottom_filter_strength = {Math.Clamp(BottomFilterStrength, 0, 100)}",
            $"display.swap = {(SwapScreens ? "true" : "false")}",
            $"display.scale = {Scale}",
            $"display.fullscreen = {(Fullscreen ? "true" : "false")}",
            $"display.margin_width = {MarginWidth}",
            $"display.field_camera_dist = {FieldCameraDist}",
            $"display.battle_camera_zoom = {BattleCameraZoom}",
            $"display.battle_hud_split = {(BattleHudSplit ? "true" : "false")}",
            $"display.battle_transition_mode = {Math.Clamp(BattleTransitionMode, 0, 9)}",
            $"display.battle_transition_strength = {Math.Clamp(BattleTransitionStrength, 1, 100)}",
            $"display.overlay_layouts = {OverlayLayouts}",
            $"display.custom_screen_layout = {CustomScreenLayout}",
            $"ui.style = {(UiStyle == 2 ? "classic" : "terminal")}",
            $"display.enemy_hp_scope = {EnemyHpScope}",
            $"display.enemy_hp_style = {EnemyHpStyle}",
            $"battle.enemy_hp_override = {Math.Clamp(EnemyHpOverride, 0, MaxEnemyHpOverride)}",
            $"battle.attack_memory = {BattleAttackMemoryMode}",
            $"battle.action_gap = {BattleActionGap}",
            $"battle.animation_speed = {BattleAnimationSpeed}",
            $"gameplay.subjob_dedup = {(SubjobDedup ? "true" : "false")}",
            $"gameplay.scrap_transfer = {(ScrapTransfer ? "true" : "false")}",
            $"gameplay.subjobs = {(Subjobs ? "true" : "false")}",
            $"battle.settlement = {(BattleSettlement ? "true" : "false")}",
            $"battle.message_speed = {BattleMessageSpeed}",
            $"battle.bike_skills = {(BattleBikeSkills ? "true" : "false")}",
            $"battle.actor_highlight = {(BattleActorHighlight ? "true" : "false")}",
            $"battle.commands = {(BattleCommands ? "true" : "false")}",
            $"battle.actor_color = {ActorColor}",
            $"battle.actor_speed = {ActorSpeed}",
            $"battle.actor_width = {ActorWidth}",
            $"battle.actor_red = {ActorRed}",
            $"battle.actor_green = {ActorGreen}",
            $"battle.actor_blue = {ActorBlue}",
            $"battle.transform_control = {(BattleTransformControl ? "true" : "false")}",
            $"battle.transform_auto_release = {(BattleTransformAutoRelease ? "true" : "false")}",
            $"battle.transform_release_hp_percent = {Math.Clamp(BattleTransformReleaseHpPercent, 0, 99)}",
            $"battle.roar_armor_percent = {Math.Clamp(BattleRoarArmorPercent, 0, 100)}",
            $"battle.roar_extra_action_percent = {Math.Clamp(BattleRoarExtraActionPercent, 0, 100)}",
            $"battle.steel_claw_damage_percent = {Math.Clamp(BattleSteelClawDamagePercent, 10, 300)}",
            $"battle.at_slash_damage_percent = {Math.Clamp(BattleAtSlashDamagePercent, 10, 300)}",
            $"battle.hunter_killer_damage_percent = {Math.Clamp(BattleHunterKillerDamagePercent, 10, 300)}",
            $"experimental.ng_difficulty = {(NgDifficulty ? "true" : "false")}",
            $"battle.enemy_force_defaults = {(EnemyForceDefaults ? "true" : "false")}",
            $"battle.enemy_hp_pct = {EnemyHpPct}",
            $"battle.enemy_attack_pct = {EnemyAttackPct}",
            $"battle.enemy_defense_pct = {EnemyDefensePct}",
            $"battle.enemy_speed_pct = {EnemySpeedPct}",
            $"battle.enemy_stats_hud = {(EnemyStatsHud ? "true" : "false")}",
            $"battle.enemy_damage_multiplier = {Math.Clamp(EnemyDamageMultiplier, 1, 5)}",
            $"gameplay.vehicle_passengers = {(VehiclePassengers ? "true" : "false")}",
            $"gameplay.allow_dog_vehicle = {(AllowDogVehicle ? "true" : "false")}",
            $"gameplay.vehicle_seat_limits = {string.Join(",", VehicleSeatLimits.Select(v => Math.Clamp(v, 1, 4)))}",
            $"gameplay.tank_menu_y_switch = {(TankMenuYSwitch ? "true" : "false")}",
            $"gameplay.tank_replace_confirm = {(TankReplaceConfirm ? "true" : "false")}",
            $"gameplay.rmi_windowed = {(RmiWindowed ? "true" : "false")}",
            $"gameplay.rmi_windowed_debug = {(RmiWindowedDebug ? "true" : "false")}",
            $"gameplay.npc_dialogue_glyph_debug = {(NpcDialogueGlyphDebug ? "true" : "false")}",
            $"gameplay.disabled_npc_dialogue_modes = {DisabledNpcDialogueModes}",
            $"gameplay.hd_dialog_text = {(HdDialogText ? "true" : "false")}",
            $"gameplay.hd_dialog_font = {HdDialogFont}",
            $"gameplay.hd_dialog_size = {HdDialogSize}",
            $"gameplay.hd_dialog_tint = {HdDialogTint}",
            $"gameplay.stamp_shop_sell_ui = {(StampShopSellUi ? "true" : "false")}",
            $"gameplay.stamp_shop_sell_ui_debug = {(StampShopSellUiDebug ? "true" : "false")}",
            $"gameplay.guide_encounter = {(GuideEncounter ? "true" : "false")}",
            $"gameplay.bounty_encounter = {(BountyEncounter ? "true" : "false")}",
            $"gameplay.guide_encounter_mix_neighbors = {(GuideEncounterMixNeighbors ? "true" : "false")}",
            $"gameplay.guide_encounter_max_enemies = {Math.Clamp(GuideEncounterMaxEnemies, 1, GuideEncounterInput.MaxCatalogEnemies)}",
            $"gameplay.encounter_rate_opt = {(EncounterRateOpt ? "true" : "false")}",
            $"display.perf_overlay = {(ShowPerfOverlay ? "true" : "false")}",
            $"video.hd_status_overlay = {(HdStatusOverlay ? "true" : "false")}",
            $"video.render_scale_3d = {RenderScale3D}",
            $"performance.cpu_budget_mode = {CpuBudgetMode}",
            $"video.hd_battle_bg = {(HdBattleBg ? "true" : "false")}",
            $"video.fps_120_experimental = {(Fps120Experimental ? "true" : "false")}",
            $"video.overlay_flags = {OverlayFlags & 0x0F}",
            $"cheats.flags = {CheatFlags & CheatFlagsMask}",
            $"wan.server_url = {WanServerUrl}",
            $"wan.udp_port = {Math.Clamp(WanUdpPort, 1, 65535)}",
            $"wan.nickname = {WanNickname}",
            $"emulation.ff_speed = {FastForwardSpeed switch { 1 => "4x", 2 => "max", _ => "2x" }}",
            $"emulation.pause_unfocused = {(PauseUnfocused ? "true" : "false")}",
            $"audio.volume = {Volume}",
            $"audio.muted = {(Muted ? "true" : "false")}",
        };
        if (!string.IsNullOrWhiteSpace(CustomRomPath))
        {
            lines.Add($"rom.path = {CustomRomPath}");
        }
        for (int i = 0; i < UiBridge.ControlCount; i++)
        {
            string slotName = ((ControlSlot)i).ToString().ToLowerInvariant();
            lines.Add($"controls.scancode.{slotName} = {KeyScancodes[i]}");
            lines.Add($"controls.pad.{slotName} = {PadBindings[i]}");
        }
        if (unsafeSavestate is bool enabled)
            lines.Add($"{UnsafeSaveKey} = {(enabled ? 1 : 0)}");
        lines.Add($"{AutoSaveEnabledKey} = {(AutoSaveEnabled ? "true" : "false")}");
        lines.Add($"{AutoSaveIntervalKey} = {Math.Clamp(AutoSaveIntervalMinutes, 1, 60)}");
        return lines;
    }
}
