using System.Text.Json;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal sealed record EnemyRates(int Hp = 100, int Attack = 100, int Defense = 100, int Speed = 100)
{
    internal bool Valid => Hp is >= 1 and <=
#if ANDROID
        1000000
#else
        HostSettings.MaxEnemyHpPct
#endif
        && Attack is >= 1 and <=
#if ANDROID
        6553500
#else
        HostSettings.MaxEnemyStatPct
#endif
        && Defense is >= 1 and <=
#if ANDROID
        6553500
#else
        HostSettings.MaxEnemyStatPct
#endif
        && Speed is >= 1 and <=
#if ANDROID
        6553500
#else
        HostSettings.MaxEnemyStatPct
#endif
        ;

    internal EnemyRates Override(bool force, int hp, int attack, int defense, int speed) =>
        new(force || hp != 100 ? hp : Hp, force || attack != 100 ? attack : Attack,
            force || defense != 100 ? defense : Defense, force || speed != 100 ? speed : Speed);
}

internal sealed record DifficultyLevel(int Id, string Name, int Stars, EnemyRates Rates,
    Dictionary<int, EnemyRates>? Classes = null, Dictionary<int, EnemyRates>? Monsters = null,
    string? ShortName = null)
{
    internal EnemyRates ForEnemy(int id, int type) => Monsters?.GetValueOrDefault(id) ?? Classes?.GetValueOrDefault(type) ?? Rates;
}

internal static class NgDifficulty
{
    private const string Module = "mm3.difficulty";
    private const uint StarsAddress = 0x0227E184;
    private static DifficultyLevel[] levels = [];
    private static bool installed, cleared;
    private static int selected = 1;
    internal static DifficultyLevel? Active => selected == 1 ? null : levels.FirstOrDefault(x => x.Id == selected);

    internal static DifficultyLevel[] Parse(string json)
    {
        var list = JsonSerializer.Deserialize<DifficultyLevel[]>(json);
        if (list is not { Length: >= 1 and <= 12 } || list.Any(x => x == null || x.Id < 1 ||
            string.IsNullOrWhiteSpace(x.Name) || x.Name.Length > 20 || x.Stars is < 0 or > 99 ||
            x.Rates?.Valid != true || x.Classes?.Any(k => k.Key is < 0 or > 255 || k.Value?.Valid != true) == true ||
            x.Monsters?.Any(k => k.Key is < 0 or > 32767 || k.Value?.Valid != true) == true) ||
            list.Select(x => x.Id).Distinct().Count() != list.Length ||
            !list.Any(x => x.Id == 1 && x.Stars == 0 && x.Rates == new EnemyRates() &&
                !(x.Classes?.Count > 0) && !(x.Monsters?.Count > 0)))
            throw new InvalidDataException("请检查难度 ID、名称、星数与倍率，保留普通难度 ID 1。");
        return list.OrderBy(x => x.Stars).ThenBy(x => x.Id).ToArray();
    }

    internal static DifficultyLevel[] Unlocked(IEnumerable<DifficultyLevel> options, int stars, bool restart) =>
        options.Where(x => x.Stars <= AvailableStars(stars, restart)).ToArray();

    private static void Reset() => selected = 1;
    private static JsonElement Capture() => JsonSerializer.SerializeToElement(new { Id = selected });
    private static void Restore(int version, JsonElement data)
    {
        if (version != 1 || !data.TryGetProperty("Id", out var id) || !id.TryGetInt32(out int value) || value < 1)
            throw new InvalidDataException("难度记录无效");
        selected = value;
    }

    internal static void RegisterSaveData()
    {
        Reset();
#if !ANDROID
        DifficultyPreview.Clear();
#endif
        if (installed) RegisterModules();
    }

    internal static void RegisterModules()
    {
        RecordExtensions.Register(Module, 1, Capture, Reset, Restore);
        SaveExtensions.Register(Module, 1, Capture, Reset, Restore);
    }

    internal static int AvailableStars(int stars, bool restart) => Math.Clamp(stars + (restart ? 1 : 0), 0, 99);

