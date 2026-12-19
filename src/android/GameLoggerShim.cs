namespace MetalMax3;

/// <summary>
/// Minimal shim so shared host experimental modules (e.g. TankMenuSwitch) can call GameLogger.Info
/// without pulling desktop-only HostSettings / SDL dependencies into the Android build.
/// </summary>
internal static class GameLogger
{
    public static void Info(string tag, string message) =>
        MetalMax3.Android.AndroidLog.Info($"[{tag}] {message}");
}
