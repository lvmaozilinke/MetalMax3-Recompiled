using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using NTRModern;

namespace LibRecomp;

/// <summary>
/// 即时存档的捕获侧:在宿主线程请求后,让两个 CPU 各自在下一个「可重入的基本块入口」停住,
/// 导出上下文与续点 PC,同时抓取 <see cref="MachineState"/>;写完后放行。
/// 恢复侧由 <see cref="Boot"/> + <see cref="Functions.RunDriver"/> 使用同一份数据。
/// </summary>
public static class Savestate
{
    public const uint Magic = 0x4D4D3354; // "MM3T"
    // v2：快照新增 DMA/Timers/Sound 通道字段与更完整的硬件状态；旧档缺少这些块，
    // 加载后会出现无声/切图卡死，因此直接拒绝，要求重新存档。
    // v3：补齐嵌套在 IO.DMA / IO.Timers 里的通道数组状态（之前反射只抓叶字段，
    // 实际漏掉了 _channels / _all），否则读档后计时/地图切换仍会异常。
    // v5：修复捕获时先抓到的 CPU 继续执行导致「上下文旧、内存新」的不一致；
    // 旧快照可能存在坏栈/坏线程，统一拒绝并要求重新存档。
    public const int Version = 5;
    private const int PackageVersion = 6;

    /// <summary>单文件即时档包含原始 v5 快照、宿主扩展和整包摘要。</summary>
    public static byte[] Pack(byte[] snapshot, byte[] extensions)
    {
        if (snapshot.Length > 64 * 1024 * 1024 || extensions.Length is 0 or > 64 * 1024 * 1024)
            throw new InvalidDataException("即时档或扩展长度异常");
        using var stream = new MemoryStream(16 + snapshot.Length + extensions.Length + SHA256.HashSizeInBytes);
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(PackageVersion);
        WriteBlock(writer, snapshot);
        WriteBlock(writer, extensions);
        writer.Write(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        return stream.GetBuffer();
    }

    /// <summary>兼容裸快照。单文件包损坏时抛出异常，不回退到外部扩展。</summary>
    public static ReadOnlySpan<byte> Unpack(ReadOnlySpan<byte> file, out ReadOnlySpan<byte> extensions)
    {
        extensions = default;
        var data = file;
        if (data.Length < 8 || ReadWord(ref data) != Magic || ReadWord(ref data) != PackageVersion)
            return file;
        var snapshot = ReadBlock(ref data);
        extensions = ReadBlock(ref data);
        if (extensions.IsEmpty || data.Length != SHA256.HashSizeInBytes ||
            !SHA256.HashData(file[..^SHA256.HashSizeInBytes]).AsSpan().SequenceEqual(data))
            throw new InvalidDataException("即时存档包不完整或校验失败");
        return snapshot;
    }

    private static readonly ManualResetEventSlim s_snapshotReady = new(false);
    private static readonly ManualResetEventSlim s_release = new(false);
    private static readonly byte[]?[] s_contexts = new byte[2][];
    private static readonly uint[] s_resumePcs = new uint[2];

    private static byte[]? s_machine;
    private static int s_requested;
    private static int s_freeze;

    internal static bool FreezePending
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => s_freeze != 0;
    }
    private static int s_captured;
    private static int s_blocksSeen9;
    private static int s_blocksSeen7;

    /// <summary>请求一次快照。必须在非 CPU 线程上调用(例如宿主主线程)。</summary>
    public static bool Capture(out byte[] snapshot, out string message)
    {
        snapshot = [];
        s_snapshotReady.Reset();
        s_release.Reset();
        s_machine = null;
        s_contexts[0] = null;
        s_contexts[1] = null;
        s_resumePcs[0] = 0;
        s_resumePcs[1] = 0;
        Volatile.Write(ref s_captured, 0);
        Volatile.Write(ref s_freeze, 0);
        s_blocksSeen9 = 0;
        s_blocksSeen7 = 0;
        Volatile.Write(ref s_requested, 1);

        if (!s_snapshotReady.Wait(TimeSpan.FromSeconds(3)))
        {
            Volatile.Write(ref s_requested, 0);
            Volatile.Write(ref s_freeze, 0);
            s_release.Set();
            message =
                $"两个 CPU 没有在 3 秒内完成快照(ARM9={(s_contexts[0] is not null ? "已捕获" : "未捕获")}, " +
                $"ARM7={(s_contexts[1] is not null ? "已捕获" : "未捕获")}; " +
                $"ARM9 blocks={s_blocksSeen9} lastPC=0x{ARM9.Recomp.LastPC:X8}, " +
                $"ARM7 blocks={s_blocksSeen7} lastPC=0x{ARM7.Recomp.LastPC:X8})。";
            return false;
        }

        try
        {
            snapshot = BuildFile(s_machine ?? []);
            message =
                $"快照 {snapshot.Length} 字节:ARM9 0x{s_resumePcs[0]:X8},ARM7 0x{s_resumePcs[1]:X8}";
            return true;
        }
        finally
        {
            Volatile.Write(ref s_requested, 0);
            Volatile.Write(ref s_freeze, 0);
            s_release.Set();
        }
    }
    /// <summary>
    /// VBlank 回调(宿主在启动时挂到 <c>NTRModern.Video.VBlank</c>)。把「请求」变成「冻结」,
    /// 让两个 CPU 从同一个帧边界开始找可捕获点,避免单边冻结导致的 IPC 卡死。
    /// </summary>
    public static void OnVBlank()
    {
        if (Volatile.Read(ref s_requested) != 0 && Volatile.Read(ref s_freeze) == 0)
        {
            Volatile.Write(ref s_freeze, 1);
        }
    }

