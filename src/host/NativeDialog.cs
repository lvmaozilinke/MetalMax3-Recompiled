using System.Runtime.InteropServices;

namespace MetalMax3;

/// <summary>
/// 进程级错误提示框(win32 <c>MessageBoxW</c>),用于把“双击没反应”的静默退出变成可反馈的提示。
/// <para>
/// 宿主是 <c>WinExe</c>,没有控制台窗口。启动阶段一旦失败(典型场景:显卡驱动太旧、
/// 远程桌面/虚拟机没有 Vulkan 设备、描述符池分配失败等),玩家只能看到进程一闪而过,
/// 日志躺在 <c>log\</c> 里没人知道。这里在致命错误时弹一个带错误摘要与日志路径的对话框。
/// </para>
/// <para>
/// 无人守/自动化运行(如 <c>--seconds</c> 截图或校验)必须保持“静默失败 + 非 0 退出码”,
/// 由 <see cref="IsEnabled"/> 统一控制,绝不能因为等玩家点“确定”把 CI 挂死。
/// </para>
/// </summary>
internal static class NativeDialog
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopmost = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    /// <summary>
    /// 是否允许弹窗。非 Windows 平台默认关闭;宿主在无人守模式下会显式关掉,
    /// 也可用环境变量 <c>MM3_NO_DIALOG=1</c> 强制关闭(便于自动化/录屏脚本)。
    /// </summary>
    public static bool IsEnabled { get; set; } = OperatingSystem.IsWindows();

    /// <summary>
    /// 弹出一个模态错误框并阻塞到玩家点击“确定”。任何失败(非 Windows、user32 缺失、
    /// 桌面会话不可用)都静默忽略 —— 弹窗只是辅助提示,不能影响日志落盘与进程退出。
    /// </summary>
    public static void ShowError(string caption, string text)
    {
        if (!IsEnabled || IsSuppressedByEnvironment())
        {
            return;
        }

        try
        {
            MessageBoxW(0, text, caption, MbOk | MbIconError | MbSetForeground | MbTopmost);
        }
        catch (Exception)
        {
            // 弹窗失败只丢提示,不影响日志与退出流程。
        }
    }

    private static bool IsSuppressedByEnvironment()
    {
        try
        {
            string? value = Environment.GetEnvironmentVariable("MM3_NO_DIALOG");
            return value is not null && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            return false;
        }
    }
}
