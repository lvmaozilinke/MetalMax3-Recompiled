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
    float TargetEnemyDef = 0f);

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
    (int ItemId, int Qty)[]? VehicleItems = null);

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
    public string CurrentMutatorId { get; set; } = "clear";
    public string SavedAt { get; set; } = "";
    public string Summary { get; set; } = "";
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
    internal const int MaxStages = 6;

    private readonly Random _rng = new();
    private readonly HashSet<int> _seenBounties = [];
    private readonly HashSet<int> _seenMonsters = [];
    private byte _lastBackgroundId = 255;

    internal int Stage { get; private set; } = 1;
    internal int ClearedBattles { get; private set; }
    internal bool Victory { get; private set; }
    internal bool ClaimedStageSupport { get; private set; }
    internal bool ClaimedPreBossSupply { get; private set; }
    internal List<RogueEventNode> CurrentNodes { get; } = [];
    internal List<RogueRewardOption> PendingRewards { get; } = [];
    internal List<RogueShopOffer> ShopOffers { get; } = [];
    internal List<RogueStarterKit> CurrentStarterChoices { get; } = [];
    internal RogueStageMutator CurrentMutator { get; private set; } = RogueStageMutators.All[0];
    internal RogueEventNode? ActiveBattleNode { get; private set; }

    internal void Reset()
    {
        Stage = 1;
        ClearedBattles = 0;
        Victory = false;
        ClaimedStageSupport = false;
        ClaimedPreBossSupply = false;
        CurrentNodes.Clear();
        PendingRewards.Clear();
        ShopOffers.Clear();
        CurrentMutator = RogueStageMutators.All[0];
        ActiveBattleNode = null;
        _seenBounties.Clear();
        _seenMonsters.Clear();
        _lastBackgroundId = 255;
        RollStarterChoices();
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

    internal void ContinueEndless()
    {
        Victory = false;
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
            }).ToList(),
            ShopOffers = ShopOffers.ToList(),
            SeenBounties = _seenBounties.ToList(),
            SeenMonsters = _seenMonsters.ToList(),
            CurrentMutatorId = CurrentMutator.Id,
            SavedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            Summary = $"{floorText} · {lvText} · 战车 {vehCount} 台 · {gold} G",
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
                r.VehicleItems.Count > 0 ? r.VehicleItems.Where(x => x.Length >= 2).Select(x => (x[0], x[1])).ToArray() : null));
        }
        ShopOffers.Clear();
        ShopOffers.AddRange(data.ShopOffers);
        _seenBounties.Clear();
        foreach (int id in data.SeenBounties) _seenBounties.Add(id);
        _seenMonsters.Clear();
        foreach (int id in data.SeenMonsters) _seenMonsters.Add(id);
        CurrentMutator = RogueStageMutators.Find(data.CurrentMutatorId);
        ActiveBattleNode = null;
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
        int cost = CurrentMutator.FreeShopReroll ? 0 : 50;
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
        note = cost == 0 ? "废土顺风 · 已免费刷新货架" : $"已刷新货架（-{cost} G）";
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

    internal static (int TargetHp, float DamageScale, float PlayerBoost, float TargetAtk, float TargetDef) ComputeStageScaling(int stage, RogueEventKind kind, int leadMonsterId)
    {
        int s = Math.Max(1, stage);
        // 适配主角初始 Lv.15 的数值曲线
        int normalHp = s switch
        {
            1 => 180,
            2 => 280,
            3 => 420,
            4 => 580,
            5 => 780,
            6 => 1000,
            _ => (int)Math.Clamp(Math.Round(1000.0 * Math.Pow(1.24, s - 6)), 1000, 55000),
        };
        int targetHp = kind switch
        {
            RogueEventKind.BountyBoss => s switch
            {
                1 => 420,
                2 => 680,
                3 => 980,
                4 => 1350,
                5 => 1750,
                6 => 2200,
                _ => (int)Math.Clamp(Math.Round(2200.0 * Math.Pow(1.28, s - 6)), 2200, 60000),
            },
            RogueEventKind.EliteBattle => (int)Math.Clamp(Math.Round(normalHp * 1.4), 1, 58000),
            _ => normalHp,
        };

        float targetAtk = s switch
        {
            1 => 48f,
            2 => 75f,
            3 => 110f,
            4 => 150f,
            5 => 195f,
            6 => 250f,
            _ => 250f * MathF.Pow(1.18f, s - 6),
        };
        float targetDef = s switch
        {
            1 => 35f,
            2 => 55f,
            3 => 80f,
            4 => 110f,
            5 => 145f,
            6 => 185f,
            _ => 185f * MathF.Pow(1.15f, s - 6),
        };
        var mon = RoguelikeOriginalData.Monster(leadMonsterId);
        float nativeAtk = Math.Max(15f, mon?.Atk ?? 30);
        float nativeDef = Math.Max(0f, mon?.Defense ?? 10);
        float dmgScale = Math.Clamp(MathF.Round((targetAtk / nativeAtk) * 100f) / 100f, 0.12f, 4.0f);
        float playerBoost = nativeDef > targetDef * 1.25f
            ? Math.Clamp(MathF.Round((nativeDef / Math.Max(15f, targetDef)) * 100f) / 100f, 1.0f, 5.0f)
            : 1.0f;
        return (targetHp, dmgScale, playerBoost, targetAtk, targetDef);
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
        return candidates[_rng.Next(candidates.Count)];
    }

    internal void GenerateShopOffers(RogueOriginalSnapshot? snap)
    {
        ShopOffers.Clear();
        var (activeJobs, hasDog) = GetPartyProfile(snap);
        var allGear = RoguelikeOriginalData.Items
            .Where(it => it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && !string.IsNullOrWhiteSpace(it.Name))
            .Where(it => RoguelikeOriginalData.CanPartyEquip(it.Id, activeJobs, hasDog))
            .ToList();

        var richGear = allGear.Where(it => RoguelikeOriginalData.HasItemEffect(it.Id)).ToList();
        var pool = richGear.Count >= 6 ? richGear : allGear;

        bool hasVehicle = snap?.Vehicles.Count > 0;
        int humanCount = hasVehicle ? 2 : 4;

        // 按战区进度筛选攻击/防御与价格递进的人类装备
        var tiered = pool
            .Where(it =>
            {
                var eff = RoguelikeOriginalData.ItemEffect(it.Id);
                int power = (eff?.Atk ?? 0) + (eff?.Def ?? 0);
                return Stage switch
                {
                    <= 2 => power <= 65 && it.Price <= 1200,
                    <= 4 => power is >= 15 and <= 130 && it.Price <= 3500,
                    <= 6 => power >= 30 || it.Price >= 1200,
                    _ => power >= 50 || it.Price >= 2000 || it.Price == 0,
                };
            })
            .OrderBy(_ => _rng.Next())
            .Take(humanCount)
            .ToList();
        if (tiered.Count < humanCount)
        {
            foreach (var it in pool.OrderBy(_ => _rng.Next()))
            {
                if (tiered.Count >= humanCount) break;
                if (tiered.All(x => x.Id != it.Id)) tiered.Add(it);
            }
        }

        int idx = 1;
        float discount = (100 - Math.Clamp(CurrentMutator.ShopDiscountPct, 0, 50)) / 100f;
        int humanCap = Stage switch { <= 2 => 450, <= 4 => 850, <= 6 => 1400, _ => Math.Min(3200, 900 + (Stage - 6) * 180) };
        int humanFloor = Stage switch { <= 2 => 180, <= 4 => 350, <= 6 => 600, _ => Math.Min(1800, 700 + (Stage - 6) * 80) };
        int vehCap = Stage switch { <= 2 => 700, <= 4 => 1300, <= 6 => 2200, _ => Math.Min(4200, 1400 + (Stage - 6) * 240) };
        int vehFloor = Stage switch { <= 2 => 350, <= 4 => 600, <= 6 => 1000, _ => Math.Min(2400, 1100 + (Stage - 6) * 120) };
        foreach (var it in tiered)
        {
            var eff = RoguelikeOriginalData.ItemEffect(it.Id);
            int power = (eff?.Atk ?? 0) + (eff?.Def ?? 0);
            int scaled = humanFloor + Math.Min(power * 3, Math.Max(0, humanCap - humanFloor));
            int rawPrice = Math.Clamp(it.Price > 0 ? Math.Min(it.Price, scaled) : scaled, humanFloor, humanCap);
            int price = Math.Max(50, (int)Math.Round(rawPrice * discount));
            ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = it.Id, Qty = 1, Price = price });
        }

        if (hasVehicle)
        {
            var vehWep = PickCompatibleVehicleWeapon(Stage, snap);
            if (vehWep != null)
            {
                int rawW = vehWep.Price > 0 ? Math.Clamp(vehWep.Price / 2, vehFloor, vehCap) : vehFloor + Stage * 60;
                int wPrice = Math.Max(150, (int)Math.Round(rawW * discount));
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = vehWep.Id, Qty = 1, Price = wPrice, IsVehiclePart = true });
            }
            var vehEng = PickTieredVehicleEngine(Stage);
            if (vehEng != null)
            {
                int rawE = vehEng.Price > 0 ? Math.Clamp(vehEng.Price / 2, vehFloor, vehCap) : vehFloor + Stage * 80;
                int ePrice = Math.Max(180, (int)Math.Round(rawE * discount));
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = vehEng.Id, Qty = 1, Price = ePrice, IsVehiclePart = true });
            }
            var consumables = PickVariedConsumables(1, Stage >= 3);
            foreach (var (cid, qty) in consumables)
            {
                var it = RoguelikeOriginalData.Item(cid);
                int unit = it?.Price is > 0 ? it.Price : 80;
                int price = Math.Clamp(unit * qty, 60, 1200);
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = cid, Qty = qty, Price = price });
            }
            if (RoguelikeOriginalData.VehiclePart(659) != null)
            {
                ShopOffers.Add(new RogueShopOffer { Id = $"shop_{idx++}", ItemId = 659, Qty = 1, Price = 80, IsVehiclePart = true });
            }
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
        CurrentNodes.Clear();
        if (ShopOffers.Count == 0) GenerateShopOffers(snap);

        int? recruitRecord = FindRecruitableRecord(snap);
        byte[]? liveRam = null;
        try { liveRam = NTRModern.WanHooks.MainRam; } catch { }

        bool isBountyStage = Stage == 3 || Stage == 6 || (Stage > MaxStages && Stage % 2 == 0);
        if (isBountyStage)
        {
            CurrentNodes.Add(CreateRandomBountyNode($"s{Stage}_boss",
                Stage == MaxStages ? "最终赏金首" : Stage > MaxStages ? $"无尽赏金首 #{Stage}" : $"赏金首 #{Stage}"));
            if (!ClaimedPreBossSupply && !ClaimedStageSupport)
            {
                (int ItemId, int Qty)[] preItems = Stage <= 3 ? [(20, 2), (62, 2)] : [(19, 2), (64, 2)];
                CurrentNodes.Add(new(
                    $"s{Stage}_presupply", RogueEventKind.SupplyCache,
                    "战前整备与全修",
                    "复活并回满全队 HP 与技能 · 全修战车破损/SP/弹药/炮弹。",
                    null, 0, null, Stage >= 6 ? 300 : 150, preItems, -1, IsPreBossSupply: true));
            }
            return;
        }

        bool hasVehicle = snap?.Vehicles.Count > 0;
        var normalNode = CreateRandomMonsterNode($"s{Stage}_normal", RogueEventKind.Battle, "遭遇战", hasVehicle);
        var eliteNode = CreateRandomMonsterNode($"s{Stage}_elite", RogueEventKind.EliteBattle, "精英战", hasVehicle);
        CurrentNodes.Add(normalNode);
        CurrentNodes.Add(eliteNode);

        if (!ClaimedStageSupport)
        {
            if (Stage == 2 || Stage == 4)
            {
                int randVeh = PickRandomUnownedVehicle(snap, liveRam);
                if (randVeh >= 0)
                {
                    CurrentNodes.Add(new($"s{Stage}_vehicle_{randVeh}", RogueEventKind.AcquireVehicle,
                        $"空投战车：{RoguelikeOriginalData.VehicleDefaultName(randVeh)}",
                        "随机空投原版战车，接收时已全修并补满 SP 与弹药。",
                        null, 0, null, 0, null, VehicleRecord: randVeh));
                    return;
                }
            }
            if (recruitRecord is { } r)
            {
                CurrentNodes.Add(CreateRecruitNode($"s{Stage}_recruit", r, snap));
            }
            else
            {
                int roll = _rng.Next(3);
                if (roll == 0)
                {
                    var supplyItems = PickVariedConsumables(2, Stage >= 4);
                    int bonusGold = 150 + Math.Min(Stage, 12) * 50;
                    CurrentNodes.Add(new($"s{Stage}_supply", RogueEventKind.SupplyCache,
                        "荒野补给箱",
                        "领取物资 · 复活并回满 HP/技能 · 全修战车。",
                        null, 0, null, bonusGold, supplyItems));
                }
                else if (roll == 1)
                {
                    CurrentNodes.Add(new($"s{Stage}_workshop", RogueEventKind.SupplyCache,
                        "战地改装工坊",
                        "全队攻击/战斗/驾驶/破坏永久 +5 · 全修战车与回满状态。",
                        null, 0, null, 80, null));
                }
                else
                {
                    int gearId = PickTieredEquipment(Stage, snap);
                    string gn = RoguelikeOriginalData.Item(gearId)?.DisplayName ?? $"#{gearId}";
                    CurrentNodes.Add(new($"s{Stage}_blackmarket", RogueEventKind.SupplyCache,
                        $"废土黑市箱：{gn}",
                        "意外缴获装备 · 空槽自动穿戴 · 附带 150G 与回复。",
                        null, 0, null, 150, [(gearId, 1)]));
                }
            }
        }
    }

    internal void GeneratePostBattleRewards(RogueEventNode clearedNode, RogueOriginalSnapshot? snap = null)
    {
        PendingRewards.Clear();
        ClearedBattles++;
        ActiveBattleNode = clearedNode;

        int gearId = PickTieredEquipment(Stage, snap);
        int gearGold = Stage <= 2 ? 150 : Stage <= 5 ? 300 : 450;
        string gearName = RoguelikeOriginalData.Item(gearId)?.DisplayName ?? $"#{gearId}";
        PendingRewards.Add(new(
            "gear",
            $"武装：{gearName}",
            "空槽位自动穿戴 · 附带启动资金",
            gearGold, 0, false, [(gearId, 1)]));

        (int lvGain, int gold, int exp) = clearedNode.Kind switch
        {
            RogueEventKind.BountyBoss => (3, 800, 300),
            RogueEventKind.EliteBattle => (2, 350, 120),
            _ => (1, 200, 60),
        };
        lvGain += CurrentMutator.ExtraTrainLevels;
        gold = (int)Math.Round(gold * CurrentMutator.GoldMultiplier);
        PendingRewards.Add(new(
            "train",
            $"战地特训与全军整备（+{lvGain} 级）",
            "全队升级增伤 · 复活并回满 HP/技能 · 全修战车并补满 SP 与弹药",
            gold, exp, true, [], LevelGain: lvGain, RepairVehicles: true));

        // 开启战利品宝箱：恢复/战斗道具各 1 种 + 人类装备 1 件 + 兼容战车武器 1 件（无车折算 250G）
        var chestConsumables = PickVariedConsumables(2, Stage >= 3);
        int chestHumanGearId = PickTieredEquipment(Stage, snap);
        var chestItems = new List<(int ItemId, int Qty)>(chestConsumables)
        {
            (chestHumanGearId, 1),
        };
        var chestVehWep = PickCompatibleVehicleWeapon(Stage, snap);
        (int ItemId, int Qty)[]? chestVehItems = chestVehWep != null ? [(chestVehWep.Id, 1)] : null;
        int chestBonusGold = chestVehWep == null ? 250 : 0;
        string chestDesc = chestVehWep != null
            ? "随机恢复/战斗道具各 1 · 人类装备 1 · 适配战车武器 1"
            : "随机恢复/战斗道具各 1 · 人类装备 1 · 暂未拥有战车折算 +250 G";
        PendingRewards.Add(new(
            "chest",
            "开启战利品宝箱",
            chestDesc,
            chestBonusGold, 0, false, chestItems.ToArray(), VehicleItems: chestVehItems));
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
        foreach ((int itemId, int qty) in option.Items)
        {
            if (!RoguelikeOriginalNative.TryGrantItem(ram, itemId, qty, out string n)) { note = n; return false; }
            notes.Add(n);
        }
        if (option.VehicleItems is { Length: > 0 })
        {
            foreach ((int vItemId, _) in option.VehicleItems)
            {
                if (RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, vItemId, out string vn))
                {
                    notes.Add(vn);
                }
                else
                {
                    RoguelikeOriginalNative.TryAddGold(ram, 250, out _);
                    notes.Add("战车货架已满，已折算 +250 G");
                }
            }
        }

        bool isFinalVictory = ActiveBattleNode?.Kind == RogueEventKind.BountyBoss && Stage == MaxStages;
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
            if (!RoguelikeOriginalNative.TryGrantVehicle(ram, node.VehicleRecord, out note)) return false;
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
            if (RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repNote))
                notes.Add(repNote);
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

    private RogueEventNode CreateRandomMonsterNode(string id, RogueEventKind kind, string label, bool hasVehicle)
    {
        var allValid = RoguelikeOriginalData.Monsters
            .Where(m => m.Id is >= 1 and <= RoguelikeOriginalData.MaxNativeBattleMonsterId && m.Lvl > 0 && m.Hp > 0 && !string.IsNullOrWhiteSpace(m.Name))
            .Where(m => hasVehicle || m.Id is not (328 or 344))
            .Where(m => Stage >= 20 || m.Id != 513)
            .Where(m => Stage >= 8 || m.Id is not (455 or 476))
            .ToList();

        var tiered = Stage switch
        {
            <= 2 => allValid.Where(m => m.Lvl <= 22 && m.Defense <= 55).ToList(),
            <= 5 => allValid.Where(m => m.Lvl <= 45 && m.Defense <= 160).ToList(),
            _ => allValid,
        };
        if (tiered.Count < 8) tiered = allValid;

        var withPortrait = tiered.Where(m => ResolveMonsterPortraitPath(m.Id) != null).ToList();
        var pool = withPortrait.Count >= 10 ? withPortrait : tiered;

        var unseen = pool.Where(m => !_seenMonsters.Contains(m.Id)).ToList();
        if (unseen.Count == 0)
        {
            _seenMonsters.Clear();
            unseen = pool;
        }

        var lead = unseen[_rng.Next(unseen.Count)];
        _seenMonsters.Add(lead.Id);

        int count = kind == RogueEventKind.EliteBattle ? 2 : (Stage == 1 ? 1 : (_rng.Next(2) == 0 ? 1 : 2));
        var groups = new List<int[]> { new[] { lead.Id, count } };
        if (kind == RogueEventKind.EliteBattle && pool.Count > 1 && _rng.Next(2) == 0)
        {
            var allyPool = pool.Where(m => m.Id != lead.Id && m.Lvl <= lead.Lvl + 8 && m.Atk <= Math.Max(15, lead.Atk) * 1.5).ToList();
            if (allyPool.Count > 0)
            {
                var ally = allyPool[_rng.Next(allyPool.Count)];
                groups = [[lead.Id, 1], [ally.Id, 1]];
            }
        }

        byte bgId = PickRandomBackgroundId();
        var (targetHp, dmgScale, playerBoost, targetAtk, targetDef) = ComputeStageScaling(Stage, kind, lead.Id);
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
            PlayerDamageBoost: playerBoost, TargetEnemyAtk: targetAtk, TargetEnemyDef: targetDef);
    }

    private RogueEventNode CreateRandomBountyNode(string id, string label)
    {
        var bounties = NativeEncounterCatalog.ListBounties();
        var candidates = new List<(NativeBountyInfo Bounty, List<int[]> Groups, int LeadId, byte BackgroundId, byte? BgmId, bool HasPng)>();
        foreach (var b in bounties)
        {
            var form = NativeEncounterCatalog.GetFormation(b.FormationId);
            if (form == null || form.Enemies.Length == 0) continue;
            var groups = new List<int[]>();
            int total = 0;
            foreach (var e in form.Enemies)
            {
                if (e.MonsterId is < 1 or > RoguelikeOriginalData.MaxNativeBattleMonsterId || e.Count <= 0) continue;
                int take = Math.Min(e.Count, NativeEncounterLauncher.MaxVisibleEnemies - total);
                if (take <= 0) break;
                groups.Add([e.MonsterId, take]);
                total += take;
            }
            if (groups.Count == 0) continue;
            int leadId = groups[0][0];
            candidates.Add((b, groups, leadId, form.BackgroundId ?? 0, form.BgmId, ResolveMonsterPortraitPath(leadId) != null));
        }

        if (candidates.Count == 0)
        {
            int fallbackLead = 14;
            var (fh, fd, fb, fa, fdef) = ComputeStageScaling(Stage, RogueEventKind.BountyBoss, fallbackLead);
            return new(id, RogueEventKind.BountyBoss, $"{label}（回退编队）",
                "高回报赏金编队 · 获胜解锁 +3 级特训",
                [[fallbackLead, 1]], 0, null, 0, null,
                TargetEnemyHp: fh, EnemyDamageScale: fd, LeadMonsterId: fallbackLead,
                PlayerDamageBoost: fb, TargetEnemyAtk: fa, TargetEnemyDef: fdef);
        }

        // 限制极后期/特殊机制赏金首（激钢钻虎、神风女王、激刚钻师）
        var stageAllowed = candidates.Where(c =>
        {
            if (Stage < 20 && (c.Bounty.Id == 30 || c.Groups.Any(g => g[0] == 513))) return false;
            if (Stage < 8 && c.Groups.Any(g => g[0] is 455 or 476)) return false;
            return true;
        }).ToList();
        if (stageAllowed.Count > 0) candidates = stageAllowed;

        var levelTiered = Stage switch
        {
            <= 3 => candidates.Where(c => c.Groups.Max(g => RoguelikeOriginalData.Monster(g[0])?.Lvl ?? 1) <= 35).ToList(),
            <= 6 => candidates.Where(c => c.Groups.Max(g => RoguelikeOriginalData.Monster(g[0])?.Lvl ?? 1) <= 55).ToList(),
            _ => candidates,
        };
        if (levelTiered.Count > 0) candidates = levelTiered;

        var unseen = candidates.Where(c => !_seenBounties.Contains(c.Bounty.Id)).ToList();
        if (unseen.Count == 0)
        {
            _seenBounties.Clear();
            unseen = candidates;
        }
        var preferred = unseen.Where(c => c.HasPng).ToList();
        var pickPool = preferred.Count > 0 ? preferred : unseen;
        var chosen = pickPool[_rng.Next(pickPool.Count)];
        _seenBounties.Add(chosen.Bounty.Id);

        byte bgId = chosen.BackgroundId;
        var (targetHp, dmgScale, playerBoost, targetAtk, targetDef) = ComputeStageScaling(Stage, RogueEventKind.BountyBoss, chosen.LeadId);
        string enemiesText = string.Join(" + ", chosen.Groups.Select(g =>
            $"{RoguelikeOriginalData.Monster(g[0])?.DisplayName ?? $"#{g[0]}"} ×{g[1]}"));

        return new(id, RogueEventKind.BountyBoss,
            $"{label}：{enemiesText}",
            $"原版赏金首 #{chosen.Bounty.Id} · 获胜解锁 +3 级特训",
            chosen.Groups.ToArray(), bgId, chosen.BgmId, 0, null,
            TargetEnemyHp: targetHp, EnemyDamageScale: dmgScale, LeadMonsterId: chosen.LeadId,
            PlayerDamageBoost: playerBoost, TargetEnemyAtk: targetAtk, TargetEnemyDef: targetDef);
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

        var richGear = allGear.Where(it => RoguelikeOriginalData.HasItemEffect(it.Id)).ToList();
        var basePool = richGear.Count >= 6 ? richGear : allGear;

        List<RogueOriginalItem> tierPool = stage switch
        {
            <= 2 => basePool.Where(it => it.Price is >= 0 and <= 1000).ToList(),
            <= 5 => basePool.Where(it => it.Price is >= 300 and <= 3000).ToList(),
            _ => basePool.Where(it => it.Price >= 1000 || it.Price == 0).ToList(),
        };
        if (tierPool.Count == 0) tierPool = basePool;
        return tierPool[_rng.Next(tierPool.Count)].Id;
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
