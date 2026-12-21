using System.Buffers.Binary;

namespace MetalMax3;

/// <summary>
/// 英文版 1.5.4 运行时 ROM 变换：磁盘上的原版 ROM 保持不变，
/// 只在加载进模拟器前，把内存里的 ROM 镜像转换成「合并版」布局
/// （MOD154 扩展 RAM 段 + mod8dir 段 + 2R/低遇敌 hook + 271 个资源文件）。
///
/// 这样重编译代码（已包含 MOD154_FUN_* 与全部 hook）能在运行时拿到正确的
/// guest RAM 数据，而玩家手里的原版 ROM 完全不用改。
///
/// 差异数据来自 data/patch154.bin（约 97KB），由 _extract_patch154.py 从
/// 合并版 ROM 提取。格式见该脚本。
/// </summary>
internal static class EnMergedRomTransform
{
    private static bool s_logged;

    public static byte[] Apply(byte[] rom, string dataFolder)
    {
        string patchPath = Path.Combine(dataFolder, "patch154.bin");
        if (!File.Exists(patchPath))
        {
            Console.Error.WriteLine("[EN-MERGE] patch154.bin missing, returning original ROM");
            return rom;
        }

        byte[] patch = File.ReadAllBytes(patchPath);
        if (patch.Length < 28 || System.Text.Encoding.ASCII.GetString(patch, 0, 8) != "JP154P01")
        {
            Console.Error.WriteLine("[EN-MERGE] patch154.bin bad magic, returning original ROM");
            return rom;
        }

        int hookCount = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(8, 4));
        int itcmSize = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(12, 4));
        int mod154Size = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(16, 4));
        int mod8dirSize = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(20, 4));

        // parse hooks
        int p = 28;
        var hooks = new (int Off, int Len, int DataOff)[hookCount];
        for (int i = 0; i < hookCount; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(p, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(patch.AsSpan(p + 4, 4));
            p += 8;
            hooks[i] = (off, len, p);
            p += len;
        }
        int itcmOff = p;
        int mod154Off = itcmOff + itcmSize;
        int mod8dirOff = mod154Off + mod154Size;

        // 1. decompress original ARM9
        int arm9FileOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x20, 4));
        int arm9FileSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x2C, 4));
        byte[] arm9 = DecompressArm9(rom.AsSpan(arm9FileOff, arm9FileSize));
        const int StaticLen = 0x1139C0;

        if (arm9.Length < StaticLen)
        {
            Console.Error.WriteLine($"[EN-MERGE] original ARM9 too small ({arm9.Length:X}), abort");
            return rom;
        }

        // 2. apply hook byte diffs onto static segment
        foreach (var h in hooks)
        {
            if (h.Off < 0 || h.Off + h.Len > StaticLen) continue;
            patch.AsSpan(h.DataOff, h.Len).CopyTo(arm9.AsSpan(h.Off, h.Len));
        }

        // 3. assemble merged ARM9 = static(0x1139C0) + itcm + dtcm(0x60 from original) + mod154 + mod8dir + autoload list
        using var merged9 = new MemoryStream(arm9.Length + itcmSize + mod154Size + mod8dirSize + 64);
        merged9.Write(arm9, 0, StaticLen);
        merged9.Write(patch, itcmOff, itcmSize);
        // DTCM 0x60 bytes come from original ARM9 right after static+original ITCM(0x45A0)
        const int OrigItcmSize = 0x45A0;
        int dtcmSrc = StaticLen + OrigItcmSize;
        merged9.Write(arm9, dtcmSrc, 0x60);
        merged9.Write(patch, mod154Off, mod154Size);
        merged9.Write(patch, mod8dirOff, mod8dirSize);
        while (merged9.Length % 4 != 0) merged9.WriteByte(0);

        uint autoloadListVa = 0x02000000u + (uint)merged9.Length;
        // 4 autoload entries: ITCM, DTCM, MOD154, MOD8DIR
        WriteEntry(merged9, 0x01FF8000, (uint)itcmSize, 0);
        WriteEntry(merged9, 0x027E0000, 0x60, 0x20);
        WriteEntry(merged9, 0x01F00000, (uint)mod154Size, 0);
        WriteEntry(merged9, 0x01F20000, (uint)mod8dirSize, 0);
        uint autoloadListEndVa = 0x02000000u + (uint)merged9.Length;
        uint autoloadStartVa = 0x02000000u + StaticLen;

        byte[] mergedArm9 = merged9.ToArray();

        // 4. update module_params fields in merged ARM9
        int magic = FindBytes(mergedArm9, new byte[] { 0x21, 0x06, 0xC0, 0xDE });
        if (magic < 0x1C)
        {
            Console.Error.WriteLine("[EN-MERGE] module_params magic not found, abort");
            return rom;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(mergedArm9.AsSpan(magic - 0x1C, 4), autoloadListVa);
        BinaryPrimitives.WriteUInt32LittleEndian(mergedArm9.AsSpan(magic - 0x18, 4), autoloadListEndVa);
        BinaryPrimitives.WriteUInt32LittleEndian(mergedArm9.AsSpan(magic - 0x14, 4), autoloadStartVa);
        BinaryPrimitives.WriteUInt32LittleEndian(mergedArm9.AsSpan(magic - 8, 4), 0);

        // 5. rebuild ROM: header(0x4000) + ARM9 + OVT9 + ARM7 + FNT/FAT + files
        //    OVT9/ARM7 from original; FNT/FAT/files use merged layout (271 entries)
        var outRom = new MemoryStream(rom.Length + mergedArm9.Length + 0x200000);
        outRom.Write(rom, 0, 0x4000);

        int newArm9Off = Align(outRom, 0x200);
        outRom.Write(mergedArm9, 0, mergedArm9.Length);

        int ovt9Off = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x50, 4));
        int ovt9Size = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x54, 4));
        int newOvt9Off = Align(outRom, 0x200);
        outRom.Write(rom, ovt9Off, ovt9Size);

        int arm7Off = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x30, 4));
        int arm7Size = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x3C, 4));
        int newArm7Off = Align(outRom, 0x200);
        outRom.Write(rom, arm7Off, arm7Size);

        // FNT / FAT / files: use guide_pack if available (271 files), else keep original
        string packDir = Path.Combine(dataFolder, "guide_pack");
        string guideFatPath = Path.Combine(packDir, "fat.bin");
        string guideFntPath = Path.Combine(packDir, "fnt.bin");
        byte[] result = ApplyResources(outRom, rom, guideFatPath, guideFntPath, packDir,
            newArm9Off, mergedArm9.Length, newOvt9Off, ovt9Size, newArm7Off, arm7Size);

        if (!s_logged)
        {
            s_logged = true;
            Console.Error.WriteLine($"[EN-MERGE] runtime merge applied: {hookCount} hooks, mod154={mod154Size}, rom {rom.Length:X}->{result.Length:X}");
        }
        return result;
    }

    private static byte[] ApplyResources(MemoryStream outRom, byte[] originalRom,
        string fatPath, string fntPath, string packDir,
        int newArm9Off, int arm9Len, int newOvt9Off, int ovt9Size, int newArm7Off, int arm7Size)
    {
        int origFatOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(0x48, 4));
        int origFatSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(0x4C, 4));
        int origCount = origFatSize / 8;

        if (!File.Exists(fatPath) || !File.Exists(fntPath))
        {
            // no guide pack: keep original FNT/FAT/files from original ROM
            int fntOff0 = (int)BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(0x40, 4));
            int fntSize0 = (int)BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(0x44, 4));
            int nFnt = Align(outRom, 0x200);
            outRom.Write(originalRom, fntOff0, fntSize0);
            int nFat = Align(outRom, 0x200);
            // reserve FAT space first, then fill it after files are laid out
            outRom.Write(new byte[origFatSize], 0, origFatSize);
            for (int id = 0; id < origCount; id++)
            {
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(origFatOff + id * 8, 4));
                uint e = BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(origFatOff + id * 8 + 4, 4));
                int fs = Align(outRom, 0x200);
                outRom.Write(originalRom, (int)s, (int)(e - s));
                uint fe = (uint)outRom.Length;
                byte[] tmp = outRom.ToArray();
                WriteFatEntry(tmp, nFat + id * 8, (uint)fs, fe);
                outRom.Position = nFat + id * 8;
                outRom.Write(tmp, nFat + id * 8, 8);
                outRom.Position = outRom.Length;
            }
            return Finalize(outRom, newArm9Off, arm9Len, newOvt9Off, ovt9Size, newArm7Off, arm7Size,
                nFnt, fntSize0, nFat, origFatSize);
        }

        // guide pack present — same logic as GuideResourceInjector
        byte[] fat = File.ReadAllBytes(fatPath);
        byte[] fnt = File.ReadAllBytes(fntPath);
        int fileCount = fat.Length / 8;

        // first pass: write all files (injected ones or copied from original)
        for (int id = 0; id < fileCount; id++)
        {
            byte[]? data = null;
            string inj = Path.Combine(packDir, "files", $"{id}.bin");
            if (File.Exists(inj)) data = File.ReadAllBytes(inj);
            else if (id < origCount)
            {
                uint s = BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(origFatOff + id * 8, 4));
                uint e = BinaryPrimitives.ReadUInt32LittleEndian(originalRom.AsSpan(origFatOff + id * 8 + 4, 4));
                if (e >= s && e <= originalRom.Length) data = originalRom.AsSpan((int)s, (int)(e - s)).ToArray();
            }
            if (data is null) continue;
            int fs = Align(outRom, 0x200);
            outRom.Write(data, 0, data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(id * 8, 4), (uint)fs);
            BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(id * 8 + 4, 4), (uint)outRom.Length);
        }

        int fntOff = Align(outRom, 0x200);
        outRom.Write(fnt, 0, fnt.Length);
        int fatOff = Align(outRom, 0x200);
        outRom.Write(fat, 0, fat.Length);
        while (outRom.Length % 4 != 0) outRom.WriteByte(0);

        return Finalize(outRom, newArm9Off, arm9Len, newOvt9Off, ovt9Size, newArm7Off, arm7Size,
            fntOff, fnt.Length, fatOff, fat.Length);
    }

    private static byte[] Finalize(MemoryStream outRom, int arm9Off, int arm9Len,
        int ovt9Off, int ovt9Size, int arm7Off, int arm7Len,
        int fntOff, int fntSize, int fatOff, int fatSize)
    {
        byte[] data = outRom.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x20, 4), (uint)arm9Off);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x2C, 4), (uint)arm9Len);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x30, 4), (uint)arm7Off);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x3C, 4), (uint)arm7Len);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x40, 4), (uint)fntOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x44, 4), (uint)fntSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x48, 4), (uint)fatOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x4C, 4), (uint)fatSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x50, 4), (uint)ovt9Off);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x54, 4), (uint)ovt9Size);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x80, 4), (uint)data.Length);
        ushort crc = Crc16(data.AsSpan(0, 0x15E));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x15E, 2), crc);
        return data;
    }

    private static void WriteEntry(MemoryStream ms, uint va, uint size, uint bss)
    {
        Span<byte> b = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(b[0..4], va);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..8], size);
        BinaryPrimitives.WriteUInt32LittleEndian(b[8..12], bss);
        ms.Write(b);
    }

    private static void WriteFatEntry(byte[] fat, int off, uint start, uint end)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(off, 4), start);
        BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(off + 4, 4), end);
    }

    private static int Align(MemoryStream ms, int align)
    {
        while (ms.Length % align != 0) ms.WriteByte(0);
        return (int)ms.Length;
    }

    private static int FindBytes(byte[] data, byte[] pat)
    {
        for (int i = 0; i + pat.Length <= data.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < pat.Length; j++) if (data[i + j] != pat[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static byte[] DecompressArm9(ReadOnlySpan<byte> comp)
    {
        uint header = BinaryPrimitives.ReadUInt32LittleEndian(comp[^8..^4]);
        int decodedLen = BinaryPrimitives.ReadInt32LittleEndian(comp[^4..]);
        int compLen = (int)(header & 0x00FFFFFF);
        int extra = (int)((header >> 24) & 0xFF);
        int prefix = comp.Length - compLen;
        if (compLen == 0 || extra == 0) return comp.ToArray();

        byte[] result = new byte[prefix + compLen + decodedLen];
        comp[..prefix].CopyTo(result);
        int read = comp.Length - extra;
        int write = result.Length;
        while (read > prefix)
        {
            byte flags = comp[--read];
            for (int bit = 0; bit < 8; bit++)
            {
                if ((flags & 0x80) != 0)
                {
                    byte a = comp[--read];
                    byte b = comp[--read];
                    int dist = (((a << 8) | b) & 0xFFF) + 3;
                    int len = (a >> 4) + 3;
                    for (int k = 0; k < len; k++)
                    {
                        write--;
                        result[write] = result[write + dist];
                    }
                }
                else
                {
                    write--;
                    result[write] = comp[--read];
                }
                flags <<= 1;
                if (read <= prefix) break;
            }
        }
        return result;
    }

    private static ushort Crc16(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}
