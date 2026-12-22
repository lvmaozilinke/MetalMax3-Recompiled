using System.Buffers.Binary;
using NTRModern;

namespace MetalMax3.NativeGame.Service;

/// <summary>
/// 原生游戏主存的统一数据访问入口：负责从运行中的游戏或 .mm3state 快照取出 4MB 主存，
/// 并提供按 ARM9 地址读取基本类型的辅助方法。背包/战车等业务服务都复用它。
/// </summary>
internal static class NativeGameMemory
{
    internal const uint MainMemoryBase = 0x02000000u;
    internal const int MainMemorySize = 4 * 1024 * 1024;

    /// <summary>读取当前运行中的游戏主存。</summary>
    internal static byte[] ReadLiveRam()
    {
        byte[]? ram = WanHooks.MainRam;
        if (ram is null || ram.Length < MainMemorySize)
            throw new InvalidDataException("游戏主存尚未初始化。");
        return ram;
    }

    /// <summary>读取一个 .mm3state 快照中的 4MB 主存（无需启动游戏）。</summary>
    internal static byte[] ReadStateFile(string path)
    {
        byte[] file = File.ReadAllBytes(path);
        if (!LibRecomp.Savestate.TryRead(file, out byte[] machine, out _, out _, out _, out _, out string error))
            throw new InvalidDataException($"不是有效的即时存档: {error}");
        if (!TryExtractMainMemory(machine, out byte[]? ram) || ram is null)
            throw new InvalidDataException("快照中缺少 mainMemory 块。");
        return ram;
    }

    /// <summary>从 MachineState 块中解出 4MB 主存（按 key 分块格式）。</summary>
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

    internal static int ReadU8(byte[] ram, uint address) =>
        ram[(int)(address - MainMemoryBase)];

    internal static ushort ReadU16(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 2));

    internal static uint ReadU32(byte[] ram, uint address) =>
        BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan((int)(address - MainMemoryBase), 4));

    internal static byte[] ReadBytes(byte[] ram, uint address, int length) =>
        ram.AsSpan((int)(address - MainMemoryBase), length).ToArray();

    private static uint ReadU32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }

    private static int ReadI32(ReadOnlySpan<byte> data, ref int offset)
    {
        int value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }
}
