using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.NpcDialog;

/// <summary>呈现原版系统消息解释器已格式化的交互页。</summary>
internal static class NativeScriptDialogue
{
    private sealed record Page(uint Buffer, string Text, string Speaker, string? Prefix,
        bool CanReplace, bool CanReveal, bool HasChoices);

    private static bool s_installed;
    [ThreadStatic] private static bool s_observing;
    [ThreadStatic] private static Page? s_page;
    [ThreadStatic] private static bool s_alternateMode;
    [ThreadStatic] private static Page? s_visiblePage;
    [ThreadStatic] private static GameDialogs.Session? s_scriptBody;
    [ThreadStatic] private static bool s_scriptFrameHidden;
    [ThreadStatic] private static bool s_showSpeaker;
    [ThreadStatic] private static Page? s_rewardText;
    [ThreadStatic] private static uint s_rewardStack;
    [ThreadStatic] private static bool s_captureReward;
    [ThreadStatic] private static Page? s_rewardWaitBody;
    [ThreadStatic] private static bool s_keepWaitPage;
    [ThreadStatic] private static bool s_rewardSequence;
    [ThreadStatic] private static int s_scrollLines;
    private const uint ScriptLine = 0x0219C080;
    private const uint ScriptColumn = 0x0219C086;
    private const int ScriptTextCapacity = 0x200;

    internal static void Install(string? romHash, bool debug, bool interactive, bool typewriter, bool alternate)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;
        InstallRewardSequence(ref F.Patches.FUN_02064DC8);
        InstallRewardSequence(ref F.Patches.FUN_020870A0);

        var scroll = F.Patches.FUN_02025414;
        F.Patches.FUN_02025414 = ctx =>
        {
            if (s_observing && s_keepWaitPage && ctx.R14 == 0x0205D393) s_scrollLines++;
            scroll(ctx);
        };

        var setFrame = F.Patches.FUN_0205C15C;
        F.Patches.FUN_0205C15C = ctx =>
        {
            if (s_observing && s_keepWaitPage && ctx.R14 == 0x0205D4F9 && ctx.R0 == 0)
            {
                s_scriptFrameHidden = false;
                if (!s_rewardSequence)
                {
                    if (s_scriptBody is { } session) GameDialogs.Close(session);
                    s_scriptBody = null;
                }
            }
            setFrame(ctx);
        };

        var message = F.Patches.FUN_0205CEA8;
        F.Patches.FUN_0205CEA8 = ctx =>
        {
            uint stack = ctx.R13;
            bool active = !Recomp.IsUnwinding && !Recomp.HasPendingResume && ctx.R0 == 0;
            bool capture = active && ctx.R14 == 0x020870C7 && ctx.R1 == 0x101;
            bool confirm = active && ctx.R14 == 0x020870D7 && ctx.R1 == 0x102 && stack == s_rewardStack;
            var prior = (s_captureReward, s_rewardWaitBody, s_keepWaitPage);
            s_captureReward = capture;
            s_rewardWaitBody = confirm ? s_rewardText : null;
            s_keepWaitPage = active && (capture || confirm || (ctx.R1, ctx.R14) is
                // 战斗开场三种遭遇提示会等待并追加正文。RML 呈现后清原版文字，保留原版光标和等待。
                (0x65 or 0x66 or 0x67, 0x020927F1) or
                // 武器列表拒绝非攻击武器（如 AT 爱国者），等待确认时同样需要清除原版字面。
                (0x45, 0x02080D0B) or
                (0x16C, 0x02064F93) or (0x98, 0x02085D43) or (0xFB, 0x02086EB3));
            if (s_rewardSequence && !s_keepWaitPage) ReleaseRewardWindow(ctx);
            if (Recomp.IsUnwinding) return;
            s_rewardText = null;
            s_rewardStack = capture ? stack : 0;
            try { message(ctx); }
            finally
            {
                if (Recomp.IsUnwinding || Recomp.HasPendingResume) s_rewardText = null;
                (s_captureReward, s_rewardWaitBody, s_keepWaitPage) = prior;
            }
        };

