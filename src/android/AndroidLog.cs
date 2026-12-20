using Android.Content;
using Android.Util;

namespace MetalMax3.Android;

/// <summary>
/// Logging: every diagnostic goes to logcat <b>and</b> to <c>filesDir/logs/</c>, because a player who reports a
/// crash can't easily produce a logcat dump (plan §8.1, §9.4).
/// 同时自动把性能遥测与关键事件写入外部存储 <c>/sdcard/Android/data/io.github.mm3recomp.android/files/logs/flight_recorder.log</c>，
/// 便于测试后直接 <c>adb pull</c> 读取分析。
/// </summary>
internal static class AndroidLog
{
    private const string Tag = "mm3";
    private static readonly object Gate = new();
    private static string _logPath = "";
    private static string _flightPath = "";
    private static StreamWriter? _flightWriter;

    public static string FlightRecorderPath => _flightPath;

    public static void Initialize(Context? context = null)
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

        InitFlightRecorder(context);
    }

    private static void InitFlightRecorder(Context? context)
    {
        try
        {
            string? extRoot = context?.GetExternalFilesDir(null)?.AbsolutePath;
            string dir = !string.IsNullOrEmpty(extRoot)
                ? Path.Combine(extRoot, "logs")
                : AndroidPaths.LogDir;
            Directory.CreateDirectory(dir);
            _flightPath = Path.Combine(dir, "flight_recorder.log");
            lock (Gate)
            {
                _flightWriter?.Dispose();
                if (File.Exists(_flightPath))
                {
                    try
                    {
                        File.Move(_flightPath, Path.Combine(dir, "flight_recorder.prev.log"), overwrite: true);
                    }
                    catch (IOException)
                    {
                    }
                }

                _flightWriter = new StreamWriter(_flightPath, append: false, System.Text.Encoding.UTF8, bufferSize: 16384)
                {
                    AutoFlush = false,
                };
                _flightWriter.WriteLine($"# MM3 Android Flight Recorder started {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
                _flightWriter.Flush();
            }
        }
        catch (Exception)
        {
            _flightWriter = null;
        }
    }

    public static void Telemetry(string message, bool flush = false)
    {
        if (_flightWriter is null)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                _flightWriter?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} T {message}");
                if (flush)
                {
                    _flightWriter?.Flush();
                }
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
                string line = $"{DateTime.Now:HH:mm:ss.fff} {PriorityName(priority)} {message}";
                File.AppendAllText(_logPath, line + "\n");
                if (_flightWriter is not null && (priority != LogPriority.Info || message.StartsWith("cpu-affinity", StringComparison.Ordinal) || message.StartsWith("warmup:", StringComparison.Ordinal) || message.StartsWith("Hw3D", StringComparison.Ordinal) || message.StartsWith("diag:", StringComparison.Ordinal)))
                {
                    _flightWriter.WriteLine(line);
                    _flightWriter.Flush();
                }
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
