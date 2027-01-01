using System.Text.Json;

namespace MetalMax3;

/// <summary>自动存档分层：6 个近期(10分钟) + 2 个小时 + 2 个每日 = 最多 10 个。</summary>
internal enum AutoSaveTier
{
    Recent = 0,
    Hourly = 1,
    Daily = 2,
}

/// <summary>单条自动即时存档元数据（纯数据，便于 PC / Android 共享）。</summary>
internal sealed class AutoSaveEntry
{
    public string Id { get; set; } = string.Empty;
    public AutoSaveTier Tier { get; set; } = AutoSaveTier.Recent;
    public int SaveMode { get; set; } = 1; // 1=安全(半即时), 2=自由(即时)
    public long SavedAtUnix { get; set; }
    public double PlaySeconds { get; set; }
    public string LocalDate { get; set; } = string.Empty;
    public string StateFileName { get; set; } = string.Empty;
    public string? ScreenshotFileName { get; set; }
}

/// <summary>宿主主线程同步捕获后的快照载荷；后续写盘、PNG 编码与轮转均在后台线程完成。</summary>
internal sealed class AutoSaveCapturePayload
{
    public required byte[] PackagedSnapshot { get; init; }
    public bool IsSafe { get; init; }
    public int ShotWidth { get; init; }
    public int ShotHeight { get; init; }
    public byte[]? ShotRgba { get; init; }
}

/// <summary>
/// 跨平台即时存档后台自动保存管理器（不依赖 SDL / Vulkan / RmlUi，供 PC 与后续 Android 复用）。
/// 采用「单触发 + GFS 晋升制」：按累计游玩时间每 N 分钟（默认 10）触发一次捕获；
/// 近期层保留 6 个、小时层保留 2 个、每日层保留 2 个，总量不超过 10 个。
/// </summary>
internal sealed class AutoSaveManager
{
    public const int MaxSlots = 10;
    public const int MaxRecent = 6;
    public const int MaxHourly = 2;
    public const int MaxDaily = 2;
    public const int DefaultIntervalMinutes = 10;

    private const double HourlyPromotionSeconds = 3600.0;
    private const double RetryCooldownSeconds = 5.0;
    private const string IndexFileName = "index.json";

    private sealed class AutoSaveIndex
    {
        public double TotalPlaySeconds { get; set; }
        public List<AutoSaveEntry> Entries { get; set; } = [];
    }

    private readonly string _dataFolder;
    private readonly Action<string, int, int, byte[]>? _writePng;
    private readonly object _gate = new();
    private readonly List<AutoSaveEntry> _entries = [];

    private bool _enabled;
    private int _intervalMinutes;
    private double _totalPlaySeconds;
    private double _elapsedSinceLastSave;
    private bool _pendingSave;
    private double _retryCooldown;
    private bool _writeInFlight;
    private bool _dirty;

    public AutoSaveManager(
        string dataFolder,
        bool enabled = true,
        int intervalMinutes = DefaultIntervalMinutes,
        Action<string, int, int, byte[]>? writePng = null)
    {
        _dataFolder = dataFolder;
        _enabled = enabled;
        _intervalMinutes = Math.Clamp(intervalMinutes, 1, 60);
        _writePng = writePng;
        LoadIndex();
    }

    public bool Enabled
    {
        get { lock (_gate) return _enabled; }
        set
        {
            lock (_gate)
            {
                _enabled = value;
                if (!value)
                {
                    _pendingSave = false;
                    _retryCooldown = 0;
                }
            }
        }
    }

    public int IntervalMinutes
    {
        get { lock (_gate) return _intervalMinutes; }
        set { lock (_gate) _intervalMinutes = Math.Clamp(value, 1, 60); }
    }

    public static string DirectoryOf(string dataFolder) =>
        Path.Combine(dataFolder, "saves", "slots", "auto");

    public static string IndexPathOf(string dataFolder) =>
        Path.Combine(DirectoryOf(dataFolder), IndexFileName);

    public static string GetStatePath(string dataFolder, AutoSaveEntry entry) =>
        Path.Combine(DirectoryOf(dataFolder), entry.StateFileName);

