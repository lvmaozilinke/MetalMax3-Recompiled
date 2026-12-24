using NTRModern;

namespace MetalMax3.Roguelike;

/// <summary>
/// 肉鸽模式的宿主控制层。只操作原版游戏的热点入口、真实主存和原版战斗桥；
/// 不保存自造角色、职业、物品、技能、伤害或掉落，也不把 JSON 当作游戏进度。
/// </summary>
internal static class RoguelikeRuntime
{
    private static bool s_initialized;
    private static bool s_uiBound;
    private static bool s_overlayOpen;
    private static bool s_overlayReopenRequested;
    private static bool s_originalOpen;
    private static bool s_originalAwaitingGame;
    private static string s_originalTab = "char";
    private static RogueOriginalSnapshot? s_originalSnapshot;
    private static string? s_originalStatus;
    private static bool s_originalError;
    private static int s_originalEnemyId = 1;
    private static int s_originalEnemyCount = 1;
    private static string s_dedicatedSavePath = "";
    private static string s_preBattleSavePath = "";
    private static string s_runResumeStatePath = "";
    private static string s_runResumeJsonPath = "";
    private static bool s_autoSaveRequested;
    private static bool s_defeatReloadRequested;
    private static RogueEventNode? s_lastFailedNode;
    private static int s_focusedIndex;
    private static bool s_lastBattleLost;
    private static bool s_launchDedicatedSave;
    private static bool s_inBattle;
    private static bool s_autoBootActive;
    private static int s_autoBootFrames;
    private static bool s_autoBootReady;
    private static bool s_openOnBootReady;
    private static int s_nativeMenuPulseFrames;
    private static bool s_awaitingNativeMenuReturn;
    private static RogueRunPhase s_phase = RogueRunPhase.AwaitingBoot;
    private static bool s_starterApplied;
    private static string s_selectedStarterId = "";
    private static int s_headlessTestMonsterId;
    private static bool s_headlessTestTriggered;
    private static bool s_headlessBattleLogged;
    private static readonly RoguelikeRunState s_runState = new();

    internal static bool IsInitialized => s_initialized;
    internal static bool IsOverlayOpen => s_overlayOpen;
    internal static RogueRunPhase CurrentPhase => s_phase;
    internal static RoguelikeRunState RunState => s_runState;
    internal static bool StarterApplied => s_starterApplied;
    internal static string SelectedStarterId => s_selectedStarterId;
    internal static string DedicatedSavePath => s_dedicatedSavePath;
    internal static string PreBattleSavePath => s_preBattleSavePath;
    internal static string RunResumeStatePath => s_runResumeStatePath;
    internal static string RunResumeJsonPath => s_runResumeJsonPath;
    internal static bool HasPreBattleSave => !string.IsNullOrWhiteSpace(s_preBattleSavePath) && File.Exists(s_preBattleSavePath);
    internal static bool HasRunResumeSave =>
        !string.IsNullOrWhiteSpace(s_runResumeStatePath) && File.Exists(s_runResumeStatePath) &&
        !string.IsNullOrWhiteSpace(s_runResumeJsonPath) && File.Exists(s_runResumeJsonPath);
    internal static bool LastBattleLost => s_lastBattleLost;
    internal static RogueEventNode? LastFailedNode => s_lastFailedNode;
    internal static bool IsDedicatedSaveSession => s_launchDedicatedSave;
    internal static bool IsAutoBootActive => Volatile.Read(ref s_autoBootActive);
    internal static string? DedicatedSavePathForStartup =>
        s_launchDedicatedSave && !string.IsNullOrWhiteSpace(s_dedicatedSavePath) ? s_dedicatedSavePath : null;

    internal static bool ConsumeAutoSaveRequest()
    {
        bool v = s_autoSaveRequested;
        s_autoSaveRequested = false;
        return v;
    }

    internal static bool ConsumeDefeatReloadRequest()
    {
        bool v = s_defeatReloadRequested;
        s_defeatReloadRequested = false;
        return v;
    }

    internal static List<string> GetVisiblePrimaryCommands()
    {
        var cmds = new List<string>();
        if (s_phase == RogueRunPhase.ResumePrompt)
        {
            cmds.Add("orig_resume_run");
            cmds.Add("orig_new_run");
            return cmds;
        }
        if (s_originalTab == "shop" || s_phase == RogueRunPhase.TownShop)
        {
            foreach (var o in s_runState.ShopOffers)
                if (!o.Sold) cmds.Add($"orig_buy:{o.Id}");
            cmds.Add("orig_reroll_shop");
            if (s_phase == RogueRunPhase.TownShop) cmds.Add("orig_leave_town");
            else cmds.Add("orig_tab:run");
            return cmds;
        }
        if (!s_starterApplied)
        {
            if (s_runState.CurrentStarterChoices.Count == 0) s_runState.RollStarterChoices();
            foreach (var k in s_runState.CurrentStarterChoices)
                cmds.Add($"orig_apply_starter:{k.Id}");
            cmds.Add("orig_reroll_starters");
            return cmds;
        }
        if (s_runState.PendingRewards.Count > 0 || s_phase == RogueRunPhase.RewardSelect)
        {
            foreach (var r in s_runState.PendingRewards)
                cmds.Add($"orig_reward:{r.Id}");
            return cmds;
        }
        if (s_runState.Victory || s_phase == RogueRunPhase.Victory)
        {
            cmds.Add("orig_continue_endless");
            cmds.Add("orig_new_run");
            return cmds;
        }
        if (s_lastBattleLost && s_lastFailedNode != null)
            cmds.Add("orig_retry_failed_battle");
        foreach (var n in s_runState.CurrentNodes)
            cmds.Add($"orig_event:{n.Id}");
        return cmds;
    }

    internal static string? FocusedCommand
    {
        get
        {
            var cmds = GetVisiblePrimaryCommands();
            if (cmds.Count == 0) return null;
            int idx = Math.Clamp(s_focusedIndex, 0, cmds.Count - 1);
            return cmds[idx];
        }
    }

    internal static void NavigateUi(int delta)
    {
        var cmds = GetVisiblePrimaryCommands();
        if (cmds.Count == 0) return;
        s_focusedIndex = ((s_focusedIndex + delta) % cmds.Count + cmds.Count) % cmds.Count;
        Render();
    }

