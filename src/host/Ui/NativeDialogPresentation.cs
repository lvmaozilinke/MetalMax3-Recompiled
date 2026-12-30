using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Ui;

/// <summary>
/// 通用对话/overlay 呈现层（与原版 ARM9 对话入口配合）：
/// <see cref="TryChoose"/> = RmlUi 中文对话框（NPC 对白/结算汇总等）；
/// <see cref="RunOverlay"/> = 自定义位图页面（功能实现 <see cref="IOverlayController"/>）。
/// </summary>
internal static class NativeDialogPresentation
{
    // FUN_0205BFBC locates the dialogue frame at this slot. The money panel uses another slot.
    private const uint PanelTable = 0x0219E1EC;
    private const uint DialoguePanelOffset = 0x30;
    private const uint DialogueTextObject = 0x02121D18; // 0x02121CF4 + 0x24, from FUN_0203C160
    private static RecompFunc? s_setNativeFrame;

    internal static bool TryChoose(RecompContext ctx, string title, string body, ReadOnlySpan<GameDialogs.Option> options,
        out int choice, bool keepNativeHiddenOnSuccess = false, bool bottomScreen = false, TimeSpan? autoAdvance = null,
        Action<RecompContext>? redrawAfterAbort = null, int initialOption = 0, bool allowCancel = true,
        bool originalClose = false, int autoAdvanceFrames = 0, bool preserveNativeBody = false,
        Func<bool>? nativeDismissed = null)
    {
        choice = -1;
        bool interruptible = autoAdvanceFrames < 0;
        long frameLimit = Math.Abs((long)autoAdvanceFrames);
        var session = GameDialogs.Open(title, body, interruptible ? [] : options, bottomScreen,
            timed: autoAdvance.HasValue || autoAdvanceFrames > 0, passive: interruptible,
            initialOption: initialOption, allowCancel: allowCancel);

        if (session is null) return false;
        // 等待期间会调用 ARM9 原生函数。先保存调用方寄存器，正常返回时恢复。
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        uint returnAddress = ctx.R14;
        uint panel = Memory.Peek<uint>(PanelTable);
        bool speakerWasRequested = NativeSpeaker.IsRequested;
        bool hidden = false;
        bool completed = false;
        bool keepHidden = keepNativeHiddenOnSuccess;
        long presentedAt = -1;
        int presentedFrames = 0;
        try
        {
            GameDialogs.Result result;
            while (!GameDialogs.TryTakeResult(session, out result))
            {
                if (nativeDismissed?.Invoke() == true) return true;
                // SDL 已创建框架窗口后再隐藏原版，以便创建失败时保留原版画面。
                if (!preserveNativeBody && !hidden && panel is >= 0x02000000 and <= 0x023FFF40 && GameDialogs.IsPresented(session))
                {
                    hidden = true;
                    SetFrameVisibility(ctx, panel, false, returnAddress);
                    if (Recomp.IsUnwinding) return true;
                    // 原版文字表面独立于底板，窗口显示时一并清理。
                    uint text = Memory.Peek<uint>(DialogueTextObject);
                    if (text is >= 0x02000000 and <= 0x023FFFD4)
                    {
                        ctx.R0 = text;
                        ctx.R14 = returnAddress;
                        F.FUN_0203C118(ctx);
                        if (Recomp.IsUnwinding) return true;
                    }
                }
                if (autoAdvance is { } duration && GameDialogs.IsPresented(session))
                {
                    if (presentedAt < 0) presentedAt = Environment.TickCount64;
                    if (Environment.TickCount64 - presentedAt >= duration.TotalMilliseconds)
                    {
                        completed = true;
                        return true;
                    }
                }
                // FUN_0206FC38 checks the native input latch for negative durations.
                if (frameLimit > 0 && GameDialogs.IsPresented(session) &&
                    (++presentedFrames > frameLimit || (interruptible && Memory.Peek<ushort>(0x0212919A) != 0)))
                {
                    completed = true;
                    return true;
                }
                // 原版选项循环同样调用这一帧入口，SDL 线程继续更新与提交画面。
                ctx.R14 = returnAddress;
                F.FUN_020249A8(ctx);
                if (Recomp.IsUnwinding) return true;
            }
            if (nativeDismissed?.Invoke() == true) return true;
            if (result.Code == DialogCode.Aborted) return false;
            // 键盘与鼠标共用一次性结果，统一在模拟线程播放原版确认/取消 SE。
            int se = result.Code == DialogCode.Selected ? NativeSe.Click : NativeSe.Cancel;
            if (!NativeSe.Play(ctx, returnAddress, se)) return true;
            completed = true;
            if (result.Code == DialogCode.Selected) choice = result.OptionId;
            return true;
        }
        finally
        {
            // 卸栈时由重编译运行时接管寄存器与续点，不能再调用原生显隐函数。
            if (completed && originalClose && !Recomp.IsUnwinding)
            {
                ctx.R0 = ctx.R1 = ctx.R2 = 0;
                ctx.R14 = returnAddress;
                F.FUN_0205C15C(ctx);
            }
            else if (hidden && !Recomp.IsUnwinding)
            {
                if (completed && keepHidden)
                {
                    // 通过原版关闭流程重置文字对象、底板和逻辑状态，供下一次绘制重新初始化。
                    ctx.R0 = 0;
                    ctx.R1 = 1;
                    ctx.R2 = 0;
                    ctx.R14 = returnAddress;
                    F.FUN_0205C15C(ctx);
                }
                else
                {
                    SetFrameVisibility(ctx, panel, true, returnAddress, speakerWasRequested);
                    if (!completed && !Recomp.IsUnwinding) redrawAfterAbort?.Invoke(ctx);
                }
            }
            if (!Recomp.IsUnwinding)
                (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
            GameDialogs.Close(session);
        }
    }

    internal static void InstallRetainedBodyCleanup(bool debug, Action clearNativeBody)
    {
        var setFrame = F.Patches.FUN_0205C15C;
        s_setNativeFrame = setFrame;
        F.Patches.FUN_0205C15C = ctx =>
        {
            clearNativeBody();
            if (!Recomp.IsUnwinding && !Recomp.HasPendingResume && GameDialogs.CloseRetainedBody() && debug)
                GameLogger.Info("NPC-DIALOG", $"末页只读窗口交接 LR=0x{ctx.R14:X8} 原版开框={ctx.R0 != 0}");
            setFrame(ctx);
        };
    }

    internal static bool RetainBody(RecompContext ctx, string title, string body, bool closeImmediately = false,
        bool clearTextOnly = false, uint panelStyle = 0, bool openNativeFrame = true)
    {
        var session = GameDialogs.Open(title, body, [], passive: true, retainedBody: true);
        if (session is null) return false;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        bool retained = false;
        try
        {
            while (!GameDialogs.IsPresented(session))
            {
                if (GameDialogs.TryTakeResult(session, out _)) return false;
                ctx.R14 = saved.R14;
                F.FUN_020249A8(ctx);
                if (Recomp.IsUnwinding) return true;
            }
            // Keep the native dialogue state open so the script can wait or close it later.
            if (openNativeFrame)
            {
                ctx.R0 = 1;
                ctx.R1 = 0;
                ctx.R2 = panelStyle;
                ctx.R14 = saved.R14;
                (s_setNativeFrame ?? F.Patches.FUN_0205C15C)(ctx);
                if (Recomp.IsUnwinding) return true;
            }
            uint panel = openNativeFrame ? Memory.Peek<uint>(PanelTable) : 0;
            if (panel is >= 0x02000000 and <= 0x023FFF40)
            {
                SetFrameVisibility(ctx, panel, false, saved.R14);
                if (Recomp.IsUnwinding) return true;
                uint text = Memory.Peek<uint>(DialogueTextObject);
                if (text is >= 0x02000000 and <= 0x023FFFD4)
                {
                    ctx.R0 = text;
                    ctx.R14 = saved.R14;
                    F.FUN_0203C118(ctx);
                    if (Recomp.IsUnwinding) return true;
                }
            }
            if (closeImmediately)
            {
                ctx.R0 = ctx.R2 = 0;
                ctx.R1 = clearTextOnly ? 1u : 0u;
                ctx.R14 = saved.R14;
                F.FUN_0205C15C(ctx);
            }
            else retained = true;
            return true;
        }
        finally
        {
            if (!retained) GameDialogs.Close(session);
            if (!Recomp.IsUnwinding)
                (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        }
    }

    internal static bool RunNativeWait(RecompContext ctx, string title, string body, RecompFunc nativeWait,
        bool preserveNativeText = false)
    {
        uint panel = Memory.Peek<uint>(PanelTable);
        var session = panel is >= 0x02000000 and <= 0x023FFF40
            ? GameDialogs.Open(title, body, [], passive: true)
            : null;
        if (session is null)
        {
            nativeWait(ctx);
            return false;
        }

        var entry = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        bool speakerWasRequested = NativeSpeaker.IsRequested;
        bool hidden = false;
        try
        {
            while (!GameDialogs.IsPresented(session) && !GameDialogs.TryTakeResult(session, out _))
            {
                ctx.R14 = entry.R14;
                F.FUN_020249A8(ctx);
                if (Recomp.IsUnwinding) return false;
            }
            if (GameDialogs.IsPresented(session))
            {
                hidden = true;
                SetFrameVisibility(ctx, panel, false, entry.R14);
                if (Recomp.IsUnwinding) return true;
                uint text = Memory.Peek<uint>(DialogueTextObject);
                if (text is >= 0x02000000 and <= 0x023FFFD4)
                {
                    if (preserveNativeText)
                    {
                        // 只清可见文字像素，保留解释器游标（text + 0x28），避免原生正文与自绘窗口叠印。
                        ClearScriptTextPixels(ctx);
                    }
                    else
                    {
                        ctx.R0 = text;
                        ctx.R14 = entry.R14;
                        F.FUN_0203C118(ctx);
                    }
                    if (Recomp.IsUnwinding) return true;
                }
            }

            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = entry;
            nativeWait(ctx);
            return hidden;
        }
        finally
        {
            GameDialogs.Close(session);
            if (hidden && !Recomp.IsUnwinding)
            {
                var result = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
                SetFrameVisibility(ctx, panel, true, entry.R14, speakerWasRequested);
                if (!Recomp.IsUnwinding)
                    (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = result;
            }
        }
    }

    internal static void SetScriptFrameVisible(RecompContext ctx, bool visible, bool showSpeaker)
    {
        uint panel = Memory.Peek<uint>(PanelTable);
        if (panel is < 0x02000000 or > 0x023FFF40) return;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        SetFrameVisibility(ctx, panel, visible, saved.R14, showSpeaker);
        if (!Recomp.IsUnwinding)
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
    }

    internal static void ClearScriptTextPixels(RecompContext ctx)
    {
        uint text = Memory.Peek<uint>(DialogueTextObject);
        if (text is < 0x02000000 or > 0x023FFFD4) return;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        uint cursor = Memory.Peek<uint>(text + 0x28);
        ctx.R0 = text;
        F.FUN_0203C118(ctx);
        if (Recomp.IsUnwinding || Recomp.HasPendingResume) return;
        Memory.Poke<uint>(text + 0x28) = cursor;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
    }

    /// <summary>
    /// 通用位图 overlay 会话驱动（模拟线程）：
    /// 每帧 pump 原版帧更新与 SE 队列，把 SDL 线程交来的 Result 交给功能控制器处理，
    /// 直到控制器返回结束码（false）或栈展开/Aborted。具体页面状态全部在控制器里。
    /// </summary>
    internal static GameDialogs.Result RunOverlay(RecompContext ctx, string title,
        ReadOnlySpan<GameDialogs.Option> options, IOverlayController controller)
    {
        var session = GameDialogs.OpenOverlay(title, options, controller);
        if (session is null) return new GameDialogs.Result(DialogCode.Aborted);
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        uint returnAddress = ctx.R14;
        try
        {
            while (true)
            {
                // 播放队列中的原版 SE（点击/取消/拒绝音），由本循环调用 FUN_020CCAA0。
                if (GameDialogs.TryTakePendingSe(session, out int seId) &&
                    !NativeSe.Play(ctx, returnAddress, seId))
                    return new GameDialogs.Result(DialogCode.Aborted);
                if (!GameDialogs.TryTakeResult(session, out var result))
                {
                    ctx.R14 = returnAddress;
                    controller.UpdateNative(ctx, session);
                    if (Recomp.IsUnwinding) return new GameDialogs.Result(DialogCode.Aborted);
                    F.FUN_020249A8(ctx);
                    if (Recomp.IsUnwinding) return new GameDialogs.Result(DialogCode.Aborted);
                    continue;
                }
                GameDialogs.ClearResult(session);
                if (controller.ApplyResult(session, result.Code, result.OptionId)) continue;
                return result;
            }
        }
        finally
        {
            try
            {
                if (!Recomp.IsUnwinding)
                {
                    ctx.R14 = returnAddress;
                    controller.CloseNative(ctx);
                    if (!Recomp.IsUnwinding)
                        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
                }
            }
            finally
            {
                GameDialogs.Close(session);
            }
        }
    }

    private static void SetFrameVisibility(RecompContext ctx, uint panel, bool visible, uint returnAddress, bool showSpeaker = true)
    {
        ctx.R0 = panel + DialoguePanelOffset;
        ctx.R1 = visible ? 1u : 0u;
        ctx.R14 = returnAddress;
        F.FUN_0206A638(ctx);
        if (Recomp.IsUnwinding) return;
        // The native speaker manager owns both the nameplate slot and its redraw state.
        // Hiding only the slot lets the manager repaint the name during the choice page.
        ctx.R0 = visible && showSpeaker ? 1u : 0u;
        ctx.R14 = returnAddress;
        F.FUN_0205C7B4(ctx);
    }
}
