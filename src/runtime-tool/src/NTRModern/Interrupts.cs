namespace NTRModern;

/// <summary>Everything that can interrupt a CPU. Each one has the same bit it has in IE and IF.</summary>
[Flags]
public enum Interrupt : uint
{
    VBlank = 1u << 0,
    HBlank = 1u << 1,
    VCount = 1u << 2,
    Timer0 = 1u << 3,
    Timer1 = 1u << 4,
    Timer2 = 1u << 5,
    Timer3 = 1u << 6,
    RTC = 1u << 7,
    DMA0 = 1u << 8,
    DMA1 = 1u << 9,
    DMA2 = 1u << 10,
    DMA3 = 1u << 11,
    Keypad = 1u << 12,
    GBASlot = 1u << 13,
    IPCSync = 1u << 16,
    IPCSendFIFOEmpty = 1u << 17,
    IPCReceiveFIFONotEmpty = 1u << 18,
    CardTransferComplete = 1u << 19,
    CardIREQ = 1u << 20,
    GeometryCommandFIFO = 1u << 21,
    ScreensUnfolding = 1u << 22,
    SPI = 1u << 23,
    Wifi = 1u << 24,
}

internal sealed class Interrupts(Processor processor)
{
    public uint IME { get; private set; }

    public uint IE { get; private set; }

    public uint IF { get; private set; }

    public bool IsRequested => (IE & IF) != 0;

    public bool IsPending => (IME & 1) != 0 && IsRequested;

    private static int s_irqLog;

    /// <summary>Lab-only (A1.250): exact VBlank raise counters per processor, bypassing the 40-line log cap.</summary>
    public static long VblankRaises9;
    public static long VblankRaises7;

    public void Raise(Interrupt interrupt)
    {
        if (s_irqLog < 40 && Environment.GetEnvironmentVariable("MM3_IRQLOG") == "1")
        {
            s_irqLog++;
            Console.Error.WriteLine($"IRQ raise {interrupt} on {processor} IF={IF:X} IE={IE:X} IME={IME}");
        }
        if ((interrupt == Interrupt.IPCReceiveFIFONotEmpty || interrupt == Interrupt.IPCSendFIFOEmpty)
            && Environment.GetEnvironmentVariable("MM3_IPCRAISE") == "1" && s_ipcRaise < 20000)
        {
            s_ipcRaise++;
            Console.Error.WriteLine($"IPCRAISE {processor} {interrupt} if_before=0x{IF:X} ie=0x{IE:X} ime={IME} inst={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this)}");
        }

        // Experiment (MM3_IPC_ONLY=1): suppress every ARM7 interrupt except the IPC ones, so the firmware's
        // lowest-set-bit dispatcher cannot starve bit 18. Tests the priority hypothesis of PC_REPORT §589/§592.
        if (Environment.GetEnvironmentVariable("MM3_IPC_ONLY") == "1"
            && processor == Processor.ARM7
            && interrupt != Interrupt.IPCReceiveFIFONotEmpty
            && interrupt != Interrupt.IPCSendFIFOEmpty)
        {
            return;
        }

        // Experiment (MM3_TICKPUMP=1): a timer interrupt that lands while the same bit is still pending is
        // coalesced by the single IF bit; remember it so the parked wait loop can apply the missed tick.
        if (Environment.GetEnvironmentVariable("MM3_TICKPUMP") == "1"
            && processor == Processor.ARM7
            && interrupt == Interrupt.Timer0
            && (IF & (uint)Interrupt.Timer0) != 0)
        {
            SystemClock.NoteCoalescedTimerTick();
        }

        if (interrupt == Interrupt.VBlank)
        {
            if (processor == Processor.ARM9) VblankRaises9++; else VblankRaises7++;
        }

        IF |= (uint)interrupt;
        CheckPending();
        // Deliver at the CPU's next block boundary instead of waiting for the scheduled clock event: the DS checks
        // the IRQ line after every instruction, and short unmasked windows otherwise lose the interrupt (PC_REPORT §103).
        SystemClock.RequestInterruptCheck(processor);

        // Experiment (MM3_IRQWAKE_ONRAISE=1): on hardware an enabled pending interrupt wakes a CPU that parked because
        // it had no runnable activation (melonDS does this explicitly in NDS::SetIRQ for CPUStop_Sleep). Without it the
        // ARM7 stays IsStopped for ever and never answers the queued IPC words (PC_REPORT §640).
        bool wakeAll = Environment.GetEnvironmentVariable("MM3_IRQWAKE_ONRAISE") == "1";
        bool wakeArm7Only = Environment.GetEnvironmentVariable("MM3_IRQWAKE_ONRAISE7") == "1";
        // Experiment (MM3_IRQWAKE_WAIT=1): also wake when the CPU is merely blocked in a resume wait (the port's
        // normal "parked task" state), which IsStoppedFor does not cover (PC_REPORT §797).
        bool wakeWait = Environment.GetEnvironmentVariable("MM3_IRQWAKE_WAIT") == "1"
            && SystemClock.IsCurrentWaiting(processor);
        if ((wakeAll || (wakeArm7Only && processor == Processor.ARM7) || wakeWait)
            && IsPending
            && (SystemClock.IsStoppedFor(processor) || wakeWait))
        {
            if (s_wakeOnRaise < 20)
            {
                s_wakeOnRaise++;
                Console.Error.WriteLine($"IRQWAKERAISE {processor} ie=0x{IE:X8} if=0x{IF:X8}");
            }

            // WakePartner returns false when nothing is parked, so no extra state is needed here.
            SystemClock.WakePartner?.Invoke(processor);
        }
    }

