namespace NTRModern;

/// <summary>
/// 广域网联机(dswan)与 NTRModern 运行时之间的唯一对接面。
/// <para>
/// 宿主侧 <c>WanMultiplayer</c> 只通过这里读写模拟器的内部状态,避免把 dswan 的
/// P/Invoke 细节扩散到运行时里。这里暴露的四项能力分别是:
/// 4MB 主存裸指针来源、ARM9→ARM7 FIFO 发送拦截、ARM7→ARM9 FIFO 注入、固件 MAC 改写。
/// </para>
/// </summary>
public static class WanHooks
{
    /// <summary>
    /// 单人模式金手指位掩码。只有对应位被置位时,重编译的 ARM9 代码才会走
    /// 「金手指补丁」分支;联机模式下宿主保持 0,保证补丁零生效。
    /// </summary>
    public static ulong ActiveCheatFlags;

    /// <summary>4MB 主存(NDS Main RAM)托管数组,供宿主固定(pin)后交给 dswan。</summary>
    public static byte[] MainRam => MainMemory.Data;

    /// <summary>
    /// ARM9 发送 IPC FIFO 的拦截器。返回 true 表示该 word 已被联机模块消费,
    /// 不再转发给 ARM7。设置为 null 即卸载。
    /// </summary>
    public static Func<uint, bool>? Arm9FifoSendInterceptor
    {
        get => IPC.Arm9FifoSendInterceptor;
        set => IPC.Arm9FifoSendInterceptor = value;
    }

    /// <summary>把一条「ARM7 → ARM9」的 IPC FIFO word 注入本地 IPC 链路。</summary>
    public static void InjectArm7ToArm9Fifo(uint word) => IPC.InjectArm7ToArm9Fifo(word);

    /// <summary>诊断:从 ARM9 侧把 word 写进 IPC FIFO（用于验证 IPC→协议解码链路）。</summary>
    public static void SendFromArm9(uint word) => IPC.Send(Processor.ARM9, word);

    /// <summary>
    /// 改写固件镜像里的 6 字节 MAC 地址(并重算 wifi 校准区 CRC16),
    /// 并同步覆写 NDS 主存 0x02FFFCF4 (OS_GetMacAddress 读取的缓存区) 与
    /// 0x0227AF30 (MM3 无线单例 0x0227AE74+0xBC 在开机静态构造 FUN_020DDBD4 时缓存的本机 MAC),
    /// 确保游戏已启动后再开启联机时 Host 与 Guest 的本地 MAC 与 dswan 身份完全一致且互不相同。
    /// </summary>
    public static void SetFirmwareMacAddress(ReadOnlySpan<byte> mac6)
    {
        Firmware.SetMacAddress(mac6);
        if (mac6.Length >= 6)
        {
            mac6[..6].CopyTo(MainMemory.Data.AsSpan(0x3FFCF4, 6));
            mac6[..6].CopyTo(MainMemory.Data.AsSpan(0x27AF30, 6));
        }
    }
}
