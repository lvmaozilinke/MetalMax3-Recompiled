using System.Collections.Concurrent;
using LibRecomp;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
using Recomp = LibRecomp.ARM9.Recomp;

namespace MetalMax3;

/// <summary>
/// 原版《重装机兵3》「对战模式」完整规则配置（与原生菜单 1:1 对应）。
/// </summary>
internal readonly record struct WanBattleRules(int Format, int Preset, int Weight, int Level, int Vehicle)
{
    public static readonly WanBattleRules Default = new(0, 0, 0, 0, 0);

    public string Encode() => $"{Math.Clamp(Format, 0, 1)},{Math.Clamp(Preset, 0, 4)},{Math.Clamp(Weight, 0, 4)},{Math.Clamp(Level, 0, 4)},{Math.Clamp(Vehicle, 0, 2)}";

    public static WanBattleRules Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Default;
        string[] p = raw.Split(',');
        int Get(int idx, int max) => idx < p.Length && int.TryParse(p[idx].Trim(), out int v) ? Math.Clamp(v, 0, max) : 0;
        return new WanBattleRules(Get(0, 1), Get(1, 4), Get(2, 4), Get(3, 4), Get(4, 2));
    }

    public string Describe()
    {
        string fmt = Format == 1 ? "单人战" : "团队战";
        string preset = Preset switch
        {
            1 => "初心者决斗",
            2 => "100t决斗",
            3 => "摩托决斗",
            4 => "自定义决斗",
            _ => "无限制决斗",
        };
        if (Preset != 4) return $"{fmt} · {preset}";

        string w = Weight switch { 1 => "200t", 2 => "100t", 3 => "50t", 4 => "10t", _ => "无限制" };
        string lv = Level switch { 1 => "LV80", 2 => "LV50", 3 => "LV20", 4 => "LV10", _ => "无限制" };
        string veh = Vehicle switch { 1 => "只是战车", 2 => "只是摩托", _ => "无限制" };
        return $"{fmt} · 自定义(重量:{w}/等级:{lv}/车种:{veh})";
    }
}

/// <summary>
/// 联机对战原生 ARM9 直达驱动器（零模拟按键 / 零光标移动）。
/// 通过挂载 FUN_02069E74（标题菜单）与 FUN_02053064（对战模式主状态机）的 F.Patches 钩子，
/// 在双方准备完成后直接跳过开场 Logo、标题菜单、存档选择 UI 与规则对话，
/// 仍完整保留原生 FUN_020D8F94（读档）与 FUN_02052C98（规则校验）及无线通信初始化。
/// </summary>
internal static class WanNativeBattleDriver
{
    private enum DirectMode
    {
        None = 0,
        Host = 1,
        Guest = 2,
    }

    // 标题菜单与开场
    private const uint SiteIntroLogos = 0x02069E95u;        // FUN_02074EA0
    private const uint SiteTitleMenu = 0x02069ED3u;         // FUN_02074BB0 -> 1 (对战模式)

    // 对战模式公共前置
    private const uint SiteSelectSaveMsg = 0x0205314Du;     // FUN_0205212C 「请选择使用的存档。」
    private const uint SiteSavePickerOpen = 0x02053159u;    // FUN_0204318C(0, &outValid, 0)
    private const uint SiteSavePickerClose1 = 0x02053173u;  // FUN_0204318C(1, 0, 0)
    private const uint SiteSavePickerClose2 = 0x020531A1u;  // FUN_0204318C(1, 0, 0)
    private const uint SiteSavePickerClose3 = 0x020531ADu;  // FUN_0204318C(1, 0, 0)
    private const uint SiteConfirmSaveText = 0x0205318Fu;   // FUN_02052178 「这个存档可以吗？」
    private const uint SiteConfirmSaveYesNo = 0x02053193u;  // FUN_02045974 -> 1 (是)
    private const uint SiteRolePromptText = 0x020532F1u;    // FUN_02052178 「发出挑战书吗？」
    private const uint SiteRoleChoice = 0x02053303u;        // FUN_02045920 -> 0 (房主发出) / 1 (客机接受)

    // 房主建房规则菜单
    private const uint SiteHostFormatText = 0x02053389u;    // FUN_02052178
    private const uint SiteHostFormatChoice = 0x02053419u;  // FUN_02045920 -> 0/1
    private const uint SiteHostPresetText = 0x0205343Bu;    // FUN_02052178
    private const uint SiteHostPresetChoice = 0x02053453u;  // FUN_02045920 -> 0..4
    private const uint SiteHostWeightText = 0x020534C3u;    // FUN_02052178
    private const uint SiteHostWeightChoice = 0x020534DFu;  // FUN_02045920 -> 0..4
    private const uint SiteHostLevelText = 0x0205354Bu;     // FUN_02052178
    private const uint SiteHostLevelChoice = 0x02053567u;   // FUN_02045920 -> 0..4
    private const uint SiteHostVehicleText = 0x020535D3u;   // FUN_02052178
    private const uint SiteHostVehicleChoice = 0x020535EBu; // FUN_02045920 -> 0..2
    private const uint SiteHostCustomSummary = 0x0205362Du; // FUN_0205212C
    private const uint SiteHostRuleCheck = 0x0205363Du;     // FUN_02052C98 (原生规则校验)
    private const uint SiteHostConfirmRuleMsg = 0x02053679u;   // FUN_0203C160
    private const uint SiteHostConfirmRuleYesNo = 0x0205367Du; // FUN_0203C2F8 -> 1 (是)
    private const uint SiteHostWirelessMsg = 0x02053687u;      // FUN_0203C160
    private const uint SiteHostWirelessYesNo = 0x0205368Bu;    // FUN_0203C2F8 -> 1 (是)
    private const uint SiteHostBroadcastText = 0x02053751u;    // FUN_02052178 「发出了挑战书。」▼
    private const uint SiteHostStartParent = 0x0205375Bu;      // FUN_020D5D88 (WM_StartParent)

