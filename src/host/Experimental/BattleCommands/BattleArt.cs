#if !ANDROID
using System.Drawing;
using System.Drawing.Imaging;
#endif
using System.Text.Json;

namespace MetalMax3.Experimental;

internal static class BattleArt
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "data", "battle_menu");
    private sealed record Mapping(int Id, string Icon);
    private static readonly Lazy<Dictionary<int, string>> Skills = new(LoadSkills);
    private static readonly string[] Faces = new string[16];

    internal static string Face(int index) =>
        (uint)index < Faces.Length && Faces[index] != null ? Faces[index] : "skill";

    internal static string Weapon(string type, string fallback) =>
        SharedIcons.Resolve("weapon_" + type, fallback);

    internal static string Skill(int id) => Skills.Value.GetValueOrDefault(id, "skill");

    private static Dictionary<int, string> LoadSkills()
    {
        var result = new Dictionary<int, string>();
        try
        {
            string path = Path.Combine(Root, "skill_icons.json");
            using var input = File.Exists(path) ? File.OpenRead(path)
                : typeof(BattleArt).Assembly.GetManifestResourceStream("BattleSkillIcons.json")!;
            foreach (var entry in JsonSerializer.Deserialize<Mapping[]>(input) ?? [])
            {
                if (entry == null || string.IsNullOrEmpty(entry.Icon) || entry.Icon.Length > 48 ||
                    entry.Icon.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_'))) continue;
                string file = "skill_" + entry.Icon;
                result[entry.Id] = SharedIcons.Resolve(file, entry.Icon switch
                {
                    "tank" => "w_tank_1", "motorcycle" => "w_moto_1",
                    "human" => "w_human_1", "heal" => "item_box", _ => "skill"
                });
            }
        }
        catch (Exception e) { GameLogger.Warn("BattleArt", e.Message); }
        return result;
    }

    // ICON07.TEX from the in-memory menu archive, after character pack substitution.
    internal static byte[] Prepare(byte[] rom)
    {
        Array.Clear(Faces);
#if ANDROID
        return rom;
#else
        if (!OperatingSystem.IsWindows()) return rom;
        try
        {
            int pak = BitConverter.ToInt32(rom, BitConverter.ToInt32(rom, 72) + 77*8);
            int entry = pak + BitConverter.ToUInt16(rom, pak+2) + 26*8;
            var tex = rom.AsSpan(pak + BitConverter.ToInt32(rom, entry+4), BitConverter.ToInt32(rom, entry));
            if (tex.Length < 8904 || !tex.Slice(48,4).SequenceEqual("TXIM"u8) ||
                !tex.Slice(8768,4).SequenceEqual("TXPL"u8)) return rom;
            for (int i = 0; i < Faces.Length; i++)
            {
                using var bitmap = new Bitmap(28,16);
                for (int y = 0; y < 16; y++)
                    for (int x = 0; x < 28; x++)
                    {
                        int index = tex[56 + (17*i+y+1)*32+x];
                        if (index is 0 or >= 64) continue;
                        int color = BitConverter.ToUInt16(tex.Slice(8776 + 2*index, 2));
                        int Channel(int shift) => ((color >> shift) & 31)*255/31;
                        bitmap.SetPixel(x, y, Color.FromArgb(Channel(0),Channel(5),Channel(10)));
                    }
                string key = $"eye_{i:D2}";
                using var png = new MemoryStream();
                bitmap.Save(png, ImageFormat.Png);
                UiBridge.mm3_ui_set_portrait(i, png.GetBuffer(), checked((int)png.Length));
                Faces[i] = key;
            }
        }
        catch (Exception e) { GameLogger.Warn("BattleArt", e.Message); }
        return rom;
#endif
    }
}
