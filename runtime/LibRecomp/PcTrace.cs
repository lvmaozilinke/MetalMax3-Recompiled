using System.Buffers.Binary;
using NTRModern;

namespace LibRecomp;

/// <summary>
/// 调试用执行轨迹:把每个 guest 基本块入口写成 (processor, pc) 记录,用于对比
/// 「正常执行」与「驱动模式/读档恢复」在第几条指令开始分叉。
/// 由环境变量 <c>MM3_PCTRACE=&lt;文件路径&gt;</c> 开启,默认零开销(只读一次静态字段)。
/// <c>MM3_PCTRACE_REGS=1</c> 时额外记录 ARM7 的 R0-R14/CPSR,用于定位寄存器级分叉。
/// 伪 PC:<c>0xFFFFFFFE</c> = IRQ 进入,<c>0xFFFFFFFD</c> = 线程切换。
/// </summary>
internal static class PcTrace
{
    private static readonly string? s_path = Environment.GetEnvironmentVariable("MM3_PCTRACE");
    internal static readonly bool Enabled = s_path is not null;
    private static readonly bool s_registers = Environment.GetEnvironmentVariable("MM3_PCTRACE_REGS") == "1";
    private static readonly bool s_cycles = Environment.GetEnvironmentVariable("MM3_PCTRACE_CYCLES") == "1";
    private static readonly object s_lock = new();

    private static FileStream? s_stream;
    private static bool s_initialized;

    internal static bool IsEnabled => s_path is not null;

    public static void Note(Processor processor, RecompContext ctx, uint pc) => Write(processor, pc, ctx);

    public static void Mark(Processor processor, uint code) => Write(processor, code, null);

    private static void Write(Processor processor, uint pc, RecompContext? ctx)
    {
        if (s_path is null)
        {
            return;
        }

        bool withRegisters = s_registers && ctx is not null && processor == Processor.ARM7;
        bool withCycles = s_cycles;
        int recordSize = 5 + (withCycles ? 8 : 0) + (withRegisters ? 64 : 0);
        lock (s_lock)
        {
            EnsureOpen();
            if (s_stream is null)
            {
                return;
            }

            Span<byte> record = stackalloc byte[recordSize];
            record[0] = (byte)processor;
            BinaryPrimitives.WriteUInt32LittleEndian(record[1..], pc);
            int offset = 5;
            if (withCycles)
            {
                long cycles = processor == Processor.ARM9
                    ? NTRModern.ARM9.Scheduler.Cycles
                    : NTRModern.ARM7.Scheduler.Cycles;
                BinaryPrimitives.WriteInt64LittleEndian(record[offset..], cycles);
                offset += 8;
            }

            if (withRegisters)
            {
                Span<uint> registers =
                [
                    ctx!.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7,
                    ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14, ctx.CPSR,
                ];
                for (int i = 0; i < registers.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(record[(offset + (i * 4))..], registers[i]);
                }
            }

            s_stream.Write(record);
        }
    }

    private static void EnsureOpen()
    {
        if (s_initialized)
        {
            return;
        }

        s_initialized = true;
        try
        {
            s_stream = new FileStream(s_path!, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[PCTRACE] 无法打开 {s_path}: {e.Message}");
            s_stream = null;
        }

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Flush();
    }

    public static void Flush()
    {
        lock (s_lock)
        {
            s_stream?.Flush();
        }
    }
}
