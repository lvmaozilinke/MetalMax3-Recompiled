namespace MetalMax3.Roguelike;

internal enum RogueCommandOutcome
{
    None,
    EngageBattle,
    OverlayOpenedByRuntime,
    LoadPreBattleSave,
    SaveRunProgress,
    ResumeSavedRun,
    StartFreshRun,
}

/// <summary>指定原版遇敌队列的请求。只含怪物编号、数量与可选的原版背景/BGM，不含任何自造战斗数值或奖励。</summary>
internal sealed class RogueBattlePlan
{
    public string Title { get; init; } = "";
    public int[][] Groups { get; init; } = [];
    public byte BackgroundId { get; init; }
    public byte? BgmId { get; init; }
    public int TargetEnemyHp { get; init; }
    public int InitialEnemyHpOverride { get; init; }
    public float EnemyDamageScale { get; init; } = 1.0f;
    public float PlayerDamageBoost { get; init; } = 1.0f;
    public float ChipPlayerDamageMult { get; init; } = 1.0f;
    public float ChipEnemyDamageMult { get; init; } = 1.0f;
    public float ChipArmorPenBonus { get; init; } = 1.0f;
    public float TargetEnemyAtk { get; init; }
    public float TargetEnemyDef { get; init; }
    public bool PreventEnemyFlee { get; init; }
}

/// <summary>原版战斗清理前的实际双方存活数，仅用于显示约战结果。</summary>
internal sealed record RogueBattleCapture(int EnemyTotal, int EnemyAlive, int PartyTotal, int PartyAlive, int LeadEnemyRemainingHp = 0);

internal enum RogueRunPhase
{
    AwaitingBoot,
    ResumePrompt,
    StarterSelect,
    Hub,
    ChoiceEvent,
    TownShop,
    SupplyStation,
    VehicleAssign,
    InBattle,
    PostBattleEvent,
    RewardSelect,
    Victory,
}

internal sealed record RogueStageMutator(
    string Id,
    string Title,
    string Summary,
    float GoldMultiplier = 1.0f,
    int ShopDiscountPct = 0,
    int ExtraTrainLevels = 0,
    float EnemyHpMult = 1.0f,
    bool FreeShopReroll = false);

internal static class RogueStageMutators
{
    internal static IReadOnlyList<RogueStageMutator> All { get; } =
    [
        new("clear", "标准荒野", "无特殊词缀 · 标准远征规则"),
        new("sandstorm", "沙暴奇袭", "资金收益 +50% · 沙暴掩护下的高收益战区", GoldMultiplier: 1.5f),
        new("bounty_fever", "赏金热潮", "资金收益 +40% · 敌方生命 +15%", GoldMultiplier: 1.4f, EnemyHpMult: 1.15f),
        new("supply_boom", "补给丰饶", "荒野驿站全场 8 折", ShopDiscountPct: 20),
        new("drill_camp", "精锐演习", "战地特训额外 +1 级", ExtraTrainLevels: 1),
        new("scrap_wind", "废土顺风", "荒野驿站刷新货架免费", FreeShopReroll: true),
    ];

    internal static RogueStageMutator Find(string? id)
        => All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal)) ?? All[0];
}

/// <summary>开局套组只引用原版物品目录与启动资金，支持战车/同伴开局与克扣权衡。</summary>
internal sealed record RogueStarterKit(
    string Id,
    string Title,
    string Summary,
    int BonusGold,
    (int ItemId, int Qty)[] Items,
    string Archetype = "综合",
    int StarterVehicleRecord = -1,
    int StarterRecruitClassId = -1,
    int StartLevelOverride = 0,
    int HpPenaltyPercent = 0);

