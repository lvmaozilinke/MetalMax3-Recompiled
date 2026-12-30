using System.IO.Compression;
using System.Text.Json;
using NTRModern;

namespace MetalMax3.Experimental;

internal static class BattleEffects
{
    internal sealed record Binding(int Actor, int Skill, int Motion);
    internal sealed record PoseFrame(int Motion, int Frame);
    internal sealed record ActionArt(int? Pose, PoseFrame[]? Sequence, BattleSprite[] Sprites);
    internal sealed record Pack(int Version, Binding[] Bindings, int Count, int Hold, int Delay, byte[] Pixels,
        int? Pose = null, PoseFrame[]? Sequence = null, bool PoseOnly = false, byte[][]? SpritePixels = null,
        Dictionary<int, int[]>? MotionFrames = null, string? ActionType = null);
    private sealed record Clip(byte[] Data, int Hold, int Delay, ActionArt Art);
    private static readonly Dictionary<Binding, Clip> clips = new();
    private static readonly Dictionary<(string Look, int Skill, int Motion), Clip> appearanceClips = new();
    internal const int FrameBytes = 256 * 192 * 4;
    private static Clip? current;
    private static int tick;
    private static long used;

    private static Pack ReadPack(Stream stream)
    {
        var pack = JsonSerializer.Deserialize<Pack>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (pack is not { Version: 1, Count: >= 1 and <= 120, Hold: >= 1 and <= 12, Delay: >= 0 and <= 180,
            Pixels: not null, Bindings.Length: >= 1 and <= 128 } ||
            pack.Bindings.Any(b => b is not { Actor: >= -1 and <= 8, Skill: >= 1 and <= 62, Motion: >= -1 and <= 255 }))
            throw new InvalidDataException("Invalid MMFX v1 pack");
        var imported = pack.SpritePixels ?? [];
        const int spriteBytes = BattleSprite.Size * BattleSprite.Size * 4;
        // One action stays within 32 frames; its alternate branches may need additional images.
        if (imported.Length > 128 || imported.Any(p => p?.Length is not (spriteBytes or spriteBytes * 4 or spriteBytes * 16)))
            throw new InvalidDataException("Invalid sprite pixels");
        if (pack.Sequence is { } seq && (seq.Length > 32 ||
            seq.Any(f => f is not { Motion: >= -1 and <= 255, Frame: >= 0 and <= 31 } ||
                f.Motion == -1 && f.Frame >= imported.Length)))
            throw new InvalidDataException("Invalid pose sequence");
        return pack;
    }

    // Guard orders have no skill or motion ID. Only play the authored main sequence.
    internal static byte[][] ReadGuardFrames(Stream stream)
    {
        var pack = ReadPack(stream);
        if (pack.Sequence is not { Length: > 0 } keys || keys.Any(k => k.Motion != -1))
            throw new InvalidDataException("需要带人物像素的自编动作，请在工作台按顺序拼好后导出");
        return keys.Select(k => pack.SpritePixels![k.Frame]).ToArray();
    }

    internal static void Add(Stream stream, string? look = null, int skill = 0)
    {
        var pack = ReadPack(stream);
        if (look == null && !string.IsNullOrEmpty(pack.ActionType))
            throw new InvalidDataException("按外观导出的动作请放入 data/resources/static/sprites");
        if (look != null && pack.Bindings[0].Skill != skill)
            throw new InvalidDataException("文件名与特技编号不一致");
        var imported = pack.SpritePixels ?? [];
        int length = pack.PoseOnly ? 0 : FrameBytes * pack.Count;
        int cost = length + imported.Sum(p => p.Length);
        if (used + cost > 256L * 1024 * 1024) throw new InvalidDataException("MMFX memory limit");
        var data = new byte[length];
        if (!pack.PoseOnly)
        {
            using var gzip = new GZipStream(new MemoryStream(pack.Pixels), CompressionMode.Decompress);
            gzip.ReadExactly(data);
            if (gzip.ReadByte() != -1) throw new InvalidDataException("Unexpected frame data");
        }
        if (pack.Pose is < 0 or > 255) throw new InvalidDataException("Invalid pose");
        if (pack.MotionFrames is { } variants && (variants.Count > 128 ||
            variants.Any(pair => pair.Key is < 0 or > 255 || pair.Value is not { Length: > 0 and <= 32 } ||
                pair.Value.Any(i => i < 0 || i >= imported.Length))))
            throw new InvalidDataException("Invalid motion frames");
        var clip = new Clip(data, pack.Hold, pack.Delay, new(pack.Pose, pack.Sequence,
            imported.Select(p => new BattleSprite(p)).ToArray()));
        if (imported.Length > 0) BattleSprite.Enabled = true;
        foreach (var b in pack.Bindings)
        {
            var selected = clip;
            if (pack.MotionFrames?.TryGetValue(b.Motion, out var frames) == true)
                selected = clip with { Art = clip.Art with { Sequence = frames.Select(i => new PoseFrame(-1, i)).ToArray() } };
            if (look == null) clips[b] = selected;
            else if (b.Skill == skill) appearanceClips[(look, skill, b.Motion)] = selected;
        }
        used += cost;
    }

