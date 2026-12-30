namespace MetalMax3;

/// <summary>
/// Minimal shim so shared host experimental modules (e.g. TankMenuSwitch) can call GameLogger.Info
/// without pulling desktop-only HostSettings / SDL dependencies into the Android build.
/// </summary>
internal static class GameLogger
{
    /// <summary>Shared host modules (WanMultiplayer) probe this before routing logs through GameLogger.</summary>
    public static bool IsInitialized => true;

    public static void Info(string tag, string message) =>
        MetalMax3.Android.AndroidLog.Info($"[{tag}] {message}");

    public static void Warn(string tag, string message) =>
        MetalMax3.Android.AndroidLog.Warn($"[{tag}] {message}");

    public static void Error(string tag, string message, Exception? ex = null) =>
        MetalMax3.Android.AndroidLog.Error($"[{tag}] {message}", ex);

    public static void Fatal(string tag, string message, Exception? ex = null)
    {
        if (ex is not null)
        {
            MetalMax3.Android.AndroidLog.Error($"[FATAL][{tag}] {message}", ex);
        }
        else
        {
            MetalMax3.Android.AndroidLog.Error($"[FATAL][{tag}] {message}");
        }
    }
}
