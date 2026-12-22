using System.Text.Json;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 从「怪物图鉴/地图」字库表派生的 2 字节字形码位 → 汉字映射。
/// 只对已出现过的字形有定义；物品专属字形未覆盖时保持「?」。
/// </summary>
internal static class NativeGlyphMap
{
    private static readonly Lazy<Dictionary<ushort, string>> s_map = new(() =>
    {
        using var stream = typeof(NativeGlyphMap).Assembly.GetManifestResourceStream("NativeGlyphMap.json")
            ?? throw new InvalidDataException("Missing native glyph map.");
        var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidDataException("Empty native glyph map.");
        var map = new Dictionary<ushort, string>(raw.Count);
        foreach (var (key, value) in raw)
            if (ushort.TryParse(key, out ushort code) && !string.IsNullOrEmpty(value))
                map[code] = value;
        return map;
    });

    internal static string Decode(ReadOnlySpan<ushort> glyphs)
    {
        var text = new System.Text.StringBuilder(glyphs.Length);
        foreach (ushort glyph in glyphs)
        {
            if (glyph == 0) break;
            text.Append(s_map.Value.TryGetValue(glyph, out string? ch) ? ch : "?");
        }
        return text.ToString();
    }
}