        var interpret = F.Patches.FUN_0205CF14;
        F.Patches.FUN_0205CF14 = ctx =>
        {
            var prior = (s_observing, s_page, s_alternateMode, s_visiblePage, s_scriptBody, s_scriptFrameHidden, s_showSpeaker);
            bool bridge = s_rewardSequence && s_keepWaitPage;
            int previousScroll = s_scrollLines;
            s_scrollLines = 0;
            s_observing = !Recomp.HasPendingResume && !Recomp.IsUnwinding;
            s_alternateMode = s_observing && ctx.R0 != 0;
            s_page = null;
            s_visiblePage = null;
            if (!bridge)
            {
                s_scriptBody = null;
                s_scriptFrameHidden = false;
            }
            try { interpret(ctx); }
            finally
            {
                if (!bridge)
                {
                    RestoreScriptFrame(ctx);
                    if (s_scriptBody is { } session) GameDialogs.Close(session);
                    else if (s_alternateMode || s_visiblePage is not null) GameDialogs.CloseRetainedBody();
                }
                var retained = (s_scriptBody, s_scriptFrameHidden, s_showSpeaker);
                (s_observing, s_page, s_alternateMode, s_visiblePage, s_scriptBody, s_scriptFrameHidden, s_showSpeaker) = prior;
                if (bridge) (s_scriptBody, s_scriptFrameHidden, s_showSpeaker) = retained;
                s_scrollLines = previousScroll;
            }
        };

