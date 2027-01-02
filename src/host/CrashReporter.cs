using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MetalMax3;

/// <summary>
/// Active session sentinel persisted to <c>&lt;logDir&gt;/session_active.json</c>.
/// Removed only on a clean shutdown; if still present on the next startup, the previous session exited abnormally.
/// </summary>
internal sealed class SessionSentinel
{
    public string SessionId { get; set; } = "";
    public int Pid { get; set; }
    public string Platform { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public DateTimeOffset StartedAtUtc { get; set; }
    public string LogPath { get; set; } = "";
    public string? SecondaryLogPath { get; set; }
    public string? DumpPath { get; set; }
    public bool FatalRecorded { get; set; }
    public string? FatalSummary { get; set; }
    public bool CleanBackground { get; set; }
}

/// <summary>
/// Packaged crash report ready to be shown, opened in Explorer, or shared via Android's share sheet.
/// </summary>
internal sealed class CrashReportBundle
{
    public string SessionId { get; init; } = "";
    public string ZipPath { get; init; } = "";
    public string DisplayPath { get; init; } = "";
    public string ReasonSummary { get; init; } = "";
    public bool HasDumpOrTrace { get; init; }
    public DateTimeOffset StartedAtLocal { get; init; }
}

/// <summary>
/// Platform-neutral crash detection, log redaction, and crash bundle packaging shared by Windows and Android hosts.
/// All I/O operations are best-effort and swallow exceptions so crash reporting never blocks game startup or exit.
/// </summary>
internal static class CrashReporter
{
    public const string SentinelFileName = "session_active.json";
    public const string CrashesDirName = "crashes";
    public const int MaxRetainedCrashBundles = 5;

    private const long MaxLogBytesPerFile = 2L * 1024 * 1024;
    private const long MaxDumpBytes = 32L * 1024 * 1024;
    private const int MaxFatalSummaryChars = 500;

    private static readonly object s_sentinelLock = new();

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly Regex s_userPathRegex = new(
        @"(?i)([A-Z]:\\Users\\|/Users/|/home/)([^\\/\r\n\t""']+)",
        RegexOptions.Compiled);

    private static string? s_cachedVersion;

    /// <summary>
    /// Returns the application version from <see cref="AssemblyInformationalVersionAttribute"/>,
    /// falling back to the assembly version or <c>"2.0.0"</c>.
    /// </summary>
    public static string GetAppVersion()
    {
        if (s_cachedVersion is not null)
        {
            return s_cachedVersion;
        }

        try
        {
            Assembly? asm = Assembly.GetEntryAssembly() ?? typeof(CrashReporter).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                s_cachedVersion = info.Trim();
                return s_cachedVersion;
            }

            Version? ver = asm.GetName().Version;
            if (ver is not null)
            {
                s_cachedVersion = ver.ToString(3);
                return s_cachedVersion;
            }
        }
        catch
        {
            // Fall through to default.
        }

        s_cachedVersion = "2.1.0";
        return s_cachedVersion;
    }

    /// <summary>
    /// Redacts user profile directories and usernames from log text before packaging or displaying.
    /// </summary>
    public static string SanitizeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string result = text;
        try
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                result = result.Replace(userProfile, "<USER_PROFILE>", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // Ignore profile lookup failures on restricted environments.
        }

        try
        {
            result = s_userPathRegex.Replace(result, "$1<USER>");
        }
        catch
        {
            // Ignore regex failures.
        }