    /// <summary>Diagnostics (MM3_IME_FORCE=1): keeps global interrupt enable on so the ARM7 can service a pending
    /// request. The guest leaves IME at 0 after taking the branch that skips the critical-section exit
    /// (PC_REPORT §570/§571), which stops interrupt delivery entirely.</summary>
    private static readonly bool s_imeForce = Environment.GetEnvironmentVariable("MM3_IME_FORCE") == "1";

    private static int s_imeEdge;

    public void WriteIME(uint value)
    {
        {
            uint next = value & 1;
            if (processor == Processor.ARM9 && next != (IME & 1) && s_imeEdge < 40)
            {
                s_imeEdge++;
                uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
                Console.Error.WriteLine($"IMEEDGE n={s_imeEdge} {IME & 1}->{next} pc=0x{pc:X8} if=0x{IF:X8} ie=0x{IE:X8}");
            }
        }

        // Diagnostics (MM3_IME_FORCE=1): ignore attempts to disable global interrupts, so a pending IPC request
        // can still be serviced. PC_REPORT §571 explains why the guest leaves IME at 0.
        IME = s_imeForce ? 1u : value & 1;
        CheckPending();
    }

    public void WriteIE(uint value)
    {
        IE = value;
        CheckPending();
    }

    private static int s_ackLog;
    private static int s_ackAll;
    private static int s_ackDiag;
    private static int s_ipcRaise;
    private static int s_wakeOnRaise;
    private static int s_ack18;

    public void Acknowledge(uint value)
    {
        if (s_ackLog < 20 && Environment.GetEnvironmentVariable("MM3_ACKLOG") == "1")
        {
            s_ackLog++;
            var recent = RecentAddresses.Recent(processor, 5);
            Console.Error.WriteLine($"ACK {processor} value={value:X} IF_before={IF:X} recent=[{string.Join(" ", System.Array.ConvertAll(recent, a => $"0x{a:X8}"))}]");
        }
        if ((IF & value & 0x40000u) != 0 && Environment.GetEnvironmentVariable("MM3_ACK18") == "1" && s_ack18++ < 20)
        {
            Console.Error.WriteLine(
                $"ACK18 value=0x{value:X8} if_before=0x{IF:X8} if_after=0x{IF & ~value:X8} inst={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this)}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("NTRModern.") || l.Contains("LibRecomp.")).Take(4))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_ACKALL") == "1" && s_ackAll < 60)
        {
            s_ackAll++;
            Console.Error.WriteLine($"ACKALL {processor} value=0x{value:X8} if_before=0x{IF:X8} if_after=0x{IF & ~value:X8}");
        }

        IF &= ~value;

        // The IPC FIFO interrupts are level triggered: an acknowledgement must immediately re-assert the request if its
        // condition still holds, otherwise a second queued word never raises a second interrupt (PC_REPORT §561).
        if (Environment.GetEnvironmentVariable("MM3_IRQACKDIAG") == "1" && s_ackDiag < 40)
        {
            s_ackDiag++;
            Console.Error.WriteLine(
                $"ACKDIAG {processor} value=0x{value:X} if_before=0x{IF:X} "
                + $"fifocnt=0x{IPC.ReadIPCFIFOCNT(processor):X} raw=0x{IPC.RawControl(processor):X} "
                + $"pending={IPC.PendingReceive(processor)}");
        }

        IPC.UpdateIRQs();
    }

    public void Reset() => (IME, IE, IF) = (0, 0, 0);

    private void CheckPending()
    {
        if (IsPending)
        {
            SystemClock.NextEventOf(processor) = SystemClock.CyclesOf(processor);
        }
    }
}
