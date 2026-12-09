using NTRModern;

namespace MetalMax3;

internal enum AppLanguage
{
    ZhCn = 0,
    ZhTw = 1,
    En = 2,
    Ja = 3,
}

internal enum ScreenLayoutMode
{
    Stacked = 0,     // Even (Top above Bottom)
    TopOnly = 1,     // Single: Top
    BottomOnly = 2,  // Single: Bottom
    Auto3D = 3,      // Auto (3D screen)
}

internal sealed class HostSettings
{
    public AppLanguage Language { get; set; } = AppLanguage.ZhCn;
    public ScreenLayoutMode Layout { get; set; } = ScreenLayoutMode.Stacked;
    public bool SwapScreens { get; set; } = false;
    public int Scale { get; set; } = 2; // 1..4
    public bool Fullscreen { get; set; } = false;
    public int MarginWidth { get; set; } = 0; // 0 (4:3), 43 (16:9), 26 (16:10)
    public int Volume { get; set; } = 100; // 0..100
    public bool Muted { get; set; } = false;

    public Dictionary<Buttons, int> KeyBindings { get; } = CreateDefaultBindings();

    public static Dictionary<Buttons, int> CreateDefaultBindings() => new()
    {
        [Buttons.Up] = 0x57,     // W
        [Buttons.Down] = 0x53,   // S
        [Buttons.Left] = 0x41,   // A
        [Buttons.Right] = 0x44,  // D
        [Buttons.A] = 0x4B,      // K
        [Buttons.B] = 0x4A,      // J
        [Buttons.X] = 0x55,      // U
        [Buttons.Y] = 0x49,      // I
        [Buttons.L] = 0x51,      // Q
        [Buttons.R] = 0x45,      // E
        [Buttons.Select] = 0x31, // 1
        [Buttons.Start] = 0x32,  // 2
    };

    public HostSettings Clone()
    {
        var copy = new HostSettings
        {
            Language = Language,
            Layout = Layout,
            SwapScreens = SwapScreens,
            Scale = Scale,
            Fullscreen = Fullscreen,
            MarginWidth = MarginWidth,
            Volume = Volume,
            Muted = Muted,
        };
        foreach (var kv in KeyBindings)
        {
            copy.KeyBindings[kv.Key] = kv.Value;
        }
        return copy;
    }

    public void CopyFrom(HostSettings other)
    {
        Language = other.Language;
        Layout = other.Layout;
        SwapScreens = other.SwapScreens;
        Scale = other.Scale;
        Fullscreen = other.Fullscreen;
        MarginWidth = other.MarginWidth;
        Volume = other.Volume;
        Muted = other.Muted;
        foreach (var kv in other.KeyBindings)
        {
            KeyBindings[kv.Key] = kv.Value;
        }
    }

    public static HostSettings Load(string path)
    {
        var s = new HostSettings();
        if (!File.Exists(path)) return s;

        foreach (string rawLine in File.ReadAllLines(path))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "ui.language":
                    s.Language = val switch
                    {
                        "zh-CN" => AppLanguage.ZhCn,
                        "zh-TW" => AppLanguage.ZhTw,
                        "en" => AppLanguage.En,
                        "ja" => AppLanguage.Ja,
                        _ => s.Language,
                    };
                    break;
                case "display.layout":
                    s.Layout = val switch
                    {
                        "stacked" => ScreenLayoutMode.Stacked,
                        "top" => ScreenLayoutMode.TopOnly,
                        "bottom" => ScreenLayoutMode.BottomOnly,
                        "auto" => ScreenLayoutMode.Auto3D,
                        _ => s.Layout,
                    };
                    break;
                case "display.swap":
                    if (bool.TryParse(val, out bool swap)) s.SwapScreens = swap;
                    break;
                case "display.scale":
                    if (int.TryParse(val, out int scale)) s.Scale = Math.Clamp(scale, 1, 4);
                    break;
                case "display.fullscreen":
                    if (bool.TryParse(val, out bool fs)) s.Fullscreen = fs;
                    break;
                case "display.margin_width":
                    if (int.TryParse(val, out int mw)) s.MarginWidth = Math.Clamp(mw, 0, 72);
                    break;
                case "audio.volume":
                    if (int.TryParse(val, out int vol)) s.Volume = Math.Clamp(vol, 0, 100);
                    break;
                case "audio.muted":
                    if (bool.TryParse(val, out bool muted)) s.Muted = muted;
                    break;
                default:
                    if (key.StartsWith("controls.", StringComparison.Ordinal) &&
                        Enum.TryParse<Buttons>(key["controls.".Length..], ignoreCase: true, out var btn) &&
                        int.TryParse(val, out int vk) && vk > 0 && vk < 256)
                    {
                        s.KeyBindings[btn] = vk;
                    }
                    break;
            }
        }
        return s;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var lines = new List<string>
        {
            "# Metal Max 3 Static Recompilation Settings",
            $"ui.language = {Language switch { AppLanguage.ZhCn => "zh-CN", AppLanguage.ZhTw => "zh-TW", AppLanguage.En => "en", AppLanguage.Ja => "ja", _ => "zh-CN" }}",
            $"display.layout = {Layout switch { ScreenLayoutMode.Stacked => "stacked", ScreenLayoutMode.TopOnly => "top", ScreenLayoutMode.BottomOnly => "bottom", ScreenLayoutMode.Auto3D => "auto", _ => "stacked" }}",
            $"display.swap = {(SwapScreens ? "true" : "false")}",
            $"display.scale = {Scale}",
            $"display.fullscreen = {(Fullscreen ? "true" : "false")}",
            $"display.margin_width = {MarginWidth}",
            $"audio.volume = {Volume}",
            $"audio.muted = {(Muted ? "true" : "false")}",
        };
        foreach (var kv in KeyBindings.OrderBy(k => (int)k.Key))
        {
            lines.Add($"controls.{kv.Key.ToString().ToLowerInvariant()} = {kv.Value}");
        }
        File.WriteAllLines(path, lines);
    }

    public static string KeyName(int vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        return vk switch
        {
            0x0D => "Enter",
            0x10 => "Shift",
            0x11 => "Ctrl",
            0x12 => "Alt",
            0x1B => "Esc",
            0x20 => "Space",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            _ => $"VK_{vk:X2}",
        };
    }
}