    internal static void Install()
    {
        if (installed) return;
#if ANDROID
        string userDiffPath = Path.Combine(MetalMax3.Android.AndroidPaths.UserDir, "difficulty.json");
        string dataDiffPath = Path.Combine(MetalMax3.Android.AndroidPaths.DataDir, "difficulty.json");
        string? diffJson = File.Exists(userDiffPath) ? File.ReadAllText(userDiffPath)
            : File.Exists(dataDiffPath) ? File.ReadAllText(dataDiffPath)
            : ReadEmbeddedDifficultyJson();
        try
        {
            if (string.IsNullOrWhiteSpace(diffJson)) throw new FileNotFoundException("未找到 difficulty.json（外部与内嵌均缺失）");
            levels = Parse(diffJson);
        }
#else
        string userDiffPath = Path.Combine(AppContext.BaseDirectory, "user", "difficulty.json");
        string dataDiffPath = Path.Combine(AppContext.BaseDirectory, "data", "difficulty.json");
        string diffPath = File.Exists(userDiffPath) ? userDiffPath : dataDiffPath;
        try { levels = Parse(File.ReadAllText(diffPath)); }
#endif
        catch (Exception ex)
        {
            GameLogger.Info("NG", $"难度配置读取失败，保留原版流程。{ex.Message}");
            GameDialogs.ShowDebugToast("难度配置无效，请检查 difficulty.json");
            return;
        }
        installed = true;
#if !ANDROID
        DifficultyPreview.Install();
#endif
        var titleCard = F.Patches.FUN_020D91C8;
        F.Patches.FUN_020D91C8 = c =>
        {
            if (c.R14 is 0x020D9303 or 0x020D94A7 or 0x020D9993) PrepareCard(c);
            titleCard(c);
        };
        var memoryCard = F.Patches.FUN_020430C8;
        F.Patches.FUN_020430C8 = c =>
        {
            if (c.R14 is 0x02043201 or 0x020433BD or 0x02046617) PrepareCard(c);
            memoryCard(c);
        };
        var fresh = F.Patches.FUN_02069FC4;
        F.Patches.FUN_02069FC4 = c =>
        {
            if (c.R14 == 0x020D9647 && !WanMultiplayer.IsActive) Reset();
            fresh(c);
        };
        var flag = F.Patches.FUN_020C9E64;
        F.Patches.FUN_020C9E64 = c =>
        {
            bool title = c.R14 == 0x020D9783 && c.R0 == 0x32F && !WanMultiplayer.IsActive;
            flag(c);
            if (!title || Recomp.IsUnwinding) return;
            cleared = c.R0 != 0;
            int stars = M.Peek<byte>(StarsAddress);
            if (!levels.Any(x => x.Id == selected && x.Stars <= stars)) Reset();
            GameLogger.Info("NG", $"槽 {M.Peek<byte>(StarsAddress+1)+1} 星 {stars} 通关 {cleared} 难度 {selected}");
            // 只改变本次分支返回值，不写通关标志。非通关星档永远向原版返回继续。
            if (stars > 0) c.R0 = 1;
        };
        var prompt = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = c =>
        {
            if (c.R14 != 0x020D97A1 || c.R1 != 0x49 || Recomp.HasPendingResume || WanMultiplayer.IsActive)
            {
                prompt(c);
                return;
            }
            if (!Show(c, out bool restart) && cleared && !Recomp.IsUnwinding) { prompt(c); return; }
            if (!Recomp.IsUnwinding) c.R0 = restart ? 1u : 0u;
        };
    }

    private static void PrepareCard(RecompContext c)
    {
        if (Recomp.HasPendingResume || WanMultiplayer.IsActive || c.R0 > 3) return;
        int stars = c.R2 == 0 ? 0 : M.Peek<byte>(c.R2 + 0x1A);
        // 槽 3 是保存完成后原版用当前游戏生成的新摘要，不能显示被覆盖的旧记录。
        var part = stars == 0 ? null : c.R0 == 3 ? new SaveExtensions.Part(1, Capture()) :
            SoldierTrial.PreviewModule(c.R0, Module);
        string name = PreviewName(levels, stars, part);
#if !ANDROID
        DifficultyPreview.Set(c.R0, name, c.R14 is 0x020D9303 or 0x02043201);
#endif
        GameLogger.Info("NG", $"预览 {c.R14:X8} 槽 {c.R0 + 1} 星 {stars} 难度 {name}");
    }

    internal static string PreviewName(DifficultyLevel[] options, int stars, SaveExtensions.Part? part)
    {
        if (stars <= 0) return "";
        int id = part is { Version: 1, Data.ValueKind: JsonValueKind.Object } &&
            part.Data.TryGetProperty("Id", out var field) && field.ValueKind == JsonValueKind.Number &&
            field.TryGetInt32(out int value) ? value : 1;
        var level = options.FirstOrDefault(x => x.Id == id && x.Stars <= stars) ?? options.First(x => x.Id == 1);
        if (!string.IsNullOrWhiteSpace(level.ShortName)) return level.ShortName.Trim();
        string name = level.Name;
        return name.Length > 2 && name.EndsWith("难度", StringComparison.Ordinal) ? name[..^2] : name;
    }

    private static string? ReadEmbeddedDifficultyJson()
    {
        using var stream = typeof(NgDifficulty).Assembly.GetManifestResourceStream("difficulty.json");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static bool Show(RecompContext c, out bool restart)
    {
        restart = false;
        int stars = M.Peek<byte>(StarsAddress), slot = M.Peek<byte>(StarsAddress+1) + 1;
        string title = $"记忆 {slot}   ·   {stars} 星";
        var actions = new List<GameDialogs.Option> { new(0, "继续游戏") };
        if (cleared) actions.Add(new(1, "重新开始游戏"));
        if (stars > 0) actions.Add(new(2, "改变游戏模式"));
        while (!Recomp.IsUnwinding)
        {
            string current = levels.First(x => x.Id == selected).Name;
            string description = cleared ? "重开将继承成长和物品资料。" : "改变模式会保留进度。";
            if (!NativeDialogPresentation.TryChoose(c, title, $"当前为{current}。\n{description}",
                actions.ToArray(), out int action, preserveNativeBody: true)) return false;
            if (Recomp.IsUnwinding || action <= 0) return true;
            int available = AvailableStars(stars, action == 1);
            var unlocked = Unlocked(levels, stars, action == 1);
            var next = levels.FirstOrDefault(x => x.Stars > available);
            string hint = next == null ? "所有难度均已开放。" : $"{next.Name}需要{next.Stars}星。";
            if (!NativeDialogPresentation.TryChoose(c, $"选择难度   ·   {available} 星", hint + "\n请在记忆中心保存。",
                unlocked.Select(x => new GameDialogs.Option(x.Id, x.Name)).ToArray(), out int choice,
                initialOption: Math.Max(0, Array.FindIndex(unlocked, x => x.Id == selected)), preserveNativeBody: true)) return true;
            if (Recomp.IsUnwinding) return true;
            if (!unlocked.Any(x => x.Id == choice)) continue;
            selected = choice;
            restart = action == 1 && cleared;
            GameLogger.Info("NG", $"槽 {slot} 重开 {restart} 可用星 {available} 选择难度 {choice}");
            return true;
        }
        return true;
    }
}
