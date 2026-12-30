using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MetalMax3;

/// <summary>
/// 进程级错误提示框(win32 <c>MessageBoxW</c> 与 WinForms 崩溃回报框),用于把“双击没反应”的静默退出变成可反馈的提示。
/// <para>
/// 无人守/自动化运行(如 <c>--seconds</c> 截图或校验)必须保持“静默失败 + 非 0 退出码”,
/// 由 <see cref="IsEnabled"/> 统一控制,绝不能因为等玩家点“确定”把 CI 挂死。
/// </para>
/// </summary>
internal static class NativeDialog
{
    private const uint MbOk = 0x00000000;
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconError = 0x00000010;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopmost = 0x00040000;
    private const int IdYes = 6;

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

    /// <summary>
    /// 检测到上次运行异常退出时弹出提示框,展示崩溃时间、原因摘要、日志包路径,
    /// 并提供“打开日志位置”、“复制日志路径”和“继续启动游戏”三个操作。
    /// </summary>
    public static void ShowPreviousCrashDialog(CrashReportBundle bundle)
    {
        if (!IsEnabled || IsSuppressedByEnvironment() || bundle is null)
        {
            return;
        }

        try
        {
            ShowPreviousCrashWinForms(bundle);
        }
        catch (Exception)
        {
            ShowPreviousCrashFallback(bundle);
        }
    }

    private static void ShowPreviousCrashWinForms(CrashReportBundle bundle)
    {
        using var form = new System.Windows.Forms.Form
        {
            Text = "Metal Max 3 - 上次运行异常退出",
            Width = 600,
            Height = 290,
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
            TopMost = true,
        };

        string dumpHint = bundle.HasDumpOrTrace ? "（已包含原生崩溃转储/追踪信息）" : "（未包含原生转储）";
        string timeText = bundle.StartedAtLocal.ToString("yyyy-MM-dd HH:mm:ss");

        var introLabel = new System.Windows.Forms.Label
        {
            Left = 18,
            Top = 16,
            Width = 548,
            Height = 68,
            Text = $"检测到上次游戏可能未正常退出，已为您打包崩溃日志{dumpHint}。\n" +
                   $"启动时间：{timeText}\n" +
                   $"原因摘要：{bundle.ReasonSummary}",
        };

        var pathTitle = new System.Windows.Forms.Label
        {
            Left = 18,
            Top = 94,
            Width = 548,
            Height = 20,
            Text = "崩溃日志包位置（可直接发送给作者排查）：",
        };

        var pathBox = new System.Windows.Forms.TextBox
        {
            Left = 18,
            Top = 118,
            Width = 548,
            ReadOnly = true,
            Text = bundle.DisplayPath,
        };

        var statusLabel = new System.Windows.Forms.Label
        {
            Left = 18,
            Top = 152,
            Width = 548,
            Height = 22,
            ForeColor = System.Drawing.Color.FromArgb(0, 110, 60),
            Text = "",
        };

        var openBtn = new System.Windows.Forms.Button
        {
            Left = 18,
            Top = 188,
            Width = 140,
            Height = 36,
            Text = "打开日志位置",
        };
        openBtn.Click += (_, _) =>
        {
            TryRevealInExplorer(bundle.ZipPath);
        };

        var copyBtn = new System.Windows.Forms.Button
        {
            Left = 172,
            Top = 188,
            Width = 140,
            Height = 36,
            Text = "复制日志路径",
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                System.Windows.Forms.Clipboard.SetText(bundle.ZipPath);
                statusLabel.Text = "已复制路径到剪贴板";
            }
            catch (Exception)
            {
                statusLabel.Text = "复制失败，请手动选中上方路径复制";
            }
        };

        var continueBtn = new System.Windows.Forms.Button
        {
            Left = 426,
            Top = 188,
            Width = 140,
            Height = 36,
            Text = "继续启动游戏",
            DialogResult = System.Windows.Forms.DialogResult.OK,
        };

        form.Controls.Add(introLabel);
        form.Controls.Add(pathTitle);
        form.Controls.Add(pathBox);
        form.Controls.Add(statusLabel);
        form.Controls.Add(openBtn);
        form.Controls.Add(copyBtn);
        form.Controls.Add(continueBtn);
        form.AcceptButton = continueBtn;
        form.ShowDialog();
    }

    private static void ShowPreviousCrashFallback(CrashReportBundle bundle)
    {
        try
        {
            string text = $"检测到上次游戏可能未正常退出。\n" +
                          $"原因：{bundle.ReasonSummary}\n\n" +
                          $"崩溃日志包位置：\n{bundle.DisplayPath}\n\n" +
                          $"是否立即打开日志所在文件夹？";
            int result = MessageBoxW(0, text, "Metal Max 3 - 上次运行异常退出",
                MbYesNo | MbIconWarning | MbSetForeground | MbTopmost);
            if (result == IdYes)
            {
                TryRevealInExplorer(bundle.ZipPath);
            }
        }
        catch (Exception)
        {
            // Ignore dialog failures.
        }
    }

    private static void TryRevealInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception)
        {
            // Ignore explorer launch failures.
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