internal static class RogueStarterKits
{
    internal static IReadOnlyList<RogueStarterKit> All { get; } =
    [
        // === 猎人/枪手系 (6) ===
        new("hunter_start", "荒野猎人", "散弹枪、骷髅皮夹克与军手，均衡起步。", 200, [(557, 1), (391, 1), (452, 1), (29, 5), (62, 2)], "猎人"),
        new("uzi_raider", "冲锋突击", "乌兹冲锋枪配安全帽与恢复饮料。", 180, [(563, 1), (374, 1), (407, 1), (24, 4), (62, 2)], "猎人"),
        new("cowboy_scout", "西部游侠", "散弹枪、西部牛仔靴与墨镜，机动优先。", 260, [(557, 1), (494, 1), (520, 1), (29, 4)], "猎人"),
        new("sharpshooter", "鹰眼侦察", "乌兹冲锋枪与侦察仪，附带高额启动资金。", 350, [(563, 1), (54, 2), (520, 1), (20, 2)], "猎人"),
        new("desert_stalker", "荒漠潜行", "危险的匕首、鳄鱼长靴与接地尾巴。", 280, [(565, 1), (506, 1), (522, 1), (29, 4), (58, 2)], "猎人"),
        new("cyber_gunner", "赛博射手", "乌兹冲锋枪、碳素纳米触角与纤维耳机。", 220, [(563, 1), (527, 1), (528, 1), (20, 2)], "猎人"),

        // === 格斗/战士系 (6) ===
        new("brawler_start", "街头格斗", "铁管与男人味四件套，稳健近战。", 150, [(545, 1), (357, 1), (388, 1), (481, 1), (449, 1), (24, 4)], "格斗"),
        new("iron_guard", "铁壁防暴", "安全帽、安全服与安全鞋，极端防御开局。", 140, [(545, 1), (374, 1), (415, 1), (503, 1), (24, 5)], "格斗"),
        new("claw_frenzy", "狂爪突袭", "阿尔梅达钢爪配美式指套，高攻速。", 160, [(559, 1), (459, 1), (402, 1), (20, 2), (64, 1)], "格斗"),
        new("treant_knight", "树怪盾卫", "树怪棒槌与树怪护盾，攻守一体。", 180, [(554, 1), (471, 1), (407, 1), (24, 4)], "格斗"),
        new("slugger", "危险棒球手", "危险的棒球、黑色棒球运动装与战斗钉鞋。", 220, [(553, 1), (402, 1), (498, 1), (29, 5)], "格斗"),
        new("hockey_bruiser", "冰球重拳", "铁管、曲棍球面具与铁束腰。", 190, [(545, 1), (386, 1), (495, 1), (24, 4), (81, 2)], "格斗"),

        // === 火器/爆破系 (5) ===
        new("pyro_start", "火器突击", "燃烧炮配墨镜与大量硝化酒瓶。", 150, [(551, 1), (520, 1), (29, 4), (62, 4)], "爆破"),
        new("crab_flamer", "蟹背炎魔", "蟹背喷火器配硝化酒瓶DX，范围灼烧。", 140, [(558, 1), (61, 3), (20, 2)], "爆破"),
        new("rpg_squad", "火箭爆破", "携大量 RPG7 与手榴弹，火力压制。", 120, [(551, 1), (79, 4), (81, 4), (24, 3)], "爆破"),
        new("pineapple_boom", "菠萝狂欢", "DD菠萝炸弹与硝化酒瓶DX倾泻开局。", 240, [(549, 1), (80, 4), (61, 3), (29, 4)], "爆破"),
        new("fuse_maniac", "危险导火索", "燃烧炮、危险导火索与兴奋剂。", 200, [(551, 1), (532, 1), (64, 2), (62, 4)], "爆破"),

        // === 战车直发系（含明确克扣权衡）(12) ===
        new("veh_moto", "单骑摩托手", "开局获得「初始摩托」，资金仅 50G、无额外防具。", 50, [(545, 1), (29, 2)], "战车", StarterVehicleRecord: 0),
        new("veh_patrol", "荒野巡警", "开局获得「巡逻车」，零资金、仅配急救。", 0, [(557, 1), (24, 2)], "战车", StarterVehicleRecord: 1),
        new("veh_assault_moto", "疾风突击车", "开局获得「突击摩托」，初始 HP 减少 20%。", 80, [(563, 1), (24, 2)], "战车", StarterVehicleRecord: 2, HpPenaltyPercent: 20),
        new("veh_mbt", "重装坦克兵", "开局获得「主战坦克」，代价：零资金且初始 HP -40%。", 0, [(29, 2)], "战车", StarterVehicleRecord: 3, HpPenaltyPercent: 40),
        new("veh_redwolf", "红狼传承", "开局获得「红狼战车」，代价：Lv.12 起步且零资金。", 0, [(29, 2)], "战车", StarterVehicleRecord: 4, StartLevelOverride: 12),
        new("veh_apc", "装甲运兵", "开局获得「装甲车」，零资金、无武器起步。", 0, [(374, 1), (24, 3)], "战车", StarterVehicleRecord: 5),
        new("veh_bio", "生化履带", "开局获得「生化坦克」，零资金且初始 HP -20%。", 0, [(557, 1), (24, 2)], "战车", StarterVehicleRecord: 6, HpPenaltyPercent: 20),
        new("veh_aa", "防空炮手", "开局获得「对空坦克」，零资金且初始 HP -20%。", 0, [(563, 1), (24, 2)], "战车", StarterVehicleRecord: 7, HpPenaltyPercent: 20),
        new("veh_future_moto", "霓虹骑手", "开局获得「未来摩托」，零资金起步。", 0, [(557, 1), (29, 2)], "战车", StarterVehicleRecord: 8),
        new("veh_quad", "荒野四足", "开局获得「四足战车」，零资金且初始 HP -25%。", 0, [(29, 3)], "战车", StarterVehicleRecord: 9, HpPenaltyPercent: 25),
        new("veh_super_mbt", "陆战堡垒", "开局获得「超大型坦克」，代价：Lv.12 起步、零资金且 HP -35%。", 0, [(29, 2)], "战车", StarterVehicleRecord: 10, StartLevelOverride: 12, HpPenaltyPercent: 35),
        new("veh_future_tank", "未来装甲", "开局获得「未来坦克」，代价：Lv.12 起步、零资金且 HP -35%。", 0, [(29, 2)], "战车", StarterVehicleRecord: 11, StartLevelOverride: 12, HpPenaltyPercent: 35),

        // === 同伴双人系 (5) ===
        new("ally_wrestler", "双人摔跤组", "开局携带「摔跤手」队友，零资金起步。", 0, [(545, 1), (29, 4)], "同伴", StarterRecruitClassId: 5),
        new("ally_mech", "机修搭档", "开局携带「机械师」队友，附带驾驶员手套。", 60, [(557, 1), (466, 1), (29, 3)], "同伴", StarterRecruitClassId: 3),
        new("ally_soldier", "突击先锋", "开局携带「战士」队友，配恢复饮料。", 40, [(563, 1), (24, 4)], "同伴", StarterRecruitClassId: 2),
        new("ally_nurse", "战地医疗", "开局携带「护士」队友，续航拉满。", 80, [(561, 1), (20, 3), (47, 2)], "同伴", StarterRecruitClassId: 4),
        new("ally_artist", "荒野艺团", "开局携带「艺术家」队友，配豪华礼服。", 100, [(567, 1), (394, 1), (29, 4)], "同伴", StarterRecruitClassId: 6),

        // === 奇遇/豪商/极客系 (4) ===
        new("tycoon_start", "废土富豪", "开局 900G 巨款！但只带一根废铁。", 900, [(549, 1), (29, 2)], "奇遇"),
        new("glass_cannon", "神风死士", "神风高跟鞋 + 兴奋剂 + 高爆手雷，代价：HP -35%。", 450, [(558, 1), (504, 1), (64, 3), (81, 3)], "奇遇", HpPenaltyPercent: 35),
        new("bio_regen", "活体实验", "巨大注射器、治疗细胞与活体细胞，极强恢复。", 180, [(561, 1), (538, 1), (539, 1), (43, 2)], "奇遇"),
        new("party_dress", "荒野名流", "豪华礼服、镜面面纱与旗鱼眼玛瑙，高价装备起步。", 500, [(394, 1), (529, 1), (533, 1), (28, 3)], "奇遇"),
    ];

