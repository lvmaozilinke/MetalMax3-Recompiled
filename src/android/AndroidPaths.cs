using Android.Content;

namespace MetalMax3.Android;

/// <summary>
/// Android storage roots.
/// - <see cref="DataDir"/> (<c>Context.FilesDir</c>): internal app-private assets (ROM copy, pipeline cache, texturepack, logs).
/// - <see cref="UserDir"/> (<c>GetExternalFilesDir(null)/user</c>, falling back to <c>FilesDir/user</c>):
///   unified player-data root matching PC's <c>user/</c> folder (all saves, save states, auto-saves, settings, cheats, roguelike).
///   Survives overwrite-install upgrades with zero extra runtime permissions and is visible in file managers / USB.
/// </summary>
internal static class AndroidPaths
{
    public static string DataDir { get; private set; } = "";
    public static string UserDir { get; private set; } = "";
    public static string CacheDir { get; private set; } = "";
    public static string LogDir { get; private set; } = "";

    public static string RomDir => Path.Combine(DataDir, "rom");
    public static string SavesDir => Path.Combine(UserDir, "saves");
    public static string SettingsPath => Path.Combine(UserDir, "android.ini");
    public static string DesktopSettingsPath => Path.Combine(UserDir, "settings.ini");

    /// <summary>Where an imported ROM copy is kept. Named after the game id, like the desktop host.</summary>
    public static string StoredRomPath => Path.Combine(RomDir, "mm3.nds");

    private const string MigrationMarker = ".migrated_user_v1";

    public static void Initialize(Context context)
    {
        DataDir = context.FilesDir?.AbsolutePath
                  ?? throw new InvalidOperationException("FilesDir is unavailable.");
        CacheDir = context.CacheDir?.AbsolutePath ?? DataDir;
        LogDir = Path.Combine(DataDir, "logs");

        string? extRoot = context.GetExternalFilesDir(null)?.AbsolutePath;
        UserDir = Path.Combine(!string.IsNullOrWhiteSpace(extRoot) ? extRoot : DataDir, "user");

        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(UserDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(RomDir);
        Directory.CreateDirectory(SavesDir);

        MigrateLegacyData(DataDir, extRoot, UserDir);
    }

    /// <summary>
    /// Non-destructive one-time migration from legacy <c>FilesDir</c> (and optional <c>externalFilesDir</c> root)
    /// into the unified <c>user/</c> folder. Never deletes source files so downgrades/recovery remain safe.
    /// </summary>
    private static void MigrateLegacyData(string legacyInternal, string? legacyExternal, string userDir)
    {
        string markerPath = Path.Combine(userDir, MigrationMarker);
        if (File.Exists(markerPath))
        {
            return;
        }

        int copied = 0;
        copied += CopyFromRoot(legacyInternal, userDir);
        if (!string.IsNullOrWhiteSpace(legacyExternal)
            && !string.Equals(legacyExternal, legacyInternal, StringComparison.OrdinalIgnoreCase))
        {
            copied += CopyFromRoot(legacyExternal, userDir);
        }

        try
        {
            File.WriteAllText(markerPath, $"migrated={DateTimeOffset.Now:O} files={copied}\n");
        }
        catch
        {
        }

        AndroidLog.Info($"paths: userDir={userDir} (migrated {copied} legacy file(s) from {legacyInternal})");
    }

    private static int CopyFromRoot(string srcRoot, string dstRoot)
    {
        int count = 0;
        string[] singleFiles = ["android.ini", "settings.ini", "overlay_layouts.txt", "difficulty.json"];
        foreach (string name in singleFiles)
        {
            string src = Path.Combine(srcRoot, name);
            string dst = Path.Combine(dstRoot, name);
            if (CopyIfMissing(src, dst)) count++;
        }

        string[] dirs = ["saves", "cheats", "roguelike"];
        foreach (string dir in dirs)
        {
            string srcDir = Path.Combine(srcRoot, dir);
            string dstDir = Path.Combine(dstRoot, dir);
            if (Directory.Exists(srcDir)
                && !string.Equals(Path.GetFullPath(srcDir), Path.GetFullPath(dstDir), StringComparison.OrdinalIgnoreCase))
            {
                count += CopyDirectoryIfMissing(srcDir, dstDir);
            }
        }
        return count;
    }

    private static bool CopyIfMissing(string src, string dst)
    {
        try
        {
            if (!File.Exists(src) || File.Exists(dst)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: false);
            return true;
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"paths: migrate copy failed {src} -> {dst}: {ex.Message}");
            return false;
        }
    }

    private static int CopyDirectoryIfMissing(string srcDir, string dstDir)
    {
        int count = 0;
        try
        {
            Directory.CreateDirectory(dstDir);
            foreach (string file in Directory.EnumerateFiles(srcDir))
            {
                string dst = Path.Combine(dstDir, Path.GetFileName(file));
                if (CopyIfMissing(file, dst)) count++;
            }
            foreach (string sub in Directory.EnumerateDirectories(srcDir))
            {
                string name = Path.GetFileName(sub);
                // Avoid recursing into user/ itself if UserDir fell back to DataDir/user.
                if (string.Equals(Path.GetFullPath(sub), Path.GetFullPath(UserDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                count += CopyDirectoryIfMissing(sub, Path.Combine(dstDir, name));
            }
        }
        catch (Exception ex)
        {
            AndroidLog.Warn($"paths: migrate dir failed {srcDir} -> {dstDir}: {ex.Message}");
        }
        return count;
    }
}
