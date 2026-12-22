using System.Text;
using MetalMax3.NativeGame;

namespace MetalMax3.Roguelike;

/// <summary>可存档的 xorshift64* 随机数发生器；不依赖 System.Random 的内部实现。</summary>
internal struct RogueRng
{
    private ulong _state;

    public RogueRng(ulong seed)
    {
        _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    }

    public ulong State => _state;

    public ulong Next()
    {
        ulong x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return x * 2685821657736338717UL;
    }

    public int Next(int maxExclusive)
    {
        if (maxExclusive <= 1) return 0;
        return (int)(Next() % (ulong)maxExclusive);
    }

    public int Range(int minInclusive, int maxInclusive)
    {
        if (maxInclusive <= minInclusive) return minInclusive;
        return minInclusive + Next(maxInclusive - minInclusive + 1);
    }

    public bool Percent(int chance)
    {
        if (chance <= 0) return false;
        if (chance >= 100) return true;
        return Next(100) < chance;
    }

    public void Shuffle<T>(IList<T> list)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}

internal static class RogueContent
{
    public const int FinalStage = 9;
    public const int BaseStartingGold = 120;
    public const int ArmorCap = 60;
    public const int ShopRepairPrice = 40;
    public const int ShopRepairAmount = 8;
    public const int RestHealAmount = 8;
    public const int MaxEnemiesPerBattle = 6;
    public const int BossGoldStage3 = 240;
    public const int BossGoldStage6 = 420;
    public const int BossGoldStage9 = 700;

    public static readonly RogueRoleDef[] Roles =
    {
        new("hunter", "赏金猎人", "雷恩", "猎",
            "老练的荒野猎手，擅长把每一场胜利换成更多金币。",
            "战斗金币奖励 +15%", 15, 0, 0,
            new[] { "c_ap", "c_fortune" }, null),
        new("mechanic", "拾荒机师", "米拉", "机",
            "能把废铁修成战力，也熟悉每一家流浪商店的底价。",
            "商店价格 -25% · 初始装备「猎犬雷达」", 0, 25, 0,
            new[] { "c_scanner", "c_smoke" }, "e_radar"),
        new("medic", "战地医师", "苏", "医",
            "见惯伤亡，总能在出发前把战车调到最佳状态。",
            "装甲减伤 +10% · 携带更多应急道具", 0, 10, 10,
            new[] { "c_smoke", "c_smoke", "c_ap" }, null),
    };

    public static readonly RogueVehicleDef[] Vehicles =
    {
        new("v_scout", "赤焰越野", "赤", "均衡突击",
            "火力与防护均衡的赤色越野，适合任何猎手。", 2, 5, 0),
        new("v_bastion", "钢铁堡垒", "壁", "重装防护",
            "厚重的移动堡垒，用装甲换掉一切花哨。", 0, 25, 0),
        new("v_wind", "疾风摩托", "风", "高速掠袭",
            "轻快而危险，靠追击悬赏赚取额外金币。", 1, 5, 15),
    };

    public static readonly RogueItemDef[] Items =
    {
        new("w_mg", RogueItemKind.Weapon, "链式机炮",
            "稳定的旧时代机炮。火力 +2。", 85, 1, Firepower: 2),
        new("w_flame", RogueItemKind.Weapon, "炎爆喷射器",
            "把整片敌群拖进火海。火力 +4。", 135, 2, Firepower: 4),
        new("w_rail", RogueItemKind.Weapon, "轨道电磁炮",
            "充能一次，贯穿装甲。火力 +6。", 210, 3, Firepower: 6),
        new("w_siege", RogueItemKind.Weapon, "攻坚破城炮",
            "为攻城战而生的怪物。火力 +8。", 260, 3, Firepower: 8),

        new("e_plating", RogueItemKind.Equipment, "复合装甲板",
            "几层钢板聊胜于无。装甲减伤 +8%。", 80, 1, ArmorPercent: 8),
        new("e_reactive", RogueItemKind.Equipment, "反应装甲",
            "提前引爆来袭弹药。装甲减伤 +14%。", 140, 2, ArmorPercent: 14),
        new("e_radar", RogueItemKind.Equipment, "猎犬雷达",
            "提前锁定悬赏目标。战斗金币奖励 +15%。", 110, 2, BountyPercent: 15),
        new("e_cooling", RogueItemKind.Equipment, "冷却增压器",
            "火力 +2，装甲减伤 +4%。", 130, 2, Firepower: 2, ArmorPercent: 4),
        new("e_seismic", RogueItemKind.Equipment, "地震悬架",
            "装甲减伤 +8%，战斗金币奖励 +10%。", 180, 3, ArmorPercent: 8, BountyPercent: 10),

        new("c_ap", RogueItemKind.Consumable, "穿甲弹",
            "下一场战斗：开场炮击伤害 +12（可叠加）。", 35),
        new("c_smoke", RogueItemKind.Consumable, "烟幕弹",
            "下一场战斗：每个敌群各少 1 名敌人（每群至少留 1 名）。", 30),
        new("c_fortune", RogueItemKind.Consumable, "幸运徽章",
            "下一场战斗胜利金币 +50%（可叠加）。", 45),
        new("c_scanner", RogueItemKind.Consumable, "拾荒扫描仪",
            "下一场战斗胜利后，必定额外掉落一件武器或装备。", 55),
    };