    // 客机接受挑战
    private const uint SiteGuestSearchMsg = 0x020539CDu;    // FUN_0205212C 「下面为您查询挑战书。」
    private const uint SiteGuestWirelessText = 0x020539DBu; // FUN_02052178
    private const uint SiteGuestWirelessYesNo = 0x020539DFu;// FUN_02045974 -> 1 (是)
    private const uint SiteGuestStartScan = 0x02053A9Bu;    // FUN_020D5E54 (WM_StartScan)
    private const uint SiteGuestListTick = 0x02053B99u;     // FUN_0203E3C8 (Guest list per-frame tick)
    private const uint SiteGuestAcceptChallenge = 0x02053C77u; // FUN_02045974 -> 1 (是)
    private const uint SiteGuestRuleCheck = 0x02053D01u;    // FUN_02052C98 (客机规则校验)
    private const uint SiteGuestChallengeSentMsg = 0x02053DB1u; // FUN_0205212C (客机发出应战后的阻塞提示)

    // 房主收到挑战后自动应战 & 清理「正在保存。」残留弹窗
    private const uint SiteTextDrawIn2178 = 0x020521B3u;    // bl 0x0206fec0 inside FUN_02052178
    private const uint SiteHostAcceptChallenger = 0x0205391Du; // FUN_02045920 -> 0 (开始对战)

    // 双方连接并交换完队伍数据后的战前菜单与开战提示
    private const uint SitePreBattleMenu = 0x0205463Du;     // FUN_020457E0 -> 0 (开始战斗)
    private const uint SiteBattleStartMsg1 = 0x02054701u;   // FUN_0205212C
    private const uint SiteBattleStartMsg2 = 0x0205470Du;   // FUN_0205212C (falls into Msg3)
    private const uint SiteBattleStartMsg3 = 0x02054719u;   // FUN_0205212C
    private const uint SiteLoadBattleMap = 0x02054747u;     // FUN_020525E0 (加载对战地图)
    private const uint SitePreBattleVsIntro = 0x02054761u;  // FUN_02045210 (VS 战前画面)
    private const uint SitePreBattleVsWait = 0x020455E3u;   // FUN_020249A8 (VS 画面内等待 A/B)
    private const uint SiteEnterPvpBattle = 0x02054783u;    // FUN_02092A80 (正式进入联机对战)

    // 单人战选人对话框与角色选择菜单（位于 FUN_02052C98 内）
    private const uint SiteSingleCharPromptMsg = 0x02052CE1u;  // FUN_0205212C
    private const uint SiteSingleCharPicker = 0x02052CEDu;     // FUN_02040510 -> 0..2
    private const uint SiteSingleCharConfirmMsg = 0x02052D2Fu; // FUN_0205212C

    // 存档选择界面与挑战状列表共用的全局光标行、已渲染行、挑战表、按键触发字
    private const uint AddrSelectedSaveSlot = 0x021A4820u;
    private const uint AddrRenderedChallengeRow = 0x020FCDECu + 0x20u;
    private const uint AddrChallengeTable = 0x02132588u;
    private const uint AddrKeypadTrigger = 0x0212919Au;

    private static readonly object s_lock = new();
    private static readonly HashSet<uint> s_consumedSites = new();
    private static volatile int s_mode;
    private static volatile bool s_hooksInstalled;
    private static volatile bool s_inNativeRuleCheck;
    private static volatile bool s_inNativeVersusMode;
    private static volatile bool s_inPvpBattleCall;
    private static volatile bool s_justDisarmed;
    private static volatile bool s_skipNextFec0;
    private static volatile bool s_hostAutoAcceptPending;
    private static volatile bool s_guestAutoAcceptPending;
    private static volatile bool s_guestAutoSentMsgPending;
    private static volatile bool s_autoPreBattleMenuPending;
    private static volatile bool s_autoBattleStartMsgPending;
    private static volatile bool s_autoVsScreenPending;
    private static volatile bool s_inPreBattleVsIntro;
    private static volatile bool s_loggedVsAutoAdvance;
    private static int s_guestScanHitTicks;
    private static int s_targetSlot;
    private static int s_targetSingleCharSlot;
    private static volatile bool s_autoSingleCharActive;
    private static volatile bool s_singleCharPickerUsed;
    private static volatile int s_targetRandomMapIndex = -1;
    private static string? s_dataFolder;
    private static WanBattleRules s_targetRules = WanBattleRules.Default;
    private static bool s_skippedSavePickerUi;
    private static bool s_hostChallengeOpenedPending;
    private static int s_loadingPhase;
    private static int s_loadingProgress;
    private static int s_loadingStepIndex;
    private static string s_loadingStepText = "";
    private static int s_loadingRevision;
    private static readonly bool s_directTestLogging = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MM3_WAN_DIRECT_TEST"));

    private static readonly ConcurrentQueue<(string Type, string Title, string Message, int DurationMs)> s_notices = new();

    /// <summary>
    /// 2 = 原生直连引擎已就绪（无需后台预热）；3 = 正在直达对战。
    /// </summary>
    public static int DriverStateCode => s_mode != 0 ? 3 : 2;

    public static bool IsActive => s_mode != 0;

    public static bool IsInNativeVersusMode => s_inNativeVersusMode;

    public static void SetDataFolder(string? dataFolder) => s_dataFolder = dataFolder;

    public static void SetRandomMapIndex(int index) => s_targetRandomMapIndex = index;

    public static int LoadingRevision => Volatile.Read(ref s_loadingRevision);

