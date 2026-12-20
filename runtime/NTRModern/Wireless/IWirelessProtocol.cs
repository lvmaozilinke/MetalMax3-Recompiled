namespace NTRModern.Wireless;

/// <summary>
/// 无线协议适配层：决定"哪些 word 该转发给对端 / 哪些该由本端固件合成 / 对端来的 word 是否注入"。
/// <para>
/// 传输层（<see cref="UdpWirelessLink"/>）只负责把 word 可靠按序送达；真正的语义在这一层。
/// 目前只有 <see cref="PassThroughProtocol"/>（全部原样转发 + 全部注入），因为 DS 无线握手的具体语义
/// 还没逆出来（见 docs/WAN_CROSS_PLATFORM_PLAN.md §11 的 M1 抓包方案）。
/// 抓包结果到手后，新增一个实现填进 <see cref="WirelessSession.Protocol"/> 即可，不必改传输层。
/// </para>
/// </summary>
public interface IWirelessProtocol
{
    /// <summary>
    /// 游戏（ARM9）发出一个 word。
    /// 返回 true = 由本协议处理（该 word 被消费，本地 ARM7 看不到）；false = 交还给本地固件。
    /// </summary>
    bool OnLocalWord(uint word, Action<uint> sendToPeer);

    /// <summary>
    /// 对端送来一个 word。返回 true = 注入 ARM7→ARM9 FIFO；false = 丢弃（例如本地固件会自己产生等价的应答）。
    /// </summary>
    bool OnRemoteWord(uint word, Action<uint> injectIntoArm7Fifo);

    /// <summary>每模拟帧调用一次（VBlank），供协议层做自己的节拍/超时。</summary>
    void OnFrame(long frameIndex);
}

/// <summary>
/// 默认协议：完全直通。ARM9 发的全部转给对端，对端来的全部注入。
/// 这是"传输层已验证、语义未验证"阶段最合理的缺省行为。
/// </summary>
public sealed class PassThroughProtocol : IWirelessProtocol
{
    public bool OnLocalWord(uint word, Action<uint> sendToPeer)
    {
        sendToPeer(word);
        return true;
    }

    public bool OnRemoteWord(uint word, Action<uint> injectIntoArm7Fifo)
    {
        injectIntoArm7Fifo(word);
        return true;
    }

    public void OnFrame(long frameIndex)
    {
    }
}