    private static void LoadAppearanceSkill(string file, Func<Stream> open)
    {
        string[] parts = Path.GetFileNameWithoutExtension(file).Split("-skill-");
        if (parts.Length != 2 || !int.TryParse(parts[1], out int skill)) return;
        try
        {
            using var stream = open();
            if (stream.Length > 48 * 1024 * 1024) throw new InvalidDataException("File too large");
            Add(stream, parts[0], skill);
            GameLogger.Info("MMFX", $"Loaded {file}");
        }
        catch (Exception e) { GameLogger.Warn("MMFX", $"{file} - {e.Message}"); }
    }

    internal static bool Load(string folder)
    {
        Clear();
        try
        {
            var assembly = typeof(BattleEffects).Assembly;
            foreach (string file in assembly.GetManifestResourceNames())
                if (file.StartsWith("sprites/", StringComparison.Ordinal) && file.EndsWith(".mmfx", StringComparison.Ordinal))
                    LoadAppearanceSkill(file, () => assembly.GetManifestResourceStream(file)!);
            string sprites = Path.Combine(AppContext.BaseDirectory, "data", "resources", "static", "sprites");
            if (Directory.Exists(sprites))
                foreach (string path in Directory.EnumerateFiles(sprites, "*.mmfx"))
                    LoadAppearanceSkill(path, () => File.OpenRead(path));
            if (!Directory.Exists(folder)) return appearanceClips.Count > 0;
            foreach (string path in Directory.EnumerateFiles(folder, "*.mmfx").Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using var file = File.OpenRead(path);
                    if (file.Length > 48 * 1024 * 1024) throw new InvalidDataException("File too large");
                    Add(file);
                    GameLogger.Info("MMFX", $"Loaded {path}");
                }
                catch (Exception e) { GameLogger.Warn("MMFX", $"{path} - {e.Message}"); }
            }
        }
        catch (Exception e) { GameLogger.Warn("MMFX", e.Message); }
        return clips.Count > 0 || appearanceClips.Count > 0;
    }

    internal static void Clear() { clips.Clear(); appearanceClips.Clear(); used = 0; BattleSprite.Enabled = false; Stop(); }
    internal static void Stop() => current = null;
    internal static ActionArt? Trigger(int actor, int skill, int motion)
    {
        if (!clips.TryGetValue(new(actor, skill, motion), out var clip) &&
            !clips.TryGetValue(new(actor, skill, -1), out clip) &&
            !clips.TryGetValue(new(-1, skill, motion), out clip) &&
            !clips.TryGetValue(new(-1, skill, -1), out clip))
        {
            if (appearanceClips.Count == 0 || BattleActorAppearance.Read((uint)actor) is not { } look ||
                (!appearanceClips.TryGetValue((look, skill, motion), out clip) &&
                 !appearanceClips.TryGetValue((look, skill, -1), out clip))) return null;
        }
        current = clip.Data.Length == 0 ? null : clip;
        tick = -clip.Delay;
        return clip.Art;
    }

    internal static ReadOnlySpan<byte> NextFrame(bool battle)
    {
        if (!battle || SoldierTrial.Multiplayer) Stop();
        if (current is not { } c) return default;
        int time = tick++;
        if (time < 0) return default;
        int offset = time / c.Hold * FrameBytes;
        if (offset >= c.Data.Length) { Stop(); return default; }
        return c.Data.AsSpan(offset, FrameBytes);
    }
}

internal static partial class SoldierTrial
{
    private static bool effectsInstalled;
    internal static void InstallEffectPacks()
    {
        if (effectsInstalled || !BattleEffects.Load(Path.Combine(AppContext.BaseDirectory, "data", "battle_effects"))) return;
        effectsInstalled = true;
        BattleTransformHooks.ResetLoadout += BattleEffects.Stop;
        if (!installed)
        {
            InstallMotions();
            BattleTransformHooks.ResetLoadout += () => Array.Clear(playing);
        }
    }
}