    public static (int Phase, int Progress, int StepIndex, string StepText) GetLoadingSnapshot()
    {
        lock (s_lock)
        {
            return (s_loadingPhase, s_loadingProgress, s_loadingStepIndex, s_loadingStepText);
        }
    }

    private static void SetLoading(int phase, int progress, int stepIndex, string stepText)
    {
        lock (s_lock)
        {
            s_loadingPhase = phase;
            s_loadingProgress = Math.Clamp(progress, 0, 100);
            s_loadingStepIndex = stepIndex;
            s_loadingStepText = stepText;
            s_loadingRevision++;
        }
    }

    public static void HideLoading() => SetLoading(0, 0, 0, "");

    /// <summary>
    /// 直达过渡期间屏蔽玩家键鼠/手柄误操作；进入原生 FUN_02052C98（单人战选人/规则提示）时自动放行。
    /// </summary>
    public static bool ShouldBlockUserInput => s_mode != 0 && !s_inNativeRuleCheck;

    public static bool ConsumeJustDisarmed()
    {
        if (!s_justDisarmed) return false;
        s_justDisarmed = false;
        return true;
    }

    public static void InstallHooks()
    {
        if (s_hooksInstalled) return;
        lock (s_lock)
        {
            if (s_hooksInstalled) return;

            var origUnpackSave = F.Patches.FUN_0205EA1C;
            F.Patches.FUN_0205EA1C = ctx =>
            {
                origUnpackSave(ctx);
                if (!Recomp.IsUnwinding && !Roguelike.RoguelikeRuntime.IsDedicatedSaveSession && !string.IsNullOrWhiteSpace(s_dataFolder))
                {
                    uint slot = Memory.Read32(AddrSelectedSaveSlot);
                    if (slot <= 2u)
                    {
                        WanBatterySaveReader.SavePartyCacheFromRam(s_dataFolder, (int)slot);
                    }
                }
            };

            var origVersus = F.Patches.FUN_02053064;
            F.Patches.FUN_02053064 = ctx =>
            {
                s_inNativeVersusMode = true;
                try
                {
                    origVersus(ctx);
                }
                finally
                {
                    if (!Recomp.IsUnwinding)
                    {
                        s_inNativeVersusMode = false;
                        s_inPvpBattleCall = false;
                        s_guestAutoSentMsgPending = false;
                        s_autoPreBattleMenuPending = false;
                        s_autoBattleStartMsgPending = false;
                        s_autoVsScreenPending = false;
                        s_inPreBattleVsIntro = false;
                        s_loggedVsAutoAdvance = false;
                        s_autoSingleCharActive = false;
                        s_singleCharPickerUsed = false;
                        HideLoading();
                        Experimental.VehiclePassengerCombat.ResetPvpOpponentSeats();
                        Program.ResetBattleVisualState();
                    }
                }
            };

            var origIntro = F.Patches.FUN_02074EA0;
            F.Patches.FUN_02074EA0 = ctx =>
            {
                if (s_mode == 0 || Recomp.IsUnwinding) { origIntro(ctx); return; }
                if (ctx.R14 == SiteIntroLogos && TryConsumeSite(ctx.R14, DirectMode.None))
                {
                    LogDirect($"skip intro logos (r14=0x{ctx.R14:X8})");
                    return;
                }
                origIntro(ctx);
            };

            var origTitle = F.Patches.FUN_02074BB0;
            F.Patches.FUN_02074BB0 = ctx =>
            {
                if (s_mode == 0 || Recomp.IsUnwinding) { origTitle(ctx); return; }
                if (ctx.R14 == SiteTitleMenu && TryConsumeSite(ctx.R14, DirectMode.None))
                {
                    LogDirect($"title menu -> Versus Mode (r0=1, r14=0x{ctx.R14:X8})");
                    ctx.R0 = 1u;
                    return;
                }
                origTitle(ctx);
            };

            var origBlockingMsg = F.Patches.FUN_0205212C;
            F.Patches.FUN_0205212C = ctx =>
            {
                if (s_inNativeRuleCheck && s_autoSingleCharActive && !Recomp.IsUnwinding
                    && ctx.R14 is SiteSingleCharPromptMsg or SiteSingleCharConfirmMsg)
                {
                    LogDirect($"skip single-battle char msg (r14=0x{ctx.R14:X8})");
                    return;
                }
                if (s_guestAutoSentMsgPending && !Recomp.IsUnwinding && ctx.R14 == SiteGuestChallengeSentMsg)
                {
                    s_guestAutoSentMsgPending = false;
                    LogDirect("skip guest challenge-sent blocking msg (r14=0x02053DB1)");
                    return;
                }
                if (s_autoBattleStartMsgPending && !Recomp.IsUnwinding
                    && ctx.R14 is SiteBattleStartMsg1 or SiteBattleStartMsg2 or SiteBattleStartMsg3)
                {
                    if (ctx.R14 is SiteBattleStartMsg1 or SiteBattleStartMsg3)
                    {
                        s_autoBattleStartMsgPending = false;
                    }
                    LogDirect($"skip pre-battle start msg (r14=0x{ctx.R14:X8})");
                    return;
                }
                if (s_mode == 0 || Recomp.IsUnwinding) { origBlockingMsg(ctx); return; }
                uint r14 = ctx.R14;
                if (r14 == SiteSelectSaveMsg && TryConsumeSite(r14, DirectMode.None))
                {
                    LogDirect($"skip blocking msg select-save (r14=0x{r14:X8})");
                    return;
                }
                if (r14 == SiteHostCustomSummary && TryConsumeSite(r14, DirectMode.Host))
                {
                    LogDirect($"skip blocking msg custom-summary (r14=0x{r14:X8})");
                    return;
                }
                if (r14 == SiteGuestSearchMsg && TryConsumeSite(r14, DirectMode.Guest))
                {
                    LogDirect($"skip blocking msg guest-search (r14=0x{r14:X8})");
                    return;
                }
                origBlockingMsg(ctx);
            };

            var origText = F.Patches.FUN_02052178;
            F.Patches.FUN_02052178 = ctx =>
            {
                if (s_mode == 0 || Recomp.IsUnwinding) { origText(ctx); return; }
                uint r14 = ctx.R14;
                if ((r14 is SiteConfirmSaveText or SiteRolePromptText) && TryConsumeSite(r14, DirectMode.None))
                {
                    LogDirect($"skip text (r14=0x{r14:X8})");
                    return;
                }
                if ((r14 is SiteHostFormatText or SiteHostPresetText or SiteHostWeightText or SiteHostLevelText or SiteHostVehicleText)
                    && TryConsumeSite(r14, DirectMode.Host))
                {
                    LogDirect($"skip host rule text (r14=0x{r14:X8})");
                    return;
                }
                if (r14 == SiteHostBroadcastText && TryConsumeSite(r14, DirectMode.Host))
                {
                    // 允许 FUN_02052178 正常调用 FUN_0203C118 清理「正在保存。」弹窗，只跳过阻塞等待按键的 FUN_0206FEC0
                    s_skipNextFec0 = true;
                    try
                    {
                        origText(ctx);
                    }
                    finally
                    {
                        s_skipNextFec0 = false;
                    }
                    return;
                }
                if (r14 == SiteGuestWirelessText && TryConsumeSite(r14, DirectMode.Guest))
                {
                    LogDirect($"skip guest wireless text (r14=0x{r14:X8})");
                    return;
                }
                origText(ctx);
            };

            var origFec0 = F.Patches.FUN_0206FEC0;
            F.Patches.FUN_0206FEC0 = ctx =>
            {
                if (!s_skipNextFec0 || Recomp.IsUnwinding) { origFec0(ctx); return; }
                if (ctx.R14 == SiteTextDrawIn2178)
                {
                    s_skipNextFec0 = false;
                    LogDirect("cleared stale dialog & skipped blocking FUN_0206FEC0 (r14=0x020521B3)");
                    return;
                }
                origFec0(ctx);
            };

            var origSavePicker = F.Patches.FUN_0204318C;
            F.Patches.FUN_0204318C = ctx =>
            {
                if (s_mode == 0 || Recomp.IsUnwinding) { origSavePicker(ctx); return; }
                uint r14 = ctx.R14;
                if (r14 == SiteSavePickerOpen)
                {
                    if (!TryConsumeSite(r14, DirectMode.None, disarmOnRepeat: true))
                    {
                        origSavePicker(ctx);
                        return;
                    }
                    int slot;
                    lock (s_lock) { slot = s_targetSlot; s_skippedSavePickerUi = true; }
                    if (ctx.R1 != 0)
                    {
                        Memory.Write32(ctx.R1, 1u);
                    }
                    Memory.Write32(AddrSelectedSaveSlot, (uint)slot);
                    ctx.R0 = (uint)slot;
                    SetLoading(1, 24, 1, "正在读取参战存档...");
                    LogDirect($"save picker open -> direct slot={slot} (r1=0x{ctx.R1:X8}, r14=0x{r14:X8})");
                    return;
                }
                if (r14 is SiteSavePickerClose1 or SiteSavePickerClose2 or SiteSavePickerClose3)
                {
                    bool skipped;
                    lock (s_lock)
                    {
                        skipped = s_skippedSavePickerUi;
                        if (skipped) s_skippedSavePickerUi = false;
                    }
                    if (skipped)
                    {
                        ctx.R0 = 0xFFFFFFFFu;
                        LogDirect($"save picker close skipped (r14=0x{r14:X8})");
                        return;
                    }
                }
                origSavePicker(ctx);
            };

            var origYesNo = F.Patches.FUN_02045974;
            F.Patches.FUN_02045974 = ctx =>
            {
                if (s_guestAutoAcceptPending && !Recomp.IsUnwinding && ctx.R14 == SiteGuestAcceptChallenge)
                {
                    s_guestAutoAcceptPending = false;
                    s_guestAutoSentMsgPending = true;
                    s_autoPreBattleMenuPending = true;
                    s_autoBattleStartMsgPending = true;
                    s_autoVsScreenPending = true;
                    ctx.R0 = 1u;
                    SetLoading(1, 64, 4, "已发现房主房间，正在发起挑战连接...");
                    LogDirect("guest auto-accept challenge -> YES (r14=0x02053C77)");
                    return;
                }
                if (s_mode == 0 || Recomp.IsUnwinding) { origYesNo(ctx); return; }
                uint r14 = ctx.R14;
                if (r14 == SiteConfirmSaveYesNo && TryConsumeSite(r14, DirectMode.None))
                {
                    ctx.R0 = 1u;
                    LogDirect($"confirm save -> YES (r14=0x{r14:X8})");
                    return;
                }
                if (r14 == SiteGuestWirelessYesNo && TryConsumeSite(r14, DirectMode.Guest))
                {
                    ctx.R0 = 1u;
                    LogDirect($"guest wireless confirm -> YES (r14=0x{r14:X8})");
                    return;
                }
                origYesNo(ctx);
            };

            var origMenuChoice = F.Patches.FUN_02045920;
            F.Patches.FUN_02045920 = ctx =>
            {
                if (s_hostAutoAcceptPending && !Recomp.IsUnwinding && ctx.R14 == SiteHostAcceptChallenger)
                {
                    s_hostAutoAcceptPending = false;
                    s_autoPreBattleMenuPending = true;
                    s_autoBattleStartMsgPending = true;
                    s_autoVsScreenPending = true;
                    ctx.R0 = 0u;
                    SetLoading(1, 68, 4, "已收到对手挑战，正在建立对战链路...");
                    LogDirect("host auto-accept challenger -> START BATTLE (r14=0x0205391D)");
                    return;
                }
                if (s_mode == 0 || Recomp.IsUnwinding) { origMenuChoice(ctx); return; }
                uint r14 = ctx.R14;
                if (r14 == SiteRoleChoice)
                {
                    if (!TryConsumeSite(r14, DirectMode.None, disarmOnRepeat: true))
                    {
                        origMenuChoice(ctx);
                        return;
                    }
                    uint roleChoice = s_mode == (int)DirectMode.Guest ? 1u : 0u;
                    ctx.R0 = roleChoice;
                    LogDirect($"role choice -> {roleChoice} ({(roleChoice == 0 ? "host" : "guest")}, r14=0x{r14:X8})");
                    return;
                }
                if (s_mode == (int)DirectMode.Host)
                {
                    WanBattleRules rules;
                    lock (s_lock) { rules = s_targetRules; }
                    switch (r14)
                    {
                        case SiteHostFormatChoice when TryConsumeSite(r14, DirectMode.Host):
                            ctx.R0 = (uint)Math.Clamp(rules.Format, 0, 1);
                            LogDirect($"host format -> {ctx.R0} (r14=0x{r14:X8})");
                            return;
                        case SiteHostPresetChoice when TryConsumeSite(r14, DirectMode.Host):
                            ctx.R0 = (uint)Math.Clamp(rules.Preset, 0, 4);
                            LogDirect($"host preset -> {ctx.R0} (r14=0x{r14:X8})");
                            return;
                        case SiteHostWeightChoice when TryConsumeSite(r14, DirectMode.Host):
                            ctx.R0 = (uint)Math.Clamp(rules.Weight, 0, 4);
                            LogDirect($"host weight -> {ctx.R0} (r14=0x{r14:X8})");
                            return;
                        case SiteHostLevelChoice when TryConsumeSite(r14, DirectMode.Host):
                            ctx.R0 = (uint)Math.Clamp(rules.Level, 0, 4);
                            LogDirect($"host level -> {ctx.R0} (r14=0x{r14:X8})");
                            return;
                        case SiteHostVehicleChoice when TryConsumeSite(r14, DirectMode.Host):
                            ctx.R0 = (uint)Math.Clamp(rules.Vehicle, 0, 2);
                            LogDirect($"host vehicle -> {ctx.R0} (r14=0x{r14:X8})");
                            return;
                    }
                }
                origMenuChoice(ctx);
            };

            var origRuleCheck = F.Patches.FUN_02052C98;
            F.Patches.FUN_02052C98 = ctx =>
            {
                bool isGuestCheck = !Recomp.IsUnwinding && ctx.R14 == SiteGuestRuleCheck;
                if (isGuestCheck)
                {
                    LogDirect($"guest rule check FUN_02052C98 enter (r14=0x{ctx.R14:X8})");
                    SetLoading(1, 38, 2, "正在校验对战规则与参战角色...");
                    WanBatterySaveReader.SavePartyCacheFromRam(s_dataFolder, s_targetSlot);
                    s_inNativeRuleCheck = true;
                    s_singleCharPickerUsed = false;
                    try
                    {
                        origRuleCheck(ctx);
                    }
                    finally
                    {
                        s_inNativeRuleCheck = false;
                    }
                    if (!Recomp.IsUnwinding)
                    {
                        uint ok = ctx.R0;
                        LogDirect($"guest rule check FUN_02052C98 exit r0={ok}");
                        if (ok == 0)
                        {
                            s_guestAutoSentMsgPending = false;
                            s_autoPreBattleMenuPending = false;
                            s_autoBattleStartMsgPending = false;
                            s_autoVsScreenPending = false;
                            s_autoSingleCharActive = false;
                            HideLoading();
                            EnqueueNotice("warning", "联机对战", "所选存档不符合房主设定的对战规则，已交还手动操作。", 5500);
                        }
                    }
                    return;
                }
                if (s_mode != (int)DirectMode.Host || Recomp.IsUnwinding || ctx.R14 != SiteHostRuleCheck)
                {
                    origRuleCheck(ctx);
                    return;
                }
                LogDirect($"host rule check FUN_02052C98 enter (r14=0x{ctx.R14:X8})");
                SetLoading(1, 38, 2, "正在校验对战规则与参战角色...");
                WanBatterySaveReader.SavePartyCacheFromRam(s_dataFolder, s_targetSlot);
                s_inNativeRuleCheck = true;
                s_singleCharPickerUsed = false;
                try
                {
                    origRuleCheck(ctx);
                }
                finally
                {
                    s_inNativeRuleCheck = false;
                }
                if (!Recomp.IsUnwinding && s_mode == (int)DirectMode.Host)
                {
                    uint ok = ctx.R0;
                    LogDirect($"host rule check FUN_02052C98 exit r0={ok}");
                    if (ok == 0)
                    {
                        s_autoSingleCharActive = false;
                        HideLoading();
                        Disarm();
                        EnqueueNotice("warning", "联机对战", "所选存档不符合当前对战规则（如重量/等级/车种限制），已交还手动操作。", 5500);
                    }
                }
            };

            var origSingleCharPicker = F.Patches.FUN_02040510;
            F.Patches.FUN_02040510 = ctx =>
            {
                if (!s_inNativeRuleCheck || !s_autoSingleCharActive || Recomp.IsUnwinding
                    || ctx.R14 != SiteSingleCharPicker || s_singleCharPickerUsed)
                {
                    origSingleCharPicker(ctx);
                    return;
                }

                s_singleCharPickerUsed = true;
                WanBatterySaveReader.SavePartyCacheFromRam(s_dataFolder, s_targetSlot);

                int chosen = -1;
                int desired = Math.Clamp(s_targetSingleCharSlot, 0, 2);
                sbyte desiredRec = Memory.Peek<sbyte>(0x0219F7F4u + (uint)desired);
                if (desiredRec >= 0 && (Memory.Read8(0x021A0BCCu + (uint)desiredRec * 0x70u + 0xEu) & 3u) == 0)
                {
                    chosen = desired;
                }
                else
                {
                    for (int i = 0; i < 3; i++)
                    {
                        sbyte rec = Memory.Peek<sbyte>(0x0219F7F4u + (uint)i);
                        if (rec >= 0 && (Memory.Read8(0x021A0BCCu + (uint)rec * 0x70u + 0xEu) & 3u) == 0)
                        {
                            chosen = i;
                            break;
                        }
                    }
                    if (chosen >= 0 && chosen != desired)
                    {
                        EnqueueNotice("warning", "单人战选人", $"所选 {desired + 1} 号位角色不可用，已自动切换为 {chosen + 1} 号位。", 3500);
                    }
                }

                if (chosen >= 0)
                {
                    ctx.R0 = (uint)chosen;
                    LogDirect($"single-battle char auto-picked slot={chosen} (desired={desired}, r14=0x{ctx.R14:X8})");
                    return;
                }

                HideLoading();
                origSingleCharPicker(ctx);
            };

            var origMsg3C160 = F.Patches.FUN_0203C160;
            F.Patches.FUN_0203C160 = ctx =>
            {
                if (s_mode == (int)DirectMode.Host && !Recomp.IsUnwinding)
                {
                    uint r14 = ctx.R14;
                    if ((r14 is SiteHostConfirmRuleMsg or SiteHostWirelessMsg) && TryConsumeSite(r14, DirectMode.Host))
                    {
                        LogDirect($"skip host confirm msg (r14=0x{r14:X8})");
                        return;
                    }
                }
                origMsg3C160(ctx);
            };

            var origChoice3C2F8 = F.Patches.FUN_0203C2F8;
            F.Patches.FUN_0203C2F8 = ctx =>
            {
                if (s_mode == (int)DirectMode.Host && !Recomp.IsUnwinding)
                {
                    uint r14 = ctx.R14;
                    if ((r14 is SiteHostConfirmRuleYesNo or SiteHostWirelessYesNo) && TryConsumeSite(r14, DirectMode.Host))
                    {
                        ctx.R0 = 1u;
                        LogDirect($"host confirm choice -> YES (r14=0x{r14:X8})");
                        return;
                    }
                }
                origChoice3C2F8(ctx);
            };

            var origStartParent = F.Patches.FUN_020D5D88;
            F.Patches.FUN_020D5D88 = ctx =>
            {
                bool armed = s_mode == (int)DirectMode.Host && !Recomp.IsUnwinding && ctx.R14 == SiteHostStartParent;
                if (armed)
                {
                    WanMultiplayer.ResyncMacIfActive();
                    LogDirect($"host WM_StartParent FUN_020D5D88 enter (r14=0x{ctx.R14:X8})");
                }
                origStartParent(ctx);
                if (armed && !Recomp.IsUnwinding)
                {
                    lock (s_lock)
                    {
                        s_mode = (int)DirectMode.None;
                        s_inNativeRuleCheck = false;
                        s_justDisarmed = true;
                        s_skippedSavePickerUi = false;
                        s_consumedSites.Clear();
                        s_hostChallengeOpenedPending = true;
                        s_hostAutoAcceptPending = true;
                    }
                    SetLoading(1, 52, 3, "DS 对战房间已开启，等待对手接入...");
                    LogDirect($"host WM_StartParent opened -> disarmed (r0=0x{ctx.R0:X8})");
                }
            };

            var origStartScan = F.Patches.FUN_020D5E54;
            F.Patches.FUN_020D5E54 = ctx =>
            {
                bool armed = s_mode == (int)DirectMode.Guest && !Recomp.IsUnwinding && ctx.R14 == SiteGuestStartScan;
                if (armed)
                {
                    WanMultiplayer.ResyncMacIfActive();
                    // 0x021A4820 同时是存档选择槽位和挑战状列表光标行，进列表前必须清零，避免停在空行！
                    Memory.Write32(AddrSelectedSaveSlot, 0u);
                    LogDirect($"guest WM_StartScan FUN_020D5E54 enter (r14=0x{ctx.R14:X8}, cursor reset to 0)");
                }
                origStartScan(ctx);
                if (armed && !Recomp.IsUnwinding)
                {
                    Disarm();
                    s_guestAutoAcceptPending = true;
                    s_guestScanHitTicks = 0;
                    SetLoading(1, 48, 3, "正在搜索房主的 DS 对战房间...");
                    EnqueueNotice("wan_sys", "联机对战", "已进入「接受挑战」列表，发现房主后将自动发起对战！", 5000);
                    LogDirect($"guest WM_StartScan started -> disarmed (r0=0x{ctx.R0:X8})");
                }
            };

            var origMenu457E0 = F.Patches.FUN_020457E0;
            F.Patches.FUN_020457E0 = ctx =>
            {
                if (!s_autoPreBattleMenuPending || Recomp.IsUnwinding) { origMenu457E0(ctx); return; }
                if (ctx.R14 == SitePreBattleMenu)
                {
                    s_autoPreBattleMenuPending = false;
                    ctx.R0 = 0u;
                    SetLoading(1, 80, 5, "双方已连通，正在加载随机战场与队伍...");
                    LogDirect("pre-battle menu -> START BATTLE (r0=0, r14=0x0205463D)");
                    return;
                }
                origMenu457E0(ctx);
            };

            var origListTick = F.Patches.FUN_0203E3C8;
            F.Patches.FUN_0203E3C8 = ctx =>
            {
                uint r14 = ctx.R14;
                origListTick(ctx);
                if (!s_guestAutoAcceptPending || Recomp.IsUnwinding || r14 != SiteGuestListTick) return;
                if (Memory.Read32(AddrChallengeTable) == 0xFFFFFFFFu) return;

                // 确保光标在第 0 行
                if (Memory.Read32(AddrSelectedSaveSlot) != 0u)
                {
                    Memory.Write32(AddrSelectedSaveSlot, 0u);
                    return;
                }

                // 等 FUN_02044E54 完成首行规则面板渲染并把 [0x020FCDEC+0x20] 写成 0 后再注入 A 键，
                // 这样 L_02053BA4 会直接 beq L_02053BE8，中间零函数调用、零 VBlank 覆写！
                if (Memory.Read32(AddrRenderedChallengeRow) != 0u) return;

                int ticks = ++s_guestScanHitTicks;
                if (ticks <= 15)
                {
                    ushort trig = Memory.Read16(AddrKeypadTrigger);
                    Memory.Write16(AddrKeypadTrigger, (ushort)(trig | 1u));
                    if (ticks == 1)
                    {
                        LogDirect("guest auto-selected challenge row 0 (instant via 0x02053B99)");
                    }
                }
                else
                {
                    s_guestAutoAcceptPending = false;
                }
            };

            var origLoadMap = F.Patches.FUN_020525E0;
            F.Patches.FUN_020525E0 = ctx =>
            {
                if (!Recomp.HasPendingResume && ctx.R14 == SiteLoadBattleMap && ctx.R0 is >= 0x02000000u and <= 0x023FF000u)
                {
                    int mapPick = s_targetRandomMapIndex;
                    if (mapPick >= 0)
                    {
                        uint count = Memory.Read32(0x020FCDECu + 0x34u);
                        if (count is >= 1 and <= 64)
                        {
                            Span<byte> validIds = stackalloc byte[64];
                            int validCount = 0;
                            for (uint i = 0; i < count; i++)
                            {
                                byte id = Memory.Read8(0x020FD760u + i * 4u + 2u);
                                if (id != 0 && validCount < validIds.Length)
                                    validIds[validCount++] = id;
                            }
                            if (validCount > 0)
                            {
                                int idx = mapPick % validCount;
                                byte mapId = validIds[idx];
                                Memory.Write8(ctx.R0 + 0x28u, mapId);
                                LogDirect($"randomized battle map -> id={mapId} (pick={idx}/{validCount})");
                            }
                        }
                    }
                    s_autoVsScreenPending = true;
                    SetLoading(1, 86, 5, "双方已连通，正在加载随机战场与队伍...");
                }
                origLoadMap(ctx);
            };

            var origVsIntro = F.Patches.FUN_02045210;
            F.Patches.FUN_02045210 = ctx =>
            {
                if (!Recomp.HasPendingResume && s_autoVsScreenPending && ctx.R14 == SitePreBattleVsIntro)
                {
                    s_inPreBattleVsIntro = true;
                    s_loggedVsAutoAdvance = false;
                    SetLoading(1, 94, 5, "战场就绪，正在切入对战画面...");
                }
                origVsIntro(ctx);
                if (s_inPreBattleVsIntro && !Recomp.IsUnwinding)
                {
                    s_inPreBattleVsIntro = false;
                    s_autoVsScreenPending = false;
                }
            };

            var origWaitVblank = F.Patches.FUN_020249A8;
            F.Patches.FUN_020249A8 = ctx =>
            {
                if (!s_inPreBattleVsIntro) { origWaitVblank(ctx); return; }
                uint r14 = ctx.R14;
                origWaitVblank(ctx);
                if (s_inPreBattleVsIntro && !Recomp.IsUnwinding && r14 == SitePreBattleVsWait)
                {
                    ushort trig = Memory.Read16(AddrKeypadTrigger);
                    Memory.Write16(AddrKeypadTrigger, (ushort)(trig | 1u));
                    if (!s_loggedVsAutoAdvance)
                    {
                        s_loggedVsAutoAdvance = true;
                        LogDirect("auto-advanced pre-battle VS intro (r14=0x020455E3)");
                    }
                }
            };

            var origPvpBattle = F.Patches.FUN_02092A80;
            F.Patches.FUN_02092A80 = ctx =>
            {
                if (!Recomp.HasPendingResume && ctx.R14 == SiteEnterPvpBattle)
                {
                    s_inPvpBattleCall = true;
                    s_guestAutoSentMsgPending = false;
                    s_autoPreBattleMenuPending = false;
                    s_autoBattleStartMsgPending = false;
                    s_autoVsScreenPending = false;
                    s_inPreBattleVsIntro = false;
                    s_loggedVsAutoAdvance = false;
                    s_guestAutoAcceptPending = false;
                    s_hostAutoAcceptPending = false;
                    s_autoSingleCharActive = false;
                    SetLoading(2, 100, 6, "对战开始！");
                    LogDirect("entered live PvP battle (FUN_02092A80)");
                }
                origPvpBattle(ctx);
                if (s_inPvpBattleCall && !Recomp.IsUnwinding)
                {
                    s_inPvpBattleCall = false;
                    // 为「是否再来一局」重新武装战前提示与 VS 画面自动推进，并同步切换到下一张随机地图。
                    s_autoBattleStartMsgPending = true;
                    s_autoVsScreenPending = true;
                    if (s_targetRandomMapIndex >= 0)
                    {
                        s_targetRandomMapIndex = (s_targetRandomMapIndex + 1) % 1024;
                    }
                    Program.ResetBattleVisualState();
                }
            };

            s_hooksInstalled = true;
            LogDirect("hooks installed");
        }
    }

