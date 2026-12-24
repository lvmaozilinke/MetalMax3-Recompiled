using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MetalMax3.Roguelike;

internal sealed class RoguelikeConfigData
{
    public int Version { get; set; } = 1;
    public RogueMonstersConfig Monsters { get; set; } = new();
    public RogueScalingConfig Scaling { get; set; } = new();
    public RogueEconomyConfig Economy { get; set; } = new();
    public RogueVehiclesConfig Vehicles { get; set; } = new();
    public RogueRunConfig Run { get; set; } = new();
}

internal sealed class RogueMonstersConfig
{
    public int NormalMonsterMaxId { get; set; } = 402;
    public int[] ExcludedMonsterIds { get; set; } = [258, 259, 260, 261, 262, 263, 264, 456, 457, 458, 459, 460, 461, 462, 463];
    public int[] ExcludedBountyIds { get; set; } = [20];
    public int[] RequireVehicleMonsterIds { get; set; } = [328, 344];
    public Dictionary<string, int> MonsterMinStage { get; set; } = new()
    {
        ["424"] = 8,
        ["425"] = 8,
        ["430"] = 8,
        ["455"] = 8,
        ["476"] = 8,
        ["490"] = 8,
        ["513"] = 20,
    };
    public Dictionary<string, int> BountyMinStage { get; set; } = new()
    {
        ["6"] = 8,
        ["9"] = 8,
        ["18"] = 8,
        ["22"] = 8,
        ["28"] = 8,
        ["30"] = 20,
    };
    public Dictionary<string, string> MonsterDisplayNameOverrides { get; set; } = new()
    {
        ["223"] = "烧烤鼠",
        ["417"] = "多明戈斯",
        ["422"] = "沙门氏车",
        ["424"] = "气象云",
        ["426"] = "火星水母",
        ["443"] = "阿尔梅达",
        ["450"] = "极速王者",
        ["452"] = "冥界列车",
        ["467"] = "奥罗克",
        ["472"] = "章鱼·莫德",
        ["473"] = "章鱼·莫德",
        ["509"] = "土星水母",
    };
}

internal sealed class RogueScalingConfig
{
    public int[] NormalHpByStage { get; set; } = [180, 280, 420, 600, 850, 1150];
    public int[] BossHpByStage { get; set; } = [400, 650, 900, 1300, 1800, 2400];
    public float[] TargetAtkByStage { get; set; } = [45, 72, 105, 145, 190, 240];
    public float[] TargetDefByStage { get; set; } = [30, 50, 78, 110, 145, 185];
    public double EliteHpMult { get; set; } = 1.42;
    public double VehicleHpMultSingleEarly { get; set; } = 1.55;
    public double VehicleHpMultSingleLate { get; set; } = 1.62;
    public double VehicleHpMultMulti { get; set; } = 1.75;
    public double EndlessNormalHpGrowthMid { get; set; } = 1.16;
    public double EndlessNormalHpGrowthLate { get; set; } = 1.09;
    public double EndlessBossHpGrowthMid { get; set; } = 1.18;
    public double EndlessBossHpGrowthLate { get; set; } = 1.11;
    public float EndlessAtkStepMid { get; set; } = 28f;
    public float EndlessAtkStepLate { get; set; } = 22f;
    public float EndlessAtkCap { get; set; } = 1150f;
    public float EndlessDefStepMid { get; set; } = 18f;
    public float EndlessDefStepLate { get; set; } = 12f;
    public float EndlessDefCap { get; set; } = 550f;
    public double NormalHpCap { get; set; } = 48000;
    public double BossHpCap { get; set; } = 60000;
    public double EnemyDamageScaleMin { get; set; } = 0.12;
    public double EnemyDamageScaleMax { get; set; } = 4.0;
    public double PlayerBoostMax { get; set; } = 5.0;
}

internal sealed class RogueEconomyConfig
{
    public int ShopRerollCost { get; set; } = 50;
    public double SalvageRefundRate { get; set; } = 0.45;
    public double SpRefillCostPerPoint { get; set; } = 0.12;
    public int SpRefillMinCost { get; set; } = 20;
    public int AmmoRefillCostPerRound { get; set; } = 3;
    public int AmmoRefillMinCost { get; set; } = 25;
    public int NormalBattleBaseGold { get; set; } = 80;
    public int NormalBattlePerStageGold { get; set; } = 20;
    public int EliteBattleBaseGold { get; set; } = 160;
    public int EliteBattlePerStageGold { get; set; } = 40;
    public int BountyBaseGold { get; set; } = 600;
    public int BountyPerStageGold { get; set; } = 220;
}

internal sealed class RogueStarterWeaponConfig
{
    public int ItemId { get; set; } = 920;
    public int PartIndex { get; set; } = 5;
}

