using System.Buffers.Binary;
using System.Text;

namespace MetalMax3.Roguelike;

/// <summary>
/// 运行期直读可选本地 MM2R ROM（不随仓库分发任何 PNG/解包素材/ROM）。
/// 通过解析 NDS NitroFS（FNT/FAT）与 Crea-Tech `pack_data.pak` 封包，
/// 为肉鸽角色扩展、战车/敌人后续挂载提供统一的零复制/按需读取入口。
/// </summary>
internal static class Mm2rRomAssetProvider
{
    private readonly record struct FileRange(uint Offset, uint End)
    {
        public int Size => End >= Offset ? checked((int)(End - Offset)) : 0;
    }

    internal sealed record InventorySummary(
        bool Available,
        string? RomPath,
        int FileCount,
        int DirCount,
        int CharMembers,
        int TankMembers,
        int BattlePcDirs,
        int BattleEnemyDirs,
        int XlsMembers,
        string Status);

    private static readonly object s_lock = new();
    private static bool s_probed;
    private static string? s_romPath;
    private static Dictionary<string, FileRange>? s_files;
    private static List<string>? s_dirs;
    private static InventorySummary? s_summary;

    internal static InventorySummary GetSummary()
    {
        lock (s_lock)
        {
            EnsureProbedLocked();
            return s_summary!;
        }
    }

    internal static bool IsAvailable => GetSummary().Available;

    internal static void ResetCache()
    {
        lock (s_lock)
        {
            s_probed = false;
            s_romPath = null;
            s_files = null;
            s_dirs = null;
            s_summary = null;
        }
    }

    /// <summary>显式绑定某个 MM2R ROM 路径（主要用于测试或自定义配置）。</summary>
    internal static InventorySummary ProbePath(string? romPath)
    {
        lock (s_lock)
        {
            s_probed = true;
            s_romPath = null;
            s_files = null;
            s_dirs = null;
            if (string.IsNullOrWhiteSpace(romPath) || !File.Exists(romPath))
            {
                s_summary = EmptySummary("未检测到可选 mm2r.nds（放入 data/mm2r.nds 即可直读 2R 资产）");
                return s_summary;
            }
            return LoadIndexLocked(romPath);
        }
    }

    private static InventorySummary EmptySummary(string status) =>
        new(false, null, 0, 0, 0, 0, 0, 0, 0, status);

