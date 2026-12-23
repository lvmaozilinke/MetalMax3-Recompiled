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
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"原版物品 #{Id}（类别 {Cat}）" : Name;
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
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"原版敌人 #{Id}" : Name;
}

internal sealed class RogueItemEffect
{
    public string Summary { get; set; } = "";
    public string Stats { get; set; } = "";
    public string Effect { get; set; } = "";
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
    public static RogueOriginalItem? Item(int id) => id >= 0 && id < Items.Count ? Items[id] : null;
    public static RogueOriginalMonster? Monster(int id) => id >= 0 && id < Monsters.Count ? Monsters[id] : null;
    public static bool HasItemEffect(int id) => s_effects.Value.TryGetValue(id, out var e) && !string.IsNullOrWhiteSpace(e.Summary);

    public static string ItemEffectSummary(int id)
    {
        if (s_effects.Value.TryGetValue(id, out var eff) && !string.IsNullOrWhiteSpace(eff.Summary))
            return eff.Summary;
        var item = Item(id);
        if (item == null) return "原版物品";
        return item.Price > 0 ? $"{CategoryName(item.Cat)} · 价值 {item.Price}G" : CategoryName(item.Cat);
    }

    public static string CategoryName(int cat) => cat switch
    {
        1 => "人类武器", 2 => "头部防具", 3 => "身体防具", 4 => "足部防具",
        5 => "手部防具", 6 => "饰品", 7 => "普通道具", 8 => "治疗道具",
        9 => "战斗道具", 0 => "空", _ => $"原版类别 {cat}"
    };
}
