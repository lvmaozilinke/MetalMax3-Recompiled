using System.Globalization;
using System.Text.RegularExpressions;

namespace MetalMax3.Experimental.HdDialogText;

// 对话组件只读一个 RCSS 规则。原版负责布局时序，宿主将属性传给字形和 GX 渲染器。
internal sealed record DialogSkin(int Left = 4, int Top = 137, int? Tint = null,
    string? Font = null, float? Size = null, int Ink = 0xFFFFFF)
{
    internal static void Install(string dataFolder, NDSRenderer.FrameRenderer? renderer, int font, int size, int tint)
    {
        var skin = Load(dataFolder);
        HdText.Install(font, size, skin);
        if (renderer == null) return;
        renderer.DialogTint = tint;
        renderer.DialogColor = skin.Tint;
        renderer.DialogInk = skin.Ink;
        renderer.DialogOffset = (skin.Left-4, skin.Top-137);
    }

    internal static DialogSkin Load(string dataFolder)
    {
        var path = Path.Combine(dataFolder,"components","hd-dialog","theme.rcss");
        try
        {
            if (!File.Exists(path)) return new();
            string css = Regex.Replace(File.ReadAllText(path), @"/\*[\s\S]*?\*/", "");
            var rule = Regex.Match(css, @"^\s*\.hd-dialog\s*\{([^{}]*)\}\s*$");
            if (!rule.Success) throw new FormatException("需要 .hd-dialog 样式块");
            var skin = new DialogSkin();
            foreach (var declaration in rule.Groups[1].Value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = declaration.Split(':',2,StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[1].Length == 0) throw new FormatException(declaration);
                string value = parts[1];
                if (value == "auto") continue;
                skin = parts[0] switch
                {
                    "left" => skin with { Left = Position(value,8) },
                    "top" => skin with { Top = Position(value,137) },
                    "font-family" => skin with { Font = value.Trim('"', (char)39) },
                    "font-size" => skin with { Size = Pixels(value,9,13) },
                    "background-color" => skin with { Tint = Rgb(value) },
                    "color" => skin with { Ink = Rgb(value) },
                    _ => throw new FormatException(declaration)
                };
            }
            GameLogger.Info("HD-SKIN", $"{path} {skin}");
            return skin;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            GameLogger.Info("HD-SKIN", $"{path} 回退到设置 {e.Message}");
            return new();
        }
    }

    private static int Rgb(string value) => value.Length == 7 && value[0] == '#' &&
        int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int n)
        ? n : throw new FormatException(value);

    private static float Pixels(string value,int min,int max) => value.EndsWith("px",StringComparison.Ordinal) &&
        float.TryParse(value.AsSpan(0,value.Length-2),NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out float n)
        && n >= min && n <= max ? n : throw new FormatException(value);

    private static int Position(string value,int max)
    {
        float n = Pixels(value,0,max);
        return (int)n == n ? (int)n : throw new FormatException(value);
    }
}
