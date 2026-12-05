using System.Buffers.Binary;

namespace NDSRecomp;

internal sealed record BootCode(uint ROMOffset, uint RAMAddress, uint Size);

internal sealed record Overlay(uint ID, uint RAMAddress, uint RAMSize, uint ROMOffset);

internal sealed class Cartridge
{
    private const int HeaderSize = 0x160;
    private const int OverlayEntrySize = 0x20;
    private const int FATEntrySize = 8;

    private const uint RAMBase = 0x02000000;
    private const int DestFieldOffset = 0xB9C;
    private const int MaxDecodedSize = 0x4000000;

    private Cartridge(BootCode arm9, BootCode arm7, List<Overlay> arm9Overlays, List<Overlay> arm7Overlays, byte[] data)
    {
        ARM9 = arm9;
        ARM7 = arm7;
        ARM9Overlays = arm9Overlays;
        ARM7Overlays = arm7Overlays;
        Data = data;
    }

    /// <summary>
    /// The ROM bytes, with the ARM9 image expanded when the ARM9 area is compressed.
    /// </summary>
    public byte[] Data { get; }

    public BootCode ARM9 { get; }

    public BootCode ARM7 { get; }

    public IReadOnlyList<Overlay> ARM9Overlays { get; }

    public IReadOnlyList<Overlay> ARM7Overlays { get; }

    public static Cartridge Read(byte[] data)
    {
        if (data.Length < HeaderSize)
        {
            throw new InvalidDataException("The ROM is too small to have a cartridge header.");
        }

        var arm9 = ReadBootCode(data, 0x20, "ARM9");
        var arm7 = ReadBootCode(data, 0x30, "ARM7");
        var fat = ReadTable(data, 0x48, "FAT");
        var arm9Overlays = ReadOverlays(data, 0x50, fat, "ARM9");
        var arm7Overlays = ReadOverlays(data, 0x58, fat, "ARM7");

        // Some retail ROMs store the ARM9 area compressed: the first bytes are a plaintext
        // stub that expands the rest in place, so the image the code runs from is bigger than
        // what the header describes.  Expand it here and keep every later ROM offset correct.
        if (TryExpandARM9(data, arm9, out byte[] expanded, out uint decodedSize))
        {
            int delta = (int)decodedSize - (int)arm9.Size;
            arm9 = arm9 with { Size = decodedSize };
            arm7 = arm7 with { ROMOffset = (uint)(arm7.ROMOffset + delta) };
            arm9Overlays = [.. arm9Overlays.Select(o => o with { ROMOffset = (uint)(o.ROMOffset + delta) })];
            arm7Overlays = [.. arm7Overlays.Select(o => o with { ROMOffset = (uint)(o.ROMOffset + delta) })];
            data = expanded;
        }

        return new Cartridge(arm9, arm7, arm9Overlays, arm7Overlays, data);
    }

