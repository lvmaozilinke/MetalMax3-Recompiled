using NTRModern;

namespace LibRecomp;

internal sealed class CPU
{
    public static readonly CPU ARM9 = new(Processor.ARM9);
    public static readonly CPU ARM7 = new(Processor.ARM7);

    private CPU(Processor processor)
    {
        Processor = processor;
        Functions = new Functions { Processor = processor };
        Threads = new Threads(this);
        TaskTable = new GuestTaskTable(this);
    }

    public Processor Processor { get; }

    public Functions Functions { get; }

    public Threads Threads { get; }

    /// <summary>Guest-task-keyed context snapshot table (stage 1: bookkeeping only, MM3_TASKTABLE/MM3_TASKDUMP).</summary>
    public GuestTaskTable TaskTable { get; }

    public uint Read32(uint address) => Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Read32(address) : NTRModern.ARM7.Memory.Read32(address);

    public ushort Read16(uint address) => Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Read16(address) : NTRModern.ARM7.Memory.Read16(address);

    public byte Read8(uint address) => Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Read8(address) : NTRModern.ARM7.Memory.Read8(address);

    public uint Peek32(uint address) => Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Peek32(address) : NTRModern.ARM7.Memory.Peek32(address);

    public void Write32(uint address, uint value)
    {
        if (Processor == Processor.ARM9)
        {
            NTRModern.ARM9.Memory.Write32(address, value);
        }
        else
        {
            NTRModern.ARM7.Memory.Write32(address, value);
        }
    }

    public void Write16(uint address, ushort value)
    {
        if (Processor == Processor.ARM9)
        {
            NTRModern.ARM9.Memory.Write16(address, value);
        }
        else
        {
            NTRModern.ARM7.Memory.Write16(address, value);
        }
    }

    public void Write8(uint address, byte value)
    {
        if (Processor == Processor.ARM9)
        {
            NTRModern.ARM9.Memory.Write8(address, value);
        }
        else
        {
            NTRModern.ARM7.Memory.Write8(address, value);
        }
    }

    private int s_guardPumpTick;
    private static int s_guardIrqLog;

    private static readonly bool s_arm7Guard = Environment.GetEnvironmentVariable("MM3_ARM7GUARD") == "1";
    private static readonly bool s_guard2 = Environment.GetEnvironmentVariable("MM3_GUARD2") == "1";
    private static readonly bool s_ipcRefresh = Environment.GetEnvironmentVariable("MM3_IPCREFRESH") == "1";
    private static readonly bool s_guardIrqLogEnv = Environment.GetEnvironmentVariable("MM3_GUARDIRQLOG") == "1";
    private static readonly bool s_noIrqEnv = Environment.GetEnvironmentVariable("MM3_NOIRQ") == "1";
    private static readonly bool s_heCnt = Environment.GetEnvironmentVariable("MM3_HECNT") == "1";
    private static readonly bool s_heTrace = Environment.GetEnvironmentVariable("MM3_HETRACE") == "1";
    private static readonly bool s_clockWake = Environment.GetEnvironmentVariable("MM3_CLOCKWAKE") == "1";
    private static readonly bool s_a7Wake = Environment.GetEnvironmentVariable("MM3_A7WAKE") == "1";
    private static readonly bool s_ieIfLogEnv = Environment.GetEnvironmentVariable("MM3_IEIFLOG") == "1";
    private static readonly bool s_pendLogEnv = Environment.GetEnvironmentVariable("MM3_PENDLOG") == "1";
    private static readonly bool s_irqInLogEnv = Environment.GetEnvironmentVariable("MM3_IRQINLOG") == "1";
    private static readonly bool s_irqNoReent = Environment.GetEnvironmentVariable("MM3_IRQNOREENT") == "1";
    private static readonly string? s_yieldOnIrq = Environment.GetEnvironmentVariable("MM3_YIELD_ON_IRQ");
    private static readonly bool s_yieldAtPoll = Environment.GetEnvironmentVariable("MM3_YIELD_AT_POLL") == "1";
    private static readonly bool s_irqStuck = Environment.GetEnvironmentVariable("MM3_IRQSTUCK") == "1";
    private static readonly bool s_irqCount = Environment.GetEnvironmentVariable("MM3_IRQCOUNT") == "1";
    private static bool FastEnv(bool cached, string name) => ExecBridge.FastExecEnabled ? cached : Environment.GetEnvironmentVariable(name) == "1";

