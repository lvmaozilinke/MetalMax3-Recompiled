using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NDSRenderer;
using Silk.NET.Vulkan;

namespace MetalMax3;

internal enum Mm3Action : int
{
    None = 0,
    LaunchGame = 1,
    ResumeGame = 2,
    PauseGame = 3,
    ResetGame = 4,
    Quit = 5,
    SettingsChanged = 6,
    SaveBattery = 7,
    SelectRom = 8,
    StepFrame = 9,
    ForceBrightClear = 10,
    ToggleFullscreen = 11,
    ImportSave = 12,
    ExportSave = 13,
    CycleLayout = 14,
    ToggleSwap = 15,
    CycleFilter = 16,
    /// <summary>设置窗口关闭时用户确认“立即重启”：保存设置 / 存档后重启本进程。</summary>
    RestartApp = 17,
    WanHost = 18,
    WanJoin = 19,
    WanLeave = 20,
    WanCopyCode = 21,
    WanSetServer = 22,
    WanToggleRelay = 23,
    /// <summary>发送一条联机聊天消息:path 为 UTF-8 正文(昵称由宿主 <c>_settings.WanNickname</c> 补上)。</summary>
    WanSendChat = 24,
    /// <summary>把当前电池存档写入当前槽位(arg 忽略,宿主用当前槽位号)。</summary>
    SaveSlot = 25,
    /// <summary>从当前槽位读档并重启(宿主用当前槽位号)。</summary>
    LoadSlot = 26,
    /// <summary>切换到下一个槽位。</summary>
    NextSlot = 27,
    /// <summary>切换到上一个槽位。</summary>
    PrevSlot = 28,
    /// <summary>删除指定槽位的即时存档与缩略图（arg 为槽位号 1..8）。</summary>
    DeleteSlot = 29,
    /// <summary>把指定槽位设为当前槽位（arg 为槽位号 1..8，供 F5/F8 使用）。</summary>
    SetSlot = 30,
    /// <summary>保存菜单编辑器里的自定义金手指全文（path 为 UTF-8 文本）。</summary>
    CustomCheatsSave = 31,
    /// <summary>强制重新读取自定义金手指文件。</summary>
    CustomCheatsReload = 32,
    /// <summary>用系统默认编辑器打开自定义金手指文件。</summary>
    CustomCheatsOpen = 33,
    /// <summary>切换某个自定义金手指分组：arg=(分组索引&lt;&lt;1)|目标启用状态，path=分组标题。</summary>
    CustomCheatsToggle = 34,
    /// <summary>一键关闭所有自定义金手指分组：把每个分组标题写成 off 标记并重载。</summary>
    CustomCheatsDisableAll = 35,
    /// <summary>立即强制重读背包/战车快照并推送给「游戏数据」页。</summary>
    NativeGameRefresh = 36,
    /// <summary>修改战车装备/容量道具 ID：arg=车辆 ID，path="E:槽:新ID" 或 "C:槽:新ID"。</summary>
    NativeGameSetVehicleItem = 37,
    /// <summary>修改背包道具数量：arg=分类(0..3)，path=槽位下标，另需 arg2——用 path="槽:数量"。</summary>
    NativeGameSetItemQuantity = 38,
    /// <summary>修改战车装备槽任意 u16 字段：arg=车辆ID，path="槽:字偏移:值"，字偏移=字节偏移/2。</summary>
    NativeGameSetVehicleRaw = 39,
    /// <summary>修改战车装备槽任意字节：arg=车辆ID，path="槽:字节偏移:值"。</summary>
    NativeGameSetVehicleByte = 40,
    /// <summary>肉鸽远征：arg 为宿主定义的内部命令串（见 RoguelikeRuntime.HandleCommand）。</summary>
    Roguelike = 41,
    WanRefreshRooms = 42,
    WanStartBattle = 43,
    WanGuestReady = 44,
    WanSelectSave = 45,
    WanSetReady = 46,
    WanOpenLobby = 47,
    WanSelectChar = 48,
    LoadAutoSave = 49,
    DeleteAutoSave = 50,
    PromoteAutoSave = 51,
    ToggleAutoSave = 52,
    /// <summary>安卓专属：宿主弹出原生输入框编辑联机服务器地址。</summary>
    WanEditServer = 53,
    /// <summary>安卓专属：宿主弹出原生输入框输入 6 位房间码加入。</summary>
    WanJoinPrompt = 54,
    /// <summary>进入自定义上下屏交互式布局编辑器（关闭设置菜单后直接拖拽/缩放上下屏）。</summary>
    EditCustomLayout = 55,
}

