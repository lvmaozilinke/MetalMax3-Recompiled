using System.Runtime.ExceptionServices;

namespace NTRModern;

/// <summary>
/// Experiment (MM3_CTXPARK): thrown by a parked activation when the guest switches it back in. Hardware never returns
/// from <c>OS_LoadContext</c>; the thread resumes at its own saved PC, so the host stack that requested the switch must
/// be dropped and re-entered at that PC instead of continuing after the call (PC_REPORT §766.6/§888).
/// </summary>
public sealed class ActivationRestart(uint pc, uint sp, uint[] regs, uint cpsr) : Exception($"activation restart at 0x{pc:X8}")
{
    public uint PC { get; } = pc;

    public uint SP { get; } = sp;

    /// <summary>R0..R14 as saved in the guest's own context block.</summary>
    public uint[] Regs { get; } = regs;

    public uint CPSR { get; } = cpsr;

}

/// <summary>
/// Experiment (MM3_LOOP7): thrown by the guest's context switch when one host thread per CPU is used. The shared
/// context already holds the switched-to task's registers; the execution loop only has to continue at that task's PC
/// instead of parking a host activation (PC_REPORT §889, THREADMODEL_PLAN.md).
/// </summary>
public sealed class ThreadYield(uint pc, uint block, uint awayBlock, uint sp, uint cpsr, uint callerLr = 0, uint stackPc = 0) : Exception($"thread yield to 0x{pc:X8}")
{
    public uint PC { get; } = pc;

    /// <summary>Guest task block the switch is going to (0 when unknown).</summary>
    public uint Block { get; } = block;

    /// <summary>Guest task block the switch is leaving (diagnostics).</summary>
    public uint AwayBlock { get; } = awayBlock;

    public uint SP { get; } = sp;

    public uint CPSR { get; } = cpsr;

    /// <summary>The guest LR at the moment of the switch - i.e. the interrupted call chain's continuation.
    /// Must be captured at the throw site: by the time the exception is caught the shared context has been rewritten
    /// by the frames in between (PC_REPORT §921.10).</summary>
    public uint CallerLR { get; } = callerLr;

    /// <summary>The continuation read from the guest stack (a return address of the interrupted chain). This is the
    /// value that actually describes where the chain must resume (PC_REPORT §921.13).</summary>
    public uint StackPC { get; } = stackPc;
}

internal static class SystemClock
{
    public const long CyclesPerSecond = 67027964;
    public const long BusCycle = 2;
    // How far one CPU may run ahead of the other before the clock hands off. One scanline is cycle-exact but
    // forces a host thread handshake every ~2k cycles (~8k/s in practice, which is most of the runtime's cost);
    // a larger lead trades cross-CPU skew for throughput.
    public static readonly long MaxLead = ParseLead();

