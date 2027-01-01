namespace MetalMax3;

/// <summary>原版电池存档 .sav 与双 CPU 即时快照 .mm3state 使用独立文件。</summary>
internal static class SaveSlots
{
    public const int Count = 8;

    public static string DirectoryOf(string dataFolder) => Path.Combine(dataFolder, "saves", "slots");

    public static string PathOf(string dataFolder, int slot) =>
        Path.Combine(DirectoryOf(dataFolder), $"slot{Math.Clamp(slot, 1, Count)}.sav");

    /// <summary>内存级即时存档文件路径。</summary>
    public static string StatePathOf(string dataFolder, int slot) =>
        Path.Combine(DirectoryOf(dataFolder), $"slot{Math.Clamp(slot, 1, Count)}.mm3state");

    /// <summary>槽位保存模式侧车文件（记录 safe / free，不影响原存档二进制格式）。</summary>
    public static string ModePathOf(string dataFolder, int slot) => StatePathOf(dataFolder, slot) + ".mode";

    /// <summary>读取槽位保存模式：0=未知/旧版存档，1=安全（半即时），2=自由（即时）。</summary>
    public static int ReadSaveMode(string dataFolder, int slot)
    {
        try
        {
            string path = ModePathOf(dataFolder, slot);
            if (!File.Exists(path)) return 0;
            string text = File.ReadAllText(path).Trim();
            if (text.Equals("safe", StringComparison.OrdinalIgnoreCase)) return 1;
            if (text.Equals("free", StringComparison.OrdinalIgnoreCase)) return 2;
        }
        catch
        {
            // Ignore metadata read errors.
        }
        return 0;
    }

    public static bool HasState(string dataFolder, int slot) => File.Exists(StatePathOf(dataFolder, slot));

    /// <summary>槽位缩略图的文件名前缀（每个槽位可能留有多张历史截图，读取时取最新一张）。</summary>
    public static string ScreenshotPathOf(string dataFolder, int slot, long timestamp) =>
        Path.Combine(DirectoryOf(dataFolder), $"slot{Math.Clamp(slot, 1, Count)}_{timestamp}.png");

