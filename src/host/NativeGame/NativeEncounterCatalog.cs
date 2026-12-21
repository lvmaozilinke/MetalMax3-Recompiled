using System.Text.Json;

namespace MetalMax3.NativeGame;

internal sealed record NativeEnemyInfo(int Id, string Name, ushort[] NameGlyphs, int Level, int Hp,
    int Attack, int Defense, int Speed, int Experience, int Money, int ModelId, int ModelVariant,
    NativeEnemyDrop[] Drops, int[] EncounterAreaIds, int[] FormationIds, int[] HabitatBackgroundIds,
    int[] FormationBackgroundIds, int[] FormationBgmIds, int[] BountyIds, int? PreferredBackgroundId);

internal sealed record NativeEnemyDrop(int ItemId, int Weight);
internal sealed record NativeFieldMapInfo(int Id, string Code, string Name, ushort[] NameGlyphs,
    int[] EncounterAreaIds, int[] BackgroundIds);
internal sealed record NativeBattleSceneInfo(int Id, string Asset, string[] TerrainCodes, int[] FormationIds);
internal sealed record NativeBgmInfo(int Id, int SequenceId, string Symbol, string Kind, int[] FormationTypes);
internal sealed record NativeFormationInfo(int Id, EncounterEnemy[] Enemies, byte Layout, byte? BackgroundId, byte BgmId);
internal sealed record NativeBountyInfo(int Id, int Reward, int FormationId);

/// <summary>从中文版 ROM 提取的原版战斗索引。查询不依赖正在运行的存档。</summary>
internal static class NativeEncounterCatalog
{
    private sealed record Catalog(NativeEnemyInfo[] Enemies, NativeFieldMapInfo[] FieldMaps,
        NativeBattleSceneInfo[] Backgrounds, NativeBgmInfo[] Music, NativeFormationInfo[] Formations,
        NativeBountyInfo[] Bounties);

    private static readonly Lazy<Catalog> Data = new(() =>
    {
        using var stream = typeof(NativeEncounterCatalog).Assembly.GetManifestResourceStream("NativeEncounterCatalog.json")
            ?? throw new InvalidDataException("Missing native encounter catalog.");
        return JsonSerializer.Deserialize<Catalog>(stream) ?? throw new InvalidDataException("Empty native encounter catalog.");
    });

    internal static ReadOnlySpan<NativeEnemyInfo> ListEnemies() => Data.Value.Enemies;
    internal static ReadOnlySpan<NativeFieldMapInfo> ListFieldMaps() => Data.Value.FieldMaps;
    internal static ReadOnlySpan<NativeBattleSceneInfo> ListBackgrounds() => Data.Value.Backgrounds;
    internal static IEnumerable<NativeBgmInfo> ListBgm() => Data.Value.Music.Where(track => track.Kind == "BGM");
    internal static ReadOnlySpan<NativeBgmInfo> ListMusicAssets() => Data.Value.Music;
    internal static ReadOnlySpan<NativeFormationInfo> ListFormations() => Data.Value.Formations;
    internal static ReadOnlySpan<NativeBountyInfo> ListBounties() => Data.Value.Bounties;

    internal static NativeEnemyInfo? GetEnemy(int id) => id is >= 1 and <= EncounterParty.MaxMonsterId
        ? Data.Value.Enemies[id - 1] : null;

    internal static NativeFieldMapInfo? GetFieldMap(int id) => (uint)id < Data.Value.FieldMaps.Length
        ? Data.Value.FieldMaps[id] : null;

    internal static NativeBattleSceneInfo? GetBackground(int id) => Array.Find(Data.Value.Backgrounds, scene => scene.Id == id);
    internal static NativeBgmInfo? GetBgm(int id) => Array.Find(Data.Value.Music, track => track.Id == id && track.Kind == "BGM");
    internal static NativeFormationInfo? GetFormation(int id) => Array.Find(Data.Value.Formations, formation => formation.Id == id);
    internal static NativeBountyInfo? GetBounty(int id) => (uint)(id - 1) < Data.Value.Bounties.Length
        ? Data.Value.Bounties[id - 1] : null;
}
