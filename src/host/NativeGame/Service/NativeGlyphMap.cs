using System.Text.Json;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 字库解码服务：把游戏的 2 字节自定义字形码位还原成中文文本。
/// 映射表内嵌在 <c>NativeGlyphMap.json</c>；用法见同目录 <c>README.md</c>。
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

    /// <summary>
    /// 把字形码位序列解码成中文文本。
    /// </summary>
    /// <param name="glyphs">u16 字形码位序列；遇到 0 提前结束。</param>
    /// <returns>解码后的文本，未收录字形以「?」占位。</returns>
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
