using System.Buffers.Binary;

namespace MetalMax3;

/// <summary>
/// 宿主侧图鉴资源注入：把外置资源包挂进运行时 ROM 镜像，磁盘上的 .nds 文件保持原样。
/// </summary>
internal static class GuideResourceInjector
{
    private static bool s_logged;

    public static byte[] Inject(byte[] rom, string dataFolder)
    {
        string packDir = Path.Combine(dataFolder, "guide_pack");
        string fatPath = Path.Combine(packDir, "fat.bin");
        string fntPath = Path.Combine(packDir, "fnt.bin");
        if (!File.Exists(fatPath) || !File.Exists(fntPath))
        {
            return rom;
        }

        byte[] guideFat = File.ReadAllBytes(fatPath);
        byte[] guideFnt = File.ReadAllBytes(fntPath);
        int fileCount = guideFat.Length / 8;
        if (fileCount == 0)
        {
            return rom;
        }

        int oldFatOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x48, 4));
        int oldFatSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(0x4C, 4));
        int oldFileCount = oldFatSize / 8;

        using var stream = new MemoryStream(rom.Length + 8 * 1024 * 1024);
        stream.Write(rom, 0, rom.Length);

        for (int id = 0; id < fileCount; id++)
        {
            byte[]? injected = null;
            string injectedPath = Path.Combine(packDir, "files", $"{id}.bin");
            if (File.Exists(injectedPath))
            {
                injected = File.ReadAllBytes(injectedPath);
            }
            else if (id < oldFileCount)
            {
                int s = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(oldFatOff + id * 8, 4));
                int e = (int)BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(oldFatOff + id * 8 + 4, 4));
                if (s >= 0 && e >= s && e <= rom.Length)
                {
                    injected = rom.AsSpan(s, e - s).ToArray();
                }
            }

            if (injected is null)
            {
                continue;
            }

            while ((stream.Position & 0x1FF) != 0)
            {
                stream.WriteByte(0);
            }
            uint start = (uint)stream.Position;
            stream.Write(injected, 0, injected.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(guideFat.AsSpan(id * 8, 4), start);
            BinaryPrimitives.WriteUInt32LittleEndian(guideFat.AsSpan(id * 8 + 4, 4), start + (uint)injected.Length);
        }

        while ((stream.Position & 0x1FF) != 0)
        {
            stream.WriteByte(0);
        }
        uint fntOff = (uint)stream.Position;
        stream.Write(guideFnt, 0, guideFnt.Length);
        while ((stream.Position & 0x1FF) != 0)
        {
            stream.WriteByte(0);
        }
        uint fatOff = (uint)stream.Position;
        stream.Write(guideFat, 0, guideFat.Length);
        while ((stream.Position & 3) != 0)
        {
            stream.WriteByte(0);
        }

        byte[] result = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x40, 4), fntOff);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x44, 4), (uint)guideFnt.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x48, 4), fatOff);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x4C, 4), (uint)guideFat.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0x80, 4), (uint)result.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0x15E, 2), Crc16(result.AsSpan(0, 0x15E)));

        if (!s_logged)
        {
            s_logged = true;
            Console.Error.WriteLine($"[GUIDE] injected {fileCount} files from {packDir}");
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
            {
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
            }
        }
        return crc;
    }
}
