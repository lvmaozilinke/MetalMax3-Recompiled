using NDSRenderer;
using NTRModern.ARM9;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static class EnemyHp
{
    private static uint s_target;
    private static (int Current, int Maximum, int Style) s_last;
    private static TopOverlay? s_cached;

    public static void Install()
    {
        Funcs.Patches.FUN_020985FC = ctx =>
        {
            OnCursor(ctx.R14, ctx.R1);
            Funcs.Original.FUN_020985FC(ctx);
        };
    }

    internal static void OnCursor(uint returnAddress, uint target)
    {
        // Only the individual cursor loop (02097BD4), not the group positioning calls.
        if (returnAddress == 0x02097BD9)
            s_target = target;
    }

    // FUN_02079D04 (02079E44..02079E8E) checks the acting character's nine
    // skill slots. Equipment can also reveal rewards, but does not grant this HUD.
    private static bool HasHuntersEye()
    {
        uint actor = Memory.Peek<uint>(0x021A5CB0);
        if (actor >= 4) return false;
        uint character = Memory.Peek<ushort>(0x021A5EEA + actor * 0xB0);
        if (character >= 10) return false;
        uint skills = 0x021A0BCC + character * 0x70 + 0x3A;
        for (uint i = 0; i < 9; i++)
            if (Memory.Peek<byte>(skills + i * 2) == 9) return true;
        return false;
    }

    public static TopOverlay? TakeOverlay(bool inBattle, int scope, int style)
    {
        // Consume once per emulated frame, including while disabled, so cancel clears the HUD.
        uint target = s_target;
        s_target = 0;
#if MM3_ANDROID
        if (!inBattle || scope == 0 || target is < 0x02000000 or > 0x023FFF92 || !HasHuntersEye())
            return null;
#else
        if (!inBattle || scope == 0 || target is < 0x02000000 or > 0x023FFF92 ||
            (!MetalMax3.Roguelike.RoguelikeRuntime.IsDedicatedSaveSession && !HasHuntersEye()))
            return null;
#endif

        // FUN_020A3BC8 maps battle objects to combatants. Slots 0..6 belong to the party.
        uint slot = Memory.Peek<byte>(target + 0x6D);
        if (slot is < 7 or > 16) return null;
        uint entry = 0x021A5EE8 + slot * 0xB0;
        if (Memory.Peek<byte>(entry + 6) == 0) return null;
        // ENE_MONSTER.ARR + 0x16: odd class IDs include the wanted variants.
        bool boss = (Memory.Peek<byte>(entry + 0x44) & 1) != 0;
        if ((scope == 2 && !boss) || (scope == 3 && boss)) return null;

        int current = Memory.Peek<ushort>(entry + 0x48);
        int maximum = Memory.Peek<ushort>(entry + 0x4A);
        if (maximum == 0 || current == 0) return null;
        if (s_last != (current, maximum, style))
        {
            s_last = (current, maximum, style);
            s_cached = Draw(current, maximum, style);
        }
        return s_cached;
    }

    // Five-bit rows for digits 0..9, slash and percent, at native DS resolution.
    private static readonly byte[][] Glyphs =
    [
        [14,17,17,17,17,17,14], [4,12,4,4,4,4,14], [14,17,1,2,4,8,31],
        [30,1,1,14,1,1,30], [2,6,10,18,31,2,2], [31,16,16,30,1,1,30],
        [14,16,16,30,17,17,14], [31,1,2,4,8,8,8], [14,17,17,14,17,17,14],
        [14,17,17,15,1,1,14], [1,1,2,4,8,16,16], [25,26,2,4,8,11,19]
    ];

    private static TopOverlay Draw(int current, int maximum, int style)
    {
        // The Hunter’s Eye nameplate leaves room for rewards and resistances.
        int width = style == 2 ? 84 : 134;
        const int height = 9;
        const uint black = 0xFF13100F;
        var pixels = new uint[width * height];
        Array.Fill(pixels, black);
        int percent = Math.Clamp(current * 100 / maximum, 1, 100);
        int fill = style == 2 ? 0 : Math.Clamp(current * (width - 4) / maximum, 1, width - 4);
        uint color = percent <= 20 ? 0xFF3833C2u : percent <= 50 ? 0xFF167CC5u : 0xFF4C8820u;
        for (int y = 1; y < height - 1; y++)
        {
            var line = pixels.AsSpan(y * width + 1, width - 2);
            line.Fill(0xFF34302E);
            line.Slice(1, fill).Fill(y == 1 ? color + 0x00202020 : color);
        }

        string text = style switch
        {
            1 => $"{percent}%",
            2 => $"{current}/{maximum}",
            _ => $"{current}/{maximum}   {percent}%"
        };
        int start = (width - text.Length * 6 + 1) / 2;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == ' ') continue;
            var glyph = Glyphs[text[i] switch { '/' => 10, '%' => 11, _ => text[i] - '0' }];
            for (int y = 0; y < 7; y++)
            for (int x = 0; x < 5; x++)
            {
                if ((glyph[y] & (16 >> x)) == 0) continue;
                int index = (y + 1) * width + start + i * 6 + x;
                pixels[index + width + 1] = black;
                pixels[index] = 0xFFFFFFFF;
            }
        }
        return new TopOverlay(width, 20, pixels);
    }
}