    public static void ArmDirectHost(int saveSlot, WanBattleRules rules, int singleCharSlot = 0)
    {
        lock (s_lock)
        {
            s_mode = (int)DirectMode.Host;
            s_inNativeRuleCheck = false;
            s_justDisarmed = false;
            s_skipNextFec0 = false;
            s_hostAutoAcceptPending = false;
            s_guestAutoAcceptPending = false;
            s_guestAutoSentMsgPending = false;
            s_autoPreBattleMenuPending = false;
            s_autoBattleStartMsgPending = false;
            s_autoVsScreenPending = false;
            s_inPreBattleVsIntro = false;
            s_loggedVsAutoAdvance = false;
            s_autoSingleCharActive = true;
            s_singleCharPickerUsed = false;
            s_guestScanHitTicks = 0;
            s_targetSlot = Math.Clamp(saveSlot, 0, 2);
            s_targetSingleCharSlot = Math.Clamp(singleCharSlot, 0, 2);
            s_targetRules = rules;
            s_skippedSavePickerUi = false;
            s_hostChallengeOpenedPending = false;
            s_consumedSites.Clear();
        }
        SetLoading(1, 10, 0, "正在启动原生引擎并进入对战模式...");
        EnqueueNotice("wan_sys", "联机对战", $"双方已准备！正在直达原生对战并开启 DS 房间 [{rules.Describe()}]...", 4500);
        LogDirect($"armed host slot={Math.Clamp(saveSlot, 0, 2)} char={Math.Clamp(singleCharSlot, 0, 2)} rules={rules.Encode()}");
    }

