using System.Text.Json.Serialization;

namespace MetalMax3.Roguelike;

internal enum RogueRoomKind
{
    Battle,
    Elite,
    Boss,
    Event,
    Shop,
    Rest,
}

internal enum RoguePhase
{
    Routes,
    BattlePrep,
    BattleWaiting,
    Event,
    EventResult,
    Shop,
    Rest,
    RestResult,
    Result,
    RunOver,
    Victory,
}

internal enum RogueItemKind
{
    Weapon,
    Equipment,
    Consumable,
}

internal enum RogueCommandOutcome
{
    None,
    EngageBattle,
    OverlayOpenedByRuntime,
}

internal sealed record RogueRoleDef(
    string Id,
    string Name,
    string Callsign,
    string Icon,
    string Description,
    string Trait,
    int BountyPercent,
    int DiscountPercent,
    int ArmorPercent,
    string[] StartItems,
    string? StartEquipment);

internal sealed record RogueVehicleDef(
    string Id,
    string Name,
    string Icon,
    string Tagline,
    string Description,
    int Firepower,
    int ArmorPercent,
    int BountyPercent);

internal sealed record RogueItemDef(
    string Id,
    RogueItemKind Kind,
    string Name,
    string Description,
    int Price,
    int Tier = 1,
    int Firepower = 0,
    int ArmorPercent = 0,
    int BountyPercent = 0);

internal sealed record RogueEventDef(
    string Id,
    string Icon,
    string Title,
    string Text,
    string[] ChoiceLabels,
    string[] ChoiceHints);

internal sealed record RogueEventChoice(string EventId, int Index);

internal sealed class RogueEnemyGroup
{
    public int MonsterId { get; set; }
    public int Count { get; set; } = 1;
}

internal sealed class RogueEncounter
{
    public string Title { get; set; } = "";
    public bool Elite { get; set; }
    public bool Boss { get; set; }
    public List<RogueEnemyGroup> Groups { get; set; } = new();
    public int BaseGold { get; set; }
}

internal sealed class RogueRoomChoice
{
    public RogueRoomKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Icon { get; set; } = "";
    public RogueEncounter? Encounter { get; set; }
}

internal sealed class RogueTrailEntry
{
    public int Stage { get; set; }
    public RogueRoomKind Kind { get; set; }
    public string Title { get; set; } = "";
    public bool Boss { get; set; }
}

internal sealed class RogueItemOffer
{
    public string ItemId { get; set; } = "";
    public int Price { get; set; }
    public bool Sold { get; set; }
}

internal sealed class RogueBattleResult
{
    public bool Victory { get; set; }
    public bool Boss { get; set; }
    public bool Elite { get; set; }
    public int Stage { get; set; }
    public string Title { get; set; } = "";
    public int Gold { get; set; }
    public string? LootId { get; set; }
    public bool LootAutoEquipped { get; set; }
    public int LootFallbackGold { get; set; }
    public int EnemyDefeated { get; set; }
    public int EnemyTotal { get; set; }
    public int PartyAlive { get; set; }
    public int PartyTotal { get; set; }
    public List<string> Lines { get; set; } = new();
}

/// <summary>一次远征的完整可序列化状态。所有随机值都来自可恢复的 RngState。</summary>
internal sealed class RogueRunState
{
    public int Version { get; set; } = 1;
    public bool Finished { get; set; }
    public RoguePhase Phase { get; set; } = RoguePhase.Routes;
    public ulong RngState { get; set; }
    public int Stage { get; set; } = 1;
    public string RoleId { get; set; } = "hunter";
    public string VehicleId { get; set; } = "v_scout";
    public int Gold { get; set; } = 120;
    public int BonusFirepower { get; set; }
    public int BonusArmor { get; set; }
    public Dictionary<string, int> Items { get; set; } = new();
    public string? WeaponId { get; set; }
    public string? EquipmentId { get; set; }
    public List<RogueRoomChoice> RouteChoices { get; set; } = new();
    public List<RogueTrailEntry> Trail { get; set; } = new();
    public RogueRoomChoice? CurrentRoom { get; set; }
    public RogueEncounter? CurrentEncounter { get; set; }
    public List<RogueItemOffer> ShopOffers { get; set; } = new();
    public string? CurrentEventId { get; set; }
    public List<string> EventOutcome { get; set; } = new();
    public string? RestOutcome { get; set; }
    public RogueBattleResult? Result { get; set; }
    public int PendingArmorPiercing { get; set; }
    public int PendingSmoke { get; set; }
    public int PendingFortune { get; set; }
    public int PendingScanner { get; set; }
    public int Battles { get; set; }
    public int Kills { get; set; }
    public int BossKills { get; set; }
    public int GoldEarned { get; set; }
    public int HighestStage { get; set; } = 1;
    public int SherpaRepairCount { get; set; }
    public List<string> SeenEvents { get; set; } = new();
    public string? StatusMessage { get; set; }
    public bool StatusIsError { get; set; }
    public int TotalBombardDamage { get; set; }
    public int TotalArmorSaved { get; set; }
    public int TotalEnemiesDefeated { get; set; }

    [JsonIgnore]
    public bool IsActive => !Finished;
}

internal sealed class RogueProfile
{
    public int Version { get; set; } = 1;
    public int Runs { get; set; }
    public int Victories { get; set; }
    public int BestStage { get; set; }
    public int BossKills { get; set; }
    public int TotalGoldEarned { get; set; }
}

/// <summary>由宿主线程构造、交给战斗桥的只读战斗计划快照。</summary>
internal sealed class RogueBattlePlan
{
    public string Title { get; init; } = "";
    public bool Elite { get; init; }
    public bool Boss { get; init; }
    public int Stage { get; init; }
    public int[][] Groups { get; init; } = Array.Empty<int[]>();
    public int[] EnemyIds { get; init; } = Array.Empty<int>();
    public int Firepower { get; init; }
    public int BombardDamage { get; init; }
    public int ArmorPercent { get; init; }
    public int BountyPercent { get; init; }
    public int FortunePercent { get; init; }
    public bool GuaranteedLoot { get; init; }
    public int BaseGold { get; init; }
    public int GoldBonusFlat { get; init; }
}

internal sealed class RogueBattleCapture
{
    public int EnemyAlive { get; init; }
    public int EnemyTotal { get; init; }
    public int PartyAlive { get; init; }
    public int PartyTotal { get; init; }
    public int BombardDamage { get; init; }
}