internal sealed class RogueVehiclesConfig
{
    public int MinSafeSpMargin { get; set; } = 60;
    public Dictionary<string, int> EarlyWeaponAtkCapByStage { get; set; } = new()
    {
        ["1"] = 360,
        ["2"] = 440,
        ["3"] = 540,
        ["4"] = 650,
        ["5"] = 780,
    };
    public Dictionary<string, RogueStarterWeaponConfig> StarterWeaponByVehicleRecord { get; set; } = new()
    {
        ["6"] = new RogueStarterWeaponConfig { ItemId = 920, PartIndex = 5 },
    };
}

internal sealed class RogueRunConfig
{
    public int PreferMonsterPortraitPct { get; set; }
    public int PreferBountyPortraitPct { get; set; }
    public int EndlessVehicleAirdropChancePct { get; set; } = 45;
}

/// <summary>
/// 肉鸽模式外部热加载配置。默认从内嵌 roguelike_config.json 读取；配置外部路径后按文件最后写入时间自动热重载，
/// 解析失败时仅记录警告并保留上次有效配置，绝不抛出异常。
/// </summary>
internal static class RoguelikeConfig
{
    private const string ResourceName = "roguelike_config.json";
    private static readonly object s_lock = new();
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static RoguelikeConfigData s_current = new();
    private static bool s_loaded;
    private static string? s_path;
    private static string? s_trackedPath;
    private static bool s_observedExists;
    private static DateTime s_lastWriteUtc = DateTime.MinValue;
    private static long s_lastLength = -1;

    internal static RoguelikeConfigData Current
    {
        get
        {
            EnsureLoaded();
            return s_current;
        }
    }

