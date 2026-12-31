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
    private static string s_shopSubTab = "buy";
    private static int s_compoundPouchStage = 0;
    private static RogueOriginalSnapshot? s_originalSnapshot;
    private static string? s_originalStatus;
    private static bool s_originalError;
    private static int s_originalEnemyId = 1;
    private static int s_originalEnemyCount = 1;
    private static string s_dedicatedSavePath = "";
    private static string s_preBattleSavePath = "";
    private static string s_runResumeStatePath = "";
    private static string s_runResumeJsonPath = "";
    private static string s_historyJsonPath = "";
    private static string s_configJsonPath = "";
    private static bool s_autoSaveRequested;
    private static bool s_defeatReloadRequested;
    private static RogueEventNode? s_lastFailedNode;
    private static int s_focusedIndex;
    private static string? s_activeChoiceMapNodeId;
    private static int s_pendingNewVehicleRecord = -1;
    private static RogueRunPhase s_returnPhaseAfterVehicleAssign = RogueRunPhase.Hub;
    private static bool s_lastBattleLost;
    private static bool s_launchDedicatedSave;
    private static bool s_inBattle;
    private static bool s_autoBootActive;
    private static int s_autoBootFrames;
    private static int s_autoBootLastPct = -1;
    private static int s_autoBootStepIndex = 1;
    private static string s_autoBootStepText = "准备启动肉鸽专属存档...";
    private static int s_mapWindowStart = 0; // 0 = 自动跟随当前层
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
    internal const int SalvagePageSize = 6;
    internal static int SalvagePage { get; private set; }

    internal static bool IsInitialized => s_initialized;
    internal static bool IsOverlayOpen => s_overlayOpen;
    internal static string ShopSubTab => s_shopSubTab;
    internal static int LastLrPulseDir { get; private set; }
    internal static long LastLrPulseMs { get; private set; }
    internal static bool IsShopView => s_originalTab == "shop" || s_phase == RogueRunPhase.TownShop;
    internal static int PendingNewVehicleRecord => s_pendingNewVehicleRecord;
    internal static bool IsMainGameViewActive =>
        (s_originalTab is "run" or "shop") ||
        (s_phase is RogueRunPhase.ResumePrompt or RogueRunPhase.TownShop or RogueRunPhase.ChoiceEvent or RogueRunPhase.SupplyStation or RogueRunPhase.VehicleAssign);
    internal static RogueRunPhase CurrentPhase => s_phase;
    internal static RoguelikeRunState RunState => s_runState;
    internal static bool StarterApplied => s_starterApplied;
    internal static string SelectedStarterId => s_selectedStarterId;
    internal static string DedicatedSavePath => s_dedicatedSavePath;
    internal static string PreBattleSavePath => s_preBattleSavePath;
    internal static string RunResumeStatePath => s_runResumeStatePath;
    internal static string RunResumeJsonPath => s_runResumeJsonPath;
    internal static string EncounterHistoryJsonPath => s_historyJsonPath;
    internal static string ConfigJsonPath => s_configJsonPath;
    internal static bool HasPreBattleSave => !string.IsNullOrWhiteSpace(s_preBattleSavePath) && File.Exists(s_preBattleSavePath);
    internal static bool HasRunResumeSave =>
        !string.IsNullOrWhiteSpace(s_runResumeStatePath) && File.Exists(s_runResumeStatePath) &&
        !string.IsNullOrWhiteSpace(s_runResumeJsonPath) && File.Exists(s_runResumeJsonPath);
    internal static bool LastBattleLost => s_lastBattleLost;
    internal static RogueEventNode? LastFailedNode => s_lastFailedNode;
    internal static bool IsDedicatedSaveSession => s_launchDedicatedSave;
    internal static bool IsAutoBootActive => Volatile.Read(ref s_autoBootActive);
    internal static int AutoBootProgress => Math.Clamp(Volatile.Read(ref s_autoBootLastPct), 0, 100);
    internal static int AutoBootStepIndex => Volatile.Read(ref s_autoBootStepIndex);
    internal static string AutoBootStepText => Volatile.Read(ref s_autoBootStepText);
    internal static int GetEffectiveMapWindowStart()
    {
        int curFloor = Math.Clamp(s_runState.CurrentActFloor, 1, RoguelikeRunState.MaxStages);
        int maxStart = Math.Max(1, RoguelikeRunState.MaxStages - 4);
        if (s_mapWindowStart <= 0)
            return Math.Clamp(curFloor - 1, 1, maxStart);
        return Math.Clamp(s_mapWindowStart, 1, maxStart);
    }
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

    internal static List<string> GetSalvageRowCommands(RogueOriginalSnapshot? snap)
    {
        var cmds = new List<string>();
        if (snap == null) return cmds;
        int consumableShown = 0;
        foreach (var bag in snap.Bags)
        {
            bool equipmentBag = string.Equals(bag.Key, "equipment", StringComparison.Ordinal);
            bool consumableBag = string.Equals(bag.Key, "recovery", StringComparison.Ordinal)
                || string.Equals(bag.Key, "battle", StringComparison.Ordinal);
            if (!equipmentBag && !consumableBag) continue;
            foreach (var slot in bag.Slots.OrderBy(s => s.Index))
            {
                if (slot.Id == 0 || slot.Qty <= 0) continue;
                if (!equipmentBag)
                {
                    if (consumableShown >= 12) break;
                    consumableShown++;
                }
                cmds.Add($"orig_sell_bag:{bag.Key}:{slot.Index}");
            }
        }
        foreach (var vehicle in snap.Vehicles)
        {
            foreach (var slot in vehicle.Slots.OrderBy(s => s.Index))
                if (slot.Id != 0)
                    cmds.Add($"orig_sell_veh:{vehicle.Record}:{slot.Index}");
        }
        return cmds;
    }

    internal static int GetSalvagePageCount(RogueOriginalSnapshot? snap)
    {
        int total = GetSalvageRowCommands(snap).Count;
        return Math.Max(1, (total + SalvagePageSize - 1) / SalvagePageSize);
    }

    private static void ClampSalvagePage(RogueOriginalSnapshot? snap)
    {
        SalvagePage = Math.Clamp(SalvagePage, 0, GetSalvagePageCount(snap) - 1);
    }

    private static List<string> BuildTownActionRow(bool isSalvageOrModify)
    {
        var cmds = new List<string>
        {
            isSalvageOrModify ? "orig_shop_subtab:buy" : "orig_reroll_shop",
        };
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
            {
                var (missingSp, _, missingAmmo, _) = RoguelikeOriginalNative.ComputeVehicleRefillCosts(ram);
                if (missingSp > 0) cmds.Add("orig_refill_sp");
                if (missingAmmo > 0) cmds.Add("orig_refill_ammo");
            }
        }
        catch { }
        cmds.Add(s_phase == RogueRunPhase.TownShop ? "orig_leave_town" : "orig_tab:run");
        return cmds;
    }

    private static void AppendSeatRowIfVehicles(List<List<string>> rows)
    {
        if (s_originalSnapshot == null || s_originalSnapshot.Vehicles.Count == 0) return;
        var seatRow = s_originalSnapshot.Humans
            .Where(h => h.Active)
            .OrderBy(h => h.PartySlot)
            .Select(h => $"orig_cycle_seat:{h.PartySlot}")
            .ToList();
        if (seatRow.Count > 0) rows.Add(seatRow);
    }

    internal static List<List<string>> GetVisibleCommandRows()
    {
        var rows = new List<List<string>>();
        if (s_phase == RogueRunPhase.ResumePrompt)
        {
            rows.Add(["orig_resume_run", "orig_new_run"]);
            return rows;
        }
        if (s_originalTab == "shop" || s_phase == RogueRunPhase.TownShop)
        {
            if (s_shopSubTab == "salvage")
            {
                ClampSalvagePage(s_originalSnapshot);
                var salvage = GetSalvageRowCommands(s_originalSnapshot);
                int start = SalvagePage * SalvagePageSize;
                int end = Math.Min(start + SalvagePageSize, salvage.Count);
                for (int i = start; i < end; i += 2)
                {
                    var row = new List<string> { salvage[i] };
                    if (i + 1 < end) row.Add(salvage[i + 1]);
                    rows.Add(row);
                }
                if (GetSalvagePageCount(s_originalSnapshot) > 1)
                    rows.Add(["orig_salvage_page:-1", "orig_salvage_page:1"]);
                rows.Add(BuildTownActionRow(true));
                AppendSeatRowIfVehicles(rows);
                return rows;
            }
            if (s_shopSubTab == "modify")
            {
                var mods = new List<string>();
                if (s_originalSnapshot != null)
                {
                    foreach (var vehicle in s_originalSnapshot.Vehicles)
                        foreach (var part in vehicle.Parts.Where(p => p.Index >= 4).OrderBy(p => p.Index))
                        {
                            if (part.Id == 0) continue;
                            mods.Add($"orig_mod_atk:{vehicle.Record}:{part.Index}");
                            mods.Add($"orig_mod_wt:{vehicle.Record}:{part.Index}");
                        }
                }
                for (int i = 0; i < mods.Count; i += 4)
                    rows.Add(mods.GetRange(i, Math.Min(4, mods.Count - i)));
                rows.Add(BuildTownActionRow(true));
                AppendSeatRowIfVehicles(rows);
                return rows;
            }
            var offers = s_runState.ShopOffers
                .Where(o => !o.Sold)
                .Select(o => $"orig_buy:{o.Id}")
                .ToList();
            for (int i = 0; i < offers.Count; i += 3)
                rows.Add(offers.GetRange(i, Math.Min(3, offers.Count - i)));
            rows.Add(BuildTownActionRow(false));
            AppendSeatRowIfVehicles(rows);
            return rows;
        }
        if (!s_starterApplied)
        {
            if (s_runState.CurrentStarterChoices.Count == 0) s_runState.RollStarterChoices();
            // 视觉顺序从上到下：难度选择 -> MM3 职业 -> MM2R 预设 -> 三张起步方案 -> 随机重抽
            rows.Add(RogueDifficulties.All.Select(d => $"orig_set_difficulty:{d.Id}").ToList());
            rows.Add(RogueStarterProfiles.Mm3Jobs.Select(p => $"orig_set_job:{p.Id}").ToList());
            rows.Add(RogueStarterProfiles.Mm2rPresets.Select(p => $"orig_set_job:{p.Id}").ToList());
            rows.Add(s_runState.CurrentStarterChoices.Select(k => $"orig_apply_starter:{k.Id}").ToList());
            rows.Add(["orig_reroll_starters"]);
            return rows;
        }
        if (s_runState.Victory || s_phase == RogueRunPhase.Victory)
        {
            rows.Add(["orig_continue_endless", "orig_new_run"]);
            return rows;
        }
        if (s_phase == RogueRunPhase.PostBattleEvent)
        {
            // 纵向排布：确保手柄上下方向键直接在「邀请入队/接收战车」与「前往三选一」间切换
            if (s_runState.PostBattleReport is { SpecialEvent: not null, SpecialEventClaimed: false })
                rows.Add(["orig_post_battle_claim"]);
            rows.Add(["orig_post_battle_next"]);
            AppendSeatRowIfVehicles(rows);
            return rows;
        }
        if (s_runState.PendingRewards.Count > 0 || s_phase == RogueRunPhase.RewardSelect)
        {
            var rewardRow = s_runState.PendingRewards.Select(r => $"orig_reward:{r.Id}").ToList();
            if (rewardRow.Count > 0) rows.Add(rewardRow);
            AppendSeatRowIfVehicles(rows);
            return rows;
        }
        if (s_phase == RogueRunPhase.ChoiceEvent)
        {
            if (!string.IsNullOrWhiteSpace(s_runState.ActiveChoiceEncounterId))
            {
                var encounter = RoguelikeNarrative.FindEncounter(s_runState.ActiveChoiceEncounterId);
                if (encounter != null)
                {
                    var choiceRow = encounter.Options.Select(o => $"orig_choice:{o.Id}").ToList();
                    if (choiceRow.Count > 0) rows.Add(choiceRow);
                }
            }
            return rows;
        }
        if (s_phase == RogueRunPhase.VehicleAssign)
        {
            if (s_pendingNewVehicleRecord >= 0)
            {
                for (int slot = 0; slot < 4; slot++)
                    rows.Add([$"orig_veh_replace:{slot}"]);
                rows.Add(["orig_veh_discard"]);
            }
            AppendSeatRowIfVehicles(rows);
            rows.Add(["orig_veh_done"]);
            return rows;
        }
        if (s_phase == RogueRunPhase.SupplyStation)
        {
            string[] opts = ["heal_full", "refill_veh", "repair_veh", "train_stats", "free_rest"];
            foreach (string o in opts)
            {
                if (!s_runState.UsedSupplyOptions.Contains(o))
                    rows.Add([$"orig_supply_opt:{o}"]);
            }
            rows.Add(["orig_leave_supply"]);
            AppendSeatRowIfVehicles(rows);
            return rows;
        }
        if (s_lastBattleLost && s_lastFailedNode != null)
            rows.Add(["orig_retry_failed_battle"]);
        foreach (var n in s_runState.CurrentNodes)
            rows.Add([$"orig_event:{n.Id}"]);
        AppendSeatRowIfVehicles(rows);
        return rows;
    }

    internal static List<string> GetVisiblePrimaryCommands()
    {
        return GetVisibleCommandRows().SelectMany(r => r).ToList();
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

    internal static void NavigateGrid(int dx, int dy)
    {
        var rows = GetVisibleCommandRows();
        if (rows.Count == 0) return;
        int total = rows.Sum(r => r.Count);
        if (total <= 0) return;
        int index = Math.Clamp(s_focusedIndex, 0, total - 1);
        int curRow = 0;
        for (; curRow < rows.Count; curRow++)
        {
            if (index < rows[curRow].Count) break;
            index -= rows[curRow].Count;
        }
        if (curRow >= rows.Count)
        {
            curRow = rows.Count - 1;
            index = 0;
        }
        int curCol = index;
        // 通用手柄手感兜底：单行多列时上下也切换；单列多行时左右也切换，杜绝“按方向没反应”
        if (dy != 0 && rows.Count == 1 && rows[0].Count > 1 && dx == 0)
        {
            dx = dy > 0 ? 1 : -1;
            dy = 0;
        }
        if (dx != 0)
        {
            string current = rows[curRow][curCol];
            bool inSalvageItem = IsShopView && s_shopSubTab == "salvage" &&
                current.StartsWith("orig_sell_", StringComparison.Ordinal);
            if (!inSalvageItem && rows[curRow].Count == 1 && rows.Count > 1 && dy == 0)
            {
                dy = dx > 0 ? 1 : -1;
                dx = 0;
            }
            else if (inSalvageItem)
            {
                int pageCount = GetSalvagePageCount(s_originalSnapshot);
                if (pageCount > 1 && dx > 0 && curCol == rows[curRow].Count - 1 && curRow == 0)
                {
                    SalvagePage = (SalvagePage + 1) % pageCount;
                    s_focusedIndex = 0;
                    TryPlayUiSound(5);
                    Render();
                    return;
                }
                if (rows[curRow].Count > 1)
                    curCol = (curCol + dx + rows[curRow].Count) % rows[curRow].Count;
                else if (pageCount > 1)
                {
                    SalvagePage = ((SalvagePage + (dx > 0 ? 1 : -1)) % pageCount + pageCount) % pageCount;
                    s_focusedIndex = 0;
                    TryPlayUiSound(5);
                    Render();
                    return;
                }
            }
            else
            {
                curCol = (curCol + dx + rows[curRow].Count) % rows[curRow].Count;
            }
        }
        if (dy != 0)
        {
            double ratio = rows[curRow].Count <= 1 ? 0.0 : curCol / (double)(rows[curRow].Count - 1);
            curRow = (curRow + dy + rows.Count) % rows.Count;
            curCol = rows[curRow].Count <= 1
                ? 0
                : Math.Clamp((int)Math.Round(ratio * (rows[curRow].Count - 1)), 0, rows[curRow].Count - 1);
        }
        int flat = curCol;
        for (int r = 0; r < curRow; r++) flat += rows[r].Count;
        s_focusedIndex = flat;
        TryPlayUiSound(1);
        try { UiBridge.mm3_ui_set_roguelike_focus(FocusedCommand ?? ""); }
        catch { Render(); }
    }

    internal static void NavigateUi(int delta)
    {
        if (delta is -1 or 1)
        {
            NavigateGrid(delta, 0);
            return;
        }
        NavigateGrid(0, delta < 0 ? -1 : 1);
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
            if (parsed == RogueRunPhase.ChoiceEvent &&
                string.IsNullOrWhiteSpace(s_runState.ActiveChoiceEncounterId))
                parsed = RogueRunPhase.Hub;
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
        s_compoundPouchStage = 0;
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
        s_historyJsonPath = Path.GetFullPath(Path.Combine(dataFolder, "saves", "roguelike", "encounter_history.json"));
        s_configJsonPath = Path.GetFullPath(Path.Combine(dataFolder, "roguelike", "roguelike_config.json"));
        RoguelikeConfig.ConfigurePath(s_configJsonPath, exportDefaultIfMissing: false);
        RoguelikeRunState.ConfigureHistoryPath(s_historyJsonPath, loadExisting: true);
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
            try { UiBridge.mm3_ui_set_roguelike_focus(FocusedCommand ?? ""); } catch { }
        }
        catch (Exception ex)
        {
            GameLogger.Error("ROGUELIKE", "生成原版整备台标记失败：" + ex.Message, ex);
        }
    }

    private static void TryNotifyEvent(string type, string title, string message, int durationMs = 4500)
    {
        try { UiBridge.mm3_ui_show_toast(type, title, message, durationMs); }
        catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "事件提示失败：" + ex.Message); }
    }

    private static void TryPlayUiSound(int kind)
    {
        if (!s_uiBound) return;
        try { UiBridge.mm3_ui_roguelike_play_sound(kind); } catch { }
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
            if (!inBattle && s_starterApplied)
                TryNotifyEvent("info", "已切回原生游戏", "按手柄 [Select] 或键盘 [F2] 随时返回肉鸽终端", 10000);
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
                    bool enteringShop = arg == "shop" && s_originalTab != "shop";
                    s_originalTab = arg;
                    if (arg == "shop") s_shopSubTab = "buy";
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (arg == "shop" && s_runState.ShopOffers.Count == 0)
                        s_runState.GenerateShopOffers(s_originalSnapshot);
                    if (!s_originalSnapshot.Connected) s_originalError = true;
                    if (enteringShop)
                    {
                        string interest = ApplyCompoundPouchInterest();
                        if (interest.Length > 0)
                        {
                            s_originalError = false;
                            s_originalStatus = interest;
                        }
                    }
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
                    TryPlayUiSound(4);
                }
                else
                {
                    s_originalError = !s_runState.TryBuyShopOffer(ram, arg.Trim(), out s_originalStatus);
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (!s_originalError) s_autoSaveRequested = true;
                    TryPlayUiSound(s_originalError ? 4 : 2);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_shop_subtab":
            {
                string sub = arg.Trim();
                if (sub is "buy" or "modify" or "salvage")
                {
                    s_shopSubTab = sub;
                    if (sub == "salvage") SalvagePage = 0;
                    s_focusedIndex = 0;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    TryPlayUiSound(5);
                }
                else
                {
                    s_originalError = true;
                    s_originalStatus = $"未知驿站子页签：{sub}";
                    TryPlayUiSound(4);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_shop_tab_step":
            {
                if (s_originalTab == "shop" || s_phase == RogueRunPhase.TownShop)
                {
                    string[] shopTabs = ["buy", "modify", "salvage"];
                    int dir = arg.Trim() == "-1" ? -1 : 1;
                    int index = Array.IndexOf(shopTabs, s_shopSubTab);
                    if (index < 0) index = 0;
                    int next = ((index + dir) % shopTabs.Length + shopTabs.Length) % shopTabs.Length;
                    s_shopSubTab = shopTabs[next];
                    if (s_shopSubTab == "salvage") SalvagePage = 0;
                    LastLrPulseDir = dir;
                    LastLrPulseMs = Environment.TickCount64;
                    s_focusedIndex = 0;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    TryPlayUiSound(5);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_salvage_page":
            {
                int delta = arg.Trim() switch
                {
                    "-1" or "prev" => -1,
                    "1" or "next" => 1,
                    _ => 0,
                };
                if (delta != 0)
                {
                    int pageCount = GetSalvagePageCount(s_originalSnapshot);
                    SalvagePage = ((SalvagePage + delta) % pageCount + pageCount) % pageCount;
                    s_focusedIndex = 0;
                    TryPlayUiSound(5);
                    Render();
                }
                return RogueCommandOutcome.None;
            }
            case "orig_sell_bag":
            {
                string[] parts = arg.Trim().Split(':');
                bool ok = false;
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalStatus = "主存尚未就绪，无法变卖物品。";
                }
                else if (parts.Length == 2 && int.TryParse(parts[1], out int slotIndex))
                {
                    ok = RoguelikeOriginalNative.TrySellBagItem(ram, parts[0], slotIndex, out _, out s_originalStatus, s_runState.EffectiveSalvageMultiplier);
                }
                else
                {
                    s_originalStatus = "变卖背包参数无效，应为 orig_sell_bag:背包键:槽位。";
                }
                s_originalError = !ok;
                if (ok) s_autoSaveRequested = true;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                ClampSalvagePage(s_originalSnapshot);
                TryPlayUiSound(ok ? 2 : 4);
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_sell_veh":
            {
                string[] parts = arg.Trim().Split(':');
                bool ok = false;
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalStatus = "主存尚未就绪，无法变卖战车装备。";
                }
                else if (parts.Length == 2 && int.TryParse(parts[0], out int vehRec) && int.TryParse(parts[1], out int shelfSlot))
                {
                    ok = RoguelikeOriginalNative.TrySellVehicleShelfItem(ram, vehRec, shelfSlot, out _, out s_originalStatus, s_runState.EffectiveSalvageMultiplier);
                }
                else
                {
                    s_originalStatus = "变卖战车装备参数无效，应为 orig_sell_veh:战车记录:货架槽位。";
                }
                s_originalError = !ok;
                if (ok) s_autoSaveRequested = true;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                ClampSalvagePage(s_originalSnapshot);
                TryPlayUiSound(ok ? 2 : 4);
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_mod_atk":
            case "orig_mod_wt":
            {
                bool lightweight = name == "orig_mod_wt";
                string[] parts = arg.Trim().Split(':');
                bool ok = false;
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (parts.Length != 2 || !int.TryParse(parts[0], out int vehRec) || !int.TryParse(parts[1], out int partIdx))
                {
                    s_originalStatus = lightweight
                        ? "轻量化改造参数无效，应为 orig_mod_wt:战车记录:武器槽位。"
                        : "火力升星参数无效，应为 orig_mod_atk:战车记录:武器槽位。";
                }
                else if (ram == null || ram.Length < 0x400000)
                {
                    s_originalStatus = "主存尚未就绪，无法改造战车武器。";
                }
                else
                {
                    var vehicle = s_originalSnapshot?.Vehicles.FirstOrDefault(v => v.Record == vehRec);
                    var part = vehicle?.Parts.FirstOrDefault(p => p.Index == partIdx);
                    if (part == null)
                    {
                        s_originalStatus = $"未找到战车 #{vehRec + 1} 的第 {partIdx} 号武器槽。";
                    }
                    else
                    {
                        var modMult = s_runState.EffectiveModCostMultiplier;
                        int cost = lightweight
                            ? Math.Max(50, (int)Math.Round(200 * (double)modMult))
                            : Math.Max(60, (int)Math.Round((250 + part.Stars * 200) * (double)modMult));
                        ok = RoguelikeOriginalNative.TryModifyVehicleWeapon(ram, vehRec, partIdx, lightweight, cost, out s_originalStatus);
                    }
                }
                s_originalError = !ok;
                if (ok)
                {
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    s_autoSaveRequested = true;
                }
                TryPlayUiSound(ok ? 2 : 4);
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_cycle_seat":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法切换乘员座位。";
                    TryPlayUiSound(4);
                }
                else if (!int.TryParse(arg.Trim(), out int partySlot))
                {
                    s_originalError = true;
                    s_originalStatus = "乘员座位参数无效，应为 orig_cycle_seat:队伍槽位。";
                    TryPlayUiSound(4);
                }
                else
                {
                    s_originalError = !RoguelikeOriginalNative.TryCycleMemberVehicleSeat(ram, partySlot, out s_originalStatus);
                    if (!s_originalError)
                    {
                        s_autoSaveRequested = true;
                        TryPlayUiSound(5);
                    }
                    else
                    {
                        TryPlayUiSound(4);
                    }
                }
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_refill_sp":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法补给战车。";
                    TryPlayUiSound(4);
                }
                else
                {
                    s_originalError = !RoguelikeOriginalNative.TryPaidRefillVehicles(
                        ram, refillSp: true, refillAmmo: false, out s_originalStatus);
                    if (!s_originalError)
                    {
                        s_autoSaveRequested = true;
                        TryPlayUiSound(2);
                    }
                    else
                    {
                        TryPlayUiSound(4);
                    }
                }
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_refill_ammo":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法补给战车。";
                    TryPlayUiSound(4);
                }
                else
                {
                    s_originalError = !RoguelikeOriginalNative.TryPaidRefillVehicles(
                        ram, refillSp: false, refillAmmo: true, out s_originalStatus);
                    if (!s_originalError)
                    {
                        s_autoSaveRequested = true;
                        TryPlayUiSound(2);
                    }
                    else
                    {
                        TryPlayUiSound(4);
                    }
                }
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_fight":
                return CommandOriginalFight(gameRunning, inBattle);
            case "orig_native_menu":
                return CommandOriginalNativeMenu(gameRunning, inBattle);
            case "orig_apply_starter":
                s_originalError = !ApplyStarterKit(arg.Trim(), out s_originalStatus);
                TryPlayUiSound(s_originalError ? 4 : 2);
                Render();
                return RogueCommandOutcome.None;
            case "orig_diff_step":
                if (!s_starterApplied)
                {
                    int delta = int.TryParse(arg.Trim(), out int dVal) && dVal < 0 ? -1 : 1;
                    var allDiffs = RogueDifficulties.All;
                    int curIdx = 0;
                    for (int i = 0; i < allDiffs.Count; i++)
                        if (string.Equals(allDiffs[i].Id, s_runState.CurrentDifficulty.Id, StringComparison.Ordinal)) { curIdx = i; break; }
                    int nextIdx = (curIdx + delta + allDiffs.Count) % allDiffs.Count;
                    s_runState.SetDifficulty(allDiffs[nextIdx].Id);
                    LastLrPulseDir = delta;
                    LastLrPulseMs = Environment.TickCount64;
                    s_originalError = false;
                    s_originalStatus = $"[L/R] 已切换难度：{s_runState.CurrentDifficulty.Title}（{s_runState.CurrentDifficulty.Summary}）";
                    TryPlayUiSound(5);
                    Render();
                }
                return RogueCommandOutcome.None;
            case "orig_map_pan":
            {
                int delta = int.TryParse(arg.Trim(), out int pVal) && pVal < 0 ? -1 : 1;
                int maxStart = Math.Max(1, RoguelikeRunState.MaxStages - 4);
                int curStart = GetEffectiveMapWindowStart();
                s_mapWindowStart = Math.Clamp(curStart + delta * 2, 1, maxStart);
                LastLrPulseDir = delta;
                LastLrPulseMs = Environment.TickCount64;
                TryPlayUiSound(5);
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_set_difficulty":
                if (!s_starterApplied)
                {
                    s_runState.SetDifficulty(arg.Trim());
                    s_originalError = false;
                    s_originalStatus = $"已切换远征难度：{s_runState.CurrentDifficulty.Title}（{s_runState.CurrentDifficulty.Summary}）";
                    TryPlayUiSound(5);
                }
                else
                {
                    s_originalError = true;
                    s_originalStatus = "已开局，无法更改远征难度。";
                    TryPlayUiSound(4);
                }
                Render();
                return RogueCommandOutcome.None;
            case "orig_set_job":
                if (!s_starterApplied)
                {
                    s_runState.SetStarterProfile(arg.Trim());
                    var prof = s_runState.CurrentStarterProfile;
                    s_originalError = false;
                    s_originalStatus = $"已切换初始职业：{prof.Title}（{prof.Summary}）";
                    TryPlayUiSound(5);
                }
                else
                {
                    s_originalError = true;
                    s_originalStatus = "已开局，无法更改初始职业。";
                    TryPlayUiSound(4);
                }
                Render();
                return RogueCommandOutcome.None;
            case "orig_choice":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法处理废土奇遇。";
                    TryPlayUiSound(4);
                    Render();
                    return RogueCommandOutcome.None;
                }
                s_originalError = !s_runState.ApplyChoiceOption(ram, arg.Trim(), out s_originalStatus);
                if (!s_originalError)
                {
                    if (!string.IsNullOrWhiteSpace(s_activeChoiceMapNodeId))
                    {
                        s_runState.AdvanceMapAfterNode(s_activeChoiceMapNodeId);
                        s_activeChoiceMapNodeId = null;
                    }
                    s_phase = RogueRunPhase.Hub;
                    s_focusedIndex = 0;
                    s_mapWindowStart = 0;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    s_autoSaveRequested = true;
                    TryPlayUiSound(2);
                    TryNotifyEvent("success", "奇遇结果", s_originalStatus ?? "已完成废土奇遇抉择", 5200);
                }
                else
                {
                    TryPlayUiSound(4);
                    TryNotifyEvent("warning", "无法执行抉择", s_originalStatus ?? "条件不足", 4000);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_veh_replace":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000 || s_pendingNewVehicleRecord < 0 || !int.TryParse(arg.Trim(), out int slot))
                {
                    s_originalError = true;
                    s_originalStatus = "替换战车参数无效或主存尚未就绪。";
                    TryPlayUiSound(4);
                }
                else if (RoguelikeOriginalNative.TryReplaceVehicleInSlot(ram, slot, s_pendingNewVehicleRecord, s_runState.Stage, out s_originalStatus))
                {
                    s_originalError = false;
                    s_pendingNewVehicleRecord = -1;
                    if (s_runState.PostBattleReport is { } rpt && rpt.SpecialEvent?.Kind == RogueEventKind.AcquireVehicle)
                    {
                        rpt.SpecialEventClaimed = true;
                        rpt.SpecialEventNote = s_originalStatus ?? "已完成替换接收";
                    }
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    s_focusedIndex = 0;
                    s_autoSaveRequested = true;
                    TryPlayUiSound(2);
                    TryNotifyEvent("success", "战车已替换", s_originalStatus ?? "已配置新战车", 5200);
                }
                else
                {
                    s_originalError = true;
                    TryPlayUiSound(4);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_veh_discard":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram != null && ram.Length >= 0x400000)
                    RoguelikeOriginalNative.TryAddGold(ram, 500, out _);
                if (s_runState.PostBattleReport is { } rpt && rpt.SpecialEvent?.Kind == RogueEventKind.AcquireVehicle)
                {
                    rpt.SpecialEventClaimed = true;
                    rpt.SpecialEventNote = "已放弃新战车，折算 +500 G";
                }
                s_pendingNewVehicleRecord = -1;
                s_phase = s_returnPhaseAfterVehicleAssign;
                s_focusedIndex = 0;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_originalError = false;
                s_originalStatus = "已放弃新战车，折算 +500 G。";
                s_autoSaveRequested = true;
                TryPlayUiSound(5);
                TryNotifyEvent("info", "放弃新战车", "已折算 +500 G 赏金", 4000);
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_veh_done":
                s_pendingNewVehicleRecord = -1;
                s_phase = s_returnPhaseAfterVehicleAssign;
                s_focusedIndex = 0;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_originalError = false;
                s_originalStatus = "战车乘坐配置已保存。";
                s_autoSaveRequested = true;
                TryPlayUiSound(5);
                Render();
                return RogueCommandOutcome.None;
            case "orig_post_battle_claim":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法处理战后事件。";
                    TryPlayUiSound(4);
                }
                else if (s_runState.ApplyPostBattleSpecialEvent(ram, out s_originalStatus))
                {
                    s_originalError = false;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    s_focusedIndex = 0;
                    s_autoSaveRequested = true;
                    TryPlayUiSound(2);
                    TryNotifyEvent("success", "战后事件", s_originalStatus ?? "已接收战后奖励", 5200);
                    if (s_runState.PostBattleReport?.SpecialEvent?.Kind == RogueEventKind.AcquireVehicle)
                    {
                        s_pendingNewVehicleRecord = -1;
                        s_returnPhaseAfterVehicleAssign = RogueRunPhase.PostBattleEvent;
                        s_phase = RogueRunPhase.VehicleAssign;
                        s_focusedIndex = 0;
                    }
                }
                else
                {
                    s_originalError = true;
                    TryPlayUiSound(4);
                    if (s_runState.PostBattleReport?.SpecialEvent is { Kind: RogueEventKind.AcquireVehicle, VehicleRecord: >= 0 } vehEv)
                    {
                        s_pendingNewVehicleRecord = vehEv.VehicleRecord;
                        s_returnPhaseAfterVehicleAssign = RogueRunPhase.PostBattleEvent;
                        s_phase = RogueRunPhase.VehicleAssign;
                        s_focusedIndex = 0;
                        s_originalError = false;
                        s_originalStatus = "当前 4 个战车位已满！请在此选择替换一辆旧战车，或放弃新战车折算 +500 G。";
                        TryNotifyEvent("warning", "战车位已满", "请选择替换现有战车或折算 +500 G", 5200);
                    }
                    else
                    {
                        TryNotifyEvent("warning", "战后事件", s_originalStatus ?? "无法接收", 4800);
                    }
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_post_battle_next":
                s_runState.ClearPostBattleReport();
                s_phase = s_runState.PendingRewards.Count > 0 ? RogueRunPhase.RewardSelect : RogueRunPhase.Hub;
                s_focusedIndex = 0;
                s_mapWindowStart = 0;
                s_originalTab = "run";
                s_originalError = false;
                s_originalStatus = s_phase == RogueRunPhase.RewardSelect
                    ? "请选择本战的战利品补给。"
                    : "请选择下一段爬塔路线。";
                TryPlayUiSound(5);
                Render();
                return RogueCommandOutcome.None;
            case "orig_supply_opt":
            {
                byte[]? ram = NTRModern.WanHooks.MainRam;
                if (ram == null || ram.Length < 0x400000)
                {
                    s_originalError = true;
                    s_originalStatus = "ARM9 主存尚未就绪，无法执行补给。";
                    TryPlayUiSound(4);
                }
                else
                {
                    bool ok = s_runState.ApplySupplyStationOption(ram, arg.Trim(), out s_originalStatus);
                    s_originalError = !ok;
                    if (ok)
                    {
                        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                        s_focusedIndex = 0;
                        s_autoSaveRequested = true;
                        TryNotifyEvent("success", "补给完成", s_originalStatus ?? "已应用补给项目", 4200);
                    }
                    else
                    {
                        TryNotifyEvent("warning", "补给失败", s_originalStatus ?? "条件不足", 3600);
                    }
                    TryPlayUiSound(ok ? 2 : 4);
                }
                Render();
                return RogueCommandOutcome.None;
            }
            case "orig_leave_supply":
                s_runState.AdvanceMapAfterNode(s_runState.ActiveSupplyNodeId ?? "");
                s_phase = RogueRunPhase.Hub;
                s_focusedIndex = 0;
                s_mapWindowStart = 0;
                s_originalTab = "run";
                s_originalError = false;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_originalStatus = "已离开补给点，继续选择路线前进。";
                s_autoSaveRequested = true;
                TryPlayUiSound(5);
                Render();
                return RogueCommandOutcome.None;
            case "orig_event":
                return CommandOriginalEvent(arg.Trim(), gameRunning, inBattle);
            case "orig_reward":
                if (!s_runState.ApplyReward(arg.Trim(), out s_originalStatus))
                {
                    s_originalError = true;
                    TryPlayUiSound(4);
                    TryNotifyEvent("warning", "领取失败", s_originalStatus ?? "无法领取该奖励", 4000);
                }
                else
                {
                    s_originalError = false;
                    TryPlayUiSound(2);
                    TryNotifyEvent("success", "战利品已领取", s_originalStatus ?? "奖励已发放", 5200);
                    s_focusedIndex = 0;
                    s_mapWindowStart = 0;
                    s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    if (s_runState.Victory)
                    {
                        s_phase = RogueRunPhase.Victory;
                    }
                    else
                    {
                        s_runState.GenerateNodesForStage(s_originalSnapshot);
                        s_phase = RogueRunPhase.Hub;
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
                            TryPlayUiSound(4);
                            Render();
                            return RogueCommandOutcome.None;
                        }
                    }
                }
                catch { }
                s_focusedIndex = 0;
                s_mapWindowStart = 0;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_runState.GenerateNodesForStage(s_originalSnapshot);
                s_phase = RogueRunPhase.Hub;
                s_originalTab = "run";
                s_originalOpen = true;
                s_originalError = false;
                s_originalStatus = $"抵达第 {s_runState.Stage} 战区 · 词缀：{s_runState.CurrentMutator.Title}";
                s_autoSaveRequested = true;
                TryPlayUiSound(2);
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
                    var retryNode = s_lastFailedNode;
                    var outcome = LaunchBattleNode(retryNode, gameRunning, inBattle);
                    if (outcome == RogueCommandOutcome.EngageBattle)
                    {
                        s_lastFailedNode = null;
                        s_lastBattleLost = false;
                    }
                    return outcome;
                }
                Render();
                return RogueCommandOutcome.None;
            case "orig_continue_endless":
                s_runState.ContinueEndless();
                if (s_runState.PendingRewards.Count > 0)
                {
                    s_phase = RogueRunPhase.RewardSelect;
                    s_focusedIndex = 0;
                    s_originalTab = "run";
                    s_originalError = false;
                    s_originalStatus = "已开启无尽远征！请先领取最终赏金首战利品，随后进入无尽第 7 层。";
                    s_autoSaveRequested = true;
                    Render();
                    return RogueCommandOutcome.None;
                }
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
        var diff = s_runState.CurrentDifficulty;
        var profile = s_runState.CurrentStarterProfile;
        try
        {
            byte[]? liveRam = NTRModern.WanHooks.MainRam;
            if (liveRam != null && liveRam.Length >= 0x400000)
                RoguelikeOriginalNative.InitializeRunStartInRam(liveRam, diff.StartLevel, profile);
        }
        catch { }
        var notes = new List<string> { healNote, $"初始角色：{profile.Title}({profile.SourceGame})" };
        if (profile.CharacterPackId != null)
        {
            bool hasPack = RoguelikeOriginalNative.IsCharacterPackInstalled(profile.CharacterPackId);
            if (hasPack)
                notes.Add($"[外观包已就绪:{profile.CharacterPackId}]");
            else if (Mm2rRomAssetProvider.IsAvailable)
                notes.Add("[2R直读ROM已挂载]");
            else
                notes.Add("[未检测到mm2r.nds/外观包]");
        }
        if (profile.BonusItems is { Length: > 0 })
        {
            foreach ((int pItemId, int pQty) in profile.BonusItems)
            {
                if (RoguelikeOriginalNative.TryGrantItem(pItemId, pQty, out string pItemNote))
                    notes.Add($"[{profile.Title}] {pItemNote}");
            }
        }
        int totalStartGold = kit.BonusGold + diff.BonusGold + profile.BonusGold;
        if (!RoguelikeOriginalNative.TryAddGold(totalStartGold, out string goldNote))
        {
            status = $"应用开局套组「{kit.Title}」失败：{goldNote}";
            GameLogger.Warn("ROGUELIKE", status);
            return false;
        }
        notes.Add(goldNote);
        if (diff.BonusItems is { Length: > 0 })
        {
            foreach ((int bItemId, int bQty) in diff.BonusItems)
            {
                if (RoguelikeOriginalNative.TryGrantItem(bItemId, bQty, out string dItemNote))
                    notes.Add($"[难度加成] {dItemNote}");
            }
        }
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
            if (liveRam != null && liveRam.Length >= 0x400000)
            {
                if (RoguelikeOriginalNative.TryApplyStarterTradeoffs(liveRam, kit, out string tradeNote) &&
                    !string.IsNullOrWhiteSpace(tradeNote))
                    notes.Add(tradeNote);
                if (kit.StarterVehicleRecord < 0 && diff.StarterVehicleOverride >= 0 &&
                    RoguelikeOriginalNative.TryGrantVehicle(liveRam, diff.StarterVehicleOverride, out string dVehNote, stage: 1))
                    notes.Add($"[难度赠车] {dVehNote}");
            }
        }
        catch { }

        s_starterApplied = true;
        s_selectedStarterId = kit.Id;
        s_phase = RogueRunPhase.Hub;
        s_focusedIndex = 0;
        s_mapWindowStart = 0;
        s_runState.Reset(preserveDifficulty: true);
        s_compoundPouchStage = 0;
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        s_runState.GenerateNodesForStage(s_originalSnapshot);
        s_autoSaveRequested = true;
        string starterLog =
            $"[ROGUELIKE_STARTER] applied=1 kit={kit.Id} job={profile.Id} classId={profile.ClassId} gold={s_originalSnapshot.Gold} bags={s_originalSnapshot.Bags.Sum(b => b.Used)}";
        GameLogger.Info("ROGUELIKE", starterLog);
        Console.Error.WriteLine(starterLog);
        status = $"[{s_runState.CurrentDifficulty.Title} · {profile.Title}] 已应用开局套组「{kit.Title}」：" + string.Join(" ", notes);
        return true;
    }

    private static RogueCommandOutcome CommandOriginalEvent(string nodeId, bool gameRunning, bool inBattle)
    {
        var node = s_runState.CurrentNodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (node == null)
        {
            s_originalError = true;
            s_originalStatus = $"未找到事件节点：{nodeId}";
            TryPlayUiSound(4);
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.Kind == RogueEventKind.SupplyStation)
        {
            s_runState.EnterSupplyStation(node.Id);
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            s_phase = RogueRunPhase.SupplyStation;
            s_focusedIndex = 0;
            s_originalError = false;
            s_originalStatus = "已抵达前线补给点，可自选付费整备项目或免费小休。";
            s_autoSaveRequested = true;
            TryPlayUiSound(5);
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.Kind == RogueEventKind.Shop)
        {
            s_runState.AdvanceMapAfterNode(node.Id);
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            s_runState.GenerateShopOffers(s_originalSnapshot);
            s_phase = RogueRunPhase.TownShop;
            s_shopSubTab = "buy";
            s_focusedIndex = 0;
            string interestNote = ApplyCompoundPouchInterest();
            s_originalError = false;
            s_originalStatus = "已抵达「荒野补给驿站」，采购完毕后返回路线图继续爬塔。" +
                (interestNote.Length > 0 ? " · " + interestNote : "");
            s_autoSaveRequested = true;
            TryPlayUiSound(5);
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.Kind == RogueEventKind.WastelandEncounter)
        {
            if (!s_runState.OpenChoiceEncounter(node.ChoiceEncounterId))
            {
                s_originalError = true;
                s_originalStatus = $"无法开启废土奇遇「{node.Title}」。";
                TryPlayUiSound(4);
                Render();
                return RogueCommandOutcome.None;
            }
            s_activeChoiceMapNodeId = node.Id;
            s_phase = RogueRunPhase.ChoiceEvent;
            s_focusedIndex = 0;
            s_originalError = false;
            s_originalStatus = $"触发废土奇遇：{node.Title}";
            TryPlayUiSound(5);
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.Kind is RogueEventKind.RecruitAlly or RogueEventKind.SupplyCache or RogueEventKind.AcquireVehicle or RogueEventKind.RecruitPochy)
        {
            if (!s_runState.ApplyNonBattleNode(nodeId, out s_originalStatus))
            {
                s_originalError = true;
                TryNotifyEvent("warning", "事件执行失败", s_originalStatus ?? "无法执行", 4000);
            }
            else
            {
                s_originalError = false;
                s_runState.AdvanceMapAfterNode(node.Id);
                s_focusedIndex = 0;
                s_mapWindowStart = 0;
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_phase = RogueRunPhase.Hub;
                s_originalOpen = true;
                s_autoSaveRequested = true;
                TryNotifyEvent("success", node.Title, s_originalStatus ?? "已领取事件奖励", 5200);
            }
            TryPlayUiSound(s_originalError ? 4 : 2);
            Render();
            return RogueCommandOutcome.None;
        }
        return LaunchBattleNode(node, gameRunning, inBattle);
    }

    private static RogueCommandOutcome LaunchBattleNode(RogueEventNode node, bool gameRunning, bool inBattle)
    {
        if (!gameRunning || inBattle)
        {
            s_originalError = true;
            s_originalStatus = !gameRunning ? "原版游戏尚未运行，无法进入遭遇战。" : "原版正在战斗中，请先结束当前战斗。";
            TryPlayUiSound(4);
            Render();
            return RogueCommandOutcome.None;
        }
        if (node.EnemyGroups == null || node.EnemyGroups.Length == 0)
        {
            s_originalError = true;
            s_originalStatus = $"事件节点「{node.Title}」没有有效的原版敌群配置。";
            TryPlayUiSound(4);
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
                    TryPlayUiSound(4);
                    Render();
                    return RogueCommandOutcome.None;
                }
            }
        }
        catch { }
        var (chipPlayerMult, chipEnemyMult, chipArmorPenMult) = s_runState.ComputeBattleChipModifiers(s_originalSnapshot);
        var plan = new RogueBattlePlan
        {
            Title = node.Title,
            Groups = node.EnemyGroups,
            BackgroundId = node.BackgroundId,
            BgmId = node.BgmId,
            TargetEnemyHp = node.TargetEnemyHp,
            InitialEnemyHpOverride = node.SavedRemainingHp > 0 ? node.SavedRemainingHp : 0,
            EnemyDamageScale = node.EnemyDamageScale,
            PlayerDamageBoost = node.PlayerDamageBoost,
            ChipPlayerDamageMult = chipPlayerMult,
            ChipEnemyDamageMult = chipEnemyMult,
            ChipArmorPenBonus = chipArmorPenMult,
            TargetEnemyAtk = node.TargetEnemyAtk,
            TargetEnemyDef = node.TargetEnemyDef,
            PreventEnemyFlee = node.Kind == RogueEventKind.BountyBoss,
        };
        if (!RoguelikeBattleBridge.TryStartBattle(plan))
        {
            s_originalError = true;
            s_originalStatus = "遇敌队列正忙，或原版战斗场景尚未安装。";
            TryPlayUiSound(4);
            Render();
            return RogueCommandOutcome.None;
        }
        s_lastBattleLost = false;
        s_runState.SetActiveBattleNode(node);
        s_originalError = false;
        s_originalStatus = $"已出击：{node.Title}";
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        TryPlayUiSound(3);
        HideOverlay();
        try { UiBridge.mm3_ui_show_toast("info", "肉鸽事件", node.Title, 6000); }
        catch (Exception ex) { GameLogger.Warn("ROGUELIKE", "肉鸽事件提示失败：" + ex.Message); }
        string groupsText = string.Join(",", node.EnemyGroups.Select(g => $"{g[0]}x{g[1]}"));
        GameLogger.Info("ROGUELIKE", $"肉鸽事件开战登记：id={node.Id}, title={node.Title}, groups=[{groupsText}], bg={node.BackgroundId}, bgm={node.BgmId}");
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
        int f = s_autoBootFrames;
        int ft = RoguelikeBattleBridge.FieldTickCount;
        int nextPct = ft >= 2 ? 90 : Math.Min(82, 12 + f / 10);
        int nextStep = ft >= 2 ? 3 : f > 120 ? 2 : 1;
        string nextText = nextStep switch
        {
            1 => "1/4 正在后台载入肉鸽专属存档...",
            2 => "2/4 正在初始化原生游戏大世界与角色内存...",
            3 => "3/4 正在同步主角等级、技能与战车状态...",
            _ => "4/4 准备完成，即将展开远征终端！",
        };
        bool progressChanged = nextStep != Volatile.Read(ref s_autoBootStepIndex)
            || nextPct / 5 != Volatile.Read(ref s_autoBootLastPct) / 5;
        Volatile.Write(ref s_autoBootLastPct, nextPct);
        Volatile.Write(ref s_autoBootStepIndex, nextStep);
        Volatile.Write(ref s_autoBootStepText, nextText);
        if (progressChanged && s_overlayOpen)
            Render();

        if (ft >= 3)
        {
            Volatile.Write(ref s_autoBootLastPct, 100);
            Volatile.Write(ref s_autoBootStepIndex, 4);
            Volatile.Write(ref s_autoBootStepText, "4/4 准备完成，正在展开远征终端！");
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
                int bountyPayout = 0;
                if (clearedNode.BountyRewardGold > 0)
                {
                    int payout = (int)Math.Round(clearedNode.BountyRewardGold * (double)s_runState.EffectiveGoldMultiplier);
                    if (RoguelikeOriginalNative.TryAddGold(payout, out _))
                    {
                        bountyPayout = payout;
                        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                    }
                }
                s_runState.RecordBattleVictory(clearedNode, bountyPayout);
                string chipRecoveryNote = ApplyPostBattleChipRecovery();
                s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                s_runState.GeneratePostBattleRewards(clearedNode, s_originalSnapshot);
                bool isFinalClear = clearedNode.Kind == RogueEventKind.BountyBoss
                    && s_runState.Stage == RoguelikeRunState.MaxStages;
                byte[]? liveRam = null;
                try { liveRam = NTRModern.WanHooks.MainRam; } catch { }
                if (liveRam != null && liveRam.Length >= 0x400000)
                {
                    if (RoguelikeOriginalNative.AutoRecycleScrapToGold(liveRam, out string scrapNote) > 0)
                    {
                        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
                        chipRecoveryNote = string.IsNullOrWhiteSpace(chipRecoveryNote)
                            ? scrapNote
                            : $"{chipRecoveryNote} · {scrapNote}";
                        TryNotifyEvent("success", "废铁自动回收", scrapNote, 4500);
                    }
                }
                s_runState.CreatePostBattleReport(clearedNode, bountyPayout, chipRecoveryNote, isFinalClear, s_originalSnapshot);
                s_focusedIndex = 0;
                if (isFinalClear)
                {
                    s_runState.MarkFinalVictory();
                    s_phase = RogueRunPhase.Victory;
                    s_autoSaveRequested = true;
                }
                else
                {
                    s_phase = RogueRunPhase.PostBattleEvent;
                }
                s_originalTab = "run";
                s_originalOpen = true;
                string baseStatus = bountyPayout > 0
                    ? (clearedNode.Kind == RogueEventKind.BountyBoss
                        ? $"赏金首击破：{plan.Title} · 猎人公会核销悬赏 +{bountyPayout} G！"
                        : $"战斗胜利：{plan.Title} · 远征赏金 +{bountyPayout} G")
                    : $"战斗胜利：{plan.Title}";
                s_originalStatus = baseStatus + (chipRecoveryNote.Length > 0 ? " · " + chipRecoveryNote : "");
                s_originalError = false;
            }
            else
            {
                bool bossFled = !won
                    && capture.PartyAlive > 0
                    && capture.EnemyAlive > 0
                    && s_runState.ActiveBattleNode is { Kind: RogueEventKind.BountyBoss }
                    && capture.LeadEnemyRemainingHp > 0;
                if (bossFled)
                {
                    var fledNode = s_runState.ActiveBattleNode!;
                    var updated = s_runState.SaveBossRemainingHp(fledNode.Id, capture.LeadEnemyRemainingHp);
                    s_runState.SetActiveBattleNode(null);
                    s_lastBattleLost = false;
                    s_lastFailedNode = null;
                    s_defeatReloadRequested = false;
                    s_phase = RogueRunPhase.Hub;
                    s_originalTab = "run";
                    s_originalOpen = true;
                    s_originalError = false;
                    s_autoSaveRequested = true;
                    int remHp = updated?.SavedRemainingHp ?? capture.LeadEnemyRemainingHp;
                    s_originalStatus = $"赏金首负伤逃遁！已锁定残余血量（剩 {remHp} HP），可直接追击再战将其彻底击破！";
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
            }
            GameLogger.Info("ROGUELIKE", $"原版约战结束：win={won}, title={plan.Title}, enemyAlive={capture.EnemyAlive}/{capture.EnemyTotal}, partyAlive={capture.PartyAlive}/{capture.PartyTotal}");
            s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
            if (s_originalOpen && !s_defeatReloadRequested) ReopenOverlay();
            return;
        }
        if (RoguelikeBattleBridge.HasActivePlan && !s_originalOpen)
            RoguelikeBattleBridge.ResetActive();
    }

    private static string ApplyCompoundPouchInterest()
    {
        if (!s_runState.HasChip("compound_pouch")) return "";
        if (s_compoundPouchStage == s_runState.Stage) return "";
        byte[]? ram = NTRModern.WanHooks.MainRam;
        if (ram == null || ram.Length < 0x400000) return "";
        var snap = RoguelikeOriginalNative.Snapshot();
        if (!snap.Connected || snap.Gold <= 0) return "";
        int interest = Math.Clamp((int)Math.Round(snap.Gold * 0.12), 10, 400);
        if (!RoguelikeOriginalNative.TryAddGold(ram, interest, out _)) return "";
        s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        s_compoundPouchStage = s_runState.Stage;
        return $"复利赏金袋利息 +{interest} G";
    }

    private static string ApplyPostBattleChipRecovery()
    {
        byte[]? ram = NTRModern.WanHooks.MainRam;
        if (ram == null || ram.Length < 0x400000) return "";
        var notes = new List<string>();
        if (s_runState.HasChip("medic_drone"))
        {
            string n = RoguelikeOriginalNative.ApplyPostBattleChipRecovery(ram, true, 35, true, false, 0, 0);
            if (!string.IsNullOrWhiteSpace(n)) notes.Add(n);
        }
        if (s_runState.HasChip("tactical_visor"))
        {
            string n = RoguelikeOriginalNative.ApplyPostBattleChipRecovery(ram, true, 25, false, false, 0, 0);
            if (!string.IsNullOrWhiteSpace(n)) notes.Add(n);
        }
        if (s_runState.HasChip("barrel_coolant"))
        {
            string n = RoguelikeOriginalNative.ApplyPostBattleChipRecovery(ram, false, 0, false, true, 35, 50);
            if (!string.IsNullOrWhiteSpace(n)) notes.Add(n);
        }
        if (s_runState.HasChip("supply_magnet"))
        {
            if (RoguelikeOriginalNative.TryGrantItem(ram, 29, 2, out string n))
                notes.Add("空投信标：" + (string.IsNullOrWhiteSpace(n) ? "恢复补给已投放" : n));
            else if (RoguelikeOriginalNative.TryAddGold(ram, 100, out _))
                notes.Add("空投信标：补给已满，折算 +100 G");
        }
        if (notes.Count > 0) s_originalSnapshot = RoguelikeOriginalNative.Snapshot();
        return string.Join(" · ", notes);
    }
}
