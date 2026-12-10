using Android.Content;

namespace MetalMax3.Android;

/// <summary>
/// Android private-storage roots (plan §8.1). Everything the app writes lives under
/// <c>Context.FilesDir</c> / <c>Context.CacheDir</c>; nothing is hard-coded to a desktop path.
/// </summary>
internal static class AndroidPaths
{
    public static string DataDir { get; private set; } = "";
    public static string CacheDir { get; private set; } = "";
    public static string LogDir { get; private set; } = "";

    public static string RomDir => Path.Combine(DataDir, "rom");
    public static string SavesDir => Path.Combine(DataDir, "saves");
    public static string SettingsPath => Path.Combine(DataDir, "settings.ini");

    /// <summary>Where an imported ROM copy is kept. Named after the game id, like the desktop host.</summary>
    public static string StoredRomPath => Path.Combine(RomDir, "mm3.nds");

    public static void Initialize(Context context)
    {
        DataDir = context.FilesDir?.AbsolutePath
                  ?? throw new InvalidOperationException("FilesDir is unavailable.");
        CacheDir = context.CacheDir?.AbsolutePath ?? DataDir;
        LogDir = Path.Combine(DataDir, "logs");

        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(RomDir);
        Directory.CreateDirectory(SavesDir);
    }
}
