using System.Buffers.Binary;

if (args.Length < 2)
{
    Console.Error.WriteLine("Usage: RomPrep <input.nds> <output_for_recomp.nds>");
    return 1;
}

string romIn = Path.GetFullPath(args[0]);
string romOut = Path.GetFullPath(args[1]);
byte[] src = File.ReadAllBytes(romIn);

uint fatOff = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(0x48, 4));
uint ovtOff = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(0x50, 4));
uint ovtSize = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(0x54, 4));
int count = (int)(ovtSize / 32);

using var ms = new MemoryStream(src.Length + 65536);
ms.Write(src, 0, src.Length);
byte[] buf = ms.GetBuffer();

Span<byte> fatPair = stackalloc byte[8];
for (int i = 0; i < count; i++)
{
    int entry = (int)(ovtOff + (uint)(i * 32));
    uint ramSize = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(entry + 8, 4));
    uint fileId = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(entry + 24, 4));

    int fatEntry = (int)(fatOff + fileId * 8);
    uint fStart = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(fatEntry, 4));
    uint fEnd = BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(fatEntry + 4, 4));

    ReadOnlySpan<byte> raw = src.AsSpan((int)fStart, (int)(fEnd - fStart));
    byte[] dec = raw.Length < ramSize ? BlzDecompress(raw) : raw.ToArray();
    if (dec.Length != ramSize)
    {
        throw new InvalidDataException($"Overlay {i} size mismatch: expected 0x{ramSize:X}, got 0x{dec.Length:X}");
    }

    while ((ms.Position % 4) != 0)
    {
        ms.WriteByte(0);
    }

    uint newOff = (uint)ms.Position;
    ms.Write(dec, 0, dec.Length);

    long savedPos = ms.Position;
    ms.Position = fatEntry;
    BinaryPrimitives.WriteUInt32LittleEndian(fatPair[..4], newOff);
    BinaryPrimitives.WriteUInt32LittleEndian(fatPair[4..], newOff + ramSize);
    ms.Write(fatPair);
    ms.Position = savedPos;
}

Directory.CreateDirectory(Path.GetDirectoryName(romOut)!);
File.WriteAllBytes(romOut, ms.ToArray());
Console.WriteLine($"RomPrep: decompressed {count} overlays -> {romOut}");
return 0;

static byte[] BlzDecompress(ReadOnlySpan<byte> comp)
{
    uint header = BinaryPrimitives.ReadUInt32LittleEndian(comp[^8..^4]);
    int decodedLen = BinaryPrimitives.ReadInt32LittleEndian(comp[^4..]);
    int compLen = (int)(header & 0x00FFFFFF);
    int extra = (int)((header >> 24) & 0xFF);
    int prefix = comp.Length - compLen;

    byte[] result = new byte[prefix + compLen + decodedLen];
    comp[..prefix].CopyTo(result);
    Span<byte> outSpan = result.AsSpan(prefix);

    int read = comp.Length - extra;
    int write = outSpan.Length;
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
                    outSpan[write] = outSpan[write + dist];
                }
            }
            else
            {
                outSpan[--write] = comp[--read];
            }

            flags <<= 1;
            if (read <= prefix)
            {
                break;
            }
        }
    }

    if (write != 0)
    {
        throw new InvalidDataException($"BLZ decompression failed (write={write})");
    }

    return result;
}