    private static void EnsureProbedLocked()
    {
        if (s_probed) return;
        s_probed = true;

        foreach (string candidate in CandidatePaths())
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate)) continue;
            var summary = LoadIndexLocked(candidate);
            if (summary.Available) return;
        }

        s_summary = EmptySummary("未检测到可选 mm2r.nds（放入 data/mm2r.nds 即可直读 2R 资产）");
    }

    private static IEnumerable<string> CandidatePaths()
    {
        string? env = Environment.GetEnvironmentVariable("MM3_MM2R_ROM");
        if (!string.IsNullOrWhiteSpace(env)) yield return env;

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "data", "mm2r.nds");
        yield return Path.Combine(baseDir, "user", "mm2r.nds");
        yield return Path.Combine(baseDir, "rom", "mm2r.nds");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "data", "mm2r.nds");
        yield return Path.Combine(Directory.GetCurrentDirectory(), "rom", "mm2r.nds");
    }

    private static InventorySummary LoadIndexLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 0x100)
                return s_summary = EmptySummary($"mm2r.nds 文件过小：{Path.GetFileName(path)}");

            Span<byte> hdr = stackalloc byte[0x10];
            fs.Position = 0x40;
            fs.ReadExactly(hdr);
            uint fntOff = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
            uint fntSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            uint fatOff = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
            uint fatSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr[12..16]);

            if (fntOff + fntSize > fs.Length || fatOff + fatSize > fs.Length || fntSize < 8 || fatSize < 8)
                return s_summary = EmptySummary($"mm2r.nds NitroFS 头越界：{Path.GetFileName(path)}");

            byte[] fnt = new byte[fntSize];
            fs.Position = fntOff;
            fs.ReadExactly(fnt);

            byte[] fat = new byte[fatSize];
            fs.Position = fatOff;
            fs.ReadExactly(fat);

            var (dirs, files) = ParseNitroFs(fnt, fat);
            int charMembers = GetPakMemberCountInternal(fs, files, "Char/pack_data.pak");
            int tankMembers = GetPakMemberCountInternal(fs, files, "Tank/pack_data.pak");
            int xlsMembers = GetPakMemberCountInternal(fs, files, "xls/data/pack_data.pak");
            int pcDirs = CountImmediateSubdirs(dirs, "Battle/PC/");
            int enemyDirs = CountImmediateSubdirs(dirs, "Battle/enemy/");

            s_romPath = path;
            s_dirs = dirs;
            s_files = files;
            s_summary = new InventorySummary(
                Available: true,
                RomPath: path,
                FileCount: files.Count,
                DirCount: dirs.Count,
                CharMembers: charMembers,
                TankMembers: tankMembers,
                BattlePcDirs: pcDirs,
                BattleEnemyDirs: enemyDirs,
                XlsMembers: xlsMembers,
                Status: $"已挂载 2R ROM：{Path.GetFileName(path)}（Char {charMembers} / Tank {tankMembers} / 战斗角色 {pcDirs} / 敌人 {enemyDirs}）");
            return s_summary;
        }
        catch (Exception ex)
        {
            return s_summary = EmptySummary($"读取 mm2r.nds 失败：{ex.Message}");
        }
    }

    internal static bool TryReadFile(string nitroPath, out byte[] data)
    {
        data = [];
        lock (s_lock)
        {
            EnsureProbedLocked();
            if (s_romPath == null || s_files == null || !s_files.TryGetValue(nitroPath, out var range))
                return false;
            if (range.Size <= 0) return false;
            try
            {
                using var fs = new FileStream(s_romPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (range.End > fs.Length) return false;
                fs.Position = range.Offset;
                data = new byte[range.Size];
                fs.ReadExactly(data);
                return true;
            }
            catch
            {
                data = [];
                return false;
            }
        }
    }

    internal static bool TryReadPakMember(string pakNitroPath, int memberIndex, out byte[] data)
    {
        data = [];
        if (memberIndex < 0) return false;
        if (!TryReadFile(pakNitroPath, out byte[] pak) || pak.Length < 8) return false;
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(pak.AsSpan(0, 2));
        ushort tableOff = BinaryPrimitives.ReadUInt16LittleEndian(pak.AsSpan(2, 2));
        int pairCount = count / 2;
        if (memberIndex >= pairCount) return false;
        int entryOff = tableOff + memberIndex * 8;
        if (entryOff + 8 > pak.Length) return false;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(pak.AsSpan(entryOff, 4));
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(pak.AsSpan(entryOff + 4, 4));
        if (size == 0 || (long)offset + size > pak.Length) return false;
        data = pak.AsSpan((int)offset, (int)size).ToArray();
        return true;
    }

    internal static bool TryReadCharChunk(int memberIndex, out byte[] data) =>
        TryReadPakMember("Char/pack_data.pak", memberIndex, out data);

    internal static bool TryReadTankChunk(int memberIndex, out byte[] data) =>
        TryReadPakMember("Tank/pack_data.pak", memberIndex, out data);

    private static int GetPakMemberCountInternal(FileStream fs, Dictionary<string, FileRange> files, string path)
    {
        if (!files.TryGetValue(path, out var range) || range.Size < 8 || range.End > fs.Length) return 0;
        Span<byte> hdr = stackalloc byte[8];
        fs.Position = range.Offset;
        fs.ReadExactly(hdr);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(hdr[0..2]);
        ushort tableOff = BinaryPrimitives.ReadUInt16LittleEndian(hdr[2..4]);
        if (tableOff == 0 || tableOff + count * 4 > range.Size) return 0;
        return count / 2;
    }

    private static int CountImmediateSubdirs(List<string> dirs, string prefix)
    {
        int count = 0;
        foreach (string d in dirs)
        {
            if (!d.StartsWith(prefix, StringComparison.Ordinal) || d.Length <= prefix.Length) continue;
            string rest = d[prefix.Length..];
            if (rest.IndexOf('/') == rest.Length - 1) count++;
        }
        return count;
    }

    private static (List<string> Dirs, Dictionary<string, FileRange> Files) ParseNitroFs(byte[] fnt, byte[] fat)
    {
        ushort numDirs = BinaryPrimitives.ReadUInt16LittleEndian(fnt.AsSpan(6, 2));
        var table = new (uint EntryOff, ushort FirstId)[numDirs];
        for (int i = 0; i < numDirs; i++)
        {
            int o = i * 8;
            if (o + 6 > fnt.Length) break;
            table[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(fnt.AsSpan(o, 4)),
                BinaryPrimitives.ReadUInt16LittleEndian(fnt.AsSpan(o + 4, 2))
            );
        }

        var dirs = new List<string>();
        var files = new Dictionary<string, FileRange>(StringComparer.Ordinal);
        int maxFatEntries = fat.Length / 8;

        void Walk(int dirIndex, string prefix)
        {
            if (dirIndex < 0 || dirIndex >= table.Length) return;
            int pos = (int)table[dirIndex].EntryOff;
            int fid = table[dirIndex].FirstId;
            while (pos >= 0 && pos < fnt.Length)
            {
                byte tag = fnt[pos++];
                if (tag == 0) break;
                bool isDir = (tag & 0x80) != 0;
                int len = tag & 0x7F;
                if (pos + len > fnt.Length) break;
                string name = Encoding.ASCII.GetString(fnt, pos, len);
                pos += len;
                if (isDir)
                {
                    if (pos + 2 > fnt.Length) break;
                    ushort subId = BinaryPrimitives.ReadUInt16LittleEndian(fnt.AsSpan(pos, 2));
                    pos += 2;
                    string nextPrefix = prefix + name + "/";
                    dirs.Add(nextPrefix);
                    Walk(subId - 0xF000, nextPrefix);
                }
                else
                {
                    if (fid >= 0 && fid < maxFatEntries)
                    {
                        uint start = BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(fid * 8, 4));
                        uint end = BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(fid * 8 + 4, 4));
                        files[prefix + name] = new FileRange(start, end);
                    }
                    fid++;
                }
            }
        }

        Walk(0, "");
        return (dirs, files);
    }
}
