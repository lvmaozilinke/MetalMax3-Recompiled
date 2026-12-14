namespace NTRModern.Wireless;

/// <summary>
/// WM 命令 opcode。
/// <para>
/// 数值来自对 <c>dswan.dll</c> 的 <c>wm_bridge_on_cmd</c> 的 switch 提取
/// （见 <c>docs/WAN_STATUS.md</c> §16）。**语义名是根据每个 case 内部实际调用的
/// <c>wm_*</c> 处理函数推断的，尚未由真实 <c>WM_CMD</c> 轨迹确认**——
/// 因此在日志里一律带 <c>?</c> 后缀，避免把推断当成事实。
/// </para>
/// </summary>
public enum WmCommandKind : byte
{
    /// <summary>0x01：调 delay + update_status（推断：初始化）。</summary>
    Init = 0x01,

    /// <summary>0x02：额外调 drop_all_guests（推断：结束/关闭）。</summary>
    End = 0x02,

    /// <summary>0x03：推断为开始扫描（case 体最长之一）。</summary>
    StartScan = 0x03,

    /// <summary>0x04：推断为停止扫描。</summary>
    StopScan = 0x04,

    /// <summary>0x05：推断为开始连接。</summary>
    StartConnect = 0x05,

    /// <summary>0x06：推断为停止连接。</summary>
    StopConnect = 0x06,

    /// <summary>0x07：只调 delay + log（推断为设置游戏信息）。</summary>
    SetGameInfo = 0x07,

    /// <summary>0x08：推断为开始做父机（PARENT）。</summary>
    StartParent = 0x08,

    /// <summary>0x09：额外调 drop_all_guests（推断为停止做父机）。</summary>
    StopParent = 0x09,

    /// <summary>0x0A：调 fill_bss（推断为设置信标/BSS）。</summary>
    SetBeacon = 0x0A,

    /// <summary>0x0B：推断为设置父机参数。</summary>
    SetParentParam = 0x0B,

    /// <summary>0x0C：调 log + update_status（推断为开始 MP）。</summary>
    StartMp = 0x0C,

    /// <summary>0x0D：额外调 drop_all_guests + rel_reset_peer（推断为停止 MP）。</summary>
    StopMp = 0x0D,

    /// <summary>0x0E：调 flush_rx（推断为设置 MP 数据，收方向）。</summary>
    SetMpData = 0x0E,

    /// <summary>0x0F：走 switch 之前的单独路径，语义未知。</summary>
    Special = 0x0F,

    /// <summary>0x10：调 log + rel_send（推断为发送 MP 数据）。</summary>
    SendMp = 0x10,

    /// <summary>不在已知表里。</summary>
    Unknown = 0xFF,
}

/// <summary>opcode 分类与命名。</summary>
public static class WmCommands
{
    /// <summary>把 opcode 归类；未列入表的返回 <see cref="WmCommandKind.Unknown"/>。</summary>
    public static WmCommandKind Classify(byte api) => api switch
    {
        0x01 => WmCommandKind.Init,
        0x02 => WmCommandKind.End,
        0x03 => WmCommandKind.StartScan,
        0x04 => WmCommandKind.StopScan,
        0x05 => WmCommandKind.StartConnect,
        0x06 => WmCommandKind.StopConnect,
        0x07 => WmCommandKind.SetGameInfo,
        0x08 => WmCommandKind.StartParent,
        0x09 => WmCommandKind.StopParent,
        0x0A => WmCommandKind.SetBeacon,
        0x0B => WmCommandKind.SetParentParam,
        0x0C => WmCommandKind.StartMp,
        0x0D => WmCommandKind.StopMp,
        0x0E => WmCommandKind.SetMpData,
        0x0F => WmCommandKind.Special,
        0x10 => WmCommandKind.SendMp,
        _ => WmCommandKind.Unknown,
    };

    /// <summary>
    /// 日志用的名字。<c>?</c> 后缀表示"语义是推断的"，<c>0x0F</c> 那条单独标 <c>special</c>。
    /// </summary>
    public static string Name(byte api) => Classify(api) switch
    {
        WmCommandKind.Init => "Init?",
        WmCommandKind.End => "End?",
        WmCommandKind.StartScan => "StartScan?",
        WmCommandKind.StopScan => "StopScan?",
        WmCommandKind.StartConnect => "StartConnect?",
        WmCommandKind.StopConnect => "StopConnect?",
        WmCommandKind.SetGameInfo => "SetGameInfo?",
        WmCommandKind.StartParent => "StartParent?",
        WmCommandKind.StopParent => "StopParent?",
        WmCommandKind.SetBeacon => "SetBeacon?",
        WmCommandKind.SetParentParam => "SetParentParam?",
        WmCommandKind.StartMp => "StartMp?",
        WmCommandKind.StopMp => "StopMp?",
        WmCommandKind.SetMpData => "SetMpData?",
        WmCommandKind.Special => "special(0x0F)",
        WmCommandKind.SendMp => "SendMp?",
        _ => $"api#0x{api:X2}",
    };

    /// <summary>
    /// 自检：表里 15 个 opcode 都要分类正确，表外的必须落到 Unknown，且 0x0F 必须是 Special。
    /// </summary>
    public static (bool Ok, string Message) SelfTest()
    {
        (byte Api, WmCommandKind Kind)[] expected =
        [
            (0x01, WmCommandKind.Init), (0x02, WmCommandKind.End),
            (0x03, WmCommandKind.StartScan), (0x04, WmCommandKind.StopScan),
            (0x05, WmCommandKind.StartConnect), (0x06, WmCommandKind.StopConnect),
            (0x07, WmCommandKind.SetGameInfo), (0x08, WmCommandKind.StartParent),
            (0x09, WmCommandKind.StopParent), (0x0A, WmCommandKind.SetBeacon),
            (0x0B, WmCommandKind.SetParentParam), (0x0C, WmCommandKind.StartMp),
            (0x0D, WmCommandKind.StopMp), (0x0E, WmCommandKind.SetMpData),
            (0x0F, WmCommandKind.Special), (0x10, WmCommandKind.SendMp),
        ];

        var bad = new List<string>();
        foreach (var (api, kind) in expected)
        {
            if (Classify(api) != kind)
            {
                bad.Add($"0x{api:X2}->{Classify(api)}≠{kind}");
            }
        }

        foreach (byte api in new byte[] { 0x00, 0x11, 0x1F, 0x7F })
        {
            if (Classify(api) != WmCommandKind.Unknown)
            {
                bad.Add($"0x{api:X2} 应为 Unknown，实际 {Classify(api)}");
            }
        }

        bool ok = bad.Count == 0;
        string message = ok
            ? $"wm opcodes ok: 16 known + 4 unknown, e.g. 0x0C -> {Name(0x0C)}"
            : "wm opcodes FAIL: " + string.Join("; ", bad);

        return (ok, message);
    }
}
