using LibRecomp;
using MetalMax3.NativeGame.Service;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    [ThreadStatic] private static ushort[]? levelText;
    private static bool formatterInstalled;

    // Install inside the NPC text observer so it also sees the substituted glyphs.
    internal static void InstallLevelText()
    {
        if (formatterInstalled) return;
        formatterInstalled = true;
        var format = Funcs.Patches.FUN_020258D4;
        Funcs.Patches.FUN_020258D4 = ctx =>
        {
            uint buffer = ctx.R1;
            bool replace = Fresh && levelText != null && ctx.R14 is 0x0205D1D3 or 0x0205D24B;
            format(ctx);
            if (!replace || !Fresh || levelText is not { } glyphs) return;
            levelText = null;
            for (int i = 0; i < glyphs.Length; i++) M.Poke<ushort>(buffer + (uint)i * 2) = glyphs[i];
            M.Poke<ushort>(buffer + (uint)glyphs.Length * 2) = 0;
        };
    }

    internal static void ShowLevel(RecompContext ctx, string[] pages)
    {
        if (!Fresh) return;
        // The caller already has an active return address. Reuse the original level-up
        // script, including its confirmation wait, with one short page per skill.
        foreach (string page in pages)
        {
            var glyphs = page.Select(NativeGlyphMap.Encode).ToArray();
            if (glyphs.Contains((ushort)0) || page.Split((char)10).Any(line => line.Length > 16))
            {
                notices.Enqueue(("副职业升级", page));
                continue;
            }
            levelText = glyphs;
            var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
            try
            {
                ctx.R0 = 0x80;
                Funcs.FUN_02079510(ctx);
                if (!Fresh) return;
                (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
                if (levelText != null) notices.Enqueue(("副职业升级", page));
            }
            finally { levelText = null; }
        }
    }
}
