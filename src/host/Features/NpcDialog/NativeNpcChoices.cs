using MetalMax3.NativeGame.Service;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.NpcDialog;

/// <summary>关联同一原版调用帧内的提问和选择框，保留原版选项返回编号。</summary>
internal static class NativeNpcChoices
{
    private sealed record Prompt(uint Id, uint Caller, uint Stack, uint Panel, string Text, string Speaker, uint DeferredChoice = 0);
    [ThreadStatic] private static Prompt? s_prompt;
    private static bool s_installed;
    private static bool s_trackingInstalled;
    // FUN_0203C2F8 返回 1=肯定，2=否定或取消。
    private static readonly GameDialogs.Option[] YesNo = [new(1, "是"), new(2, "不是")];

    internal static void Install(string? romHash, bool debug)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;
        InstallMessageChoice(ref F.Patches.FUN_02045898, 0x02045898, allowCancel: true, debug);
        InstallMessageChoice(ref F.Patches.FUN_020458DC, 0x020458DC, allowCancel: false, debug);

        var nativeYesNo = F.Patches.FUN_0203C2F8;
        F.Patches.FUN_0203C2F8 = ctx =>
        {
            bool associated = AssociatedPrompt(ctx) is not null || GameDialogs.RetainedBodyText is not null;
            try
            {
                if (TryChoose(ctx, null, YesNo, out int choice, debug))
                {
                    if (!Recomp.IsUnwinding) ctx.R0 = choice == 1 ? 1u : 2u;
                    return;
                }
                if (debug && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                    GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0203C2F8 LR=0x{ctx.R14:X8} 原因={ChoiceFallback(associated, true)}");
                if (!RestoreDeferredPrompt(ctx)) nativeYesNo(ctx);
            }
            finally { s_prompt = null; }
        };
    }

