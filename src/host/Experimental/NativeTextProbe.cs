using LibRecomp.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>观察原版文本缓冲区；不修改客体内存、输入或返回值。</summary>
internal static class NativeTextProbe
{
    private static bool s_installed;

    // 仅包含对照这两个样本的 LC12 字模核实过的字符。未核实的码位保留十六进制。
    private static readonly Dictionary<ushort, char> VerifiedGlyphs = new()
    {
        [0x4E17]='说', [0x4E26]='下', [0x4E43]='战', [0x4E5F]='不', [0x4E95]='车',
        [0x4E9C]='错', [0x4EB6]='光', [0x4ECD]='？', [0x4ECE]='来', [0x4ED5]='动',
        [0x4F11]=' ', [0x4F36]='请', [0x4F38]='的', [0x4F3A]='。', [0x4F4D]='有',
        [0x4F57]='自', [0x4FB6]='我', [0x4FBF]='们', [0x4FD0]='！', [0x4FD7]='再',
        [0x5009]='次', [0x500F]='也', [0x5016]='就', [0x505A]='好', [0x5098]='机',
        [0x50B3]='那', [0x50ED]='是', [0x50EE]='怎', [0x50F5]='么', [0x50F9]='事',
        [0x5101]='然', [0x5132]='吗', [0x5169]='店', [0x522A]='管', [0x52C7]='品',
        [0x52F3]='章', [0x5301]='易', [0x5374]='哈', [0x53D6]='印', [0x53E4]='商',
        [0x53E8]='欢', [0x53EC]='门', [0x548C]='固', [0x557E]='「', [0x559C]='买',
        [0x5638]='集', [0x5642]='换', [0x566C]='专', [0x56A5]='货', [0x5728]='迎',
        [0x572D]='临', [0x576A]='问', [0x57C3]='交', [0x583A]='，', [0x5859]='负',
        [0x58DC]='着', [0x5929]='售', [0x5B8B]='什', [0x5C4D]='冲', [0x5C79]='些',
        [0x5E43]='…', [0x5F27]='啊', [0x6260]='购', [0x663C]='挺', [0x689D]='责',
        [0x6939]='抽', [0x6CD5]='奖', [0x0020]=' ', [0x3000]='　', [0x000A]=(char)10,
    };

    internal static void Install(string? romHash)
    {
        if (s_installed || Environment.GetEnvironmentVariable("MM3_NATIVE_TEXT_PROBE") != "1" ||
            romHash is not (RomVersions.ChineseBase or RomVersions.ChineseMerged)) return;
        s_installed = true;

        var pages = F.Patches.FUN_0206F4FC;
        F.Patches.FUN_0206F4FC = ctx =>
        {
            uint caller = ctx.R14;
            uint buffer = ctx.R1;
            pages(ctx);
            if (!Recomp.IsUnwinding && ctx.R0 != 0 && caller is 0x0206FCC7 or 0x0206FE05)
                Dump(caller == 0x0206FCC7 ? "first-page" : "next-page", buffer, 0x3D);
        };

        var indicator = F.Patches.FUN_0205C32C;
        F.Patches.FUN_0205C32C = ctx =>
        {
            if (ctx.R14 == 0x0206FE1D && !Recomp.IsUnwinding)
                Log("advance-indicator");
            indicator(ctx);
        };

        // 名牌管理器把即将绘制的字串传给测宽函数。
        var name = F.Patches.FUN_0205C798;
        F.Patches.FUN_0205C798 = ctx =>
        {
            if (ctx.R14 == 0x0205C721 && !Recomp.IsUnwinding) Dump("nameplate", ctx.R1, 32);
            name(ctx);
        };
    }

    private static void Dump(string kind, uint address, int limit)
    {
        if ((address & 1) != 0 || address < 0x02000000 || address > 0x02400000 - limit * 2) return;
        var words = new List<ushort>(limit);
        for (int i = 0; i < limit; i++)
        {
            ushort word = Memory.Peek<ushort>(address + (uint)(i * 2));
            if (word == 0) break;
            words.Add(word);
        }
        string raw = string.Join(" ", words.Select(word => word.ToString("X4")));
        string decoded = string.Concat(words.Select(word => VerifiedGlyphs.TryGetValue(word, out char glyph)
            ? glyph.ToString() : $"<{word:X4}>")).TrimEnd();
        Log($"{kind} text={decoded.ReplaceLineEndings(" | ")} words={raw}");
    }
    private static void Log(string message)
    {
        GameLogger.Info("NATIVE-TEXT", message);
        Console.Error.WriteLine($"[NATIVE-TEXT] {message}");
    }
}
