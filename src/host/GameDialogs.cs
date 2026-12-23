using System.Runtime.InteropServices;
using NTRModern;

namespace MetalMax3;

/// <summary>在模拟线程与 SDL 线程之间传递框架对话请求和结果，同一时间只显示一页。</summary>
internal static unsafe class GameDialogs
{
    internal readonly record struct Option(int Id, string Label);
    internal enum Outcome { Selected, Cancelled, Aborted }
    internal readonly record struct Result(Outcome Outcome, int OptionId = 0);

    internal sealed class Session(ulong id, string title, string body, Option[] options)
    {
        internal readonly ulong Id = id;
        internal readonly string Title = title;
        internal readonly string Body = body;
        internal readonly Option[] Options = options;
        internal bool Presented;
        internal int Selected;
        internal int Painted;
        internal bool Closed;
        internal bool ResultTaken;
        internal Result? Result;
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
    internal static bool RouteButtons(Buttons buttons)
    {
        lock (Gate)
        {
            var pressed = buttons & ~s_previous;
            s_previous = buttons;
            if (s_current is not { Closed: false, Presented: true } session) return false;
            if (session.Result is not null) return true;
            int count = session.Options.Length;
            if ((pressed & Buttons.Up) != 0) session.Selected = (session.Selected + count - 1) % count;
            else if ((pressed & Buttons.Down) != 0) session.Selected = (session.Selected + 1) % count;
            if ((pressed & Buttons.B) != 0) session.Result = new Result(Outcome.Cancelled);
            else if ((pressed & Buttons.A) != 0) session.Result = new Result(Outcome.Selected, session.Options[session.Selected].Id);
            return true;
        }
    }

    internal static bool CapturesInput
    {
        get { lock (Gate) return s_current is { Closed: false, Presented: true }; }
    }

    // 每页复制自己的选项并分配新 ID。打开下一页时，旧页交由 SDL 线程清理。
    internal static Session? Open(string title, string body, ReadOnlySpan<Option> options)
    {
        lock (Gate)
        {
            if (!s_available || s_current is { Closed: false } || options.Length is < 1 or > 8) return null;
            if (s_current is { Presented: true } previous) s_closeOnUi = previous.Id;
            return s_current = new Session(++s_nextId, title, body, options.ToArray()) { Presented = s_headlessTest };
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
            session.Result ??= new Result(Outcome.Aborted);
        }
    }

    internal static void CancelActive()
    {
        lock (Gate)
        {
            if (s_current is not null) Close(s_current);
        }
    }

    // 在 SDL 主循环调用，负责创建、关闭文档并同步当前高亮项。
    private static bool s_supportsScreenPlacement = true;

    internal static void UpdateUi((uint X0, uint Y0, uint X1, uint Y1) mainScreen)
    {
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
            if (s_supportsScreenPlacement)
            {
                try { UiBridge.mm3_ui_set_dialog_screen(mainScreen.X0, mainScreen.Y0, mainScreen.X1, mainScreen.Y1); }
                catch (EntryPointNotFoundException) { s_supportsScreenPlacement = false; }
            }
            if (session.Closed)
            {
                if (session.Presented) UiBridge.mm3_ui_close_dialog(session.Id);
                s_current = null;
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
                if (!session.Presented) session.Result = new Result(Outcome.Aborted);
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
            return UiBridge.mm3_ui_open_dialog(session.Id, session.Title, session.Body, options, allocated, &OnResult);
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
            if (s_current is { Closed: false, Result: null } session && session.Id == id)
                session.Result = new Result(outcome == 0 ? Outcome.Selected : Outcome.Cancelled, optionId);
        }
    }
}