    public static string? GetScreenshotPath(string dataFolder, AutoSaveEntry entry)
    {
        if (string.IsNullOrEmpty(entry.ScreenshotFileName))
        {
            return null;
        }
        string path = Path.Combine(DirectoryOf(dataFolder), entry.ScreenshotFileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>获取当前所有自动存档的副本，严格按时间由近到远排列。</summary>
    public IReadOnlyList<AutoSaveEntry> GetEntries()
    {
        lock (_gate)
        {
            return _entries
                .OrderByDescending(e => e.SavedAtUnix)
                .ThenByDescending(e => e.PlaySeconds)
                .Select(CloneEntry)
                .ToList();
        }
    }

    /// <summary>消费变更标记；主循环据此在 UI 线程安全地刷新列表。</summary>
    public bool ConsumeDirty()
    {
        lock (_gate)
        {
            if (!_dirty) return false;
            _dirty = false;
            return true;
        }
    }

    /// <summary>
    /// 主循环节拍驱动。
    /// <paramref name="canAdvanceTime"/>：是否累计游玩时间（游戏运行中、未暂停、非联机、菜单未打开）。
    /// <paramref name="canCaptureNow"/>：此刻是否允许捕获（例如大世界可自由移动）。
    /// </summary>
    public void Tick(
        double deltaSeconds,
        bool canAdvanceTime,
        bool canCaptureNow,
        Func<AutoSaveCapturePayload?> captureOnHostThread)
    {
        double dt = Math.Clamp(deltaSeconds, 0.0, 2.0);
        bool shouldCapture = false;
        double capturedPlaySeconds = 0.0;

        lock (_gate)
        {
            if (!_enabled)
            {
                return;
            }

            if (_retryCooldown > 0.0)
            {
                _retryCooldown = Math.Max(0.0, _retryCooldown - dt);
            }

            if (canAdvanceTime)
            {
                _totalPlaySeconds += dt;
                _elapsedSinceLastSave += dt;
            }

            if (_elapsedSinceLastSave >= _intervalMinutes * 60.0)
            {
                _pendingSave = true;
            }

            if (_pendingSave && canCaptureNow && !_writeInFlight && _retryCooldown <= 0.0)
            {
                shouldCapture = true;
                capturedPlaySeconds = _totalPlaySeconds;
            }
        }

        if (!shouldCapture)
        {
            return;
        }

        AutoSaveCapturePayload? payload;
        try
        {
            payload = captureOnHostThread();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AUTOSAVE] capture failed: {ex.Message}");
            payload = null;
        }

        if (payload is null || payload.PackagedSnapshot.Length == 0)
        {
            lock (_gate)
            {
                _retryCooldown = RetryCooldownSeconds;
            }
            return;
        }

        lock (_gate)
        {
            _pendingSave = false;
            _elapsedSinceLastSave = 0.0;
            _writeInFlight = true;
        }

        _ = Task.Run(() => CommitPayloadOnWorker(payload, capturedPlaySeconds));
    }

    public bool TryGetStatePath(string id, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(id)) return false;

        lock (_gate)
        {
            AutoSaveEntry? entry = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (entry is null) return false;
            string candidate = GetStatePath(_dataFolder, entry);
            if (!File.Exists(candidate)) return false;
            path = candidate;
            return true;
        }
    }

    public bool DeleteEntry(string id, out string message)
    {
        try
        {
            AutoSaveEntry? removed = null;
            lock (_gate)
            {
                int idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                if (idx < 0)
                {
                    message = "找不到指定的自动存档。";
                    return false;
                }
                removed = _entries[idx];
                _entries.RemoveAt(idx);
                SaveIndexLocked();
                _dirty = true;
            }

            DeleteEntryFiles(removed);
            message = "已删除自动存档。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"删除自动存档失败: {ex.Message}";
            return false;
        }
    }

    /// <summary>把指定自动存档转存到手动槽位（1..SaveSlots.Count），并同步模式标记与缩略图。</summary>
    public bool PromoteToManualSlot(string id, int manualSlot, out string message)
    {
        int slot = Math.Clamp(manualSlot, 1, SaveSlots.Count);
        AutoSaveEntry? copy;
        lock (_gate)
        {
            AutoSaveEntry? found = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            copy = found is null ? null : CloneEntry(found);
        }

        if (copy is null)
        {
            message = "找不到指定的自动存档。";
            return false;
        }

        string srcState = GetStatePath(_dataFolder, copy);
        if (!File.Exists(srcState))
        {
            message = "自动存档文件不存在或已损坏。";
            return false;
        }

        try
        {
            Directory.CreateDirectory(SaveSlots.DirectoryOf(_dataFolder));
            string dstState = SaveSlots.StatePathOf(_dataFolder, slot);
            AtomicCopy(srcState, dstState);

            string srcExt = srcState + ".extensions.json";
            string dstExt = dstState + ".extensions.json";
            if (File.Exists(srcExt))
            {
                AtomicCopy(srcExt, dstExt);
            }
            else if (File.Exists(dstExt))
            {
                File.Delete(dstExt);
            }

            string dstMode = SaveSlots.ModePathOf(_dataFolder, slot);
            string modeText = copy.SaveMode == 2 ? "free" : "safe";
            AtomicWriteAllBytes(dstMode, System.Text.Encoding.UTF8.GetBytes(modeText));

            SaveSlots.DeleteScreenshots(_dataFolder, slot);
            string? srcShot = GetScreenshotPath(_dataFolder, copy);
            if (!string.IsNullOrEmpty(srcShot))
            {
                string dstShot = SaveSlots.ScreenshotPathOf(_dataFolder, slot, DateTime.UtcNow.Ticks);
                AtomicCopy(srcShot, dstShot);
            }

            message = $"已转存到手动槽位 {slot}。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"转存到手动槽位失败: {ex.Message}";
            return false;
        }
    }

