using System.Runtime.InteropServices;
using NTRModern;

namespace MetalMax3.Ui;

/// <summary>通用对话结果码（RmlUi 普通对话）。功能自定义 overlay 可用自己的结果码（>=100）。</summary>
internal static class DialogCode
{
    internal const int Selected = 0;
    internal const int Cancelled = 1;
    internal const int Aborted = 2;
}

/// <summary>在模拟线程与 SDL 线程之间传递对话/overlay 请求和结果，同一时间只显示一页。</summary>
internal static unsafe class GameDialogs
{
    internal readonly record struct Option(int Id, string Label);
    internal readonly record struct Result(int Code, int OptionId = 0);

    // 原版 SE key（FUN_020CCAA0）：0x27=确认/点击，0x28=取消，0x29=不可用（NativeSe 中亦有同名常量）。
    internal const int SeClick = 0x27;
    internal const int SeCancel = 0x28;
    internal const int SeDeny = 0x29;

    internal sealed class Session(ulong id, string title, string body, Option[] options,
        bool bottomScreen = false, bool timed = false, bool allowCancel = true)
    {
        internal readonly ulong Id = id;
        internal readonly string Title = title;
        internal string Body = body;
        internal string? PaintedBody;
        internal bool Centered;
        internal bool CenteredLeftAligned;
        internal Option[] Options = options;
        internal readonly bool BottomScreen = bottomScreen;
        internal readonly bool Timed = timed;
        internal readonly bool AllowCancel = allowCancel;
        internal bool Passive => Options.Length == 0;
        internal bool RetainedBody;
        internal bool Presented;
        internal int Selected;
        internal int Painted;
        internal bool Closed;
        internal bool ResultTaken;
        internal Result? Result;
        // 1:1 位图 overlay 会话：不走 RmlUi 文档，由控制器自己绘制并贴到下屏。
        internal bool OverlayMode;
        internal IOverlayController? OverlayController;
        internal bool OverlayDirty;
        // 待播放的原版 SE：由 overlay 循环（持有 RecompContext）消费并调用 FUN_020CCAA0。
        internal int PendingSeId = -1;
    }

    // 模拟线程提交请求和读取结果，SDL 线程显示窗口。用同一把锁保护会话状态。
    private static readonly object Gate = new();
    private static Session? s_current;
    private static ulong s_nextId;
    private static ulong s_closeOnUi;
    private static bool s_available;
    private static bool s_headlessTest;
    private static Buttons s_previous;
    private static string? s_debugToast;

    // 模拟线程只提交提示文本。UpdateUi 在 SDL 线程真正显示提示。
    internal static void ShowDebugToast(string message)
    {
        lock (Gate) s_debugToast = message;
    }

    internal static void EnableHeadlessTest()
    {
        lock (Gate) s_available = s_headlessTest = true;
    }

    // 使用游戏绑定解析后的按键。只处理按下沿，避免按住 A 连续确认两页。
    internal static bool RouteButtons(Buttons buttons, bool suspended = false)
    {
        lock (Gate)
        {
            var pressed = buttons & ~s_previous;
            s_previous = buttons;
            if (s_current is not { Closed: false, Presented: true } session) return false;
            if (session.Passive) return false;
            if (suspended || session.Result is not null || session.Timed) return true;
            if (session.OverlayMode)
            {
                // overlay 的按键语义全部由功能控制器负责（GameDialogs 不再认识具体功能）。
                session.OverlayController?.HandleButtons(session, pressed, buttons);
                return true;
            }
            int count = session.Options.Length;
            if ((pressed & Buttons.Up) != 0) session.Selected = (session.Selected + count - 1) % count;
            else if ((pressed & Buttons.Down) != 0) session.Selected = (session.Selected + 1) % count;
            if (session.AllowCancel && (pressed & Buttons.B) != 0) session.Result = new Result(DialogCode.Cancelled);
            else if ((pressed & Buttons.A) != 0) session.Result = new Result(DialogCode.Selected, session.Options[session.Selected].Id);
            return true;
        }
    }

    /// <summary>记录一次待播放的原版 SE（同帧只保留最后一次，由 overlay 循环消费）。</summary>
    internal static void QueueSe(Session session, int id)
    {
        session.PendingSeId = id;
    }

    /// <summary>取出并清除待播放的 SE；由持有 RecompContext 的 overlay 循环调用。</summary>
    internal static bool TryTakePendingSe(Session session, out int id)
    {
        lock (Gate)
        {
            id = session.PendingSeId;
            if (id < 0) return false;
            session.PendingSeId = -1;
            return true;
        }
    }

    internal static bool CanOpenOverlay
    {
        get { lock (Gate) return s_available && !s_headlessTest && OverlayViewport.MainScreen.IsValid && s_current is not { Closed: false }; }
    }

    internal static bool CapturesInput
    {
        get { lock (Gate) return s_current is { Closed: false, Presented: true, Passive: false }; }
    }

