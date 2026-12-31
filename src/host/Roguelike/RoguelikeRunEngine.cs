using MetalMax3.NativeGame;

namespace MetalMax3.Roguelike;

internal enum RogueEventKind
{
    Battle,
    EliteBattle,
    BountyBoss,
    RecruitAlly,
    SupplyCache,
    AcquireVehicle,
    RecruitPochy,
    WastelandEncounter,
    Shop,
    SupplyStation,
}

internal sealed record RogueMapNode(
    string Id,
    int Floor,
    int Lane,
    RogueEventNode Event,
    List<string> NextIds);

internal sealed class RoguePostBattleReport
{
    public string DefeatedTitle { get; set; } = "";
    public int Stage { get; set; }
    public int BountyPayout { get; set; }
    public bool IsBossClear { get; set; }
    public string RecoveryNote { get; set; } = "";
    public RogueEventNode? SpecialEvent { get; set; }
    public bool SpecialEventClaimed { get; set; }
    public string SpecialEventNote { get; set; } = "";
}

internal sealed record RogueEventNode(
    string Id,
    RogueEventKind Kind,
    string Title,
    string Description,
    int[][]? EnemyGroups,
    byte BackgroundId,
    byte? BgmId,
    int BonusGold,
    (int ItemId, int Qty)[]? DirectItems,
    int RecruitRecord = -1,
    bool IsPreBossSupply = false,
    int VehicleRecord = -1,
    int TargetEnemyHp = 0,
    float EnemyDamageScale = 1.0f,
    int LeadMonsterId = 0,
    float PlayerDamageBoost = 1.0f,
    float TargetEnemyAtk = 0f,
    float TargetEnemyDef = 0f,
    int BountyRewardGold = 0,
    string? ChoiceEncounterId = null,
    int SavedRemainingHp = 0);

internal sealed record RogueRewardOption(
    string Id,
    string Title,
    string Description,
    int Gold,
    int PartyExp,
    bool FullHeal,
    (int ItemId, int Qty)[] Items,
    int LevelGain = 0,
    bool RepairVehicles = false,
    (int ItemId, int Qty)[]? VehicleItems = null,
    string? ChipId = null,
    bool FreeWeaponStarUp = false);

internal sealed class RogueShopOffer
{
    public string Id { get; init; } = "";
    public int ItemId { get; init; }
    public int Qty { get; init; } = 1;
    public int Price { get; init; }
    public bool Sold { get; set; }
    public bool IsVehiclePart { get; init; }
}

internal sealed class RogueRunSaveSnapshot
{
    public int Stage { get; set; } = 1;
    public int ClearedBattles { get; set; }
    public bool Victory { get; set; }
    public bool ClaimedStageSupport { get; set; }
    public bool ClaimedPreBossSupply { get; set; }
    public bool StarterApplied { get; set; }
    public string SelectedStarterId { get; set; } = "";
    public string Phase { get; set; } = "Hub";
    public List<RogueEventNode> CurrentNodes { get; set; } = [];
    public List<RogueRewardOptionDto> PendingRewards { get; set; } = [];
    public List<RogueShopOffer> ShopOffers { get; set; } = [];
    public List<int> SeenBounties { get; set; } = [];
    public List<int> SeenMonsters { get; set; } = [];
    public List<string> ActiveChipIds { get; set; } = [];
    public string CurrentMutatorId { get; set; } = "clear";
    public string SavedAt { get; set; } = "";
    public string Summary { get; set; } = "";
    public string DifficultyId { get; set; } = "hunter";
    public string StarterProfileId { get; set; } = "mm3_hunter";
    public string? ActiveChoiceEncounterId { get; set; }
    public List<string> DefeatedBounties { get; set; } = [];
    public int TotalGoldEarned { get; set; }
    public int ChoicesResolved { get; set; }
    public int SpireAct { get; set; }
    public List<RogueMapNode> MapNodes { get; set; } = [];
    public string? CurrentMapNodeId { get; set; }
    public List<string> VisitedMapNodeIds { get; set; } = [];
}

internal sealed class RogueRewardOptionDto
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int Gold { get; set; }
    public int PartyExp { get; set; }
    public bool FullHeal { get; set; }
    public List<int[]> Items { get; set; } = [];
    public int LevelGain { get; set; }
    public bool RepairVehicles { get; set; }
    public List<int[]> VehicleItems { get; set; } = [];
    public string? ChipId { get; set; }
    public bool FreeWeaponStarUp { get; set; }
}

internal sealed class RogueEncounterHistoryDto
{
    public List<int> RecentBounties { get; set; } = [];
    public List<int> RecentMonsters { get; set; } = [];
    public List<int> RecentVehicles { get; set; } = [];
}

/// <summary>
/// 数据驱动肉鸽远征状态机：
/// - 战车获得顺序随机、队友招募职业随机、常规/精英战随机怪物与随机战场背景；
/// - 赏金首保留原版专属背景；
/// - 装备与补给按当前编队职业与是否拥有随行犬严格过滤；
/// - 内置随进度递增的装备交易商店（购买后空槽自动穿戴）。
/// </summary>
internal sealed class RoguelikeRunState
{
    internal const int MaxStages = 15;
    internal const int MaxChips = 4;

    private readonly Random _rng = new();
    private readonly HashSet<int> _seenBounties = [];
    private readonly HashSet<int> _seenMonsters = [];
    private readonly HashSet<string> _seenEncounters = [];
    private static readonly object s_historyLock = new();
    private static readonly HashSet<int> s_recentVehicles = [];
    private static readonly HashSet<int> s_recentBounties = [];
    private static readonly HashSet<int> s_recentMonsters = [];
    private static string? s_historyFilePath;

    /// <summary>配置跨局遇敌去重持久化文件路径；传 null 表示仅内存模式（用于隔离单测）。</summary>
    internal static void ConfigureHistoryPath(string? path, bool loadExisting = true)
    {
        lock (s_historyLock)
        {
            s_historyFilePath = string.IsNullOrWhiteSpace(path) ? null : path;
            if (!loadExisting || string.IsNullOrWhiteSpace(s_historyFilePath) || !File.Exists(s_historyFilePath))
                return;
            try
            {
                string json = File.ReadAllText(s_historyFilePath);
                var dto = System.Text.Json.JsonSerializer.Deserialize<RogueEncounterHistoryDto>(json);
                if (dto == null) return;
                s_recentBounties.Clear();
                foreach (int id in dto.RecentBounties ?? []) s_recentBounties.Add(id);
                s_recentMonsters.Clear();
                foreach (int id in dto.RecentMonsters ?? []) s_recentMonsters.Add(id);
                s_recentVehicles.Clear();
                foreach (int id in dto.RecentVehicles ?? []) s_recentVehicles.Add(id);
            }
            catch (Exception ex)
            {
                GameLogger.Warn("ROGUELIKE", "读取跨局遇敌历史失败：" + ex.Message);
            }
        }
    }

    internal static void ClearPersistentHistory(bool deleteFile = false)
    {
        lock (s_historyLock)
        {
            s_recentBounties.Clear();
            s_recentMonsters.Clear();
            s_recentVehicles.Clear();
            if (deleteFile && !string.IsNullOrWhiteSpace(s_historyFilePath) && File.Exists(s_historyFilePath))
            {
                try { File.Delete(s_historyFilePath); } catch { }
            }
        }
    }

