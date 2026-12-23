namespace MetalMax3.Roguelike;

internal enum RogueCommandOutcome
{
    None,
    EngageBattle,
    OverlayOpenedByRuntime,
    LoadPreBattleSave,
}

/// <summary>指定原版遇敌队列的请求。只含怪物编号、数量与可选的原版背景/BGM，不含任何自造战斗数值或奖励。</summary>
internal sealed class RogueBattlePlan
{
    public string Title { get; init; } = "";
    public int[][] Groups { get; init; } = [];
    public byte BackgroundId { get; init; }
    public byte? BgmId { get; init; }
    public int TargetEnemyHp { get; init; }
    public float EnemyDamageScale { get; init; } = 1.0f;
    public float PlayerDamageBoost { get; init; } = 1.0f;
    public float TargetEnemyAtk { get; init; }
    public float TargetEnemyDef { get; init; }
}

/// <summary>原版战斗清理前的实际双方存活数，仅用于显示约战结果。</summary>
internal sealed record RogueBattleCapture(int EnemyTotal, int EnemyAlive, int PartyTotal, int PartyAlive);

internal enum RogueRunPhase
{
    AwaitingBoot,
    StarterSelect,
    Hub,
    InBattle,
    RewardSelect,
    Victory,
}

/// <summary>开局套组只引用原版物品目录与启动资金，不引入自造的属性成长或职业数值。</summary>
internal sealed record RogueStarterKit(string Id, string Title, string Summary, int BonusGold, (int ItemId, int Qty)[] Items);

internal static class RogueStarterKits
{
    internal static IReadOnlyList<RogueStarterKit> All { get; } =
    [
        new(
            "hunter_start",
            "荒野猎人起步",
            "散弹枪、皮夹克、军手与恢复补给，附带 200G 启动资金。",
            200,
            [(557, 1), (391, 1), (452, 1), (29, 5), (62, 2)]),
        new(
            "brawler_start",
            "街头格斗起步",
            "铁管、男人味防具三件套与恢复饮料，附带 150G 启动资金。",
            150,
            [(545, 1), (357, 1), (388, 1), (481, 1), (449, 1), (24, 4)]),
        new(
            "pyro_start",
            "火器突击起步",
            "燃烧炮、墨镜与恢复、硝化补给，附带 150G 启动资金。",
            150,
            [(551, 1), (520, 1), (29, 4), (62, 4)]),
    ];

    internal static RogueStarterKit? Find(string kitId) =>
        All.FirstOrDefault(kit => string.Equals(kit.Id, kitId, StringComparison.Ordinal));
}