    internal static RogueStarterKit? Find(string kitId) =>
        All.FirstOrDefault(kit => string.Equals(kit.Id, kitId, StringComparison.Ordinal));
}

internal sealed record RogueTacticalChip(string Id, string Title, string Archetype, string Summary);

internal static class RogueTacticalChips
{
    internal static IReadOnlyList<RogueTacticalChip> All { get; } =
    [
        // === 步战 (4) ===
        new("exo_frame", "外骨骼增幅器", "步战", "无战车或步行出战时，我方伤害 +40%、受到伤害 -25%"),
        new("adrenaline_core", "近战肾上腺素", "步战", "全队步行或残血突击时，我方伤害 +28%"),
        new("iron_boots", "防弹战靴芯片", "步战", "全队受到伤害 -18%"),
        new("martial_focus", "格斗连击芯片", "步战", "我方伤害 +20%，破甲保底伤害 +25%"),

        // === 战车 (5) ===
        new("barrel_coolant", "炮管冷却液", "战车", "战后自动免费回复战车 35% SP 与 50% 武器弹药"),
        new("twin_fire_bus", "双车火控总线", "战车", "拥有 ≥2 台战车时，我方伤害 +25%"),
        new("overpressure_feed", "超压供弹核心", "战车", "拥有战车时，我方伤害 +22%"),
        new("light_alloy_proto", "轻量骨架协议", "战车", "荒野驿站战车火力升星与轻量化改造费用 5 折"),
        new("reactive_armor", "反应装甲芯片", "战车", "拥有战车时，受到的伤害与 SP 损耗 -20%"),

        // === 赏金 (5) ===
        new("guild_vip", "猎人公会金卡", "赏金", "荒野驿站全场额外 85 折且刷新免费"),
        new("scrap_arm", "战场拆解臂", "赏金", "每场战斗胜利赏金额外 +35%"),
        new("compound_pouch", "复利赏金袋", "赏金", "每次抵达荒野驿站按持有资金获 12% 利息（上限 400G）"),
        new("salvage_master", "废铁精炼仪", "赏金", "驿站装备回收变卖收益 +35%"),
        new("supply_magnet", "空投信标", "赏金", "每场战斗胜利后额外空投恢复补给或 +100G"),

        // === 战术 (4) ===
        new("berserk_beacon", "狂战士信标", "战术", "敌我双方伤害均 +25%，战地特训额外 +1 级"),
        new("tactical_visor", "BS 弱点扫描仪", "战术", "破甲保底增伤 +25%，战后回复全队 25% HP"),
        new("medic_drone", "战地医疗无人机", "战术", "战后自动复活阵亡队友并回复全队 35% HP"),
        new("veteran_crest", "百战猎人徽章", "战术", "全队伤害 +15%，受到伤害 -10%"),
    ];