    /// <summary>
    /// Expands the ARM9 area when it is the backward-LZ block a plaintext stub decompresses.
    /// The block's footer sits at dest-8 and holds the compressed length and the decoded length.
    /// </summary>
    private static bool TryExpandARM9(byte[] data, BootCode arm9, out byte[] expanded, out uint decodedSize)
    {
        expanded = data;
        decodedSize = arm9.Size;
        int off = (int)arm9.ROMOffset;
        if (arm9.Size < 0x4000 || (ulong)off + Math.Min((ulong)arm9.Size, DestFieldOffset + 4) > (ulong)data.Length ||
            arm9.Size <= DestFieldOffset)
        {
            return false;
        }

        uint dest = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + DestFieldOffset));
        long destOffset = (long)dest - RAMBase;
        if (destOffset < 0x4000 || (ulong)destOffset > arm9.Size)
        {
            return false;
        }

        uint header = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + (int)destOffset - 8));
        uint decodedLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off + (int)destOffset - 4));
        int compressedLength = (int)(header & 0xFFFFFF);
        int extra = (int)(header >> 24);
        long prefix = destOffset - compressedLength;
        long produced = (long)compressedLength + decodedLength;
        if (prefix < 0x4000 || prefix > destOffset || compressedLength <= 0 ||
            produced <= 0 || prefix + produced > MaxDecodedSize || destOffset - extra < prefix)
        {
            return false;
        }

        ReadOnlySpan<byte> region = data.AsSpan(off, (int)arm9.Size);
        var stream = new byte[produced];
        long read = destOffset - extra;
        long write = produced;
        try
        {
            while (read > prefix)
            {
                read--;
                byte flags = region[(int)read];
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((flags & 0x80) != 0)
                    {
                        int a = region[(int)read - 1];
                        int b = region[(int)read - 2];
                        read -= 2;
                        int distance = (((a << 8) | b) & 0xFFF) + 3;
                        int length = (a >> 4) + 3;
                        for (int i = 0; i < length; i++)
                        {
                            write--;
                            stream[(int)write] = stream[(int)(write + distance)];
                        }
                    }
                    else
                    {
                        read--;
                        write--;
                        stream[(int)write] = region[(int)read];
                    }

                    flags = (byte)(flags << 1);
                    if (read <= prefix)
                    {
                        break;
                    }
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
            return false;
        }

        if (write != 0)
        {
            return false;
        }

        var image = new byte[prefix + produced];
        region[..(int)prefix].CopyTo(image);
        stream.CopyTo(image, (int)prefix);
        if (image.Length <= arm9.Size)
        {
            return false;
        }

        int growth = image.Length - (int)arm9.Size;
        var result = new byte[data.Length + growth];
        int tail = off + (int)arm9.Size;
        Array.Copy(data, 0, result, 0, off);
        Array.Copy(image, 0, result, off, image.Length);
        Array.Copy(data, tail, result, off + image.Length, data.Length - tail);
        expanded = result;
        decodedSize = (uint)image.Length;
        return true;
    }

    private static BootCode ReadBootCode(byte[] data, int at, string processor)
    {
        var bootCode = new BootCode(Word(data, at), Word(data, at + 8), Word(data, at + 12));
        if (!Fits(data, bootCode.ROMOffset, bootCode.Size))
        {
            throw new InvalidDataException($"The {processor} boot code goes past the end of the ROM.");
        }

        return bootCode;
    }

    private static ReadOnlySpan<byte> ReadTable(byte[] data, int at, string name)
    {
        uint offset = Word(data, at);
        uint size = Word(data, at + 4);
        if (!Fits(data, offset, size))
        {
            throw new InvalidDataException($"The {name} goes past the end of the ROM.");
        }

        return data.AsSpan((int)offset, (int)size);
    }

    private static List<Overlay> ReadOverlays(byte[] data, int at, ReadOnlySpan<byte> fat, string processor)
    {
        var table = ReadTable(data, at, $"{processor} overlay table");
        var overlays = new List<Overlay>();
        for (int entry = 0; entry + OverlayEntrySize <= table.Length; entry += OverlayEntrySize)
        {
            var fields = table[entry..];
            uint id = Word(fields, 0x00);
            uint ramSize = Word(fields, 0x08);
            uint fileID = Word(fields, 0x18);

            if (((ulong)fileID + 1) * FATEntrySize > (ulong)fat.Length)
            {
                throw new InvalidDataException($"{processor} overlay {id} is file {fileID}, which the FAT doesn't have.");
            }

            int fatEntry = (int)fileID * FATEntrySize;

            uint start = Word(fat, fatEntry);
            uint end = Word(fat, fatEntry + 4);
            if (end < start || end - start != ramSize || !Fits(data, start, ramSize))
            {
                // MM3 stores its overlays compressed, so the FAT entry is smaller than the
                // RAM image. Skip them here: the caller only recompiles what it can locate.
                Console.Error.WriteLine($"skipping {processor} overlay {id} (file {fileID}): stored size {end - start:X} != RAM size {ramSize:X}");
                continue;
            }

            overlays.Add(new Overlay(id, Word(fields, 0x04), ramSize, start));
        }

        return overlays;
    }

    private static bool Fits(byte[] data, uint offset, uint size) => (ulong)offset + size <= (ulong)data.Length;

    private static uint Word(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
