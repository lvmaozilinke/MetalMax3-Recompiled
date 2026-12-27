using System.Buffers.Binary;
using NTRModern;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 原生游戏主存的统一数据访问入口：读取运行中主存或 .mm3state 快照，
/// 并按 ARM9 地址读取基本类型。用法见同目录 <c>README.md</c>。
/// </summary>
internal static class NativeGameMemory
{
    /// <summary>ARM9 主存起始地址（0x02000000）。</summary>
    internal const uint MainMemoryBase = 0x02000000u;

    /// <summary>主存大小（4MB）。</summary>
    internal const int MainMemorySize = 4 * 1024 * 1024;

    /// <summary>
    /// 读取当前运行中的游戏主存。
    /// </summary>
    /// <returns>4MB 主存字节数组（直接引用，不拷贝）。</returns>
    /// <exception cref="InvalidDataException">游戏主存尚未初始化。</exception>
    internal static byte[] ReadLiveRam()
    {
        byte[]? ram = WanHooks.MainRam;
        if (ram is null || ram.Length < MainMemorySize)
            throw new InvalidDataException("游戏主存尚未初始化。");
        return ram;
    }

    /// <summary>
    /// 读取一个 .mm3state 即时存档中的 4MB 主存（无需启动游戏）。
    /// </summary>
    /// <param name="path">.mm3state 文件路径。</param>
    /// <returns>4MB 主存字节数组。</returns>
    /// <exception cref="InvalidDataException">文件不是有效的即时存档，或缺少 mainMemory 块。</exception>
    internal static byte[] ReadStateFile(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (!LibRecomp.Savestate.TryRead(file, out byte[] machine, out _, out _, out _, out _, out string error))
            throw new InvalidDataException($"不是有效的即时存档: {error}");
        if (!TryExtractMainMemory(machine, out byte[]? ram) || ram is null)
            throw new InvalidDataException("快照中缺少 mainMemory 块。");
        return ram;
    }

    /// <summary>
    /// 从 MachineState 块中解出 4MB 主存（按 key/长度/数据分块的格式）。
    /// </summary>
    /// <param name="machine">Savestate 解出的 machine state 块。</param>
    /// <param name="mainMemory">成功时输出 4MB 主存；失败时为 null。</param>
    /// <returns>找到并成功解出 mainMemory 时返回 true。</returns>
    internal static bool TryExtractMainMemory(ReadOnlySpan<byte> machine, out byte[]? mainMemory)
    {
        mainMemory = null;
        try
        {
            int offset = 0;
            uint magic = ReadU32(machine, ref offset);
            if (magic != 0x4D4D3353u) return false; // "MM3S" little-endian = S3MM
            offset += 4; // version
            int count = ReadI32(machine, ref offset);
            for (int i = 0; i < count; i++)
            {
                int length = 0, shift = 0;
                while (true)
                {
                    byte b = machine[offset++];
                    length |= (b & 0x7F) << shift;
                    if ((b & 0x80) == 0) break;
                    shift += 7;
                }
                string key = System.Text.Encoding.UTF8.GetString(machine.Slice(offset, length));
                offset += length;
                int payloadLength = ReadI32(machine, ref offset);
                if (key == "mainMemory")
                {
                    mainMemory = machine.Slice(offset, payloadLength).ToArray();
                    return mainMemory.Length >= MainMemorySize;
                }
                offset += payloadLength;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按 ARM9 绝对地址读取 1 字节（u8）。</summary>
    internal static int ReadU8(byte[] ram, uint address) =>
        ram[(int)(address - MainMemoryBase)];

    /// <summary>按 ARM9 绝对地址读取 2 字节（小端 u16）。</summary>
    internal static ushort ReadU16(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 2));

    /// <summary>按 ARM9 绝对地址写入 1 字节。直接修改运行中的主存。</summary>
    internal static void WriteU8(byte[] ram, uint address, byte value) =>
        ram[(int)(address - MainMemoryBase)] = value;

    /// <summary>按 ARM9 绝对地址写入 2 字节（小端 u16）。直接修改运行中的主存。</summary>
    internal static void WriteU16(byte[] ram, uint address, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 2), value);

    /// <summary>按 ARM9 绝对地址读取 4 字节（小端 u32）。</summary>
    internal static uint ReadU32(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 4));

    /// <summary>按 ARM9 绝对地址写入 4 字节（小端 u32）。直接修改运行中的主存。</summary>
    internal static void WriteU32(byte[] ram, uint address, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 4), value);

    /// <summary>按 ARM9 绝对地址读取指定长度的字节数组（拷贝）。</summary>
    internal static byte[] ReadBytes(byte[] ram, uint address, int length) =>
        ram.AsSpan((int)(address - MainMemoryBase), length).ToArray();

    /// <summary>按 ARM9 绝对地址写入一段字节。直接修改运行中的主存。</summary>
    internal static void WriteBytes(byte[] ram, uint address, ReadOnlySpan<byte> data) =>
        data.CopyTo(ram.AsSpan((int)(address - MainMemoryBase)));

    /// <summary>从只读缓冲区按小端读取 u32 并推进偏移（仅用于解包 MachineState 块）。</summary>
    private static uint ReadU32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }

    /// <summary>从只读缓冲区按小端读取 i32 并推进偏移（仅用于解包 MachineState 块）。</summary>
    private static int ReadI32(ReadOnlySpan<byte> data, ref int offset)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }
}
