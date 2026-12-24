using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>将麦秆镇印章店的开场与主菜单交给框架，交易流程仍由原版游戏处理。</summary>
internal static class StampShopDialog
{
    // 这些值是调用方写入 LR 的 Thumb 返回地址。用它们区分同一原生函数的不同调用方。
    private const uint IntroReturn = 0x0204B1D3;
    private const uint QuestionReturn = 0x0204B28B;
    private const uint MenuReturn = 0x0204B2BF;
    private static bool s_installed;
    // 开场成功接管后置位。出售和纪念品清单返回时继续走框架，离开店铺时清除。
    [ThreadStatic] private static bool s_frameworkShop;
    private static DialogCatalog.Document? LoadShop() =>
        DialogCatalog.Load<DialogCatalog.Document>(Path.Combine("麦秆镇", "印章店"), "stamp-shop");

    internal static void Install(string? romHash, bool enabled, bool debug)
    {
        bool trace = (enabled && debug) || Environment.GetEnvironmentVariable("MM3_STAMP_SHOP_DIALOG_TRACE") == "1";
        bool replace = enabled || Environment.GetEnvironmentVariable("MM3_STAMP_SHOP_DIALOG_UI") == "1";
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase) ||
            (!trace && !replace)) return;

        var shop = replace ? LoadShop() : null;
        var entries = shop is { Version: 1, Dialogues: not null } ? shop.Dialogues : [];
        var intro = entries.FirstOrDefault(entry => entry is { Options: null, Matches: not null } &&
            entry.Matches.Any(match => match is not null &&
                ConfiguredNpcDialogs.TryHex(match.MessageId, out uint id) && id == 0xB6F5713E &&
                ConfiguredNpcDialogs.TryHex(match.Caller, out uint caller) && caller == IntroReturn));
        var menu = entries.FirstOrDefault(entry => entry is { Options.Length: 3, CancelResult: -1, Matches: not null } &&
            entry.Matches.Any(match => match is not null &&
                ConfiguredNpcDialogs.TryHex(match.Function, out uint function) && function == 0x02045898 &&
                ConfiguredNpcDialogs.TryHex(match.Caller, out uint caller) && caller == MenuReturn) &&
            entry.Options.All(option => option is not null && !string.IsNullOrWhiteSpace(option.Label)) &&
            entry.Options.Select(option => option.NativeResult).Order().SequenceEqual([0, 1, 2]));
        GameDialogs.Option[] options = menu?.Options?.Select(option =>
            new GameDialogs.Option(option.NativeResult, option.Label)).ToArray() ?? [];

        if (menu is not null)
        {
            var nativeQuestion = F.Patches.FUN_0203C160;
            F.Patches.FUN_0203C160 = ctx =>
            {
                if (ctx.R14 == QuestionReturn && s_frameworkShop && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
                    return;
                nativeQuestion(ctx);
            };
        }

        var nativeIntro = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            if (ctx.R14 == IntroReturn && !Recomp.HasPendingResume && !Recomp.IsUnwinding)
            {
                s_frameworkShop = false;
                if (trace) Log($"intro message=0x{ctx.R0:X8}");
                if (enabled && debug) GameDialogs.ShowDebugToast($"开场消息 ID 0x{ctx.R0:X8} · LR 0x{ctx.R14:X8}");
                if (intro is not null && ctx.R0 == 0xB6F5713E &&
                    NativeDialogPresentation.TryChoose(ctx, intro.Title, intro.Text, [new(0, "继续")], out _))
                {
                    s_frameworkShop = !Recomp.IsUnwinding;
                    if (trace && s_frameworkShop) Log("framework intro completed");
                    return;
                }
            }
            nativeIntro(ctx);
        };

        // 两个原版子菜单都回到这里，可能跳过上面的提问钩子。
        var nativeMenu = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            if (ctx.R14 != MenuReturn || Recomp.HasPendingResume || Recomp.IsUnwinding)
            {
                nativeMenu(ctx);
                return;
            }
            if (enabled && debug) GameDialogs.ShowDebugToast($"选择框 0x02045898 · LR 0x{ctx.R14:X8}");
            if (s_frameworkShop && menu is not null)
            {
                bool shown = NativeDialogPresentation.TryChoose(ctx, menu.Title, menu.Text, options, out int choice);
                if (Recomp.IsUnwinding) return;
                if (!shown && trace) Log("framework unavailable during interaction; leaving shop");
                // 按原版 ABI 回传选项：0 出售，1 清单，2 没事，-1 取消。
                ctx.R0 = unchecked((uint)(choice < 0 ? menu.CancelResult.GetValueOrDefault(-1) : choice));
                s_frameworkShop = choice is 0 or 1;
                if (trace) Log($"framework result={choice}");
                return;
            }
            if (trace) Log($"open lr=0x{ctx.R14:X8}");
            nativeMenu(ctx);
            if (trace && !Recomp.IsUnwinding)
                Log($"result={unchecked((int)ctx.R0)}");
        };
        s_installed = true;
    }

    private static void Log(string message)
    {
        GameLogger.Info("STAMP-DIALOG", message);
        Console.Error.WriteLine($"[STAMP-DIALOG] {message}");
    }

}