    public static void ArmDirectGuest(int saveSlot, int singleCharSlot = 0)
    {
        lock (s_lock)
        {
            s_mode = (int)DirectMode.Guest;
            s_inNativeRuleCheck = false;
            s_justDisarmed = false;
            s_skipNextFec0 = false;
            s_hostAutoAcceptPending = false;
            s_guestAutoAcceptPending = false;
            s_guestAutoSentMsgPending = false;
            s_autoPreBattleMenuPending = false;
            s_autoBattleStartMsgPending = false;
            s_autoVsScreenPending = false;
            s_inPreBattleVsIntro = false;
            s_loggedVsAutoAdvance = false;
            s_autoSingleCharActive = true;
            s_singleCharPickerUsed = false;
            s_guestScanHitTicks = 0;
            s_targetSlot = Math.Clamp(saveSlot, 0, 2);
            s_targetSingleCharSlot = Math.Clamp(singleCharSlot, 0, 2);
            s_skippedSavePickerUi = false;
            s_hostChallengeOpenedPending = false;
            s_consumedSites.Clear();
        }
        SetLoading(1, 12, 0, "房主已开房，正在启动原生引擎...");
        EnqueueNotice("wan_sys", "联机对战", "房主已开启 DS 房间！正在直达原生「接受挑战」列表...", 4500);
        LogDirect($"armed guest slot={Math.Clamp(saveSlot, 0, 2)} char={Math.Clamp(singleCharSlot, 0, 2)}");
    }

