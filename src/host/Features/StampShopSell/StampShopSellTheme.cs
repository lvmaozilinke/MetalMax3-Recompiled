#if !MM3_ANDROID
using System.Drawing;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 从 <c>theme.css</c> 读取共享配色，供游戏内位图渲染器使用，
/// 与浏览器实时预览台共用同一份颜色契约。文件缺失或解析失败时回退到内置默认值。
/// </summary>
internal static class StampShopSellTheme
{
    private static readonly Dictionary<string, Color> Defaults = new(StringComparer.Ordinal)
    {
        ["panel-green"] = Color.FromArgb(0x3a, 0x63, 0x26),
        ["panel-hi"] = Color.FromArgb(0x63, 0x90, 0x45),
        ["panel-lo"] = Color.FromArgb(0x21, 0x39, 0x15),
        ["border-dark"] = Color.FromArgb(0x1d, 0x37, 0x16),
        ["border-hi"] = Color.FromArgb(0x8f, 0xb7, 0x7a),
        ["list-bg"] = Color.FromArgb(0x06, 0x08, 0x05),
        ["list-frame"] = Color.FromArgb(0x18, 0x2b, 0x10),
        ["list-divider"] = Color.FromArgb(0x19, 0x2a, 0x12),
        ["list-accent"] = Color.FromArgb(0x58, 0x82, 0x3e),
        ["green-text"] = Color.FromArgb(0x82, 0xee, 0x22),
        ["green-outline"] = Color.FromArgb(0x10, 0x28, 0x04),
        ["pager-green"] = Color.FromArgb(0x85, 0xf5, 0x27),
        ["pager-red-hi"] = Color.FromArgb(0xe6, 0x00, 0x00),
        ["pager-red-lo"] = Color.FromArgb(0xa8, 0x00, 0x00),
        ["qty-top-0"] = Color.FromArgb(0x58, 0x7b, 0x44),
        ["qty-top-1"] = Color.FromArgb(0x3e, 0x59, 0x30),
        ["qty-top-2"] = Color.FromArgb(0x3d, 0x57, 0x2f),
        ["qty-top-3"] = Color.FromArgb(0x5d, 0x86, 0x49),
        ["qty-box-0"] = Color.FromArgb(0x56, 0x79, 0x42),
        ["qty-box-1"] = Color.FromArgb(0x3d, 0x58, 0x2f),
        ["qty-box-2"] = Color.FromArgb(0x3b, 0x55, 0x2e),
        ["qty-box-3"] = Color.FromArgb(0x5c, 0x85, 0x48),
        ["bag-dark"] = Color.FromArgb(0x7d, 0x84, 0x00),
        ["bag-hi"] = Color.FromArgb(0xf2, 0xf8, 0x28),
        ["bag-mid"] = Color.FromArgb(0xcd, 0xd4, 0x00),
        ["bag-lo"] = Color.FromArgb(0x9e, 0xa6, 0x00),
        ["ok-border"] = Color.FromArgb(0x9a, 0x32, 0x00),
        ["ok-bg"] = Color.FromArgb(0xc8, 0x4c, 0x00),
        ["ok-hi"] = Color.FromArgb(0xf0, 0x7e, 0x18),
        ["text-white"] = Color.FromArgb(0xff, 0xff, 0xff),
        ["bg-black"] = Color.FromArgb(0x00, 0x00, 0x00),
    };

    private static readonly Dictionary<string, Color> Colors = Load();

    private static string? FindThemeFile()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "data", "theme.css"),
            Path.Combine(AppContext.BaseDirectory, "theme.css"),
            Path.Combine(Environment.CurrentDirectory, "data", "theme.css"),
            Path.Combine(Environment.CurrentDirectory, "theme.css"),
        ];
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        // 开发时从源码目录回退查找
        string src = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..",
            "src", "host", "Features", "StampShopSell", "theme.css");
        return File.Exists(src) ? Path.GetFullPath(src) : null;
    }

    private static Dictionary<string, Color> Load()
    {
        var result = new Dictionary<string, Color>(Defaults, StringComparer.Ordinal);
        string? file = FindThemeFile();
        if (file is null) return result;
        try
        {
            foreach (var line in File.ReadAllLines(file))
            {
                int colon = line.IndexOf(':');
                if (colon < 0) continue;
                string key = line[..colon].Trim().TrimStart('-');
                string val = line[(colon + 1)..].Trim().TrimEnd(';');
                if (!val.StartsWith('#') || val.Length is not (7 or 9)) continue;
                if (!result.ContainsKey(key)) continue;
                result[key] = Color.FromArgb(
                    Convert.ToInt32(val[1..3], 16),
                    Convert.ToInt32(val[3..5], 16),
                    Convert.ToInt32(val[5..7], 16));
            }
        }
        catch { /* 解析失败保留默认配色 */ }
        return result;
    }

    internal static Color Get(string key) => Colors.TryGetValue(key, out var c) ? c : Defaults.GetValueOrDefault(key, Color.Magenta);
    internal static string Hex(string key)
    {
        var c = Get(key);
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }
}
#endif
