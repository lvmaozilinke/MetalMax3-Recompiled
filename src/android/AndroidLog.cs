using Android.Util;

namespace MetalMax3.Android;

/// <summary>
/// Logging: every diagnostic goes to logcat <b>and</b> to <c>filesDir/logs/</c>, because a player who reports a
/// crash can't easily produce a logcat dump (plan §8.1, §9.4).
/// </summary>
internal static class AndroidLog
{
    private const string Tag = "mm3";
    private static readonly object Gate = new();
    private static string _logPath = "";

    public static void Initialize()
    {
        _logPath = Path.Combine(AndroidPaths.LogDir, "mm3.log");
        try
        {
            // Keep the previous session's log for comparison, but don't grow without bound.
            var info = new FileInfo(_logPath);
            if (info.Exists && info.Length > 4 * 1024 * 1024)
            {
                File.Move(_logPath, _logPath + ".1", overwrite: true);
            }
        }
        catch (IOException)
        {
        }
    }

    public static void Info(string message) => Write(LogPriority.Info, message);

    public static void Warn(string message) => Write(LogPriority.Warn, message);

    public static void Error(string message) => Write(LogPriority.Error, message);

    public static void Error(string message, Exception exception) =>
        Write(LogPriority.Error, $"{message}: {exception.GetType().Name}: {exception.Message}\n{exception.StackTrace}");

    private static void Write(LogPriority priority, string message)
    {
        try
        {
            Log.WriteLine(priority, Tag, message);
        }
        catch (Exception)
        {
            // logcat is best-effort only.
        }

        if (_logPath.Length == 0)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss.fff} {PriorityName(priority)} {message}\n");
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string PriorityName(LogPriority priority) => priority switch
    {
        LogPriority.Info => "I",
        LogPriority.Warn => "W",
        _ => "E",
    };
}
