using System.Text.Json;

namespace MetalMax3.Roguelike;

internal sealed class RogueOriginalItem
{
    public int Id { get; set; }
    public int Cat { get; set; }
    public int Price { get; set; }
    public int Detail { get; set; }
    public int GlyphCount { get; set; }
    public string Name { get; set; } = "";
    public int[] Flags { get; set; } = [];
    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name
        : !string.IsNullOrWhiteSpace(RoguelikeOriginalData.ItemEffect(Id)?.Name) ? RoguelikeOriginalData.ItemEffect(Id)!.Name
        : !string.IsNullOrWhiteSpace(RoguelikeOriginalData.VehiclePart(Id)?.Name) ? RoguelikeOriginalData.VehiclePart(Id)!.Name
        : $"原版物品 #{Id}（类别 {Cat}）";
}

internal sealed class RogueOriginalMonster
{
    public int Id { get; set; }
    public int Lvl { get; set; }
    public int Hp { get; set; }
    public int Atk { get; set; }
    public int Defense { get; set; }
    public int Spd { get; set; }
    public int Exp { get; set; }
    public int Money { get; set; }
    public int[][] Drops { get; set; } = [];
    public string Name { get; set; } = "";
    public string DisplayName => RoguelikeConfig.GetMonsterDisplayNameOverride(Id)
        ?? (!string.IsNullOrWhiteSpace(Name) ? Name : RoguelikeOriginalData.MonsterFallbackName(Id) ?? $"原版敌人 #{Id}");
}

internal sealed class RogueItemEffect
{
    public int Tier { get; set; }
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Stats { get; set; } = "";
    public string Effect { get; set; } = "";
    public string[] Classes { get; set; } = [];
    public int Atk { get; set; }
    public int Def { get; set; }
    public bool IsDog { get; set; }
}

internal sealed class RogueVehiclePartDef
{
    public int Id { get; set; }
    public int Cat { get; set; }
    public int Tier { get; set; }
    public string Name { get; set; } = "";
    public string Effect { get; set; } = "";
    public int Price { get; set; }
    public int Atk { get; set; }
    public int Def { get; set; }
    public int MaxAmmo { get; set; }
    public int Weight { get; set; }
}

/// <summary>
/// 原版数据目录。物品/敌人数值直接来自解包 ROM 表，名称仅在原版掉落槽与资料表严格吻合时采用；
/// 未完成字形解码的名称保留原版 ID 而不是编造名称或数值。
/// </summary>
internal static class RoguelikeOriginalData
{
    // 原版战斗队列只接受 1..514 号怪物；目录中其余编号不能送入遇敌。
    public const int MaxNativeBattleMonsterId = 514;

    private sealed class CatalogFile
    {
        public List<RogueOriginalItem> Items { get; set; } = [];
        public List<RogueOriginalMonster> Monsters { get; set; } = [];
    }

    private static readonly Lazy<CatalogFile> s_file = new(() =>
    {
        using Stream s = typeof(RoguelikeOriginalData).Assembly.GetManifestResourceStream("roguelike_catalog.json")
            ?? throw new InvalidOperationException("缺少内嵌原版数据目录 roguelike_catalog.json");
        return JsonSerializer.Deserialize<CatalogFile>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("原版数据目录反序列化失败");
    });

    private static readonly Lazy<Dictionary<int, RogueItemEffect>> s_effects = new(() =>
    {
        using Stream? s = typeof(RoguelikeOriginalData).Assembly.GetManifestResourceStream("roguelike_item_effects.json");
        if (s == null) return new Dictionary<int, RogueItemEffect>();
        var raw = JsonSerializer.Deserialize<Dictionary<string, RogueItemEffect>>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        var map = new Dictionary<int, RogueItemEffect>();
        if (raw != null)
        {
            foreach (var (k, v) in raw)
            {
                if (int.TryParse(k, out int id) && v != null)
                    map[id] = v;
            }
        }
        return map;
    });

    private sealed class VehiclePartsFile
    {
        public Dictionary<string, int[]> ChassisHoles { get; set; } = [];
        public List<RogueVehiclePartDef> Parts { get; set; } = [];
    }