        var draw = F.Patches.FUN_0205CC20;
        F.Patches.FUN_0205CC20 = ctx =>
        {
            if (!s_observing || ctx.R14 is not (0x0205CFAB or 0x0205CFC1 or 0x0205D0A9 or 0x0205D299) ||
                Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                draw(ctx);
                return;
            }
            if (s_alternateMode ? !alternate : !interactive)
            {
                if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CC20 LR=0x{ctx.R14:X8} 原因=类别关闭");
                draw(ctx);
                return;
            }
            string? text = ReadText(ctx.R1, ScriptTextCapacity);
            if (s_keepWaitPage && s_page is { } page && !string.IsNullOrWhiteSpace(text))
            {
                // 原版继续写入表面，供后续滚动和失败回退使用。
                PresentWaitPage(ctx, page);
                if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && !s_scriptFrameHidden) draw(ctx);
                return;
            }
            if (!string.IsNullOrWhiteSpace(text) &&
                NativeDialogPresentation.RetainBody(ctx, NativeSpeaker.Read(), text, openNativeFrame: false))
            {
                if (!s_alternateMode) s_visiblePage = s_page;
                return;
            }
            GameDialogs.CloseRetainedBody();
            s_visiblePage = null;
            if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CC20 LR=0x{ctx.R14:X8} PTR=0x{ctx.R1:X8} 原因={(string.IsNullOrWhiteSpace(text) ? "文本无法解析" : "窗口创建或会话失败")}");
            draw(ctx);
        };

        // 0205D44E 每消费一个字形就推进栈上的光标。帧边界只同步已消费的部分。
        var frame = F.Patches.FUN_020249A8;
        F.Patches.FUN_020249A8 = ctx =>
        {
            if (s_observing && !s_alternateMode && ctx.R14 == 0x0205D46D &&
                !Recomp.IsUnwinding && !Recomp.HasPendingResume && s_page is { CanReveal: true } page)
            {
                if (!typewriter)
                {
                    s_page = page with { CanReveal = false };
                    if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CF14 LR=0x0205D46D PTR=0x{page.Buffer:X8} 原因=逐字类别关闭");
                    frame(ctx);
                    return;
                }
                uint cursor = Memory.Peek<uint>(ctx.R13 + 0x4C);
                string? revealed = ReadRevealed(page, cursor);
                if (revealed is not null && s_keepWaitPage) revealed = DropScrolledLines(revealed);
                if (s_visiblePage != page && revealed is not null)
                {
                    s_visiblePage = page;
                    if (s_scriptBody is null)
                        s_scriptBody = GameDialogs.Open(page.Speaker, revealed, [], passive: true, retainedBody: !s_rewardSequence);
                }
                if (s_scriptBody is not { } body || revealed is null || !GameDialogs.SetPassiveBody(body, revealed))
                {
                    RestoreScriptFrame(ctx);
                    if (s_scriptBody is { } failed) GameDialogs.Close(failed);
                    s_scriptBody = null;
                    s_visiblePage = null;
                    s_page = page with { CanReveal = false };
                    if (debug)
                        GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CF14 LR=0x0205D46D PTR=0x{page.Buffer:X8} cursor=0x{cursor:X8} 原因={(revealed is null ? "逐字光标或文本无法解析" : "窗口创建或更新失败")}");
                }
                else if (!s_scriptFrameHidden && GameDialogs.IsPresented(body))
                {
                    s_showSpeaker = NativeSpeaker.IsRequested;
                    s_scriptFrameHidden = true;
                    NativeDialogPresentation.SetScriptFrameVisible(ctx, false, false);
                    if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                        NativeDialogPresentation.ClearScriptTextPixels(ctx);
                }
                if (Recomp.IsUnwinding) return;
            }
            if (s_observing && s_scriptFrameHidden && !Recomp.IsUnwinding && !Recomp.HasPendingResume &&
                ctx.R14 is (0x0205D46D or 0x0205D505))
                NativeDialogPresentation.ClearScriptTextPixels(ctx);
            if (!Recomp.IsUnwinding) frame(ctx);
        };

        var format = F.Patches.FUN_020258D4;
        F.Patches.FUN_020258D4 = ctx =>
        {
            uint caller = ctx.R14;
            bool observe = s_observing && caller is (0x0205D1D3 or 0x0205D24B) &&
                !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            uint buffer = observe ? ctx.R1 : 0;
            uint state = observe ? Memory.Peek<uint>(ctx.R13) : 0;
            bool startsClean = observe && (ctx.R14 == 0x0205D1D3 ||
                (Memory.Peek<ushort>(ScriptLine) == 0 && Memory.Peek<ushort>(ScriptColumn) == 0));
            format(ctx);
            if (!observe || Recomp.IsUnwinding || Recomp.HasPendingResume) return;
            if (!s_keepWaitPage) RestoreScriptFrame(ctx);
            if (Recomp.IsUnwinding) return;

            ushort flags = Memory.Peek<ushort>(state + 4);
            bool last = Memory.Peek<uint>(state) == 0;
            string? text = ReadText(buffer, ScriptTextCapacity);
            // The interpreter may append later text to this page. Replace only when it clears
            // this page explicitly or closes the dialogue immediately after the last page.
            // The immediate text path initializes its own text surface (FUN_0205CC20).
            bool canReplace = (startsClean || (flags & 0x48) != 0) &&
                ((flags & 0x10) != 0 || (last && (flags & 0x20) == 0));
            string? previous = startsClean || (flags & 0x48) != 0 || s_visiblePage is null
                ? null : DropScrolledLines(s_visiblePage.Text);
            s_scrollLines = 0;
            bool canReveal = startsClean || (flags & 0x48) != 0 || previous is not null;
            bool keepSession = s_keepWaitPage && s_scriptBody is not null;
            if (!keepSession)
            {
                if (s_visiblePage is not null) GameDialogs.CloseRetainedBody();
                s_scriptBody = null;
            }
            s_visiblePage = null;
            s_page = string.IsNullOrWhiteSpace(text) ? null :
                new Page(buffer, previous is null ? text : previous + "\n" + text,
                    NativeSpeaker.Read(), previous, canReplace, canReveal, (flags & 0x180) != 0);
            if (s_captureReward) s_rewardText = s_page;
            if (text is "" && (flags & 0x4) != 0 && s_rewardWaitBody is { } reward)
                s_page = reward with { CanReplace = true, CanReveal = false, HasChoices = false };
            if (keepSession && text is "" && s_page is null && previous is not null && (flags & 0x4) != 0)
                s_page = new Page(buffer, previous, NativeSpeaker.Read(), null, true, false, false);
            if (keepSession && (text is null || s_page is { CanReveal: false, CanReplace: false }))
            {
                RestoreScriptFrame(ctx);
                if (s_scriptBody is { } failed) GameDialogs.Close(failed);
                s_scriptBody = null;
            }
            if (debug)
                GameLogger.Info("NPC-DIALOG", $"剧情格式化 入口=0205CF14 LR=0x{caller:X8} PTR=0x{buffer:X8} flags=0x{flags:X4} last={last} 状态={(s_page is null ? "文本无法解析或为空" : "正文可读")} 确认页可接管={s_page?.CanReplace == true}");
        };

        var wait = F.Patches.FUN_0205C498;
        F.Patches.FUN_0205C498 = ctx =>
        {
            if (ctx.R14 != 0x0205D491 || Recomp.IsUnwinding || Recomp.HasPendingResume || !s_observing)
            {
                wait(ctx);
                return;
            }
            if (!interactive || s_page is not { HasChoices: false } page || !page.CanReplace && !page.CanReveal)
            {
                if (debug && s_observing && ctx.R14 == 0x0205D491 && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                    GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205C498 LR=0x{ctx.R14:X8} 原因={(!interactive ? "类别关闭" : s_page is null ? "文本无法解析" : "剧情等待组合未覆盖")}");
                RestoreScriptFrame(ctx);
                if (Recomp.IsUnwinding) return;
                GameDialogs.CloseRetainedBody();
                wait(ctx);
                return;
            }

            if (s_keepWaitPage && PresentWaitPage(ctx, page))
            {
                if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                    NativeDialogPresentation.ClearScriptTextPixels(ctx);
                if (!Recomp.IsUnwinding && !Recomp.HasPendingResume) wait(ctx);
                if (debug && !Recomp.IsUnwinding)
                    GameLogger.Info("NPC-DIALOG", "剧情翻页返回 LR=0x0205D491 自绘=True 保留到脚本收尾");
                return;
            }
            if (Recomp.IsUnwinding || Recomp.HasPendingResume) return;
            RestoreScriptFrame(ctx);
            if (Recomp.IsUnwinding) return;
            bool presented = NativeDialogPresentation.RunNativeWait(ctx, page.Speaker, page.Text, wait,
                preserveNativeText: !page.CanReplace || s_rewardWaitBody is not null);
            if (debug && !Recomp.IsUnwinding)
                GameLogger.Info("NPC-DIALOG", $"剧情翻页返回 入口=0205C498 LR=0x0205D491 自绘={presented}{(presented ? "" : " 原因=窗口创建或会话失败")}");
        };

        var choose = F.Patches.FUN_0205CA40;
        F.Patches.FUN_0205CA40 = ctx =>
        {
            if (debug && ctx.R14 == 0x0205D4CB && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                GameLogger.Info("NPC-DIALOG", $"剧情选项入口 cancel={ctx.R1} cursor={ctx.R2}");
            if (ctx.R14 != 0x0205D4CB || Recomp.IsUnwinding || Recomp.HasPendingResume || !s_observing)
            {
                choose(ctx);
                return;
            }

            var page = s_page;
            var options = interactive && page is { CanReplace: true, HasChoices: true } ? ReadOptions(ctx.R0) : null;
            if (!interactive || ctx.R1 > 1 || page is not { CanReplace: true, HasChoices: true } ||
                options is not { Length: > 0 } || ctx.R2 >= options.Length)
            {
                if (debug)
                {
                    string reason = !interactive ? "类别关闭" : page is null ? "正文无法解析" : ctx.R1 > 1 || !page.CanReplace || !page.HasChoices ||
                        (options is { Length: > 0 } && ctx.R2 >= options.Length) ? "剧情选项参数未覆盖" : "选项无法解析";
                    GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CA40 LR=0x{ctx.R14:X8} PTR=0x{ctx.R0:X8} 原因={reason}");
                }
                RestoreScriptFrame(ctx);
                if (Recomp.IsUnwinding) return;
                GameDialogs.CloseRetainedBody();
                choose(ctx);
                return;
            }

            uint returnAddress = ctx.R14;
            RestoreScriptFrame(ctx);
            if (Recomp.IsUnwinding) return;
            bool handled = NativeDialogPresentation.TryChoose(ctx, page.Speaker, page.Text, options, out int result,
                redrawAfterAbort: state => RedrawNativePage(state, page, returnAddress), initialOption: (int)ctx.R2,
                allowCancel: ctx.R1 != 0);
            if (!handled)
            {
                if (debug) GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0205CA40 LR=0x{returnAddress:X8} 原因=窗口创建或会话失败");
                choose(ctx);
            }
            else if (!Recomp.IsUnwinding)
            {
                ctx.R0 = unchecked((uint)result);
                if (debug) GameLogger.Info("NPC-DIALOG", $"剧情选择返回 result={result}");
            }
        };
    }

    private static void InstallRewardSequence(ref RecompFunc patch)
    {
        var native = patch;
        patch = ctx =>
        {
            if (s_rewardSequence || Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                native(ctx);
                return;
            }
            s_rewardSequence = true;
            try { native(ctx); }
            finally
            {
                s_rewardSequence = false;
                ReleaseRewardWindow(ctx);
                s_rewardText = null;
                s_rewardStack = 0;
            }
        };
    }

    private static void ReleaseRewardWindow(RecompContext ctx)
    {
        RestoreScriptFrame(ctx);
        if (s_scriptBody is { } session) GameDialogs.Close(session);
        s_scriptBody = null;
    }

    private static string DropScrolledLines(string text)
    {
        int start = 0;
        for (int line = 0; line < s_scrollLines; line++)
        {
            int next = text.IndexOf((char)10, start);
            if (next < 0) return "";
            start = next + 1;
        }
        return text[start..];
    }

    private static bool PresentWaitPage(RecompContext ctx, Page page)
    {
        var session = s_scriptBody;
        string body = DropScrolledLines(page.Text);
        if (session is null || !GameDialogs.SetPassiveBody(session, body))
        {
            if (session is not null) GameDialogs.Close(session);
            s_scriptBody = session = GameDialogs.Open(page.Speaker, body, [], passive: true, retainedBody: !s_rewardSequence);
        }
        if (session is null) return false;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        while (!GameDialogs.IsPresented(session))
        {
            if (GameDialogs.TryTakeResult(session, out _)) return false;
            ctx.R14 = saved.R14;
            F.FUN_020249A8(ctx);
            if (Recomp.IsUnwinding || Recomp.HasPendingResume) return false;
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        }
        s_visiblePage = page;
        if (!s_scriptFrameHidden)
        {
            s_showSpeaker = NativeSpeaker.IsRequested;
            s_scriptFrameHidden = true;
            NativeDialogPresentation.SetScriptFrameVisible(ctx, false, false);
        }
        return true;
    }

    private static void RestoreScriptFrame(RecompContext ctx)
    {
        if (!s_scriptFrameHidden) return;
        s_scriptFrameHidden = false;
        if (Recomp.IsUnwinding || Recomp.HasPendingResume) return;
        NativeDialogPresentation.SetScriptFrameVisible(ctx, true, s_showSpeaker);
    }

    private static string? ReadRevealed(Page page, uint cursor)
    {
        if (cursor < page.Buffer || cursor > 0x02400000 || ((cursor - page.Buffer) & 1) != 0) return null;
        uint length = (cursor - page.Buffer) / 2;
        if (length >= ScriptTextCapacity) return null;
        Span<ushort> glyphs = stackalloc ushort[(int)length + 1];
        for (uint index = 0; index < length; index++) glyphs[(int)index] = Memory.Peek<ushort>(page.Buffer + index * 2);
        glyphs[^1] = 0;
        string? text = NativeGlyphMap.DecodeResolved(glyphs);
        return text is null || page.Prefix is null ? text : page.Prefix + "\n" + text;
    }

    internal static GameDialogs.Option[]? ReadOptions(uint table)
    {
        if (table is < 0x02000000 or > 0x02FFFFCC || (table & 3) != 0) return null;
        var options = new List<GameDialogs.Option>();
        for (int index = 0; index <= 12; index++)
        {
            uint pointer = Memory.Peek<uint>(table + (uint)index * 4);
            if (pointer == 0) return options.ToArray();
            if (index == 12 || ReadText(pointer, 0x3D) is not { Length: > 0 } label) return null;
            options.Add(new GameDialogs.Option(index, label));
        }
        return null;
    }

    internal static string? ReadText(uint address, int capacity)
    {
        if (address is < 0x02000000 or >= 0x03000000 || (address & 1) != 0) return null;
        Span<ushort> glyphs = stackalloc ushort[capacity];
        for (int index = 0; index < capacity && address < 0x03000000; index++, address += 2)
        {
            glyphs[index] = Memory.Peek<ushort>(address);
            if (glyphs[index] == 0) return NativeGlyphMap.DecodeResolved(glyphs[..(index + 1)]);
        }
        return null;
    }

    private static void RedrawNativePage(RecompContext ctx, Page page, uint returnAddress)
    {
        uint text = Memory.Peek<uint>(0x02121D18);
        if (text is < 0x02000000 or > 0x023FFFD4) return;
        ctx.R0 = text;
        ctx.R1 = page.Buffer;
        ctx.R14 = returnAddress;
        F.FUN_0205CC20(ctx);
    }
}