    internal static string? GetFocusedCommand() => FocusedCommand;

    internal static void OnDefeatAutoReloaded()
    {
        s_launchDedicatedSave = true;
        s_autoBootActive = false;
        s_autoBootReady = true;
        s_lastBattleLost = true;
        s_focusedIndex = 0;
        s_phase = s_starterApplied ? RogueRunPhase.Hub : RogueRunPhase.StarterSelect;
        s_originalTab = "run";
        s_originalOpen = true;
        s_originalAwaitingGame = false;
        s_originalError = true;
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        string title = s_lastFailedNode?.Title ?? "上一场战斗";
        s_originalStatus = $"战斗失利：已自动读回整备存档，可重新整备后再战「{title}」";
        ReopenOverlay();
    }

    internal static bool TryReadResumeSummary(out RogueRunSaveSnapshot? saved)
    {
        saved = null;
        if (!HasRunResumeSave) return false;
        try
        {
            string json = File.ReadAllText(s_runResumeJsonPath);
            saved = System.Text.Json.JsonSerializer.Deserialize<RogueRunSaveSnapshot>(json);
            return saved != null;
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "读取远征进度摘要失败：" + ex.Message);
            return false;
        }
    }

    internal static void EnterResumePrompt()
    {
        EnsureInitialized();
        s_launchDedicatedSave = true;
        s_autoBootActive = false;
        s_phase = RogueRunPhase.ResumePrompt;
        s_originalTab = "run";
        s_originalOpen = true;
        s_originalError = false;
        s_originalStatus = null;
        ShowOverlay();
    }

    internal static bool WriteRunResumeJson()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(s_runResumeJsonPath)) EnsureInitialized();
            string? dir = Path.GetDirectoryName(s_runResumeJsonPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            var dto = s_runState.ExportSaveSnapshot(s_originalSnapshot, s_phase, s_starterApplied, s_selectedStarterId);
            string json = System.Text.Json.JsonSerializer.Serialize(dto, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(s_runResumeJsonPath, json);
            return true;
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "写入远征进度 JSON 失败：" + ex.Message);
            return false;
        }
    }

    internal static void ClearRunResumeSave()
    {
        try { if (!string.IsNullOrWhiteSpace(s_runResumeStatePath) && File.Exists(s_runResumeStatePath)) File.Delete(s_runResumeStatePath); } catch { }
        try { if (!string.IsNullOrWhiteSpace(s_runResumeJsonPath) && File.Exists(s_runResumeJsonPath)) File.Delete(s_runResumeJsonPath); } catch { }
        try { if (!string.IsNullOrWhiteSpace(s_preBattleSavePath) && File.Exists(s_preBattleSavePath)) File.Delete(s_preBattleSavePath); } catch { }
    }

    internal static void OnRunResumed()
    {
        s_launchDedicatedSave = true;
        s_autoBootActive = false;
        s_autoBootReady = true;
        s_lastBattleLost = false;
        s_originalTab = "run";
        s_originalOpen = true;
        s_originalAwaitingGame = false;
        s_originalError = false;
        if (TryReadResumeSummary(out var saved) && saved != null)
        {
            s_runState.ImportSaveSnapshot(saved);
            s_starterApplied = saved.StarterApplied;
            s_selectedStarterId = saved.SelectedStarterId;
            if (!Enum.TryParse<RogueRunPhase>(saved.Phase, out var parsed) || parsed is RogueRunPhase.AwaitingBoot or RogueRunPhase.ResumePrompt or RogueRunPhase.InBattle)
                parsed = s_starterApplied ? RogueRunPhase.Hub : RogueRunPhase.StarterSelect;
            s_phase = parsed;
            s_originalStatus = $"已继续上次远征：{saved.Summary}";
        }
        else
        {
            s_phase = RogueRunPhase.Hub;
            s_originalStatus = "已继续上次远征进度。";
        }
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        ReopenOverlay();
    }

    internal static void NotifyManualSaveComplete(bool success, string note)
    {
        s_originalError = !success;
        s_originalStatus = note;
        Render();
    }

    internal static void ShowBootCover()
    {
        if (!s_autoBootActive) return;
        s_originalTab = "run";
        s_originalOpen = true;
        s_originalAwaitingGame = true;
        s_originalStatus = "正在自动载入肉鸽专属存档、初始化 15 级主角与职业技能，请稍候…";
        s_originalError = false;
        ShowOverlay();
    }

    /// <summary>
    /// 从启动器选择肉鸽时、启动模拟器之前调用。此后原版自己的电池存档读写
    /// 定向到 saves/roguelike/mm3.sav；没有自造开局 JSON，也不会覆盖普通模式存档。
    /// </summary>
    internal static bool TryLoadSeedSaveBytes(out byte[] bytes)
    {
        bytes = [];
        try
        {
            if (string.IsNullOrWhiteSpace(s_dedicatedSavePath)) EnsureInitialized();
            string saveDirectory = Path.GetDirectoryName(s_dedicatedSavePath)!;
            string seedPath = Path.Combine(saveDirectory, "seed.sav");
            if (File.Exists(seedPath))
            {
                byte[] fromDisk = File.ReadAllBytes(seedPath);
                if (fromDisk.Length > 0)
                {
                    bytes = fromDisk;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "读取磁盘种子存档失败，改用内嵌种子：" + ex.Message);
        }
        try
        {
            using Stream? resource = typeof(RoguelikeRuntime).Assembly.GetManifestResourceStream("roguelike_seed.bin");
            if (resource is null)
            {
                GameLogger.Warn("ROGUELIKE", "未找到内嵌种子资源 roguelike_seed.bin");
                return false;
            }
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            bytes = buffer.ToArray();
            return bytes.Length > 0;
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "读取内嵌种子存档失败：" + ex.Message);
            bytes = [];
            return false;
        }
    }

    internal static void PrepareDedicatedSave(bool resetToSeed = false)
    {
        EnsureInitialized();
        s_launchDedicatedSave = true;
        s_phase = RogueRunPhase.AwaitingBoot;
        s_starterApplied = false;
        s_selectedStarterId = "";
        s_headlessTestTriggered = false;
        s_headlessBattleLogged = false;
        s_runState.Reset();
        string? saveDirectory = Path.GetDirectoryName(s_dedicatedSavePath);
        if (!string.IsNullOrEmpty(saveDirectory)) Directory.CreateDirectory(saveDirectory);
        bool needsSeed = resetToSeed || !File.Exists(s_dedicatedSavePath) ||
                         new FileInfo(s_dedicatedSavePath).Length == 0;
        if (needsSeed)
        {
            if (TryLoadSeedSaveBytes(out byte[] seedBytes) && seedBytes.Length > 0)
            {
                File.WriteAllBytes(s_dedicatedSavePath, seedBytes);
                GameLogger.Info("ROGUELIKE",
                    (resetToSeed ? "已将种子存档重置写入独立电池存档: " : "已从种子存档初始化独立电池存档: ") +
                    s_dedicatedSavePath);
            }
            else
            {
                GameLogger.Warn("ROGUELIKE", "未找到可用的肉鸽种子存档，独立电池存档尚未初始化: " + s_dedicatedSavePath);
            }
        }
        else
        {
            GameLogger.Info("ROGUELIKE", "沿用已有独立电池存档: " + s_dedicatedSavePath);
        }
        s_autoBootActive = true;
        s_autoBootFrames = 0;
        s_autoBootReady = false;
        s_openOnBootReady = true;
        s_nativeMenuPulseFrames = 0;
        s_awaitingNativeMenuReturn = false;
        GameLogger.Info("ROGUELIKE", "独立电池存档已启用: " + s_dedicatedSavePath);
    }

    private static void EnsureInitialized()
    {
        if (!string.IsNullOrWhiteSpace(s_dedicatedSavePath)) return;
        // Program 在 Initialize 后会调用 PrepareDedicatedSave；此兜底只供单元测试和
        // 未接数据目录的宿主调用，不读取或写入任何自造角色/进度文件。
        string dir = Path.Combine(AppContext.BaseDirectory, "data", "saves", "roguelike");
        s_dedicatedSavePath = Path.GetFullPath(Path.Combine(dir, "mm3.sav"));
        s_preBattleSavePath = Path.GetFullPath(Path.Combine(dir, "prebattle.mm3state"));
        s_runResumeStatePath = Path.GetFullPath(Path.Combine(dir, "run_resume.mm3state"));
        s_runResumeJsonPath = Path.GetFullPath(Path.Combine(dir, "run_resume.json"));
    }

    internal static void Initialize(string dataFolder)
    {
        if (s_initialized) return;
        s_dedicatedSavePath = Path.GetFullPath(Path.Combine(dataFolder, "saves", "roguelike", "mm3.sav"));
        s_preBattleSavePath = Path.GetFullPath(Path.Combine(dataFolder, "saves", "roguelike", "prebattle.mm3state"));
        s_runResumeStatePath = Path.GetFullPath(Path.Combine(dataFolder, "saves", "roguelike", "run_resume.mm3state"));
        s_runResumeJsonPath = Path.GetFullPath(Path.Combine(dataFolder, "saves", "roguelike", "run_resume.json"));
        s_initialized = true;
        GameLogger.Info("ROGUELIKE", $"原版数据整备台就绪：独立电池存档={s_dedicatedSavePath}");
    }

    internal static void BindUi()
    {
        s_uiBound = true;
        Render();
    }

    private static void Render()
    {
        if (!s_uiBound) return;
        try
        {
            string markup = RoguelikeHtml.Build(
                s_originalSnapshot, s_originalTab, s_originalStatus, s_originalError,
                s_originalEnemyId, s_originalEnemyCount);
            UiBridge.mm3_ui_set_roguelike_markup(markup);
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "生成原版整备台标记失败：" + ex.Message, ex);
        }
    }

    internal static void NotifyOverlayClosedExternally() => s_overlayOpen = false;
    internal static void NotifyOverlayOpenedExternally() => s_overlayOpen = true;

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
            GameLogger.Error("ROGUELIKE", "打开原版整备台失败：" + ex.Message, ex);
            return false;
        }
    }

    private static void HideOverlay()
    {
        try { UiBridge.mm3_ui_set_roguelike_visible(false); }
        catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "隐藏原版整备台失败：" + ex.Message); }
        s_overlayOpen = false;
    }

    private static void OpenOriginalWorkbench()
    {
        s_originalOpen = true;
        s_originalStatus = null;
        s_originalError = false;
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        s_originalAwaitingGame = !s_originalSnapshot.Connected;
        if (!s_originalSnapshot.Connected) s_originalStatus = s_originalSnapshot.Status;
        ShowOverlay();
    }

    internal static RogueCommandOutcome HandleCommand(string command, bool gameRunning, bool inBattle)
    {
        if (!s_initialized || string.IsNullOrWhiteSpace(command)) return RogueCommandOutcome.None;
        s_inBattle = inBattle;
        command = command.Trim();
        if (command == "open" || command == "orig_open")
        {
            if (s_autoBootActive)
            {
                s_openOnBootReady = true;
                return RogueCommandOutcome.None;
            }
            OpenOriginalWorkbench();
            return RogueCommandOutcome.None;
        }
        if (command == "close" || command == "orig_close")
        {
            s_originalOpen = false;
            s_originalAwaitingGame = false;
            s_originalStatus = null;
            HideOverlay();
            return RogueCommandOutcome.None;
        }
        if (!command.StartsWith("orig_", StringComparison.Ordinal) &&
            !command.StartsWith("field:orig.", StringComparison.Ordinal))
        {
            GameLogger.Warn("ROGUELIKE", $"忽略非原版数据命令：{command}");
            return RogueCommandOutcome.None;
        }
        return HandleOriginalCommand(command, gameRunning, inBattle);
    }

    private static RogueCommandOutcome HandleOriginalCommand(string command, bool gameRunning, bool inBattle)
    {
        var (name, arg) = Split(command);
        if (name == "field")
        {
            int bar = arg.LastIndexOf('|');
            if (bar > 0) ApplyOriginalField(arg[..bar], arg[(bar + 1)..].Trim());
            return RogueCommandOutcome.None;
        }
        switch (name)
        {
            case "orig_refresh":
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_originalStatus = s_originalSnapshot.Status;
                s_originalError = !s_originalSnapshot.Connected;
                if (!s_originalSnapshot.Connected) s_originalAwaitingGame = true;
                Render();
                return RogueCommandOutcome.None;
            case "orig_tab":
                if (arg is "run" or "shop" or "char" or "pair" or "bag" or "vehicle" or "enemy")
                {
                    s_originalTab = arg;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (arg == "shop" && s_runState.ShopOffers.Count == 0)
                        s_runState.GenerateShopOffers(s_originalSnapshot);
                    if (!s_originalSnapshot.Connected) s_originalError = true;
                }
                Render();
                return RogueCommandOutcome.None;
            case "orig_buy":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "主存尚未就绪，无法购买。";
                }
                else
                {
                    s_originalError = !s_runState.TryBuyShopOffer(ram, arg.Trim(), out s_originalStatus);
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (!s_originalError) s_autoSaveRequested = true;
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_fight":
                return CommandOriginalFight(gameRunning, inBattle);
            case "orig_native_menu":
                return CommandOriginalNativeMenu(gameRunning, inBattle);
            case "orig_apply_starter":
                s_originalError = !ApplyStarterKit(arg.Trim(), out s_originalStatus);
                Render();
                return RogueCommandOutcome.None;
            case "orig_event":
                return CommandOriginalEvent(arg.Trim(), gameRunning, inBattle);
            case "orig_reward":
                if (!s_runState.ApplyReward(arg.Trim(), out s_originalStatus))
                {
                    s_originalError = true;
                }
                else
                {
                    s_originalError = false;
                    s_focusedIndex = 0;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (s_runState.Victory)
                    {
                        s_phase = RogueRunPhase.Victory;
                    }
                    else
                    {
                        bool nextIsBoss = s_runState.Stage == 3 || s_runState.Stage == 6 ||
                            (s_runState.Stage > RoguelikeRunState.MaxStages && s_runState.Stage % 2 == 0);
                        bool openTown = nextIsBoss || (s_runState.ClearedBattles > 0 && s_runState.ClearedBattles % 2 == 0);
                        if (openTown)
                        {
                            // 仅在每 2 场战斗后或赏金首战前开放限时「荒野驿站」
                            s_runState.GenerateShopOffers(s_originalSnapshot);
                            s_phase = RogueRunPhase.TownShop;
                            s_originalStatus = nextIsBoss
                                ? "赏金首战前 · 已抵达限时「荒野驿站」，整备完毕后再迎战！"
                                : "已抵达限时「荒野驿站」，可采购补给后继续前进。";
                        }
                        else
                        {
                            s_runState.GenerateNodesForStage(s_originalSnapshot);
                            s_phase = RogueRunPhase.Hub;
                        }
                        s_originalTab = "run";
                    }
                    s_originalOpen = true;
                    s_autoSaveRequested = true;
                }
                if (!s_overlayOpen) ShowOverlay();
                else Render();
                return RogueCommandOutcome.None;
            case "orig_leave_town":
            {
                try
                {
                    byte[]? liveRam = NTRModern.WanHooks.MainRam;
                    if (liveRam != null && liveRam.Length >= 0x400000)
                    {
                        var overloaded = RoguelikeOriginalNative.FindOverloadedDrivenVehicles(liveRam);
                        if (overloaded.Count > 0)
                        {
                            string names = string.Join("、", overloaded.Select(o => $"{o.Name}(缺{o.Deficit}载重)"));
                            s_originalError = true;
                            s_originalStatus = $"有未牵引战车超载无法出发：{names}！请点「原版菜单」卸下过重装备、改放牵引位或升级引擎。";
                            Render();
                            return RogueCommandOutcome.None;
                        }
                    }
                }
                catch { }
                s_focusedIndex = 0;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_runState.GenerateNodesForStage(s_originalSnapshot);
                s_phase = RogueRunPhase.Hub;
                s_originalTab = "run";
                s_originalOpen = true;
                s_originalError = false;
                s_originalStatus = $"抵达第 {s_runState.Stage} 战区 · 词缀：{s_runState.CurrentMutator.Title}";
                s_autoSaveRequested = true;
                if (!s_overlayOpen) ShowOverlay();
                else Render();
                return RogueCommandOutcome.None;
            }
            case "orig_reroll_shop":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "主存尚未就绪，无法刷新货架。";
                }
                else
                {
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    s_originalError = !s_runState.TryRerollShop(ram, s_originalSnapshot, out s_originalStatus);
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_reroll_starters":
                s_runState.RollStarterChoices();
                s_focusedIndex = 0;
                s_originalError = false;
                s_originalStatus = "已随机重抽 3 套起步方案（共 32 种）。";
                Render();
                return RogueCommandOutcome.None;
            case "orig_retry_failed_battle":
                if (s_lastFailedNode != null)
                {
                    string retryId = s_lastFailedNode.Id;
                    s_lastFailedNode = null;
                    s_lastBattleLost = false;
                    return CommandOriginalEvent(retryId, gameRunning, inBattle);
                }
                Render();
                return RogueCommandOutcome.None;
            case "orig_continue_endless":
                s_runState.ContinueEndless();
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_runState.GenerateNodesForStage(s_originalSnapshot);
                s_phase = RogueRunPhase.Hub;
                s_originalTab = "run";
                s_originalError = false;
                s_originalStatus = $"进入无尽挑战 Stage {s_runState.Stage}。";
                Render();
                return RogueCommandOutcome.None;
            case "orig_quick_fight":
            {
                string[] pair = arg.Split(':');
                if (pair.Length != 2 || !int.TryParse(pair[0], out int monsterId) || !int.TryParse(pair[1], out int count))
                {
                    s_originalError = true;
                    s_originalStatus = "快捷遭遇参数无效，应为 orig_quick_fight:怪物ID:数量。";
                    Render();
                    return RogueCommandOutcome.None;
                }
                s_originalEnemyId = monsterId;
                s_originalEnemyCount = count;
                return CommandOriginalFight(gameRunning, inBattle);
            }
            case "orig_reset_seed":
                return CommandResetSeed();
            case "orig_save_run":
                return RogueCommandOutcome.SaveRunProgress;
            case "orig_resume_run":
                if (!HasRunResumeSave)
                {
                    s_originalError = true;
                    s_originalStatus = "未找到上次远征存档。";
                    Render();
                    return RogueCommandOutcome.None;
                }
                return RogueCommandOutcome.ResumeSavedRun;
            case "orig_new_run":
                ClearRunResumeSave();
                PrepareDedicatedSave(resetToSeed: true);
                return RogueCommandOutcome.StartFreshRun;
            case "orig_load_prebattle":
                if (!HasPreBattleSave)
                {
                    s_originalError = true;
                    s_originalStatus = "暂无战前即时存档可读取。";
                    Render();
                    return RogueCommandOutcome.None;
                }
                RoguelikeBattleBridge.ResetActive();
                HideOverlay();
                return RogueCommandOutcome.LoadPreBattleSave;
            case "orig_clear_vehicle":
            {
                string[] pair = arg.Split(':');
                bool ok = false;
                if (pair.Length == 2 && int.TryParse(pair[0], out int record) && int.TryParse(pair[1], out int slot))
                    ok = RoguelikeOriginalNative.TryWriteVehicleCargo(record, slot, 0, out s_originalStatus);
                else { s_originalStatus = "战车货架记录或槽位编号无效。"; s_originalError = true; }
                s_originalError = !ok;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                Render();
                return RogueCommandOutcome.None;
            }
            default:
                return RogueCommandOutcome.None;
        }
    }

    internal static void ConfigureHeadlessBattleTest(int monsterId)
    {
        s_headlessTestMonsterId = monsterId;
        s_headlessTestTriggered = false;
        s_headlessBattleLogged = false;
    }

    internal static void OnPreBattleSaveRestored()
    {
        s_lastBattleLost = false;
        s_phase = s_starterApplied ? RogueRunPhase.Hub : RogueRunPhase.StarterSelect;
        s_originalTab = "run";
        s_originalOpen = true;
        s_originalError = false;
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        s_originalStatus = "已读取战前存档，可重新整备或再战！";
        ReopenOverlay();
    }

    internal static bool ApplyStarterKit(string kitId, out string status)
    {
        if (s_starterApplied)
        {
            status = $"开局套组已领取（{s_selectedStarterId}），不能重复应用。";
            GameLogger.Warn("ROGUELIKE", status);
            return false;
        }
        RogueStarterKit? kit = RogueStarterKits.Find(kitId);
        if (kit == null)
        {
            status = $"未知的开局套组：{kitId}";
            GameLogger.Warn("ROGUELIKE", status);
            return false;
        }

        if (!RoguelikeOriginalNative.TryHealPartySlot0(out string healNote))
        {
            status = $"应用开局套组「{kit.Title}」失败：{healNote}";
            GameLogger.Warn("ROGUELIKE", status);
            return false;
        }
        try
        {
            byte[]? liveRam = NTRModern.WanHooks.MainRam;
            if (liveRam != null && liveRam.Length >= 0x400000)
                RoguelikeOriginalNative.InitializeRunStartInRam(liveRam, 15);
        }
        catch { }
        var notes = new List<string> { healNote };
        if (!RoguelikeOriginalNative.TryAddGold(kit.BonusGold, out string goldNote))
        {
            status = $"应用开局套组「{kit.Title}」失败：{goldNote}";
            GameLogger.Warn("ROGUELIKE", status);
            return false;
        }
        notes.Add(goldNote);
        foreach ((int itemId, int qty) in kit.Items)
        {
            if (!RoguelikeOriginalNative.TryGrantItem(itemId, qty, out string itemNote))
            {
                status = $"应用开局套组「{kit.Title}」失败：{itemNote}";
                GameLogger.Warn("ROGUELIKE", status);
                return false;
            }
            notes.Add(itemNote);
        }
        try
        {
            byte[]? liveRam = NTRModern.WanHooks.MainRam;
            if (liveRam != null && liveRam.Length >= 0x400000 &&
                RoguelikeOriginalNative.TryApplyStarterTradeoffs(liveRam, kit, out string tradeNote) &&
                !string.IsNullOrWhiteSpace(tradeNote))
            {
                notes.Add(tradeNote);
            }
        }
        catch { }

        s_starterApplied = true;
        s_selectedStarterId = kit.Id;
        s_phase = RogueRunPhase.Hub;
        s_focusedIndex = 0;
        s_runState.Reset();
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        s_runState.GenerateNodesForStage(s_originalSnapshot);
        s_autoSaveRequested = true;
        string starterLog =
            $"[ROGUELIKE_STARTER] applied=1 kit={kit.Id} gold={s_originalSnapshot.Gold} bags={s_originalSnapshot.Bags.Sum(b => b.Used)}";
        GameLogger.Info("ROGUELIKE", starterLog);
        Console.Error.WriteLine(starterLog);
        status = $"已应用开局套组「{kit.Title}」：" + string.Join(" ", notes);
        return true;
    }

    private static RogueCommandOutcome CommandOriginalEvent(string nodeId, bool gameRunning, bool inBattle)
    {
        var node = s_runState.CurrentNodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (node == null)
        {
            s_originalError = true;
            s_originalStatus = $"未找到事件节点：{nodeId}";
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.Kind is RogueEventKind.RecruitAlly or RogueEventKind.SupplyCache or RogueEventKind.AcquireVehicle)
        {
            if (!s_runState.ApplyNonBattleNode(nodeId, out s_originalStatus))
            {
                s_originalError = true;
            }
            else
            {
                s_originalError = false;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                // 不重新随机生成剩余事件卡，保留另外两张战斗卡不变。
                s_phase = RogueRunPhase.Hub;
                s_autoSaveRequested = true;
            }
            Render();
            return RogueCommandOutcome.None;
        }
        if (!gameRunning || inBattle)
        {
            s_originalError = true;
            s_originalStatus = !gameRunning ? "原版游戏尚未运行，无法进入遭遇战。" : "原版正在战斗中，请先结束当前战斗。";
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.EnemyGroups == null || node.EnemyGroups.Length == 0)
        {
            s_originalError = true;
            s_originalStatus = $"事件节点「{node.Title}」没有有效的原版敌群配置。";
            Render();
            return RogueCommandOutcome.None;
        }
        try
        {
            byte[]? liveRam = NTRModern.WanHooks.MainRam;
            if (liveRam != null && liveRam.Length >= 0x400000)
            {
                var overloaded = RoguelikeOriginalNative.FindOverloadedDrivenVehicles(liveRam);
                if (overloaded.Count > 0)
                {
                    string names = string.Join("、", overloaded.Select(o => $"{o.Name}(缺{o.Deficit}载重)"));
                    s_originalError = true;
                    s_originalStatus = $"有未牵引战车超载无法出发：{names}！请点「原版菜单」卸下过重装备、改放牵引位或升级引擎。";
                    Render();
                    return RogueCommandOutcome.None;
                }
            }
        }
        catch { }
        var plan = new RogueBattlePlan
        {
            Title = node.Title,
            Groups = node.EnemyGroups,
            BackgroundId = node.BackgroundId,
            BgmId = node.BgmId,
            TargetEnemyHp = node.TargetEnemyHp,
            EnemyDamageScale = node.EnemyDamageScale,
            PlayerDamageBoost = node.PlayerDamageBoost,
            TargetEnemyAtk = node.TargetEnemyAtk,
            TargetEnemyDef = node.TargetEnemyDef,
            PreventEnemyFlee = node.Kind == RogueEventKind.BountyBoss,
        };
        if (!RoguelikeBattleBridge.TryStartBattle(plan))
        {
            s_originalError = true;
            s_originalStatus = "遇敌队列正忙，或原版战斗场景尚未安装。";
            Render();
            return RogueCommandOutcome.None;
        }
        s_lastBattleLost = false;
        s_runState.SetActiveBattleNode(node);
        s_originalError = false;
        s_originalStatus = $"已出击：{node.Title}";
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        HideOverlay();
        try { UiBridge.mm3_ui_show_toast("info", "肉鸽事件", node.Title, 6000); }
        catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "肉鸽事件提示失败：" + ex.Message); }
        GameLogger.Info("ROGUELIKE", $"肉鸽事件开战登记：id={node.Id}, title={node.Title}, bg={node.BackgroundId}, bgm={node.BgmId}");
        return RogueCommandOutcome.EngageBattle;
    }

    private static RogueCommandOutcome CommandOriginalNativeMenu(bool gameRunning, bool inBattle)
    {
        if (!gameRunning || inBattle || !s_autoBootReady)
        {
            s_originalError = true;
            s_originalStatus = !gameRunning
                ? "原版游戏尚未运行，无法呼出原版整备菜单。"
                : inBattle
                    ? "原版正在战斗中，无法呼出原版整备菜单。"
                    : "原版大世界尚未就绪，无法呼出原版整备菜单。";
            Render();
            return RogueCommandOutcome.None;
        }
        s_originalError = false;
        HideOverlay();
        s_nativeMenuPulseFrames = 6;
        s_awaitingNativeMenuReturn = true;
        GameLogger.Info("ROGUELIKE", "已请求呼出原版整备菜单：pulse=6, awaitingReturn=1");
        return RogueCommandOutcome.None;
    }

    private static RogueCommandOutcome CommandResetSeed()
    {
        s_originalError = false;
        try
        {
            if (TryLoadSeedSaveBytes(out byte[] seedBytes) && seedBytes.Length > 0)
            {
                string? saveDirectory = Path.GetDirectoryName(s_dedicatedSavePath);
                if (!string.IsNullOrEmpty(saveDirectory)) Directory.CreateDirectory(saveDirectory);
                File.WriteAllBytes(s_dedicatedSavePath, seedBytes);
                s_originalStatus = $"已重置磁盘种子档：{s_dedicatedSavePath}（普通模式存档未改动）。";
                GameLogger.Info("ROGUELIKE", s_originalStatus);
            }
            else
            {
                s_originalError = true;
                s_originalStatus = "未找到可用的种子存档，磁盘种子档未改动。";
                GameLogger.Warn("ROGUELIKE", s_originalStatus);
            }
        }
        catch (Exception ex)
        {
            s_originalError = true;
            s_originalStatus = "重置磁盘种子档失败：" + ex.Message;
            GameLogger.Warn("ROGUELIKE", s_originalStatus);
        }
        Render();
        return RogueCommandOutcome.None;
    }

    /// <summary>
    /// 把指定原版怪物交给原版遇敌队列。伤害、经验、金钱、掉落、装备损耗和
    /// 队伍状态全部由原版战斗结算；这里不创建自造结算结果。
    /// </summary>
    private static RogueCommandOutcome CommandOriginalFight(bool gameRunning, bool inBattle)
    {
        s_originalError = false;
        if (!gameRunning || inBattle)
        {
            s_originalStatus = !gameRunning ? "原版游戏尚未运行，无法约战。" : "原版正在战斗中，请结束当前战斗后再试。";
            s_originalError = true;
            Render();
            return RogueCommandOutcome.None;
        }
        var mon = RoguelikeOriginalData.Monster(s_originalEnemyId);
        if (mon == null || mon.Lvl <= 0 || mon.Hp <= 0 || mon.Id is < 1 or > RoguelikeOriginalData.MaxNativeBattleMonsterId)
        {
            s_originalStatus = "请选择原版 ENE_MONSTER 中有效且已初始化的怪物。";
            s_originalError = true;
            Render();
            return RogueCommandOutcome.None;
        }
        int count = Math.Clamp(s_originalEnemyCount, 1, 6);
        var plan = new RogueBattlePlan
        {
            Title = $"原版约战 · {mon.DisplayName} ×{count}",
            Groups = [[mon.Id, count]],
        };
        if (!RoguelikeBattleBridge.TryStartBattle(plan))
        {
            s_originalStatus = "遇敌队列正忙，或原版战斗场景尚未安装。";
            s_originalError = true;
            Render();
            return RogueCommandOutcome.None;
        }
        s_originalStatus = $"已指定原版敌人 #{mon.Id}「{mon.DisplayName}」×{count}。回到野外移动，下一场随机遇敌将替换为该敌群；战斗使用原版队伍、装备、伤害与奖励。";
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        HideOverlay();
        try { UiBridge.mm3_ui_show_toast("info", "原版约战", $"指定敌群：{mon.DisplayName} ×{count}", 6000); }
        catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "原版约战提示失败：" + ex.Message); }
        GameLogger.Info("ROGUELIKE", $"原版约战：monster={mon.Id}, name={mon.DisplayName}, count={count}, custom_bonuses=none");
        return RogueCommandOutcome.EngageBattle;
    }

    private static void ApplyOriginalField(string path, string raw)
    {
        s_originalError = false;
        if (!int.TryParse(raw, out int value))
        {
            s_originalError = true;
            s_originalStatus = "请输入十进制整数。";
            Render();
            return;
        }
        if (path == "orig.enemy.id")
        {
            int id = Math.Clamp(value, 0, 1606);
            var target = RoguelikeOriginalData.Monster(id);
            if (target == null || target.Lvl <= 0 || target.Hp <= 0 || target.Id is < 1 or > RoguelikeOriginalData.MaxNativeBattleMonsterId)
            {
                s_originalError = true;
                s_originalStatus = $"#{id} 不是可约战的有效怪物。";
            }
            else
            {
                s_originalEnemyId = id;
                s_originalStatus = $"已选择原版怪物 #{target.Id}「{target.DisplayName}」（Lv.{target.Lvl}，HP {target.Hp}）。尚未出击。";
            }
            Render();
            return;
        }
        if (path == "orig.enemy.count")
        {
            if (value is < 1 or > 6)
            {
                s_originalError = true;
                s_originalStatus = "同种敌人数量须为 1..6（原版单场最多 6 个可见敌人槽）。";
            }
            else
            {
                s_originalEnemyCount = value;
                s_originalStatus = $"已选择同种敌人 {value} 只（原版战斗槽上限 6）。尚未出击。";
            }
            Render();
            return;
        }
        string[] parts = path.Split('.');
        bool ok = false;
        string note = "";
        if (path == "orig.gold")
            ok = RoguelikeOriginalNative.TryWriteGold(value, out note);
        else if (parts.Length == 4 && parts[0] == "orig" && parts[1] == "human")
        {
            if (int.TryParse(parts[2], out int record))
                ok = RoguelikeOriginalNative.TryWriteHuman(record, parts[3], value, out note);
            if (!ok && note.Length == 0) note = "角色记录或字段无效。";
        }
        else if (parts.Length == 3 && parts[0] == "orig" && parts[1] == "party")
        {
            if (!int.TryParse(parts[2], out int slot) || value is < 0 or > 10)
            {
                ok = false; note = "队伍位置 0..3，角色编号 0（空）或 1..10。";
            }
            else ok = RoguelikeOriginalNative.TryWriteParty(slot, value - 1, out note);
        }
        else if (parts.Length == 6 && parts[0] == "orig" && parts[1] == "bag" && (parts[5] == "id" || parts[5] == "qty"))
        {
            ok = int.TryParse(parts[3], out int index);
            var bag = s_originalSnapshot?.Bags.FirstOrDefault(b => b.Key == parts[2]);
            if (!ok || bag == null || index < 0 || index >= bag.Capacity)
            { ok = false; note = "背包或槽位无效。"; }
            else
            {
                var existing = bag.Slots.FirstOrDefault(s => s.Index == index);
                int id = existing?.Id ?? 0, qty = existing?.Qty ?? 0;
                if (parts[5] == "id")
                {
                    id = value;
                    if (id == 0) qty = 0;
                    else if (qty == 0) qty = 1;
                }
                else
                {
                    qty = value;
                    if (qty == 0) id = 0;
                    else if (id == 0) { ok = false; note = "空槽请先填写原版物品 ID，再填写数量。"; goto Done; }
                }
                ok = RoguelikeOriginalNative.TryWriteBag(parts[2], index, id, qty, out note);
            }
        }
        else if (parts.Length == 5 && parts[0] == "orig" && parts[1] == "vehicle" && parts[4] == "id")
        {
            if (!int.TryParse(parts[2], out int record) || !int.TryParse(parts[3], out int slot))
            { ok = false; note = "原版角色记录或货架槽位编号无效。"; }
            else ok = RoguelikeOriginalNative.TryWriteVehicleCargo(record, slot, value, out note);
        }
        else { ok = false; note = "未知原版字段。"; }
    Done:
        s_originalStatus = note;
        s_originalError = !ok;
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        Render();
    }

    private static (string Name, string Arg) Split(string command)
    {
        int colon = command.IndexOf(':');
        return colon < 0 ? (command, "") : (command[..colon], command[(colon + 1)..]);
    }

    internal static Buttons GetSyntheticButtons()
    {
        if (Volatile.Read(ref s_autoBootActive))
        {
            int phase = Volatile.Read(ref s_autoBootFrames) % 14;
            if (phase < 0) phase += 14;
            return phase < 4 ? Buttons.A : Buttons.None;
        }
        if (Volatile.Read(ref s_nativeMenuPulseFrames) > 0)
        {
            Interlocked.Decrement(ref s_nativeMenuPulseFrames);
            return Buttons.X;
        }
        return Buttons.None;
    }

    private static void TickAutoBoot(bool inBattle, bool gameRunning)
    {
        if (!s_autoBootActive || !gameRunning || inBattle) return;
        s_autoBootFrames++;
        if (RoguelikeBattleBridge.FieldTickCount >= 3)
        {
            try
            {
                byte[]? liveRam = NTRModern.WanHooks.MainRam;
                if (liveRam != null && liveRam.Length >= 0x400000)
                    RoguelikeOriginalNative.InitializeRunStartInRam(liveRam, 15);
            }
            catch { }
            RogueOriginalSnapshot snap = RoguelikeOriginalNative.Snapshot();
            if (snap.Connected && snap.Humans.Count > 0 && snap.Party.Length > 0 && snap.Party[0] >= 0)
            {
                s_autoBootActive = false;
                s_autoBootReady = true;
                s_phase = RogueRunPhase.StarterSelect;
                s_originalTab = "run";
                s_originalSnapshot = snap;
                var lead = snap.Humans.FirstOrDefault(h => h.Record == snap.Party[0]) ?? snap.Humans[0];
                string bootLog =
                    $"[ROGUELIKE_BOOT] ready=1 frames={s_autoBootFrames} gold={snap.Gold} humans={snap.Humans.Count} " +
                    $"party={snap.Party[0]} lv={lead.Level} hp={lead.Hp}/{lead.MaxHp} " +
                    $"canEncounter={RoguelikeBattleBridge.FieldCanEncounter} vehicles={snap.Vehicles.Count} " +
                    $"bags={snap.Bags.Sum(b => b.Used)}";
                GameLogger.Info("ROGUELIKE", bootLog);
                Console.Error.WriteLine(bootLog);
                string vehProbe = RoguelikeOriginalNative.DumpVehicleProbe();
                GameLogger.Info("ROGUELIKE", vehProbe);
                Console.Error.WriteLine(vehProbe);
                if (s_openOnBootReady)
                {
                    s_openOnBootReady = false;
                    s_originalOpen = true;
                    s_originalAwaitingGame = false;
                    s_originalError = false;
                    s_originalStatus = null;
                    ReopenOverlay();
                }
                return;
            }
        }
        if (s_autoBootFrames > 6000)
        {
            s_autoBootActive = false;
            s_openOnBootReady = false;
            string timeoutLog =
                $"[ROGUELIKE_BOOT] ready=0 timeout=1 frames={s_autoBootFrames} fieldTicks={RoguelikeBattleBridge.FieldTickCount}";
            GameLogger.Warn("ROGUELIKE", timeoutLog);
            Console.Error.WriteLine(timeoutLog);
        }
    }

    internal static void Tick(bool inBattle, bool gameRunning)
    {
        if (!s_initialized) return;
        s_inBattle = inBattle;
        if (inBattle)
        {
            s_phase = RogueRunPhase.InBattle;
            RoguelikeBattleBridge.SampleBattleState();
            if (s_headlessTestTriggered && !s_headlessBattleLogged)
            {
                s_headlessBattleLogged = true;
                string battleTestLog =
                    $"[ROGUELIKE_BATTLE_TEST] entered=1 monster={s_headlessTestMonsterId} frames={s_autoBootFrames}";
                GameLogger.Info("ROGUELIKE", battleTestLog);
                Console.Error.WriteLine(battleTestLog);
            }
            if (s_overlayOpen) HideOverlay();
            return;
        }
        if (s_phase == RogueRunPhase.InBattle)
            s_phase = s_starterApplied ? RogueRunPhase.Hub : RogueRunPhase.StarterSelect;
        TickAutoBoot(inBattle, gameRunning);
        if (s_autoBootReady && s_headlessTestMonsterId > 0 && !s_headlessTestTriggered)
        {
            ApplyStarterKit("hunter_start", out _);
            bool vehOk = RoguelikeOriginalNative.TryGrantVehicle(1, out string vehNote);
            var afterVehSnap = RoguelikeOriginalNative.Snapshot();
            string vehLog = $"[ROGUELIKE_VEHICLE] granted={(vehOk ? 1 : 0)} slot=1 vehicles={afterVehSnap.Vehicles.Count} note={vehNote}";
            GameLogger.Info("ROGUELIKE", vehLog);
            Console.Error.WriteLine(vehLog);
            s_originalEnemyId = s_headlessTestMonsterId;
            s_originalEnemyCount = 1;
            CommandOriginalFight(gameRunning, inBattle);
            s_headlessTestTriggered = true;
        }
        if (s_awaitingNativeMenuReturn && RoguelikeBattleBridge.ConsumeNativeMenuReturn())
        {
            s_awaitingNativeMenuReturn = false;
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            s_originalError = false;
            s_originalStatus = "已从原版菜单返回大世界。";
            ReopenOverlay();
        }
        if (s_originalOpen && s_originalAwaitingGame)
        {
            var connectedSnapshot = RoguelikeOriginalNative.Snapshot();
            if (connectedSnapshot.Connected)
            {
                s_originalAwaitingGame = false;
                s_originalSnapshot = connectedSnapshot;
                s_originalStatus = connectedSnapshot.Status;
                s_originalError = false;
                ReopenOverlay();
            }
            return;
        }
        if (RoguelikeBattleBridge.TryTakeResolution(out var plan, out var capture) && plan != null && capture != null)
        {
            bool won = capture.EnemyTotal > 0 && capture.EnemyAlive == 0 && capture.PartyAlive > 0;
            if (won && s_runState.ActiveBattleNode is { } clearedNode)
            {
                s_lastBattleLost = false;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_runState.GeneratePostBattleRewards(clearedNode, s_originalSnapshot);
                s_phase = RogueRunPhase.RewardSelect;
                s_originalTab = "run";
                s_originalOpen = true;
                s_originalStatus = $"战斗胜利：{plan.Title}";
                s_originalError = false;
            }
            else
            {
                s_lastBattleLost = !won;
                s_lastFailedNode = !won ? s_runState.ActiveBattleNode : null;
                s_runState.SetActiveBattleNode(null);
                if (!won && HasPreBattleSave)
                {
                    s_defeatReloadRequested = true;
                    s_originalStatus = $"战斗失败：{plan.Title} · 正在自动读回整备存档…";
                }
                else
                {
                    s_originalStatus = won
                        ? $"战斗胜利：{plan.Title}"
                        : $"战斗失败：{plan.Title}";
                }
                s_originalError = !won;
            }
            GameLogger.Info("ROGUELIKE", $"原版约战结束：win={won}, title={plan.Title}, enemyAlive={capture.EnemyAlive}/{capture.EnemyTotal}, partyAlive={capture.PartyAlive}/{capture.PartyTotal}");
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            if (s_originalOpen && !s_defeatReloadRequested) ReopenOverlay();
            return;
        }
        if (RoguelikeBattleBridge.HasActivePlan && !s_originalOpen)
            RoguelikeBattleBridge.ResetActive();
    }
}
