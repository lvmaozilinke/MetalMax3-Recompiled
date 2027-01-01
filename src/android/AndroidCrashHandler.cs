using System.Text;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using Android.Widget;

namespace MetalMax3.Android;

/// <summary>
/// Android crash lifecycle handler:
/// <list type="bullet">
/// <item>Hooks managed (<see cref="AndroidEnvironment.UnhandledExceptionRaiser"/>, <see cref="AppDomain.UnhandledException"/>)
/// and Java (<see cref="Java.Lang.Thread.DefaultUncaughtExceptionHandler"/>) uncaught exceptions.</item>
/// <item>Inspects <see cref="ActivityManager.GetHistoricalProcessExitReasons"/> (API 30+) on startup to catch
/// native crashes (SIGSEGV/SIGABRT), ANRs, and OOM kills and attach their trace streams.</item>
/// <item>Shares packaged crash report zips via <see cref="CrashShareProvider"/> and Android's Share Sheet.</item>
/// </list>
/// </summary>
internal static class AndroidCrashHandler
{
    private const int MaxNativeTraceBytes = 512 * 1024;
    private static bool s_hooksInstalled;
    private static Java.Lang.Thread.IUncaughtExceptionHandler? s_previousJavaHandler;

    public static volatile bool FatalOccurred;

    /// <summary>Installs managed and Java uncaught exception hooks (idempotent).</summary>
    public static void InstallProcessHooks()
    {
        if (s_hooksInstalled)
        {
            return;
        }

        s_hooksInstalled = true;
        try
        {
            AndroidEnvironment.UnhandledExceptionRaiser += OnAndroidUnhandledException;
        }
        catch
        {
            // Best-effort.
        }

        try
        {
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        }
        catch
        {
            // Best-effort.
        }

        try
        {
            s_previousJavaHandler = Java.Lang.Thread.DefaultUncaughtExceptionHandler;
            Java.Lang.Thread.DefaultUncaughtExceptionHandler = new ChainedJavaExceptionHandler(s_previousJavaHandler);
        }
        catch
        {
            // Best-effort.
        }
    }

    /// <summary>Writes the active session sentinel for the current Android process.</summary>
    public static void BeginNewSession(Context context)
    {
        try
        {
            int pid = global::Android.OS.Process.MyPid();
            string sessionId = $"{DateTime.Now:yyyyMMdd_HHmmss}_{pid}";
            string primaryLog = Path.Combine(AndroidPaths.LogDir, "mm3.log");
            string? secondaryLog = string.IsNullOrWhiteSpace(AndroidLog.FlightRecorderPath)
                ? null
                : AndroidLog.FlightRecorderPath;

            CrashReporter.WriteActiveSentinel(AndroidPaths.LogDir, new SessionSentinel
            {
                SessionId = sessionId,
                Pid = pid,
                Platform = "android",
                AppVersion = CrashReporter.GetAppVersion(),
                StartedAtUtc = DateTimeOffset.UtcNow,
                LogPath = primaryLog,
                SecondaryLogPath = secondaryLog,
                CleanBackground = false,
            });
        }
        catch
        {
            // Never block startup.
        }
    }

