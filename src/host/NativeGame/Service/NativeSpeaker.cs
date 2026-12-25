using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

/// <summary>读取原版当前会话的名牌，空名或未解析字形时隐藏标题。</summary>
internal static class NativeSpeaker
{
    // FUN_0205C7B4 写入显示请求，FUN_0205C6B0 复制最多 15 个字形并补零。
    private const uint Enabled = 0x0219C078;
    private const uint Name = 0x0219C248;

    internal static bool IsRequested => Memory.Peek<byte>(Enabled) != 0;

    internal static string Read()
    {
        if (!IsRequested) return string.Empty;
        return ReadName(Name) ?? string.Empty;
    }

    internal static string? ReadMessageName(uint message, uint index)
    {
        if (index >= Memory.Peek<uint>(message + 0xB8)) return null;
        uint table = Memory.Peek<uint>(message + 0xB4);
        ulong entry = (ulong)table + (ulong)index * 32;
        if (entry is < 0x02000000 or > 0x023FFFFC || (entry & 3) != 0) return null;
        uint name = Memory.Peek<uint>((uint)entry);
        return name == 0 ? string.Empty : ReadName(name);
    }

    private static string? ReadName(uint address)
    {
        if (address is < 0x02000000 or > 0x023FFFE0 || (address & 1) != 0) return null;
        Span<ushort> glyphs = stackalloc ushort[16];
        for (int i = 0; i < glyphs.Length; i++)
        {
            glyphs[i] = Memory.Peek<ushort>(address + (uint)i * 2);
            if (glyphs[i] == 0) break;
        }
        string? name = NativeGlyphMap.DecodeResolved(glyphs)?.Trim();
        return name is null || name.Contains((char)10) ? null : name;
    }
}