    internal static RogueTacticalChip? Find(string? id) =>
        All.FirstOrDefault(chip => string.Equals(chip.Id, id, StringComparison.Ordinal));
}

internal sealed record RogueDifficultyDef(
    string Id,
    string Title,
    string Badge,
    string Summary,
    float EnemyHpMult,
    float EnemyAtkMult,
    float GoldMult,
    int MaxChips,
    string ClearTitle,
    int StartLevel = 15,
    int BonusGold = 0,
    (int ItemId, int Qty)[]? BonusItems = null,
    float MonsterPoolMinPct = 0.0f,
    float MonsterPoolMaxPct = 0.50f,
    int BountyStartRank = 0,
    int ExtraRewardLevels = 0,
    int StarterVehicleOverride = -1,
    int BonusGearTierOffset = 0);

internal static class RogueDifficulties
{
    internal static IReadOnlyList<RogueDifficultyDef> All { get; } =
    [
        new("hunter", "荒野猎人", "STANDARD",
            "起步 Lv.15 · 常规怪池 · 赏金首从低到高 · 1.0× 敌方 · 芯片槽 4",
            1.00f, 1.00f, 1.00f, 4, "红沙清剿者",
            StartLevel: 15, BonusGold: 0, BonusItems: null,
            MonsterPoolMinPct: 0.00f, MonsterPoolMaxPct: 0.50f, BountyStartRank: 0,
            ExtraRewardLevels: 0, StarterVehicleOverride: -1, BonusGearTierOffset: 0),
        new("coldblood", "冷血追猎", "VETERAN",
            "起步 Lv.26 / +600G + 武器护甲 · 奖励额外+1级 · 怪池升级 · HP 1.12× / 赏金 +40%",
            1.12f, 1.08f, 1.40f, 5, "冷血党克星",
            StartLevel: 26, BonusGold: 600, BonusItems: [(563, 1), (391, 1), (20, 4), (62, 2)],
            MonsterPoolMinPct: 0.18f, MonsterPoolMaxPct: 0.72f, BountyStartRank: 1,
            ExtraRewardLevels: 1, StarterVehicleOverride: -1, BonusGearTierOffset: 1),
        new("cataclysm", "大破坏炼狱", "CATACLYSM",
            "起步 Lv.36 / +1200G + 赠「巡逻车」· 奖励额外+2级 · 高危怪池 · HP 1.25× / 赏金 +80%",
            1.25f, 1.18f, 1.80f, 5, "大破坏征服者",
            StartLevel: 36, BonusGold: 1200, BonusItems: [(558, 1), (394, 1), (61, 4), (20, 5)],
            MonsterPoolMinPct: 0.38f, MonsterPoolMaxPct: 0.88f, BountyStartRank: 2,
            ExtraRewardLevels: 2, StarterVehicleOverride: 1, BonusGearTierOffset: 1),
        new("abyss", "末世死斗", "APEX",
            "起步 Lv.46 / +2200G + 赠「主战坦克」· 奖励额外+3级 · 终盘怪池 · HP 1.38× / 赏金 +130% · 芯片槽 6",
            1.38f, 1.28f, 2.30f, 6, "末世传说",
            StartLevel: 46, BonusGold: 2200, BonusItems: [(558, 1), (394, 1), (64, 4), (28, 5), (81, 4)],
            MonsterPoolMinPct: 0.55f, MonsterPoolMaxPct: 0.96f, BountyStartRank: 4,
            ExtraRewardLevels: 3, StarterVehicleOverride: 3, BonusGearTierOffset: 2),
    ];