    public static readonly RogueEventDef[] Events =
    {
        new("smoldering_wreck", "骸", "冒烟的残骸",
            "一辆烧焦的旧战车斜陷在沙丘里，引擎舱还在冒着白烟。",
            new[] { "拆下复合装甲", "抽出残余燃油", "不想浪费时间" },
            new[] { "获得 8 点装甲强化", "获得 25 金币", "直接离开" }),
        new("one_eye_vendor", "商", "独眼商贩",
            "一个背着铁箱的独眼商贩拦住去路，他的货可不太干净。",
            new[] { "买下军用穿甲弹", "用烟幕弹换改装件", "挥手告别" },
            new[] { "花费 25 金币，获得 1 枚穿甲弹", "消耗 1 枚烟幕弹，永久火力 +1", "什么也不发生" }),
        new("wishing_machine", "机", "旧时代售货机",
            "锈迹斑斑的自动售货机还在运转，屏幕上滚动着难以辨认的旧时代广告。",
            new[] { "投入 30 金币试试手气", "朝机器开一炮", "转身离开" },
            new[] { "花费 30 金币，获得随机消耗品 ×2", "花费 20 金币维修费，永久火力 +1", "什么也不发生" }),
        new("silent_convoy", "队", "沉默的车队",
            "三辆无人驾驶的货车停成一线，车厢里传来微弱的电流声。",
            new[] { "扫描车厢", "撬开货箱", "绕道离开" },
            new[] { "消耗 1 枚拾荒扫描仪，获得一件随机装备", "获得 35 金币，或惊动守卫损失 20 金币", "什么也不发生" }),
        new("wasteland_roulette", "盘", "废土轮盘",
            "一台改装赌博机占据了岔路中央，投币口闪着诱人的红光。",
            new[] { "押注 25 金币", "押注 60 金币", "砸了它" },
            new[] { "55% 赢得 50 金币，否则失去赌注", "55% 赢得 120 金币，否则失去赌注", "获得 1 枚幸运徽章，损失 5 金币" }),
        new("stray_dog", "犬", "机械流浪犬",
            "一台浑身弹痕的机械犬蹲在路中央，它没有攻击，只是摇晃着半截铁尾巴。",
            new[] { "收留它", "给它一枚烟幕弹", "绕开它" },
            new[] { "获得装备「猎犬雷达」；若已拥有则获得 40 金币", "消耗 1 枚烟幕弹，获得 1 枚幸运徽章", "什么也不发生" }),
        new("repair_station", "站", "废弃维修站",
            "旧时代的自动维修站还亮着待机灯，只是库存所剩无几。",
            new[] { "拿取备用零件", "拆解备用发动机", "离开" },
            new[] { "装甲 +5，获得 1 枚穿甲弹", "永久火力 +1", "什么也不发生" }),
        new("mirage", "楼", "海市蜃楼",
            "地平线上浮现出一座完好的城市，空气里却没有半点汽油味。",
            new[] { "追逐幻影", "原地休整", "继续赶路" },
            new[] { "获得一件随机武器或装备", "装甲 +6，获得 1 枚烟幕弹", "什么也不发生" }),
    };

    private static readonly Dictionary<string, RogueRoleDef> RoleMap = Roles.ToDictionary(x => x.Id);
    private static readonly Dictionary<string, RogueVehicleDef> VehicleMap = Vehicles.ToDictionary(x => x.Id);
    private static readonly Dictionary<string, RogueItemDef> ItemMap = Items.ToDictionary(x => x.Id);
    private static readonly Dictionary<string, RogueEventDef> EventMap = Events.ToDictionary(x => x.Id);

    public static RogueRoleDef Role(string? id) =>
        id != null && RoleMap.TryGetValue(id, out var role) ? role : Roles[0];