    public static void Cancel()
    {
        s_skipNextFec0 = false;
        s_inPvpBattleCall = false;
        s_hostAutoAcceptPending = false;
        s_guestAutoAcceptPending = false;
        s_guestAutoSentMsgPending = false;
        s_autoPreBattleMenuPending = false;
        s_autoBattleStartMsgPending = false;
        s_autoVsScreenPending = false;
        s_inPreBattleVsIntro = false;
        s_loggedVsAutoAdvance = false;
        s_autoSingleCharActive = false;
        s_singleCharPickerUsed = false;
        s_targetRandomMapIndex = -1;
        s_guestScanHitTicks = 0;
        HideLoading();
        Disarm();
    }

    public static void Disarm()
    {
        lock (s_lock)
        {
            s_mode = (int)DirectMode.None;
            s_inNativeRuleCheck = false;
            s_justDisarmed = true;
            s_skippedSavePickerUi = false;
            s_consumedSites.Clear();
            s_hostChallengeOpenedPending = false;
        }
    }

    public static void DrainEvents(out bool hostPrepared, out bool hostChallengeOpened)
    {
        lock (s_lock)
        {
            hostPrepared = false;
            hostChallengeOpened = s_hostChallengeOpenedPending;
            s_hostChallengeOpenedPending = false;
        }
    }

