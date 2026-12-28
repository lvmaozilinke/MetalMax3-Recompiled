using MetalMax3.NativeGame.Service;
using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.Ui;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.NpcDialog;

/// <summary>呈现普通 NPC 静态对白及可完整展开的原版动态对白。</summary>
internal static class NativeNpcDialogue
{
    private static bool s_installed;
    [ThreadStatic] private static string? s_nativeBody;
    [ThreadStatic] private static bool s_captureNativeBody;
    private static readonly GameDialogs.Option[] Continue = [new(0, "继续")];

    internal static void Install(string? romHash, bool debug, bool glyphDebug, bool ordinary, bool scriptBody,
        bool confirmAndClose, bool noFinalWait, bool timedBody, bool appendedBody)
    {
        if (s_installed || romHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;
        s_installed = true;
        InstallScriptBody(debug, glyphDebug, scriptBody, confirmAndClose, noFinalWait, timedBody, appendedBody);
        if (!ordinary && !debug) return;
        if (ordinary) _ = NpcDialogueCatalog.Count;

        var native = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            uint id = ctx.R0;
            uint caller = ctx.R14;
            if (!ordinary)
            {
                if (!Recomp.IsUnwinding && !Recomp.HasPendingResume)
                    GameLogger.Info("NPC-DIALOG", $"原版回退 入口=0203C0D8 ID=0x{id:X8} LR=0x{caller:X8} 原因=类别关闭");
                native(ctx);
                return;
            }
            bool canPresent = !Recomp.IsUnwinding && !Recomp.HasPendingResume;
            // 印章店开场与专用菜单共享会话状态，由其适配器接管整个交互。
            IEnumerable<(string Text, string? Debug)>? pages = null;
            List<string>? pageCodes = glyphDebug ? [] : null;
            if (canPresent && caller != 0x0204B1D3)
            {
                string[]? expanded = NativePromptText.ResolvePages(ctx, pageCodes: pageCodes);
                if (Recomp.IsUnwinding) return;
                if (expanded is not null && !expanded.Any(HasInlineWait))
                {
                    pages = PaginatePages(expanded, pageCodes, $"对白 ID 0x{id:X8} · LR 0x{caller:X8}");
                    if (debug)
                        GameLogger.Info("NPC-DIALOG", $"原版展开对白 ID=0x{id:X8} LR=0x{caller:X8} 原版页数={expanded.Length}");
                }
                else if (expanded is null && NpcDialogueCatalog.Find(id) is { } text && !HasInlineWait(text))
                    pages = PaginatePages([text], null, "");
            }
            if (pages is not null)
            {
                string speaker = NativeSpeaker.Read();
                if (debug) GameLogger.Info("NPC-DIALOG", $"普通对白 ID=0x{ctx.R0:X8} LR=0x{ctx.R14:X8} 名牌=[{speaker}]");
                if (TryShowPages(ctx, speaker, pages)) return;
            }
            if (debug && canPresent && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
            {
                string reason = caller == 0x0204B1D3 ? "交由印章店专用路径" :
                    pages is null ? "文本无法解析" : $"窗口创建或会话失败 {GameDialogs.Diagnose()}";
                GameLogger.Info("NPC-DIALOG", $"普通对白回退 ID=0x{id:X8} LR=0x{caller:X8} 原因={reason}");
            }
            native(ctx);
        };
    }

    private static void InstallScriptBody(bool debug, bool glyphDebug, bool scriptBody,
        bool confirmAndClose, bool noFinalWait, bool timedBody, bool appendedBody)
    {
        NativeDialogPresentation.InstallRetainedBodyCleanup(debug, () => s_nativeBody = null);
        if (appendedBody)
        {
            var format = F.Patches.FUN_020258D4;
            F.Patches.FUN_020258D4 = ctx =>
            {
                bool capture = s_captureNativeBody && ctx.R14 == 0x0206FD07;
                uint buffer = ctx.R1;
                format(ctx);
                if (!capture || Recomp.IsUnwinding || Recomp.HasPendingResume) return;
                s_nativeBody = NativeScriptDialogue.ReadText(buffer, 0x400);
            };
        }
        var native = F.Patches.FUN_0206FC38;
        F.Patches.FUN_0206FC38 = ctx =>
        {
            // These script handlers pass a resolved message directly to the renderer.
            // Leave the two outer ordinary/prompt wrappers in charge of their fallback.
            if (ctx.R14 is 0x0203C10D or 0x0203C193 || Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                native(ctx);
                return;
            }

            uint panel = Memory.Peek<uint>(ctx.R13);
            uint continuation = Memory.Peek<uint>(ctx.R13 + 4);
            uint wait = Memory.Peek<uint>(ctx.R13 + 8);
            int duration = Memory.Peek<int>(ctx.R13 + 12);
            // R3 also triggers caller-visible cleanup when R2 is zero. Keep that
            // contract for both script handlers and match the final-page wait.
            bool append = continuation == 1;
            string? previous = append ? GameDialogs.RetainedBodyText ?? s_nativeBody : null;
            s_nativeBody = null;
            bool close = ctx.R2 != 0;
            bool retain = !close && ctx.R3 == 0;
            var (mode, enabled) = append ? ("追加正文", appendedBody) :
                duration != 0 ? ("定时正文", timedBody) : wait == 0 ? ("末页不等待", noFinalWait) :
                close ? ("确认后关闭", confirmAndClose) : (retain ? "确认后保留" : "确认后清字", scriptBody);
            string? reason = panel > 1 || continuation > 1 ? "显示参数未覆盖" :
                !enabled ? "类别关闭" : append && previous is null ? "追加前文不可用" : null;
            uint message = ctx.R0;
            uint caller = ctx.R14;
            string parameters = debug ? $"入口=0206FC38 PTR=0x{message:X8} LR=0x{caller:X8} 类别={mode} R1={ctx.R1} R2={ctx.R2} R3={ctx.R3} 布局={panel} 追加={continuation} 等待={wait} 时长={duration}" : "";
            if (reason is null)
            {
                List<string>? pageCodes = glyphDebug ? [] : null;
                string[]? pages = NativePromptText.ResolvePages(ctx, nativeMessage: message,
                    traceGlyphs: debug, pageCodes: pageCodes);
                if (Recomp.IsUnwinding) return;
                reason = "文本无法解析";
                if (pages is not null && pages.Any(HasInlineWait)) reason = "正文含原版逐字等待控制码";
                else if (pages is not null)
                {
                    string? speaker = ctx.R1 != 0 ? NativeSpeaker.ReadMessageName(message, ctx.R1) : NativeSpeaker.Read();
                    if (previous is not null) pages[0] = previous + "\n" + pages[0];
                    if (speaker is not null && TryShowPages(ctx, speaker, PaginatePages(pages, pageCodes,
                        $"{mode} PTR 0x{message:X8} · LR 0x{ctx.R14:X8}", split: duration == 0),
                        retain, close, wait != 0, duration, panel))
                    {
                        if (debug && !Recomp.IsUnwinding)
                            GameLogger.Info("NPC-DIALOG", $"自绘完成 {parameters} 原版页数={pages.Length} 名牌=[{speaker}]");
                        return;
                    }
                    reason = speaker is null ? "名牌无法解析" : $"窗口创建或会话失败 {GameDialogs.Diagnose()}";
                }
            }
            if (debug && !Recomp.IsUnwinding && !Recomp.HasPendingResume)
                GameLogger.Info("NPC-DIALOG", $"原版回退 {parameters} 原因={reason}");
            bool priorCapture = s_captureNativeBody;
            s_captureNativeBody = appendedBody && retain;
            try { native(ctx); }
            finally
            {
                s_captureNativeBody = priorCapture;
                if (Recomp.IsUnwinding || Recomp.HasPendingResume) s_nativeBody = null;
                else if (append && previous is not null && s_nativeBody is not null)
                    s_nativeBody = previous + "\n" + s_nativeBody;
            }
        };
    }

    private static bool HasInlineWait(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, "(?<!@)@w[0-9]+");

    private static IEnumerable<(string Text, string? Debug)> PaginatePages(string[] pages, List<string>? pageCodes,
        string source, bool split = true)
    {
        for (int i = 0; i < pages.Length; i++)
        {
            string? glyphInfo = null;
            if (pageCodes is not null)
            {
                glyphInfo = $"{source} · 原版第 {i + 1} 页 · {pages[i].Replace('\n', ' ')} · 字形码 {pageCodes[i]}";
                GameLogger.Info("NPC-DIALOG", glyphInfo);
            }
            foreach (string page in split ? Paginate(pages[i]) : [pages[i]])
            {
                yield return (page, glyphInfo);
            }
        }
    }

    private static bool TryShowPages(RecompContext ctx, string speaker, IEnumerable<(string Text, string? Debug)> pages,
        bool retainFinalPage = false, bool nativeClose = false, bool waitForFinal = true, int duration = 0,
        uint panelStyle = 0)
    {
        using var iterator = pages.GetEnumerator();
        if (!iterator.MoveNext()) return false;
        while (true)
        {
            var (page, glyphInfo) = iterator.Current;
            bool hasNext = iterator.MoveNext();
            if (glyphInfo is not null) GameDialogs.ShowDebugToast(glyphInfo);
            if (!hasNext && retainFinalPage && !waitForFinal && duration == 0)
                return NativeDialogPresentation.RetainBody(ctx, speaker, page, panelStyle: panelStyle);
            if (!hasNext && !waitForFinal && duration == 0)
            {
                return NativeDialogPresentation.RetainBody(ctx, speaker, page, closeImmediately: true,
                    clearTextOnly: !nativeClose, panelStyle: panelStyle);
            }
            if (!NativeDialogPresentation.TryChoose(ctx, speaker, page, Continue, out _,
                keepNativeHiddenOnSuccess: !nativeClose || !hasNext, originalClose: nativeClose && !hasNext,
                allowCancel: !nativeClose && !retainFinalPage, autoAdvanceFrames: duration)) return false;
            if (!hasNext && retainFinalPage && !Recomp.IsUnwinding)
                return NativeDialogPresentation.RetainBody(ctx, speaker, page, panelStyle: panelStyle);
            if (Recomp.IsUnwinding || !hasNext) return true;
        }
    }

    // Default dialog body fits three lines with room for the continuation marker.
    private static IEnumerable<string> Paginate(string text)
    {
        const int glyphsPerLine = 18;
        const int linesPerPage = 3;
        var lines = new List<string>(linesPerPage);
        foreach (string paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var elements = System.Globalization.StringInfo.ParseCombiningCharacters(paragraph);
            for (int start = 0; start < Math.Max(1, elements.Length); start += glyphsPerLine)
            {
                int end = start + glyphsPerLine;
                int startOffset = elements.Length == 0 ? 0 : elements[start];
                int endOffset = end < elements.Length ? elements[end] : paragraph.Length;
                lines.Add(paragraph[startOffset..endOffset]);
                if (lines.Count != linesPerPage) continue;
                yield return string.Join('\n', lines);
                lines.Clear();
            }
        }
        if (lines.Count != 0) yield return string.Join('\n', lines);
    }
}