    public static RogueVehicleDef Vehicle(string? id) =>
        id != null && VehicleMap.TryGetValue(id, out var vehicle) ? vehicle : Vehicles[0];

    public static RogueItemDef? Item(string? id) =>
        id != null && ItemMap.TryGetValue(id, out var item) ? item : null;

    public static RogueEventDef? Event(string? id) =>
        id != null && EventMap.TryGetValue(id, out var def) ? def : null;

    public static string EnemyName(int monsterId)
    {
        var info = NativeEncounterCatalog.GetEnemy(monsterId);
        if (info is null) return "未知敌人";
        return Sanitize(info.Name);
    }

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace('□', '？').Replace('\uFFFD', '？');
    }

    public static string ActName(int stage) => stage switch
    {
        <= 3 => "第一幕 · 锈蚀荒原",
        <= 6 => "第二幕 · 废铁峡谷",
        _ => "第三幕 · 熔核要塞",
    };

    public static string StageLabel(int stage) => $"第 {Math.Clamp(stage, 1, FinalStage)} / {FinalStage} 站";

    public static string KindDisplay(RogueRoomKind kind) => kind switch
    {
        RogueRoomKind.Battle => "遭遇战",
        RogueRoomKind.Elite => "精英战",
        RogueRoomKind.Boss => "首领战",
        RogueRoomKind.Event => "事件",
        RogueRoomKind.Shop => "商店",
        RogueRoomKind.Rest => "休整",
        _ => "未知",
    };

    public static readonly int[] BossIdsByStage = { 0, 0, 0, 414, 0, 0, 416, 0, 0, 417 };

    public static bool IsBossId(int id) => id is 414 or 416 or 417 or 421 or 422 or 425 or 426 or 430 or 431 or 432 or 441 or 442 or 443 or 446 or 447 or 450 or 452 or 455 or 456 or 467;

    public static int ArmorFor(RogueRunState state)
    {
        var role = Role(state.RoleId);
        var vehicle = Vehicle(state.VehicleId);
        var gear = Item(state.EquipmentId);
        int armor = vehicle.ArmorPercent + role.ArmorPercent + (gear?.ArmorPercent ?? 0) + state.BonusArmor;
        return Math.Clamp(armor, 0, ArmorCap);
    }

    public static int FirepowerFor(RogueRunState state)
    {
        var vehicle = Vehicle(state.VehicleId);
        var weapon = Item(state.WeaponId);
        var gear = Item(state.EquipmentId);
        return Math.Max(0, vehicle.Firepower + (weapon?.Firepower ?? 0) + (gear?.Firepower ?? 0) + state.BonusFirepower);
    }

    public static int BountyPercentFor(RogueRunState state)
    {
        var role = Role(state.RoleId);
        var vehicle = Vehicle(state.VehicleId);
        var gear = Item(state.EquipmentId);
        return Math.Max(0, role.BountyPercent + vehicle.BountyPercent + (gear?.BountyPercent ?? 0));
    }

    public static int DiscountPercentFor(RogueRunState state) => Math.Clamp(Role(state.RoleId).DiscountPercent, 0, 50);

    public static int DiscountedPrice(RogueRunState state, RogueItemDef item)
    {
        int discount = DiscountPercentFor(state);
        int raw = item.Price * (100 - discount) / 100;
        return Math.Max(1, raw / 5 * 5);
    }

    public static int ItemCount(RogueRunState state, string itemId) =>
        state.Items.TryGetValue(itemId, out var count) ? count : 0;

    public static void AddItem(RogueRunState state, string itemId, int count = 1)
    {
        if (count <= 0) return;
        state.Items[itemId] = ItemCount(state, itemId) + count;
    }

    public static bool RemoveItem(RogueRunState state, string itemId, int count = 1)
    {
        int have = ItemCount(state, itemId);
        if (have < count) return false;
        if (have == count) state.Items.Remove(itemId);
        else state.Items[itemId] = have - count;
        return true;
    }

    /// <summary>烟幕弹使最多 smoke 个（原本不止 1 人的）敌群各少 1 名敌人。</summary>
    public static List<RogueEnemyGroup> EffectiveGroups(RogueEncounter encounter, int smoke)
    {
        var groups = encounter.Groups
            .Where(g => g.Count > 0)
            .Select(g => new RogueEnemyGroup { MonsterId = g.MonsterId, Count = g.Count })
            .ToList();
        int remaining = Math.Max(0, smoke);
        foreach (var group in groups)
        {
            if (remaining <= 0) break;
            if (group.Count <= 1) continue;
            group.Count--;
            remaining--;
        }
        return groups;
    }

    public static int BombardDamageFor(RogueRunState state) =>
        4 + FirepowerFor(state) * 3 + Math.Max(0, state.PendingArmorPiercing) * 12;

    public static string GearName(string? itemId) => Item(itemId)?.Name ?? "—";

    /// <summary>按幕筛选图鉴中的原生敌人（低等级段普通敌人，不含任何 Boss 编号）。</summary>
    public static IReadOnlyList<NativeEnemyInfo> ActPool(int activeAct)
    {
        var all = NativeEncounterCatalog.ListEnemies();
        int act = Math.Clamp(activeAct, 0, 2);
        var result = new List<NativeEnemyInfo>();
        foreach (var e in all)
        {
            if (IsBossId(e.Id)) continue;
            bool ok = act switch
            {
                0 => e.Level is >= 3 and <= 9 && e.Hp is >= 8 and <= 150 && e.Attack <= 80 && e.Money >= 1,
                1 => e.Level is >= 15 and <= 27 && e.Hp is >= 100 and <= 800 && e.Attack <= 230 && e.Money >= 20,
                _ => e.Level is >= 28 and <= 42 && e.Hp is >= 300 and <= 1800 && e.Attack <= 350 && e.Money >= 60,
            };
            if (ok) result.Add(e);
        }
        // 极端情况下（图鉴版本差异）宽松回退：仍排除 Boss，确保玩法可用。
        if (result.Count < 6)
        {
            int lo = act switch { 0 => 3, 1 => 10, _ => 28 };
            int hi = act switch { 0 => 12, 1 => 27, _ => 42 };
            foreach (var e in all)
            {
                if (IsBossId(e.Id) || result.Any(x => x.Id == e.Id)) continue;
                if (e.Level >= lo && e.Level <= hi) result.Add(e);
            }
        }
        return result;
    }

    public static RogueEncounter BuildBossEncounter(int stage, RogueRng rng)
    {
        int bossId = BossIdsByStage[Math.Clamp(stage, 1, FinalStage)];
        int baseGold = stage switch
        {
            <= 3 => BossGoldStage3,
            <= 6 => BossGoldStage6,
            _ => BossGoldStage9,
        };
        return new RogueEncounter
        {
            Title = EnemyName(bossId),
            Boss = true,
            BaseGold = baseGold,
            Groups = new List<RogueEnemyGroup> { new() { MonsterId = bossId, Count = 1 } },
        };
    }

    public static RogueEncounter BuildRandomEncounter(RogueRunState state, bool elite, RogueRng rng)
    {
        int act = (Math.Clamp(state.Stage, 1, FinalStage) - 1) / 3;
        var pool = ActPool(act).ToList();
        if (pool.Count == 0) throw new InvalidOperationException("敌人图鉴为空，无法生成遭遇。");
        var groups = new List<RogueEnemyGroup>();

        if (elite)
        {
            // 精英：同幕血量最高的前几名中随机选一名作队长，再带 1~2 名护卫。
            var leaders = pool.OrderByDescending(e => e.Hp).Take(Math.Min(6, pool.Count)).ToList();
            var leader = leaders[rng.Next(leaders.Count)];
            groups.Add(new RogueEnemyGroup { MonsterId = leader.Id, Count = 1 });
            var adds = pool.Where(e => e.Id != leader.Id).ToList();
            if (adds.Count > 0)
            {
                var add = adds[rng.Next(adds.Count)];
                groups.Add(new RogueEnemyGroup { MonsterId = add.Id, Count = rng.Range(1, 2) });
            }
            int total = groups.Sum(g => g.Count);
            if (total > MaxEnemiesPerBattle) groups[1].Count -= total - MaxEnemiesPerBattle;
            return new RogueEncounter
            {
                Title = "精英 · " + Sanitize(leader.Name),
                Elite = true,
                Groups = groups,
                BaseGold = 30 + state.Stage * 10,
            };
        }

        // 普通遭遇：2~3 个不同敌群，总人数 3~5，随幕数略增。
        int groupCount = state.Stage <= 2 ? 2 : rng.Range(2, 3);
        var shuffled = pool.OrderBy(_ => rng.Next()).Take(groupCount).ToList();
        int used = 0;
        int maxTotal = state.Stage <= 2 ? 4 : 5;
        foreach (var e in shuffled)
        {
            int want = rng.Range(1, 2);
            int count = Math.Min(want, maxTotal - used);
            if (count <= 0) break;
            groups.Add(new RogueEnemyGroup { MonsterId = e.Id, Count = count });
            used += count;
        }
        if (groups.Count == 0) groups.Add(new RogueEnemyGroup { MonsterId = pool[0].Id, Count = 1 });
        return new RogueEncounter
        {
            Title = "遭遇 · " + EnemyName(groups[0].MonsterId),
            Groups = groups,
            BaseGold = 18 + state.Stage * 9,
        };
    }

    public static List<RogueItemOffer> BuildShopOffers(RogueRunState state, RogueRng rng)
    {
        var offers = new List<RogueItemOffer>();
        var ownedGear = new HashSet<string>(StringComparer.Ordinal);
        if (state.WeaponId != null) ownedGear.Add(state.WeaponId);
        if (state.EquipmentId != null) ownedGear.Add(state.EquipmentId);

        var gear = Items.Where(i => i.Kind != RogueItemKind.Consumable && !ownedGear.Contains(i.Id)).ToList();
        rng.Shuffle(gear);
        // 2 件装备/武器，尽量一武一防，让每家商店都有看头。
        foreach (var def in gear.Take(2))
            offers.Add(new RogueItemOffer { ItemId = def.Id, Price = DiscountedPrice(state, def) });

        var consumables = Items.Where(i => i.Kind == RogueItemKind.Consumable).ToList();
        rng.Shuffle(consumables);
        foreach (var def in consumables.Take(3))
            offers.Add(new RogueItemOffer { ItemId = def.Id, Price = DiscountedPrice(state, def) });
        return offers;
    }

    public static string ChooseLootConsumable(RogueRng rng)
    {
        var pool = Items.Where(i => i.Kind == RogueItemKind.Consumable).ToArray();
        return pool[rng.Next(pool.Length)].Id;
    }

    /// <summary>从未拥有的武器/装备中按阶段加权抽取。返回 null 表示已无可用装备（调用方折算金币）。</summary>
    public static RogueItemDef? PickGearLoot(RogueRunState state, RogueRng rng, bool rareBias, out int fallbackGold)
    {
        fallbackGold = 35;
        var owned = new HashSet<string>(StringComparer.Ordinal);
        if (state.WeaponId != null) owned.Add(state.WeaponId);
        if (state.EquipmentId != null) owned.Add(state.EquipmentId);
        // 背包里已拥有但未装备的也算拥有，避免重复获取。
        foreach (var kv in state.Items)
            if (kv.Value > 0 && Item(kv.Key) is { Kind: not RogueItemKind.Consumable }) owned.Add(kv.Key);

        var candidates = Items.Where(i => i.Kind != RogueItemKind.Consumable && !owned.Contains(i.Id)).ToList();
        if (candidates.Count == 0) return null;
        var weights = candidates.Select(i => (i.Tier, RareBias: rareBias) switch
        {
            (1, false) => 40,
            (2, false) => 28,
            (3, false) => Math.Max(10, 8 + state.Stage),
            (1, true) => 15,
            (2, true) => 35,
            _ => 40 + state.Stage * 2,
        }).ToArray();
        int total = weights.Sum();
        int roll = rng.Next(total);
        int acc = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            acc += weights[i];
            if (roll < acc) return candidates[i];
        }
        return candidates[^1];
    }

    public static string RandomGearForEvent(RogueRunState state, RogueRng rng, bool rareBias, out int fallbackGold)
    {
        var def = PickGearLoot(state, rng, rareBias, out fallbackGold);
        return def?.Id ?? "";
    }

    public static RogueEventDef PickEvent(RogueRunState state, RogueRng rng)
    {
        var unseen = Events.Where(e => !state.SeenEvents.Contains(e.Id)).ToList();
        if (unseen.Count == 0)
        {
            state.SeenEvents.Clear();
            unseen = Events.ToList();
        }
        var def = unseen[rng.Next(unseen.Count)];
        state.SeenEvents.Add(def.Id);
        return def;
    }

    public static string RandomEventConsumable(RogueRunState state, RogueRng rng)
    {
        var ownedGear = new HashSet<string>(StringComparer.Ordinal);
        if (state.WeaponId != null) ownedGear.Add(state.WeaponId);
        if (state.EquipmentId != null) ownedGear.Add(state.EquipmentId);
        var pool = Events.Length > 0 ? Items.Where(i => i.Kind == RogueItemKind.Consumable).ToArray() : Array.Empty<RogueItemDef>();
        return pool[rng.Next(pool.Length)].Id;
    }
}