    private static long ParseLead()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_MAXLEAD");
        if (text is { Length: > 0 }
            && (long.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out long hex) && hex > 0
                || long.TryParse(text, out long dec) && dec > 0))
        {
            return long.TryParse(text, out long plain) && plain > 0 ? plain : long.Parse(text, System.Globalization.NumberStyles.HexNumber);
        }

        return Video.CyclesPerLine;
    }

    private const int StackSize = 64 * 1024 * 1024;

    private static readonly List<Event> Events = [];
    private static readonly List<HostThread> Threads = [];
    private static readonly HostThread?[] Current = new HostThread?[2];
    private static readonly Func<bool>?[] WakeConditions = new Func<bool>?[2];
    private static readonly bool[] IsStopped = new bool[2];

    /// <summary>Diagnostics only: whether the given CPU currently has no running host thread.</summary>
    public static bool IsStoppedFor(Processor processor) => IsStopped[(int)processor];

    /// <summary>Diagnostics: whether the given CPU's current activation is blocked in a resume wait (the CPU still
    /// exists but is not executing guest code).</summary>
    public static bool IsCurrentWaiting(Processor processor)
    {
        var thread = Current[(int)processor];
        return thread is not null && thread.WaitingForResume;
    }

    /// <summary>Diagnostics (MM3_STOPRELEASE): how many times a stopping CPU released a stranded partner.</summary>
    public static long StopReleases;

    /// <summary>Diagnostics (MM3_IRQPARK): how many parked waits were ended by a pending interrupt.</summary>
    private static long s_irqPark;

    /// <summary>
    /// Experiment (MM3_STOPRELEASE=1): when a CPU is marked stopped, release the partner activation that is blocked
    /// in a resume wait. On hardware the partner keeps executing (interrupts still arrive); in this cooperative model
    /// it simply never gets its hand-off back, so both CPUs freeze (PC_REPORT §765.2).
    /// </summary>
    private static void WakeWaitingPartner(Processor processor)
    {
        if (Environment.GetEnvironmentVariable("MM3_STOPRELEASE") != "1")
        {
            return;
        }

        var partner = Current[(int)Other(processor)];
        if (partner is null || !partner.WaitingForResume)
        {
            return;
        }

        partner.WaitingForResume = false;
        Interlocked.Increment(ref StopReleases);
        partner.Wake("wake-partner");
    }

    /// <summary>Diagnostics (MM3_PAIRWAKE): how many mutually-waiting stalls were broken by letting one side run.</summary>
    public static long PairWakes;

    /// <summary>True when both CPUs' current activations are blocked in a resume wait (an impossible state on
    /// hardware: at least one CPU always runs). Experiment MM3_PAIRWAKE=1 lets the caller continue instead of
    /// waiting forever (PC_REPORT §783).</summary>
    private static int s_pairLog;

    /// <summary>Diagnostics (MM3_PAIRLOG=1): log when both CPUs end up blocked at the same time, with each side's
    /// recent block addresses, so a port-side lost release can be told apart from genuine guest-side waiting.</summary>
    private static void LogPairedWait(Processor self)
    {
        if (Environment.GetEnvironmentVariable("MM3_PAIRLOG") != "1" || s_pairLog++ >= 20)
        {
            return;
        }

        static string Recent(Processor p)
            => string.Join(" ", System.Array.ConvertAll(NTRModern.RecentAddresses.Recent(p, 3), a => $"0x{a:X8}"));
        Sink?.Invoke($"PAIRLOG self={self} partner={Other(self)} "
            + $"cycles={CyclesOf(self)}/{CyclesOf(Other(self))} "
            + $"selfRecent=[{Recent(self)}] partnerRecent=[{Recent(Other(self))}]");
    }

    private static bool PartnerAlsoWaiting(Processor self)
    {
        var partner0 = Current[(int)Other(self)];
        if (partner0 is not null && partner0.WaitingForResume)
        {
            LogPairedWait(self);
        }

        if (Environment.GetEnvironmentVariable("MM3_PAIRWAKE") != "1")
        {
            return false;
        }

        // Only once the guest has started its timers: during boot the two CPUs legitimately wait on each other.
        if ((Hardware.TimersOf(self).ReadControl(0) & 0x80) == 0)
        {
            return false;
        }

        var partner = Current[(int)Other(self)];
        return partner is not null && partner.WaitingForResume;
    }

    /// <summary>Pump the clock while both CPUs are blocked (an impossible state on hardware): advance this CPU's
    /// cycles and process due events until the partner is released or we are woken (PC_REPORT §783).</summary>
    private static void PumpWhilePartnerWaits(Processor self, HostThread current)
    {
        long n = Interlocked.Increment(ref PairWakes);
        if (n <= 12)
        {
            Sink?.Invoke($"PAIRWAKE myself={self} cycles={CyclesOf(self)}/{CyclesOf(Other(self))}");
        }

        while (!current.Running.Wait(1))
        {
            ThrowIfStopping(current);
            CyclesOf(self) += CyclesPerSecond / 2000;
            RunDueEvents();
            if (!PartnerAlsoWaiting(self))
            {
                break;
            }
        }
    }

    /// <summary>Diagnostics: per-CPU stopped/blocked/cycle snapshot used to characterise a freeze.</summary>
    public static string StallState()
    {
        var a9 = Current[(int)Processor.ARM9];
        var a7 = Current[(int)Processor.ARM7];
        static string R(Processor p)
        {
            var r = RecentAddresses.Recent(p, 3);
            return r.Length == 0 ? "-" : string.Join(",", System.Array.ConvertAll(r, a => a.ToString("X8")));
        }

        return $"a9 wait={a9?.WaitingForResume} stopped={IsStopped[0]} cyc={CyclesOf(Processor.ARM9)} rec=[{R(Processor.ARM9)}] | "
            + $"a7 wait={a7?.WaitingForResume} stopped={IsStopped[1]} cyc={CyclesOf(Processor.ARM7)} rec=[{R(Processor.ARM7)}]";
    }

    private static readonly System.Diagnostics.Stopwatch s_startedAt = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Diagnostics (MM3_WAITDUMP): activations currently blocked in a resume wait, with where they came from.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> s_waitingNow = new();

    private static long s_lastWakeTicks;
    private static long s_wakeCount;

    /// <summary>Diagnostics: (seconds since the last activation release, total releases).</summary>
    public static (double SinceLast, long Total, int Waiting) WakeStats()
    {
        long last = Interlocked.Read(ref s_lastWakeTicks);
        double since = last == 0 ? -1 : (System.Diagnostics.Stopwatch.GetTimestamp() - last) / (double)System.Diagnostics.Stopwatch.Frequency;
        return (since, Interlocked.Read(ref s_wakeCount), s_waitingNow.Count);
    }

    /// <summary>Records that this host thread entered a resume wait.</summary>
    private static void NoteWaitEnter(Processor processor, HostThread thread)
    {
        if (Environment.GetEnvironmentVariable("MM3_WAITDUMP") == "1")
        {
            s_waitingNow[Environment.CurrentManagedThreadId] = $"{processor} origin={thread.Origin}";
        }
    }

    /// <summary>Records that this host thread left its resume wait.</summary>
    private static void NoteWaitLeave()
    {
        if (Environment.GetEnvironmentVariable("MM3_WAITDUMP") == "1")
        {
            s_waitingNow.TryRemove(Environment.CurrentManagedThreadId, out _);
        }
    }


    /// <summary>Diagnostics: every host thread currently blocked in a resume wait.</summary>
    public static string WaitingDump()
        => string.Join(" | ", s_waitingNow.Select(kv => $"tid={kv.Key} {kv.Value}"));

    private static Exception? _failure;
    private static bool _isFinished;
    private static CountdownEvent? _runningCPUs;
    private static int _untimedDepth;

    /// <summary>Diagnostics: how deep we are inside an untimed section (events are suppressed there).</summary>
    public static int UntimedDepth => _untimedDepth;

    public static ref long CyclesOf(Processor processor)
    {
        if (processor == Processor.ARM9)
        {
            return ref ARM9.Scheduler.Cycles;
        }

        return ref ARM7.Scheduler.Cycles;
    }

    /// <summary>Makes the given CPU check for interrupts at its very next block boundary.</summary>
    private static int s_ricLog;

    public static void RequestInterruptCheck(Processor processor)
    {
        ref long nextEvent = ref NextEventOf(processor);
        long cycles = processor == Processor.ARM9 ? ARM9.Scheduler.Cycles : ARM7.Scheduler.Cycles;
        bool pull = nextEvent > cycles;
        if (pull)
        {
            nextEvent = cycles;
        }

        if (Environment.GetEnvironmentVariable("MM3_RICLOG") == "1"
            && (s_ricLog < 40 || (s_ricLog % 2000) == 0))
        {
            var hi = Hardware.InterruptsOf(processor);
            Console.Error.WriteLine(
                $"RIC n={s_ricLog} {processor} cycles={cycles} next={nextEvent} pulled={pull} "
                + $"ie=0x{hi.IE:X8} if=0x{hi.IF:X8} ime={hi.IME} pend={hi.IsPending}");
        }
        s_ricLog++;
    }

    public static ref long NextEventOf(Processor processor)
    {
        if (processor == Processor.ARM9)
        {
            return ref ARM9.Scheduler.NextEvent;
        }

        return ref ARM7.Scheduler.NextEvent;
    }

    public static Event CreateEvent(Action<long> callback)
    {
        var scheduledEvent = new Event(callback);
        Events.Add(scheduledEvent);
        return scheduledEvent;
    }

    public static void Run(Action arm9, Action arm7)
    {
        (_failure, _isFinished) = (null, false);
        Array.Clear(WakeConditions);
        Array.Clear(IsStopped);
        Threads.Clear();
        using var runningCPUs = new CountdownEvent(2);
        _runningCPUs = runningCPUs;
        Current[(int)Processor.ARM9] = CreateThread(Processor.ARM9, () =>
        {
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1") Console.Error.WriteLine("ROOT-FN ARM9 enter");
            arm9();
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1") Console.Error.WriteLine("ROOT-FN ARM9 exit");
        }, "root-arm9");
        Current[(int)Processor.ARM7] = CreateThread(Processor.ARM7, () =>
        {
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1") Console.Error.WriteLine("ROOT-FN ARM7 enter");
            arm7();
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1") Console.Error.WriteLine("ROOT-FN ARM7 exit");
        }, "root-arm7");
        // Experiment (MM3_ARM7FIRST=1): on hardware both CPUs start together, and the ARM7 boot stub has already copied
        // the cartridge payload into main RAM by the time the ARM9 decompresses it. Measured order in the port is the
        // opposite (PC_REPORT §914.8/§914.19), so start the ARM7 root first and give it a head start.
        if (Environment.GetEnvironmentVariable("MM3_ARM7FIRST") == "1")
        {
            Current[(int)Processor.ARM7]!.Wake("root-arm7");
            Thread.Sleep(2);
            Current[(int)Processor.ARM9]!.Wake("root-arm9");
        }
        else
        {
            Current[(int)Processor.ARM9]!.Wake("root-arm9");
        }
        runningCPUs.Wait();

        _isFinished = true;
        foreach (var thread in Threads)
        {
            thread.Wake("start-thread");
            thread.Thread.Join();
        }

        if (_failure is not null)
        {
            ExceptionDispatchInfo.Capture(_failure).Throw();
        }
    }

    public static HostThread CurrentThread(Processor processor) => Current[(int)processor]!;

    private static readonly Queue<HostThread>[] Runnable = [new(), new()];

    /// <summary>Queues an activation that became runnable (e.g. because an enabled interrupt woke a parked CPU).
    /// The scheduler releases it on the next normal hand-off instead of switching inside the interrupt path
    /// (PC_REPORT §644).</summary>
    public static void EnqueueRunnable(Processor processor, HostThread thread)
    {
        Runnable[(int)processor].Enqueue(thread);
        // If the CPU has no live activation at all, nobody will ever hand off to it, so start it right here:
        // setting Current and releasing the resume semaphore is non-blocking and safe while it is stopped.
        if (IsStopped[(int)processor])
        {
            TryStartPending(processor);
        }
    }

    private static bool TryStartPending(Processor processor)
    {
        if (Runnable[(int)processor].Count == 0) return false;
        var next = Runnable[(int)processor].Dequeue();
        IsStopped[(int)processor] = false;
        Current[(int)processor] = next;
        next.Wake("runend-next");
        return true;
    }

    public static HostThread CreateThread(Processor processor, Action code, string origin = "root")
    {
        var thread = new HostThread(processor, self => Run(processor, code, self));
        thread.Origin = origin;
        Threads.Add(thread);
        thread.Thread.Start();
        return thread;
    }

    /// <summary>
    /// Creates a host thread that blocks on its own resume semaphore before executing anything, so it can be parked under
    /// a key and resumed later like any other activation (PC_REPORT §241/§242).
    /// </summary>
    public static HostThread CreateParkedThread(Processor processor, Action code)
    {
        var thread = new HostThread(processor, self =>
        {
            self.Running.Wait();
            Run(processor, code, self);
        });
        thread.Origin = "parked";
        Threads.Add(thread);
        thread.Thread.Start();
        return thread;
    }


    /// <summary>Waits for a resume, first spinning briefly: in the common ping-pong case the partner releases this
    /// activation before we block, so a kernel wait is unnecessary. Falls back to the blocking wait otherwise.</summary>
    private static void WaitForResume(HostThread thread)
    {
        int spins = 0;
        while (!thread.Running.Wait(0))
        {
            if (++spins > 200)
            {
                thread.Running.Wait();
                return;
            }

            Thread.SpinWait(20);
        }
    }

    public static void ResumeThreadAndWait(Processor processor, HostThread thread)
    {
        var current = Current[(int)processor]!;
        Current[(int)processor] = thread;
        thread.Wake("revive/other");
        // Experiment (MM3_HANDOFF_WD=<ms>): a watchdog on the hand-off wait. If the partner never wakes us (it may be
        // marked stopped), continue anyway instead of blocking forever (PC_REPORT §762.1).
        // Experiment (MM3_PARKTICK=1): a guest thread blocking on a message queue must not freeze its CPU's clock.
        // Only applied once the guest has started its hardware timers (TM0 enabled), so the boot sequence's timing
        // is untouched (PC_REPORT §780).
        // Gate: only once this CPU has started its own hardware timers, so the boot timing is untouched.
        bool parkTick = Environment.GetEnvironmentVariable("MM3_PARKTICK") == "1"
            && !IsStopped[(int)processor]
            && (Hardware.TimersOf(processor).ReadControl(0) & 0x80) != 0;
        // MM3_CLOCKPUMP: an unconditional clock pump. MM3_PARKTICK is gated on timer0 being enabled, so a CPU
        // parked before/without its timers freezes at 0 MHz and no interrupt can ever wake it (the ARM7 WFI
        // deadlock). This variant runs the pump regardless of timer state: advance cycles, run due events, and
        // deliver a pending enabled interrupt through the guest's own parked-IRQ path so its handler progresses.
        bool clockPump = Environment.GetEnvironmentVariable("MM3_CLOCKPUMP") == "1"
            && !IsStopped[(int)processor];
        parkTick |= clockPump;
        string? wdText = Environment.GetEnvironmentVariable("MM3_HANDOFF_WD");
        bool woken = true;
        current.WaitingForResume = true;
        if (Environment.GetEnvironmentVariable("MM3_WAKE_LOG") == "1")
        {
            Console.Error.WriteLine(
                $"PARK-WAIT {processor} tid={current.Tid} origin={current.Origin} -> target tid={thread.Tid} origin={thread.Origin} clockPump={clockPump} parkTick={parkTick}");
        }
        NoteWaitEnter(processor, current);
        if (parkTick)
        {
            bool irqPark = Environment.GetEnvironmentVariable("MM3_IRQPARK") == "1";
            while (!current.Running.Wait(1))
            {
                ThrowIfStopping(current);
                CyclesOf(processor) += CyclesPerSecond / 2000;
                RunDueEvents();

                // CLOCKPUMP: deliver a pending enabled interrupt using the parked activation's own guest registers.
                // This is what a real CPU does when WFI is woken - the guest IRQ handler runs, clears IF, and can
                // resume/wake waiting threads. Without it the parked CPU never observes its own interrupts.
                if (clockPump && DeliverParkedIrq is not null)
                {
                    var pumpIrq = Hardware.InterruptsOf(processor);
                    if ((pumpIrq.IME & 1) != 0 && (pumpIrq.IE & pumpIrq.IF) != 0)
                    {
                        try { DeliverParkedIrq(processor, current); }
                        catch (Exception pumpIrqError)
                        {
                            Sink?.Invoke($"CLOCKPUMP-IRQ {pumpIrqError.GetType().Name}: {pumpIrqError.Message}");
                        }
                    }
                }

                // Experiment (MM3_PARKIRQ=1): a parked CPU still has to take its enabled interrupts, otherwise the
                // guest's timer tick, message posts and wakeups all stop (PC_REPORT §882/§883). The hook runs the
                // guest's IRQ path with this activation's own saved registers and continues in place.
                if (Environment.GetEnvironmentVariable("MM3_PARKIRQ") == "1" && DeliverParkedIrq is not null)
                {
                    var parkIrq = Hardware.InterruptsOf(processor);
                    if ((parkIrq.IME & 1) != 0 && (parkIrq.IE & parkIrq.IF) != 0)
                    {
                        bool delivered;
                        try
                        {
                            delivered = DeliverParkedIrq(processor, current);
                        }
                        catch (Exception parkIrqError)
                        {
                            Sink?.Invoke($"PARKIRQ-ERR {parkIrqError.GetType().Name}: {parkIrqError.Message}");
                            delivered = false;
                        }

                        if (delivered)
                        {
                            continue;
                        }
                    }
                }

                // Experiment (MM3_TIMERPUMP=1): while this CPU is parked, an enabled timer interrupt has nobody to
                // take it, so the guest's timer-chain dispatch never runs and every deadline in the chain starves.
                // Run the dispatch routine here, on the parked thread, exactly where the IRQ handler would run it.
                if (Environment.GetEnvironmentVariable("MM3_TIMERPUMP") == "1" && TimerChainPump is not null)
                {
                    var chainIrq = Hardware.InterruptsOf(processor);
                    if (processor == Processor.ARM7
                        && (chainIrq.IME & 1) != 0
                        && (chainIrq.IE & chainIrq.IF & 0x10u) != 0)
                    {
                        NoParkDepth++;
                        try
                        {
                            TimerChainPump();
                        }
                        catch (Exception chainError)
                        {
                            Sink?.Invoke($"CHAINPUMP-FAIL {chainError.GetType().Name}: {chainError.Message}");
                        }
                        finally
                        {
                            NoParkDepth--;
                        }

                        if (Interlocked.Increment(ref s_chainPumps) <= 12)
                        {
                            Sink?.Invoke($"CHAINPUMP n={s_chainPumps} if=0x{chainIrq.IF:X8} cycles={CyclesOf(processor)}");
                        }
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_IDLESCHED") == "1"
                    && IdleScheduler is not null
                    && (!long.TryParse(Environment.GetEnvironmentVariable("MM3_IDLESCHED_MIN"), out long idleMin)
                        || CyclesOf(processor) >= idleMin)
                    && (!double.TryParse(Environment.GetEnvironmentVariable("MM3_IDLESCHED_AFTER"), out double idleAfter)
                        || s_startedAt.Elapsed.TotalSeconds >= idleAfter))
                {
                    try { IdleScheduler(); }
                    catch (Exception schedError) { Sink?.Invoke($"IDLESCHED-FAIL {schedError.GetType().Name}"); }
                }

                if (Environment.GetEnvironmentVariable("MM3_TICKPUMP") == "1" && TimerTickPump is not null)
                {
                    while (Interlocked.Read(ref s_coalescedTimerTicks) > 0)
                    {
                        Interlocked.Decrement(ref s_coalescedTimerTicks);
                        try { TimerTickPump(); }
                        catch (Exception tickError) { Sink?.Invoke($"TICKPUMP-FAIL {tickError.GetType().Name}"); }
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_IRQPARKDELIVER") == "1" && DeliverInterrupt is not null)
                {
                    var pend = Hardware.InterruptsOf(processor);
                    if ((pend.IE & pend.IF) != 0 && (pend.IME & 1) != 0)
                    {
                        if (Interlocked.Increment(ref s_irqPark) <= 12)
                        {
                            Sink?.Invoke($"IRQDELIVER {processor} if=0x{pend.IF:X8} ie=0x{pend.IE:X8} cycles={CyclesOf(processor)}");
                        }

                        try { DeliverInterrupt(processor); }
                        catch (Exception deliverError)
                        {
                            Sink?.Invoke($"IRQDELIVER-FAIL {processor} {deliverError.GetType().Name}: {deliverError.Message}");
                        }

                        continue;
                    }
                }

                // Hardware: a CPU parked in WFI is woken by an enabled pending interrupt (melonDS CPUStop_Sleep).
                if (irqPark)
                {
                    var irq = Hardware.InterruptsOf(processor);
                    if ((irq.IE & irq.IF) != 0 && (irq.IME & 1) != 0)
                    {
                        if (Interlocked.Increment(ref s_irqPark) <= 12)
                        {
                            Sink?.Invoke($"IRQPARK {processor} if=0x{irq.IF:X8} ie=0x{irq.IE:X8} cycles={CyclesOf(processor)}");
                        }

                        break;
                    }
                }
            }
        }
        else if (wdText is { Length: > 0 } && int.TryParse(wdText, out int wdMs) && wdMs > 0)
        {
            woken = current.Running.Wait(wdMs);
            if (!woken)
            {
                Sink?.Invoke($"HANDOFF-TIMEOUT ms={wdMs}");
            }
        }
        else
        {
            WaitForResume(current);
        }

        NoteWaitLeave();

        current.WaitingForResume = false;

        ThrowIfStopping(current);
    }

    public static void ResumeThreadAndExit(Processor processor, HostThread thread)
    {
        Current[(int)processor] = thread;
        throw new ThreadTerminated(thread);
    }

    public static void DestroyThread(HostThread thread)
    {
        thread.IsDestroyed = true;
        thread.Wake("revive/other");
        thread.Thread.Join();
    }

    public static void RunUntimed(Processor self, Action work)
    {
        long cycles = CyclesOf(self);
        NextEventOf(self) = long.MaxValue;
        _untimedDepth++;
        try
        {
            work();
        }
        finally
        {
            CyclesOf(self) = cycles;
            _untimedDepth--;
            if (_untimedDepth == 0)
            {
                NextEventOf(self) = Limit(self);
            }
        }
    }

    /// <summary>Profiling counters for the clock hand-off loop.</summary>
    private static int s_irqWakeLog;
    private static int s_wfiResumeLog;

    /// <summary>Installed by LibRecomp so the clock can hand a parked CPU to a pending interrupt.</summary>
    public static Func<Processor, bool>? WakePartner;

    /// <summary>Experiment hook (MM3_IRQPARKDELIVER): delivers a pending interrupt to a parked CPU *inside the
    /// waiting host thread* (no cross-thread wake), by running the IRQ handler on the parked context.</summary>
    public static Action<Processor>? DeliverInterrupt;

    /// <summary>Experiment hook (MM3_IDLESCHED): runs the guest scheduler (FUN_037FC430) from the waiting thread so
    /// the CPU always has an activation executing guest code (PC_REPORT §833).</summary>
    public static Action? IdleScheduler;

    /// <summary>Diagnostics (MM3_RUNEND_UNWIND): returns the pending unwind targets for a CPU, or null when clean.</summary>
    public static Func<Processor, string?>? UnwindProbe;

    /// <summary>Diagnostics: how many times the guest scheduler was run from a yield point.</summary>
    public static long IdleSchedulerRuns;

    /// <summary>Experiment hook (MM3_TICKPUMP): runs the SDK's tick updater (FUN_037FDA78) from the waiting host
    /// thread, so the software tick keeps advancing at the hardware rate even while the CPU is parked.</summary>
    public static Action? TimerTickPump;

    /// <summary>Experiment hook (MM3_TIMERPUMP): runs the guest's timer-chain dispatch (the body of the hardware
    /// timer IRQ handler, FUN_037FDF14) from the waiting host thread, so deadlines in the chain keep being served
    /// while no activation is executing (PC_REPORT §882).</summary>
    public static Action? TimerChainPump;

    /// <summary>Number of timer-chain dispatches performed from a parked wait loop.</summary>
    public static long ChainPumps => Interlocked.Read(ref s_chainPumps);

    private static long s_chainPumps;

    /// <summary>Experiment hook (MM3_PARKIRQ): delivers a pending interrupt to a parked activation, using the
    /// activation's own saved registers. Returns true when the interrupt was delivered.</summary>
    public static Func<Processor, HostThread, bool>? DeliverParkedIrq;

    /// <summary>Non-zero while a host-side pump is running guest code on a parked activation: context switches must
    /// continue in place instead of parking the already-parked thread a second time.</summary>
    public static int NoParkDepth;

    private static long s_coalescedTimerTicks;

    /// <summary>Records one timer0 interrupt that was coalesced into an already-set IF bit (MM3_TICKPUMP).</summary>
    public static void NoteCoalescedTimerTick() => Interlocked.Increment(ref s_coalescedTimerTicks);

    /// <summary>Number of coalesced timer ticks still to be applied.</summary>
    public static long CoalescedTimerTicks => Interlocked.Read(ref s_coalescedTimerTicks);

    /// <summary>Experiment hook (MM3_IDLEREVIVE): revives a parked activation on the idle path.</summary>
    public static Func<Processor, bool>? ReviveParked;

    /// <summary>Experiment hook (MM3_CPUIDLE): executes the guest's idle code for a CPU that has no activation left,
    /// so interrupts are actually delivered and the guest keeps making progress (PC_REPORT §725).</summary>
    public static Action<Processor>? IdleRun;

    /// <summary>Diagnostics: single ordered log sink shared with the boot layer (PC_REPORT §743).</summary>
    public static Action<string>? Sink;

    /// <summary>Experiment (MM3_KEEPALIVE): runs the guest's idle code inside Run so the thread stays Current and the
    /// hand-off bookkeeping stays consistent (PC_REPORT §746).</summary>
    public static Action<Processor>? KeepAlive;

    public static long Spins;
    public static long HandOffs;
    public static long PartnerStoppedSpins;
    private static long s_syncEnters, s_syncBreaks, s_syncHandoffs;
    private static readonly int[] s_liveThreads = new int[2];

    private static void TraceSync(Processor self, string why)
    {
        if (Environment.GetEnvironmentVariable("MM3_SYNCTRACE") != "1") return;
        try
        {
            System.IO.File.AppendAllText(@"C:\Games\MM3\work\synctrace.log",
                $"{why} {self} enters={s_syncEnters} breaks={s_syncBreaks} handoffs={s_syncHandoffs} "
                + $"cyc={CyclesOf(self)} limit={Limit(self)} otherCyc={CyclesOf(Other(self))} "
                + $"otherStopped={IsStopped[(int)Other(self)]}{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>Experiment (MM3_KEEPALIVE_NOSYNC): release the partner without waiting, so a partner that is itself
    /// blocked can still make progress (PC_REPORT §750).</summary>
    public static void YieldOnly(Processor self)
    {
        var other = Other(self);
        if (!IsStopped[(int)other])
        {
            Current[(int)other]?.Wake("sync-other");
        }
    }

    public static void Synchronize(Processor self)
    {
        if (_untimedDepth > 0)
        {
            return;
        }

        while (true)
        {
            Spins++;
            s_syncEnters++;
            RunDueEvents();
            if (CyclesOf(self) < Limit(self))
            {
                s_syncBreaks++;
                if (false) TraceSync(self, "BREAK");
                break;
            }

            if (!IsStopped[(int)Other(self)])
            {
                HandOffs++;
                s_syncHandoffs++;
                if (false) TraceSync(self, "HANDOFF");
                HandOff(self);
            }
            else
            {
                PartnerStoppedSpins++;

                // A CPU parked in WFI keeps its clock running on hardware: its timers still expire and the resulting
                // interrupt wakes it. Here a parked CPU has no host thread, so its cycle counter is frozen and its
                // timers never fire (PC_REPORT §471). Catch the parked partner up to our own cycle count; the next
                // RunDueEvents() then processes its timers, raising IF for the WakePartner hook (§470) to act on.
                if (Environment.GetEnvironmentVariable("MM3_CLOCKWAKE") == "1")
                {
                    var parkedPartner = Other(self);
                    ref long parkedCycles = ref CyclesOf(parkedPartner);
                    long selfCycles = CyclesOf(self);
                    if (parkedCycles < selfCycles)
                    {
                        parkedCycles = selfCycles;
                    }
                }

                // On hardware an enabled, pending interrupt wakes a CPU parked in WFI. A parked partner here has no
                // host thread, so nothing ever delivers its interrupt and the two CPUs deadlock (PC_REPORT §467/§469).
                if (WakePartner is not null && Environment.GetEnvironmentVariable("MM3_IRQWAKE") == "1")
                {
                    var partner = Other(self);
                    var partnerInterrupts = Hardware.InterruptsOf(partner);
                    if ((partnerInterrupts.IE & partnerInterrupts.IF) != 0 && (partnerInterrupts.IME & 1) != 0)
                    {
                        if (s_irqWakeLog < 8)
                        {
                            s_irqWakeLog++;
                            Console.Error.WriteLine($"IRQWAKE {partner} ie=0x{partnerInterrupts.IE:X} if=0x{partnerInterrupts.IF:X}");
                        }

                        WakePartner(partner);
                    }
                }
            }
        }

        NextEventOf(self) = Limit(self);
    }

    public static void CatchUp(Processor self)
    {
        if (_untimedDepth > 0)
        {
            return;
        }

        var other = Other(self);
        while (!IsStopped[(int)other] && CyclesOf(other) < CyclesOf(self))
        {
            HandOff(self);
        }
    }

    private static int s_haltLog;
    private static int s_haltTrace;

        /// <summary>Lab-only (A1.246): earliest scheduled event time, read-only, for probes.</summary>
    public static long EarliestEventForProbes() => EarliestEvent();

    /// <summary>Lab-only (A1.246): current cycle counter of a processor, read-only, for probes.</summary>
    public static long CyclesForProbes(Processor processor) => CyclesOf(processor);

public static void Halt(Processor self, Func<bool> isInterrupted)
    {
        if (s_haltLog < 12 && Environment.GetEnvironmentVariable("MM3_HALTLOG") == "1")
        {
            s_haltLog++;
            Console.Error.WriteLine($"HALT {self} interrupted={isInterrupted()}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.") || l.Contains("LibRecomp")).Take(8))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        var other = Other(self);
        WakeConditions[(int)self] = isInterrupted;
        try
        {
            var traceOn = Environment.GetEnvironmentVariable("MM3_HALTTRACE") == "1";
            while (!isInterrupted())
            {
                long next = EarliestEvent();
                if (traceOn && ((++s_haltTrace <= 3) || (s_haltTrace % 20000) == 0) && s_haltTrace <= 4000000)
                {
                    var hi = Hardware.InterruptsOf(self);
                    Console.Error.WriteLine(
                        $"HALTLOOP {self} n={s_haltTrace} if=0x{hi.IF:X8} ie=0x{hi.IE:X8} ime={hi.IME} "
                        + $"next={next} otherCycles={CyclesOf(other)} ownCycles={CyclesOf(self)} "
                        + $"peerPending={IPC.PendingReceive(self)} peerSent={IPC.PendingReceive(other)} ctrl7=0x{IPC.RawControl(NTRModern.Processor.ARM7):X} ctrl9=0x{IPC.RawControl(NTRModern.Processor.ARM9):X}");
                }
                var otherWakeCondition = WakeConditions[(int)other];
                bool otherWaits = IsStopped[(int)other] || (otherWakeCondition is not null && !otherWakeCondition());
                if (otherWaits && next == long.MaxValue)
                {
                    throw new InvalidOperationException($"The {self} is waiting for an interrupt that will never come.");
                }

                ref long mine = ref CyclesOf(self);
                mine = Math.Max(mine, otherWaits ? next : Math.Min(next, CyclesOf(other)));
                if (otherWakeCondition is not null)
                {
                    CyclesOf(other) = Math.Max(CyclesOf(other), mine);
                }

                RunDueEvents();
                if (!isInterrupted() && !IsStopped[(int)other])
                {
                    HandOff(self);
                }
            }
        }
        finally
        {
            WakeConditions[(int)self] = null;
        }

        NextEventOf(self) = Limit(self);
    }

    public static Processor Other(Processor processor) => processor == Processor.ARM9 ? Processor.ARM7 : Processor.ARM9;

    public static void Reset()
    {
        foreach (var scheduledEvent in Events)
        {
            scheduledEvent.Cancel();
        }

        Array.Clear(WakeConditions);
        Array.Clear(IsStopped);
        (ARM9.Scheduler.Cycles, ARM7.Scheduler.Cycles) = (0, 0);
        (ARM9.Scheduler.NextEvent, ARM7.Scheduler.NextEvent) = (long.MaxValue, long.MaxValue);
    }

    private static void Run(Processor processor, Action code, HostThread thread)
    {
        HostThread? next = null;
        bool returnedUsually = false;
        if (Environment.GetEnvironmentVariable("MM3_LIVECOUNT") == "1")
        {
            Interlocked.Increment(ref s_liveThreads[(int)processor]);
        }

        try
        {
            Sink?.Invoke($"RUNENTER {processor} origin={thread.Origin} tid={Environment.CurrentManagedThreadId}");
            thread.WaitingForResume = true;
            thread.Running.Wait();
            thread.WaitingForResume = false;
            ThrowIfStopping(thread);
            NextEventOf(processor) = Limit(processor);
            code();
            returnedUsually = true;

            if (Environment.GetEnvironmentVariable("MM3_KEEPALIVE") == "1" && KeepAlive is not null)
            {
                Sink?.Invoke($"KEEPALIVE-ENTER {processor}");
                for (long ka = 0; ka < 200_000_000; ka++)
                {
                    if ((ka % 5000) == 0)
                    {
                        Sink?.Invoke($"KA {processor} ka={ka} pc={NTRModern.RecentAddresses.Recent(processor, 1).FirstOrDefault():X8}");
                    }
                    try
                    {
                        NextEventOf(processor) = CyclesOf(processor) + 2000;
                        KeepAlive(processor);
                    }
                    catch (Exception kaError)
                    {
                        Sink?.Invoke($"KEEPALIVE-FAIL {processor} {ka} {kaError.GetType().Name}");
                        if (ka > 8)
                        {
                            break;
                        }
                    }

                    if (Environment.GetEnvironmentVariable("MM3_KEEPALIVE_NOSYNC") == "1")
                    {
                        if ((ka & 0x3F) == 0)
                        {
                            CyclesOf(processor) += 64;
                            RunDueEvents();
                            YieldOnly(processor);
                            Thread.Sleep(0);
                        }
                    }
                    else
                    try
                    {
                        Synchronize(processor);
                    }
                    catch (Exception syncError)
                    {
                        Sink?.Invoke($"KEEPALIVE-SYNCFAIL {processor} {ka} {syncError.GetType().Name}: {syncError.Message}");
                        if (Environment.GetEnvironmentVariable("MM3_KEEPALIVE_STRICT") != "1")
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch (Stopping)
        {
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1")
                Console.Error.WriteLine($"STOPLOG {processor} Stopping exception (normal shutdown)");
        }
        catch (ThreadTerminated terminated)
        {
            next = terminated.Next;
            Sink?.Invoke($"TERM {processor} tid={Environment.CurrentManagedThreadId} nextNull={(next is null)}");
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1")
                Console.Error.WriteLine($"STOPLOG {processor} ThreadTerminated -> next={(next is null ? "null" : "thread")}");
        }
        catch (ActivationRestart restart)
        {
            // A restart that reached the thread root means the activation's guest entry did not wrap it; end this
            // activation instead of failing the whole run.
            Sink?.Invoke($"RESTART-UNCAUGHT {processor} pc=0x{restart.PC:X8} tid={Environment.CurrentManagedThreadId}");
        }
        catch (Exception e)
        {
            Sink?.Invoke($"EXC {processor} tid={Environment.CurrentManagedThreadId} {e.GetType().Name}");
            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1")
                Console.Error.WriteLine($"STOPLOG {processor} Exception {e.GetType().Name}: {e.Message}");
            _failure ??= e;
        }
        finally
        {
            Sink?.Invoke($"RUNEND {processor} origin={thread.Origin} returnedNormally={returnedUsually} nextSet={next is not null}");
            // Diagnostics (MM3_RUNEND_UNWIND=1): a host thread that exits with a pending unwind drops the frame that
            // would have consumed it (PC_REPORT §858).
            if (Environment.GetEnvironmentVariable("MM3_RUNEND_UNWIND") == "1"
                && UnwindProbe?.Invoke(processor) is { Length: > 0 } pendingUnwind)
            {
                Console.Error.WriteLine($"RUNEND-UNWIND {processor} origin={thread.Origin} targets=[{pendingUnwind}]");
            }

            if (next is not null)
            {
                next.Wake("runend-next");
            }
            else if (Current[(int)processor] == thread && !IsStopped[(int)processor] && TryStartPending(processor))
            {
                // a queued activation took over; the CPU is not stopped
            }
            else if (Current[(int)processor] == thread && !IsStopped[(int)processor]
                     && ReviveParked?.Invoke(processor) == true)
            {
                // an idle-path revive: the CPU keeps running an idle activation instead of freezing (PC_REPORT §671)
            }
            else if (Current[(int)processor] == thread && !IsStopped[(int)processor])
            {
                // Experiment (MM3_ROOTLAUNCH=1): the "root-*" threads are launchers that return right after starting
                // the guest; treating their return as "this CPU stopped" makes the partner's Limit() unbounded and
                // freezes the hand-off (PC_REPORT §718).
                bool launcher = Environment.GetEnvironmentVariable("MM3_ROOTLAUNCH") == "1"
                    && thread.Origin.StartsWith("root-", StringComparison.Ordinal);
                // Only stop the CPU when no host thread for it is left alive: one activation returning must not freeze
                // the whole CPU (PC_REPORT §725).
                bool anyLeft = Environment.GetEnvironmentVariable("MM3_LIVECOUNT") == "1"
                    ? Interlocked.Decrement(ref s_liveThreads[(int)processor]) > 0
                    : false;
                if (!launcher && !anyLeft)
                {
                    if (Environment.GetEnvironmentVariable("MM3_CPUIDLE") == "1")
                    {
                        // Experiment: never freeze the CPU. Keep this host thread alive as an idle CPU that advances
                        // its clock, runs due events and takes part in hand-off, so the partner's Limit() stays bounded
                        // (PC_REPORT §725).
                        try
                        {
                            for (long spin = 0; spin < 200_000_000; spin++)
                            {
                                CyclesOf(processor) += 64;
                                RunDueEvents();
                                if ((spin & 0xFF) == 0)
                                {
                                    try { IdleRun?.Invoke(processor); }
                                    catch (Exception idleRunError)
                                    {
                                        try { System.IO.File.AppendAllText(@"C:\Games\MM3\work\cpu_idle.log", $"IDLERUN-FAIL {processor} {idleRunError.GetType().Name}: {idleRunError.Message}{Environment.NewLine}"); } catch { }
                                    }
                                }
                                Synchronize(processor);
                            }
                        }
                        catch (Exception idleStop)
                        {
                            try { System.IO.File.AppendAllText(@"C:\Games\MM3\work\cpu_idle.log", $"IDLEEXIT {processor} {idleStop.GetType().Name}{Environment.NewLine}"); } catch { }
                        }
                    }
                    else
                    {
                        IsStopped[(int)processor] = true;
                        WakeWaitingPartner(processor);
                    }
                }
                else
                {
                    // Keep a live activation in Current so the partner's Limit() stays bounded and hand-off can
                    // continue (PC_REPORT §720.2). The pump only advances this CPU's clock and runs due events.
                    var idle = CreateThread(processor, () =>
                    {
                        try
                        {
                            for (long i = 0; i < 5_000_000; i++)
                            {
                                CyclesOf(processor) += 100;
                                RunDueEvents();
                                if ((i & 0x3FF) == 0)
                                {
                                    System.Threading.Thread.Sleep(0);
                                }
                            }
                        }
                        catch (Exception idleError)
                        {
                            if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1")
                            {
                                Console.Error.WriteLine($"IDLEPUMP {processor} stopped: {idleError.GetType().Name}: {idleError.Message}");
                            }
                        }
                    }, $"idle-{processor}");
                    Current[(int)processor] = idle;
                    idle.Wake("idle");
                }

                if (Environment.GetEnvironmentVariable("MM3_STOPLOG") == "1")
                {
                    var rr = NTRModern.RecentAddresses.Recent(processor, 1);
                    uint last = rr.Length > 0 ? rr[0] : 0;
                    Console.Error.WriteLine($"STOP {processor} origin={thread.Origin} launcher={launcher} lastBlock=0x{last:X8} cycles={CyclesOf(processor)}");
                    Sink?.Invoke($"STOP {processor} origin={thread.Origin} tid={Environment.CurrentManagedThreadId} lastBlock=0x{last:X8} cycles={CyclesOf(processor)}");
                    foreach (var line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("NTRModern.") || l.Contains("LibRecomp.")).Take(6))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                Current[(int)Other(processor)]!.Wake("other-after-run");
                // Guard the countdown: an activation started early through EnqueueRunnable/TryStartPending can reach
                // this branch after the count already hit zero, and CountdownEvent.Signal() then throws (PC_REPORT §645.4).
                if (_runningCPUs is { CurrentCount: > 0 })
                {
                    _runningCPUs.Signal();
                }
            }
        }
    }

    /// <summary>Experiments: run the partner CPU for one bounded slice right now, then continue here. Unlike
    /// <see cref="YieldOnly"/> this gives the partner actual clock, not just a wake (PC_REPORT §1006.6).</summary>
    internal static void HandOffSlice(Processor self)
    {
        var other = Other(self);
        if (IsStopped[(int)other]) return;
        ref long otherCycles = ref CyclesOf(other);
        long selfCycles = CyclesOf(self);
        if (otherCycles < selfCycles + 4096) otherCycles = selfCycles + 4096;
        RunDueEvents();
        if (Current[(int)other] is { } partner) partner.Wake("handoff-slice");
    }

    private static void HandOff(Processor self)
    {
        var current = Current[(int)self]!;
        if (Environment.GetEnvironmentVariable("MM3_HANDOFFLOG") == "1")
        {
            var partner = Current[(int)Other(self)];
            Sink?.Invoke($"HOFF self={self} me={Environment.CurrentManagedThreadId} cur={current.Thread.ManagedThreadId} "
                + $"partner={(partner is null ? "null" : partner.Thread.ManagedThreadId.ToString())}");
        }

        if (!TryStartPending(Other(self)))
        {
            Current[(int)Other(self)]!.Wake("other-after-handoff");
        }

        // A CPU parked in WFI still has a running clock on hardware: its timers expire and the interrupt wakes it.
        // Here the parked CPU blocks until the partner hands back, which may never happen, so its cycle counter and
        // timers freeze (PC_REPORT §471/§472). With MM3_WFIRESUME=1 the wait uses a short timeout and every timeout
        // emulates that wake-up path: advance our own clock, process due events, and return once an enabled interrupt
        // is pending; otherwise keep waiting.
        if (Environment.GetEnvironmentVariable("MM3_WFIRESUME") == "1")
        {
            current.WaitingForResume = true;
            while (!current.Running.Wait(1))
            {
                ThrowIfStopping(current);
                CyclesOf(self) += CyclesPerSecond / 1000;
                RunDueEvents();
                var irq = Hardware.InterruptsOf(self);
                if ((irq.IE & irq.IF) != 0 && (irq.IME & 1) != 0)
                {
                    if (s_wfiResumeLog < 6)
                    {
                        s_wfiResumeLog++;
                        Console.Error.WriteLine($"WFIRESUME {self} ie=0x{irq.IE:X} if=0x{irq.IF:X} cycles={CyclesOf(self)}");
                    }

                    current.WaitingForResume = false;
                    return;
                }
            }

            current.WaitingForResume = false;
            ThrowIfStopping(current);
            return;
        }

        current.WaitingForResume = true;
        if (PartnerAlsoWaiting(self))
        {
            PumpWhilePartnerWaits(self, current);
        }
        else if (Environment.GetEnvironmentVariable("MM3_PARKTICK") == "1"
                 && long.TryParse(Environment.GetEnvironmentVariable("MM3_PARKTICK_HANDOFF"), out long handoffMin)
                 && CyclesOf(self) >= handoffMin)
        {
            // Experiment (MM3_PARKTICK_HANDOFF=<minCycles>): pump this CPU's clock (and due events) while it waits in a
            // hand-off, but only after the CPU has already executed <minCycles> cycles - early boot is timing sensitive
            // and an unconditional pump breaks it (PC_REPORT §783).
            while (!current.Running.Wait(1))
            {
                ThrowIfStopping(current);
                CyclesOf(self) += CyclesPerSecond / 2000;
                RunDueEvents();
            }
        }
        else
        {
            WaitForResume(current);
        }

        current.WaitingForResume = false;
        ThrowIfStopping(current);
    }

    private static void ThrowIfStopping(HostThread thread)
    {
        if (_failure is not null || _isFinished)
        {
            throw new Stopping();
        }

        if (thread.IsDestroyed)
        {
            throw new ThreadTerminated(null);
        }
    }

    private static long Limit(Processor self)
    {
        var other = Other(self);
        return IsStopped[(int)other] ? EarliestEvent() : Math.Min(EarliestEvent(), CyclesOf(other) + MaxLead);
    }

    /// <summary>
    /// Diagnostics/experimental (MM3_CLOCKWAKE=1): advance a parked CPU's cycle counter to match the running CPU and
    /// process its due events, so timers still expire while the guest has no host thread for it (PC_REPORT §471).
    /// </summary>
    /// <summary>Runs due events and gives the partner CPU its host thread back without waiting for it (PC_REPORT
    /// §967.4). A guarded initialisation chain must stay on its own C# stack, so the usual hand-off (wake partner,
    /// then block) is not allowed; but the partner is a separate host thread and only runs when woken, so it has to be
    /// woken or its clock freezes.</summary>
    public static void PumpEventsOnly(Processor self)
    {
        RunDueEvents();

        // NOTE (PC_REPORT §967.9): waking the partner here was measured to be worse than doing nothing - the partner
        // takes the shared clock and the guarded CPU then stops executing altogether (even its boot entry showed 0
        // calls). Under this one-host-thread-per-CPU model only the synchronous hand-off rotates both CPUs, and that
        // hand-off is exactly what a guarded initialisation chain cannot survive. Keep the wake behind a switch so the
        // negative result stays reproducible instead of silently changing behaviour.
        if (Environment.GetEnvironmentVariable("MM3_GUARDPUMP_WAKE") == "1"
            && Current[(int)Other(self)] is { } partnerThread
            && !IsStopped[(int)Other(self)])
        {
            partnerThread.Wake("guard-pump");
        }
    }

    public static void CatchUpParked(Processor running)
    {
        var parked = Other(running);
        ref long parkedCycles = ref CyclesOf(parked);
        long runningCycles = CyclesOf(running);
        if (parkedCycles < runningCycles)
        {
            parkedCycles = runningCycles;
            RunDueEvents();
        }
    }

    private static void RunDueEvents()
    {
        Video.RunDueProbeCalls++;
        // Events are scheduled against the cycles of the CPU that created them, so they must become due when *that* CPU
        // has passed them. Using the minimum of both clocks delayed every event until the slower CPU caught up, which
        // never happened while one CPU ran ahead polling a hardware status (PC_REPORT §247).
        long now = Math.Max(
            IsStopped[(int)Processor.ARM9] ? 0 : CyclesOf(Processor.ARM9),
            IsStopped[(int)Processor.ARM7] ? 0 : CyclesOf(Processor.ARM7));
        while (true)
        {
            Event? earliest = null;
            foreach (var candidate in Events)
            {
                if (candidate.When <= now && (earliest is null || candidate.When < earliest.When))
                {
                    earliest = candidate;
                }
            }

            if (earliest is null)
            {
                return;
            }

            long dueAt = earliest.When;
            earliest.When = long.MaxValue;
            earliest.Callback(dueAt);
        }
    }

    private static long EarliestEvent()
    {
        long earliest = long.MaxValue;
        foreach (var scheduledEvent in Events)
        {
            earliest = Math.Min(earliest, scheduledEvent.When);
        }

        return earliest;
    }

    public sealed class Event(Action<long> callback)
    {
        internal readonly Action<long> Callback = callback;

        public long When { get; internal set; } = long.MaxValue;

        public void ScheduleAt(long when)
        {
            When = when;
            if (_untimedDepth == 0)
            {
                ARM9.Scheduler.NextEvent = Math.Min(ARM9.Scheduler.NextEvent, when);
                ARM7.Scheduler.NextEvent = Math.Min(ARM7.Scheduler.NextEvent, when);
            }
        }

        public void Cancel() => When = long.MaxValue;
    }

    public sealed class HostThread
    {
        /// <summary>Diagnostics (MM3_WAKE_LOG): releases this activation and records which thread was woken.</summary>
        public void Wake(string why)
        {
            if (Environment.GetEnvironmentVariable("MM3_WAKE_LOG") == "1")
            {
                Console.Error.WriteLine($"WAKE tid={Tid} why={why}");
            }

            Interlocked.Exchange(ref s_lastWakeTicks, System.Diagnostics.Stopwatch.GetTimestamp());
            Interlocked.Increment(ref s_wakeCount);
            Running.Release();
        }

        /// <summary>Diagnostics: managed thread id this activation runs on (0 until started).</summary>
        public int Tid { get; internal set; }

        internal readonly Thread Thread;
        internal readonly SemaphoreSlim Running = new(0);
        internal bool IsDestroyed;

        /// <summary>True while this activation is blocked in one of the resume waits. Used by
        /// <see cref="WakeWaitingPartner"/> so a CPU that stops can release the partner it stranded without leaving
        /// a stray semaphore count behind (PC_REPORT §765.2).</summary>
        internal volatile bool WaitingForResume;

        /// <summary>Diagnostics: where this host thread came from (PC_REPORT §713).</summary>
        internal string Origin = "?";

        internal HostThread(Processor processor, Action<HostThread> run)
        {
            Thread = new Thread(
                () =>
                {
                    Tid = Environment.CurrentManagedThreadId;
                    run(this);
                },
                StackSize)
            { Name = processor.ToString(), IsBackground = true };
        }
    }

    private sealed class Stopping : Exception;

    private sealed class ThreadTerminated(HostThread? next) : Exception
    {
        public HostThread? Next { get; } = next;
    }
}


/// <summary>Public read-only view of the clock's profiling counters.</summary>
public static class SystemClockHelpers
{
    /// <summary>Temporarily suppress guest task switches (ContinueAt continues in place). Used to keep the display
    /// init chain's C# frames from being unwound between its calls. Balanced with <see cref="EndNoPark"/>.</summary>
    public static void BeginNoPark() => SystemClock.NoParkDepth++;

    public static void EndNoPark() => SystemClock.NoParkDepth--;

    /// <summary>Diagnostics: whether each CPU has a current activation blocked in a resume wait.</summary>
    public static string StallState() => SystemClock.StallState();


    /// <summary>Diagnostics: every host thread currently blocked in a resume wait.</summary>
    public static string WaitingDump() => SystemClock.WaitingDump();

    /// <summary>Diagnostics: seconds since the last activation release, total releases, waiting activations.</summary>
    public static (double SinceLast, long Total, int Waiting) WakeStats() => SystemClock.WakeStats();

    public static long IdleSchedulerRuns => SystemClock.IdleSchedulerRuns;

    public static long Spins => SystemClock.Spins;
    public static long HandOffs => SystemClock.HandOffs;
    public static long PartnerStoppedSpins => SystemClock.PartnerStoppedSpins;
    public static long StopReleases => SystemClock.StopReleases;

    /// <summary>Diagnostics: how many IPC FIFO words are waiting for one CPU to read.</summary>
    public static int IPCPending(Processor processor) => IPC.PendingReceive(processor);

    /// <summary>Diagnostics: interrupt-controller state of one CPU (IE/IF/IME and whether delivery is pending).</summary>
    public static (uint IE, uint IF, uint IME, bool Pending) IRQState(Processor processor)
    {
        var irq = Hardware.InterruptsOf(processor);
        return (irq.IE, irq.IF, irq.IME, irq.IsPending);
    }


    /// <summary>Diagnostics: the running cycle counter of one CPU.</summary>
    public static long CyclesOf(Processor processor) => SystemClock.CyclesOf(processor);

    /// <summary>Lets the partner CPU run: advance this CPU's clock to its limit and hand off once. Used by cross-CPU
    /// wait loops instead of a tight spin, which would starve the other CPU's host thread (PC_REPORT §914.16).</summary>
    public static void Yield(Processor self) => SystemClock.YieldOnly(self);

    /// <summary>Experiments: run the partner CPU for one bounded slice right now, then continue here. Unlike
    /// <see cref="Yield"/> this gives the partner actual clock, not just a wake (PC_REPORT §1006.6).</summary>
    public static void HandOffOnce(Processor self) => SystemClock.HandOffSlice(self);

    /// <summary>Diagnostics: FNV-style hash of the physical VRAM bytes (not the mapped bus) plus how many bytes
    /// the ARM9 video bus currently exposes. The mapped-bus walk collapsed to a constant while nothing was mapped,
    /// so it measured nothing (PC_REPORT §986.1).</summary>
    /// <summary>Diagnostics: what the 3D engine has received. The VRAM banks are configured MST=3, so the screen is
    /// produced from these lists rather than from CPU writes into 0x06000000 (PC_REPORT §1106.4).</summary>
    public static (int Vertices, int Polygons, int MarginVertices, int MarginPolygons, bool Swap) GeometryState()
        => (GeometryEngine.RenderingVertices.Count, GeometryEngine.RenderingPolygons.Count,
            GeometryEngine.RenderingMarginVertices.Count, GeometryEngine.RenderingMarginPolygons.Count,
            GeometryEngine.RenderingSwapParameters is not null);

    /// <summary>Diagnostics: how many SWAP_BUFFERS commands the geometry engine has executed.</summary>
    public static long GeometrySwapCount() => GeometryEngine.SwapBufferCount;

    public static (uint Hash, int Mapped, string Control) VRAMState()
    {
        uint hash = 0;
        var data = VRAM.Data;
        for (int i = 0; i < data.Length; i += 4)
        {
            hash = (hash * 31) + System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4));
        }

        var control = VRAM.VRAMCNT;
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < control.Length; i++)
        {
            if (i > 0) text.Append(',');
            text.Append(control[i].ToString("X2"));
        }

        return (hash, VRAM.MappedByteCount(), text.ToString());
    }

    /// <summary>Diagnostics: reads one I/O halfword through a CPU's IO path (MM3_PEEK_AT cannot read I/O, and
    /// most display registers are 16-bit only; PC_REPORT §917.3).</summary>
    /// <summary>Diagnostics (MM3_GXNOP): geometry NOP provenance from the zero-write branch (A1.221).</summary>
    public static string GeometryNopProvenance() => GeometryEngine.NopProvenance();

    public static uint ReadIO16(Processor processor, uint address)
        => processor == Processor.ARM9 ? ARM9.IO.Read16(address) : ARM7.IO.Read16(address);

    /// <summary>
    /// Isolated display-pipeline test: bypass the guest's entire init chain and set up a minimal frame directly.
    /// Maps VRAM bank A to Engine A BG, fills BG tile+map with a solid colour, and enables BG0 in Mode 0.
    /// Used to answer one question: is the renderer/VRAM path capable of showing anything at all? If yes, every
    /// remaining failure is in the guest init chain; if no, the whole thread analysis was downstream of the problem.
    /// </summary>
    public static string InjectSolidDisplay(ushort colour15)
    {
        // Bank A -> Engine A BG (MST 0), enabled. Palette comes from BG palette RAM (0x05000000), which is
        // separate from VRAM; fill it through the ARM9 IO path so the renderer sees the colour.
        VRAM.WriteVRAMCNT(0, 0x81); // bank A: Enable + MST=1 (Engine A BG); MST=0 means unmapped to the shader

        // Tiles: 16-colour, 8x8. IMPORTANT: palette index 0 is TRANSPARENT in the shader (TileColor256 and
        // TextBackgroundPixel both return Transparent for index 0), so the tile must use index 1, not 0.
        // Layout: character base = tile 0 at VRAM 0x4000 (BG0CNT screen/character bases are 0 by default, so
        // character base 0 = VRAM 0x0000; we put the map at 0x0000 and tiles at 0x0800 to avoid overlap).
        var data = VRAM.Data;
        Array.Clear(data, 0, 0x20000);

        // 4bpp tile 0 at VRAM 0x0000 (character base 0): 32 bytes, every pixel index 1 (0x11 per byte).
        for (int i = 0; i < 32; i++)
        {
            data[i] = 0x11;
        }

        // BG0 map at VRAM 0x4000 (screen base 1, set in BG0CNT below): entry 0 = tile 0 / palette 0.
        // Leaving the map zeroed is correct; only the tile pixels need a non-zero palette index.

        // Palette entry 1 (not 0!) must hold the colour, since tile pixels use index 1.
        ARM9.Memory.Palettes[2] = (byte)(colour15 & 0xFF);
        ARM9.Memory.Palettes[3] = (byte)(colour15 >> 8);

        // Mode 0 + BG0 enable + ForceBlank OFF = 0x0100. The guest never writes DISPCNT's low half (only a 32-bit
        // str that lands 0x0001 in the HIGH half), so without this the screen is permanently blank. Write a fixed
        // value (do not read-modify-write: a concurrent guest half-write can make merged look like reserved mode 7).
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                ARM9.IO.Write16(0x04000000u, 0x0100);
                break;
            }
            catch (NotSupportedException)
            {
                // concurrent guest 32-bit str made the merged value transiently invalid; retry
            }
        }

        // BG0CNT: screen base 1 (map at VRAM 0x4000), character base 0 (tiles at 0x0000), priority 0, 16 colours.
        try { ARM9.IO.Write16(0x04000008u, 0x0800); }
        catch (NotSupportedException) { }

        // MASTER_BRIGHT: clear to 0 (no brightness effect). The guest leaves a residual value whose mode-1
        // gain (factor 16) turns EVERY colour fully white - this masked all earlier injection attempts.
        try { ARM9.IO.Write16(0x0400006Cu, 0x0000); }
        catch (NotSupportedException) { }

        // MM3_DISPMODE: Frame.slang's ScreenColor() returns White when displayMode==0 (the real NDS "normal GX
        // mode"). Setting the high halfword to 1 makes the shader take its GraphicsColor path. This is a probe of
        // that shader branch, not a real hardware setting - if red appears, the shader's mode check is the bug.
        string dm = Environment.GetEnvironmentVariable("MM3_DISPMODE") ?? string.Empty;
        if (dm.Length > 0 && byte.TryParse(dm, System.Globalization.NumberStyles.HexNumber, null, out byte dmVal))
        {
            try { ARM9.IO.Write16(0x04000002u, dmVal); }
            catch (NotSupportedException) { }
        }

        ushort palRaw = (ushort)(ARM9.Memory.Palettes[0] | (ARM9.Memory.Palettes[1] << 8));
        string dispNow;
        try { dispNow = $"0x{ARM9.IO.Read16(0x04000000u):X4}"; }
        catch (Exception e) { dispNow = e.GetType().Name; }
        byte v0 = data[0], v1 = data[1], v2 = data[2], v3 = data[3];
        return $"mapped={VRAM.MappedByteCount()} palRaw=0x{palRaw:X4} dispcnt={dispNow} vram0={v0:X2}{v1:X2}{v2:X2}{v3:X2}";
    }
}
