using NTRModern;

namespace LibRecomp;

internal sealed class Threads(CPU cpu)
{
    private const uint ContextSP = 0x38;
    private const uint ContextPCPlus4 = 0x40;

    /// <summary>线程切换探针(<c>MM3_SWITCHLOG=1</c>):验证「快照卡在 guest 线程切换点」是否可行。</summary>
    private static readonly bool LogSwitches = Environment.GetEnvironmentVariable("MM3_SWITCHLOG") == "1";

    /// <summary>实验:新建 guest 线程时走驱动模式。<c>MM3_DRIVER=1/all/9/7</c> 可只对单个 CPU 启用。</summary>
    private static readonly string DriverSpec = Environment.GetEnvironmentVariable("MM3_DRIVER") ?? "";

    private static bool ShouldUseDriver(Processor processor) => DriverSpec switch
    {
        "1" or "all" => true,
        "9" => processor == Processor.ARM9,
        "7" => processor == Processor.ARM7,
        _ => false,
    };

    private static int s_switchCount;

    private readonly Dictionary<(uint PC, uint SP), SystemClock.HostThread> _stopped = [];
    private readonly Dictionary<SystemClock.HostThread, (uint PC, uint SP)> _saved = [];

    public void Reset()
    {
        _stopped.Clear();
        _saved.Clear();
    }

    public void SaveContext(RecompContext ctx, RecompFunc saveContext)
    {
        uint context = ctx.R0;
        saveContext(ctx);
        _saved[SystemClock.CurrentThread(cpu.Processor)] = ((cpu.Peek32(context + ContextPCPlus4) - 4) & ~1u, cpu.Peek32(context + ContextSP));
    }

    public void ReturnFromException(RecompContext ctx, uint target)
    {
        var current = SystemClock.CurrentThread(cpu.Processor);
        ContinueAt(ctx, target, _saved.Remove(current, out var saved) ? saved : null);
        cpu.Functions.IndirectJump(ctx, ctx.R14);
    }

    public void ContinueAt(RecompContext ctx, uint pc, (uint PC, uint SP)? stoppedAt)
    {
        var key = (pc & ~1u, ctx.R13);
        if (stoppedAt == key)
        {
            return;
        }

        // SWI Halt 等待期间的 IRQ 可能没有显式返回地址，IRQ LR 仍是上次的值。
        // 未切换线程时宿主会自然返回，不能把这个旧地址与当前寄存器配对存档。
        Savestate.OnThreadSwitch(cpu.Processor, ctx, pc);
        var processor = cpu.Processor;
        PcTrace.Mark(processor, 0xFFFFFFFD);
        bool reused = _stopped.Remove(key, out var target);
        if (!reused)
        {
            // 允许从函数中间恢复(即时存档读档时线程 PC 通常落在函数内部)。
            if (!cpu.Functions.CanRunFrom(pc))
            {
                uint lastPc = processor == Processor.ARM9 ? ARM9.Recomp.LastPC : ARM7.Recomp.LastPC;
                if (Environment.GetEnvironmentVariable("MM3_SKIP_BAD_THREAD") == "1")
                {
                    // 诊断/容错:快照里的 guest 线程块可能处于切换中途(PC 是数据地址)。
                    // 跳过这次切换,避免整个游戏线程崩掉;用于定位坏线程并尝试继续。
                    Console.Error.WriteLine(
                        $"[RESUME-SKIP] {processor} pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} " +
                        $"lr=0x{ctx.R14:X8} cpsr=0x{ctx.CPSR:X8} lastPc=0x{lastPc:X8}");
                    return;
                }

                throw new InvalidOperationException(
                    $"The {processor} switched to a thread at 0x{pc & ~1u:X8}, which isn't a recompiled function or a registered resume target. " +
                    $"sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} cpsr=0x{ctx.CPSR:X8} lastPc=0x{lastPc:X8}");
            }

            target = SystemClock.CreateThread(processor, () =>
            {
                if (ShouldUseDriver(processor) || cpu.Functions.DriverThreads)
                {
                    cpu.Functions.RunDriver(ctx, pc);
                }
                else
                {
                    cpu.Functions.RunFrom(ctx, pc);
                }
            });
        }

        if (LogSwitches)
        {
            int n = Interlocked.Increment(ref s_switchCount);
            if (n <= 200 || n % 1000 == 0)
            {
                Console.Error.WriteLine(
                    $"[SWITCH] #{n} {processor} pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} " +
                    $"reused={(reused ? 1 : 0)} canRunFrom={(cpu.Functions.CanRunFrom(pc) ? 1 : 0)} " +
                    $"stoppedAt={(stoppedAt is { } s ? $"0x{s.PC & ~1u:X8}/0x{s.SP:X8}" : "none")} " +
                    $"depth={_stopped.Count}");
            }
        }

        if (stoppedAt is { } at)
        {
            if (_stopped.Remove(at, out var replaced))
            {
                SystemClock.DestroyThread(replaced);
            }

            _stopped[at] = SystemClock.CurrentThread(processor);
            SystemClock.ResumeThreadAndWait(processor, target!);
        }
        else
        {
            SystemClock.ResumeThreadAndExit(processor, target!);
        }
    }
}