        return result;
    }

    /// <summary>
    /// Reads and immediately deletes the previous <c>session_active.json</c> sentinel so the same crash
    /// can never trigger repeated prompts across subsequent launches.
    /// </summary>
    public static SessionSentinel? ConsumePreviousSentinel(string logDir)
    {
        if (string.IsNullOrWhiteSpace(logDir))
        {
            return null;
        }

        string sentinelPath = Path.Combine(logDir, SentinelFileName);
        lock (s_sentinelLock)
        {
            if (!File.Exists(sentinelPath))
            {
                return null;
            }

            SessionSentinel? sentinel = null;
            try
            {
                string json = File.ReadAllText(sentinelPath, Encoding.UTF8);
                sentinel = JsonSerializer.Deserialize<SessionSentinel>(json, s_jsonOptions);
            }
            catch
            {
                sentinel = null;
            }
            finally
            {
                SafeDeleteFile(sentinelPath);
            }

            return sentinel;
        }
    }

    /// <summary>
    /// Writes the active session sentinel atomically via a temp file + move.
    /// </summary>
    public static void WriteActiveSentinel(string logDir, SessionSentinel sentinel)
    {
        if (string.IsNullOrWhiteSpace(logDir) || sentinel is null)
        {
            return;
        }

        lock (s_sentinelLock)
        {
            WriteSentinelAtomicLocked(logDir, sentinel);
        }
    }

    /// <summary>
    /// Marks the active sentinel as having recorded a fatal crash along with a truncated summary.
    /// </summary>
    public static void MarkFatal(string logDir, string summary)
    {
        if (string.IsNullOrWhiteSpace(logDir))
        {
            return;
        }

        string truncated = string.IsNullOrWhiteSpace(summary)
            ? "Fatal error"
            : summary.Trim();
        if (truncated.Length > MaxFatalSummaryChars)
        {
            truncated = truncated[..MaxFatalSummaryChars];
        }

        lock (s_sentinelLock)
        {
            SessionSentinel? sentinel = ReadSentinelLocked(logDir);
            if (sentinel is null)
            {
                return;
            }

            sentinel.FatalRecorded = true;
            sentinel.FatalSummary = truncated;
            WriteSentinelAtomicLocked(logDir, sentinel);
        }
    }

    /// <summary>
    /// Updates the <see cref="SessionSentinel.CleanBackground"/> flag (used by Android pause/resume lifecycle).
    /// </summary>
    public static void MarkCleanBackground(string logDir, bool isBackground)
    {
        if (string.IsNullOrWhiteSpace(logDir))
        {
            return;
        }

        lock (s_sentinelLock)
        {
            SessionSentinel? sentinel = ReadSentinelLocked(logDir);
            if (sentinel is null || sentinel.CleanBackground == isBackground)
            {
                return;
            }

            sentinel.CleanBackground = isBackground;
            WriteSentinelAtomicLocked(logDir, sentinel);
        }
    }

    /// <summary>
    /// Deletes the active sentinel and any unused/zero-byte pending dump file on a clean shutdown.
    /// </summary>
    public static void ClearActiveSentinel(string logDir)
    {
        if (string.IsNullOrWhiteSpace(logDir))
        {
            return;
        }

        lock (s_sentinelLock)
        {
            SessionSentinel? sentinel = ReadSentinelLocked(logDir);
            SafeDeleteFile(Path.Combine(logDir, SentinelFileName));
            if (sentinel is not null && !string.IsNullOrWhiteSpace(sentinel.DumpPath))
            {
                try
                {
                    var info = new FileInfo(sentinel.DumpPath);
                    if (info.Exists && info.Length == 0)
                    {
                        info.Delete();
                    }
                    else if (info.Exists && Path.GetFileName(sentinel.DumpPath).StartsWith("pending_", StringComparison.OrdinalIgnoreCase))
                    {
                        info.Delete();
                    }
                }
                catch
                {
                    // Ignore cleanup failures.
                }
            }
        }
    }

    /// <summary>
    /// Packages the previous abnormal session's logs, summary JSON, optional native trace, and optional minidump
    /// into <c>&lt;logDir&gt;/crashes/mm3_crash_&lt;SessionId&gt;.zip</c>.
    /// </summary>
    public static CrashReportBundle PackageCrashBundle(
        string logDir,
        SessionSentinel previous,
        string? extraReasonSummary = null,
        string? nativeTraceText = null,
        string? extraDumpPath = null,
        string? copyToDir = null)
    {
        string crashesDir = Path.Combine(logDir, CrashesDirName);
        Directory.CreateDirectory(crashesDir);
        CleanupOldCrashBundles(crashesDir);

        string safeSessionId = SanitizeFileNameSegment(
            string.IsNullOrWhiteSpace(previous.SessionId)
                ? DateTime.UtcNow.ToString("yyyyMMdd_HHmmss")
                : previous.SessionId);
        string zipPath = Path.Combine(crashesDir, $"mm3_crash_{safeSessionId}.zip");

        string reasonSummary = BuildReasonSummary(previous, extraReasonSummary);
        bool hasDumpOrTrace = false;

        string? dumpCandidate = !string.IsNullOrWhiteSpace(extraDumpPath)
            ? extraDumpPath
            : previous.DumpPath;

        using (var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            // 1. Summary JSON
            var summaryObj = new
            {
                sessionId = previous.SessionId,
                pid = previous.Pid,
                platform = previous.Platform,
                appVersion = previous.AppVersion,
                startedAtUtc = previous.StartedAtUtc,
                fatalRecorded = previous.FatalRecorded,
                fatalSummary = previous.FatalSummary,
                cleanBackground = previous.CleanBackground,
                reasonSummary,
                packagedAtUtc = DateTimeOffset.UtcNow,
                osDescription = RuntimeInformation.OSDescription,
                osArchitecture = RuntimeInformation.OSArchitecture.ToString(),
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                frameworkDescription = RuntimeInformation.FrameworkDescription,
            };
            WriteTextEntry(zip, "crash_summary.json", JsonSerializer.Serialize(summaryObj, s_jsonOptions));

            // 2. Primary log (last 2 MB, sanitized)
            if (!string.IsNullOrWhiteSpace(previous.LogPath) && File.Exists(previous.LogPath))
            {
                string entryName = SanitizeFileNameSegment(Path.GetFileName(previous.LogPath));
                if (string.IsNullOrWhiteSpace(entryName))
                {
                    entryName = "primary.log";
                }

                string content = ReadTailUtf8(previous.LogPath, MaxLogBytesPerFile);
                WriteTextEntry(zip, entryName, SanitizeText(content));
            }

            // 3. Secondary log (last 2 MB, sanitized)
            if (!string.IsNullOrWhiteSpace(previous.SecondaryLogPath) && File.Exists(previous.SecondaryLogPath))
            {
                string entryName = SanitizeFileNameSegment(Path.GetFileName(previous.SecondaryLogPath));
                if (string.IsNullOrWhiteSpace(entryName))
                {
                    entryName = "secondary.log";
                }

                string content = ReadTailUtf8(previous.SecondaryLogPath, MaxLogBytesPerFile);
                WriteTextEntry(zip, entryName, SanitizeText(content));
            }

            // 4. Optional native trace (Android HistoricalProcessExitReasons trace stream)
            if (!string.IsNullOrWhiteSpace(nativeTraceText))
            {
                WriteTextEntry(zip, "native_trace.txt", SanitizeText(nativeTraceText));
                hasDumpOrTrace = true;
            }

            // 5. Optional Windows minidump
            if (!string.IsNullOrWhiteSpace(dumpCandidate) && File.Exists(dumpCandidate))
            {
                try
                {
                    var dumpInfo = new FileInfo(dumpCandidate);
                    if (dumpInfo.Length > 0 && dumpInfo.Length <= MaxDumpBytes)
                    {
                        var entry = zip.CreateEntry("crash.dmp", CompressionLevel.Optimal);
                        using (var entryStream = entry.Open())
                        using (var dumpStream = new FileStream(dumpCandidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            dumpStream.CopyTo(entryStream);
                        }

                        hasDumpOrTrace = true;
                    }
                }
                catch
                {
                    // Skip unreadable dump rather than failing the whole bundle.
                }
            }
        }

        // Clean up temporary pending_*.dmp after packaging.
        if (!string.IsNullOrWhiteSpace(previous.DumpPath) &&
            Path.GetFileName(previous.DumpPath).StartsWith("pending_", StringComparison.OrdinalIgnoreCase))
        {
            SafeDeleteFile(previous.DumpPath);
        }

        string displayPath = zipPath;
        if (!string.IsNullOrWhiteSpace(copyToDir))
        {
            try
            {
                Directory.CreateDirectory(copyToDir);
                string copyPath = Path.Combine(copyToDir, Path.GetFileName(zipPath));
                File.Copy(zipPath, copyPath, overwrite: true);
                displayPath = copyPath;
            }
            catch
            {
                displayPath = zipPath;
            }
        }

        return new CrashReportBundle
        {
            SessionId = previous.SessionId,
            ZipPath = zipPath,
            DisplayPath = displayPath,
            ReasonSummary = reasonSummary,
            HasDumpOrTrace = hasDumpOrTrace,
            StartedAtLocal = previous.StartedAtUtc.ToLocalTime(),
        };
    }

    private static string BuildReasonSummary(SessionSentinel previous, string? extraReasonSummary)
    {
        if (!string.IsNullOrWhiteSpace(extraReasonSummary))
        {
            return extraReasonSummary.Trim();
        }

        if (previous.FatalRecorded && !string.IsNullOrWhiteSpace(previous.FatalSummary))
        {
            return previous.FatalSummary.Trim();
        }

        return "上次运行未正常退出（可能发生原生崩溃、驱动异常或被系统强制结束）";
    }

    private static SessionSentinel? ReadSentinelLocked(string logDir)
    {
        try
        {
            string sentinelPath = Path.Combine(logDir, SentinelFileName);
            if (!File.Exists(sentinelPath))
            {
                return null;
            }

            string json = File.ReadAllText(sentinelPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<SessionSentinel>(json, s_jsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteSentinelAtomicLocked(string logDir, SessionSentinel sentinel)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            string sentinelPath = Path.Combine(logDir, SentinelFileName);
            string tmpPath = sentinelPath + ".tmp";
            string json = JsonSerializer.Serialize(sentinel, s_jsonOptions);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, sentinelPath, overwrite: true);
        }
        catch
        {
            // Ignore sentinel persistence failures.
        }
    }

    private static void CleanupOldCrashBundles(string crashesDir)
    {
        try
        {
            int keepBeforeNew = Math.Max(0, MaxRetainedCrashBundles - 1);
            var files = new DirectoryInfo(crashesDir).GetFiles("mm3_crash_*.zip");
            if (files.Length <= keepBeforeNew)
            {
                return;
            }

            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = keepBeforeNew; i < files.Length; i++)
            {
                SafeDeleteFile(files[i].FullName);
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static void WriteTextEntry(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(text);
    }

    private static string ReadTailUtf8(string filePath, long maxBytes)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long length = fs.Length;
            bool truncated = false;
            if (length > maxBytes)
            {
                fs.Seek(length - maxBytes, SeekOrigin.Begin);
                truncated = true;
            }

            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string content = reader.ReadToEnd();
            if (truncated)
            {
                return "[... earlier log content truncated to keep last 2 MB ...]\n" + content;
            }

            return content;
        }
        catch (Exception ex)
        {
            return $"[failed to read log file: {ex.GetType().Name}: {ex.Message}]";
        }
    }

    private static string SanitizeFileNameSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        return sb.ToString();
    }

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore delete failures.
        }
    }
}