    internal static string Diagnose()
    {
        lock (Gate)
        {
            var c = s_current;
            return $"available={s_available} current={(c is null ? "null" :
                $"id={c.Id} closed={c.Closed} presented={c.Presented} options={c.Options.Length} result={c.Result?.Code.ToString() ?? "null"}")}";
        }
    }

    // 每页复制自己的选项并分配新 ID。打开下一页时，旧页交由 SDL 线程清理。
    internal static bool CloseRetainedBody()
    {
        lock (Gate)
        {
            if (s_current is not { RetainedBody: true, Closed: false } session) return false;
            Close(session);
            return true;
        }
    }

    internal static string? RetainedBodyText
    {
        get { lock (Gate) return s_current is { RetainedBody: true, Closed: false } session ? session.Body : null; }
    }

    internal static bool SetPassiveBody(Session session, string body)
    {
        lock (Gate)
        {
            if (session != s_current || session is not { Closed: false, Passive: true, Result: null }) return false;
            session.Body = body;
            return true;
        }
    }

    internal static Session? Open(string title, string body, ReadOnlySpan<Option> options,
        bool bottomScreen = false, bool timed = false, bool passive = false, int initialOption = 0,
        bool allowCancel = true, bool retainedBody = false, bool centered = false, bool centeredLeftAligned = false)
    {
        lock (Gate)
        {
            CloseRetainedBody();
            RetireClosedOverlayLocked();
            if (!s_available || s_current is { Closed: false } || options.Length > 12 || (options.Length == 0) != passive) return null;
            if (s_current is { Presented: true } previous) s_closeOnUi = previous.Id;
            return s_current = new Session(++s_nextId, title, body, options.ToArray(), bottomScreen, timed, allowCancel)
            {
                Presented = s_headlessTest,
                RetainedBody = retainedBody,
                Centered = centered,
                CenteredLeftAligned = centeredLeftAligned,
                Selected = Math.Clamp(initialOption, 0, Math.Max(0, options.Length - 1))
            };
        }
    }

    /// <summary>打开 1:1 位图 overlay 会话：不创建 RmlUi 文档，由控制器 driver 绘制并贴位图。</summary>
    internal static Session? OpenOverlay(string title, ReadOnlySpan<Option> options, IOverlayController controller)
    {
        lock (Gate)
        {
            CloseRetainedBody();
            RetireClosedOverlayLocked();
            if (!s_available || s_current is { Closed: false } || options.Length is < 1 or > 12) return null;
            if (s_current is { Presented: true } previous) s_closeOnUi = previous.Id;
            return s_current = new Session(++s_nextId, title, "", options.ToArray(), true)
            {
                Presented = true,
                OverlayMode = true,
                OverlayController = controller,
                OverlayDirty = true,
            };
        }
    }

    /// <summary>翻页/切车后替换当前 overlay 会话的选项列表并复位光标，等待下一帧重绘。</summary>
    internal static void ReplaceOptions(Session session, ReadOnlySpan<Option> options)
    {
        lock (Gate)
        {
            session.Options = options.ToArray();
            session.Selected = 0;
            session.OverlayDirty = true;
        }
    }

    /// <summary>翻页等内部消费后清除结果，使会话继续等待下一次按键。</summary>
    internal static void ClearResult(Session session)
    {
        lock (Gate)
        {
            session.Result = null;
            session.ResultTaken = false;
        }
    }

    internal static bool IsPresented(Session session)
    {
        lock (Gate) return session.Presented && !session.Closed;
    }

    // 一个结果只消费一次，避免鼠标和游戏键同时提交时重复执行分支。
    internal static bool TryTakeResult(Session session, out Result result)
    {
        lock (Gate)
        {
            result = session.Result.GetValueOrDefault();
            if (session.ResultTaken || session.Result is null) return false;
            session.ResultTaken = true;
            return true;
        }
    }

    internal static void Close(Session session)
    {
        lock (Gate)
        {
            session.Closed = true;
            session.Result ??= new Result(DialogCode.Aborted);
        }
    }

    // 模拟线程关闭 overlay 后可能立刻打开下一个对话框，抢在 UI 线程处理 Closed 之前替换 s_current。
    // 替换前先让旧 overlay 控制器收尾，避免位图槽残留。
    private static void RetireClosedOverlayLocked()
    {
        if (s_current is { Closed: true, OverlayMode: true, OverlayController: { } retired })
            retired.Close();
    }

    internal static void CancelActive()
    {
        Session? closing;
        lock (Gate)
        {
            closing = s_current;
            if (s_current is not null)
            {
                Console.Error.WriteLine($"[GAMEDIALOGS] CancelActive {Diagnose()}");
                Close(s_current);
            }
            // 读档/切换时清空按键沿记忆，避免残留的 s_previous 吞掉新会话的第一次按键。
            s_previous = Buttons.None;
            s_closeOnUi = 0;
        }
        // 会话关闭时让功能控制器收尾，并强制清空全部 overlay 槽，避免切存档后残留画面。
        closing?.OverlayController?.Close();
        BitmapOverlay.ResetAll();
    }

    // 在 SDL 主循环调用，负责创建、关闭文档并同步当前高亮项。
    private static bool s_supportsScreenPlacement = true;

    internal static void UpdateUi((uint X0, uint Y0, uint X1, uint Y1) mainScreen,
        (uint X0, uint Y0, uint X1, uint Y1) subScreen = default)
    {
        OverlayViewport.Update(OverlayRect.From(mainScreen), OverlayRect.From(subScreen));
        lock (Gate)
        {
            s_available = true;
            if (s_debugToast is { } message)
            {
                s_debugToast = null;
                UiBridge.mm3_ui_show_toast("rmi-debug", "RMI Debug", message, 8000);
            }
            if (s_closeOnUi != 0)
            {
                UiBridge.mm3_ui_close_dialog(s_closeOnUi);
                s_closeOnUi = 0;
            }
            if (s_current is not { } session) return;
            if (session.OverlayMode)
            {
                if (session.Closed)
                {
                    session.OverlayController?.Close();
                    session.PendingSeId = -1;
                    s_current = null;
                }
                else
                {
                    session.OverlayController?.Tick(session);
                    if (session.OverlayDirty && session.OverlayController is { } controller)
                    {
                        controller.Paint(session);
                        session.OverlayDirty = false;
                    }
                }
                return;
            }
            if (s_supportsScreenPlacement)
            {
                // 下屏矩形有效时按 BottomScreen 选择目标屏；否则回退主屏。
                var target = session.BottomScreen && subScreen.X1 > subScreen.X0 && subScreen.Y1 > subScreen.Y0
                    ? subScreen : mainScreen;
                try { UiBridge.mm3_ui_set_dialog_screen(target.X0, target.Y0, target.X1, target.Y1); }
                catch (EntryPointNotFoundException) { s_supportsScreenPlacement = false; }
            }
            if (session.Closed)
            {
                if (session.Presented) UiBridge.mm3_ui_close_dialog(session.Id);
                s_current = null;
            }
            else if (session.Presented && session.Passive && session.PaintedBody != session.Body)
            {
                try { UiBridge.mm3_ui_set_dialog_body(session.Id, session.Body); }
                catch (EntryPointNotFoundException) { session.Result = new Result(DialogCode.Aborted); }
                session.PaintedBody = session.Body;
            }
            else if (session.Presented && session.Painted != session.Selected)
            {
                UiBridge.mm3_ui_focus_dialog(session.Id, session.Selected);
                session.Painted = session.Selected;
            }
            else if (!session.Presented && session.Result is null)
            {
                try { session.Presented = Present(session); }
                catch (EntryPointNotFoundException) { }
                if (session.Presented) session.PaintedBody = session.Body;
                if (!session.Presented)
                {
                    Console.Error.WriteLine($"[GAMEDIALOGS] Present failed id={session.Id} options={session.Options.Length} " +
                        $"anyDocumentVisible={AnyDocumentVisible()}");
                    session.Result = new Result(DialogCode.Aborted);
                }
            }
        }
    }

    internal static void Shutdown()
    {
        lock (Gate)
        {
            CancelActive();
            s_current = null;
            s_available = false;
            s_closeOnUi = 0;
        }
    }

    private static bool AnyDocumentVisible()
    {
        try { return UiBridge.mm3_ui_is_menu_open(); }
        catch (EntryPointNotFoundException) { return false; }
    }

    // UTF-8 缓冲区只活到本次调用返回，原生 UI 会复制标题、正文和选项。
    private static bool Present(Session session)
    {
        var options = stackalloc UiBridge.DialogOption[session.Options.Length];
        int allocated = 0;
        try
        {
            foreach (var option in session.Options)
            {
                options[allocated].Id = option.Id;
                options[allocated].Label = Marshal.StringToCoTaskMemUTF8(option.Label);
                allocated++;
            }
            return session.Centered
                ? UiBridge.mm3_ui_open_centered_dialog_layout(session.Id, session.Title, session.Body, options, allocated,
                    &OnResult, session.CenteredLeftAligned ? 1 : 0)
                : UiBridge.mm3_ui_open_dialog(session.Id, session.Title, session.Body, options, allocated, &OnResult);
        }
        finally
        {
            for (int i = 0; i < allocated; i++) Marshal.FreeCoTaskMem(options[i].Label);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    // 原生 UI 的鼠标回调。检查会话 ID，丢弃已经关闭的旧窗口发出的结果。
    private static void OnResult(ulong id, int outcome, int optionId)
    {
        lock (Gate)
        {
            if (s_current is { Closed: false, Result: null, Timed: false, Passive: false } session && session.Id == id)
                session.Result = new Result(outcome == 0 ? DialogCode.Selected :
                    session.AllowCancel ? DialogCode.Cancelled : DialogCode.Aborted, optionId);
        }
    }
}