    /// <summary>读取快照文件,拆出机器状态与两个 CPU 的上下文/续点。</summary>
    public static bool TryValidate(ReadOnlySpan<byte> data, out string error) =>
        TryParse(data, false, out _, out _, out _, out _, out _, out error);

    public static bool TryRead(
        ReadOnlySpan<byte> data, out byte[] machine, out byte[] arm9Context, out uint arm9Pc,
        out byte[] arm7Context, out uint arm7Pc, out string error) =>
        TryParse(data, true, out machine, out arm9Context, out arm9Pc, out arm7Context, out arm7Pc, out error);

    private static bool TryParse(
        ReadOnlySpan<byte> data,
        bool materialize,
        out byte[] machine,
        out byte[] arm9Context,
        out uint arm9Pc,
        out byte[] arm7Context,
        out uint arm7Pc,
        out string error)
    {
        machine = [];
        arm9Context = [];
        arm7Context = [];
        arm9Pc = 0;
        arm7Pc = 0;
        try
        {
            data = Unpack(data, out _);
            if (ReadWord(ref data) != Magic)
            {
                error = "不是 MM3 即时存档(magic 不匹配)。";
                return false;
            }

            int version = (int)ReadWord(ref data);
            if (version != Version)
            {
                error = $"快照版本 {version} 与运行时 {Version} 不一致。";
                return false;
            }

            var snapshot = ReadBlock(ref data);
            var arm9 = ReadBlock(ref data);
            arm9Pc = ReadWord(ref data);
            var arm7 = ReadBlock(ref data);
            arm7Pc = ReadWord(ref data);
            if (materialize)
            {
                machine = snapshot.ToArray();
                arm9Context = arm9.ToArray();
                arm7Context = arm7.ToArray();
            }
            error = "";
            return true;
        }
        catch (Exception e)
        {
            error = "读快照失败: " + e.Message;
            return false;
        }
    }

    internal static bool IsFreezeRequested => Volatile.Read(ref s_freeze) != 0;

    /// <summary>生成代码在每个基本块入口调用;满足条件时停车等待宿主快照。</summary>
    internal static void OnBlock(Processor processor, RecompContext ctx, uint address)
    {
        if (Volatile.Read(ref s_freeze) == 0)
        {
            return;
        }

        if (!IsSafeCaptureAddress(processor, address))
        {
            return;
        }

        int bit = 1 << (int)processor;
        if ((Volatile.Read(ref s_captured) & bit) != 0)
        {
            return;
        }

        if (processor == Processor.ARM9)
        {
            s_blocksSeen9++;
        }
        else
        {
            s_blocksSeen7++;
        }

        Functions functions = processor == Processor.ARM9 ? CPU.ARM9.Functions : CPU.ARM7.Functions;
        if (!functions.CanRunFrom(address))
        {
            return; // 只选能重入的块,读档时才能从该 PC 继续
        }

        // 先抓 ARM7:ARM9 一旦冻结,ARM7 往往会停在等 IPC/中断的循环里,再也走不到块边界。
        if (processor == Processor.ARM9 && (Volatile.Read(ref s_captured) & 0b10) == 0)
        {
            return;
        }

        CaptureSlot(processor, ctx, address);
    }