    internal static void ConfigurePath(string? path, bool exportDefaultIfMissing = false)
    {
        string? resolved = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { resolved = Path.GetFullPath(path); }
            catch { resolved = path; }
        }
        lock (s_lock)
        {
            if (resolved != null && exportDefaultIfMissing)
            {
                try
                {
                    if (!File.Exists(resolved))
                    {
                        string? dir = Path.GetDirectoryName(resolved);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        string? raw = ReadEmbeddedText();
                        if (raw != null) File.WriteAllText(resolved, raw, new UTF8Encoding(false));
                    }
                }
                catch (Exception ex)
                {
                    GameLogger.Warn("ROGUELIKE", $"导出默认肉鸽配置失败：{resolved}：{ex.Message}");
                }
            }
            s_path = resolved;
            s_trackedPath = null;
            s_observedExists = false;
            s_lastWriteUtc = DateTime.MinValue;
            s_lastLength = -1;
            LoadLocked();
        }
    }

    internal static void Reload()
    {
        lock (s_lock)
        {
            LoadLocked();
        }
    }

    internal static int GetNormalMonsterMaxId()
    {
        int raw = Current.Monsters.NormalMonsterMaxId;
        return raw <= 0
            ? RoguelikeOriginalData.MaxNativeBattleMonsterId
            : Math.Clamp(raw, 1, RoguelikeOriginalData.MaxNativeBattleMonsterId);
    }

    internal static bool IsMonsterExcluded(int monsterId)
    {
        int[]? ids = Current.Monsters.ExcludedMonsterIds;
        if (ids == null) return false;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] == monsterId) return true;
        }
        return false;
    }

    internal static bool IsBountyExcluded(int bountyId)
    {
        int[]? ids = Current.Monsters.ExcludedBountyIds;
        if (ids == null) return false;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] == bountyId) return true;
        }
        return false;
    }

    internal static bool RequiresVehicleForMonster(int monsterId)
    {
        int[]? ids = Current.Monsters.RequireVehicleMonsterIds;
        if (ids == null) return false;
        for (int i = 0; i < ids.Length; i++)
        {
            if (ids[i] == monsterId) return true;
        }
        return false;
    }

    internal static int GetMonsterMinStage(int monsterId)
    {
        return TryGetInt(Current.Monsters.MonsterMinStage, monsterId, out int value)
            ? Math.Max(1, value)
            : 1;
    }

    internal static int GetBountyMinStage(int bountyId)
    {
        return TryGetInt(Current.Monsters.BountyMinStage, bountyId, out int value)
            ? Math.Max(1, value)
            : 1;
    }

    internal static string? GetMonsterDisplayNameOverride(int monsterId)
    {
        var dict = Current.Monsters.MonsterDisplayNameOverrides;
        if (dict == null) return null;
        string key = monsterId.ToString(CultureInfo.InvariantCulture);
        if (dict.TryGetValue(key, out string? name) && !string.IsNullOrWhiteSpace(name)) return name;
        foreach (var (k, v) in dict)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            if (int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed == monsterId)
                return v;
        }
        return null;
    }

    internal static int? GetEarlyWeaponAtkCap(int stage)
    {
        return TryGetInt(Current.Vehicles.EarlyWeaponAtkCapByStage, stage, out int cap) ? cap : null;
    }

    internal static RogueStarterWeaponConfig? GetStarterWeaponForVehicle(int vehicleRecord)
    {
        var dict = Current.Vehicles.StarterWeaponByVehicleRecord;
        if (dict == null) return null;
        string key = vehicleRecord.ToString(CultureInfo.InvariantCulture);
        if (dict.TryGetValue(key, out RogueStarterWeaponConfig? cfg) && cfg != null) return cfg;
        foreach (var (k, v) in dict)
        {
            if (v == null) continue;
            if (int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed == vehicleRecord)
                return v;
        }
        return null;
    }

    private static bool TryGetInt(Dictionary<string, int>? dict, int key, out int value)
    {
        value = 0;
        if (dict == null) return false;
        if (dict.TryGetValue(key.ToString(CultureInfo.InvariantCulture), out int direct))
        {
            value = direct;
            return true;
        }
        foreach (var (k, v) in dict)
        {
            if (int.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed == key)
            {
                value = v;
                return true;
            }
        }
        return false;
    }

    private static void EnsureLoaded()
    {
        lock (s_lock)
        {
            if (!s_loaded)
            {
                LoadLocked();
                return;
            }
            string? path = s_path;
            bool exists = false;
            DateTime write = DateTime.MinValue;
            long length = -1;
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var info = new FileInfo(path);
                        exists = true;
                        write = info.LastWriteTimeUtc;
                        length = info.Length;
                    }
                }
                catch
                {
                    exists = false;
                }
            }
            if (!string.Equals(path, s_trackedPath, StringComparison.Ordinal)
                || exists != s_observedExists
                || (exists && (write != s_lastWriteUtc || length != s_lastLength)))
            {
                LoadLocked();
            }
        }
    }

    private static void LoadLocked()
    {
        string? path = s_path;
        s_trackedPath = path;
        if (!string.IsNullOrWhiteSpace(path))
        {
            bool exists = false;
            DateTime write = DateTime.MinValue;
            long length = -1;
            try
            {
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    exists = true;
                    write = info.LastWriteTimeUtc;
                    length = info.Length;
                }
            }
            catch (Exception ex)
            {
                GameLogger.Warn("ROGUELIKE", $"读取肉鸽配置元数据失败：{path}：{ex.Message}");
            }
            s_observedExists = exists;
            s_lastWriteUtc = write;
            s_lastLength = length;
            if (exists)
            {
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<RoguelikeConfigData>(json, s_jsonOptions);
                    if (parsed == null)
                    {
                        GameLogger.Warn("ROGUELIKE", $"肉鸽配置解析结果为空：{path}，保留上次有效配置");
                    }
                    else
                    {
                        s_current = Normalize(parsed);
                        s_loaded = true;
                        return;
                    }
                }
                catch (Exception ex)
                {
                    GameLogger.Warn("ROGUELIKE", $"解析肉鸽配置失败：{path}：{ex.Message}，保留上次有效配置");
                }
                s_loaded = true;
                // 外部文件存在但无法解析：保留上次有效配置；若外部文件随后变化或删除再重新加载。
                return;
            }
        }

        RoguelikeConfigData? embedded = LoadEmbedded();
        s_current = embedded ?? new RoguelikeConfigData();
        s_observedExists = false;
        s_lastWriteUtc = DateTime.MinValue;
        s_lastLength = -1;
        s_loaded = true;
    }

    private static RoguelikeConfigData? LoadEmbedded()
    {
        try
        {
            using Stream? stream = typeof(RoguelikeConfig).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null)
            {
                GameLogger.Warn("ROGUELIKE", "缺少内嵌默认配置 roguelike_config.json，使用内置默认值");
                return null;
            }
            var parsed = JsonSerializer.Deserialize<RoguelikeConfigData>(stream, s_jsonOptions);
            if (parsed == null)
            {
                GameLogger.Warn("ROGUELIKE", "内嵌默认配置 roguelike_config.json 解析为空，使用内置默认值");
                return null;
            }
            return Normalize(parsed);
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", $"解析内嵌默认配置失败：{ex.Message}，使用内置默认值");
            return null;
        }
    }

    private static string? ReadEmbeddedText()
    {
        try
        {
            using Stream? stream = typeof(RoguelikeConfig).Assembly.GetManifestResourceStream(ResourceName);
            if (stream == null) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            GameLogger.Warn("ROGUELIKE", $"读取内嵌默认配置失败：{ex.Message}");
            return null;
        }
    }

    private static RoguelikeConfigData Normalize(RoguelikeConfigData cfg)
    {
        cfg.Monsters ??= new RogueMonstersConfig();
        cfg.Scaling ??= new RogueScalingConfig();
        cfg.Economy ??= new RogueEconomyConfig();
        cfg.Vehicles ??= new RogueVehiclesConfig();
        cfg.Run ??= new RogueRunConfig();
        return cfg;
    }
}
