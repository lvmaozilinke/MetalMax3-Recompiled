namespace MetalMax3.NativeGame;

internal readonly record struct EncounterEnemy(int MonsterId, int Count = 1);

/// <summary>经过人数和编号检查的待开战敌方队伍。</summary>
internal sealed class EncounterParty
{
    // 原版战斗对象表的敌方槽位为 7..16。
    internal const int MaxEnemies = 10;
    // 原版队伍读取器跳过怪物编号 0，怪物表的末项编号为 514。
    internal const int MaxMonsterId = 514;

    private readonly EncounterEnemy[] _groups;

    private EncounterParty(EncounterEnemy[] groups, int totalEnemies)
    {
        _groups = groups;
        TotalEnemies = totalEnemies;
    }

    internal ReadOnlySpan<EncounterEnemy> Groups => _groups;
    internal int TotalEnemies { get; }

    internal static EncounterParty Create(ReadOnlySpan<EncounterEnemy> groups, int maxEnemies = MaxEnemies)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEnemies, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEnemies, MaxEnemies);
        if (groups.IsEmpty)
            throw new ArgumentException("At least one enemy group is required.", nameof(groups));

        int total = 0;
        foreach (EncounterEnemy group in groups)
        {
            if (group.MonsterId is < 1 or > MaxMonsterId)
                throw new ArgumentOutOfRangeException(nameof(groups), group.MonsterId, "Invalid native battle monster ID.");

            if (group.Count < 1 || group.Count > maxEnemies - total)
                throw new ArgumentOutOfRangeException(nameof(groups), group.Count, "Enemy counts must be positive and fit the encounter limit.");

            total += group.Count;
        }

        return new EncounterParty(groups.ToArray(), total);
    }
}