    private void CommitPayloadOnWorker(AutoSaveCapturePayload payload, double playSeconds)
    {
        try
        {
            string dir = DirectoryOf(_dataFolder);
            Directory.CreateDirectory(dir);

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            DateTime nowLocal = nowUtc.LocalDateTime;
            string id = nowUtc.ToString("yyyyMMdd_HHmmss_fff");
            string stateFileName = $"auto_{id}.mm3state";
            string statePath = Path.Combine(dir, stateFileName);
            string modePath = statePath + ".mode";

            AtomicWriteAllBytes(statePath, payload.PackagedSnapshot);
            AtomicWriteAllBytes(modePath, System.Text.Encoding.UTF8.GetBytes(payload.IsSafe ? "safe" : "free"));

            string? shotFileName = null;
            if (_writePng is not null && payload.ShotRgba is not null && payload.ShotWidth > 0 && payload.ShotHeight > 0)
            {
                try
                {
                    string file = $"auto_{id}.png";
                    string shotPath = Path.Combine(dir, file);
                    _writePng(shotPath, payload.ShotWidth, payload.ShotHeight, payload.ShotRgba);
                    shotFileName = file;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[AUTOSAVE] screenshot write failed: {ex.Message}");
                }
            }

            var entry = new AutoSaveEntry
            {
                Id = id,
                Tier = AutoSaveTier.Recent,
                SaveMode = payload.IsSafe ? 1 : 2,
                SavedAtUnix = nowUtc.ToUnixTimeSeconds(),
                PlaySeconds = playSeconds,
                LocalDate = nowLocal.ToString("yyyy-MM-dd"),
                StateFileName = stateFileName,
                ScreenshotFileName = shotFileName,
            };

            List<AutoSaveEntry> toDelete;
            lock (_gate)
            {
                _entries.Add(entry);
                toDelete = ApplyRotationLocked();
                SortEntriesLocked();
                SaveIndexLocked();
                _dirty = true;
            }

            foreach (AutoSaveEntry victim in toDelete)
            {
                DeleteEntryFiles(victim);
            }

            Console.Error.WriteLine($"[AUTOSAVE] saved id={entry.Id} mode={(entry.SaveMode == 1 ? "safe" : "free")} bytes={payload.PackagedSnapshot.Length}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AUTOSAVE] worker commit failed: {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _writeInFlight = false;
            }
        }
    }

    /// <summary>
    /// GFS 晋升轮转：
    /// - 近期层最多 6 个
    /// - 超出时取出最旧的近期档，若满足每日跨天则晋升每日层（最多 2 个）
    /// - 否则若满足累计游玩时间距上一小时档 ≥ 1 小时则晋升小时层（最多 2 个）
    /// - 否则直接淘汰删除
    /// </summary>
    private List<AutoSaveEntry> ApplyRotationLocked()
    {
        var evicted = new List<AutoSaveEntry>();

        while (true)
        {
            var recent = _entries
                .Where(e => e.Tier == AutoSaveTier.Recent)
                .OrderBy(e => e.SavedAtUnix)
                .ThenBy(e => e.PlaySeconds)
                .ToList();

            if (recent.Count <= MaxRecent)
            {
                break;
            }

            AutoSaveEntry candidate = recent[0];
            bool hasSameDayDaily = _entries.Any(e =>
                e.Tier == AutoSaveTier.Daily &&
                string.Equals(e.LocalDate, candidate.LocalDate, StringComparison.Ordinal));

            if (!hasSameDayDaily)
            {
                candidate.Tier = AutoSaveTier.Daily;
                TrimTierLocked(AutoSaveTier.Daily, MaxDaily, evicted);
                continue;
            }

            var hourly = _entries
                .Where(e => e.Tier == AutoSaveTier.Hourly)
                .OrderByDescending(e => e.PlaySeconds)
                .ThenByDescending(e => e.SavedAtUnix)
                .ToList();

            bool qualifyHourly = hourly.Count == 0 ||
                (candidate.PlaySeconds - hourly[0].PlaySeconds >= HourlyPromotionSeconds);

            if (qualifyHourly)
            {
                candidate.Tier = AutoSaveTier.Hourly;
                TrimTierLocked(AutoSaveTier.Hourly, MaxHourly, evicted);
                continue;
            }

            _entries.Remove(candidate);
            evicted.Add(candidate);
        }

        // 硬上限兜底：索引异常时裁到 10 个以内。
        if (_entries.Count > MaxSlots)
        {
            var overflow = _entries
                .OrderByDescending(e => e.SavedAtUnix)
                .ThenByDescending(e => e.PlaySeconds)
                .Skip(MaxSlots)
                .ToList();
            foreach (AutoSaveEntry victim in overflow)
            {
                _entries.Remove(victim);
                evicted.Add(victim);
            }
        }

        return evicted;
    }