    /// <summary>查找槽位对应的最新缩略图；没有则返回 null。</summary>
    public static string? FindScreenshotPath(string dataFolder, int slot)
    {
        string dir = DirectoryOf(dataFolder);
        if (!Directory.Exists(dir))
        {
            return null;
        }

        return Directory.EnumerateFiles(dir, $"slot{Math.Clamp(slot, 1, Count)}_*.png")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    /// <summary>删除槽位的全部历史缩略图；用于保存/删除时避免旧图残留。</summary>
    public static void DeleteScreenshots(string dataFolder, int slot)
    {
        string dir = DirectoryOf(dataFolder);
        if (!Directory.Exists(dir))
        {
            return;
        }

        foreach (string path in Directory.EnumerateFiles(dir, $"slot{Math.Clamp(slot, 1, Count)}_*.png"))
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // 缩略图不是核心数据，失败不影响存档本体。
            }
        }
    }

    /// <summary>删除一个槽位的即时存档本体和缩略图。</summary>
    public static bool DeleteState(string dataFolder, int slot, out string message)
    {
        try
        {
            string statePath = StatePathOf(dataFolder, slot);
            if (!File.Exists(statePath))
            {
                DeleteScreenshots(dataFolder, slot);
                message = $"槽位 {slot} 没有即时存档可删除。";
                return false;
            }

            File.Delete(statePath);
            File.Delete(statePath+".extensions.json");
            try { File.Delete(ModePathOf(dataFolder, slot)); } catch { }
            DeleteScreenshots(dataFolder, slot);
            message = $"已删除槽位 {slot} 的即时存档。";
            return true;
        }
        catch (Exception e)
        {
            message = $"删除即时存档失败: {e.Message}";
            return false;
        }
    }

    /// <summary>捕获一份内存级即时存档到指定路径(必须在非 CPU 线程调用,例如宿主主线程)。</summary>
    public static bool SaveStateToPath(string path, out string message)
    {
        try
        {
            if (!LibRecomp.Savestate.Capture(out byte[] snapshot, out string captureMessage))
            {
                message = "即时存档捕获失败: " + captureMessage;
                return false;
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, SaveExtensions.CapturePackage(snapshot));
            message = $"已保存战前即时存档({snapshot.Length / 1024} KB)。";
            return true;
        }
        catch (Exception e)
        {
            message = "即时存档保存失败: " + e.Message;
            return false;
        }
    }

    /// <summary>捕获一份内存级即时存档到槽位(必须在非 CPU 线程调用,例如宿主主线程)。</summary>
    public static bool SaveState(string dataFolder, int slot, out string message, bool allowUnsafe = false)
    {
        try
        {
#if !ANDROID
            const string restricted = "请在地图上可以自由行动时存档。";
            bool isSafe = NativeGame.Service.NativeFieldService.CanSave;
            if (!allowUnsafe && !isSafe) { message = restricted; return false; }
#else
            bool isSafe = true;
#endif
            if (!LibRecomp.Savestate.Capture(out byte[] snapshot, out string captureMessage))
            {
                message = "即时存档捕获失败: " + captureMessage;
                return false;
            }

            Directory.CreateDirectory(DirectoryOf(dataFolder));
#if !ANDROID
            isSafe = NativeGame.Service.NativeFieldService.CanSave;
            if (!allowUnsafe && !isSafe) { message = restricted; return false; }
#endif
            string path = StatePathOf(dataFolder, slot);
#if !ANDROID
            SaveExtensions.Commit(path,snapshot);
#else
            File.WriteAllBytes(path, snapshot);
#endif
            try { File.WriteAllText(ModePathOf(dataFolder, slot), isSafe ? "safe" : "free"); } catch { }
            string modeTag = isSafe ? "安全" : "自由";
            message = $"已保存到槽位 {slot}([{modeTag}] 内存即时存档,{snapshot.Length / 1024} KB)。";
            return true;
        }
        catch (Exception e)
        {
            message = "即时存档保存失败: " + e.Message;
            return false;
        }
    }

    public static bool Exists(string dataFolder, int slot) => File.Exists(PathOf(dataFolder, slot));

    /// <summary>把当前内存中的电池存档刷盘后复制到槽位。</summary>
    public static bool Save(string dataFolder, string gameId, int slot, out string message)
    {
        try
        {
            if (!LibRecomp.Game.FlushSave())
            {
                message = "当前没有可保存的电池存档：需要先在游戏内记忆中心存档。";
                return false;
            }

            string source = LibRecomp.Game.GetSavePath(gameId);
            if (!File.Exists(source))
            {
                message = "找不到 mm3.sav，保存失败。";
                return false;
            }

            Directory.CreateDirectory(DirectoryOf(dataFolder));
            LibRecomp.BackedUpFile.Write(PathOf(dataFolder, slot), File.ReadAllBytes(source));
            message = $"已保存到槽位 {slot}（电池存档：游戏内存档点进度）。";
            return true;
        }
        catch (Exception e)
        {
            message = "保存失败: " + e.Message;
            return false;
        }
    }

    /// <summary>把槽位文件导入为当前电池存档(调用方负责重启游戏生效)。</summary>
    public static bool Load(string dataFolder, string gameId, int slot, out string message)
    {
        try
        {
            string path = PathOf(dataFolder, slot);
            if (!File.Exists(path))
            {
                message = $"槽位 {slot} 还没有存档。";
                return false;
            }

            string info;
#if !MM3_ANDROID
            bool imported = gameId == "mm3"
                ? Experimental.SoldierTrial.ImportSave(path, out info)
                : LibRecomp.Game.ImportSave(path, gameId, out info);
#else
            bool imported = LibRecomp.Game.ImportSave(path, gameId, out info);
#endif
            if (!imported)
            {
                message = "读档失败: " + info;
                return false;
            }

            message = $"已从槽位 {slot} 读档，正在重启游戏…";
            return true;
        }
        catch (Exception e)
        {
            message = "读档失败: " + e.Message;
            return false;
        }
    }
}