    private static void SaveEncounterHistoryLocked()
    {
        if (string.IsNullOrWhiteSpace(s_historyFilePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(s_historyFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var dto = new RogueEncounterHistoryDto
            {
                RecentBounties = s_recentBounties.ToList(),
                RecentMonsters = s_recentMonsters.ToList(),
                RecentVehicles = s_recentVehicles.ToList(),
            };
            string json = System.Text.Json.JsonSerializer.Serialize(
                dto, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(s_historyFilePath, json);
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", "写入跨局遇敌历史失败：" + ex.Message);
        }
    }
    private static readonly Lazy<HashSet<int>> s_bountyLeadMonsterIds = new(() =>
    {
        var leads = new HashSet<int>();
        foreach (var b in NativeEncounterCatalog.ListBounties())
        {
            var form = NativeEncounterCatalog.GetFormation(b.FormationId);
            if (form == null) continue;
            foreach (var e in form.Enemies)
            {
                if (e.MonsterId is < 1 or > RoguelikeOriginalData.MaxNativeBattleMonsterId || e.Count <= 0) continue;
                leads.Add(e.MonsterId);
                break;
            }
        }
        return leads;
    });
    private byte _lastBackgroundId = 255;
    private bool? _lastUtilityWasCUnit;
    private bool _endlessUnlocked;

    internal int Stage { get; private set; } = 1;
    internal int ClearedBattles { get; private set; }
    internal bool Victory { get; private set; }
    internal bool ClaimedStageSupport { get; private set; }
    internal bool ClaimedPreBossSupply { get; private set; }
    internal List<RogueEventNode> CurrentNodes { get; } = [];
    internal List<RogueRewardOption> PendingRewards { get; } = [];
    internal List<RogueShopOffer> ShopOffers { get; } = [];
    internal List<RogueStarterKit> CurrentStarterChoices { get; } = [];
    internal List<string> ActiveChipIds { get; } = [];
    internal RogueStageMutator CurrentMutator { get; private set; } = RogueStageMutators.All[0];
    internal RogueEventNode? ActiveBattleNode { get; private set; }
    internal string DifficultyId { get; private set; } = "hunter";
    internal RogueDifficultyDef CurrentDifficulty => RogueDifficulties.Find(DifficultyId);
    internal string StarterProfileId { get; private set; } = "mm3_hunter";
    internal RogueStarterProfile CurrentStarterProfile => RogueStarterProfiles.Find(StarterProfileId);
    internal int EffectiveMaxChips => CurrentDifficulty.MaxChips;
    internal string? ActiveChoiceEncounterId { get; private set; }
    internal List<string> DefeatedBounties { get; } = [];
    internal int TotalGoldEarned { get; private set; }
    internal int ChoicesResolved { get; private set; }
    internal int SpireAct { get; private set; }
    internal List<RogueMapNode> MapNodes { get; } = [];
    internal string? CurrentMapNodeId { get; private set; }
    internal List<string> VisitedMapNodeIds { get; } = [];
    internal RoguePostBattleReport? PostBattleReport { get; private set; }
    internal string? ActiveSupplyNodeId { get; private set; }
    internal HashSet<string> UsedSupplyOptions { get; } = new(StringComparer.Ordinal);

    internal int CurrentActIndex => Math.Max(0, (Stage - 1) / MaxStages);
    internal int CurrentActFloor => ((Stage - 1) % MaxStages) + 1;

    internal void Reset(bool preserveDifficulty = false)
    {
        if (!preserveDifficulty)
        {
            DifficultyId = "hunter";
            StarterProfileId = "mm3_hunter";
        }
        _endlessUnlocked = false;
        Stage = 1;
        ClearedBattles = 0;
        Victory = false;
        ClaimedStageSupport = false;
        ClaimedPreBossSupply = false;
        CurrentNodes.Clear();
        PendingRewards.Clear();
        ShopOffers.Clear();
        ActiveChipIds.Clear();
        CurrentMutator = RogueStageMutators.All[0];
        ActiveBattleNode = null;
        _seenBounties.Clear();
        _seenMonsters.Clear();
        _lastBackgroundId = 255;
        _lastUtilityWasCUnit = null;
        ActiveChoiceEncounterId = null;
        DefeatedBounties.Clear();
        TotalGoldEarned = 0;
        ChoicesResolved = 0;
        SpireAct = 0;
        MapNodes.Clear();
        CurrentMapNodeId = null;
        VisitedMapNodeIds.Clear();
        PostBattleReport = null;
        ActiveSupplyNodeId = null;
        UsedSupplyOptions.Clear();
        _seenEncounters.Clear();
        RollStarterChoices();
    }

    internal void SetDifficulty(string? id) => DifficultyId = RogueDifficulties.Find(id).Id;

    internal void SetStarterProfile(string? id) => StarterProfileId = RogueStarterProfiles.Find(id).Id;

    internal bool HasChip(string id)
        => ActiveChipIds.Any(x => string.Equals(x, id, StringComparison.Ordinal));

    internal bool TryAddChip(string id, out string note)
    {
        var chip = RogueTacticalChips.Find(id);
        if (chip == null) { note = $"未知战术芯片：{id}"; return false; }
        if (HasChip(chip.Id)) { note = $"战术芯片「{chip.Title}」已装配，不能重复获取。"; return false; }
        if (ActiveChipIds.Count >= EffectiveMaxChips) { note = $"BS 战术芯片槽已满（最多 {EffectiveMaxChips} 枚）。"; return false; }
        ActiveChipIds.Add(chip.Id);
        note = $"已装配 BS 战术芯片「{chip.Title}」[{chip.Archetype}流派]";
        return true;
    }

    internal int EffectiveShopDiscountPct
        => Math.Clamp(CurrentMutator.ShopDiscountPct + (HasChip("guild_vip") ? 15 : 0), 0, 50);
    internal bool EffectiveFreeShopReroll
        => CurrentMutator.FreeShopReroll || HasChip("guild_vip");
    internal float EffectiveGoldMultiplier
        => CurrentMutator.GoldMultiplier * CurrentDifficulty.GoldMult * (HasChip("scrap_arm") ? 1.35f : 1.0f);
    internal int EffectiveExtraTrainLevels
        => CurrentMutator.ExtraTrainLevels + (HasChip("berserk_beacon") ? 1 : 0);
    internal float EffectiveSalvageMultiplier
        => HasChip("salvage_master") ? 1.35f : 1.0f;
    internal float EffectiveModCostMultiplier
        => HasChip("light_alloy_proto") ? 0.5f : 1.0f;

    internal (float PlayerMult, float EnemyMult, float ArmorPenMult) ComputeBattleChipModifiers(RogueOriginalSnapshot? snap)
    {
        float p = 1.0f, e = 1.0f, pen = 1.0f;
        int vehCount = snap?.Vehicles.Count ?? 0;
        bool anyLowHp = snap?.Humans.Any(h => h.Active && h.MaxHp > 0 && h.Hp * 2 <= h.MaxHp) == true;
        if (HasChip("exo_frame") && vehCount == 0) { p *= 1.40f; e *= 0.75f; }
        if (HasChip("adrenaline_core") && (vehCount == 0 || anyLowHp)) p *= 1.28f;
        if (HasChip("iron_boots")) e *= 0.82f;
        if (HasChip("martial_focus")) { p *= 1.20f; pen *= 1.25f; }
        if (HasChip("twin_fire_bus") && vehCount >= 2) p *= 1.25f;
        if (HasChip("overpressure_feed") && vehCount >= 1) p *= 1.22f;
        if (HasChip("reactive_armor") && vehCount >= 1) e *= 0.80f;
        if (HasChip("berserk_beacon")) { p *= 1.25f; e *= 1.25f; }
        if (HasChip("tactical_visor")) pen *= 1.25f;
        if (HasChip("veteran_crest")) { p *= 1.15f; e *= 0.90f; }
        return (p, e, pen);
    }

    internal void RollStarterChoices()
    {
        CurrentStarterChoices.Clear();
        var all = RogueStarterKits.All;
        var combatPool = all.Where(k => k.Archetype is "猎人" or "格斗" or "爆破").ToList();
        var specialPool = all.Where(k => k.Archetype is "战车" or "同伴").ToList();
        var wildPool = all.Where(k => k.Archetype == "奇遇" || k.StarterVehicleRecord >= 0 || k.StarterRecruitClassId >= 0).ToList();

        if (combatPool.Count > 0) CurrentStarterChoices.Add(combatPool[_rng.Next(combatPool.Count)]);
        if (specialPool.Count > 0)
        {
            var pick = specialPool.Where(k => CurrentStarterChoices.All(c => c.Id != k.Id)).ToList();
            if (pick.Count > 0) CurrentStarterChoices.Add(pick[_rng.Next(pick.Count)]);
        }
        if (wildPool.Count > 0)
        {
            var pick = wildPool.Where(k => CurrentStarterChoices.All(c => c.Id != k.Id)).ToList();
            if (pick.Count > 0) CurrentStarterChoices.Add(pick[_rng.Next(pick.Count)]);
        }
        foreach (var k in all.OrderBy(_ => _rng.Next()))
        {
            if (CurrentStarterChoices.Count >= 3) break;
            if (CurrentStarterChoices.All(c => c.Id != k.Id)) CurrentStarterChoices.Add(k);
        }
    }

    internal void RollMutatorForStage()
    {
        CurrentMutator = Stage <= 1
            ? RogueStageMutators.All[0]
            : RogueStageMutators.All[_rng.Next(RogueStageMutators.All.Count)];
    }

    internal void SetActiveBattleNode(RogueEventNode? node) => ActiveBattleNode = node;

    internal void MarkFinalVictory()
    {
        Victory = true;
        CurrentNodes.Clear();
    }

    internal RogueEventNode? SaveBossRemainingHp(string nodeId, int remainingHp)
    {
        int index = CurrentNodes.FindIndex(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (index < 0 || remainingHp <= 0) return null;
        var node = CurrentNodes[index];
        int nextHp = node.SavedRemainingHp > 0
            ? Math.Min(node.SavedRemainingHp, remainingHp)
            : Math.Min(node.TargetEnemyHp > 0 ? node.TargetEnemyHp : remainingHp, remainingHp);
        var updated = node with { SavedRemainingHp = Math.Max(1, nextHp) };
        CurrentNodes[index] = updated;
        return updated;
    }

    internal void ContinueEndless()
    {
        bool wasFinalVictory = Victory;
        Victory = false;
        _endlessUnlocked = true;
        if (wasFinalVictory && PendingRewards.Count > 0) return;
        Stage++;
        ClaimedStageSupport = false;
        ClaimedPreBossSupply = false;
        ActiveBattleNode = null;
        PendingRewards.Clear();
    }

    internal RogueRunSaveSnapshot ExportSaveSnapshot(
        RogueOriginalSnapshot? snap,
        RogueRunPhase phase,
        bool starterApplied,
        string selectedStarterId)
    {
        var lead = snap?.Humans.FirstOrDefault(h => h.Active && h.PartySlot == 0);
        string floorText = Stage > MaxStages ? $"无尽 第 {Stage} 层" : $"第 {Stage}/{MaxStages} 层";
        int vehCount = snap?.Vehicles.Count ?? 0;
        int gold = snap?.Gold ?? 0;
        string lvText = lead != null ? $"主角 Lv.{lead.Level}" : "队伍准备中";
        return new RogueRunSaveSnapshot
        {
            Stage = Stage,
            ClearedBattles = ClearedBattles,
            Victory = Victory,
            ClaimedStageSupport = ClaimedStageSupport,
            ClaimedPreBossSupply = ClaimedPreBossSupply,
            StarterApplied = starterApplied,
            SelectedStarterId = selectedStarterId,
            Phase = phase.ToString(),
            CurrentNodes = CurrentNodes.ToList(),
            PendingRewards = PendingRewards.Select(r => new RogueRewardOptionDto
            {
                Id = r.Id,
                Title = r.Title,
                Description = r.Description,
                Gold = r.Gold,
                PartyExp = r.PartyExp,
                FullHeal = r.FullHeal,
                Items = r.Items.Select(x => new[] { x.ItemId, x.Qty }).ToList(),
                LevelGain = r.LevelGain,
                RepairVehicles = r.RepairVehicles,
                VehicleItems = (r.VehicleItems ?? []).Select(x => new[] { x.ItemId, x.Qty }).ToList(),
                ChipId = r.ChipId,
                FreeWeaponStarUp = r.FreeWeaponStarUp,
            }).ToList(),
            ShopOffers = ShopOffers.ToList(),
            SeenBounties = _seenBounties.ToList(),
            SeenMonsters = _seenMonsters.ToList(),
            ActiveChipIds = ActiveChipIds.ToList(),
            CurrentMutatorId = CurrentMutator.Id,
            SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Summary = $"[{CurrentDifficulty.Title}] {floorText} · {lvText} · 战车 {vehCount} 台 · {gold} G",
            DifficultyId = DifficultyId,
            StarterProfileId = StarterProfileId,
            ActiveChoiceEncounterId = ActiveChoiceEncounterId,
            DefeatedBounties = DefeatedBounties.ToList(),
            TotalGoldEarned = TotalGoldEarned,
            ChoicesResolved = ChoicesResolved,
            SpireAct = SpireAct,
            MapNodes = MapNodes.ToList(),
            CurrentMapNodeId = CurrentMapNodeId,
            VisitedMapNodeIds = VisitedMapNodeIds.ToList(),
        };
    }

    internal void ImportSaveSnapshot(RogueRunSaveSnapshot data)
    {
        Stage = Math.Max(1, data.Stage);
        ClearedBattles = Math.Max(0, data.ClearedBattles);
        Victory = data.Victory;
        ClaimedStageSupport = data.ClaimedStageSupport;
        ClaimedPreBossSupply = data.ClaimedPreBossSupply;
        CurrentNodes.Clear();
        CurrentNodes.AddRange(data.CurrentNodes);
        PendingRewards.Clear();
        foreach (var r in data.PendingRewards)
        {
            PendingRewards.Add(new RogueRewardOption(
                r.Id,
                r.Title,
                r.Description,
                r.Gold,
                r.PartyExp,
                r.FullHeal,
                r.Items.Where(x => x.Length >= 2).Select(x => (x[0], x[1])).ToArray(),
                r.LevelGain,
                r.RepairVehicles,
                r.VehicleItems.Count > 0 ? r.VehicleItems.Where(x => x.Length >= 2).Select(x => (x[0], x[1])).ToArray() : null,
                r.ChipId,
                r.FreeWeaponStarUp));
        }
        ShopOffers.Clear();
        ShopOffers.AddRange(data.ShopOffers);
        _seenBounties.Clear();
        foreach (int id in data.SeenBounties) _seenBounties.Add(id);
        _seenMonsters.Clear();
        foreach (int id in data.SeenMonsters) _seenMonsters.Add(id);
        ActiveChipIds.Clear();
        foreach (string chipId in data.ActiveChipIds ?? []) ActiveChipIds.Add(chipId);
        CurrentMutator = RogueStageMutators.Find(data.CurrentMutatorId);
        ActiveBattleNode = null;
        SetDifficulty(data.DifficultyId);
        SetStarterProfile(data.StarterProfileId);
        ActiveChoiceEncounterId = string.IsNullOrWhiteSpace(data.ActiveChoiceEncounterId)
            ? null
            : data.ActiveChoiceEncounterId;
        DefeatedBounties.Clear();
        DefeatedBounties.AddRange(data.DefeatedBounties ?? []);
        TotalGoldEarned = Math.Max(0, data.TotalGoldEarned);
        ChoicesResolved = Math.Max(0, data.ChoicesResolved);
        SpireAct = Math.Max(0, data.SpireAct);
        MapNodes.Clear();
        if (data.MapNodes != null) MapNodes.AddRange(data.MapNodes);
        CurrentMapNodeId = string.IsNullOrWhiteSpace(data.CurrentMapNodeId) ? null : data.CurrentMapNodeId;
        VisitedMapNodeIds.Clear();
        if (data.VisitedMapNodeIds != null) VisitedMapNodeIds.AddRange(data.VisitedMapNodeIds);
        PostBattleReport = null;
        _seenEncounters.Clear();
    }

    private RogueVehiclePartDef? PickCompatibleVehicleWeapon(int stage, RogueOriginalSnapshot? snap)
    {
        if (snap == null || snap.Vehicles.Count == 0) return null;
        var allowedCats = new HashSet<int>();
        foreach (var v in snap.Vehicles)
        {
            foreach (int hole in RoguelikeOriginalData.VehicleChassisHoles(v.Record))
            {
                if (hole == 1) allowedCats.Add(14);
                else if (hole == 2) allowedCats.Add(15);
                else if (hole == 3) allowedCats.Add(16);
            }
        }
        int spareLoad = 0;
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
                spareLoad = RoguelikeOriginalNative.GetMaxVehicleSpareLoad(ram);
        }
        catch { }
        if (spareLoad <= 0) spareLoad = snap.Vehicles.Max(v => v.MaxSp);

        var pool = RoguelikeOriginalData.VehicleParts
            .Where(p => allowedCats.Contains(p.Cat) && p.Atk > 0)
            .ToList();
        if (pool.Count == 0) return null;
        var loadSafe = pool.Where(p => p.Weight <= Math.Max(80, spareLoad - 60)).ToList();
        if (loadSafe.Count > 0) pool = loadSafe;

        var tiered = pool.Where(p => stage switch
        {
            <= 2 => p.Price <= 2200,
            <= 5 => p.Price is >= 1000 and <= 8000,
            _ => p.Price >= 2500,
        }).ToList();
        if (tiered.Count == 0) tiered = pool;
        return tiered[_rng.Next(tiered.Count)];
    }

    private RogueVehiclePartDef? PickTieredVehicleEngine(int stage)
    {
        int curMaxLoad = 0;
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram != null && ram.Length >= 0x400000)
                curMaxLoad = RoguelikeOriginalNative.GetMaxVehicleEngineLoad(ram);
        }
        catch { }
        var pool = RoguelikeOriginalData.VehicleParts.Where(p => p.Cat == 12 && p.Atk > 0).ToList();
        if (pool.Count == 0) return null;
        var upgrades = pool.Where(p => p.Atk > curMaxLoad && p.Atk <= Math.Max(1800, curMaxLoad + 2200)).ToList();
        if (upgrades.Count > 0) return upgrades[_rng.Next(upgrades.Count)];
        var tiered = pool.Where(p => stage switch
        {
            <= 2 => p.Atk <= 1500,
            <= 5 => p.Atk is >= 1000 and <= 3500,
            _ => p.Atk >= 2500,
        }).ToList();
        if (tiered.Count == 0) tiered = pool;
        return tiered[_rng.Next(tiered.Count)];
    }

    internal bool TryRerollShop(byte[] ram, RogueOriginalSnapshot? snap, out string note)
    {
        int cost = EffectiveFreeShopReroll ? 0 : Math.Max(0, RoguelikeConfig.Current.Economy.ShopRerollCost);
        if (cost > 0)
        {
            uint gold = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4));
            if (gold < (uint)cost)
            {
                note = $"资金不足（刷新货架需要 {cost} G）";
                return false;
            }
            if (!RoguelikeOriginalNative.TryAddGold(ram, -cost, out _))
            {
                note = "扣款失败";
                return false;
            }
        }
        GenerateShopOffers(snap);
        note = cost == 0
            ? (CurrentMutator.FreeShopReroll ? "废土顺风 · 已免费刷新货架" : "猎人公会金卡 · 已免费刷新货架")
            : $"已刷新货架（-{cost} G）";
        return true;
    }

    internal static string? ResolveMonsterPortraitPath(int monsterId)
    {
        if (monsterId <= 0) return null;
        string path = Path.Combine(AppContext.BaseDirectory, "data", "roguelike", "monsters", $"{monsterId}.png");
        return File.Exists(path) ? path : null;
    }

    internal byte PickRandomBackgroundId()
    {
        var bgs = NativeEncounterCatalog.ListBackgrounds();
        if (bgs.Length == 0) return 0;
        for (int tries = 0; tries < 8; tries++)
        {
            int id = bgs[_rng.Next(bgs.Length)].Id;
            if (id is >= 0 and <= 255 && (byte)id != _lastBackgroundId)
            {
                _lastBackgroundId = (byte)id;
                return _lastBackgroundId;
            }
        }
        int fallback = bgs[_rng.Next(bgs.Length)].Id;
        _lastBackgroundId = (byte)Math.Clamp(fallback, 0, 255);
        return _lastBackgroundId;
    }

    private static readonly int[] s_defaultNormalHpByStage = [180, 280, 420, 600, 850, 1150];
    private static readonly int[] s_defaultBossHpByStage = [400, 650, 900, 1300, 1800, 2400];
    private static readonly float[] s_defaultTargetAtkByStage = [45f, 72f, 105f, 145f, 190f, 240f];
    private static readonly float[] s_defaultTargetDefByStage = [30f, 50f, 78f, 110f, 145f, 185f];

    private static double SafePositive(double value, double fallback)
        => double.IsFinite(value) && value > 0 ? value : fallback;

    private static float SafePositive(float value, float fallback)
        => float.IsFinite(value) && value > 0 ? value : fallback;

    internal static (int TargetHp, float DamageScale, float PlayerBoost, float TargetAtk, float TargetDef) ComputeStageScaling(
        int stage, RogueEventKind kind, int leadMonsterId, int ownedVehicles = 0, string? difficultyId = null)
    {
        int s = Math.Max(1, stage);
        var diff = RogueDifficulties.Find(difficultyId);
        var cfg = RoguelikeConfig.Current.Scaling;
        int[] normalArr = cfg.NormalHpByStage is { Length: > 0 } ? cfg.NormalHpByStage : s_defaultNormalHpByStage;
        int[] bossArr = cfg.BossHpByStage is { Length: > 0 } ? cfg.BossHpByStage : s_defaultBossHpByStage;
        float[] atkArr = cfg.TargetAtkByStage is { Length: > 0 } ? cfg.TargetAtkByStage : s_defaultTargetAtkByStage;
        float[] defArr = cfg.TargetDefByStage is { Length: > 0 } ? cfg.TargetDefByStage : s_defaultTargetDefByStage;
        static int ArrayLastInt(int[] arr) => arr[Math.Clamp(5, 0, arr.Length - 1)];
        static float ArrayLastFloat(float[] arr) => arr[Math.Clamp(5, 0, arr.Length - 1)];
        static int StageValueInt(int[] arr, int st) => arr[Math.Clamp(st - 1, 0, arr.Length - 1)];
        static float StageValueFloat(float[] arr, int st) => arr[Math.Clamp(st - 1, 0, arr.Length - 1)];

        double normHpMid = SafePositive(cfg.EndlessNormalHpGrowthMid, 1.16);
        double normHpLate = SafePositive(cfg.EndlessNormalHpGrowthLate, 1.09);
        double bossHpMid = SafePositive(cfg.EndlessBossHpGrowthMid, 1.18);
        double bossHpLate = SafePositive(cfg.EndlessBossHpGrowthLate, 1.11);
        double normalHpCap = SafePositive(cfg.NormalHpCap, 48000);
        double bossHpCap = SafePositive(cfg.BossHpCap, 60000);
        double eliteHpMult = SafePositive(cfg.EliteHpMult, 1.42);

        // 双轨自适应曲线：徒步基准 HP 与战车编队系数分开计算，后期缓慢线性收束上限，全部数值来自配置。
        int normalBaseHp = ArrayLastInt(normalArr);
        int normalHp;
        if (s <= 6)
            normalHp = StageValueInt(normalArr, s);
        else if (s <= 15)
            normalHp = (int)Math.Round(normalBaseHp * Math.Pow(normHpMid, s - 6));
        else
            normalHp = (int)Math.Clamp(Math.Round(normalBaseHp * Math.Pow(normHpMid, 9) * Math.Pow(normHpLate, s - 15)), (double)normalBaseHp, normalHpCap);
        int bossBaseHp = ArrayLastInt(bossArr);
        int bossHp;
        if (s <= 6)
            bossHp = StageValueInt(bossArr, s);
        else if (s <= 15)
            bossHp = (int)Math.Round(bossBaseHp * Math.Pow(bossHpMid, s - 6));
        else
            bossHp = (int)Math.Clamp(Math.Round(bossBaseHp * Math.Pow(bossHpMid, 9) * Math.Pow(bossHpLate, s - 15)), (double)bossBaseHp, bossHpCap);
        int baseHp = kind switch
        {
            RogueEventKind.BountyBoss => bossHp,
            RogueEventKind.EliteBattle => (int)Math.Round(normalHp * eliteHpMult),
            _ => normalHp,
        };
        double vehSingleEarly = SafePositive(cfg.VehicleHpMultSingleEarly, 1.55);
        double vehSingleLate = SafePositive(cfg.VehicleHpMultSingleLate, 1.62);
        double vehMulti = SafePositive(cfg.VehicleHpMultMulti, 1.75);
        double vehMult = ownedVehicles <= 0 ? 1.0 : (ownedVehicles == 1 ? (s <= 2 ? vehSingleEarly : vehSingleLate) : vehMulti);
        double hpCap = kind == RogueEventKind.BountyBoss ? bossHpCap : normalHpCap;
        int targetHp = (int)Math.Clamp(Math.Round(baseHp * vehMult * diff.EnemyHpMult), 1.0, hpCap);

        float atkStepMid = SafePositive(cfg.EndlessAtkStepMid, 28f);
        float atkStepLate = SafePositive(cfg.EndlessAtkStepLate, 22f);
        float atkCap = SafePositive(cfg.EndlessAtkCap, 1150f);
        float atkBase = ArrayLastFloat(atkArr);
        float targetAtk;
        if (s <= 6)
            targetAtk = StageValueFloat(atkArr, s);
        else if (s <= 15)
            targetAtk = atkBase + (s - 6) * atkStepMid;
        else
            targetAtk = Math.Min(atkCap, atkBase + 9 * atkStepMid + (s - 15) * atkStepLate);

        float defStepMid = SafePositive(cfg.EndlessDefStepMid, 18f);
        float defStepLate = SafePositive(cfg.EndlessDefStepLate, 12f);
        float defCap = SafePositive(cfg.EndlessDefCap, 550f);
        float defBase = ArrayLastFloat(defArr);
        float targetDef;
        if (s <= 6)
            targetDef = StageValueFloat(defArr, s);
        else if (s <= 15)
            targetDef = defBase + (s - 6) * defStepMid;
        else
            targetDef = Math.Min(defCap, defBase + 9 * defStepMid + (s - 15) * defStepLate);

        targetAtk *= diff.EnemyAtkMult;
        var mon = RoguelikeOriginalData.Monster(leadMonsterId);
        float nativeAtk = Math.Max(15f, mon?.Atk ?? 30);
        float nativeDef = Math.Max(0f, mon?.Defense ?? 10);
        double dmgMin = SafePositive(cfg.EnemyDamageScaleMin, 0.12);
        double dmgMax = SafePositive(cfg.EnemyDamageScaleMax, 4.0);
        if (dmgMax < dmgMin) dmgMax = dmgMin;
        float dmgScale = Math.Clamp(MathF.Round((targetAtk / nativeAtk) * 100f) / 100f, (float)dmgMin, (float)dmgMax);
        float boostMax = SafePositive((float)cfg.PlayerBoostMax, 5.0f);
        if (boostMax < 1.0f) boostMax = 1.0f;
        float playerBoost = nativeDef > targetDef * 1.25f
            ? Math.Clamp(MathF.Round((nativeDef / Math.Max(15f, targetDef)) * 100f) / 100f, 1.0f, boostMax)
            : 1.0f;
        return (targetHp, dmgScale, playerBoost, targetAtk, targetDef);
    }

    internal void RecordBattleVictory(RogueEventNode clearedNode, int goldEarned)
    {
        if (goldEarned > 0) TotalGoldEarned += goldEarned;
        if (clearedNode.Kind == RogueEventKind.BountyBoss)
            DefeatedBounties.Add($"S{Stage} · {clearedNode.Title}");
    }

    private static (HashSet<string> ActiveJobs, bool HasDog) GetPartyProfile(RogueOriginalSnapshot? snap)
    {
        var jobs = new HashSet<string>(StringComparer.Ordinal);
        bool hasDog = false;
        if (snap != null)
        {
            foreach (var h in snap.Humans.Where(x => x.Active))
            {
                if (h.IsAnimal) hasDog = true;
                else if (!string.IsNullOrWhiteSpace(h.JobName)) jobs.Add(h.JobName);
            }
            if (snap.Party.Length > 3 && snap.Party[3] >= 0) hasDog = true;
        }
        return (jobs, hasDog);
    }

    private int PickRandomUnownedVehicle(RogueOriginalSnapshot? snap, byte[]? ram)
    {
        var owned = new HashSet<int>(snap?.Vehicles.Select(v => v.Record) ?? []);
        var candidates = new List<int>();
        for (int rec = 0; rec < 12; rec++)
        {
            if (owned.Contains(rec)) continue;
            if (ram != null && ram.Length >= 0x400000)
            {
                int vOff = (0x021A1B8C - 0x02000000) + rec * 0x256;
                int chassisId = BitConverter.ToUInt16(ram, vOff + 0x14);
                int cap = BitConverter.ToUInt16(ram, vOff + 0x20);
                var chassis = RoguelikeOriginalData.Item(chassisId);
                if (chassis == null || chassis.Cat != 11 || cap is < 1 or > 18) continue;
            }
            candidates.Add(rec);
        }
        if (candidates.Count == 0) return -1;
        lock (s_historyLock)
        {
            var fresh = candidates.Where(c => !s_recentVehicles.Contains(c)).ToList();
            if (fresh.Count == 0)
            {
                s_recentVehicles.Clear();
                fresh = candidates;
            }
            int picked = fresh[_rng.Next(fresh.Count)];
            s_recentVehicles.Add(picked);
            SaveEncounterHistoryLocked();
            return picked;
        }
    }

    private static bool MatchesStageTier(int stage, int tier) => stage switch
    {
        <= 2 => tier is >= 1 and <= 2,
        <= 5 => tier is >= 2 and <= 4,
        _ => tier is >= 3 and <= 5,
    };

    private RogueVehiclePartDef? PickTieredVehicleCUnit(int stage)
    {
        var all = RoguelikeOriginalData.VehicleParts.Where(p => p.Cat == 13).ToList();
        if (all.Count == 0) return null;
        var tiered = all.Where(p => MatchesStageTier(stage, RoguelikeOriginalData.VehiclePartTier(p.Id))).ToList();
        var pool = tiered.Count > 0 ? tiered : all;
        return pool[_rng.Next(pool.Count)];
    }

    private static int ComputeTieredShopPrice(int stage, int tier, int nativePrice, bool vehiclePart, float discount)
    {
        int zoneBase = vehiclePart
            ? stage switch
            {
                <= 2 => 440,
                <= 4 => 780,
                <= 6 => 1250,
                _ => Math.Min(2800, 1300 + (stage - 6) * 135),
            }
            : stage switch
            {
                <= 2 => 260,
                <= 4 => 480,
                <= 6 => 780,
                _ => Math.Min(1900, 820 + (stage - 6) * 95),
            };
        float tierMult = tier switch
        {
            <= 1 => 0.65f,
            2 => 1.00f,
            3 => 1.50f,
            4 => 2.10f,
            _ => 2.65f,
        };
        float nativeTweak = nativePrice > 0
            ? 0.94f + 0.08f * Math.Clamp(nativePrice / (float)Math.Max(1, zoneBase * 2), 0f, 1f)
            : 0.98f;
        const int minPrice = 50;
        int maxPrice = Math.Max(minPrice, (int)Math.Ceiling(zoneBase * 2.65 * 1.02));
        double raw = (double)zoneBase * tierMult * nativeTweak * discount;
        return Math.Clamp((int)Math.Round(raw), minPrice, maxPrice);
    }

    internal void GenerateShopOffers(RogueOriginalSnapshot? snap)
    {
        ShopOffers.Clear();
        var (activeJobs, hasDog) = GetPartyProfile(snap);
        var allGear = RoguelikeOriginalData.Items
            .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6)
            .Where(it => RoguelikeOriginalData.HasResolvedName(it.Id))
            .Where(it => RoguelikeOriginalData.CanPartyEquip(it.Id, activeJobs, hasDog))
            .ToList();

        bool hasVehicle = snap?.Vehicles.Count > 0;
        int humanCount = hasVehicle ? 3 : 5;
        int gearStage = Stage + CurrentDifficulty.BonusGearTierOffset;
        // 同战区优先展示有原生效果及名称的条目，其次按 ItemTier 落入战区推荐档位。
        var preferred = allGear
            .Where(it => RoguelikeOriginalData.HasItemEffect(it.Id) && MatchesStageTier(gearStage, RoguelikeOriginalData.ItemTier(it.Id)))
            .OrderBy(_ => _rng.Next());
        var targetTier = allGear
            .Where(it => MatchesStageTier(gearStage, RoguelikeOriginalData.ItemTier(it.Id)))
            .OrderBy(_ => _rng.Next());
        var richGear = allGear
            .Where(it => RoguelikeOriginalData.HasItemEffect(it.Id))
            .OrderBy(_ => _rng.Next());
        var tiered = preferred
            .Concat(targetTier)
            .Concat(richGear)
            .Concat(allGear.OrderBy(_ => _rng.Next()))
            .DistinctBy(it => it.Id)
            .Take(humanCount)
            .ToList();

        int idx = 1;
        float discount = (100 - EffectiveShopDiscountPct) / 100f;
        foreach (var it in tiered)
        {
            int tier = RoguelikeOriginalData.ItemTier(it.Id);
            int price = ComputeTieredShopPrice(Stage, tier, it.Price, false, discount);
            ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = it.Id, Qty = 1, Price = price });
        }

        if (hasVehicle)
        {
            void AddVehicleOffer(RogueVehiclePartDef part)
            {
                int tier = RoguelikeOriginalData.VehiclePartTier(part.Id);
                int price = ComputeTieredShopPrice(Stage, tier, part.Price, true, discount);
                ShopOffers.Add(new RogueShopOffer
                {
                    Id = $"shop_{idx++}", ItemId = part.Id, Qty = 1, Price = price, IsVehiclePart = true,
                });
            }

            var vehWep = PickCompatibleVehicleWeapon(Stage, snap);
            if (vehWep != null) AddVehicleOffer(vehWep);

            bool hasCUnitPool = RoguelikeOriginalData.VehicleParts.Any(p => p.Cat == 13);
            bool wantCUnit = hasCUnitPool
                && (_lastUtilityWasCUnit is bool previous ? !previous : _rng.Next(2) == 0);
            if (wantCUnit)
            {
                var cUnit = PickTieredVehicleCUnit(Stage);
                if (cUnit != null)
                {
                    AddVehicleOffer(cUnit);
                    _lastUtilityWasCUnit = true;
                }
                else
                {
                    var engine = PickTieredVehicleEngine(Stage);
                    if (engine != null)
                    {
                        AddVehicleOffer(engine);
                        _lastUtilityWasCUnit = false;
                    }
                }
            }
            else
            {
                var engine = PickTieredVehicleEngine(Stage);
                if (engine != null)
                {
                    AddVehicleOffer(engine);
                    _lastUtilityWasCUnit = false;
                }
                else if (hasCUnitPool)
                {
                    var cUnit = PickTieredVehicleCUnit(Stage);
                    if (cUnit != null)
                    {
                        AddVehicleOffer(cUnit);
                        _lastUtilityWasCUnit = true;
                    }
                }
            }

            var consumables = PickVariedConsumables(1, Stage >= 3);
            foreach (var (cid, qty) in consumables)
            {
                var it = RoguelikeOriginalData.Item(cid);
                int unit = it?.Price is > 0 ? it.Price : 80;
                int price = Math.Clamp(unit * qty, 60, 1200);
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = cid, Qty = qty, Price = price });
            }
            var carPool = RoguelikeOriginalData.VehicleParts.Where(p => p.Cat == 20).ToList();
            var carItem = carPool.Count > 0
                ? carPool[_rng.Next(carPool.Count)]
                : RoguelikeOriginalData.VehiclePart(659);
            if (carItem != null) AddVehicleOffer(carItem);
        }
        else
        {
            var consumables = PickVariedConsumables(2, Stage >= 3);
            foreach (var (cid, qty) in consumables)
            {
                var it = RoguelikeOriginalData.Item(cid);
                int unit = it?.Price is > 0 ? it.Price : 80;
                int price = Math.Clamp(unit * qty, 60, 1200);
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = cid, Qty = qty, Price = price });
            }
        }
    }

    internal bool TryBuyShopOffer(byte[] ram, string offerId, out string note)
    {
        var offer = ShopOffers.FirstOrDefault(o => string.Equals(o.Id, offerId, StringComparison.Ordinal));
        if (offer == null) { note = "未找到该商品"; return false; }
        if (offer.Sold) { note = "该商品已售罄"; return false; }
        uint gold = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4));
        if (gold < (uint)offer.Price)
        {
            note = $"资金不足（需要 {offer.Price} G）";
            return false;
        }
        if (!RoguelikeOriginalNative.TryAddGold(ram, -offer.Price, out _))
        {
            note = "扣款失败";
            return false;
        }
        string grantNote;
        bool granted = offer.IsVehiclePart
            ? RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, offer.ItemId, out grantNote)
            : RoguelikeOriginalNative.TryGrantItem(ram, offer.ItemId, offer.Qty, out grantNote);
        if (!granted)
        {
            RoguelikeOriginalNative.TryAddGold(ram, offer.Price, out _);
            note = grantNote;
            return false;
        }
        offer.Sold = true;
        note = $"已购买（-{offer.Price} G）：{grantNote}";
        return true;
    }

    internal void GenerateNodesForStage(RogueOriginalSnapshot? snap)
    {
        if (ShopOffers.Count == 0) GenerateShopOffers(snap);
        EnsureSpireMap(snap);
        SyncCurrentNodesFromMap();
    }

    internal void EnsureSpireMap(RogueOriginalSnapshot? snap)
    {
        int act = CurrentActIndex;
        bool needNewAct = MapNodes.Count == 0 || SpireAct != act;
        if (!needNewAct) return;

        SpireAct = act;
        MapNodes.Clear();
        CurrentMapNodeId = null;
        VisitedMapNodeIds.Clear();

        bool hasVehicle = snap?.Vehicles.Count > 0;
        int ownedVehicles = snap?.Vehicles.Count ?? 0;
        int baseStage = act * MaxStages;

        RogueMapNode MakeBattle(string id, int floor, int lane, RogueEventKind kind, string label)
            => new(id, floor, lane, CreateRandomMonsterNode(id, kind, label, hasVehicle, ownedVehicles), []);

        RogueMapNode MakeShop(string id, int floor, int lane)
            => new(id, floor, lane, new(id, RogueEventKind.Shop,
                "荒野补给商店", "购买武装/消耗品、改造战车、回收换钱。",
                null, 0, null, 0, null), []);

        RogueMapNode MakeSupplyStation(string id, int floor, int lane)
            => new(id, floor, lane, new(id, RogueEventKind.SupplyStation,
                "前线补给点", "自选付费整备：全队复活回满、战车补给/全修、属性特训或免费小休。",
                null, 0, null, 0, null), []);

        RogueMapNode MakeTreasure(string id, int floor, int lane)
        {
            int stageNum = baseStage + floor;
            int roll = _rng.Next(3);
            if (roll == 0)
            {
                var supplyItems = PickVariedConsumables(2, stageNum >= 4);
                int bonusGold = 150 + Math.Min(stageNum, 12) * 50;
                return new(id, floor, lane, new(id, RogueEventKind.SupplyCache,
                    "荒野补给宝箱", "领取物资 · 复活并回满 HP/技能 · 附带资金。",
                    null, 0, null, bonusGold, supplyItems), []);
            }
            if (roll == 1)
            {
                return new(id, floor, lane, new(id, RogueEventKind.SupplyCache,
                    "战地改装工坊", "全队攻击/战斗/驾驶/破坏永久 +5 · 回复全队状态。",
                    null, 0, null, 80, null), []);
            }
            int gearId = PickTieredEquipment(stageNum, snap);
            string gn = RoguelikeOriginalData.Item(gearId)?.DisplayName ?? $"#{gearId}";
            return new(id, floor, lane, new(id, RogueEventKind.SupplyCache,
                $"废土宝箱：{gn}", "意外缴获装备 · 空槽自动穿戴 · 附带 150G 与回复。",
                null, 0, null, 150, [(gearId, 1)]), []);
        }

        RogueMapNode MakeEvent(string id, int floor, int lane)
        {
            if (CreateRandomChoiceEncounterNode() is { } choiceNode)
                return new(id, floor, lane, choiceNode with { Id = id }, []);
            return MakeTreasure(id, floor, lane);
        }

        // 15 层复杂分支爬塔 DAG：B5 / B10 / B15 三个 BOSS，保证 6 个商店 + 3 个补给点
        static void ConnectLayers(IReadOnlyList<RogueMapNode> from, IReadOnlyList<RogueMapNode> to)
        {
            if (from.Count == 0 || to.Count == 0) return;
            if (to.Count == 1)
            {
                foreach (var a in from) a.NextIds.Add(to[0].Id);
                return;
            }
            if (from.Count == 1)
            {
                foreach (var b in to) from[0].NextIds.Add(b.Id);
                return;
            }
            var covered = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < from.Count; i++)
            {
                double t = from.Count == 1 ? 0.5 : i / (double)(from.Count - 1);
                int center = (int)Math.Round(t * (to.Count - 1));
                int lo = Math.Max(0, center - 1);
                int hi = Math.Min(to.Count - 1, center + (i % 2 == 0 ? 1 : 0));
                if (lo == hi && hi < to.Count - 1) hi++;
                for (int j = lo; j <= hi; j++)
                {
                    if (!from[i].NextIds.Contains(to[j].Id))
                        from[i].NextIds.Add(to[j].Id);
                    covered.Add(to[j].Id);
                }
            }
            for (int j = 0; j < to.Count; j++)
            {
                if (covered.Contains(to[j].Id)) continue;
                double t = to.Count == 1 ? 0.5 : j / (double)(to.Count - 1);
                int src = Math.Clamp((int)Math.Round(t * (from.Count - 1)), 0, from.Count - 1);
                if (!from[src].NextIds.Contains(to[j].Id))
                    from[src].NextIds.Add(to[j].Id);
            }
        }

        var allLayers = new List<List<RogueMapNode>>();
        for (int floor = 1; floor <= MaxStages; floor++)
        {
            var layer = new List<RogueMapNode>();
            int absStage = baseStage + floor;
            if (floor is 5 or 10 or 15)
            {
                string title = floor == 15 && act == 0 ? "最终赏金首" : $"赏金首 B{absStage}";
                layer.Add(new RogueMapNode($"a{act}_f{floor}_boss", floor, 0,
                    CreateRandomBountyNode($"a{act}_f{floor}_boss", title, snap, absStage), []));
            }
            else if (floor is 2 or 4 or 7 or 9 or 12 or 14)
            {
                // 商店层：2..3 分支，必然包含明确标记的商店
                int cnt = floor is 4 or 9 or 14 ? 2 : 3;
                for (int i = 0; i < cnt; i++)
                {
                    string id = $"a{act}_f{floor}_{i}";
                    if (i == 0) layer.Add(MakeShop(id, floor, i));
                    else if (i == 1) layer.Add(MakeBattle(id, floor, i, floor >= 7 ? RogueEventKind.EliteBattle : RogueEventKind.Battle, floor >= 7 ? "精英哨卡" : "荒野遭遇战"));
                    else layer.Add(MakeEvent(id, floor, i));
                }
            }
            else if (floor is 3 or 8 or 13)
            {
                // 补给层：2..3 分支，必然包含前线补给点
                int cnt = _rng.Next(2) == 0 ? 2 : 3;
                for (int i = 0; i < cnt; i++)
                {
                    string id = $"a{act}_f{floor}_{i}";
                    if (i == 0) layer.Add(MakeSupplyStation(id, floor, i));
                    else if (i == 1) layer.Add(MakeTreasure(id, floor, i));
                    else layer.Add(MakeBattle(id, floor, i, RogueEventKind.EliteBattle, "精英伏击"));
                }
            }
            else
            {
                // 常规推进层：1(偶发单线), 2, 3, 或 4 分支
                int cnt = floor == 1 ? (_rng.Next(2) == 0 ? 2 : 3) : (_rng.Next(3) switch { 0 => 2, 1 => 3, _ => 4 });
                for (int i = 0; i < cnt; i++)
                {
                    string id = $"a{act}_f{floor}_{i}";
                    if (i == 0) layer.Add(MakeBattle(id, floor, i, RogueEventKind.Battle, floor <= 4 ? "前哨遭遇战" : "深区遭遇战"));
                    else if (i == 1 && cnt >= 3) layer.Add(MakeBattle(id, floor, i, RogueEventKind.EliteBattle, "精英突袭"));
                    else if (i == cnt - 1) layer.Add(MakeTreasure(id, floor, i));
                    else layer.Add(MakeEvent(id, floor, i));
                }
            }
            allLayers.Add(layer);
            MapNodes.AddRange(layer);
        }

        for (int f = 0; f < allLayers.Count - 1; f++)
            ConnectLayers(allLayers[f], allLayers[f + 1]);
    }

    internal List<RogueMapNode> GetReachableMapNodes()
    {
        if (MapNodes.Count == 0) return [];
        if (string.IsNullOrWhiteSpace(CurrentMapNodeId))
        {
            int curFloor = CurrentActFloor;
            return MapNodes.Where(n => n.Floor == curFloor && !VisitedMapNodeIds.Contains(n.Id))
                .OrderBy(n => n.Lane).ToList();
        }
        var current = MapNodes.FirstOrDefault(n => n.Id == CurrentMapNodeId);
        if (current == null || current.NextIds.Count == 0)
        {
            int curFloor = CurrentActFloor;
            return MapNodes.Where(n => n.Floor == curFloor && !VisitedMapNodeIds.Contains(n.Id))
                .OrderBy(n => n.Lane).ToList();
        }
        var nextSet = new HashSet<string>(current.NextIds, StringComparer.Ordinal);
        return MapNodes.Where(n => nextSet.Contains(n.Id)).OrderBy(n => n.Lane).ToList();
    }

    internal void SyncCurrentNodesFromMap()
    {
        CurrentNodes.Clear();
        foreach (var mn in GetReachableMapNodes())
        {
            CurrentNodes.Add(mn.Event);
        }
    }

    /// <summary>
    /// 迷雾视野计算：仅揭示「已走过节点」+「当前可达节点」+「沿可达路径向前最多 2 层的节点」；
    /// 其余分支及更远层节点在路线图上以迷雾隐藏。
    /// </summary>
    internal HashSet<string> ComputeVisibleMapNodeIds(int lookaheadDepth = 2)
    {
        var visible = new HashSet<string>(VisitedMapNodeIds, StringComparer.Ordinal);
        var byId = MapNodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var frontier = new Queue<(string Id, int Depth)>();
        foreach (var mn in GetReachableMapNodes())
        {
            if (visible.Add(mn.Id))
                frontier.Enqueue((mn.Id, 0));
        }
        while (frontier.Count > 0)
        {
            var (id, depth) = frontier.Dequeue();
            if (depth >= lookaheadDepth) continue;
            if (!byId.TryGetValue(id, out var node)) continue;
            foreach (string nextId in node.NextIds)
            {
                if (visible.Add(nextId))
                    frontier.Enqueue((nextId, depth + 1));
            }
        }
        return visible;
    }

    internal void EnterSupplyStation(string nodeId)
    {
        ActiveSupplyNodeId = nodeId;
        UsedSupplyOptions.Clear();
    }

    internal bool ApplySupplyStationOption(byte[] ram, string optionId, out string note)
    {
        if (UsedSupplyOptions.Contains(optionId))
        {
            note = "该补给服务本次已使用。";
            return false;
        }
        bool ok;
        switch (optionId)
        {
            case "heal_full":
            {
                int cost = 100 + Stage * 20;
                if (!TrySpendChoiceGold(ram, cost, out string pay)) { note = pay; return false; }
                ok = RoguelikeOriginalNative.TryHealAllParty(ram, out string hNote);
                note = ok ? $"{pay} · {hNote}" : hNote;
                break;
            }
            case "refill_veh":
            {
                var (mSp, spCost, mAmmo, ammoCost) = RoguelikeOriginalNative.ComputeVehicleRefillCosts(ram);
                if (mSp <= 0 && mAmmo <= 0)
                {
                    note = "所有战车 SP 与弹药已满，无需补充。";
                    return false;
                }
                ok = RoguelikeOriginalNative.TryPaidRefillVehicles(ram, refillSp: mSp > 0, refillAmmo: mAmmo > 0, out note);
                break;
            }
            case "repair_veh":
            {
                if (RoguelikeOriginalNative.ActiveVehicleRecords(ram).Count == 0)
                {
                    note = "当前没有战车需要修理。";
                    return false;
                }
                const int cost = 180;
                if (!TrySpendChoiceGold(ram, cost, out string pay)) { note = pay; return false; }
                ok = RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string rNote);
                note = ok ? $"{pay} · {rNote}" : rNote;
                break;
            }
            case "train_stats":
            {
                const int cost = 220;
                if (!TrySpendChoiceGold(ram, cost, out string pay)) { note = pay; return false; }
                ok = RoguelikeOriginalNative.TryBoostPartyCombatStats(ram, 4, out string tNote);
                note = ok ? $"{pay} · {tNote}" : tNote;
                break;
            }
            case "free_rest":
            {
                int healed = 0;
                for (int slot = 0; slot < 4; slot++)
                {
                    int rec = unchecked((sbyte)ram[PartyOffset + slot]);
                    if (rec is < 0 or >= 10) continue;
                    int hOff = HumanBaseOffset + rec * HumanStride;
                    int maxHp = ReadU16(ram, hOff + 0x1A);
                    int curHp = ReadU16(ram, hOff + HumanHpOffset);
                    if (maxHp <= 0 || curHp <= 0 || curHp >= maxHp) continue;
                    int next = Math.Min(maxHp, curHp + Math.Max(1, maxHp * 40 / 100));
                    WriteU16(ram, hOff + HumanHpOffset, next);
                    healed++;
                }
                RoguelikeOriginalNative.RestorePartySkillUses(ram);
                ok = true;
                note = healed > 0 ? $"免费小休：已为 {healed} 名存活队员回复 40% HP 并恢复技能次数" : "免费小休：全队状态良好，已恢复技能次数";
                break;
            }
            default:
                note = $"未知补给选项：{optionId}";
                return false;
        }
        if (ok) UsedSupplyOptions.Add(optionId);
        return ok;
    }

    internal void AdvanceMapAfterNode(string nodeId)
    {
        var mn = MapNodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (mn == null) return;
        if (!VisitedMapNodeIds.Contains(mn.Id))
            VisitedMapNodeIds.Add(mn.Id);
        CurrentMapNodeId = mn.Id;
        if (mn.Event.Kind is not (RogueEventKind.Battle or RogueEventKind.EliteBattle or RogueEventKind.BountyBoss))
        {
            // 非战斗节点（商店/宝箱/补给点/事件）完成后同步推进层数。
            if (CurrentActFloor == mn.Floor)
                Stage = Math.Max(Stage, CurrentActIndex * MaxStages + mn.Floor + 1);
            ClaimedStageSupport = false;
        }
        SyncCurrentNodesFromMap();
    }

    internal RoguePostBattleReport CreatePostBattleReport(
        RogueEventNode clearedNode,
        int bountyPayout,
        string recoveryNote,
        bool isBossClear,
        RogueOriginalSnapshot? snap)
    {
        if (MapNodes.Any(n => string.Equals(n.Id, clearedNode.Id, StringComparison.Ordinal)))
        {
            if (!VisitedMapNodeIds.Contains(clearedNode.Id))
                VisitedMapNodeIds.Add(clearedNode.Id);
            CurrentMapNodeId = clearedNode.Id;
        }

        // 战后结算事件：把「队友加入 / 救助波奇 / 空投战车」放到这里，不再混入路线图三选一！
        RogueEventNode? special = null;
        if (!isBossClear)
        {
            byte[]? liveRam = null;
            try { liveRam = NTRModern.WanHooks.MainRam; } catch { }

            int? recruitRecord = FindRecruitableRecord(snap);
            bool humanSlotsFull = snap != null && snap.Party.Length > 3 && snap.Party.Take(3).All(slot => slot >= 0);
            bool canRecruitPochy = Stage >= 1 && snap != null && snap.Party.Length > 3 && snap.Party[3] < 0;

            if (clearedNode.Kind == RogueEventKind.BountyBoss || Stage == 2 || Stage == 4)
            {
                int randVeh = PickRandomUnownedVehicle(snap, liveRam);
                if (randVeh >= 0 && (snap?.Vehicles.Count ?? 0) < 4)
                {
                    special = new($"post_veh_{Stage}_{randVeh}", RogueEventKind.AcquireVehicle,
                        $"缴获空投战车：{RoguelikeOriginalData.VehicleDefaultName(randVeh)}",
                        "战后搜刮发现可用原版战车，接收时已全修并补满 SP 与弹药。",
                        null, 0, null, 0, null, VehicleRecord: randVeh);
                }
            }
            if (special == null && canRecruitPochy && (humanSlotsFull || recruitRecord == null || _rng.Next(100) < 35))
            {
                special = new($"post_pochy_{Stage}", RogueEventKind.RecruitPochy,
                    "战后遇险救助：随行犬波奇",
                    "战斗结束后在废墟中救出波奇，可编入第 4 动物槽位并同步主角等级。",
                    null, 0, null, 0, null);
            }
            else if (special == null && recruitRecord is { } r && (Stage <= 2 || _rng.Next(100) < 55))
            {
                special = CreateRecruitNode($"post_recruit_{Stage}", r, snap);
            }
        }

        PostBattleReport = new RoguePostBattleReport
        {
            DefeatedTitle = clearedNode.Title,
            Stage = Stage,
            BountyPayout = bountyPayout,
            IsBossClear = isBossClear,
            RecoveryNote = recoveryNote,
            SpecialEvent = special,
        };
        return PostBattleReport;
    }

    internal bool ApplyPostBattleSpecialEvent(byte[] ram, out string note)
    {
        var report = PostBattleReport;
        var ev = report?.SpecialEvent;
        if (report == null || ev == null || report.SpecialEventClaimed)
        {
            note = "当前没有可处理的战后特殊事件。";
            return false;
        }
        bool ok = false;
        if (ev.Kind == RogueEventKind.RecruitAlly)
            ok = RoguelikeOriginalNative.TryRecruitHuman(ram, ev.RecruitRecord, out note);
        else if (ev.Kind == RogueEventKind.RecruitPochy)
            ok = RoguelikeOriginalNative.TryRecruitPochy(ram, out note);
        else if (ev.Kind == RogueEventKind.AcquireVehicle)
            ok = RoguelikeOriginalNative.TryGrantVehicle(ram, ev.VehicleRecord, out note, Stage);
        else
            note = "暂不支持的战后事件类型。";

        if (ok)
        {
            report.SpecialEventClaimed = true;
            report.SpecialEventNote = note;
        }
        return ok;
    }

    internal void ClearPostBattleReport() => PostBattleReport = null;

    private RogueEventNode? CreateRandomChoiceEncounterNode()
    {
        var all = RoguelikeNarrative.Encounters;
        if (!all.Any()) return null;
        var unseen = all.Where(e => !_seenEncounters.Contains(e.Id)).ToList();
        if (unseen.Count == 0)
        {
            _seenEncounters.Clear();
            unseen = all.ToList();
        }
        var enc = unseen[_rng.Next(unseen.Count)];
        return CreateChoiceEncounterNode(enc.Id);
    }

    private RogueEventNode? CreateChoiceEncounterNode(string id)
    {
        var enc = RoguelikeNarrative.FindEncounter(id);
        if (enc == null) return null;
        _seenEncounters.Add(enc.Id);
        return new RogueEventNode(
            $"s{Stage}_choice_{enc.Id}",
            RogueEventKind.WastelandEncounter,
            $"废土奇遇：{enc.Title}",
            $"{enc.Location} · 含分支抉择与职业检定",
            null, 0, null, 0, null,
            ChoiceEncounterId: enc.Id);
    }

    internal void GeneratePostBattleRewards(RogueEventNode clearedNode, RogueOriginalSnapshot? snap = null)
    {
        PendingRewards.Clear();
        ClearedBattles++;
        ActiveBattleNode = clearedNode;

        bool hasVeh = snap?.Vehicles.Count > 0;
        int gearTargetStage = Math.Clamp(Stage + 1 + CurrentDifficulty.BonusGearTierOffset, 2, 5);
        RogueVehiclePartDef? vehDrop = hasVeh && _rng.Next(2) == 0
            ? PickHighGradeVehicleReward(Stage + CurrentDifficulty.BonusGearTierOffset, snap)
            : null;
        if (vehDrop != null)
        {
            PendingRewards.Add(new(
                "gear",
                "军械空投 · 高阶武装",
                $"高阶适配战车配件「{vehDrop.Name}」· {RoguelikeOriginalData.VehiclePartEffectSummary(vehDrop.Id)}",
                0, 0, false, [], VehicleItems: [(vehDrop.Id, 1)]));
        }
        else
        {
            int gearId = PickHighGradeHumanGear(gearTargetStage, snap);
            int gearGold = Math.Clamp(120 + Stage * 30, 120, 300);
            string gearName = RoguelikeOriginalData.ItemDisplayName(gearId);
            PendingRewards.Add(new(
                "gear",
                "军械空投 · 高阶武装",
                $"高 1 档人类武装「{gearName}」· 空槽自动穿戴 · 启动资金 {gearGold} G",
                gearGold, 0, false, [(gearId, 1)]));
        }

        (int lvGain, int gold, int exp) = clearedNode.Kind switch
        {
            RogueEventKind.BountyBoss => (3, 800, 300),
            RogueEventKind.EliteBattle => (2, 350, 120),
            _ => (1, 200, 60),
        };
        // 高难度给予更丰厚的战区特训等级与装备档位加成，确保角色成长能跟上 BOSS
        lvGain += EffectiveExtraTrainLevels + CurrentDifficulty.ExtraRewardLevels;
        gold = (int)Math.Round(gold * EffectiveGoldMultiplier);
        PendingRewards.Add(new(
            "train",
            $"战地特训与全军整备（+{lvGain} 级）",
            "全队升级增伤 · 复活满血满技能 · 战车回复35%SP/40%弹药",
            gold, exp, true, [], LevelGain: lvGain, RepairVehicles: false));

        // 右卡：精英/赏金首且芯片未满时给未拥有的战术芯片；否则给纯补给（有车免费升星，无车折算 300G）。
        var chestConsumables = PickVariedConsumables(2, Stage >= 3);
        bool eliteOrBoss = clearedNode.Kind is RogueEventKind.EliteBattle or RogueEventKind.BountyBoss;
        RogueTacticalChip? chip = null;
        if (eliteOrBoss && ActiveChipIds.Count < EffectiveMaxChips)
        {
            var chipPool = RogueTacticalChips.All.Where(c => !HasChip(c.Id)).ToList();
            if (chipPool.Count > 0) chip = chipPool[_rng.Next(chipPool.Count)];
        }
        if (chip != null)
        {
            PendingRewards.Add(new(
                "chip",
                $"BS 战术芯片：{chip.Title}",
                $"[{chip.Archetype}流派] {chip.Summary}",
                0, 0, false, [], ChipId: chip.Id));
        }
        else
        {
            int chestGold = hasVeh ? 0 : 300;
            string chestTitle = hasVeh ? "战术补给与免费升星" : "荒野战利补给箱";
            string chestDesc = hasVeh
                ? "随机恢复/战斗道具各 1 种 · 免费为首台战车首门未满 3★ 武器火力升星（不可用时折算 +250 G）"
                : "随机恢复/战斗道具各 1 种 · 无战车折算 +300 G";
            PendingRewards.Add(new(
                "chest",
                chestTitle,
                chestDesc,
                chestGold, 0, false, chestConsumables,
                FreeWeaponStarUp: hasVeh));
        }
    }

    public bool ApplyReward(string rewardId, out string note)
    {
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram == null || ram.Length < 0x400000)
            {
                note = "ARM9 主存尚未就绪，无法发放战后奖励。";
                return false;
            }
            return ApplyReward(ram, rewardId, out note);
        }
        catch (Exception ex) { note = "奖励发放失败：" + ex.Message; return false; }
    }

    internal bool ApplyReward(byte[] ram, string rewardId, out string note)
    {
        RogueRewardOption? option = PendingRewards.FirstOrDefault(r => string.Equals(r.Id, rewardId, StringComparison.Ordinal));
        if (option == null)
        {
            note = $"未找到待领取奖励：{rewardId}";
            return false;
        }
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(option.ChipId))
        {
            if (!TryAddChip(option.ChipId, out string chipNote)) { note = chipNote; return false; }
            notes.Add(chipNote);
        }
        if (option.Gold != 0)
        {
            if (!RoguelikeOriginalNative.TryAddGold(ram, option.Gold, out _)) { note = "资金发放失败"; return false; }
            notes.Add($"+{option.Gold} G");
        }
        if (option.LevelGain > 0 || option.PartyExp != 0)
        {
            if (!RoguelikeOriginalNative.TryTrainParty(ram, option.LevelGain, option.PartyExp, out string n)) { note = n; return false; }
            notes.Add(n);
        }
        if (option.FullHeal && option.LevelGain == 0)
        {
            if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string n)) { note = n; return false; }
            notes.Add(n);
        }
        if (option.RepairVehicles)
        {
            if (!RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string n)) { note = n; return false; }
            notes.Add(n);
        }
        if (string.Equals(option.Id, "train", StringComparison.Ordinal) && !option.RepairVehicles)
        {
            string partialVeh = RoguelikeOriginalNative.ApplyPostBattleChipRecovery(ram, healParty: false, healHpPct: 0, reviveParty: false, recoverVehicle: true, spPct: 35, ammoPct: 40);
            if (!string.IsNullOrWhiteSpace(partialVeh)) notes.Add(partialVeh);
        }
        foreach ((int itemId, int qty) in option.Items)
        {
            if (!RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string n)) { note = n; return false; }
            notes.Add(n);
        }
        if (option.VehicleItems is { Length: > 0 })
        {
            foreach ((int vItemId, _) in option.VehicleItems)
            {
                if (RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, vItemId, out string vn, autoEquip: true))
                {
                    notes.Add(vn);
                }
                else
                {
                    RoguelikeOriginalNative.TryAddGold(ram, 250, out _);
                    notes.Add($"战车装备无法接收（{vn}），已折算 +250 G");
                }
            }
        }
        if (option.FreeWeaponStarUp)
        {
            bool starred = false;
            foreach (int rec in RoguelikeOriginalNative.ActiveVehicleRecords(ram).OrderBy(x => x))
            {
                int v = (0x021A1B8C - 0x02000000) + rec * 0x256;
                for (int partIndex = 4; partIndex <= 8 && !starred; partIndex++)
                {
                    int p = v + 0x14 + partIndex * 0x14;
                    if (BitConverter.ToUInt16(ram, p) == 0) continue;
                    if (ram[p + 0x09] >= 3) continue;
                    if (RoguelikeOriginalNative.TryModifyVehicleWeapon(ram, rec, partIndex, lightweight: false, costGold: 0, out string starNote))
                    {
                        notes.Add("免费升星：" + starNote);
                        starred = true;
                    }
                }
                if (starred) break;
            }
            if (!starred)
            {
                RoguelikeOriginalNative.TryAddGold(ram, 250, out _);
                notes.Add("战车武器均已满 3★ 或净载重不足，免费升星折算 +250 G");
            }
        }

        bool isFinalVictory = !_endlessUnlocked
            && ActiveBattleNode?.Kind == RogueEventKind.BountyBoss
            && Stage == MaxStages;
        PendingRewards.Clear();
        ActiveBattleNode = null;
        if (isFinalVictory)
        {
            Victory = true;
            CurrentNodes.Clear();
        }
        else
        {
            Stage++;
            ClaimedStageSupport = false;
            ClaimedPreBossSupply = false;
            RollMutatorForStage();
            ShopOffers.Clear(); // 下个战区自动刷新商店货架
        }
        note = $"已领取「{option.Title}」：" + string.Join(" · ", notes);
        return true;
    }

    public bool ApplyNonBattleNode(string nodeId, out string note)
    {
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram == null || ram.Length < 0x400000)
            {
                note = "ARM9 主存尚未就绪，无法执行事件。";
                return false;
            }
            return ApplyNonBattleNode(ram, nodeId, out note);
        }
        catch (Exception ex) { note = "事件执行失败：" + ex.Message; return false; }
    }

    internal bool ApplyNonBattleNode(byte[] ram, string nodeId, out string note)
    {
        RogueEventNode? node = CurrentNodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
        if (node == null) { note = $"未找到事件节点：{nodeId}"; return false; }
        if (node.Kind == RogueEventKind.RecruitAlly)
        {
            if (!RoguelikeOriginalNative.TryRecruitHuman(ram, node.RecruitRecord, out note)) return false;
            ClaimedStageSupport = true;
            CurrentNodes.RemoveAll(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
            note += " · 可继续出击本战区";
            return true;
        }
        if (node.Kind == RogueEventKind.AcquireVehicle)
        {
            if (!RoguelikeOriginalNative.TryGrantVehicle(ram, node.VehicleRecord, out note, Stage)) return false;
            ClaimedStageSupport = true;
            CurrentNodes.RemoveAll(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
            note += " · 可继续出击本战区";
            return true;
        }
        if (node.Kind == RogueEventKind.RecruitPochy)
        {
            if (!RoguelikeOriginalNative.TryRecruitPochy(ram, out note)) return false;
            ClaimedStageSupport = true;
            CurrentNodes.RemoveAll(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
            note += " · 可继续出击本战区";
            return true;
        }
        if (node.Kind == RogueEventKind.SupplyCache)
        {
            var notes = new List<string>();
            if (node.BonusGold != 0)
            {
                if (!RoguelikeOriginalNative.TryAddGold(ram, node.BonusGold, out _)) { note = "资金发放失败"; return false; }
                notes.Add($"+{node.BonusGold} G");
            }
            if (node.DirectItems != null)
            {
                foreach ((int itemId, int qty) in node.DirectItems)
                {
                    if (!RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string n)) { note = n; return false; }
                    notes.Add(n);
                }
            }
            if (RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                notes.Add(healNote);
            if (node.IsPreBossSupply)
            {
                if (RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repNote))
                    notes.Add(repNote);
            }
            else if (RoguelikeOriginalNative.ActiveVehicleRecords(ram).Count > 0)
            {
                if (RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 659, out string plateNote, autoEquip: false))
                    notes.Add(plateNote);
                else
                    notes.Add("战车货架已满，装甲片100未能发放");
            }
            if (node.Id.EndsWith("_workshop", StringComparison.Ordinal) &&
                RoguelikeOriginalNative.TryBoostPartyCombatStats(ram, 5, out string boostNote))
                notes.Add(boostNote);

            ClaimedStageSupport = true;
            if (node.IsPreBossSupply) ClaimedPreBossSupply = true;
            CurrentNodes.RemoveAll(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
            note = $"已领取「{node.Title}」：" + string.Join(" · ", notes);
            return true;
        }
        note = "战斗节点请通过原版战斗桥进入。";
        return false;
    }

    internal bool OpenChoiceEncounter(string? encounterId)
    {
        var enc = RoguelikeNarrative.FindEncounter(encounterId);
        if (enc == null) return false;
        ActiveChoiceEncounterId = enc.Id;
        return true;
    }

    internal bool ApplyChoiceOption(string optionId, out string note)
    {
        try
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram == null || ram.Length < 0x400000)
            {
                note = "ARM9 主存尚未就绪，无法处理废土奇遇。";
                return false;
            }
            return ApplyChoiceOption(ram, optionId, out note);
        }
        catch (Exception ex)
        {
            note = "废土奇遇处理失败：" + ex.Message;
            return false;
        }
    }

    internal bool ApplyChoiceOption(byte[] ram, string optionId, out string note)
    {
        const int ramSize = 0x400000;
        if (ram == null || ram.Length < ramSize)
        {
            note = "ARM9 主存尚未就绪，无法处理废土奇遇。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ActiveChoiceEncounterId))
        {
            note = "当前没有进行中的废土奇遇。";
            return false;
        }
        var enc = RoguelikeNarrative.FindEncounter(ActiveChoiceEncounterId);
        if (enc == null)
        {
            note = "未找到当前废土奇遇的配置。";
            return false;
        }
        string optId = (optionId ?? "").Trim();
        var opt = enc.Options.FirstOrDefault(o => string.Equals(o.Id, optId, StringComparison.Ordinal));
        if (opt == null)
        {
            note = $"奇遇「{enc.Title}」中没有该选项：{optId}";
            return false;
        }

        var snap = RoguelikeOriginalNative.BuildSnapshot(ram);
        var (activeJobs, hasDog) = GetPartyProfile(snap);
        bool mech = activeJobs.Contains("机械师");
        bool hunter = activeJobs.Contains("猎人");
        bool warrior = activeJobs.Contains("战士");
        bool nurse = activeJobs.Contains("护士");
        bool wrestler = activeJobs.Contains("摔跤手");
        bool artist = activeJobs.Contains("艺术家");
        var notes = new List<string>();
        int rewardGold = 0;
        string goldError = "";
        switch (opt.Id)
        {
            case "fix_caravan":
            {
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    note = healNote;
                    return false;
                }
                notes.Add(healNote);
                if (!RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repairNote))
                {
                    note = repairNote;
                    return false;
                }
                notes.Add(repairNote);
                if (!AddChoiceGold(ram, mech ? 280 : 160, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech) notes.Add("机械师检定：修复商队并获得额外酬金");
                break;
            }
            case "loot_caravan":
            {
                var supplies = PickVariedConsumables(2, Stage >= 3);
                foreach ((int itemId, int qty) in supplies)
                {
                    if (!RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string itemNote))
                    {
                        note = itemNote;
                        return false;
                    }
                    notes.Add(itemNote);
                }
                bool scout = hunter || mech;
                if (!AddChoiceGold(ram, scout ? 260 : 170, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (scout) notes.Add("猎人/机械师检定：精准搜刮，物资收益提高");
                break;
            }
            case "escort_safe":
            {
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    note = healNote;
                    return false;
                }
                notes.Add(healNote);
                bool guard = warrior || wrestler;
                if (!AddChoiceGold(ram, guard ? 420 : 240, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (guard) notes.Add("战士/摔跤手检定：稳妥护送商队，酬金提高");
                break;
            }
            case "shock_upgrade":
            {
                if (mech)
                {
                    notes.Add("机械师检定：稳定过载，安全完成电击强化");
                    if (!AddChoiceGold(ram, 180, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 15, true);
                    notes.Add(damaged > 0
                        ? "电击反噬：主角损失 15% 当前 HP（强制保留至少 1 HP）"
                        : "电击反噬被硬抗下来，主角 HP 未跌破 1");
                    if (!AddChoiceGold(ram, 100, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (!TryGrantChoiceChipOrGold(ram, 200, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech && TryFreeWeaponStarUp(ram, out string starNote))
                    notes.Add("电击强化：" + starNote);
                break;
            }
            case "decline_heal":
            {
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    note = healNote;
                    return false;
                }
                notes.Add(healNote);
                if (!AddChoiceGold(ram, nurse ? 180 : 90, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (nurse) notes.Add("护士检定：规范善后护理，额外获得酬谢");
                break;
            }
            case "hack_lock":
            {
                bool expert = mech || artist;
                int gearId = PickTieredEquipment(Stage, snap);
                if (RoguelikeOriginalNative.TryGrantItem(ram, gearId, 1, out string gearNote))
                    notes.Add(gearNote);
                else
                {
                    notes.Add($"军械库装备发放失败（{gearNote}），折算 +120 G");
                    if (!AddChoiceGold(ram, 120, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (!expert)
                {
                    int damaged = DamagePartyHpPercent(ram, 10, true);
                    if (damaged > 0) notes.Add("电子锁反制：主角损失 10% 当前 HP");
                }
                if (!AddChoiceGold(ram, expert ? 260 : 160, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (expert) notes.Add("机械师/艺术家检定：无损破解军械库门锁");
                break;
            }
            case "blast_door":
            {
                int cost = mech ? 80 : 140;
                if (!TrySpendChoiceGold(ram, cost, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                int gearId = PickTieredEquipment(Stage, snap);
                if (RoguelikeOriginalNative.TryGrantItem(ram, gearId, 1, out string gearNote))
                    notes.Add(gearNote);
                else
                {
                    notes.Add($"军械库装备发放失败（{gearNote}），折算 +100 G");
                    if (!AddChoiceGold(ram, 100, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (!(warrior || mech))
                {
                    int damaged = DamagePartyHpPercent(ram, 8, false);
                    if (damaged > 0) notes.Add("爆破冲击：全队损失 8% 当前 HP");
                }
                if (!AddChoiceGold(ram, 240, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech) notes.Add("机械师检定：改造起爆装置，爆破成本降低");
                if (warrior) notes.Add("战士检定：稳住爆破冲击，全队无伤");
                break;
            }
            case "collab_treat":
            {
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    note = healNote;
                    return false;
                }
                notes.Add(healNote);
                if (!AddChoiceGold(ram, nurse ? 280 : 140, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (nurse) notes.Add("护士检定：协作手术，治疗与酬劳提升");
                break;
            }
            case "buy_meds":
            {
                int cost = nurse ? 70 : 100;
                if (!TrySpendChoiceGold(ram, cost, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                if (!RoguelikeOriginalNative.TryGrantItem(ram, 24, 3, out string medNote))
                {
                    RoguelikeOriginalNative.TryAddGold(ram, cost, out _);
                    note = "医疗物资发放失败，已退还采购款：" + medNote;
                    return false;
                }
                notes.Add(medNote);
                if (RoguelikeOriginalNative.TryGrantItem(ram, 62, 2, out string extraNote))
                    notes.Add(extraNote);
                if (nurse)
                    notes.Add("护士检定：以同行价采购并获赠恢复补给");
                break;
            }
            case "enter_ring":
            {
                bool pro = wrestler || warrior;
                int pct = pro ? 8 : 20;
                int damaged = DamagePartyHpPercent(ram, pct, false);
                if (damaged > 0)
                    notes.Add($"擂台激战：全队损失 {pct}% 当前 HP（强制保留至少 1 HP）");
                if (!AddChoiceGold(ram, pro ? 460 : 300, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (pro) notes.Add("摔跤手/战士检定：掌控擂台节奏，赏金提高");
                break;
            }
            case "bet_small":
            {
                if (!TrySpendChoiceGold(ram, 80, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                if (_rng.Next(2) == 0)
                {
                    if (!AddChoiceGold(ram, 240, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                    notes.Add("押注命中，赢得 240 G 彩金");
                }
                else
                {
                    notes.Add("押注落空，80 G 筹码未能回本");
                }
                break;
            }
            case "crack_pod":
            {
                if (!TryGrantChoiceChipOrGold(ram, 200, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (!AddChoiceGold(ram, mech ? 240 : 170, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech)
                {
                    notes.Add("机械师检定：安全拆解辐射舱");
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 8, true);
                    int spDamaged = DamageVehiclesSpPercent(ram, 10);
                    if (damaged > 0) notes.Add("辐射泄漏：主角损失 8% 当前 HP");
                    if (spDamaged > 0) notes.Add("开启冲击：出战战车损失 10% 当前 SP（至少保留 10 SP）");
                }
                break;
            }
            case "salvage_outer":
            {
                if (RoguelikeOriginalNative.TryGrantItem(ram, 24, 2, out string itemNote))
                    notes.Add(itemNote);
                else
                    notes.Add($"恢复物资发放失败（{itemNote}），折算 +80 G");
                if (RoguelikeOriginalNative.TryGrantItem(ram, 29, 2, out string recoverNote))
                    notes.Add(recoverNote);
                if (!AddChoiceGold(ram, hunter || mech ? 240 : 160, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (hunter || mech) notes.Add("猎人/机械师检定：拆取外壳可用件，收益提高");
                break;
            }
            case "strip_engine":
            {
                if (TryFreeWeaponStarUp(ram, out string starNote))
                    notes.Add("拆解残骸：" + starNote);
                else
                {
                    notes.Add($"无法免费升星（{starNote}），折算 +180 G");
                    if (!AddChoiceGold(ram, 180, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (!AddChoiceGold(ram, mech ? 360 : 210, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech)
                {
                    notes.Add("机械师检定：拆下可用部件并整备战车");
                    if (RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repairNote))
                        notes.Add(repairNote);
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 6, true);
                    if (damaged > 0) notes.Add("残骸漏油：主角损失 6% 当前 HP");
                }
                break;
            }
            case "refuel_sp":
            {
                bool hasVehicle = RoguelikeOriginalNative.ActiveVehicleRecords(ram).Count > 0;
                int plateTargets = mech ? 3 : 2;
                int granted = 0;
                int unissued = 0;
                if (hasVehicle)
                {
                    for (int i = 0; i < plateTargets; i++)
                    {
                        if (RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 659, out _, autoEquip: false))
                            granted++;
                        else
                            unissued++;
                    }
                }
                else
                {
                    unissued = plateTargets;
                }
                if (granted > 0)
                    notes.Add($"从残骸上拆下 {granted} 个「装甲片100」放入战车仓库");
                if (unissued > 0)
                {
                    int salvageGold = unissued * 90;
                    if (!AddChoiceGold(ram, salvageGold, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                    notes.Add(hasVehicle
                        ? $"战车货架已满，未放入的 {unissued} 个装甲片折算赏金"
                        : "当前没有战车，完好装甲片已折算赏金");
                }
                if (mech) notes.Add("机械师检定：无损拆下额外装甲片");
                break;
            }
            case "ambush_truck":
            {
                bool pro = hunter || warrior;
                int pct = pro ? 8 : 18;
                int damaged = DamagePartyHpPercent(ram, pct, false);
                if (damaged > 0)
                    notes.Add($"伏击交战：全队损失 {pct}% 当前 HP（强制保留至少 1 HP）");
                if (!AddChoiceGold(ram, pro ? 480 : 310, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (pro) notes.Add("猎人/战士检定：反伏击成功，缴获更多赏金");
                break;
            }
            case "trade_black":
            {
                if (!TrySpendChoiceGold(ram, 180, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                if (!TryGrantUnownedChip(out string chipNote))
                {
                    notes.Add($"黑市芯片无法交付（{chipNote}），改换军械与补偿");
                    int gearId = PickTieredEquipment(Stage, snap);
                    if (RoguelikeOriginalNative.TryGrantItem(ram, gearId, 1, out string gearNote))
                        notes.Add(gearNote);
                    else
                        notes.Add($"军械发放失败（{gearNote}）");
                    if (!AddChoiceGold(ram, 220, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    notes.Add(chipNote);
                }
                break;
            }
            case "rest_deep":
            {
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    note = healNote;
                    return false;
                }
                notes.Add(healNote);
                int filled = RefillVehiclesSp(ram);
                if (filled > 0) notes.Add($"深休整备：补满 {filled} 台战车 SP");
                if (RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repairNote))
                    notes.Add(repairNote);
                if (!AddChoiceGold(ram, nurse ? 170 : 90, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (nurse) notes.Add("护士检定：深度护理并获赠补给费");
                break;
            }
            case "search_bunker":
            {
                int pct = hasDog ? 5 : 12;
                int damaged = DamagePartyHpPercent(ram, pct, false);
                if (damaged > 0)
                    notes.Add($"掩体探索：全队损失 {pct}% 当前 HP（强制保留至少 1 HP）");
                if (hasDog)
                {
                    notes.Add("随行犬波奇检定：提前嗅出暗雷，大幅降低损伤");
                }
                else
                {
                    int spDamaged = DamageVehiclesSpPercent(ram, 8);
                    if (spDamaged > 0) notes.Add("掩体落石：战车损失 8% 当前 SP（至少保留 10 SP）");
                }
                var supplies = PickVariedConsumables(2, Stage >= 3);
                foreach ((int itemId, int qty) in supplies)
                {
                    if (RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string itemNote))
                        notes.Add(itemNote);
                    else
                        notes.Add($"补给发放失败（{itemNote}）");
                }
                if (!AddChoiceGold(ram, hasDog || hunter ? 300 : 180, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (hunter) notes.Add("猎人检定：识别掩体藏物点，收益提高");
                break;
            }
            case "download_chip":
            {
                if (!TryGrantChoiceChipOrGold(ram, 220, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                bool expert = mech || artist;
                if (expert)
                {
                    notes.Add("机械师/艺术家检定：终端解码稳定，无反馈伤害");
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 10, true);
                    if (damaged > 0) notes.Add("终端反馈：主角损失 10% 当前 HP");
                }
                if (!AddChoiceGold(ram, expert ? 240 : 120, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                break;
            }
            case "extract_data":
            {
                bool expert = mech || artist;
                if (!AddChoiceGold(ram, expert ? 380 : 240, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (expert) notes.Add("机械师/艺术家检定：完整提取旧时代数据，收益提高");
                break;
            }
            case "guard_heavy":
            {
                bool pro = warrior || wrestler;
                int pct = pro ? 8 : 16;
                int damaged = DamagePartyHpPercent(ram, pct, false);
                if (damaged > 0)
                    notes.Add($"护卫交战：全队损失 {pct}% 当前 HP（强制保留至少 1 HP）");
                if (!AddChoiceGold(ram, pro ? 540 : 340, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (pro) notes.Add("战士/摔跤手检定：击退劫掠者，护卫赏金提高");
                break;
            }
            case "take_supplies":
            {
                var supplies = PickVariedConsumables(2, Stage >= 3);
                foreach ((int itemId, int qty) in supplies)
                {
                    if (!RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string itemNote))
                    {
                        note = itemNote;
                        return false;
                    }
                    notes.Add(itemNote);
                }
                bool scout = hunter || hasDog;
                if (!AddChoiceGold(ram, scout ? 260 : 170, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (scout) notes.Add("猎人/随行犬波奇检定：避开押运陷阱，额外回收补给");
                break;
            }
            case "calibrate_cunit":
            {
                if (TryFreeWeaponStarUp(ram, out string starNote))
                    notes.Add("C 装置校准：" + starNote);
                else
                {
                    notes.Add($"无法免费升星（{starNote}），折算 +200 G");
                    if (!AddChoiceGold(ram, 200, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (mech)
                {
                    notes.Add("机械师检定：C 装置校准完成并整备战车");
                    if (RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repairNote))
                        notes.Add(repairNote);
                    if (!AddChoiceGold(ram, 280, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    int spDamaged = DamageVehiclesSpPercent(ram, 8);
                    if (spDamaged > 0) notes.Add("校准反冲：战车损失 8% 当前 SP（至少保留 10 SP）");
                    if (!AddChoiceGold(ram, 140, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                break;
            }
            case "sell_chips":
            {
                if (!AddChoiceGold(ram, artist ? 460 : 320, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (artist) notes.Add("艺术家检定：抬高收购价，收益提高");
                break;
            }
            case "track_hound":
            {
                if (hasDog)
                {
                    notes.Add("随行犬波奇检定：循迹找到隐藏物资");
                    var supplies = PickVariedConsumables(2, Stage >= 3);
                    foreach ((int itemId, int qty) in supplies)
                    {
                        if (RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string itemNote))
                            notes.Add(itemNote);
                        else
                            notes.Add($"物资发放失败（{itemNote}）");
                    }
                    if (!AddChoiceGold(ram, 320, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    notes.Add("没有随行犬波奇，只能辨认同路车辙，收益有限");
                    if (!AddChoiceGold(ram, 130, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (hunter)
                {
                    if (!AddChoiceGold(ram, 100, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                    notes.Add("猎人检定：追踪经验补足路线，额外收益提高");
                }
                break;
            }
            case "mark_map":
            {
                bool scout = hunter || hasDog;
                if (!AddChoiceGold(ram, scout ? 280 : 170, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (scout) notes.Add("猎人/随行犬波奇检定：标记安全路线，回收收益提高");
                break;
            }
            case "buy_intel":
            {
                int cost = artist ? 100 : 140;
                if (!TrySpendChoiceGold(ram, cost, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                int gearId = PickTieredEquipment(Stage, snap);
                if (!RoguelikeOriginalNative.TryGrantItem(ram, gearId, 1, out string gearNote))
                {
                    RoguelikeOriginalNative.TryAddGold(ram, cost, out _);
                    note = "情报对应的军械发放失败，已退还情报费：" + gearNote;
                    return false;
                }
                notes.Add(gearNote);
                if (artist) notes.Add("艺术家检定：砍价成功，情报费用降低");
                if (hunter)
                {
                    if (!AddChoiceGold(ram, 120, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                    notes.Add("猎人检定：识破中间商，获得额外线索赏金");
                }
                break;
            }
            case "share_drinks":
            {
                int cost = artist ? 50 : 80;
                if (!TrySpendChoiceGold(ram, cost, out string payNote))
                {
                    note = payNote;
                    return false;
                }
                notes.Add(payNote);
                if (!RoguelikeOriginalNative.TryHealAllParty(ram, out string healNote))
                {
                    RoguelikeOriginalNative.TryAddGold(ram, cost, out _);
                    note = "请客休整失败，已退还酒钱：" + healNote;
                    return false;
                }
                notes.Add(healNote);
                if (!AddChoiceGold(ram, artist ? 240 : 160, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (artist) notes.Add("艺术家检定：酒桌谈笑融洽，获赠额外赏金");
                break;
            }
            case "harvest_core":
            {
                if (!TryGrantChoiceChipOrGold(ram, 220, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech)
                {
                    notes.Add("机械师检定：安全剥离巨兽核心");
                    if (!AddChoiceGold(ram, 380, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 10, false);
                    if (damaged > 0) notes.Add("核心腐蚀：全队损失 10% 当前 HP");
                    if (!AddChoiceGold(ram, 220, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                break;
            }
            case "scavenge_parts":
            {
                bool gotPart = false;
                if ((snap?.Vehicles.Count ?? 0) > 0)
                {
                    var part = PickHighGradeVehicleReward(Stage, snap);
                    if (part != null && RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, part.Id, out string partNote))
                    {
                        notes.Add(partNote);
                        gotPart = true;
                    }
                }
                if (!gotPart)
                {
                    notes.Add("无法带走战车部件，拆解材料折算 +180 G");
                    if (!AddChoiceGold(ram, 180, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                if (!AddChoiceGold(ram, mech ? 300 : 190, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech) notes.Add("机械师检定：拆取巨兽骸骨可用部件，收益提高");
                break;
            }
            case "align_dish":
            {
                bool expert = mech || artist;
                if (expert)
                {
                    notes.Add("机械师/艺术家检定：精准校准卫星天线");
                    if (!AddChoiceGold(ram, 380, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                    if (!TryGrantChoiceChipOrGold(ram, 150, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                else
                {
                    int damaged = DamagePartyHpPercent(ram, 10, true);
                    if (damaged > 0) notes.Add("校准失败反冲：主角损失 10% 当前 HP");
                    if (!AddChoiceGold(ram, 160, notes, ref rewardGold, out goldError))
                    {
                        note = goldError;
                        return false;
                    }
                }
                break;
            }
            case "strip_gold":
            {
                if (!AddChoiceGold(ram, mech ? 420 : 300, notes, ref rewardGold, out goldError))
                {
                    note = goldError;
                    return false;
                }
                if (mech) notes.Add("机械师检定：无损拆下卫星镀金层，收益提高");
                break;
            }
            default:
                note = $"暂未实现的奇遇选项：{opt.Id}";
                return false;
        }

        ClaimedStageSupport = true;
        ChoicesResolved++;
        ActiveChoiceEncounterId = null;
        CurrentNodes.RemoveAll(n => n.Kind == RogueEventKind.WastelandEncounter);
        TotalGoldEarned += rewardGold;
        note = $"废土奇遇「{enc.Title}」· {opt.Label}：" + string.Join(" · ", notes);
        return true;
    }

    private const int GoldOffset = 0x0219F768 - 0x02000000;
    private const int PartyOffset = 0x0219F7F4 - 0x02000000;
    private const int HumanBaseOffset = 0x021A0BCC - 0x02000000;
    private const int HumanStride = 0x70;
    private const int HumanHpOffset = 0x18;
    private const int VehicleBaseOffset = 0x021A1B8C - 0x02000000;
    private const int VehicleBaseVAddr = 0x021A1B8C;
    private const int VehicleStride = 0x256;

    private static ushort ReadU16(byte[] ram, int offset)
        => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(offset, 2));

    private static void WriteU16(byte[] ram, int offset, int value)
        => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
            ram.AsSpan(offset, 2), (ushort)Math.Clamp(value, 0, ushort.MaxValue));

    private static int DamagePartyHpPercent(byte[] ram, int pct, bool leadOnly)
    {
        if (ram == null || ram.Length < 0x400000 || pct <= 0) return 0;
        int rate = Math.Clamp(pct, 0, 100);
        var records = new List<int>();
        if (leadOnly)
        {
            int lead = unchecked((sbyte)ram[PartyOffset]);
            if (lead is >= 0 and < 10) records.Add(lead);
        }
        else
        {
            for (int slot = 0; slot < 3; slot++)
            {
                int rec = unchecked((sbyte)ram[PartyOffset + slot]);
                if (rec is >= 0 and < 10 && !records.Contains(rec)) records.Add(rec);
            }
        }
        int damaged = 0;
        foreach (int rec in records)
        {
            int hpAddr = HumanBaseOffset + rec * HumanStride + HumanHpOffset;
            int hp = ReadU16(ram, hpAddr);
            if (hp <= 1) continue;
            int loss = Math.Max(1, hp * rate / 100);
            int next = Math.Max(1, hp - loss);
            if (next >= hp) continue;
            WriteU16(ram, hpAddr, next);
            damaged++;
        }
        return damaged;
    }

    private static int DamageVehiclesSpPercent(byte[] ram, int pct)
    {
        if (ram == null || ram.Length < 0x400000 || pct <= 0) return 0;
        int rate = Math.Clamp(pct, 0, 100);
        int damaged = 0;
        foreach (int rec in RoguelikeOriginalNative.ActiveVehicleRecords(ram))
        {
            int spAddr = VehicleBaseOffset + rec * VehicleStride + 0x12;
            int sp = ReadU16(ram, spAddr);
            if (sp <= 10) continue;
            int loss = Math.Max(1, sp * rate / 100);
            int next = Math.Max(10, sp - loss);
            if (next >= sp) continue;
            WriteU16(ram, spAddr, next);
            damaged++;
        }
        return damaged;
    }

    private static int RefillVehiclesSp(byte[] ram)
    {
        if (ram == null || ram.Length < 0x400000) return 0;
        int filled = 0;
        foreach (int rec in RoguelikeOriginalNative.ActiveVehicleRecords(ram))
        {
            int v = VehicleBaseVAddr + rec * VehicleStride;
            int maxSp = RoguelikeOriginalNative.ComputeVehicleMaxSp(ram, v);
            if (maxSp <= 0) continue;
            int spAddr = VehicleBaseOffset + rec * VehicleStride + 0x12;
            int cur = ReadU16(ram, spAddr);
            if (cur >= maxSp) continue;
            WriteU16(ram, spAddr, maxSp);
            filled++;
        }
        return filled;
    }

    private static bool TrySpendChoiceGold(byte[] ram, int cost, out string note)
    {
        note = "";
        if (cost <= 0) return true;
        if (ram == null || ram.Length < 0x400000)
        {
            note = "ARM9 主存尚未就绪，无法结算资金。";
            return false;
        }
        long gold = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(GoldOffset, 4));
        if (gold < cost)
        {
            note = $"资金不足（需要 {cost} G，当前 {gold} G）。";
            return false;
        }
        if (!RoguelikeOriginalNative.TryAddGold(ram, -cost, out _))
        {
            note = "扣款失败。";
            return false;
        }
        note = $"-{cost} G";
        return true;
    }

    private static bool AddChoiceGold(byte[] ram, int amount, List<string> notes, ref int rewardGold, out string error)
    {
        error = "";
        if (amount <= 0) return true;
        if (!RoguelikeOriginalNative.TryAddGold(ram, amount, out _))
        {
            error = "奖励金币发放失败。";
            return false;
        }
        rewardGold += amount;
        notes.Add($"+{amount} G");
        return true;
    }

    private bool TryGrantUnownedChip(out string chipNote)
    {
        if (ActiveChipIds.Count >= EffectiveMaxChips)
        {
            chipNote = $"BS 战术芯片槽已满（最多 {EffectiveMaxChips} 枚）";
            return false;
        }
        var candidates = RogueTacticalChips.All.Where(c => !HasChip(c.Id)).ToList();
        if (candidates.Count == 0)
        {
            chipNote = "已拥有全部战术芯片";
            return false;
        }
        var chip = candidates[_rng.Next(candidates.Count)];
        if (!TryAddChip(chip.Id, out string addedNote))
        {
            chipNote = addedNote;
            return false;
        }
        chipNote = addedNote;
        return true;
    }

    private bool TryGrantChoiceChipOrGold(
        byte[] ram, int fallbackGold, List<string> notes, ref int rewardGold, out string error)
    {
        error = "";
        if (TryGrantUnownedChip(out string chipNote))
        {
            notes.Add(chipNote);
            return true;
        }
        notes.Add($"战术芯片无法获取（{chipNote}），折算 +{fallbackGold} G");
        return AddChoiceGold(ram, fallbackGold, notes, ref rewardGold, out error);
    }

    private static bool TryFreeWeaponStarUp(byte[] ram, out string starNote)
    {
        if (ram == null || ram.Length < 0x400000)
        {
            starNote = "ARM9 主存尚未就绪，无法免费升星。";
            return false;
        }
        foreach (int rec in RoguelikeOriginalNative.ActiveVehicleRecords(ram).OrderBy(x => x))
        {
            int v = VehicleBaseOffset + rec * VehicleStride;
            for (int partIndex = 4; partIndex <= 8; partIndex++)
            {
                int p = v + 0x14 + partIndex * 0x14;
                if (ReadU16(ram, p) == 0) continue;
                if (ram[p + 0x09] >= 3) continue;
                if (RoguelikeOriginalNative.TryModifyVehicleWeapon(
                        ram, rec, partIndex, lightweight: false, costGold: 0, out starNote))
                    return true;
                return false;
            }
        }
        starNote = "当前没有未满 3★ 的可升星战车武器";
        return false;
    }

    /// <summary>排除在独立肉鸽遭遇战中会触发原版合体/分裂脚本异常的怪物（外部配置 monsters.excludedMonsterIds）。</summary>
    internal static bool IsExcludedMonsterId(int monsterId) => RoguelikeConfig.IsMonsterExcluded(monsterId);

    private RogueEventNode CreateRandomMonsterNode(string id, RogueEventKind kind, string label, bool hasVehicle, int ownedVehicles)
    {
        var bountyLeads = s_bountyLeadMonsterIds.Value;
        int normalMaxId = RoguelikeConfig.GetNormalMonsterMaxId();
        var allValid = RoguelikeOriginalData.Monsters
            .Where(m => m.Id is >= 1 and <= RoguelikeOriginalData.MaxNativeBattleMonsterId && m.Id <= normalMaxId && m.Lvl > 0 && m.Hp > 0 && !string.IsNullOrWhiteSpace(m.Name))
            .Where(m => !RoguelikeConfig.IsMonsterExcluded(m.Id))
            .Where(m => !RoguelikeConfig.RequiresVehicleForMonster(m.Id) || hasVehicle)
            .Where(m => Stage >= RoguelikeConfig.GetMonsterMinStage(m.Id))
            .Where(m => !bountyLeads.Contains(m.Id))
            .ToList();

        // 按当前难度选择不同强度区间的常规怪物池（真实属性升序分位切片）
        var diff = CurrentDifficulty;
        var sortedValid = allValid
            .OrderBy(m => m.Hp + m.Atk * 8.0 + m.Defense * 6.0 + m.Spd * 3.0 + m.Lvl * 40.0)
            .ThenBy(m => m.Id)
            .ToList();
        List<RogueOriginalMonster> pool;
        if (sortedValid.Count >= 12)
        {
            int lo = Math.Clamp((int)Math.Floor(sortedValid.Count * diff.MonsterPoolMinPct), 0, sortedValid.Count - 1);
            int hi = Math.Clamp((int)Math.Ceiling(sortedValid.Count * diff.MonsterPoolMaxPct), lo + 1, sortedValid.Count);
            pool = sortedValid.GetRange(lo, hi - lo);
        }
        else
        {
            pool = sortedValid;
        }
        int preferPct = Math.Clamp(RoguelikeConfig.Current.Run.PreferMonsterPortraitPct, 0, 100);
        if (preferPct > 0 && _rng.Next(100) < preferPct)
        {
            var portraitPool = pool.Where(m => ResolveMonsterPortraitPath(m.Id) != null).ToList();
            if (portraitPool.Count > 0) pool = portraitPool;
        }
        RogueOriginalMonster lead;
        List<int[]> groups;
        lock (s_historyLock)
        {
            var unseen = pool.Where(m => !_seenMonsters.Contains(m.Id) && !s_recentMonsters.Contains(m.Id)).ToList();
            if (unseen.Count == 0)
            {
                s_recentMonsters.Clear();
                unseen = pool.Where(m => !_seenMonsters.Contains(m.Id)).ToList();
            }
            if (unseen.Count == 0)
            {
                _seenMonsters.Clear();
                unseen = pool;
            }

            lead = unseen[_rng.Next(unseen.Count)];
            _seenMonsters.Add(lead.Id);
            s_recentMonsters.Add(lead.Id);

            int count = kind == RogueEventKind.EliteBattle ? 2 : (Stage == 1 ? 1 : (_rng.Next(2) == 0 ? 1 : 2));
            groups = [new[] { lead.Id, count }];
            if (kind == RogueEventKind.EliteBattle && pool.Count > 1 && _rng.Next(2) == 0)
            {
                var allyFresh = pool.Where(m => m.Id != lead.Id && !_seenMonsters.Contains(m.Id) && !s_recentMonsters.Contains(m.Id)).ToList();
                var allyPool = allyFresh.Count > 0
                    ? allyFresh
                    : pool.Where(m => m.Id != lead.Id && !_seenMonsters.Contains(m.Id)).ToList();
                if (allyPool.Count == 0)
                    allyPool = pool.Where(m => m.Id != lead.Id).ToList();
                if (allyPool.Count > 0)
                {
                    var ally = allyPool[_rng.Next(allyPool.Count)];
                    _seenMonsters.Add(ally.Id);
                    s_recentMonsters.Add(ally.Id);
                    groups = [[lead.Id, 1], [ally.Id, 1]];
                }
            }
            SaveEncounterHistoryLocked();
        }

        byte bgId = PickRandomBackgroundId();
        var (targetHp, dmgScale, playerBoost, targetAtk, targetDef) = ComputeStageScaling(Stage, kind, lead.Id, ownedVehicles, DifficultyId);
        targetHp = Math.Max(1, (int)Math.Round(targetHp * CurrentMutator.EnemyHpMult));
        var economy = RoguelikeConfig.Current.Economy;
        int bountyRewardGold = kind == RogueEventKind.EliteBattle
            ? economy.EliteBattleBaseGold + Stage * economy.EliteBattlePerStageGold
            : economy.NormalBattleBaseGold + Stage * economy.NormalBattlePerStageGold;
        string title = groups.Count == 1
            ? $"{label}：{lead.DisplayName}"
            : $"{label}：{lead.DisplayName} 组合";
        // 遭遇战/精英战卡片不显示场景编号（Item #7）
        string desc = kind == RogueEventKind.EliteBattle
            ? "高回报精英编队 · 获胜解锁 +2 级特训"
            : "常规敌群 · 获胜可三选一战利品";

        return new RogueEventNode(
            id, kind, title, desc,
            groups.ToArray(), bgId, null, 0, null,
            TargetEnemyHp: targetHp, EnemyDamageScale: dmgScale, LeadMonsterId: lead.Id,
            PlayerDamageBoost: playerBoost, TargetEnemyAtk: targetAtk, TargetEnemyDef: targetDef,
            BountyRewardGold: bountyRewardGold);
    }

    private RogueEventNode CreateRandomBountyNode(string id, string label, RogueOriginalSnapshot? snap = null, int? stageOverride = null)
    {
        int effectiveStage = stageOverride ?? Stage;
        int ownedVehicles = snap?.Vehicles.Count ?? 0;
        var bounties = NativeEncounterCatalog.ListBounties();
        var candidates = new List<(NativeBountyInfo Bounty, List<int[]> Groups, int LeadId, byte BackgroundId, byte? BgmId, double PowerScore)>();
        foreach (var b in bounties)
        {
            var form = NativeEncounterCatalog.GetFormation(b.FormationId);
            if (form == null || form.Enemies.Length == 0) continue;
            var groups = new List<int[]>();
            int total = 0;
            double score = 0;
            foreach (var e in form.Enemies)
            {
                if (e.MonsterId is < 1 or > RoguelikeOriginalData.MaxNativeBattleMonsterId || e.Count <= 0) continue;
                int take = Math.Min(e.Count, NativeEncounterLauncher.MaxVisibleEnemies - total);
                if (take <= 0) break;
                groups.Add([e.MonsterId, take]);
                var m = RoguelikeOriginalData.Monster(e.MonsterId);
                if (m != null)
                    score += (m.Hp * 1.0 + m.Atk * 8.0 + m.Defense * 6.0 + m.Spd * 3.0 + m.Lvl * 40.0) * take;
                total += take;
            }
            if (groups.Count == 0) continue;
            int leadId = groups[0][0];
            candidates.Add((b, groups, leadId, form.BackgroundId ?? 0, form.BgmId, score));
        }

        candidates = candidates.Where(c =>
            !RoguelikeConfig.IsBountyExcluded(c.Bounty.Id)
            && c.Groups.All(g => !RoguelikeConfig.IsMonsterExcluded(g[0]))
        ).ToList();

        var economy = RoguelikeConfig.Current.Economy;
        int bountyBaseGold = economy.BountyBaseGold + effectiveStage * economy.BountyPerStageGold;
        if (candidates.Count == 0)
        {
            int fallbackLead = 14;
            var (fh, fd, fb, fa, fdef) = ComputeStageScaling(effectiveStage, RogueEventKind.BountyBoss, fallbackLead, ownedVehicles, DifficultyId);
            int fallbackHp = Math.Max(1, (int)Math.Round(fh * CurrentMutator.EnemyHpMult));
            int fallbackGold = (int)Math.Round(bountyBaseGold * 0.90f);
            return new(id, RogueEventKind.BountyBoss, $"{label}（回退编队）",
                $"高回报赏金编队 · 悬赏金 +{fallbackGold} G · 获胜解锁 +3 级特训",
                [[fallbackLead, 1]], 0, null, 0, null,
                TargetEnemyHp: fallbackHp, EnemyDamageScale: fd, LeadMonsterId: fallbackLead,
                PlayerDamageBoost: fb, TargetEnemyAtk: fa, TargetEnemyDef: fdef,
                BountyRewardGold: fallbackGold);
        }

        // 按原版赏金首属性综合强度从低到高严格升序排列；前期 BOSS 过滤高闪避/高防机制怪，避免打不动
        var ordered = candidates
            .OrderBy(c => c.PowerScore)
            .ThenBy(c => c.Bounty.Reward)
            .ThenBy(c => c.Bounty.Id)
            .ToList();

        var fairPool = ordered;
        if (effectiveStage <= 5)
        {
            var lowEvasion = ordered.Where(c =>
            {
                var m = RoguelikeOriginalData.Monster(c.LeadId);
                return m == null || (m.Spd <= 140 && m.Defense <= 220);
            }).ToList();
            if (lowEvasion.Count >= 3) fairPool = lowEvasion;
        }
        else if (effectiveStage <= 10)
        {
            var midEvasion = ordered.Where(c =>
            {
                var m = RoguelikeOriginalData.Monster(c.LeadId);
                return m == null || m.Spd <= 220;
            }).ToList();
            if (midEvasion.Count >= 3) fairPool = midEvasion;
        }

        int diffOffset = Math.Max(0, CurrentDifficulty.BountyStartRank);
        int tierSlot = Math.Max(0, (effectiveStage - 1) / 5);
        int pickedIdx = Math.Clamp(diffOffset + tierSlot, 0, Math.Max(0, fairPool.Count - 1));
        var chosen = fairPool[pickedIdx];

        byte bgId = chosen.BackgroundId;
        var (targetHp, dmgScale, playerBoost, targetAtk, targetDef) = ComputeStageScaling(effectiveStage, RogueEventKind.BountyBoss, chosen.LeadId, ownedVehicles, DifficultyId);
        targetHp = Math.Max(1, (int)Math.Round(targetHp * CurrentMutator.EnemyHpMult));
        float tierFactor = chosen.Bounty.Reward switch
        {
            <= 2000 => 0.90f,
            <= 8000 => 1.00f,
            <= 25000 => 1.12f,
            _ => 1.25f,
        };
        int bountyGold = (int)Math.Round(bountyBaseGold * tierFactor);
        string enemiesText = string.Join(" + ", chosen.Groups.Select(g =>
            $"{RoguelikeOriginalData.Monster(g[0])?.DisplayName ?? $"#{g[0]}"} ×{g[1]}"));

        return new(id, RogueEventKind.BountyBoss,
            $"{label}：{enemiesText}",
            $"原版赏金首 #{chosen.Bounty.Id} · 强度序 {pickedIdx + 1}/{ordered.Count} · 悬赏 +{bountyGold} G",
            chosen.Groups.ToArray(), bgId, chosen.BgmId, 0, null,
            TargetEnemyHp: targetHp, EnemyDamageScale: dmgScale, LeadMonsterId: chosen.LeadId,
            PlayerDamageBoost: playerBoost, TargetEnemyAtk: targetAtk, TargetEnemyDef: targetDef,
            BountyRewardGold: bountyGold);
    }

    private RogueVehiclePartDef? PickHighGradeVehicleReward(int stage, RogueOriginalSnapshot? snap)
    {
        if (snap == null || snap.Vehicles.Count == 0) return null;
        var allowedCats = new HashSet<int> { 12, 13 };
        foreach (var v in snap.Vehicles)
        {
            foreach (int hole in RoguelikeOriginalData.VehicleChassisHoles(v.Record))
            {
                if (hole == 1) allowedCats.Add(14);
                else if (hole == 2) allowedCats.Add(15);
                else if (hole == 3) allowedCats.Add(16);
            }
        }
        var pool = RoguelikeOriginalData.VehicleParts
            .Where(p => allowedCats.Contains(p.Cat) && !string.IsNullOrWhiteSpace(p.Name))
            .Where(p => p.Cat is 12 or 13 || p.Atk > 0)
            .ToList();
        if (pool.Count == 0) return null;
        var fitPool = pool.Where(p => p.Cat == 12 || snap.Vehicles.Any(v =>
        {
            int cWeight = p.Cat == 13 ? (v.Parts.FirstOrDefault(x => x.Index == 2)?.Weight ?? 0) : 0;
            return v.MaxSp + cWeight >= p.Weight + 60;
        })).ToList();
        if (fitPool.Count > 0) pool = fitPool;
        int targetTier = Math.Clamp(stage + 1, 2, 5);
        var exact = pool.Where(p => RoguelikeOriginalData.VehiclePartTier(p.Id) == targetTier).ToList();
        if (exact.Count == 0)
        {
            int nearest = pool.Min(p => Math.Abs(RoguelikeOriginalData.VehiclePartTier(p.Id) - targetTier));
            exact = pool.Where(p => Math.Abs(RoguelikeOriginalData.VehiclePartTier(p.Id) - targetTier) == nearest).ToList();
        }
        return exact[_rng.Next(exact.Count)];
    }

    private int PickHighGradeHumanGear(int targetStage, RogueOriginalSnapshot? snap)
    {
        var (activeJobs, hasDog) = GetPartyProfile(snap);
        var allGear = RoguelikeOriginalData.Items
            .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && !string.IsNullOrWhiteSpace(it.Name))
            .Where(it => RoguelikeOriginalData.CanPartyEquip(it.Id, activeJobs, hasDog))
            .ToList();
        if (allGear.Count == 0)
        {
            allGear = RoguelikeOriginalData.Items
                .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && !string.IsNullOrWhiteSpace(it.Name))
                .Where(it => !RoguelikeOriginalData.IsDogEquipment(it.Id) || hasDog)
                .ToList();
        }
        if (allGear.Count == 0) return 553;
        var named = allGear.Where(it => RoguelikeOriginalData.HasResolvedName(it.Id)).ToList();
        if (named.Count == 0) named = allGear;
        var effectful = named.Where(it => RoguelikeOriginalData.HasItemEffect(it.Id)).ToList();
        var pool = effectful.Count > 0 ? effectful : named;
        int targetTier = Math.Clamp(targetStage, 2, 5);
        var exact = pool.Where(it => RoguelikeOriginalData.ItemTier(it.Id) == targetTier).ToList();
        if (exact.Count == 0)
        {
            int nearest = pool.Min(it => Math.Abs(RoguelikeOriginalData.ItemTier(it.Id) - targetTier));
            exact = pool.Where(it => Math.Abs(RoguelikeOriginalData.ItemTier(it.Id) - targetTier) == nearest).ToList();
        }
        return exact[_rng.Next(exact.Count)].Id;
    }

    private int PickTieredEquipment(int stage, RogueOriginalSnapshot? snap)
    {
        var (activeJobs, hasDog) = GetPartyProfile(snap);
        var allGear = RoguelikeOriginalData.Items
            .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && !string.IsNullOrWhiteSpace(it.Name))
            .Where(it => RoguelikeOriginalData.CanPartyEquip(it.Id, activeJobs, hasDog))
            .ToList();
        if (allGear.Count == 0)
        {
            allGear = RoguelikeOriginalData.Items
                .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && !string.IsNullOrWhiteSpace(it.Name))
                .Where(it => !RoguelikeOriginalData.IsDogEquipment(it.Id) || hasDog)
                .ToList();
        }
        if (allGear.Count == 0) return 553;

        var namedGear = allGear
            .Where(it => RoguelikeOriginalData.HasResolvedName(it.Id))
            .ToList();
        var richStageGear = namedGear
            .Where(it => RoguelikeOriginalData.HasItemEffect(it.Id) && MatchesStageTier(stage, RoguelikeOriginalData.ItemTier(it.Id)))
            .ToList();
        var stageGear = namedGear
            .Where(it => MatchesStageTier(stage, RoguelikeOriginalData.ItemTier(it.Id)))
            .ToList();
        var richGear = namedGear.Where(it => RoguelikeOriginalData.HasItemEffect(it.Id)).ToList();
        var pool = richStageGear.Count > 0 ? richStageGear
            : stageGear.Count > 0 ? stageGear
            : richGear.Count > 0 ? richGear
            : namedGear.Count > 0 ? namedGear : allGear;
        return pool[_rng.Next(pool.Count)].Id;
    }

    private (int ItemId, int Qty)[] PickVariedConsumables(int count, bool highTier)
    {
        var result = new List<(int ItemId, int Qty)>();
        var recPool = RoguelikeOriginalData.Items
            .Where(it => it.Cat == 8 && it.Id is >= 1 and <= 255 && !string.IsNullOrWhiteSpace(it.Name))
            .Where(it => !RoguelikeOriginalData.IsDogEquipment(it.Id))
            .Where(it => highTier ? (it.Price >= 100 || RoguelikeOriginalData.HasItemEffect(it.Id)) : (it.Price <= 200))
            .ToList();
        var batPool = RoguelikeOriginalData.Items
            .Where(it => it.Cat == 9 && it.Id is >= 1 and <= 255 && !string.IsNullOrWhiteSpace(it.Name))
            .Where(it => !RoguelikeOriginalData.IsDogEquipment(it.Id))
            .ToList();

        if (recPool.Count > 0)
        {
            var rItem = recPool[_rng.Next(recPool.Count)];
            result.Add((rItem.Id, highTier ? 3 : 4));
        }
        else
        {
            result.Add((highTier ? 19 : 20, 3));
        }

        if (count >= 2)
        {
            if (batPool.Count > 0)
            {
                var bItem = batPool[_rng.Next(batPool.Count)];
                result.Add((bItem.Id, 2));
            }
            else
            {
                result.Add((highTier ? 64 : 61, 2));
            }
        }
        return result.ToArray();
    }

    private int? FindRecruitableRecord(RogueOriginalSnapshot? snap)
    {
        if (snap == null || !snap.Connected) return null;
        if (snap.Party.Take(3).All(slot => slot >= 0)) return null;
        var candidates = snap.Humans
            .Where(h => !h.IsAnimal && !h.Active && (snap.Party.Length <= 3 || snap.Party[3] != h.Record))
            .Select(h => h.Record)
            .ToList();
        if (candidates.Count == 0) return null;
        return candidates[_rng.Next(candidates.Count)];
    }

    private static RogueEventNode CreateRecruitNode(string id, int record, RogueOriginalSnapshot? snap)
    {
        var rec = snap?.Humans.FirstOrDefault(h => h.Record == record);
        string nm = rec?.Name ?? $"队员 #{record + 1}";
        string job = !string.IsNullOrWhiteSpace(rec?.JobName) ? rec.JobName : "冒险者";
        return new(id, RogueEventKind.RecruitAlly,
            $"增援招募：{nm}（{job}）",
            "加入队伍后等级自动与主角同步，可继续出击本战区。",
            null, 0, null, 0, null, RecruitRecord: record);
    }
}