    private static void InstallMessageChoice(ref RecompFunc patch, uint entry, bool allowCancel, bool debug)
    {
        var native = patch;
        patch = ctx =>
        {
            if (Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                native(ctx);
                return;
            }
            var entries = NativeChoiceCatalog.Read(ctx);
            bool associated = AssociatedPrompt(ctx) is not null || GameDialogs.RetainedBodyText is not null;
            if (associated)
            {
                for (int index = 0; index < entries.Length; index++)
                {
                    if (entries[index].Text is not null) continue;
                    string? text = NativePromptText.ResolveSinglePage(ctx, entries[index].MessageId);
                    if (Recomp.IsUnwinding) return;
                    if (string.IsNullOrWhiteSpace(text)) break;
                    entries[index] = entries[index] with { Text = text };
                }
            }
            bool readable = entries.Length > 0 && entries.All(entry => !string.IsNullOrWhiteSpace(entry.Text));
            if (readable &&
                TryChoose(ctx, null, entries.Select(entry => new GameDialogs.Option(entry.NativeResult, entry.Text!)).ToArray(),
                    out int choice, debug, allowCancel))
            {
                if (!Recomp.IsUnwinding) ctx.R0 = unchecked((uint)choice);
                return;
            }
            if (debug && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                GameLogger.Info("NPC-DIALOG", $"原版回退 入口={entry:X8} LR=0x{ctx.R14:X8} 选项数={entries.Length} 允许取消={allowCancel} 原因={ChoiceFallback(associated, readable)}");
            if (!RestoreDeferredPrompt(ctx)) native(ctx);
        };
    }

    private static string ChoiceFallback(bool associated, bool readable) =>
        !associated ? "提问未关联" : !readable ? "选项文本无法解析" : $"窗口创建或会话失败 {GameDialogs.Diagnose()}";

    // 在专用模块外层观察原版提问，并在每个菜单调用结束后清理关联状态。
    internal static void InstallTracking(bool debug)
    {
        if (!s_installed || s_trackingInstalled) return;
        s_trackingInstalled = true;
        NativePromptText.Install();
        var directChoice = F.Patches.FUN_0205CA40;
        F.Patches.FUN_0205CA40 = ctx =>
        {
            uint lr = ctx.R14;
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && lr != 0x0205D4CB &&
                GameDialogs.RetainedBodyText is { } body)
            {
                uint table = ctx.R0, cancel = ctx.R1, cursor = ctx.R2;
                var options = NativeScriptDialogue.ReadOptions(table);
                if (options is { Length: > 0 } && cursor < options.Length &&
                    NativeDialogPresentation.TryChoose(ctx, NativeSpeaker.Read(), body, options, out int result,
                        initialOption: (int)cursor, allowCancel: cancel != 0, preserveNativeBody: true))
                {
                    if (!Recomp.IsUnwinding) ctx.R0 = unchecked((uint)result);
                    return;
                }
                if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CA40 LR=0x{lr:X8} 表=0x{table:X8} 取消={cancel} 光标={cursor} 原因=选项无法解析或窗口失败");
                if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                    NativeDialogPresentation.RetainBody(ctx, NativeSpeaker.Read(), body, openNativeFrame: false);
            }
            if (!Recomp.IsUnwinding) directChoice(ctx);
        };
        var vehicleList = F.Patches.FUN_02040428;
        F.Patches.FUN_02040428 = ctx =>
        {
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                s_prompt is { DeferredChoice: 0x020482E5 } pending &&
                ctx.R14 == pending.DeferredChoice && ctx.R13 == pending.Stack)
            {
                s_prompt = null;
                var session = GameDialogs.Open(pending.Speaker, pending.Text, [], passive: true);
                bool presented = false;
                try
                {
                    if (session is not null)
                    {
                        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
                        while (!(presented = GameDialogs.IsPresented(session)) &&
                               !GameDialogs.TryTakeResult(session, out _))
                        {
                            ctx.R14 = saved.Item6;
                            F.FUN_020249A8(ctx);
                            if (Recomp.IsUnwinding) return;
                        }
                        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
                    }
                    if (debug) GameLogger.Info("NPC-DIALOG", $"战车列表提示 ID=0x{pending.Id:X8} 自绘={presented}");
                    if (!presented && DrawNativePrompt(ctx, pending)) return;
                    vehicleList(ctx);
                    if (debug && !Recomp.IsUnwinding)
                        GameLogger.Info("NPC-DIALOG", $"战车列表返回 result={unchecked((int)ctx.R0)}");
                }
                finally
                {
                    if (session is not null) GameDialogs.Close(session);
                }
                return;
            }
            vehicleList(ctx);
        };
        var prompt = F.Patches.FUN_0203C160;
        F.Patches.FUN_0203C160 = ctx =>
        {
            s_prompt = null;
            uint id = ctx.R0, caller = ctx.R14, stack = ctx.R13;
            bool valid = !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            string? text = valid ? NpcDialogueCatalog.Find(id) : null;
            if (valid && caller == 0x0204A3CD)
            {
                string? expanded = NativePromptText.ResolveSinglePage(ctx);
                if (Recomp.IsUnwinding) return;
                if (!string.IsNullOrWhiteSpace(expanded ?? text))
                {
                    s_prompt = new Prompt(id, caller, stack, 0, (expanded ?? text)!, NativeSpeaker.Read(), 0x0204A3E1);
                    return;
                }
            }
            if ((id, caller) == (0xA43465E9u, 0x020482DFu) && text is { } vehiclePrompt)
            {
                s_prompt = new Prompt(id, caller, stack, 0, vehiclePrompt, NativeSpeaker.Read(), 0x020482E5);
                return;
            }
            // These callers immediately open a known choice menu in the same frame.
            if ((id, caller) is (0xD45E9166, 0x020482BF) or (0xC3555413, 0x0203C9F9) && text is { } staticPrompt)
            {
                s_prompt = new Prompt(id, caller, stack, 0, staticPrompt, NativeSpeaker.Read(), DeferredChoice: caller + 4);
                return;
            }
            if (valid && id == 0xC438900A && caller is 0x0203CB1B or 0x0203CB53)
            {
                string? fee = NativePromptText.ResolveSinglePage(ctx);
                if (Recomp.IsUnwinding) return;
                if (!string.IsNullOrWhiteSpace(fee))
                {
                    s_prompt = new Prompt(id, caller, stack, 0, fee, NativeSpeaker.Read(), caller + 4);
                    if (debug) GameLogger.Info("NPC-DIALOG", $"旅店费用预先展开 ID=0x{id:X8} text={fee.ReplaceLineEndings(" | ")}");
                    return;
                }
            }
            bool capture = valid && text is null;
            string? resolved = null;
            if (capture) NativePromptText.Begin();
            try { prompt(ctx); }
            finally { if (capture) resolved = NativePromptText.End(); }
            if (debug && valid && !Recomp.IsUnwinding && !Recomp.HasPendingResume && caller == 0x0204A9AB)
                GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0203C160 ID=0x{id:X8} LR=0x{caller:X8} 原因=猎人办事处多页说明后进入专用名单 入口=0206BF90");
            if (debug && valid && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                GameLogger.Info("NPC-DIALOG", $"原版显示 入口=0203C160 ID=0x{id:X8} LR=0x{caller:X8} 原因={(string.IsNullOrWhiteSpace(text ?? resolved) ? "提问文本无法解析" : "通用提问由原版绘制并等待菜单关联")}");
            if (valid && !Recomp.IsUnwinding && !Recomp.HasPendingResume && (text ?? resolved) is { Length: > 0 } body)
            {
                if (text is null && debug)
                    GameLogger.Info("NPC-DIALOG", $"原版展开提问 ID=0x{id:X8} text={body.ReplaceLineEndings(" | ")}");
                s_prompt = new Prompt(id, caller, stack, Memory.Peek<uint>(0x0219E1EC), body, NativeSpeaker.Read());
                if (debug) GameLogger.Info("NPC-DIALOG", $"提问 ID=0x{id:X8} 名牌=[{s_prompt.Speaker}]");
            }
        };

        var choice = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            try { choice(ctx); }
            finally { s_prompt = null; }
        };
        var requiredChoice = F.Patches.FUN_020458DC;
        F.Patches.FUN_020458DC = ctx =>
        {
            try { requiredChoice(ctx); }
            finally { s_prompt = null; }
        };