    public void HandleEvents(RecompContext ctx, uint? address)
    {
        if (address is uint recorded)
        {
            NTRModern.RecentAddresses.Record(Processor, recorded);
            Threads.TraceAddress(Processor, recorded);
            RecordBlock(recorded);
        }

        if (address is uint a)
        {
            if (Processor == Processor.ARM9) NTRModern.DebugState.LastARM9Address = a;
            else NTRModern.DebugState.LastARM7Address = a;
        }

        // Experiment (MM3_GUARD2=1): a guarded ARM9 initialisation chain must not hand the CPU off (that unwinds its
        // C# frames), but skipping the synchronisation entirely starves the ARM7 and the whole system regresses
        // (PC_REPORT §937.4). Pump the due events only, so timers and interrupts keep running (PC_REPORT §966.7).
        // Experiment (MM3_ARM7GUARD=1): extend the same protection to ARM7. Its module-initialisation chain
        // (FUN_037F81C8) was cut at a block boundary before it registered module 8, and the ARM9 then waited forever
        // for that registry bit (PC_REPORT §1000.4). The ARM9-only check let ARM7 keep handing off.
        bool arm7Guarded = FastEnv(s_arm7Guard, "MM3_ARM7GUARD")
            && Processor == Processor.ARM7;
        if (FastEnv(s_guard2, "MM3_GUARD2")
            && (Processor == Processor.ARM9 || arm7Guarded)
            && Threads.InitGuardDepth > 0)
        {
            // Pumping due events on every block boundary dominated the runtime: measured ~15 MHz against the
            // reference's ~67 while the guard was up (PC_REPORT §969). The guard already rules out hand-off, so the
            // events only need to keep ticking; run them every 16th boundary instead of every one.
            if (Processor == Processor.ARM9) NTRModern.DebugState.Cycles9 = SystemClock.CyclesOf(Processor);
            else NTRModern.DebugState.Cycles7 = SystemClock.CyclesOf(Processor);
            if ((++s_guardPumpTick & 0xF) == 0)
            {
                SystemClock.PumpEventsOnly(Processor);
            }

            // A guarded chain must still take its interrupts. Returning here before the delivery loop left ARM9 in a
            // spin that only an interrupt could break, so IE&IF stayed set forever and enter9 stayed 0 (PC_REPORT
            // §974.5). Deliver, then return.
            // Level-triggered IPC requests must be re-asserted here too: the guard branch returns before the
            // non-guarded refresh further down, so an ARM9 that acknowledged the receive interrupt never saw it again
            // even though the FIFO still held the message (PC_REPORT §1018.10).
            if (FastEnv(s_ipcRefresh, "MM3_IPCREFRESH"))
            {
                NTRModern.IPC.UpdateIRQs();
            }

            if (FastEnv(s_guardIrqLogEnv, "MM3_GUARDIRQLOG")
                && Hardware.InterruptsOf(Processor).IsPending
                && s_guardIrqLog++ < 20)
            {
                Console.Error.WriteLine(
                    $"GUARDIRQ #{s_guardIrqLog} cpu={Processor} enabled={ctx.AreIRQsEnabled} "
                    + $"cpsr=0x{ctx.CPSR:X8} if=0x{Hardware.InterruptsOf(Processor).IF:X8} "
                    + $"ie=0x{Hardware.InterruptsOf(Processor).IE:X8}");
            }

            bool guardNoIrq = FastEnv(s_noIrqEnv, "MM3_NOIRQ");
            bool guardIgnoreMask = ForceIrq == "1"
                || ForceIrq.Equals("arm9", StringComparison.OrdinalIgnoreCase);
            while (!guardNoIrq && (guardIgnoreMask || ctx.AreIRQsEnabled) && Hardware.InterruptsOf(Processor).IsPending)
            {
                s_irqDelivered++;
                BIOS.EnterIRQ(this, ctx, address);
            }

            return;
        }

        SystemClock.Synchronize(Processor);
        if (Processor == Processor.ARM9) NTRModern.DebugState.Cycles9 = SystemClock.CyclesOf(Processor);
        else NTRModern.DebugState.Cycles7 = SystemClock.CyclesOf(Processor);
        bool s_noIrq = FastEnv(s_noIrqEnv, "MM3_NOIRQ");

        // Diagnostic: deliver pending interrupts even while the emulated CPSR has them masked. If the game only
        // makes progress with this on, the I bit is being left set somewhere in the scheduler's switch path.
        bool ignoreMask = ForceIrq == "1"
            || (Processor == Processor.ARM7 && ForceIrq.Equals("arm7", StringComparison.OrdinalIgnoreCase))
            || (Processor == Processor.ARM9 && ForceIrq.Equals("arm9", StringComparison.OrdinalIgnoreCase));
        TraceInterrupts(ctx);
        if (Processor == Processor.ARM7)
        {
            s_heArm7++;
            var qc = Hardware.InterruptsOf(Processor);
            if ((qc.IF & 0x40000u) != 0)
                s_heArm7With18++;
            if (FastEnv(s_heCnt, "MM3_HECNT") && (s_heArm7 & 0x3FF) == 0)
            {
                Console.Error.WriteLine(
                    $"HECNT arm7Calls={s_heArm7} with18={s_heArm7With18} enter18={BIOS.EnteredWith18} "
                    + $"if=0x{qc.IF:X8} ie=0x{qc.IE:X8} en={ctx.AreIRQsEnabled} pend={qc.IsPending} "
                    + $"cyc={NTRModern.SystemClock.CyclesOf(Processor)}");
            }
        }
        if (Processor == Processor.ARM7 && FastEnv(s_heTrace, "MM3_HETRACE"))
        {
            s_heN++;
            var q = Hardware.InterruptsOf(Processor);
            if (s_heN <= 40 || (s_heN % 2000) == 0)
            {
                Console.Error.WriteLine(
                    $"HE n={s_heN} pc=0x{address & ~1u:X8} cpsr=0x{ctx.CPSR:X8} en={ctx.AreIRQsEnabled} "
                    + $"ie=0x{q.IE:X8} if=0x{q.IF:X8} ime={q.IME} pend={q.IsPending} "
                    + $"cyc={NTRModern.SystemClock.CyclesOf(Processor)} next={NTRModern.SystemClock.NextEventOf(Processor)}");
            }
        }
        LogInterruptState(ctx, address);
        StopAtAddress(ctx, address);
        ApplyPoke();
        ApplyCommandReceipt();
        DetectStuckLoop();

        if (FastEnv(s_clockWake, "MM3_CLOCKWAKE")
            && Processor == NTRModern.Processor.ARM9
            && (s_eventCalls & 0x3F) == 0)
        {
            NTRModern.SystemClock.CatchUpParked(Processor);
        }

        if (FastEnv(s_a7Wake, "MM3_A7WAKE")
            && Processor == NTRModern.Processor.ARM9
            && (s_eventCalls & 0x1FF) == 0
            && ARM7.Threads.ParkedCount > 0)
        {
            ARM7.Threads.TryWakeParkedAndExit(NTRModern.Processor.ARM7);
        }
        if (FastEnv(s_ieIfLogEnv, "MM3_IEIFLOG") && Processor == Processor.ARM7)
        {
            var irq = Hardware.InterruptsOf(Processor);
            uint both = irq.IE & irq.IF;
            if (both != s_lastIeIf && s_ieIfLog++ < 3000)
            {
                s_lastIeIf = both;
                Console.Error.WriteLine($"IEIF ie=0x{irq.IE:X8} if=0x{irq.IF:X8} both=0x{both:X8} inst={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(irq)}");
            }
        }

        if (Processor == Processor.ARM7)
        {
            if ((ctx.CPSR & 0x80u) != 0)
            {
                s_imodeMasked++;
                if ((ctx.CPSR & 0x1Fu) == 0x12u)
                {
                    s_imodeIrq++;
                }
            }
            else
            {
                s_imodeFree++;
            }
        }

        if (Processor == Processor.ARM9)
        {
            var q9 = Hardware.InterruptsOf(Processor);
            if ((q9.IE & q9.IF) != 0)
            {
                s_req9++;
                if ((q9.IME & 1) != 0) s_pend9++;
            }
        }

        AssumeTransferCompleted();
        if (FastEnv(s_pendLogEnv, "MM3_PENDLOG")
            && Processor == Processor.ARM7
            && ctx.AreIRQsEnabled
            && Hardware.InterruptsOf(Processor).IE != 0
            && s_pendLog++ >= 4000 && s_pendLog <= 4012)
        {
            var irq2 = Hardware.InterruptsOf(Processor);
            Console.Error.WriteLine(
                $"PEND ie=0x{irq2.IE:X8} if=0x{irq2.IF:X8} ime={irq2.IME} pending={irq2.IsPending} "
                + $"inst={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(irq2)}");
        }

        // Level-triggered IPC requests must be re-evaluated periodically; raising only on IPC operations lets the
        // request lapse whenever the guest acknowledges it between two operations (PC_REPORT §602).
        if (FastEnv(s_ipcRefresh, "MM3_IPCREFRESH"))
        {
            NTRModern.IPC.UpdateIRQs();
        }

        if (Processor == Processor.ARM7)
        {
            NTRModern.IPC.AutoAcknowledgeArm7();
        }

        if (FastEnv(s_irqInLogEnv, "MM3_IRQINLOG") && Processor == Processor.ARM7 && Hardware.InterruptsOf(Processor).IE != 0 && s_irqInLog++ >= 1500 && s_irqInLog <= 1512)
        {
            s_irqInLog++;
            var g = Hardware.InterruptsOf(Processor);
            Console.Error.WriteLine(
                $"IRQTRY cpsr=0x{ctx.CPSR:X8} ie=0x{g.IE:X8} if=0x{g.IF:X8} ime={g.IME} "
                + $"enabled={ctx.AreIRQsEnabled} pending={g.IsPending} inst={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(g)}");
        }

        // Lab-only (MM3_IRQNOREENT=1): the guest IRQ handler can itself Send() to the other CPU, which raises a new
        // IPC interrupt and re-enters this delivery loop before the previous handler returns - FUN_020098A4 then
        // recurses until the stack dies (A1.167). Refusing a nested delivery keeps the handler non-reentrant, which
        // is what a real IRQ exception does (CPSR.I is set for the handler). Default off.
        if (FastEnv(s_irqNoReent, "MM3_IRQNOREENT"))
        {
            if (s_deliveringIrq)
            {
                return;
            }

            s_deliveringIrq = true;
            try
            {
                while (!s_noIrq && (ignoreMask || ctx.AreIRQsEnabled) && Hardware.InterruptsOf(Processor).IsPending)
                {
                    s_irqDelivered++;
                    ExecBridge.IrqHandlerActive = true;
                    try
                    {
                        BIOS.EnterIRQ(this, ctx, address);
                    }
                    finally
                    {
                        ExecBridge.IrqHandlerActive = false;
                    }

                    break;
                }
            }
            finally
            {
                s_deliveringIrq = false;
            }

            return;
        }

        while (!s_noIrq && (ignoreMask || ctx.AreIRQsEnabled) && Hardware.InterruptsOf(Processor).IsPending)
        {
            s_irqDelivered++;
            BIOS.EnterIRQ(this, ctx, address);
        }

        // Experiment (MM3_YIELD_ON_IRQ=1): on hardware a task spinning in a poll loop is preempted by the timer
        // interrupt, after which the SDK scheduler runs. Give the guest scheduler a chance right after an interrupt so
        // a spinning activation can hand the CPU to a blocked one (PC_REPORT §846).
        if ((ExecBridge.FastExecEnabled ? s_yieldOnIrq : Environment.GetEnvironmentVariable("MM3_YIELD_ON_IRQ")) is { Length: > 0 } yieldText
            && int.TryParse(yieldText, out int yieldEvery)
            && yieldEvery > 0
            && Processor == Processor.ARM7
            && NTRModern.SystemClock.IdleScheduler is not null
            && ARM7.Threads.ParkedCount > 0
            && (s_irqDelivered % yieldEvery) == 0
            && (!FastEnv(s_yieldAtPoll, "MM3_YIELD_AT_POLL")
                || (address & ~1u) is 0x037FCD4Cu or 0x037FCD6Cu or 0x037FB19Cu or 0x037FCBA4u))
        {
            NTRModern.SystemClock.IdleSchedulerRuns++;
            NTRModern.SystemClock.IdleScheduler();
        }

        if (ctx.AreIRQsEnabled && Hardware.InterruptsOf(Processor).IsPending)
        {
            s_irqSeenEnabled++;
        }
        else if (!ctx.AreIRQsEnabled && (ctx.CPSR & 0x1F) is not (0x12 or 0x11) && Hardware.InterruptsOf(Processor).IsPending
            && FastEnv(s_irqStuck, "MM3_IRQSTUCK") && !s_irqStuckReported)
        {
            s_irqStuckReported = true;
            Console.Error.WriteLine($"IRQSTUCK {Processor} pc=0x{address & ~1u:X8} cpsr=0x{ctx.CPSR:X8} ie=0x{Hardware.InterruptsOf(Processor).IE:X} if=0x{Hardware.InterruptsOf(Processor).IF:X}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(16))
            {
                Console.Error.WriteLine("        at " + line.Trim());
            }
        }

        if (FastEnv(s_irqCount, "MM3_IRQCOUNT") && (++s_eventCalls & 0x3FF) == 0)
        {
            Console.Error.WriteLine($"IRQCOUNT {Processor} events={s_eventCalls} delivered={s_irqDelivered} enabledWithPending={s_irqSeenEnabled} vcount={NTRModern.Video.VCountForDiagnostics} enter9={BIOS.Entered9} enter7={BIOS.Entered7} req9={s_req9} pend9={s_pend9}");

            if (Processor == Processor.ARM7)
            {
                Console.Error.WriteLine(
                    $"IMODE7 masked={s_imodeMasked} unmasked={s_imodeFree} irqMode={s_imodeIrq} "
                    + $"lastCpsr=0x{ctx.CPSR:X8}");
            }
        }
    }

    private static bool s_irqStuckReported;
    private static uint s_lastIeIf;
    private static long s_heN;
    private static long s_heArm7;
    private static long s_req9;
    private static long s_pend9;
    private static long s_heArm7With18;
    private static long s_imodeMasked;
    private static long s_imodeFree;
    private static long s_imodeIrq;
    private static int s_pendLog;
    private static int s_irqInLog;
    private static bool s_deliveringIrq;
    private static int s_ieIfLog;
    private static readonly bool s_irqTrace = Environment.GetEnvironmentVariable("MM3_IRQTRACE") == "1";
    private static readonly bool s_blockCount =
        int.TryParse(Environment.GetEnvironmentVariable("MM3_BLOCKCOUNT"), out int blockCountLimit) && blockCountLimit > 0;
    private static readonly System.Collections.Generic.Dictionary<uint, long> s_blocks = [];
    private static readonly System.Collections.Generic.Dictionary<uint, long> s_entries = [];
    private static readonly object s_blockLock = new();

    private static readonly (uint Start, uint End) TraceRange = ParseTraceRange();
    private static int s_rangeLog;

    private static (uint, uint) ParseTraceRange()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_TRACE_RANGE");
        if (text is { Length: > 0 })
        {
            string[] parts = text.Split('-');
            if (parts.Length == 2
                && uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint start)
                && uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint end))
            {
                return (start, end);
            }
        }

        return (0, 0);
    }

    /// <summary>Records an unconditional function entry (called by every generated function when MM3_BLOCKCOUNT is on).</summary>
    public static void NoteEntry(uint address)
    {
        if (!s_blockCount)
        {
            return;
        }

        lock (s_blockLock)
        {
            s_entries.TryGetValue(address, out long count);
            s_entries[address] = count + 1;
        }
    }

    private static int s_rangeLog2;

    private void RecordBlock(uint address)
    {
        if (s_rangeLog2 < 60
            && Environment.GetEnvironmentVariable("MM3_RANGELOG2") == "all")
        {
            s_rangeLog2++;
            Console.Error.WriteLine($"RANGE2 {Processor} block=0x{address:X8}");
        }

        if (TraceRange.End != 0 && address >= TraceRange.Start && address < TraceRange.End && s_rangeLog++ < 200)
        {
            Console.Error.WriteLine($"RANGE {Processor} block=0x{address:X8}");
        }

        if (!s_blockCount)
        {
            return;
        }

        lock (s_blockLock)
        {
            s_blocks.TryGetValue(address, out long count);
            s_blocks[address] = count + 1;
        }
    }

    /// <summary>Dumps the block-entry histogram (MM3_BLOCKCOUNT=1), most frequent first.</summary>
    public static void DumpBlocks(int top)
    {
        lock (s_blockLock)
        {
            foreach (var (address, count) in s_entries.OrderByDescending(entry => entry.Value).Take(top))
            {
                Console.WriteLine($"entry {address:X8} count={count}");
            }
        }
    }

    private static int s_irqTraceCount;
    private static readonly (uint Ime, uint Ie, uint If, bool Masked)[] s_lastIrqState =
        [default, default];

    /// <summary>Logs every change of the interrupt channel state (IME/IE/IF/CPSR I) with the current PC.</summary>
    private void TraceInterrupts(RecompContext ctx)
    {
        if (!s_irqTrace || s_irqTraceCount >= 400)
        {
            return;
        }

        var interrupts = Hardware.InterruptsOf(Processor);
        var state = (IME: interrupts.IME, IE: interrupts.IE, IF: interrupts.IF, Masked: !ctx.AreIRQsEnabled);
        int index = (int)Processor;
        if (state == s_lastIrqState[index])
        {
            return;
        }

        s_lastIrqState[index] = state;
        s_irqTraceCount++;
        Console.Error.WriteLine(
            $"IRQTRACE {Processor} ime={state.IME} ie=0x{state.IE:X} if=0x{state.IF:X} masked={(state.Masked ? 1 : 0)} " +
            $"pc=0x{(Processor == Processor.ARM9 ? NTRDebug9() : NTRDebug7()):X8} pending={interrupts.IsPending}");
    }

    private static uint NTRDebug9() => NTRModern.DebugState.LastARM9Address;
    private static uint NTRDebug7() => NTRModern.DebugState.LastARM7Address;

    private static long s_eventCalls;
    private static long s_irqDelivered;
    private static long s_irqSeenEnabled;
    private static readonly string ForceIrq = Environment.GetEnvironmentVariable("MM3_FORCE_IRQ") ?? string.Empty;
    private static readonly string Poke = Environment.GetEnvironmentVariable("MM3_POKE") ?? string.Empty;
    private static readonly uint PokeAddress = ParseHex(Poke.Split(':') is { Length: > 0 } parts ? parts[0] : null);
    private static readonly uint PokeMask = ParseHex(Poke.Split(':') is { Length: > 1 } parts2 ? parts2[1] : null);
    private static long s_pokeCounter;

    private static uint ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out uint value) ? value : 0;
    }

    /// <summary>Debug-only: <c>MM3_POKE=address:mask</c> keeps OR-ing a mask into a word (to test a wait loop).</summary>
    private static readonly (uint Address, uint Mask) PokeClear = ParsePokeClear();

    private static (uint, uint) ParsePokeClear()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_POKECLEAR");
        if (text is { Length: > 0 })
        {
            string[] parts = text.Split(':');
            if (parts.Length == 2
                && uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint address)
                && uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint mask))
            {
                return (address, mask);
            }
        }

        return (0, 0);
    }

    private static int s_pokeClearCounter;

    /// <summary>
    /// Diagnostic pokes applied on every event check. Comma-separated pairs are accepted so one run can set several
    /// fields at once, e.g. MM3_POKE32=03806E0C:00000001,03806E10:037FCD2D (PC_REPORT §404/§405).
    /// </summary>
    private static readonly (uint Address, uint Value)[] PokeWrites = ParsePokeWrites();
    private static int s_pokeWriteCounter;

    private static (uint, uint)[] ParsePokeWrites()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_POKE32");
        if (text is not { Length: > 0 })
        {
            return [];
        }

        var result = new System.Collections.Generic.List<(uint, uint)>();
        foreach (string entry in text.Split(','))
        {
            string[] parts = entry.Split(':');
            if (parts.Length == 2
                && uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint address)
                && uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint value))
            {
                result.Add((address, value));
            }
        }

        return result.ToArray();
    }

    private static readonly bool AssumeSync = Environment.GetEnvironmentVariable("MM3_ASSUME_SYNC") == "1";
    private static int s_syncWait;

    /// <summary>
    /// Experimental (MM3_ASSUME_SYNC=1): the ARM9's zero-entry transfer waits for a completion the ARM7 provably never
    /// sends and no ARM9 interrupt can deliver (PC_REPORT §181-§187). When the busy word has been set for a while,
    /// clear it as if the transfer had finished, so the rest of the boot pipeline can be exercised.
    /// </summary>
    private void AssumeTransferCompleted()
    {
        if (!AssumeSync || Processor != NTRModern.Processor.ARM9)
        {
            return;
        }

        try
        {
            uint busy = NTRModern.ARM9.Memory.Read16(0x02115CBA);
            if ((busy & 2) == 0)
            {
                s_syncWait = 0;
                return;
            }

            if (++s_syncWait > 2000)
            {
                s_syncWait = 0;
                NTRModern.ARM9.Memory.Write16(0x02115CBA, (ushort)(busy & ~2u));
            }
        }
        catch (NotSupportedException)
        {
        }
    }

    /// <summary>
    /// Experimental (MM3_CMDRECEIPT=1): the ARM7 firmware completes "command 6" through a private syscall protocol we have
    /// not reconstructed, so the ARM9 spins forever in FUN_02008760 on the busy bit (PC_REPORT §355/§423/§427). A one-shot
    /// clear loses a race with the sender, so clear it on every event check *after* the ARM7 has consumed at least one
    /// FIFO word. Runtime shim only; it makes no claim about the real protocol.
    /// </summary>
    /// <summary>
    /// Diagnostic (MM3_STUCKDETECT=1): if the recent block addresses all sit inside one small window, the guest is
    /// spinning. Printing the window once names the stuck loop without any manual tracing (PC_REPORT §433).
    /// </summary>
    private static readonly bool StuckDetect = Environment.GetEnvironmentVariable("MM3_STUCKDETECT") == "1";
    private int s_stuckBlocks;

    private void DetectStuckLoop()
    {
        if (!StuckDetect || (++s_stuckBlocks % 200000) != 0)
        {
            return;
        }

        var recent = NTRModern.RecentAddresses.Recent(Processor, 8);
        if (recent.Length < 4)
        {
            return;
        }

        uint low = recent[0], high = recent[0];
        foreach (uint address in recent)
        {
            if (address < low) low = address;
            if (address > high) high = address;
        }

        if (high - low <= 0x100)
        {
            Console.Error.WriteLine($"STUCK {Processor} window=0x{low:X8}..0x{high:X8} blocks={s_stuckBlocks}");
        }
    }

    private void ApplyCommandReceipt()
    {
        if (Processor != NTRModern.Processor.ARM9
            || Environment.GetEnvironmentVariable("MM3_CMDRECEIPT") != "1"
            || NTRModern.IPC.ConsumedCount == 0)
        {
            return;
        }

        try
        {
            ushort busy = NTRModern.ARM9.Memory.Read16(0x02115CBA);
            if ((busy & 2) != 0)
            {
                NTRModern.ARM9.Memory.Write16(0x02115CBA, (ushort)(busy & ~2));
            }
        }
        catch (NotSupportedException)
        {
        }
    }

    private void ApplyPoke()
    {
        if (PokeWrites.Length == 0 || ++s_pokeWriteCounter % 50 != 0)
        {
            return;
        }

        foreach (var poke in PokeWrites)
        {
            try
            {
                NTRModern.ARM9.Memory.Write32(poke.Address, poke.Value);
            }
            catch (NotSupportedException)
            {
                try
                {
                    NTRModern.ARM7.Memory.Write32(poke.Address, poke.Value);
                }
                catch (NotSupportedException)
                {
                }
            }
        }

        if (PokeClear.Address != 0 && Processor == Processor.ARM9 && ++s_pokeClearCounter % 500 == 0)
        {
            uint clearCurrent = NTRModern.ARM9.Memory.Peek32(PokeClear.Address);
            if ((clearCurrent & PokeClear.Mask) != 0)
            {
                NTRModern.ARM9.Memory.Write32(PokeClear.Address, clearCurrent & ~PokeClear.Mask);
            }
        }

        if (PokeAddress == 0 || PokeMask == 0 || Processor != Processor.ARM9)
        {
            return;
        }

        if (++s_pokeCounter % 500 != 0)
        {
            return;
        }

        uint current = NTRModern.ARM9.Memory.Peek32(PokeAddress);
        if ((current & PokeMask) != PokeMask)
        {
            NTRModern.ARM9.Memory.Write32(PokeAddress, current | PokeMask);
        }
    }

    /// <summary>Debug-only: <c>MM3_PCSTOP=addr[,addr…]</c> prints registers and a stack window on the first hit.</summary>
    private void StopAtAddress(RecompContext ctx, uint? address)
    {
        if (address is not uint here)
        {
            return;
        }

        uint aligned = here & ~1u;
        if (PCStopAddresses.Count == 0 || s_pcStopped.Contains(aligned) || !PCStopAddresses.Contains(aligned))
        {
            return;
        }

        s_pcStopped.Add(aligned);
        Console.Error.WriteLine($"PCSTOP {Processor} pc={here:X8} sp={ctx.R13:X8} cpsr={ctx.CPSR:X8} lr={ctx.R14:X8}");
        Console.Error.WriteLine($"       r0={ctx.R0:X8} r1={ctx.R1:X8} r2={ctx.R2:X8} r3={ctx.R3:X8} r4={ctx.R4:X8} r5={ctx.R5:X8} r6={ctx.R6:X8} r7={ctx.R7:X8}");
        for (uint offset = 0; offset < 0x20; offset += 4)
        {
            uint value = Processor == Processor.ARM9
                ? NTRModern.ARM9.Memory.Peek32(ctx.R13 + offset)
                : NTRModern.ARM7.Memory.Peek32(ctx.R13 + offset);
            Console.Error.WriteLine($"       [sp+0x{offset:X2}] = {value:X8}");
        }

        foreach (uint peekAddress in PeekAddresses)
        {
            uint value;
            try
            {
                value = Processor == Processor.ARM9
                    ? NTRModern.ARM9.Memory.Read32(peekAddress)
                    : NTRModern.ARM7.Memory.Read32(peekAddress);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"       [0x{peekAddress:X8}] = ({error.Message})");
                continue;
            }

            Console.Error.WriteLine($"       [0x{peekAddress:X8}] = {value:X8}");
        }
    }

    private static readonly uint[] PeekAddresses =
    [
        .. (Environment.GetEnvironmentVariable("MM3_PEEK") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseHex)
            .Where(address => address != 0),
    ];

    private static readonly HashSet<uint> PCStopAddresses =
    [
        .. (Environment.GetEnvironmentVariable("MM3_PCSTOP") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => ParseHex(text) & ~1u)
            .Where(address => address != 0),
    ];

    private static readonly HashSet<uint> s_pcStopped = [];

    private static readonly bool s_stateLog = Environment.GetEnvironmentVariable("MM3_STATELOG") == "1";    private static long s_stateCounter9;
    private static long s_stateCounter7;

    /// <summary>Periodically reports whether this CPU could take an interrupt at all, and why not.</summary>
    private void LogInterruptState(RecompContext ctx, uint? address)
    {
        if (!s_stateLog)
        {
            return;
        }

        long count = Processor == Processor.ARM9 ? ++s_stateCounter9 : ++s_stateCounter7;
        if (count % 2000 != 0)
        {
            return;
        }

        var interrupts = Hardware.InterruptsOf(Processor);
        Console.Error.WriteLine(
            $"STATE {Processor} blocks={count} pc={address:X8} irqEnabled={ctx.AreIRQsEnabled} cpsr={ctx.CPSR:X8} " +
            $"ie={interrupts.IE:X} if={interrupts.IF:X} ime={interrupts.IME:X}");
    }
}
