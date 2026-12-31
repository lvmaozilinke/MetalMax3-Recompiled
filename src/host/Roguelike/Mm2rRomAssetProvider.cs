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
        if (memberIndex >= count) return false;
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

    /// <summary>
    /// 在 MM3 ROM 内存副本中按 NitroFS 路径查 FAT 索引并安全替换 `.pak` 内指定成员。
    /// 若新成员 ≤ 原尺寸则原地零扩容写入副本；否则追加到 `.pak` 末尾（4 字节对齐）并把新 `.pak` 追加到 ROM 末尾（512 字节对齐）。
    /// 全程不修改原始输入数组或磁盘上的任何 ROM 文件。
    /// </summary>
    internal static byte[] ApplyPakReplacementsToRom(
        byte[] mm3Rom,
        string pakNitroPath,
        IReadOnlyList<(int Mm3EntryIndex, byte[] ReplacementBytes)> replacements,
        out int appliedCount,
        out string note)
    {
        appliedCount = 0;
        if (mm3Rom.Length < 0x100 || replacements.Count == 0)
        {
            note = "无需注入";
            return mm3Rom;
        }

        int fatIndex = FindNitroFileFatIndex(mm3Rom, pakNitroPath);
        if (fatIndex < 0)
        {
            note = $"未在 MM3 ROM 中找到 {pakNitroPath}";
            return mm3Rom;
        }

        uint fatOff = BinaryPrimitives.ReadUInt32LittleEndian(mm3Rom.AsSpan(0x48, 4));
        uint fatSize = BinaryPrimitives.ReadUInt32LittleEndian(mm3Rom.AsSpan(0x4C, 4));
        int fatEntryOff = checked((int)fatOff + fatIndex * 8);
        if (fatEntryOff + 8 > fatOff + fatSize || fatEntryOff + 8 > mm3Rom.Length)
        {
            note = $"FAT 条目越界：{pakNitroPath} (#{fatIndex})";
            return mm3Rom;
        }

        uint pakStart = BinaryPrimitives.ReadUInt32LittleEndian(mm3Rom.AsSpan(fatEntryOff, 4));
        uint pakEnd = BinaryPrimitives.ReadUInt32LittleEndian(mm3Rom.AsSpan(fatEntryOff + 4, 4));
        if (pakEnd <= pakStart || pakEnd > mm3Rom.Length || pakEnd - pakStart < 8)
        {
            note = $"PAK 范围无效：{pakNitroPath}";
            return mm3Rom;
        }

        using var pak = new MemoryStream();
        pak.Write(mm3Rom, (int)pakStart, (int)(pakEnd - pakStart));
        byte[] origHdr = new byte[4];
        pak.Position = 0;
        pak.ReadExactly(origHdr);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(origHdr.AsSpan(0, 2));
        ushort tableOff = BinaryPrimitives.ReadUInt16LittleEndian(origHdr.AsSpan(2, 2));
        int entryCount = count;

        bool grewPak = false;
        var spanBuf = new byte[8];
        foreach (var (mm3Idx, bytes) in replacements)
        {
            if (mm3Idx < 0 || mm3Idx >= entryCount || bytes.Length == 0) continue;
            int eOff = tableOff + mm3Idx * 8;
            if (eOff + 8 > pak.Length) continue;
            pak.Position = eOff;
            pak.ReadExactly(spanBuf);
            uint oldSize = BinaryPrimitives.ReadUInt32LittleEndian(spanBuf.AsSpan(0, 4));
            uint oldOffset = BinaryPrimitives.ReadUInt32LittleEndian(spanBuf.AsSpan(4, 4));
            if (oldOffset + oldSize > pak.Length) continue;

            if (bytes.Length <= oldSize)
            {
                // 就地覆盖（零扩容），剩余空间清零
                pak.Position = oldOffset;
                pak.Write(bytes, 0, bytes.Length);
                if (bytes.Length < oldSize)
                    pak.Write(new byte[oldSize - bytes.Length], 0, (int)(oldSize - bytes.Length));
                pak.Position = eOff;
                BinaryPrimitives.WriteUInt32LittleEndian(spanBuf.AsSpan(0, 4), (uint)bytes.Length);
                pak.Write(spanBuf, 0, 4);
            }
            else
            {
                int alignedPos = ((int)pak.Length + 3) & ~3;
                pak.Position = pak.Length;
                while (pak.Length < alignedPos) pak.WriteByte(0);
                pak.Write(bytes, 0, bytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(spanBuf.AsSpan(0, 4), (uint)bytes.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(spanBuf.AsSpan(4, 4), (uint)alignedPos);
                pak.Position = eOff;
                pak.Write(spanBuf, 0, 8);
                grewPak = true;
            }
            appliedCount++;
        }

        if (appliedCount == 0)
        {
            note = $"无有效替换项：{pakNitroPath}";
            return mm3Rom;
        }

        byte[] pakBytes = pak.ToArray();
        if (!grewPak && pakBytes.Length == pakEnd - pakStart)
        {
            byte[] copy = (byte[])mm3Rom.Clone();
            Buffer.BlockCopy(pakBytes, 0, copy, (int)pakStart, pakBytes.Length);
            note = $"已原地注入 {appliedCount} 项至 {pakNitroPath}（零扩容）";
            return copy;
        }

        int newStart = (mm3Rom.Length + 511) & ~511;
        int totalLen = (newStart + pakBytes.Length + 511) & ~511;
        byte[] expanded = new byte[totalLen];
        Buffer.BlockCopy(mm3Rom, 0, expanded, 0, mm3Rom.Length);
        Buffer.BlockCopy(pakBytes, 0, expanded, newStart, pakBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(fatEntryOff, 4), (uint)newStart);
        BinaryPrimitives.WriteUInt32LittleEndian(expanded.AsSpan(fatEntryOff + 4, 4), (uint)(newStart + pakBytes.Length));
        note = $"已扩容注入 {appliedCount} 项至 {pakNitroPath}（ROM +{totalLen - mm3Rom.Length} bytes）";
        return expanded;
    }

    /// <summary>从已挂载的本地 MM2R ROM 直读指定 Char CHNK 块，注入到 MM3 ROM 内存副本。</summary>
    internal static byte[] ApplyCharPatchesFromMm2r(
        byte[] mm3Rom,
        IReadOnlyList<(int Mm3EntryIndex, int Mm2rEntryIndex)> mapping,
        out int appliedCount,
        out string note)
    {
        appliedCount = 0;
        if (!IsAvailable)
        {
            note = "未检测到可选 mm2r.nds，跳过 Char 注入";
            return mm3Rom;
        }

        var patches = new List<(int Mm3EntryIndex, byte[] ReplacementBytes)>(mapping.Count);
        foreach (var (mm3Idx, mm2rIdx) in mapping)
        {
            if (TryReadCharChunk(mm2rIdx, out byte[] chunk) &&
                chunk.Length >= 4 &&
                chunk[0] == (byte)'C' && chunk[1] == (byte)'H' &&
                chunk[2] == (byte)'N' && chunk[3] == (byte)'K')
            {
                patches.Add((mm3Idx, chunk));
            }
        }
        return ApplyPakReplacementsToRom(mm3Rom, "Char/pack_data.pak", patches, out appliedCount, out note);
    }

    /// <summary>按环境变量 MM3_ENABLE_MM2R_CHAR_INJECT=1 执行可选的双 ROM Char 试验性注入。</summary>
    internal static byte[] ApplyOptionalStartupPatches(byte[] mm3Rom)
    {
        string? flag = Environment.GetEnvironmentVariable("MM3_ENABLE_MM2R_CHAR_INJECT");
        if (flag != "1" && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
        {
            GameLogger.Info("MM2R_INJECT", $"skipped (MM3_ENABLE_MM2R_CHAR_INJECT='{flag ?? ""}')");
            return mm3Rom;
        }

        // 默认试验性映射：把 MM2R 20×30 角色行走图 (295) 注入到 MM3 主角 PC00 (343)
        // 可通过环境变量 MM3_MM2R_CHAR_INDEX 覆盖（例如 289/291/293/295/297/299/304/308/316）
        int mm2rCharIdx = 295;
        if (int.TryParse(Environment.GetEnvironmentVariable("MM3_MM2R_CHAR_INDEX"), out int customIdx) && customIdx >= 0)
            mm2rCharIdx = customIdx;

        byte[] patched = ApplyCharPatchesFromMm2r(mm3Rom, [(343, mm2rCharIdx)], out int count, out string note);
        GameLogger.Info("MM2R_INJECT", $"startup pc00<-mm2r[{mm2rCharIdx}] applied={count} {note}");

        // 同步注入战斗内主角贴图（Battle/PC/BPC00/pack_data.pak 的前 22 个动作 TXIF）
        string bpcDir = Environment.GetEnvironmentVariable("MM3_MM2R_BPC_DIR") ?? "BPC00";
        patched = ApplyBattlePcPatchFromMm2r(patched, "BPC00", bpcDir, 22, out int bpcCount, out string bpcNote);
        GameLogger.Info("MM2R_INJECT", $"startup battle_bpc00<-mm2r[{bpcDir}] applied={bpcCount} {bpcNote}");
        return patched;
    }

    /// <summary>从本地 MM2R ROM 读取指定 Battle/PC/&lt;mm2rBpcDir&gt;/pack_data.pak 的 CHNK 条目并注入 MM3。</summary>
    internal static byte[] ApplyBattlePcPatchFromMm2r(
        byte[] mm3Rom,
        string mm3BpcDir,
        string mm2rBpcDir,
        int maxEntries,
        out int appliedCount,
        out string note)
    {
        appliedCount = 0;
        if (!IsAvailable)
        {
            note = "未检测到可选 mm2r.nds，跳过 Battle/PC 注入";
            return mm3Rom;
        }
        string srcPath = $"Battle/PC/{mm2rBpcDir}/pack_data.pak";
        string dstPath = $"Battle/PC/{mm3BpcDir}/pack_data.pak";
        var patches = new List<(int Mm3EntryIndex, byte[] ReplacementBytes)>(maxEntries);
        for (int i = 0; i < maxEntries; i++)
        {
            if (TryReadPakMember(srcPath, i, out byte[] chunk) &&
                chunk.Length >= 4 &&
                chunk[0] == (byte)'C' && chunk[1] == (byte)'H' &&
                chunk[2] == (byte)'N' && chunk[3] == (byte)'K')
            {
                patches.Add((i, chunk));
            }
        }
        return ApplyPakReplacementsToRom(mm3Rom, dstPath, patches, out appliedCount, out note);
    }

    private static int FindNitroFileFatIndex(ReadOnlySpan<byte> rom, string targetNitroPath)
    {
        if (rom.Length < 0x50) return -1;
        uint fntOff = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x40, 4));
        uint fntSize = BinaryPrimitives.ReadUInt32LittleEndian(rom.Slice(0x44, 4));
        if (fntOff + fntSize > rom.Length || fntSize < 8) return -1;
        var fnt = rom.Slice((int)fntOff, (int)fntSize);
        ushort numDirs = BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(6, 2));
        var table = new (uint EntryOff, ushort FirstId)[numDirs];
        for (int i = 0; i < numDirs; i++)
        {
            int o = i * 8;
            if (o + 6 > fnt.Length) break;
            table[i] = (
                BinaryPrimitives.ReadUInt32LittleEndian(fnt.Slice(o, 4)),
                BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(o + 4, 2))
            );
        }

        return Search(fnt, table, 0, "", targetNitroPath);

        static int Search(ReadOnlySpan<byte> fnt, (uint EntryOff, ushort FirstId)[] table, int dirIndex, string prefix, string targetNitroPath)
        {
            if (dirIndex < 0 || dirIndex >= table.Length) return -1;
            int pos = (int)table[dirIndex].EntryOff;
            int fid = table[dirIndex].FirstId;
            while (pos >= 0 && pos < fnt.Length)
            {
                byte tag = fnt[pos++];
                if (tag == 0) break;
                bool isDir = (tag & 0x80) != 0;
                int len = tag & 0x7F;
                if (pos + len > fnt.Length) break;
                string name = Encoding.ASCII.GetString(fnt.Slice(pos, len));
                pos += len;
                if (isDir)
                {
                    if (pos + 2 > fnt.Length) break;
                    ushort subId = BinaryPrimitives.ReadUInt16LittleEndian(fnt.Slice(pos, 2));
                    pos += 2;
                    int hit = Search(fnt, table, subId - 0xF000, prefix + name + "/", targetNitroPath);
                    if (hit >= 0) return hit;
                }
                else
                {
                    if (string.Equals(prefix + name, targetNitroPath, StringComparison.Ordinal))
                        return fid;
                    fid++;
                }
            }
            return -1;
        }
    }

    private static int GetPakMemberCountInternal(FileStream fs, Dictionary<string, FileRange> files, string path)
    {
        if (!files.TryGetValue(path, out var range) || range.Size < 8 || range.End > fs.Length) return 0;
        Span<byte> hdr = stackalloc byte[8];
        fs.Position = range.Offset;
        fs.ReadExactly(hdr);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(hdr[0..2]);
        ushort tableOff = BinaryPrimitives.ReadUInt16LittleEndian(hdr[2..4]);
        if (tableOff == 0 || tableOff + count * 8 > range.Size) return 0;
        return count;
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