        var message = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx => { s_prompt = null; message(ctx); };
        var script = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = ctx => { s_prompt = null; script(ctx); };
    }

    internal static bool TryChoose(RecompContext ctx, string? title, ReadOnlySpan<GameDialogs.Option> options,
        out int choice, bool debug, bool allowCancel = true)
    {
        choice = -1;
        if (AssociatedPrompt(ctx) is not { } prompt)
        {
            if (Recomp.IsUnwinding || Recomp.HasPendingResume || GameDialogs.RetainedBodyText is not { } body) return false;
            if (NativeDialogPresentation.TryChoose(ctx, title ?? NativeSpeaker.Read(), body, options, out choice,
                allowCancel: allowCancel, preserveNativeBody: true)) return true;
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                NativeDialogPresentation.RetainBody(ctx, title ?? NativeSpeaker.Read(), body, openNativeFrame: false);
            return Recomp.IsUnwinding;
        }

        s_prompt = null;
        uint caller = ctx.R14;
        if (debug) GameLogger.Info("NPC-DIALOG", $"提问关联 ID=0x{prompt.Id:X8} LR=0x{prompt.Caller:X8} -> 0x{caller:X8} options={options.Length}");
        if (NativeDialogPresentation.TryChoose(ctx, title ?? prompt.Speaker, prompt.Text, options, out choice,
            keepNativeHiddenOnSuccess: prompt.DeferredChoice != 0, allowCancel: allowCancel))
        {
            if (debug && !Recomp.IsUnwinding) GameLogger.Info("NPC-DIALOG", $"关联选项返回 LR=0x{caller:X8} result={choice}");
            return true;
        }

        // 呈现层可能已经清除原版文字；失败时按原提问重新绘制，随后交回原版菜单。
        if (Recomp.IsUnwinding) return true;
        if (debug) GameLogger.Info("NPC-DIALOG", $"关联窗口失败，恢复原版提问 ID=0x{prompt.Id:X8} LR=0x{caller:X8}");
        return DrawNativePrompt(ctx, prompt);
    }

    private static Prompt? AssociatedPrompt(RecompContext ctx)
    {
        if (Recomp.IsUnwinding || Recomp.HasPendingResume || s_prompt is not { } prompt ||
            ctx.R13 != prompt.Stack || ctx.R14 <= prompt.Caller || ctx.R14 - prompt.Caller > 0x100)
            return null;

        bool matches = prompt.DeferredChoice != 0 ? ctx.R14 == prompt.DeferredChoice :
            prompt.Panel != 0 && Memory.Peek<uint>(0x0219E1EC) == prompt.Panel;
        return matches ? prompt : null;
    }

    private static bool RestoreDeferredPrompt(RecompContext ctx)
    {
        if (s_prompt is not { DeferredChoice: not 0 } prompt || ctx.R14 != prompt.DeferredChoice ||
            ctx.R13 != prompt.Stack || Recomp.IsUnwinding || Recomp.HasPendingResume) return false;
        s_prompt = null;
        return DrawNativePrompt(ctx, prompt);
    }

    private static bool DrawNativePrompt(RecompContext ctx, Prompt prompt)
    {
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = prompt.Id;
        ctx.R14 = prompt.Caller;
        F.Original.FUN_0203C160(ctx);
        if (Recomp.IsUnwinding) return true;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        return false;
    }
}