    public static void DrainNotices()
    {
        while (s_notices.TryDequeue(out var n))
        {
            UiBridge.mm3_ui_show_toast(n.Type, n.Title, n.Message, n.DurationMs);
        }
    }

    private static bool TryConsumeSite(uint r14, DirectMode requiredMode, bool disarmOnRepeat = false)
    {
        lock (s_lock)
        {
            int mode = s_mode;
            if (mode == (int)DirectMode.None) return false;
            if (requiredMode != DirectMode.None && mode != (int)requiredMode) return false;
            if (s_consumedSites.Add(r14)) return true;
            if (disarmOnRepeat)
            {
                s_mode = (int)DirectMode.None;
                s_skippedSavePickerUi = false;
                s_consumedSites.Clear();
                LogDirect($"disarmed on repeated major menu site r14=0x{r14:X8}");
            }
            return false;
        }
    }

    private static void LogDirect(string msg)
    {
        string line = $"[DIRECT_VS] {msg}";
        GameLogger.Info("WAN", line);
        if (s_directTestLogging)
        {
            Console.Error.WriteLine(line);
        }
    }

    private static void EnqueueNotice(string type, string title, string message, int durationMs)
    {
        while (s_notices.Count >= 16 && s_notices.TryDequeue(out _)) { }
        s_notices.Enqueue((type, title, message, durationMs));
    }
}