    private void TrimTierLocked(AutoSaveTier tier, int maxCount, List<AutoSaveEntry> evicted)
    {
        var list = _entries
            .Where(e => e.Tier == tier)
            .OrderBy(e => e.SavedAtUnix)
            .ThenBy(e => e.PlaySeconds)
            .ToList();

        while (list.Count > maxCount)
        {
            AutoSaveEntry oldest = list[0];
            list.RemoveAt(0);
            _entries.Remove(oldest);
            evicted.Add(oldest);
        }
    }

    private void SortEntriesLocked()
    {
        _entries.Sort((a, b) =>
        {
            int cmp = b.SavedAtUnix.CompareTo(a.SavedAtUnix);
            return cmp != 0 ? cmp : b.PlaySeconds.CompareTo(a.PlaySeconds);
        });
    }

    private void LoadIndex()
    {
        try
        {
            string path = IndexPathOf(_dataFolder);
            if (!File.Exists(path)) return;

            string json = File.ReadAllText(path);
            AutoSaveIndex? index = JsonSerializer.Deserialize<AutoSaveIndex>(json);
            if (index is null) return;

            lock (_gate)
            {
                _totalPlaySeconds = Math.Max(0.0, index.TotalPlaySeconds);
                _entries.Clear();
                if (index.Entries is not null)
                {
                    foreach (AutoSaveEntry entry in index.Entries)
                    {
                        if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.StateFileName))
                            continue;
                        if (!File.Exists(GetStatePath(_dataFolder, entry)))
                            continue;
                        _entries.Add(entry);
                    }
                }
                SortEntriesLocked();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AUTOSAVE] load index failed: {ex.Message}");
        }
    }

    private void SaveIndexLocked()
    {
        string dir = DirectoryOf(_dataFolder);
        Directory.CreateDirectory(dir);
        var index = new AutoSaveIndex
        {
            TotalPlaySeconds = _totalPlaySeconds,
            Entries = _entries.Select(CloneEntry).ToList(),
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(index, new JsonSerializerOptions { WriteIndented = true });
        AtomicWriteAllBytes(IndexPathOf(_dataFolder), bytes);
    }

    private void DeleteEntryFiles(AutoSaveEntry entry)
    {
        TryDeleteFile(GetStatePath(_dataFolder, entry));
        TryDeleteFile(GetStatePath(_dataFolder, entry) + ".extensions.json");
        TryDeleteFile(GetStatePath(_dataFolder, entry) + ".mode");
        if (!string.IsNullOrEmpty(entry.ScreenshotFileName))
        {
            TryDeleteFile(Path.Combine(DirectoryOf(_dataFolder), entry.ScreenshotFileName));
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }

    private static void AtomicWriteAllBytes(string targetPath, byte[] bytes)
    {
        string tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmp);
        }
    }

    private static void AtomicCopy(string sourcePath, string targetPath)
    {
        string tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(sourcePath, tmp, overwrite: true);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tmp);
        }
    }

    private static AutoSaveEntry CloneEntry(AutoSaveEntry e) => new()
    {
        Id = e.Id,
        Tier = e.Tier,
        SaveMode = e.SaveMode,
        SavedAtUnix = e.SavedAtUnix,
        PlaySeconds = e.PlaySeconds,
        LocalDate = e.LocalDate,
        StateFileName = e.StateFileName,
        ScreenshotFileName = e.ScreenshotFileName,
    };
}
