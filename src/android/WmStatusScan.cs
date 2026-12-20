using System.Buffers.Binary;
using NTRModern.Wireless;

namespace MetalMax3.Android;

/// <summary>
/// 在 NDS 主存里按启发式搜索疑似 <c>WMStatus</c> 的位置。
/// <para>
/// 判据（全部同时满足才算候选，宁可少报也不要噪声）：
/// <code>
///   state      ∈ 0..8
///   mpSend     ∈ 0x20..0x800     （MP 单帧最大发送字节数）
///   mpRecv     ∈ 0x20..0x800
///   maxEntry   ∈ 2..16
///   aid        ∈ 0..16
///   maxSend    ∈ 0x20..0x800
/// </code>
/// 主存基址 0x02000000；只扫 4 字节对齐位置。
/// </para>
/// </summary>
internal static class WmStatusScan
{
    private const int MainRamBase = 0x02000000;
    private const int Stride = 4;

    /// <summary>在指定地址窗口里找疑似 WMStatus（用于无线单例附近，比全主存扫描干净得多）。</summary>
    public static (int Count, string Report) ScanRange(byte[] mainRam, uint start, int length, int limit = 8)
    {
        int offset = unchecked((int)(start - MainRamBase));
        if (mainRam is null || offset < 0 || offset + length > mainRam.Length)
        {
            return (0, $"0x{start:X8}+0x{length:X}: out of range");
        }

        var hits = new List<string>();
        int count = 0;

        for (int local = 0; local + WmStatusView.MinimumLength <= length; local += Stride)
        {
            var window = new ReadOnlySpan<byte>(mainRam, offset + local, WmStatusView.MinimumLength);
            uint state = BinaryPrimitives.ReadUInt32LittleEndian(window[WmStatusView.StateOffset..]);
            if (state > 8)
            {
                continue;
            }

            ushort mpSend = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.MpMaxSendSizeOffset..]);
            ushort mpRecv = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.MpMaxRecvSizeOffset..]);
            byte maxEntry = window[WmStatusView.MaxEntryOffset];
            ushort aid = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.AidOffset..]);
            if (mpSend is < 0x20 or > 0x800 || mpRecv is < 0x20 or > 0x800 || maxEntry is < 2 or > 16 || aid > 16)
            {
                continue;
            }

            count++;
            if (hits.Count < limit)
            {
                hits.Add($"0x{start + local:X8} state={state} mpSend={mpSend} mpRecv={mpRecv} maxEntry={maxEntry} aid={aid}");
            }
        }

        return (count, count == 0 ? "none in window" : string.Join(" | ", hits));
    }
    /// <summary>把一段主存按 32 位字打成十六进制，便于人工比对结构体。</summary>
    public static string Peek(byte[] mainRam, uint address, int words = 16)
    {
        int offset = unchecked((int)(address - MainRamBase));
        if (mainRam is null || offset < 0 || offset + words * 4 > mainRam.Length)
        {
            return $"0x{address:X8}: out of range";
        }

        var parts = new string[words];
        for (int i = 0; i < words; i++)
        {
            parts[i] = $"{BinaryPrimitives.ReadUInt32LittleEndian(mainRam.AsSpan(offset + i * 4)):X8}";
        }

        return $"0x{address:X8}: " + string.Join(' ', parts);
    }
    public static (int Count, string Report) Scan(byte[] mainRam, int limit = 12)
    {
        if (mainRam is null || mainRam.Length < WmStatusView.MinimumLength)
        {
            return (0, "main ram too small");
        }

        var hits = new List<string>();
        int count = 0;

        for (int offset = 0; offset + WmStatusView.MinimumLength <= mainRam.Length; offset += Stride)
        {
            var window = new ReadOnlySpan<byte>(mainRam, offset, WmStatusView.MinimumLength);

            uint state = BinaryPrimitives.ReadUInt32LittleEndian(window[WmStatusView.StateOffset..]);
            if (state > 8)
            {
                continue;
            }

            ushort mpSend = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.MpMaxSendSizeOffset..]);
            if (mpSend is < 0x20 or > 0x800)
            {
                continue;
            }

            ushort mpRecv = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.MpMaxRecvSizeOffset..]);
            if (mpRecv is < 0x20 or > 0x800)
            {
                continue;
            }

            byte maxEntry = window[WmStatusView.MaxEntryOffset];
            if (maxEntry is < 2 or > 16)
            {
                continue;
            }

            ushort aid = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.AidOffset..]);
            if (aid > 16)
            {
                continue;
            }

            ushort maxSend = BinaryPrimitives.ReadUInt16LittleEndian(window[WmStatusView.MaxSendOffset..]);
            if (maxSend is < 0x20 or > 0x800)
            {
                continue;
            }

            count++;
            if (hits.Count < limit)
            {
                hits.Add($"0x{MainRamBase + offset:X8} state={state} mpSend={mpSend} mpRecv={mpRecv} " +
                         $"maxEntry={maxEntry} aid={aid} maxSend={maxSend}");
            }
        }

        string report = count == 0
            ? "no candidate (WMStatus likely zero until the game enters its wireless flow)"
            : string.Join(" | ", hits) + (count > hits.Count ? $" | ... (+{count - hits.Count})" : "");

        return (count, report);
    }
}