    /// <summary>
    /// 线程切换点捕获:某些 CPU(典型是 ARM7)长期停在等待/切换路径上,不一定经过可重入块。
    /// 切换点的 ctx 已装好目标线程寄存器,读档时直接 RunDriver(ctx, pc) 即可继续。
    /// </summary>
    internal static void OnThreadSwitch(Processor processor, RecompContext ctx, uint pc)
    {
        if (Volatile.Read(ref s_freeze) == 0)
        {
            return;
        }

        // 线程切换代码(0x037Fxxxx/0x0380xxxx)正在改 guest 线程块,此刻抓内存会存下坏 PC。
        // 只允许在主存游戏代码块上捕获。
        if (!IsSafeCaptureAddress(processor, pc))
        {
            return;
        }

        int bit = 1 << (int)processor;
        if ((Volatile.Read(ref s_captured) & bit) != 0)
        {
            return;
        }

        Functions functions = processor == Processor.ARM9 ? CPU.ARM9.Functions : CPU.ARM7.Functions;
        if (!functions.CanRunFrom(pc))
        {
            return;
        }

        if (processor == Processor.ARM9 && (Volatile.Read(ref s_captured) & 0b10) == 0)
        {
            return;
        }

        CaptureSlot(processor, ctx, pc);
    }

    private static void CaptureSlot(Processor processor, RecompContext ctx, uint pc)
    {
        // IRQ/FIQ 处理函数由 BIOS.EnterIRQ 以嵌套调用身份直接调用，返回时要走
        // TryResumeAt(vector) + 异常返回流程；在这种上下文里抓快照，读档后驱动模式
        // 会把 handler 里的 pop{pc}/bx lr 当成最外层返回（LR 是异常向量 0x18），
        // 从而出现「驱动模式无法跳到 0x18」或读档后卡死。这里直接跳过异常模式。
        uint mode = ctx.CPSR & 0x1Fu;
        if (mode is 0x11u or 0x12u)
        {
            return;
        }

        int bit = 1 << (int)processor;
        s_contexts[(int)processor] = ctx.Export();
        s_resumePcs[(int)processor] = pc;
        Console.Error.WriteLine($"[CAP-BLOCK] {processor} pc=0x{pc:X8} sp=0x{ctx.R13:X8}");
        int captured = Interlocked.Or(ref s_captured, bit);
        if ((captured | bit) == 0b11)
        {
            // 两个 CPU 的上下文都来自主存游戏代码块(非 OS 调度器),此时抓内存,
            // guest 线程块不会处于线程切换中途。
            s_machine = MachineState.Capture();
            s_snapshotReady.Set();
        }
        else
        {
            // 先抓到的 CPU(按设计是 ARM7)必须停在这个块入口等另一个 CPU。
            // 否则它会继续执行并改写自己的栈/内存,而内存快照是后抓到的 CPU
            // 在更晚时刻复制下来的;读档恢复旧 PC 配上新栈,就可能跳到
            // 0x00500000 一类的垃圾地址。宿主机完成快照或超时后会 Set s_release。
            // 注意:不能只 Wait;必须告诉 SystemClock 当前 CPU 已停止,并把执行权
            // 让给另一个 CPU,否则 ARM9 会在 HandOff 里等 ARM7 而无法抓到安全块。
            SystemClock.ParkForSnapshot(processor);
            s_release.Wait(TimeSpan.FromSeconds(5));
            SystemClock.ResumeFromSnapshot(processor);
        }
    }

    /// <summary>
    /// 只接受稳定的 guest 代码块：主存，或 ARM7 共享 WRAM 中除「线程切换/中断返回
    /// trampoline」以外的区域。在 trampoline 上抓内存会把切换中途的 guest 线程块存进快照，
    /// 读档后线程 PC 会变成数据地址（0x0380733C 一类）。
    /// </summary>
    private static bool IsSafeCaptureAddress(Processor processor, uint pc)
    {
        if (pc is >= 0x02000000 and < 0x02400000)
        {
            return true;
        }

        if (processor == Processor.ARM7 && pc is >= 0x037F0000 and < 0x03810000)
        {
            return pc is < 0x037FCC00 or >= 0x037FD000;
        }

        return false;
    }

    private static byte[] BuildFile(byte[] machine)
    {
        using var stream = new MemoryStream(machine.Length + 1024);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        WriteBlock(writer, machine);
        WriteBlock(writer, s_contexts[0] ?? []);
        writer.Write(s_resumePcs[0]);
        WriteBlock(writer, s_contexts[1] ?? []);
        writer.Write(s_resumePcs[1]);
        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteBlock(BinaryWriter writer, byte[] data)
    {
        writer.Write(data.Length);
        writer.Write(data);
    }

    private static uint ReadWord(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new EndOfStreamException();
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data);
        data = data[4..];
        return value;
    }

    private static ReadOnlySpan<byte> ReadBlock(scoped ref ReadOnlySpan<byte> data)
    {
        int length = (int)ReadWord(ref data);
        if (length < 0 || length > 64 * 1024 * 1024)
        {
            throw new InvalidDataException($"快照块长度异常: {length}");
        }

        if (length > data.Length) throw new EndOfStreamException();
        var block = data[..length];
        data = data[length..];
        return block;
    }
}