    internal static RogueDifficultyDef Find(string? id)
        => All.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal)) ?? All[0];
}

/// <summary>
/// 肉鸽开局初始角色/职业模板（修改器式直写主存主角职业与属性）。
/// 预留 SourceGame / CharacterPackId / BonusGold / BonusItems / StatMods 字段，
/// 供 MM3 原版职业与 MM2R 联动预设角色复用，并支持挂载外部 .mmchar 外观包。
/// </summary>
internal sealed record RogueStatMods(
    int Hp = 0,
    int Str = 0,
    int Sta = 0,
    int Spd = 0,
    int Combat = 0,
    int Drive = 0,
    int Destroy = 0,
    int Man = 0);

internal sealed record RogueStarterProfile(
    string Id,
    string Title,
    int ClassId,
    string Summary,
    string SourceGame = "MM3",
    string? CharacterPackId = null,
    int BonusGold = 0,
    (int ItemId, int Qty)[]? BonusItems = null,
    RogueStatMods? StatMods = null);

internal static class RogueStarterProfiles
{
    internal static IReadOnlyList<RogueStarterProfile> All { get; } =
    [
        // === MM3 原版职业 (6) ===
        new("mm3_hunter", "猎人", 1, "均衡成长 · 驾驶与战斗兼修（默认职业）"),
        new("mm3_soldier", "战士", 2, "高血高攻 · 步战突击与重武器核心"),
        new("mm3_mechanic", "机械师", 3, "驾驶/破坏专精 · 战车维修与拆解特长"),
        new("mm3_nurse", "护士", 4, "高速高续航 · 治疗与异常状态应对"),
        new("mm3_wrestler", "摔跤手", 5, "超高HP/腕力 · 近战体术爆发型"),
        new("mm3_artist", "艺术家", 6, "均衡机动 · 破坏与男子气概成长"),

        // === MM2R 联动预设模板 (6) ===
        // 说明：当前仅挂载 MM3 职业底板 + 风格化初始偏向与 .mmchar 外观包槽位；
        //       放入 data/character_packs/<CharacterPackId>.mmchar 后可叠加外观资源。
        new("mm2r_hunter", "2R猎人", 1, "赏金先锋预设 · HP+20 / 战斗+6 / 驾驶+6 / +100G",
            SourceGame: "MM2R", CharacterPackId: "mm2r_hunter", BonusGold: 100,
            StatMods: new(Hp: 20, Combat: 6, Drive: 6)),
        new("mm2r_soldier", "2R战士", 2, "重装突击预设 · HP+35 / 腕力+8 / 体力+4",
            SourceGame: "MM2R", CharacterPackId: "mm2r_soldier",
            StatMods: new(Hp: 35, Str: 8, Sta: 4)),
        new("mm2r_mechanic", "2R机械师", 3, "废土技师预设 · 驾驶+8 / 破坏+8 / 附赠修复道具",
            SourceGame: "MM2R", CharacterPackId: "mm2r_mechanic",
            BonusItems: [(29, 2)], StatMods: new(Drive: 8, Destroy: 8)),
        new("mm2r_nurse", "2R护士", 4, "战地医护预设 · 速度+8 / 体力+6 / 附赠恢复饮料",
            SourceGame: "MM2R", CharacterPackId: "mm2r_nurse",
            BonusItems: [(24, 3)], StatMods: new(Sta: 6, Spd: 8)),
        new("mm2r_wrestler", "2R摔跤手", 5, "铁拳斗士预设 · HP+50 / 腕力+10 / 男子气概+6",
            SourceGame: "MM2R", CharacterPackId: "mm2r_wrestler",
            StatMods: new(Hp: 50, Str: 10, Man: 6)),
        new("mm2r_artist", "2R艺术家", 6, "荒野游侠预设 · 速度+6 / 破坏+8 / +150G",
            SourceGame: "MM2R", CharacterPackId: "mm2r_artist", BonusGold: 150,
            StatMods: new(Spd: 6, Destroy: 8)),
    ];

    internal static IReadOnlyList<RogueStarterProfile> Mm3Jobs { get; } =
        All.Where(p => string.Equals(p.SourceGame, "MM3", StringComparison.Ordinal)).ToList();

    internal static IReadOnlyList<RogueStarterProfile> Mm2rPresets { get; } =
        All.Where(p => string.Equals(p.SourceGame, "MM2R", StringComparison.Ordinal)).ToList();

    internal static RogueStarterProfile Find(string? id)
        => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal)) ?? All[0];
}

internal sealed record RogueChoiceOption(
    string Id,
    string Label,
    string EffectHint,
    string? RequiredJob = null,
    string? JobBonusHint = null);

internal sealed record RogueChoiceEncounter(
    string Id,
    string Title,
    string Location,
    string Narrative,
    RogueChoiceOption[] Options);
