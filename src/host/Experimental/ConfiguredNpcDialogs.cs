using System.Globalization;
using System.Text.Json;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Experimental;

/// <summary>按原版对白 ID 查找配置。每个匹配项携带自己的 NPC 标识，可共享正文。</summary>
internal static class ConfiguredNpcDialogs
{
    internal sealed record Dialogue(string Npc, string Title, string Text, bool EndsConversation = false);

    private static readonly Dictionary<(uint Message, uint? Caller), Dialogue?> Dialogues = new();
    private sealed record Menu(Dialogue Content, GameDialogs.Option[] Options, int CancelResult);
    private static readonly Dictionary<uint, Menu?> Menus = new();
    private static bool s_installed;

    internal static void Install(string? romHash, bool debug)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;
        foreach (string path in DialogCatalog.NpcFiles())
        {
            try
            {
                var config = DialogCatalog.Load<DialogCatalog.Document>(path);
                if (config is not { Version: 1, Dialogues: not null })
                {
                    GameLogger.Info("DIALOG-CONFIG", $"无效配置：{path}");
                    continue;
                }
                foreach (var entry in config.Dialogues)
                {
                    if (entry?.Matches is null || string.IsNullOrWhiteSpace(entry.Title) || string.IsNullOrWhiteSpace(entry.DisplayText)) continue;
                    foreach (var match in entry.Matches)
                    {
                        if (entry.Options is not null)
                        {
                            AddMenu(entry, match, path);
                            continue;
                        }
                        uint caller = 0;
                        if (match is null || string.IsNullOrWhiteSpace(match.Npc) || !TryHex(match.MessageId, out uint message) ||
                            (match.Caller is not null && !TryHex(match.Caller, out caller)))
                        {
                            GameLogger.Info("DIALOG-CONFIG", $"跳过无效的对白匹配项：{path}");
                            continue;
                        }
                        // 印章店开场仍由专用适配器负责交接，避免同一段被接管两次。
                        if (message == 0xB6F5713E && caller == 0x0204B1D3) continue;
                        var key = (message, match.Caller is null ? (uint?)null : caller);
                        // 冲突时禁用这个键，避免目录顺序决定显示哪位 NPC 的文字。
                        if (!Dialogues.TryAdd(key, new Dialogue(match.Npc, entry.Title, entry.DisplayText, entry.EndsConversation)))
                        {
                            Dialogues[key] = null;
                            GameLogger.Info("DIALOG-CONFIG", $"重复匹配 ID=0x{message:X8} LR={match.Caller ?? "*"}：{path}");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                GameLogger.Info("DIALOG-CONFIG", $"{path}: {ex.Message}");
            }
        }

        if (debug)
        {
            foreach (var (key, dialogue) in Dialogues)
                if (dialogue is not null)
                    GameLogger.Info("DIALOG-CONFIG", $"已登记对白 NPC={dialogue.Npc} ID=0x{key.Message:X8} LR={key.Caller?.ToString("X8") ?? "*"}");
            foreach (var (caller, menu) in Menus)
                if (menu is not null)
                    GameLogger.Info("DIALOG-CONFIG", $"已登记选择框 NPC={menu.Content.Npc} LR=0x{caller:X8}");
        }

        var native = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && Find(ctx.R0, ctx.R14) is { } dialogue)
            {
                if (debug) GameLogger.Info("DIALOG-CONFIG", $"命中对白 NPC={dialogue.Npc} ID=0x{ctx.R0:X8} LR=0x{ctx.R14:X8}");
                if (NativeDialogPresentation.TryChoose(ctx, dialogue.Title, dialogue.Text, [new(0, "继续")], out _, keepNativeHiddenOnSuccess: dialogue.EndsConversation)) return;
                if (debug) GameLogger.Info("DIALOG-CONFIG", $"框架窗口未打开，恢复原版对白 NPC={dialogue.Npc}");
            }
            native(ctx);
        };
        // 战车用品店先画原版提问，再调用选择框。配置接管时跳过前置提问，失败时补画。
        var nativePrompt = F.Patches.FUN_0203C160;
        uint deferredPrompt = 0;
        F.Patches.FUN_0203C160 = ctx =>
        {
            if (ctx.R14 == 0x0204E26D && Menus.GetValueOrDefault(0x0204E281u) is not null &&
                !Recomp.IsUnwinding && !Recomp.HasPendingResume)
            {
                deferredPrompt = ctx.R0;
                return;
            }
            nativePrompt(ctx);
        };
        var nativeMenu = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            uint caller = ctx.R14;
            uint prompt = caller == 0x0204E281 ? deferredPrompt : 0;
            if (caller == 0x0204E281) deferredPrompt = 0;
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                Menus.GetValueOrDefault(caller) is { } menu)
            {
                if (debug) GameLogger.Info("DIALOG-CONFIG", $"命中选择框 NPC={menu.Content.Npc} LR=0x{caller:X8}");
                if (!NativeDialogPresentation.TryChoose(ctx, menu.Content.Title, menu.Content.Text, menu.Options, out int choice))
                {
                    if (debug) GameLogger.Info("DIALOG-CONFIG", $"框架窗口未打开，恢复原版选择框 NPC={menu.Content.Npc}");
                    if (prompt != 0)
                    {
                        var arguments = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
                        ctx.R0 = prompt;
                        ctx.R14 = 0x0204E26D;
                        nativePrompt(ctx);
                        if (Recomp.IsUnwinding) return;
                        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = arguments;
                    }
                    nativeMenu(ctx);
                    return;
                }
                if (!Recomp.IsUnwinding)
                {
                    ctx.R0 = unchecked((uint)(choice == -1 ? menu.CancelResult : choice));
                    GameLogger.Info("DIALOG-CONFIG", $"NPC={menu.Content.Npc} LR=0x{caller:X8} result={unchecked((int)ctx.R0)}");
                }
                return;
            }
            nativeMenu(ctx);
        };
    }

    private static void AddMenu(DialogCatalog.Entry entry, DialogCatalog.Match? match, string path)
    {
        if (match is null || string.IsNullOrWhiteSpace(match.Npc) ||
            !TryHex(match.Function, out uint function) || function != 0x02045898 ||
            !TryHex(match.Caller, out uint caller) || entry.CancelResult is not int cancel ||
            entry.Options is not { Length: >= 1 and <= 8 } options ||
            options.Any(option => option is null || option.NativeResult < 0 || string.IsNullOrWhiteSpace(option.Label)) ||
            options.Select(option => option.NativeResult).Distinct().Count() != options.Length)
        {
            GameLogger.Info("DIALOG-CONFIG", $"跳过无效的选择框匹配项：{path}");
            return;
        }
        // 印章店菜单由专用适配器维持开场与子菜单返回状态。
        if (caller == 0x0204B2BF) return;
        var menu = new Menu(new Dialogue(match.Npc, entry.Title, entry.DisplayText),
            options.Select(option => new GameDialogs.Option(option.NativeResult, option.Label)).ToArray(), cancel);
        if (!Menus.TryAdd(caller, menu))
        {
            Menus[caller] = null;
            GameLogger.Info("DIALOG-CONFIG", $"重复选择框 LR=0x{caller:X8}：{path}");
        }
    }

    internal static Dialogue? Find(uint message, uint caller) =>
        Dialogues.TryGetValue((message, caller), out var exact) ? exact : Dialogues.GetValueOrDefault((message, null));

    internal static bool TryHex(string? value, out uint result) =>
        uint.TryParse(value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true ? value[2..] : value,
            NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out result);
}
