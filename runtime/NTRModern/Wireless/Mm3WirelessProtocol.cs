namespace NTRModern.Wireless;

/// <summary>
/// 《重装机兵 3》的 WM（无线管理）命令帧解析/组帧。
/// <para>
/// 帧格式来自对 dswan.dll 的静态分析（<c>wm_bridge_on_cmd</c>，见
/// docs/WAN_CROSS_PLATFORM_PLAN.md §26）：
/// <code>
///   word0: bit31..24 = 0x02（FIFO 服务号，Service 10）
///          bit15     = 附加标志
///          bit14..0  = api 号（WM 命令）
///          bit22..16 = 状态/序号
///   word1..word4: p0..p3（四个 32 位参数）
/// </code>
/// 一帧固定 5 个 word。
/// </para>
/// <para>
/// 本类只做**编解码与校验**，不解释 api 语义；语义表等真实 <c>WM_CMD</c> 轨迹到手后补
/// （见 <c>tools/capture-wan.ps1</c>）。
/// </para>
/// </summary>
public sealed class Mm3WirelessProtocol : IWirelessProtocol
{
    /// <summary>FIFO 服务号（高 8 位）。</summary>
    public const uint ServiceTag = 0x02000000u;

    /// <summary>一帧固定 5 个 word。</summary>
    public const int WordsPerFrame = 5;

    // 上下行各一份组帧缓冲:两个方向的字流互不干扰（共用会导致帧边界错位）。
    private readonly uint[] _localFrame = new uint[WordsPerFrame];
    private readonly uint[] _remoteFrame = new uint[WordsPerFrame];
    private int _localFilled;
    private int _remoteFilled;

    private long _logged;

    /// <summary>解析出一条完整命令时触发（api、四个参数、状态位）。</summary>
    public event Action<byte, uint, uint, uint, uint, byte>? CommandParsed;

    /// <summary>收到的完整帧数（诊断用）。</summary>
    public long FramesParsed { get; private set; }

    /// <summary>因服务号不匹配而被忽略的 word 数（诊断用）。</summary>
    public long WordsIgnored { get; private set; }

    /// <summary>把一条 WM 命令编码成 5 个 word（用于回注 ARM7→ARM9 FIFO）。</summary>
    public static uint[] Encode(byte api, uint p0, uint p1, uint p2, uint p3, byte state = 0)
    {
        uint header = ServiceTag | ((uint)(state & 0x7Fu) << 16) | (api & 0x7Fu);
        return new[] { header, p0, p1, p2, p3 };
    }

    /// <summary>从 word0 里取 api 号（低 15 位）。</summary>
    public static byte ParseApi(uint word) => (byte)(word & 0x7Fu);

    /// <summary>从 word0 里取状态/序号（bit22..16）。</summary>
    public static byte ParseState(uint word) => (byte)((word >> 16) & 0x7Fu);

    /// <summary>word0 是否带 FIFO 服务号。</summary>
    public static bool IsServiceWord(uint word) => (word & 0xFF000000u) == ServiceTag;

    /// <summary>
    /// 本地（ARM9 发出）一个 word。属于 WM 帧的 word 由本协议消费并转发给对端；
    /// 其它 word 交还本地固件（返回 false）。
    /// </summary>
    public bool OnLocalWord(uint word, Action<uint> sendToPeer)
    {
        if (_localFilled == 0 && !IsServiceWord(word))
        {
            WordsIgnored++;
            return false;
        }

        _localFrame[_localFilled++] = word;
        sendToPeer(word);

        if (_localFilled < WordsPerFrame)
        {
            return true;
        }

        _localFilled = 0;
        FramesParsed++;
        uint header = _localFrame[0];
        byte api = ParseApi(header);
        byte state = ParseState(header);
        CommandParsed?.Invoke(api, _localFrame[1], _localFrame[2], _localFrame[3], _localFrame[4], state);
        Log(api, _localFrame, state, "up");
        return true;
    }
    public bool OnRemoteWord(uint word, Action<uint> injectIntoArm7Fifo)
    {
        if (_remoteFilled == 0 && !IsServiceWord(word))
        {
            WordsIgnored++;
            return false;
        }

        _remoteFrame[_remoteFilled++] = word;
        injectIntoArm7Fifo(word);

        if (_remoteFilled < WordsPerFrame)
        {
            return true;
        }

        _remoteFilled = 0;
        FramesParsed++;
        uint header = _remoteFrame[0];
        byte api = ParseApi(header);
        byte state = ParseState(header);
        CommandParsed?.Invoke(api, _remoteFrame[1], _remoteFrame[2], _remoteFrame[3], _remoteFrame[4], state);
        Log(api, _remoteFrame, state, "down");
        return true;
    }

    private void Log(byte api, uint[] frame, byte state, string direction)
    {
        if (Interlocked.Increment(ref _logged) <= 200)
        {
            Console.Error.WriteLine(
                $"wm: {direction} api=0x{api:X2} ({WmCommands.Name(api)}) " +
                $"p0=0x{frame[1]:X8} p1=0x{frame[2]:X8} " +
                $"p2=0x{frame[3]:X8} p3=0x{frame[4]:X8} st={state}");
        }
    }
    /// <summary>每模拟帧一次（目前协议层不需要节拍，留空）。</summary>
    public void OnFrame(long frameIndex)
    {
    }

    /// <summary>
    /// 自检：合成 3 条命令必须被原样解析，且中间的非法 word 不能打乱帧结构。
    /// </summary>
    public static (bool Ok, string Message) SelfTest()
    {
        var protocol = new Mm3WirelessProtocol();
        var seen = new List<string>();
        protocol.CommandParsed += (api, p0, p1, p2, p3, state) =>
            seen.Add($"api=0x{api:X2} p0=0x{p0:X8} p1=0x{p1:X8} p2=0x{p2:X8} p3=0x{p3:X8} st={state}");

        foreach (uint w in Encode(0x12, 0x11223344, 0x55667788, 0x99AABBCC, 0xDDEEFF00, 0x03))
        {
            protocol.OnLocalWord(w, _ => { });
        }

        foreach (uint w in Encode(0x0F, 1, 2, 3, 4))
        {
            protocol.OnLocalWord(w, _ => { });
        }

        bool strayIgnored = !protocol.OnLocalWord(0xDEADBEEF, _ => { });

        foreach (uint w in Encode(0x1E, 0xAABBCCDD, 0, 0, 0, 0x7F))
        {
            protocol.OnLocalWord(w, _ => { });
        }

        bool ok = protocol.FramesParsed == 3
                  && strayIgnored
                  && seen.Count == 3
                  && seen[0] == "api=0x12 p0=0x11223344 p1=0x55667788 p2=0x99AABBCC p3=0xDDEEFF00 st=3"
                  && seen[1].StartsWith("api=0x0F ", StringComparison.Ordinal)
                  && seen[2] == "api=0x1E p0=0xAABBCCDD p1=0x00000000 p2=0x00000000 p3=0x00000000 st=127";

        string message = ok
            ? $"wm frame ok: {protocol.FramesParsed} frames"
            : $"wm frame FAIL: frames={protocol.FramesParsed} ignored={protocol.WordsIgnored} seen=[{string.Join(" | ", seen)}]";

        return (ok, message);
    }
}