internal static unsafe class UiBridge
{
    public const int ControlCount = 21;

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3UiSettings
    {
        public int Language;
        public int ScreenLayout;
        public int SwapScreens;
        public int WindowScale;
        public int Fullscreen;
        public int MarginWidth;
        public int Volume;
        public int Muted;
        public int SkipLauncher;
        public float UiScale;
        public int PipCorner;
        public int PipSize;
        public int PipPreferOutside;
        public int GraphicsFilter;
        public int FastForwardSpeed;
        public int PauseUnfocused;
        public int FieldCameraDist;
        public int BattleCameraZoom;
        public int BattleHudSplit;
        public int EncounterRateOpt;
        public int ShowPerfOverlay;
        public fixed int KeyBindings[ControlCount];
        public fixed int PadBindings[ControlCount];

        // 追加字段:必须与 src/ui/src/mm3_ui_api.h 的 Mm3UiSettings 末尾字段顺序/类型完全一致。
        public int RenderScale3D;   // 1=1x(原版 256x192), 2=2x(512x384), 4=4x(1024x768), 6=6x(1536x1152)
        public int CpuBudgetMode;   // 兼容旧 INI 保留字段;宿主默认恒为满速 2.0x,不再由菜单控制
        public int HdBattleBg;      // 0/1: 战斗 3D 高清背景材质包开关

        // 叠加层 / 金手指 / 广域网联机配置:必须与 src/ui/src/mm3_ui_api.h 的 Mm3UiSettings 末尾字段顺序/字节数完全一致。
        public int OverlayFlags;             // 叠加层位掩码,默认 0x0F
        public uint CheatFlags;              // 金手指位掩码,默认 0;联机期间宿主强制零执行
        public int WanUdpPort;               // 广域网 UDP 端口,默认 8788
    public fixed byte WanServerUrl[128]; // UTF-8 NUL 结尾,默认 "https://mm3.ffzsws.top:2053"
        public fixed byte WanNickname[32];   // UTF-8 NUL 结尾,默认 "猎人"
        public uint CheatFlagsHi;            // 金手指位掩码高 32 位(bit32..bit54),默认 0;联机期间宿主强制零执行

        // 实验性 120FPS:必须与 src/ui/src/mm3_ui_api.h 末尾的 int32_t fps_120_experimental; 严格一致。
        public int Fps120Experimental; // 0/1: 实验性 120FPS 模式(3D帧间插值+高刷呈现), 默认 0
        public int TankMenuYSwitch;
        public int GuideEncounter;
        public int EnemyHpScope, EnemyHpStyle;
        // 左右并排(横屏)的上/下屏比例偏移:1..301 = -150..150,151=均等;0=旧版 mm3_ui.dll 未写该字段。
        public int HorizontalSplitBias;
        // 横屏小屏垂直位置偏移:1=居上,2=居中,3=居下;0=旧版 mm3_ui.dll 未写该字段。
        public int HorizontalSmallPosBias;
        // 后处理滤镜强度:0..100;0=旧版 mm3_ui.dll 未写该字段时使用默认 100。
        public int FilterStrength;
        // 下屏独立滤镜:0=Auto,1=Pixel,2=Smooth,3=Sharp,4=Scanline,5=Lcd,6=NdsColor;0=旧版未写。
        public int BottomFilter;
        // 下屏滤镜强度:0..100;0=旧版未写时使用默认 100。
        public int BottomFilterStrength;
        // 车辆共乘
        public int VehiclePassengers;
        // 载具乘坐调整子项:顺序/类型必须与 src/ui/src/mm3_ui_api.h 末尾字段完全一致。
        public int AllowDogVehicle;             // 0/1: 允许狗上车,默认 0(关)
        public fixed int VehicleSeatLimits[15]; // 各车座位上限 1..4,默认 4(按内部车辆槽位)
        // 战斗调试:敌人入场 HP 覆盖(0=关闭,1..9999999)与敌方伤害倍率(1=原版,2..5)。
        // 顺序/类型必须与 src/ui/src/mm3_ui_api.h 末尾字段完全一致。
        public int BattleEnemyHpOverride;
        public int BattleEnemyDamageMult;
        // 追加字段(第四批):必须与 src/ui/src/mm3_ui_api.h 末尾字段顺序/类型完全一致。
        public int HdStatusOverlay;             // 0/1: 战斗中显示高清场景资产加载进度叠加层,默认 0(关)
        /// <summary>战斗攻击记忆模式</summary>
        public int BattleAttackMemoryMode;
        /// <summary>变身控制开关（是否允许变身自主操控）</summary>
        public int BattleTransformControl;
        /// <summary>变身自动解除相关配置</summary>
        public int BattleTransformAutoRelease;
        /// <summary>变身解除后原生血量惩罚百分比</summary>
        public int BattleTransformReleaseHpPercent;
        /// <summary>咆哮护甲加成百分比</summary>
        public int BattleRoarArmorPercent;
        /// <summary>咆哮额外行动概率百分比</summary>
        public int BattleRoarExtraActionPercent;
        /// <summary>钢爪伤害倍率百分比</summary>
        public int BattleSteelClawDamagePercent;
        /// <summary>瞬斩伤害倍率百分比</summary>
        public int BattleAtSlashDamagePercent;
        /// <summary>猎手杀手伤害倍率百分比</summary>
        public int BattleHunterKillerDamagePercent;
        public int BountyEncounter;
        public int GuideEncounterMixNeighbors;
        public int GuideEncounterMaxEnemies;
		
		// 顺序必须与 src/ui/src/mm3_ui_api.h 的 Mm3UiSettings 末尾字段完全一致：
		// RmiWindowed/RmiWindowedDebug 在战斗转场字段之前。
		public int RmiWindowed;
        public int RmiWindowedDebug;
		// 战斗进入过渡:0=旧版 UI 未写;1=关闭,2..10=九种动态转场(对应内部模式 1..9)。
        public int BattleTransitionMode;
        // 0=旧版 UI 未写;1..100=强度。
        public int BattleTransitionStrength;
        // 0/1: 战车装载列表覆盖已有物品前弹出原生确认框。
        public int TankReplaceConfirm;
        // 1=荒原终端（新版）, 2=经典版；0=旧版 UI 未写该字段。
        public int UiStyle;
        // 追加字段(第五批):优化售出界面与调试日志（重启后生效）。
        public int StampShopSellUi;
        public int StampShopSellUiDebug;
        // 下屏叠加黑边宽度，偏移编码：0=旧版 UI 未写，1..65 对应 -32..+32 像素，33 为默认 0。
        public int PipBorderWidthBias;
        public int NpcDialogueGlyphDebug;
        public int DisabledNpcDialogueModes;
        public int HdDialogText;
        public int HdDialogFont;
        public int HdDialogSize;
        public int HdDialogTint;
        public int BattleActionGap;
        public int BattleMessageSpeed;
        public int BattleAnimationSpeed;
        public int BattleSettlement;
        public int Subjobs;
        public int SubjobDedup;
        public int BattleBikeSkills;
        public int ScrapTransfer;
        public int EnemyHpPct, EnemyAttackPct, EnemyDefensePct, EnemySpeedPct, EnemyStatsHud;
        public int NgDifficulty, EnemyForceDefaults;
        public int BattleActorHighlight;
        public int ActorColor;
        public int ActorSpeed;
        public int ActorWidth;
        public int ActorRed;
        public int ActorGreen;
        public int ActorBlue;
        public int BattleCommands;
        public int AllowUnsafeSavestate; // 0=半即时存档(安全限制), 1=即时存档(任意时机内存保存)
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3DebugTelemetry
    {
        public float Fps;
        public float CpuSpeedPct;
        public float FrameMs;
        public float MaxFrameMs;
        public uint Arm9Pc;
        public uint Arm7Pc;
        public uint DispA;
        public uint DispB;
        public ushort BrightA;
        public ushort BrightB;
        public ushort BldCntA;
        public ushort BldCntB;
        public uint Disp3dCnt;
        public int PolygonCount;
        public int VramNz;
        public int PalNz;
        public int OamNz;
        public ulong FrameCount;
        public int Paused;
        public int GameRunning;
        public int RomReady;
        public int FastForwarding;
        public fixed byte RomLabel[260];

        // 追加字段:必须与 src/ui/src/mm3_ui_api.h 的 Mm3DebugTelemetry 末尾字段顺序/类型完全一致。
        public int WinWidth;
        public int WinHeight;
        public int RenderWidth3D;
        public int RenderHeight3D;
        public int Scale3D;
        public float SubmitMs;
        public int MemMb;

        // WAN 联机状态:顺序与字节数必须与 src/ui/src/mm3_ui_api.h 的 Mm3DebugTelemetry 末尾字段完全一致。
        public int WanActive;          // 0=off, 1=host, 2=guest
        public int WanForceRelay;      // 0/1
        public int WanPeerCount;       // 0..7
        public int WanRttMs;           // -1 or >=0
        public fixed byte WanCode[16];
        public fixed byte WanLink[24];
        public fixed byte WanServer[128];

        // 追加字段:必须与 src/ui/src/mm3_ui_api.h 的 Mm3DebugTelemetry 末尾字段顺序/类型完全一致。
        public int HdStatus;      // 0=无/关闭, 1=加载中, 2=已就绪
        public int HdMatched;     // 已匹配 HD 张数
        public int HdTotal;       // 当前背景总张数
        public int HdCacheHits;   // 缓存命中张数
        public int HdMs;          // 本次解码+打包耗时(ms)
        public int HdCacheMb;     // 解码缓存占用(MB)
        public fixed uint EnemyStats[10 * 6];
        public int WanServerOnline; // 0=检测中, 1=在线, -1=离线
        public int WanServerPingMs; // -1=未知, >=0 为毫秒
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3SaveSlotInfo
    {
        public int Exists;
        public int SaveMode; // 0=未知/旧版存档, 1=安全(半即时), 2=自由(即时)
        public long SavedAtUnix;
        public fixed byte ScreenshotPath[320];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3AutoSaveSlotInfo
    {
        public int Exists;           // 0=空, 1=已有自动存档
        public int Tier;             // 0=最近(10分钟), 1=小时, 2=每日
        public int SaveMode;         // 0=未知, 1=安全(半即时), 2=自由(即时)
        public long SavedAtUnix;     // UTC Unix 秒
        public fixed byte Id[48];
        public fixed byte ScreenshotPath[320];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3WanRoomInfo
    {
        public fixed byte Code[16];
        public fixed byte Name[64];
        public fixed byte Mode[24];
        public fixed byte ModeLabel[48];
        public fixed byte ModeRule[128];
        public fixed byte HostName[48];
        public int Players;
        public int MaxPlayers;
        public int IsPublic;
        public int StatusFull;
        public int AgeSeconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3WanSaveSlotInfo
    {
        public int Valid;
        public int Slot;
        public int Level;
        public int Tanks;
        public int Wanted;
        public fixed byte Name[32];
        public fixed byte Playtime[16];
        public fixed byte Summary[96];
        public int CharCount;
        public fixed byte CharLabel0[48];
        public fixed byte CharLabel1[48];
        public fixed byte CharLabel2[48];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3WanRoomState
    {
        public int InRoom;
        public int IsHost;
        public int SelectedSlot;
        public int MyReady;
        public int HostReady;
        public int GuestReady;
        public int BgDriverState;
        public int GuestPresent;
        public fixed byte Code[16];
        public fixed byte RoomName[64];
        public fixed byte RuleSummary[128];
        public fixed byte HostName[48];
        public fixed byte HostSave[96];
        public fixed byte GuestName[48];
        public fixed byte GuestSave[96];
        public fixed byte StatusHint[128];
        public int IsSingleBattle;
        public int SelectedChar;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Mm3WanMatchLoadingState
    {
        public int Phase;
        public int Progress;
        public int StepIndex;
        public int StepTotal;
        public fixed byte Title[64];
        public fixed byte StepText[128];
        public fixed byte RuleSummary[128];
        public fixed byte VersusText[128];
    }

    /// <summary>
    /// UI「游戏数据」页使用的背包 / 战车实时快照。
    /// 字段顺序与字节数必须与 src/ui/src/mm3_ui_api.h 的 Mm3NativeGameData 完全一致。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct Mm3NativeGameData
    {
        public const int MaxItems = 560;
        public const int MaxVehicles = 12;
        public const int EquipSlots = 9;
        public const int CargoSlots = 18;
        public const int AmmoSlots = 16;
        public const int NameBytes = 32;

        public int Revision;
        public int Running;       // 0=未运行/读取失败, 1=已读取
        public int ItemCount;     // items 中有效条目数（仅非空道具）
        public int VehicleCount;  // 当前可见战车数
        public fixed int CategoryCount[4];  // 各分类非空件数：0恢复 1战斗 2特殊 3装备
        public fixed int CategorySlots[4];  // 各分类总格数

        public fixed ushort ItemSlot[MaxItems];
        public fixed ushort ItemId[MaxItems];
        public fixed ushort ItemQuantity[MaxItems];
        public fixed ushort ItemCategory[MaxItems];

        public fixed int VehicleRow[MaxVehicles];
        public fixed int VehicleId[MaxVehicles];
        public fixed int VehicleCapacity[MaxVehicles];
        public fixed int VehicleUsedCapacity[MaxVehicles];
        public fixed byte VehicleName[MaxVehicles * NameBytes]; // 每车 32 字节 UTF-8，NUL 结尾
        public fixed ushort VehicleEquipItemId[MaxVehicles * EquipSlots];
        public fixed ushort VehicleEquipStatus[MaxVehicles * EquipSlots];
        /// <summary>每个装备槽 0x14 字节的 10 个 u16 原始字段（对照游戏内属性用）。</summary>
        public fixed ushort VehicleEquipRaw[MaxVehicles * EquipSlots * 10];
        /// <summary>同一槽的 20 字节视图（星级+9、当前弹+8、改造档+2/+3/+4 等字节字段）。</summary>
        public fixed byte VehicleEquipBytes[MaxVehicles * EquipSlots * 20];
        /// <summary>ROM 静态目录基础属性（与实例值对照）。</summary>
        public fixed ushort VehicleEquipBaseAttack[MaxVehicles * EquipSlots];
        public fixed ushort VehicleEquipBaseDefense[MaxVehicles * EquipSlots];
        public fixed ushort VehicleEquipBaseAmmo[MaxVehicles * EquipSlots];
        public fixed ushort VehicleEquipBaseWeight[MaxVehicles * EquipSlots];
        public fixed byte VehicleEquipRangeCode[MaxVehicles * EquipSlots];
        public fixed byte VehicleEquipAttributeCode[MaxVehicles * EquipSlots];
        public fixed byte VehicleEquipKind[MaxVehicles * EquipSlots];
        public fixed byte VehicleEquipStatusLevel[MaxVehicles * EquipSlots];
        public fixed int VehicleEquipSellPrice[MaxVehicles * EquipSlots];
        /// <summary>每槽 96 字节 UTF-8：类型/范围/属性/特性标签。</summary>
        public fixed byte VehicleEquipTags[MaxVehicles * EquipSlots * 96];
        public fixed ushort VehicleCargo[MaxVehicles * CargoSlots];
        public fixed ushort VehicleCargoWeight[MaxVehicles * CargoSlots];
        /// <summary>每货舱格 32 字节 UTF-8 中文名。</summary>
        public fixed byte VehicleCargoName[MaxVehicles * CargoSlots * 32];
        public fixed byte VehicleAmmoShell[MaxVehicles * AmmoSlots];
        public fixed byte VehicleAmmoQuantity[MaxVehicles * AmmoSlots];

        // 物品目录名称（UTF-8, NUL 结尾），从 ROM 归档导出；与上面的条目一一对应。
        public fixed byte ItemName[MaxItems * 32];
        public fixed byte ItemDescription[MaxItems * 128];
        public fixed byte VehicleEquipName[MaxVehicles * EquipSlots * 32];
    }

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_init(
        nint sdlWindow,
        Mm3UiSettings* initialSettings,
        delegate* unmanaged[Cdecl]<int, int, byte*, void> onAction);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_shutdown();

    [StructLayout(LayoutKind.Sequential)]
    internal struct DialogOption
    {
        internal int Id;
        internal nint Label;
    }

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static extern bool mm3_ui_open_dialog(ulong session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        DialogOption* options, int count, delegate* unmanaged[Cdecl]<ulong, int, int, void> onResult);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_close_dialog(ulong session);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static extern bool mm3_ui_open_centered_dialog_layout(ulong session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body,
        DialogOption* options, int count, delegate* unmanaged[Cdecl]<ulong, int, int, void> onResult, int leftAligned);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_scrap(int* rect, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_subjob(int* rects, nint* text, int percent);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_set_dialog_body(ulong session,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string body);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_set_dialog_screen(uint x0, uint y0, uint x1, uint y1);

    // 通用位图 overlay 槽（交换链像素坐标）：slot 0/1/2 由功能自定义用途（如列表/顶部面板/光标）。
    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static extern unsafe bool mm3_ui_overlay_set_bitmap(int slot, byte* rgba, int width, int height,
        uint x0, uint y0, uint x1, uint y1);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_overlay_set_offset(int slot, float offsetX, float offsetY);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_overlay_clear(int slot);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_focus_dialog(ulong session, int option);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_handle_event(void* sdlEvent);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_update(Mm3DebugTelemetry* telemetry);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_native_game_data(Mm3NativeGameData* data);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_save_slots(
        Mm3SaveSlotInfo* slots, int count, int revision, int currentSlot);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_auto_save_slots(
        Mm3AutoSaveSlotInfo* slots, int count, int revision, int enabled, int intervalMinutes);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_wan_rooms(
        Mm3WanRoomInfo* rooms, int count, int revision);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_wan_save_slots(
        Mm3WanSaveSlotInfo* slots, int count, int defaultSlot);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_wan_room_state(Mm3WanRoomState* state);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_wan_match_loading(Mm3WanMatchLoadingState* state);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_get_settings(Mm3UiSettings* outSettings);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_settings(Mm3UiSettings* settings);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    // durationMs < 0：常驻提示（mm3_ui_api.cpp 会映射成 duration == 0）。
    public static extern void mm3_ui_show_toast(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string type,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string message,
        int durationMs);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_is_menu_open();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool mm3_ui_is_system_menu_open();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_is_game_paused();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_prelaunch();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_hide_prelaunch();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_close_wan_window();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_wan_window();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_menu_bar();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_custom_cheats_text(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_custom_cheats_status(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string status);

    // ---- 肉鸽远征（独立 RmlUi 窗口，宿主生成标记） ----

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_open_roguelike();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_roguelike_markup(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string markup);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_roguelike_visible([MarshalAs(UnmanagedType.U1)] bool visible);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool mm3_ui_is_roguelike_open();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern int mm3_ui_get_active_prompt_device();

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_set_roguelike_focus(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    public static extern void mm3_ui_roguelike_play_sound(int soundKind);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool mm3_ui_vk_init(
        nint vkInstance, nint vkPhysicalDevice, nint vkDevice, nint vkQueue, uint queueFamily);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mm3_ui_vk_draw(
        nint vkCommandBuffer, nint vkImage, nint vkImageView, uint vkFormat, uint width, uint height, uint currentLayout);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mm3_ui_vk_deinit();


    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mm3_ui_set_portrait(int index, byte[] png, int length);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mm3_ui_has_icon([MarshalAs(UnmanagedType.LPUTF8Str)] string key);

    [DllImport("mm3_ui", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mm3_ui_battle_commands(int cursor, int x, int y, int width, int height, int other, int dog, [MarshalAs(UnmanagedType.LPUTF8Str)] string rows, int selected);

    public sealed class VulkanRenderHooks(Func<FrameRenderer?> renderer) : IRenderHooks
    {
        public bool Supports(Vk api, PhysicalDevice physicalDevice) => true;

        public void Configure(DeviceConfiguration configuration)
        {
            configuration.TargetUsage |= ImageUsageFlags.ColorAttachmentBit;
        }

        public void Init(RenderDevice device)
        {
            nint instance = device.Api.CurrentInstance?.Handle ?? 0;
            if (!mm3_ui_vk_init(instance, device.PhysicalDevice.Handle, device.Device.Handle, device.Queue.Handle, device.QueueFamily))
            {
                Console.Error.WriteLine("UI: mm3_ui_vk_init failed.");
            }
        }

        public void Draw(CommandBuffer commandBuffer, RenderTarget target)
        {
            var frame = renderer();
            var bar = frame?.BattleCommandBounds ?? default;
            var list = frame?.CurrentBattleBar ?? default;
            Experimental.BattleCommandBar.DocumentReady =
                mm3_ui_battle_commands(bar.Cursor, bar.X, bar.Y, bar.W, bar.H, bar.Other, bar.Dog ? 1 : 0, list.Rows ?? "", list.Selected) != 0;
            mm3_ui_vk_draw(
                commandBuffer.Handle,
                (nint)target.Image.Handle,
                (nint)target.View.Handle,
                (uint)target.Format,
                target.Size.Width,
                target.Size.Height,
                (uint)target.Layout);
        }

        public void Deinit()
        {
            mm3_ui_vk_deinit();
        }
    }
}
