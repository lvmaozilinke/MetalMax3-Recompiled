using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MetalMax3.Roguelike;

/// <summary>
/// 肉鸽玩法的状态机与自动存档。所有公开入口都只在宿主 UI 线程调用；
/// 战斗桥只通过 RoguelikeBattleBridge 的线程安全快照与本类交互。
/// </summary>
internal static class RoguelikeRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static string s_runPath = "";
    private static string s_profilePath = "";
    private static RogueRunState? s_run;
    private static RogueProfile s_profile = new();
    private static string s_selectedRoleId = "hunter";
    private static string s_selectedVehicleId = "v_scout";
    private static string? s_status;
    private static bool s_statusError;
    private static bool s_initialized;
    private static bool s_uiBound;
    private static bool s_atTitle = true;
    private static bool s_setupMode;
    private static bool s_overlayOpen;
    private static bool s_overlayReopenRequested;
    private static bool s_battleSeen;

    internal static bool IsInitialized => s_initialized;
    internal static bool IsOverlayOpen => s_overlayOpen;
    private const int EngageTimeoutMs = RoguelikeHtml.WaitTimeoutSeconds * 1000;

    internal static void Initialize(string dataFolder)
    {
        if (s_initialized) return;
        try
        {
            string saveDir = Path.Combine(dataFolder, "saves", "roguelike");
            Directory.CreateDirectory(saveDir);
            s_runPath = Path.Combine(saveDir, "run.json");
            s_profilePath = Path.Combine(saveDir, "profile.json");
            s_profile = LoadJson<RogueProfile>(s_profilePath) ?? new RogueProfile();
            s_run = LoadJson<RogueRunState>(s_runPath);
            if (s_run != null)
            {
                NormalizeLoadedRun(s_run);
                s_selectedRoleId = s_run.RoleId;
                s_selectedVehicleId = s_run.VehicleId;
            }
            s_initialized = true;
            GameLogger.Info("ROGUELIKE", $"肉鸽存档已加载：dir={saveDir}, hasRun={s_run != null}, runs={s_profile.Runs}, wins={s_profile.Victories}, best={s_profile.BestStage}");
        }
        catch (Exception ex)
        {
            // 即使存档损坏也不能影响原版游戏启动。
            GameLogger.Error("ROGUELIKE", "初始化肉鸽存档失败：" + ex.Message, ex);
            s_profile = new RogueProfile();
            s_run = null;
            s_initialized = true;
        }
    }

    internal static void BindUi()
    {
        s_uiBound = true;
        Render();
    }

    private static T? LoadJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path)) return null;
            string text = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", $"读取 {Path.GetFileName(path)} 失败，将忽略旧文件：{ex.Message}");
            return null;
        }
    }

    private static void NormalizeLoadedRun(RogueRunState run)
    {
        if (run.Phase == RoguePhase.BattleWaiting) run.Phase = RoguePhase.BattlePrep;
        run.Items ??= new Dictionary<string, int>();
        run.RouteChoices ??= new List<RogueRoomChoice>();
        run.Trail ??= new List<RogueTrailEntry>();
        run.ShopOffers ??= new List<RogueItemOffer>();
        run.EventOutcome ??= new List<string>();
        run.SeenEvents ??= new List<string>();
        run.Stage = Math.Clamp(run.Stage, 1, RogueContent.FinalStage);
        run.Gold = Math.Max(0, run.Gold);
        if (RogueContent.Item(run.RoleId) == null || RogueContent.Role(run.RoleId).Id != run.RoleId) run.RoleId = "hunter";
        if (RogueContent.Vehicle(run.VehicleId).Id != run.VehicleId) run.VehicleId = "v_scout";
        if (run.WeaponId != null && RogueContent.Item(run.WeaponId)?.Kind != RogueItemKind.Weapon) run.WeaponId = null;
        if (run.EquipmentId != null && RogueContent.Item(run.EquipmentId)?.Kind != RogueItemKind.Equipment) run.EquipmentId = null;
        if (run.RngState == 0) run.RngState = NewSeed();
        if (run.Phase == RoguePhase.Result && run.Result is { Victory: false }) run.Phase = RoguePhase.RunOver;
    }

    private static ulong NewSeed()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        ulong value = BitConverter.ToUInt64(bytes);
        return value == 0 ? 0x9E3779B97F4A7C15UL : value;
    }

    private static void SaveRun()
    {
        if (s_run == null) return;
        SaveJson(s_runPath, s_run);
    }

    private static void SaveProfile()
    {
        SaveJson(s_profilePath, s_profile);
    }

    private static void SaveJson<T>(string path, T value)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", $"写入 {Path.GetFileName(path)} 失败：{ex.Message}", ex);
        }
    }

    private static void Commit(bool saveRun = true, bool saveProfile = false)
    {
        if (saveRun) SaveRun();
        if (saveProfile) SaveProfile();
    }

    private static void Render()
    {
        if (!s_uiBound) return;
        try
        {
            string markup = RoguelikeHtml.Build(
                s_run, s_profile, s_atTitle, s_setupMode,
                s_selectedRoleId, s_selectedVehicleId, s_status, s_statusError);
            UiBridge.mm3_ui_set_roguelike_markup(markup);
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "生成界面标记失败：" + ex.Message, ex);
        }
    }

    internal static void NotifyOverlayClosedExternally()
    {
        s_overlayOpen = false;
    }

    internal static void NotifyOverlayOpenedExternally()
    {
        s_overlayOpen = true;
    }

    internal static bool ConsumeOverlayReopenRequest()
    {
        bool value = s_overlayReopenRequested;
        s_overlayReopenRequested = false;
        return value;
    }

    private static void ReopenOverlay()
    {
        if (ShowOverlay()) s_overlayReopenRequested = true;
    }

    /// <summary>
    /// 推送最新标记并确保覆盖层可见。UI 层的 visible 标志在出击时会被宿主置为 false，
    /// 因此再次打开前必须先恢复它，否则 RoguelikeWindow::show() 仍会保持隐藏。
    /// </summary>
    private static bool ShowOverlay()
    {
        Render();
        if (!s_uiBound) return false;
        try
        {
            UiBridge.mm3_ui_set_roguelike_visible(true);
            UiBridge.mm3_ui_open_roguelike();
            s_overlayOpen = true;
            return true;
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "打开肉鸽界面失败：" + ex.Message, ex);
            return false;
        }
    }

    private static void SetStatus(string? message, bool error = false)
    {
        s_status = message;
        s_statusError = error;
    }

    /// <summary>
    /// 处理来自 RmlUi 的一个 data-roguelike 命令。
    /// 返回 EngageBattle 表示遇敌请求已发出，宿主保持模拟运行并等待原版遇敌。
    /// </summary>
    internal static RogueCommandOutcome HandleCommand(string command, bool gameRunning, bool inBattle)
    {
        if (!s_initialized || string.IsNullOrWhiteSpace(command)) return RogueCommandOutcome.None;
        command = command.Trim();
        if (command.StartsWith("open", StringComparison.Ordinal))
        {
            // 从菜单栏重新打开：进行中的远征应回到当前阶段（包括正在等待遇敌的出击），
            // 而不是退回标题或设置页覆盖进度。
            bool hasActiveRun = s_run != null && !s_run.Finished;
            s_atTitle = !hasActiveRun;
            s_setupMode = false;
            SetStatus(null);
            ShowOverlay();
            return RogueCommandOutcome.None;
        }

        var (name, arg) = Split(command);
        if (s_run != null) s_run.StatusMessage = null;
        switch (name)
        {
            case "close":
                s_overlayOpen = false;
                SetStatus(null);
                return RogueCommandOutcome.None;
            case "select_role":
                if (RogueContent.Roles.Any(r => r.Id == arg)) { s_selectedRoleId = arg; SetStatus(null); Render(); }
                return RogueCommandOutcome.None;
            case "select_vehicle":
                if (RogueContent.Vehicles.Any(v => v.Id == arg)) { s_selectedVehicleId = arg; SetStatus(null); Render(); }
                return RogueCommandOutcome.None;
            case "new_run":
                s_atTitle = true;
                s_setupMode = true;
                if (s_run != null && !s_run.Finished) SetStatus("开始新远征会覆盖当前远征进度（原版存档不受影响）。", false);
                else SetStatus(null);
                Render();
                return RogueCommandOutcome.None;
            case "to_title":
                s_atTitle = true;
                s_setupMode = false;
                SetStatus(null);
                Render();
                return RogueCommandOutcome.None;
            case "start_run":
                StartNewRun();
                return RogueCommandOutcome.None;
            case "continue":
            case "resume":
                if (s_run != null && !s_run.Finished)
                {
                    s_atTitle = false;
                    s_setupMode = false;
                    SetStatus(null);
                    Render();
                }
                return RogueCommandOutcome.None;
            default:
                break;
        }

        // 以下命令都在当前远征界面内。
        if (s_atTitle || s_run == null)
        {
            Render();
            return RogueCommandOutcome.None;
        }

        switch (name)
        {
            case "choose_room":
                return CommandChooseRoom(arg);
            case "back_to_map":
                return CommandBackToMap();
            case "cancel_engage":
                return CommandCancelEngage();
            case "engage":
                return CommandEngage(gameRunning, inBattle);
            case "advance":
                CommandAdvance();
                return RogueCommandOutcome.None;
            case "buy":
                CommandBuy(arg);
                return RogueCommandOutcome.None;
            case "shop_repair":
                CommandShopRepair();
                return RogueCommandOutcome.None;
            case "rest":
                CommandRest(arg);
                return RogueCommandOutcome.None;
            case "event_choice":
                CommandEventChoice(arg);
                return RogueCommandOutcome.None;
            case "use_item":
                CommandUseItem(arg);
                return RogueCommandOutcome.None;
            case "equip_weapon":
                CommandEquip(arg, isWeapon: true);
                return RogueCommandOutcome.None;
            case "equip_gear":
                CommandEquip(arg, isWeapon: false);
                return RogueCommandOutcome.None;
            default:
                GameLogger.Warn("ROGUELIKE", $"未知命令：{command}");
                return RogueCommandOutcome.None;
        }
    }

    private static (string Name, string Arg) Split(string command)
    {
        int index = command.IndexOf(':');
        return index < 0 ? (command, "") : (command[..index], command[(index + 1)..]);
    }

    private static bool TryIndex(string arg, int count, out int index)
    {
        index = -1;
        return int.TryParse(arg, out index) && index >= 0 && index < count;
    }

    private static bool CanUseInventory(RogueRunState state) =>
        !state.Finished && state.Phase is RoguePhase.Routes or RoguePhase.BattlePrep or RoguePhase.Event
            or RoguePhase.EventResult or RoguePhase.Shop or RoguePhase.Rest or RoguePhase.RestResult;

    // ---------------------------------------------------------------- 新建远征

    private static void StartNewRun()
    {
        var role = RogueContent.Role(s_selectedRoleId);
        var vehicle = RogueContent.Vehicle(s_selectedVehicleId);
        var rng = new RogueRng(NewSeed());
        var state = new RogueRunState
        {
            RoleId = role.Id,
            VehicleId = vehicle.Id,
            Gold = RogueContent.BaseStartingGold,
            RngState = rng.State,
            Stage = 1,
            HighestStage = 1,
        };
        foreach (string itemId in role.StartItems)
            RogueContent.AddItem(state, itemId, 1);
        if (role.StartEquipment != null)
        {
            RogueContent.AddItem(state, role.StartEquipment, 1);
            if (RogueContent.Item(role.StartEquipment)?.Kind == RogueItemKind.Weapon) state.WeaponId = role.StartEquipment;
            else state.EquipmentId = role.StartEquipment;
        }
        s_run = state;
        s_atTitle = false;
        s_setupMode = false;
        s_status = null;
        s_statusError = false;
        s_profile.Runs++;
        GenerateRoutes(state, rng);
        state.RngState = rng.State;
        Commit(saveRun: true, saveProfile: true);
        GameLogger.Info("ROGUELIKE", $"开始新的远征：role={role.Id}, vehicle={vehicle.Id}, seed={state.RngState:X16}");
        Render();
    }

    private static void GenerateRoutes(RogueRunState state, RogueRng rng)
    {
        state.Phase = RoguePhase.Routes;
        state.CurrentRoom = null;
        state.CurrentEncounter = null;
        state.Result = null;
        state.RouteChoices.Clear();
        state.CurrentEventId = null;
        state.EventOutcome.Clear();
        state.RestOutcome = null;

        if (state.Stage % 3 == 0)
        {
            var bossEncounter = RogueContent.BuildBossEncounter(state.Stage, rng);
            state.RouteChoices.Add(new RogueRoomChoice
            {
                Kind = RogueRoomKind.Boss,
                Title = state.Stage >= RogueContent.FinalStage ? "终焉首领 · " + bossEncounter.Title : "首领 · " + bossEncounter.Title,
                Subtitle = state.Stage >= RogueContent.FinalStage ? "击败它，结束这场远征" : "击败它，才能继续前进",
                Tag = "首领",
                Icon = "王",
                Encounter = bossEncounter,
            });
            return;
        }

        var choices = new List<RogueRoomChoice>();
        bool elite = state.Stage >= 2 && rng.Percent(state.Stage >= 8 ? 45 : 32);
        var encounter = RogueContent.BuildRandomEncounter(state, elite, rng);
        choices.Add(new RogueRoomChoice
        {
            Kind = elite ? RogueRoomKind.Elite : RogueRoomKind.Battle,
            Title = elite ? "精英遭遇" : "遭遇战",
            Subtitle = encounter.Title,
            Tag = elite ? "精英" : "战斗",
            Icon = elite ? "精" : "战",
            Encounter = encounter,
        });

        var others = new List<RogueRoomKind> { RogueRoomKind.Event, RogueRoomKind.Shop, RogueRoomKind.Rest };
        rng.Shuffle(others);
        foreach (var kind in others.Take(2))
        {
            choices.Add(kind switch
            {
                RogueRoomKind.Event => new RogueRoomChoice { Kind = kind, Title = "未知信号", Subtitle = "特殊事件", Tag = "事件", Icon = "事" },
                RogueRoomKind.Shop => new RogueRoomChoice { Kind = kind, Title = "流浪商店", Subtitle = "补给与改装", Tag = "商店", Icon = "商" },
                _ => new RogueRoomChoice { Kind = kind, Title = "临时营地", Subtitle = "休整战车", Tag = "休整", Icon = "营" },
            });
        }
        rng.Shuffle(choices);
        state.RouteChoices.AddRange(choices);
    }

    // ---------------------------------------------------------------- 路线与房间

    private static RogueCommandOutcome CommandChooseRoom(string arg)
    {
        var state = s_run!;
        if (state.Finished || state.Phase != RoguePhase.Routes || !TryIndex(arg, state.RouteChoices.Count, out int index))
            return RogueCommandOutcome.None;
        var choice = state.RouteChoices[index];
        state.CurrentRoom = choice;
        state.StatusMessage = null;
        SetStatus(null);
        var rng = new RogueRng(state.RngState);
        switch (choice.Kind)
        {
            case RogueRoomKind.Battle:
            case RogueRoomKind.Elite:
            case RogueRoomKind.Boss:
                state.CurrentEncounter = choice.Encounter;
                state.Phase = RoguePhase.BattlePrep;
                state.Result = null;
                break;
            case RogueRoomKind.Event:
            {
                var def = RogueContent.PickEvent(state, rng);
                state.CurrentEventId = def.Id;
                state.EventOutcome.Clear();
                state.Phase = RoguePhase.Event;
                break;
            }
            case RogueRoomKind.Shop:
                state.ShopOffers = RogueContent.BuildShopOffers(state, rng);
                state.Phase = RoguePhase.Shop;
                break;
            case RogueRoomKind.Rest:
                state.RestOutcome = null;
                state.Phase = RoguePhase.Rest;
                break;
        }
        state.RngState = rng.State;
        Commit();
        Render();
        return RogueCommandOutcome.None;
    }

    private static RogueCommandOutcome CommandCancelEngage()
    {
        var state = s_run!;
        if (state.Finished || state.Phase != RoguePhase.BattleWaiting) return RogueCommandOutcome.None;
        if (!RoguelikeBattleBridge.HasPendingRequest)
        {
            // 原版流程已经取走请求，战斗随时可能开始；此时撤回只会让结算失去对应计划。
            SetStatus("原版遇敌流程已经接手本次出击，战斗即将开始，无法取消。", true);
            Render();
            return RogueCommandOutcome.None;
        }
        RoguelikeBattleBridge.CancelActive();
        state.Phase = RoguePhase.BattlePrep;
        SetStatus("已取消本次出击，可重新整备或再次出击。");
        Commit();
        Render();
        GameLogger.Info("ROGUELIKE", "玩家取消了尚未被原版流程取走的遇敌请求。");
        return RogueCommandOutcome.None;
    }

    private static RogueCommandOutcome CommandBackToMap()
    {
        var state = s_run!;
        if (state.Phase == RoguePhase.BattlePrep && !state.Finished)
        {
            state.CurrentRoom = null;
            state.CurrentEncounter = null;
            state.Phase = RoguePhase.Routes;
            SetStatus(null);
            Commit();
            Render();
        }
        return RogueCommandOutcome.None;
    }

    private static RogueCommandOutcome CommandEngage(bool gameRunning, bool inBattle)
    {
        var state = s_run!;
        if (state.Finished || state.Phase != RoguePhase.BattlePrep || state.CurrentEncounter == null)
            return RogueCommandOutcome.None;
        if (!gameRunning)
        {
            SetStatus("游戏尚未开始：请先关闭肉鸽面板并启动原版游戏，进入野外后再来出击。", true);
            Render();
            return RogueCommandOutcome.None;
        }
        if (inBattle)
        {
            SetStatus("原版游戏正在战斗中，暂时无法调度远征战斗。", true);
            Render();
            return RogueCommandOutcome.None;
        }
        var plan = BuildCurrentPlan(state);
        if (!RoguelikeBattleBridge.TryStartBattle(plan))
        {
            SetStatus("上一次出击请求尚未完成，请稍候再试。", true);
            Render();
            return RogueCommandOutcome.None;
        }
        state.Phase = RoguePhase.BattleWaiting;
        state.StatusMessage = null;
        SetStatus(null);
        Commit();
        try
        {
            UiBridge.mm3_ui_set_roguelike_visible(false);
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "隐藏肉鸽界面失败：" + ex.Message);
        }
        s_overlayOpen = false;
        try
        {
            UiBridge.mm3_ui_show_toast("info", "肉鸽远征",
                "遇敌已就绪：请关闭或收起面板，回到野外移动；下一场随机遇敌将替换为当前敌群。", 6500);
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "出击提示弹出失败：" + ex.Message);
        }
        GameLogger.Info("ROGUELIKE", $"出击：stage={state.Stage}, room={state.CurrentRoom?.Kind}, title={plan.Title}, groups={string.Join(",", plan.Groups.Select(g => $"{(g.Length > 1 ? g[1] : 0)}x{g[0]}"))}, firepower={plan.Firepower}, bombard={plan.BombardDamage}, armor={plan.ArmorPercent}%");
        return RogueCommandOutcome.EngageBattle;
    }

    private static RogueBattlePlan BuildCurrentPlan(RogueRunState state)
    {
        var encounter = state.CurrentEncounter ?? throw new InvalidOperationException("当前没有待出击的敌人编队。");
        var groups = RogueContent.EffectiveGroups(encounter, state.PendingSmoke);
        var flatIds = groups.SelectMany(g => Enumerable.Repeat(g.MonsterId, g.Count)).ToArray();
        int firepower = RogueContent.FirepowerFor(state);
        int bombard = RogueContent.BombardDamageFor(state);
        return new RogueBattlePlan
        {
            Title = encounter.Title,
            Elite = encounter.Elite,
            Boss = encounter.Boss,
            Stage = state.Stage,
            Groups = groups.Select(g => new[] { g.MonsterId, g.Count }).ToArray(),
            EnemyIds = flatIds,
            Firepower = firepower,
            BombardDamage = bombard,
            ArmorPercent = RogueContent.ArmorFor(state),
            BountyPercent = RogueContent.BountyPercentFor(state),
            FortunePercent = 50 * Math.Max(0, state.PendingFortune),
            GuaranteedLoot = state.PendingScanner > 0,
            BaseGold = Math.Max(1, encounter.BaseGold),
            GoldBonusFlat = 0,
        };
    }

    // ---------------------------------------------------------------- 战斗结算回调

    internal static void Tick(bool inBattle, bool gameRunning)
    {
        if (!s_initialized) return;

        if (inBattle)
        {
            RoguelikeBattleBridge.SampleBattleState();
            if (!s_battleSeen)
            {
                s_battleSeen = true;
            }
            // 即使面板是在战斗开始后才从菜单栏打开的，也保持战斗画面无遮挡。
            if (s_overlayOpen)
            {
                try { UiBridge.mm3_ui_set_roguelike_visible(false); }
                catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "隐藏肉鸽界面失败：" + ex.Message); }
                s_overlayOpen = false;
            }
            return;
        }

        if (s_battleSeen)
        {
            s_battleSeen = false;
            if (RoguelikeBattleBridge.TryTakeResolution(out var plan, out var capture) && plan != null && capture != null && s_run != null)
            {
                ResolveBattle(s_run, capture, plan);
                return;
            }
            // 不是我们调度的战斗，或场景已经重置。放弃本次挂起计划并恢复面板。
            RoguelikeBattleBridge.ResetActive();
            if (s_run is { Finished: false, Phase: RoguePhase.BattleWaiting })
            {
                s_run.Phase = RoguePhase.BattlePrep;
                SetStatus("本次出击未匹配到远征敌群，已安全返回出击准备。", true);
                Commit();
            }
            if (s_run != null && !s_run.Finished)
            {
                ReopenOverlay();
            }
            else
            {
                Render();
            }
            return;
        }

        if (s_run is { Finished: false, Phase: RoguePhase.BattleWaiting } && RoguelikeBattleBridge.HasActivePlan)
        {
            long waited = RoguelikeBattleBridge.WaitingMilliseconds;
            bool pending = RoguelikeBattleBridge.HasPendingRequest;
            // 请求尚未被原版取走时，90 秒后自动取消；已经被取走说明战斗转场已经开始，
            // 多给 15 秒宽限，避免在场景建立前一刻误取消。
            if (waited > EngageTimeoutMs && (pending || waited > EngageTimeoutMs + 15000))
            {
                RoguelikeBattleBridge.CancelActive();
                s_run.Phase = RoguePhase.BattlePrep;
                SetStatus("等待超时：未进入原版战斗，已取消遇敌请求并返回出击准备。请关闭面板，移动到可遇敌的野外区域后再试。", true);
                Commit();
                GameLogger.Warn("ROGUELIKE", "出击超时：未进入原版战斗，已取消遇敌请求并返回准备界面。");
                ReopenOverlay();
            }
        }
    }

    private static void ResolveBattle(RogueRunState state, RogueBattleCapture capture, RogueBattlePlan plan)
    {
        bool victory = capture.EnemyTotal > 0 && capture.EnemyAlive == 0 && capture.PartyAlive > 0;
        var rng = new RogueRng(state.RngState);
        state.Battles++;
        var result = new RogueBattleResult
        {
            Victory = victory,
            Boss = plan.Boss,
            Elite = plan.Elite,
            Stage = plan.Stage,
            Title = plan.Title,
            EnemyDefeated = Math.Max(0, capture.EnemyTotal - capture.EnemyAlive),
            EnemyTotal = capture.EnemyTotal,
            PartyAlive = capture.PartyAlive,
            PartyTotal = capture.PartyTotal,
        };

        if (!victory)
        {
            result.Lines.Add("战车在烈焰中停下了。");
            result.Lines.Add($"本次远征止步于第 {plan.Stage} 站 · {RogueContent.KindDisplay(state.CurrentRoom?.Kind ?? RogueRoomKind.Battle)}「{plan.Title}」。");
            result.Lines.Add($"共完成 {Math.Max(0, state.Battles - 1)} 场战斗，累计击破 {Math.Max(0, state.TotalEnemiesDefeated) + Math.Max(0, capture.EnemyTotal - capture.EnemyAlive)} 名敌人。");
            result.Lines.Add("不要紧，废土上的猎手从不缺下一次出发。");
            state.Kills += Math.Max(0, capture.EnemyTotal - capture.EnemyAlive);
            state.TotalEnemiesDefeated += Math.Max(0, capture.EnemyTotal - capture.EnemyAlive);
            state.Result = result;
            ClearPending(state);
            state.Finished = true;
            state.Phase = RoguePhase.RunOver;
            state.RngState = rng.State;
            UpdateProfileAfterRun(state, victory: false);
            Commit(saveRun: true, saveProfile: true);
            GameLogger.Info("ROGUELIKE", $"战斗失败：stage={plan.Stage}, title={plan.Title}, partyAlive={capture.PartyAlive}/{capture.PartyTotal}, enemyAlive={capture.EnemyAlive}/{capture.EnemyTotal}, battles={state.Battles}");
            ReopenOverlay();
            return;
        }

        int baseGold = plan.BaseGold + plan.GoldBonusFlat;
        double multiplier = (100 + Math.Max(0, plan.BountyPercent)) * (100 + Math.Max(0, plan.FortunePercent)) / 10000.0;
        int gold = Math.Max(5, (int)Math.Round(baseGold * multiplier, MidpointRounding.AwayFromZero));
        state.Gold += gold;
        state.GoldEarned += gold;
        state.Kills += capture.EnemyTotal;
        state.TotalEnemiesDefeated += capture.EnemyTotal;
        state.TotalBombardDamage += capture.BombardDamage;
        if (plan.Boss) state.BossKills++;
        result.Gold = gold;

        result.Lines.Add($"战斗胜利！{capture.EnemyTotal} 名敌人全部失去战斗力。");
        string multiplierNote = plan.FortunePercent > 0 || plan.BountyPercent > 0
            ? $"（基础 {baseGold}，赏金 +{plan.BountyPercent}%，幸运 +{plan.FortunePercent}%）"
            : $"（基础 {baseGold}）";
        result.Lines.Add($"战利品金币 +{gold} {multiplierNote}。");

        bool wantGear = plan.GuaranteedLoot || plan.Boss || (plan.Elite ? rng.Percent(80) : rng.Percent(Math.Min(45, 12 + state.Stage * 3)));
        if (wantGear)
        {
            var def = RogueContent.PickGearLoot(state, rng, plan.Boss || plan.Elite, out int fallback);
            if (def != null)
            {
                result.LootId = def.Id;
                result.LootAutoEquipped = TryAcquireGear(state, def);
                result.Lines.Add($"缴获 {def.Name}：{def.Description}" + (result.LootAutoEquipped ? "（已自动装备）" : "（已放入背包，可在左侧装备）"));
            }
            else
            {
                result.LootFallbackGold = fallback;
                state.Gold += fallback;
                state.GoldEarned += fallback;
                result.Lines.Add($"所有武器与装备均已收集，残骸折算为 {fallback} 金币。");
            }
        }

        bool wantConsumable = plan.Boss || plan.Elite || rng.Percent(45);
        if (wantConsumable)
        {
            string consumableId = RogueContent.ChooseLootConsumable(rng);
            RogueContent.AddItem(state, consumableId, 1);
            var consumable = RogueContent.Item(consumableId);
            result.Lines.Add($"补给：{consumable?.Name ?? consumableId} ×1。");
        }

        if (plan.Boss)
            result.Lines.Add(state.Stage >= RogueContent.FinalStage ? "最后的首领倒下了。废土的风里，终于有了归途的方向。" : "这一带的霸主已被击破，前路的封锁暂时解除。");
        if (capture.PartyAlive == capture.PartyTotal) result.Lines.Add("全员无伤，战车状态良好。");

        ClearPending(state);
        state.Result = result;
        state.Phase = RoguePhase.Result;
        state.RngState = rng.State;
        state.HighestStage = Math.Max(state.HighestStage, state.Stage);
        if (plan.Boss)
        {
            s_profile.BossKills++;
            s_profile.BestStage = Math.Max(s_profile.BestStage, state.HighestStage);
            SaveProfile();
        }
        Commit(saveRun: true, saveProfile: false);
        GameLogger.Info("ROGUELIKE", $"战斗胜利：stage={plan.Stage}, title={plan.Title}, gold=+{gold}, loot={result.LootId ?? "-"}, fallbackGold={result.LootFallbackGold}, enemy={capture.EnemyTotal}, partyAlive={capture.PartyAlive}/{capture.PartyTotal}, boss={plan.Boss}");
        ReopenOverlay();
    }

    private static bool TryAcquireGear(RogueRunState state, RogueItemDef def)
    {
        RogueContent.AddItem(state, def.Id, 1);
        if (def.Kind == RogueItemKind.Weapon && state.WeaponId == null)
        {
            state.WeaponId = def.Id;
            return true;
        }
        if (def.Kind == RogueItemKind.Equipment && state.EquipmentId == null)
        {
            state.EquipmentId = def.Id;
            return true;
        }
        return false;
    }

    private static void ClearPending(RogueRunState state)
    {
        state.PendingArmorPiercing = 0;
        state.PendingSmoke = 0;
        state.PendingFortune = 0;
        state.PendingScanner = 0;
    }

    private static void UpdateProfileAfterRun(RogueRunState state, bool victory)
    {
        s_profile.BestStage = Math.Max(s_profile.BestStage, state.HighestStage);
        if (victory) s_profile.Victories++;
        s_profile.TotalGoldEarned += state.GoldEarned;
    }

    // ---------------------------------------------------------------- 房间完成

    private static void CommandAdvance()
    {
        var state = s_run!;
        if (state.Finished) return;
        bool canAdvance = state.Phase switch
        {
            RoguePhase.Result => state.Result is { Victory: true },
            RoguePhase.EventResult or RoguePhase.RestResult or RoguePhase.Shop => true,
            _ => false,
        };
        if (!canAdvance) return;
        CompleteCurrentRoom(state);
        Commit(saveRun: true, saveProfile: true);
        Render();
    }

    private static void CompleteCurrentRoom(RogueRunState state)
    {
        if (state.CurrentRoom != null)
        {
            state.Trail.Add(new RogueTrailEntry
            {
                Stage = state.Stage,
                Kind = state.CurrentRoom.Kind,
                Title = state.Result?.Title ?? state.CurrentRoom.Title,
                Boss = state.CurrentRoom.Kind == RogueRoomKind.Boss,
            });
        }
        state.CurrentRoom = null;
        state.CurrentEncounter = null;
        state.Result = null;
        state.EventOutcome.Clear();
        state.RestOutcome = null;
        state.ShopOffers.Clear();
        state.CurrentEventId = null;
        SetStatus(null);

        if (state.Stage >= RogueContent.FinalStage)
        {
            state.HighestStage = RogueContent.FinalStage;
            state.Finished = true;
            state.Phase = RoguePhase.Victory;
            UpdateProfileAfterRun(state, victory: true);
            GameLogger.Info("ROGUELIKE", $"远征通关！battles={state.Battles}, bossKills={state.BossKills}, goldEarned={state.GoldEarned}, role={state.RoleId}, vehicle={state.VehicleId}");
            return;
        }

        state.Stage++;
        state.HighestStage = Math.Max(state.HighestStage, state.Stage);
        s_profile.BestStage = Math.Max(s_profile.BestStage, state.HighestStage);
        var rng = new RogueRng(state.RngState);
        GenerateRoutes(state, rng);
        state.RngState = rng.State;
    }

    // ---------------------------------------------------------------- 商店

    private static void CommandBuy(string arg)
    {
        var state = s_run!;
        if (state.Phase != RoguePhase.Shop || state.Finished || !TryIndex(arg, state.ShopOffers.Count, out int index))
            return;
        var offer = state.ShopOffers[index];
        var def = RogueContent.Item(offer.ItemId);
        if (def == null) return;
        if (offer.Sold) { SetStatus("这件商品已经售出。", true); Render(); return; }
        if (state.Gold < offer.Price) { SetStatus($"金币不足：需要 {offer.Price}，当前只有 {state.Gold}。", true); Render(); return; }
        state.Gold -= offer.Price;
        RogueContent.AddItem(state, def.Id, 1);
        bool auto = false;
        if (def.Kind == RogueItemKind.Weapon && state.WeaponId == null) { state.WeaponId = def.Id; auto = true; }
        else if (def.Kind == RogueItemKind.Equipment && state.EquipmentId == null) { state.EquipmentId = def.Id; auto = true; }
        offer.Sold = true;
        SetStatus($"已购买 {def.Name}（-{offer.Price} 金币）" + (auto ? "，已自动装备。" : "。"), false);
        Commit();
        Render();
    }

    private static void CommandShopRepair()
    {
        var state = s_run!;
        if (state.Phase != RoguePhase.Shop || state.Finished) return;
        int armor = RogueContent.ArmorFor(state);
        if (armor >= RogueContent.ArmorCap) { SetStatus("装甲减伤已经达到上限（60%）。", true); Render(); return; }
        if (state.Gold < RogueContent.ShopRepairPrice) { SetStatus($"修理服务需要 {RogueContent.ShopRepairPrice} 金币，金币不足。", true); Render(); return; }
        int added = Math.Min(RogueContent.ShopRepairAmount, RogueContent.ArmorCap - armor);
        state.Gold -= RogueContent.ShopRepairPrice;
        state.BonusArmor += added;
        SetStatus($"战车检修完成：装甲减伤 +{added}%（-{RogueContent.ShopRepairPrice} 金币）。", false);
        Commit();
        Render();
    }

    // ---------------------------------------------------------------- 休整

    private static void CommandRest(string arg)
    {
        var state = s_run!;
        if (state.Phase != RoguePhase.Rest || state.Finished || !int.TryParse(arg, out int option))
            return;
        string message;
        switch (option)
        {
            case 0:
            {
                int armor = RogueContent.ArmorFor(state);
                int added = Math.Min(RogueContent.RestHealAmount, RogueContent.ArmorCap - armor);
                if (added > 0) state.BonusArmor += added;
                message = added > 0 ? $"你重新焊紧了装甲接缝：装甲减伤 +{added}%。" : "装甲减伤已经达到上限，这次只做了例行检查。";
                break;
            }
            case 1:
                state.BonusFirepower++;
                message = "你把炮管和冷却回路重新调校了一遍：永久火力 +1。";
                break;
            case 2:
            {
                string itemId = RogueContent.ChooseLootConsumable(new RogueRng(state.RngState));
                // 使用局部随机状态避免影响主随机序列：选择由下一次主随机推进决定。
                var rng = new RogueRng(state.RngState);
                itemId = RogueContent.ChooseLootConsumable(rng);
                state.RngState = rng.State;
                RogueContent.AddItem(state, itemId, 1);
                message = $"你在旧补给箱里翻出了 {RogueContent.Item(itemId)?.Name ?? itemId} ×1。";
                break;
            }
            default:
                return;
        }
        state.RestOutcome = message;
        state.Phase = RoguePhase.RestResult;
        SetStatus(null);
        Commit();
        Render();
    }

    // ---------------------------------------------------------------- 事件

    private static void CommandEventChoice(string arg)
    {
        var state = s_run!;
        if (state.Phase != RoguePhase.Event || state.Finished || !int.TryParse(arg, out int option))
            return;
        var def = RogueContent.Event(state.CurrentEventId);
        if (def == null || option < 0 || option >= def.ChoiceLabels.Length)
            return;
        var rng = new RogueRng(state.RngState);
        var lines = new List<string>();
        switch (def.Id)
        {
            case "smoldering_wreck":
                if (option == 0)
                {
                    state.BonusArmor += 8;
                    lines.Add("你拆下尚算完整的复合装甲板：装甲强化 +8。");
                }
                else if (option == 1)
                {
                    state.Gold += 25;
                    lines.Add("你抽出半桶还能用的燃油，卖给了路过的拾荒者：金币 +25。");
                }
                else lines.Add("你摇了摇头，踩下油门离开了这里。");
                break;

            case "one_eye_vendor":
                if (option == 0)
                {
                    if (state.Gold >= 25)
                    {
                        state.Gold -= 25;
                        RogueContent.AddItem(state, "c_ap", 1);
                        lines.Add("你买下一枚军用穿甲弹：金币 -25，获得穿甲弹 ×1。");
                    }
                    else lines.Add("你摸遍口袋也凑不出 25 金币，商贩嗤笑着收起了货箱。");
                }
                else if (option == 1)
                {
                    if (RogueContent.RemoveItem(state, "c_smoke", 1))
                    {
                        state.BonusFirepower++;
                        lines.Add("商贩用一枚烟幕弹换给你一套改装件：永久火力 +1。");
                    }
                    else lines.Add("你身上没有烟幕弹，商贩失去了兴趣。");
                }
                else lines.Add("你挥手告别，独眼商贩很快消失在扬尘里。");
                break;

            case "wishing_machine":
                if (option == 0)
                {
                    if (state.Gold >= 30)
                    {
                        state.Gold -= 30;
                        string first = RogueContent.ChooseLootConsumable(rng);
                        string second = RogueContent.ChooseLootConsumable(rng);
                        RogueContent.AddItem(state, first, 1);
                        RogueContent.AddItem(state, second, 1);
                        lines.Add($"售货机吐出两件补给：{RogueContent.Item(first)?.Name} ×1、{RogueContent.Item(second)?.Name} ×1（金币 -30）。");
                    }
                    else lines.Add("投币口吞不下你仅剩的硬币，机器闪了两下又暗了下去。");
                }
                else if (option == 1)
                {
                    if (state.Gold >= 20)
                    {
                        state.Gold -= 20;
                        state.BonusFirepower++;
                        lines.Add("你一炮震松了卡死的增压阀，又付了 20 金币维修费：永久火力 +1。");
                    }
                    else lines.Add("连维修费都付不起，你只好悻悻收手。");
                }
                else lines.Add("你没有再理会这台老古董，继续赶路。");
                break;

            case "silent_convoy":
                if (option == 0)
                {
                    if (RogueContent.RemoveItem(state, "c_scanner", 1))
                    {
                        var gear = RogueContent.PickGearLoot(state, rng, false, out int fallback);
                        if (gear != null)
                        {
                            bool auto = TryAcquireGear(state, gear);
                            lines.Add($"扫描仪锁定了一只加固货箱：获得 {gear.Name}" + (auto ? "（已自动装备）。" : "（已放入背包）。"));
                        }
                        else
                        {
                            state.Gold += fallback;
                            lines.Add($"货箱里只有一些通用零件：折算金币 +{fallback}。");
                        }
                    }
                    else lines.Add("没有拾荒扫描仪，你无法看穿货箱里的东西。");
                }
                else if (option == 1)
                {
                    if (rng.Percent(55))
                    {
                        state.Gold += 35;
                        lines.Add("货箱里是一袋旧时代硬币：金币 +35。");
                    }
                    else
                    {
                        int lost = Math.Min(20, state.Gold);
                        state.Gold -= lost;
                        lines.Add($"警报声刺耳地响起，你匆忙撤离时遗落了 {lost} 金币。");
                    }
                }
                else lines.Add("你绕开这支沉默的车队，没有惊动任何东西。");
                break;

            case "wasteland_roulette":
                if (option == 0 || option == 1)
                {
                    int stake = option == 0 ? 25 : 60;
                    int prize = option == 0 ? 50 : 120;
                    if (state.Gold >= stake)
                    {
                        state.Gold -= stake;
                        if (rng.Percent(55))
                        {
                            state.Gold += prize;
                            lines.Add($"轮盘停在了金色的一格！你赢得 {prize} 金币（净赚 {prize - stake}）。");
                        }
                        else lines.Add($"轮盘停在了黑色的一格，{stake} 金币被机器吞了下去。");
                    }
                    else lines.Add($"你连 {stake} 金币的赌注都凑不出来，机器发出了嘲弄的电子音。");
                }
                else
                {
                    RogueContent.AddItem(state, "c_fortune", 1);
                    int lost = Math.Min(5, state.Gold);
                    state.Gold -= lost;
                    lines.Add($"你一脚踹翻了轮盘，捡走了掉出来的幸运徽章 ×1，顺手掉了 {lost} 金币。");
                }
                break;

            case "stray_dog":
                if (option == 0)
                {
                    if (RogueContent.ItemCount(state, "e_radar") == 0)
                    {
                        bool auto = TryAcquireGear(state, RogueContent.Item("e_radar")!);
                        lines.Add("机械犬跟上了你的战车。获得装备「猎犬雷达」" + (auto ? "，已自动装备。" : "，已放入背包。"));
                    }
                    else
                    {
                        state.Gold += 40;
                        lines.Add("机械犬把藏在项圈里的 40 金币交给你，然后转身消失在沙丘后。");
                    }
                }
                else if (option == 1)
                {
                    if (RogueContent.RemoveItem(state, "c_smoke", 1))
                    {
                        RogueContent.AddItem(state, "c_fortune", 1);
                        lines.Add("你在它面前放了一枚烟幕弹，它从铁肚子里吐出一枚幸运徽章作为回礼。");
                    }
                    else lines.Add("你身上没有烟幕弹，机械犬歪了歪头，让开了路。");
                }
                else lines.Add("你从它身边绕了过去，后视镜里那条铁尾巴还在轻轻摇晃。");
                break;

            case "repair_station":
                if (option == 0)
                {
                    state.BonusArmor += 5;
                    RogueContent.AddItem(state, "c_ap", 1);
                    lines.Add("你拿走了货架上最后的零件：装甲 +5，穿甲弹 ×1。");
                }
                else if (option == 1)
                {
                    state.BonusFirepower++;
                    lines.Add("备用发动机的增压线圈还能用：永久火力 +1。");
                }
                else lines.Add("维修站的库存早已被搬空，你只是歇了歇脚。");
                break;

            case "mirage":
                if (option == 0)
                {
                    var gear = RogueContent.PickGearLoot(state, rng, true, out int fallback);
                    if (gear != null)
                    {
                        bool auto = TryAcquireGear(state, gear);
                        lines.Add($"你追进幻影里的废弃仓库，找到一件真实存在的战利品：{gear.Name}" + (auto ? "（已自动装备）。" : "（已放入背包）。"));
                    }
                    else
                    {
                        state.Gold += fallback;
                        lines.Add($"幻影散去，你在原地捡到一袋零件，折算金币 +{fallback}。");
                    }
                }
                else if (option == 1)
                {
                    state.BonusArmor += 6;
                    RogueContent.AddItem(state, "c_smoke", 1);
                    lines.Add("你停下车做了短暂休整：装甲 +6，并从工具箱里翻出烟幕弹 ×1。");
                }
                else lines.Add("你没有追逐那片幻影，只是踩下油门继续向前。");
                break;

            default:
                lines.Add("风沙掩去了来时的路。");
                break;
        }

        state.EventOutcome = lines;
        state.Phase = RoguePhase.EventResult;
        state.RngState = rng.State;
        SetStatus(null);
        Commit();
        Render();
    }

    // ---------------------------------------------------------------- 背包操作

    private static void CommandUseItem(string arg)
    {
        var state = s_run!;
        if (!CanUseInventory(state)) return;
        var def = RogueContent.Item(arg);
        if (def == null || def.Kind != RogueItemKind.Consumable) return;
        if (RogueContent.ItemCount(state, def.Id) <= 0) { SetStatus("背包里已经没有这件道具了。", true); Render(); return; }
        RogueContent.RemoveItem(state, def.Id, 1);
        switch (def.Id)
        {
            case "c_ap":
                state.PendingArmorPiercing++;
                SetStatus($"穿甲弹已装填：下一场战斗开场炮击 +12（当前叠加 ×{state.PendingArmorPiercing}）。");
                break;
            case "c_smoke":
                state.PendingSmoke++;
                SetStatus($"烟幕弹已备好：下一场战斗每个敌群各少 1 名敌人（当前 ×{state.PendingSmoke}）。");
                break;
            case "c_fortune":
                state.PendingFortune++;
                SetStatus($"幸运徽章已激活：下一场战斗胜利金币 +50%（当前叠加 ×{state.PendingFortune}）。");
                break;
            case "c_scanner":
                state.PendingScanner++;
                SetStatus($"拾荒扫描仪已启动：下一场战斗胜利后必定掉落装备（当前 ×{state.PendingScanner}）。");
                break;
        }
        Commit();
        Render();
    }

    private static void CommandEquip(string arg, bool isWeapon)
    {
        var state = s_run!;
        if (!CanUseInventory(state)) return;
        var def = RogueContent.Item(arg);
        if (def == null || RogueContent.ItemCount(state, def.Id) <= 0) return;
        if (isWeapon && def.Kind != RogueItemKind.Weapon) return;
        if (!isWeapon && def.Kind != RogueItemKind.Equipment) return;
        if (isWeapon) state.WeaponId = def.Id;
        else state.EquipmentId = def.Id;
        SetStatus($"已装备 {def.Name}。", false);
        Commit();
        Render();
    }
}