    private static readonly Lazy<VehiclePartsFile> s_vehicleParts = new(() =>
    {
        using Stream? s = typeof(RoguelikeOriginalData).Assembly.GetManifestResourceStream("roguelike_vehicle_parts.json");
        if (s == null) return new VehiclePartsFile();
        return JsonSerializer.Deserialize<VehiclePartsFile>(s, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? new VehiclePartsFile();
    });

    private static readonly Lazy<Dictionary<int, RogueVehiclePartDef>> s_vehiclePartMap = new(() =>
        s_vehicleParts.Value.Parts.ToDictionary(p => p.Id));

    private static readonly Lazy<Dictionary<ushort, string>> s_glyphs = new(() =>
    {
        using Stream? s = typeof(RoguelikeOriginalData).Assembly.GetManifestResourceStream("roguelike_glyph_map.json");
        if (s == null) return new Dictionary<ushort, string>();
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(s);
        var map = new Dictionary<ushort, string>();
        if (raw != null)
        {
            foreach (var (k, v) in raw)
            {
                if (ushort.TryParse(k, out ushort code) && !string.IsNullOrEmpty(v))
                    map[code] = v;
            }
        }
        return map;
    });

    public static string DecodeNameGlyphs(ReadOnlySpan<ushort> glyphs)
    {
        var sb = new System.Text.StringBuilder(glyphs.Length);
        var map = s_glyphs.Value;
        for (int i = 0; i < glyphs.Length; i++)
        {
            ushort g = glyphs[i];
            if (g == 0) break;
            if (!map.TryGetValue(g, out string? ch) || string.IsNullOrEmpty(ch) || ch == "□")
                return "";
            sb.Append(ch);
        }
        string raw = sb.ToString().Trim();
        if (raw.Length == 0) return "";
        string[] suffixes = [" -男", "-男", " -女", "-女", "（男）", "（女）", "(男)", "(女)"];
        foreach (string suf in suffixes)
        {
            if (raw.EndsWith(suf, StringComparison.Ordinal))
            {
                raw = raw[..^suf.Length].Trim();
                break;
            }
        }
        return raw;
    }

    public static IReadOnlyList<RogueOriginalItem> Items => s_file.Value.Items;
    public static IReadOnlyList<RogueOriginalMonster> Monsters => s_file.Value.Monsters;
    public static IReadOnlyList<RogueVehiclePartDef> VehicleParts => s_vehicleParts.Value.Parts;
    public static RogueVehiclePartDef? VehiclePart(int id) => s_vehiclePartMap.Value.TryGetValue(id, out var p) ? p : null;
    public static int[] VehicleChassisHoles(int record) =>
        s_vehicleParts.Value.ChassisHoles.TryGetValue(record.ToString(), out var holes) ? holes : [];

    public static string VehiclePartEffectSummary(int id)
    {
        var part = VehiclePart(id);
        if (part == null) return "";
        string cat = CategoryName(part.Cat);
        string wt = part.Weight > 0 ? $" · 重 {part.Weight / 100.0:0.##}t" : "";
        string summary = part.Cat switch
        {
            14 or 15 or 16 => $"{cat} · 攻击 {part.Atk}{(part.MaxAmmo > 0 ? $" · 弹药 {part.MaxAmmo}" : "")}{wt}",
            12 => $"{cat} · 载重 {part.Atk} · 防 {part.Def}{wt}",
            13 => $"{cat} · 命中 +{part.Atk}% · 回避 +{part.MaxAmmo}% · 防 {part.Def}{wt}",
            20 => $"{cat} · 恢复战车 SP {part.Atk}",
            _ => $"{cat}{wt}",
        };
        if (!string.IsNullOrWhiteSpace(part.Effect)) summary += $" · {part.Effect}";
        return summary;
    }

    public static RogueOriginalItem? Item(int id) => id >= 0 && id < Items.Count ? Items[id] : null;
    public static RogueOriginalMonster? Monster(int id) => id >= 0 && id < Monsters.Count ? Monsters[id] : null;

    /// <summary>外部 UI 专用补名表：为原版目录中未解码名称的 8 个赏金首提供准确中文显示名（不影响原版单机）。</summary>
    public static string? MonsterFallbackName(int id)
    {
        string? configured = RoguelikeConfig.GetMonsterDisplayNameOverride(id);
        if (configured != null) return configured;
        return id switch
        {
            417 => "多明戈斯",
            422 => "沙门氏车",
            426 => "火星水母",
            443 => "阿尔梅达",
            450 => "极速王者",
            452 => "冥界列车",
            467 => "奥罗克",
            509 => "土星水母",
            _ => null,
        };
    }
    public static bool HasItemEffect(int id) => s_effects.Value.TryGetValue(id, out var e) && !string.IsNullOrWhiteSpace(e.Summary);
    public static RogueItemEffect? ItemEffect(int id) => s_effects.Value.TryGetValue(id, out var e) ? e : null;

    public static bool HasResolvedName(int id)
    {
        if (!string.IsNullOrWhiteSpace(Item(id)?.Name)) return true;
        if (!string.IsNullOrWhiteSpace(ItemEffect(id)?.Name)) return true;
        if (!string.IsNullOrWhiteSpace(VehiclePart(id)?.Name)) return true;
        return false;
    }

    public static string ItemDisplayName(int id)
    {
        var item = Item(id);
        if (!string.IsNullOrWhiteSpace(item?.Name)) return item!.Name;
        var eff = ItemEffect(id);
        if (!string.IsNullOrWhiteSpace(eff?.Name)) return eff!.Name;
        var vp = VehiclePart(id);
        if (!string.IsNullOrWhiteSpace(vp?.Name)) return vp!.Name;
        return item?.DisplayName ?? $"#{id}";
    }

    public static int ItemTier(int id)
    {
        var eff = ItemEffect(id);
        if (eff != null && eff.Tier is >= 1 and <= 5) return eff.Tier;
        int power = (eff?.Atk ?? 0) + (eff?.Def ?? 0);
        int price = Item(id)?.Price ?? 0;
        int byPrice = price switch { >= 8000 => 5, >= 4000 => 4, >= 1500 => 3, >= 500 => 2, _ => 1 };
        int byStat = power switch { >= 60 => 5, >= 35 => 4, >= 20 => 3, >= 10 => 2, _ => 1 };
        return Math.Clamp(Math.Max(byPrice, byStat), 1, 5);
    }

    public static int VehiclePartTier(int id)
    {
        var part = VehiclePart(id);
        if (part != null && part.Tier is >= 1 and <= 5) return part.Tier;
        int price = part?.Price ?? 0;
        int atk = part?.Atk ?? 0;
        int byPrice = price switch { >= 20000 => 5, >= 10000 => 4, >= 4000 => 3, >= 1500 => 2, _ => 1 };
        int byAtk = atk switch { >= 120 => 5, >= 70 => 4, >= 35 => 3, >= 15 => 2, _ => 1 };
        return Math.Clamp(Math.Max(byPrice, byAtk), 1, 5);
    }

    public static bool IsDogEquipment(int id)
    {
        if (s_effects.Value.TryGetValue(id, out var eff) && eff.IsDog) return true;
        var item = Item(id);
        if (item == null || string.IsNullOrWhiteSpace(item.Name)) return false;
        return item.Name.Contains('犬') || item.Name.Contains('狗') || item.Name.Contains('汪');
    }

    public static bool CanPartyEquip(int id, IReadOnlyCollection<string> activeJobs, bool hasDog)
    {
        if (IsDogEquipment(id)) return hasDog;
        if (s_effects.Value.TryGetValue(id, out var eff) && eff.Classes is { Length: > 0 })
        {
            if (activeJobs.Count == 0) return true;
            foreach (string req in eff.Classes)
            {
                if (req.Contains('犬') || req.Contains('狗'))
                {
                    if (hasDog) return true;
                    continue;
                }
                foreach (string job in activeJobs)
                {
                    if (job.Contains(req, StringComparison.Ordinal) || req.Contains(job, StringComparison.Ordinal))
                        return true;
                    if (req == "主角" && job == "猎人") return true;
                }
            }
            return false;
        }
        return true;
    }

    public static string JobName(int classId) => classId switch
    {
        0 => "主角",
        1 or 9 => "猎人",
        2 or 10 => "战士",
        3 or 11 => "机械师",
        4 or 12 => "护士",
        5 or 13 => "摔跤手",
        6 or 14 => "艺术家",
        15 => "随行犬",
        _ => "冒险者",
    };

    public static string VehicleDefaultName(int record) => record switch
    {
        0 => "初始摩托",
        1 => "巡逻车",
        2 => "突击摩托",
        3 => "主战坦克",
        4 => "红狼战车",
        5 => "装甲车",
        6 => "生化坦克",
        7 => "对空坦克",
        8 => "未来摩托",
        9 => "四足战车",
        10 => "超大型坦克",
        11 => "未来坦克",
        _ => $"战车 #{record + 1}",
    };

    public static string ItemEffectSummary(int id)
    {
        if (s_effects.Value.TryGetValue(id, out var eff) && !string.IsNullOrWhiteSpace(eff.Summary))
            return eff.Summary;
        string vp = VehiclePartEffectSummary(id);
        if (!string.IsNullOrWhiteSpace(vp)) return vp;
        var item = Item(id);
        if (item == null) return "原版物品";
        return item.Price > 0 ? $"{CategoryName(item.Cat)} · 价值 {item.Price}G" : CategoryName(item.Cat);
    }

    public static string CategoryName(int cat) => cat switch
    {
        1 => "人类武器", 2 => "头部防具", 3 => "身体防具", 4 => "足部防具",
        5 => "手部防具", 6 => "饰品", 7 => "普通道具", 8 => "治疗道具",
        9 => "战斗道具", 11 => "战车底盘", 12 => "引擎", 13 => "C装置",
        14 => "主炮", 15 => "副炮", 16 => "S-E", 17 => "特殊主炮",
        18 => "特殊副炮", 19 => "特殊S-E", 20 => "车载道具",
        0 => "空", _ => $"原版类别 {cat}"
    };
}