    /// <summary>
    /// Consumes the previous sentinel BEFORE <see cref="AndroidLog.Initialize"/> rotates logs.
    /// Returns a packaged <see cref="CrashReportBundle"/> if the previous session appears to have crashed.
    /// </summary>
    public static CrashReportBundle? CheckPreviousCrash(Context context)
    {
        try
        {
            SessionSentinel? prev = CrashReporter.ConsumePreviousSentinel(AndroidPaths.LogDir);
            if (prev is null)
            {
                return null;
            }

            string? reasonSummary = null;
            string? nativeTraceText = null;
            bool matchedExitReason = false;

            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                (bool shouldIgnore, matchedExitReason, reasonSummary, nativeTraceText) =
                    InspectHistoricalExitReasons(context, prev);
                if (shouldIgnore && !prev.FatalRecorded)
                {
                    return null;
                }
            }

            if (!matchedExitReason && !prev.FatalRecorded && prev.CleanBackground)
            {
                // Process was likely evicted cleanly while backgrounded on API 28-29.
                return null;
            }

            string? externalExportDir = null;
            try
            {
                string? extRoot = context.GetExternalFilesDir(null)?.AbsolutePath;
                if (!string.IsNullOrWhiteSpace(extRoot))
                {
                    externalExportDir = Path.Combine(extRoot, "export", "crashes");
                }
            }
            catch
            {
                externalExportDir = null;
            }

            return CrashReporter.PackageCrashBundle(
                AndroidPaths.LogDir,
                prev,
                extraReasonSummary: reasonSummary,
                nativeTraceText: nativeTraceText,
                copyToDir: externalExportDir);
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"CheckPreviousCrash failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Opens the Android system share chooser for the packaged crash zip.</summary>
    public static void ShareCrashBundle(Activity activity, CrashReportBundle bundle)
    {
        try
        {
            string fileName = Path.GetFileName(bundle.ZipPath);
            var uri = CrashShareProvider.GetUriForFile(fileName);
            var sendIntent = new Intent(Intent.ActionSend);
            sendIntent.SetType("application/zip");
            sendIntent.PutExtra(Intent.ExtraStream, uri);
            sendIntent.PutExtra(Intent.ExtraSubject, $"MM3 崩溃日志 ({bundle.SessionId})");
            sendIntent.PutExtra(Intent.ExtraText, $"Metal Max 3 崩溃报告\n时间：{bundle.StartedAtLocal:yyyy-MM-dd HH:mm:ss}\n原因：{bundle.ReasonSummary}");
            sendIntent.AddFlags(ActivityFlags.GrantReadUriPermission);

            var chooser = Intent.CreateChooser(sendIntent, "分享崩溃日志给作者");
            activity.StartActivity(chooser);
        }
        catch (Exception ex)
        {
            AndroidLog.Error("ShareCrashBundle failed", ex);
            Toast.MakeText(activity, $"无法拉起分享面板：{ex.Message}", ToastLength.Long)?.Show();
        }
    }

    private static (bool ShouldIgnore, bool Matched, string? ReasonSummary, string? NativeTrace) InspectHistoricalExitReasons(
        Context context,
        SessionSentinel prev)
    {
        try
        {
            var am = context.GetSystemService(Context.ActivityService) as ActivityManager;
            if (am is null || string.IsNullOrWhiteSpace(context.PackageName))
            {
                return (false, false, null, null);
            }

            IList<ApplicationExitInfo>? reasons = am.GetHistoricalProcessExitReasons(context.PackageName, prev.Pid, 5);
            if (reasons is null || reasons.Count == 0)
            {
                return (false, false, null, null);
            }

            ApplicationExitInfo? info = reasons.FirstOrDefault(r => r.Pid == prev.Pid) ?? reasons[0];
            if (info is null)
            {
                return (false, false, null, null);
            }

            ApplicationExitInfoReason reason = (ApplicationExitInfoReason)info.Reason;
            switch (reason)
            {
                case ApplicationExitInfoReason.UserRequested:
                case ApplicationExitInfoReason.ExitSelf:
                case ApplicationExitInfoReason.PackageUpdated:
                case ApplicationExitInfoReason.PackageStateChange:
                    return (true, true, null, null);
            }

            string desc = reason switch
            {
                ApplicationExitInfoReason.Crash => "Java/托管层未捕获崩溃 (CRASH)",
                ApplicationExitInfoReason.CrashNative => "原生代码崩溃 (CRASH_NATIVE / SIGSEGV)",
                ApplicationExitInfoReason.Anr => "应用无响应 (ANR)",
                ApplicationExitInfoReason.LowMemory => "系统内存不足强杀 (LOW_MEMORY / LMK)",
                ApplicationExitInfoReason.ExcessiveResourceUsage => "资源占用过高被系统终止 (EXCESSIVE_RESOURCE_USAGE)",
                ApplicationExitInfoReason.Signaled => "被系统信号终止 (SIGNALED)",
                _ => $"异常退出 ({reason})",
            };

            if (!string.IsNullOrWhiteSpace(info.Description))
            {
                desc += $": {info.Description}";
            }

            string? traceText = ReadExitTraceStream(info);
            return (false, true, desc, traceText);
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"InspectHistoricalExitReasons failed: {ex.GetType().Name}: {ex.Message}");
            return (false, false, null, null);
        }
    }

    private static string? ReadExitTraceStream(ApplicationExitInfo info)
    {
        try
        {
            using Stream? stream = info.TraceInputStream;
            if (stream is null)
            {
                return null;
            }

            var ms = new MemoryStream();
            var buffer = new byte[8192];
            int remaining = MaxNativeTraceBytes;
            while (remaining > 0)
            {
                int read = stream.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read <= 0)
                {
                    break;
                }

                ms.Write(buffer, 0, read);
                remaining -= read;
            }

            if (ms.Length == 0)
            {
                return null;
            }

            string text = Encoding.UTF8.GetString(ms.ToArray());
            if (remaining == 0)
            {
                text += "\n[... trace truncated at 512 KB ...]";
            }

            return text;
        }
        catch
        {
            return null;
        }
    }

    internal static void RecordFatal(string source, Exception? ex, string? fallbackMessage = null)
    {
        FatalOccurred = true;
        string summary = ex is not null
            ? $"{source}: {ex.GetType().Name}: {ex.Message}"
            : $"{source}: {fallbackMessage ?? "Unknown fatal error"}";

        try
        {
            if (ex is not null)
            {
                AndroidLog.Error($"[FATAL] {source}", ex);
            }
            else
            {
                AndroidLog.Error($"[FATAL] {summary}");
            }
        }
        catch
        {
            // Ignore logging errors during crash.
        }

        try
        {
            CrashReporter.MarkFatal(AndroidPaths.LogDir, summary);
        }
        catch
        {
            // Ignore sentinel update errors during crash.
        }
    }

    private static void OnAndroidUnhandledException(object? sender, RaiseThrowableEventArgs e)
    {
        RecordFatal("AndroidEnvironment", e.Exception);
    }

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        RecordFatal("AppDomain", e.ExceptionObject as Exception, e.ExceptionObject?.ToString());
    }

    private sealed class ChainedJavaExceptionHandler : Java.Lang.Object, Java.Lang.Thread.IUncaughtExceptionHandler
    {
        private readonly Java.Lang.Thread.IUncaughtExceptionHandler? _next;

        public ChainedJavaExceptionHandler(Java.Lang.Thread.IUncaughtExceptionHandler? next)
        {
            _next = next;
        }

        public void UncaughtException(Java.Lang.Thread t, Java.Lang.Throwable e)
        {
            RecordFatal($"JavaThread({t?.Name ?? "?"})", null, $"{e?.Class?.SimpleName}: {e?.Message}\n{e}");
            _next?.UncaughtException(t!, e!);
        }
    }
}
