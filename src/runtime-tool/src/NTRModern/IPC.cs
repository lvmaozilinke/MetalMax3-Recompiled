namespace NTRModern;

internal static class IPC
{
    public const int FIFOSize = 16;
    public const uint WritableControl = SendEmptyIRQ | ReceiveNotEmptyIRQ | Enable;

    // IPCSYNC: this game (through the ARM7 boot code at 0x02380020) writes its data in bits 8-11 and reads the peer's bits
    // 8-11 shifted down, so the model keeps that convention. A spec-style bits-0-3 send field was tried and made the ARM9's
    // wait see 0 instead of 7, which is not progress (PC_REPORT §282).
    private const uint SyncOutput = 0xF << 8;
    private const uint SyncSendIRQ = 1 << 13;
    private const uint SyncIRQEnable = 1 << 14;
    private const uint SendEmpty = 1 << 0;
    private const uint SendFull = 1 << 1;
    private const uint SendEmptyIRQ = 1 << 2;
    private const uint SendClear = 1 << 3;
    private const uint ReceiveEmpty = 1 << 8;
    private const uint ReceiveFull = 1 << 9;
    private const uint ReceiveNotEmptyIRQ = 1 << 10;
    private const uint Error = 1 << 14;
    private const uint Enable = 1 << 15;

    private static readonly End[] Ends = [new(), new()];

    public static void Reset()
    {
        Ends[0] = new End();
        Ends[1] = new End();
    }

    private static bool _arm9Listened;

    public static uint ReadIPCSYNC(Processor self)
    {
        SystemClock.CatchUp(self);
        if (self == Processor.ARM9)
        {
            _arm9Listened = true;
        }

        var end = Ends[(int)self];
        return ((OtherEnd(self).Sync & SyncOutput) >> 8) | end.Sync;
    }

    private static int s_syncLog;
    private static bool _sawFirst7;

    public static void WriteIPCSYNC(Processor self, uint value)
    {
        // Experiment (MM3_DELAYSYNC=1): the ARM7 starts its handshake at 4.29 M cycles, long before the ARM9 reaches its side at
        // 33.35 M (PC_REPORT §297), so the ARM9 never sees the 0->7 transition it waits for. Holding the ARM7's sends until the
        // ARM9 has read the register once reproduces the ordering the real game must have.
        if (Environment.GetEnvironmentVariable("MM3_DELAYSYNC") == "1" && self == Processor.ARM7 && !_arm9Listened)
        {
            return;
        }

        if (Environment.GetEnvironmentVariable("MM3_FIRSTSYNC") == "1" && value == 0x0700 && !_sawFirst7)
        {
            _sawFirst7 = true;
            Console.Error.WriteLine($"FIRSTSYNC ARM7 first 0x0700 at cycles={SystemClock.CyclesOf(Processor.ARM7)}");
        }

        if (s_syncLog < 400 && Environment.GetEnvironmentVariable("MM3_SYNCLOG") == "1")
        {
            s_syncLog++;
            Console.Error.WriteLine($"SYNCWRITE {self} value=0x{value:X4}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(5))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        SystemClock.CatchUp(self);
        Ends[(int)self].Sync = value & (SyncOutput | SyncIRQEnable);
        if ((value & SyncSendIRQ) != 0 && (OtherEnd(self).Sync & SyncIRQEnable) != 0)
        {
            Hardware.InterruptsOf(SystemClock.Other(self)).Raise(Interrupt.IPCSync);
        }
    }

    /// <summary>Diagnostics only: how many words the given CPU still has queued to receive.</summary>
    public static int PendingReceive(Processor self) => OtherEnd(self).Sent.Count;

    /// <summary>Diagnostics only: the raw FIFO control word, before status bits are merged in.</summary>
    public static uint RawControl(Processor self) => Ends[(int)self].Control;

    public static uint ReadIPCFIFOCNT(Processor self)
    {
        SystemClock.CatchUp(self);

        // Experimental (MM3_CMDRECEIPT=1): the ARM7 firmware answers "command 6" through a private syscall protocol we
        // have not reconstructed, so the ARM9's completion word (0x02115CBA bit1) is never cleared and the whole boot
        // stalls in FUN_02008760 (PC_REPORT §355/§423). Treat "the ARM7 consumed a FIFO word" as the completion the
        // ARM9 waits for. This is a runtime shim, not a protocol claim.
        if (self == Processor.ARM7)
        {
            ConsumedCount++;
        }

        var end = Ends[(int)self];
        var receive = OtherEnd(self).Sent;
        // Experiment (MM3_FIFOCNT_BIT4=1): the ARM7 IRQ handler derives its masks from the register address
        // (0x04000184 >> 12 = 0x4000, >> 18 = 0x10) and tests bits 14 and 4, so it only consumes the FIFO when one of
        // those bits is set. Mirror "receive not empty" onto bit 4 to test that interpretation (PC_REPORT §566).
        uint experiment = 0;
        if (Environment.GetEnvironmentVariable("MM3_FIFOCNT_BIT4") == "1" && receive.Count != 0)
        {
            experiment = 1u << 4;
        }

        return experiment | end.Control
            | (end.Sent.Count == 0 ? SendEmpty : 0)
            | (end.Sent.Count == FIFOSize ? SendFull : 0)
            | (receive.Count == 0 ? ReceiveEmpty : 0)
            | (receive.Count == FIFOSize ? ReceiveFull : 0);
    }

    public static void WriteIPCFIFOCNT(Processor self, uint value)
    {
        if (Environment.GetEnvironmentVariable("MM3_FIFOCNTLOG") == "1" && s_cntLog++ < 400)
        {
            uint pc = NTRModern.DebugState.LastARM9Address;
            Console.Error.WriteLine(
                $"FIFOCNTW {self} 0x{Ends[(int)self].Control:X4} -> 0x{value:X4} enable={(value & Enable) != 0} pc9=0x{pc:X8}");
        }

        SystemClock.CatchUp(self);
        var end = Ends[(int)self];
        uint error = (value & Error) != 0 ? 0 : end.Control & Error;
        end.Control = (value & WritableControl) | error;
        if ((value & SendClear) != 0)
        {
            if (Environment.GetEnvironmentVariable("MM3_FIFOCLRLOG") == "1" && s_clearLog++ < 40)
            {
                Console.Error.WriteLine($"FIFOCLR {self} dropped={end.Sent.Count} value=0x{value:X4} before_ctl=0x{end.Control:X4}");
            }

            end.Sent.Clear();
            OtherEnd(self).LastReceived = 0;
        }

        UpdateIRQs();
    }

    private static int s_cntLog;
    private static int s_clearLog;
    private static int s_sendLog;
    private static int s_dropLog;
    private static int s_qDiag;
    private static int s_uplLog;

    public static void Send(Processor self, uint value)
    {
        // Experiment (MM3_SYNCNOTIFY=<hex byte>): the ARM7 polls IPCSYNC ~96x/s and never sees a byte from the
        // ARM9, because the ARM9's IPCSYNC writer sits in an ITCM gap this build cannot generate (PC_REPORT §515).
        // Writing the peer byte here tests whether that notification is what makes the ARM7 drain the FIFO.
        if (self == Processor.ARM9
            && Environment.GetEnvironmentVariable("MM3_SYNCNOTIFY") is { Length: > 0 } syncText
            && uint.TryParse(syncText, System.Globalization.NumberStyles.HexNumber, null, out uint syncByte))
        {
            WriteIPCSYNC(Processor.ARM9, syncByte & 0xFF);
        }

        if (s_sendLog < 400 && Environment.GetEnvironmentVariable("MM3_IPCLOG") == "1")
        {
            s_sendLog++;
            string sendRecent = string.Empty;
            if (Environment.GetEnvironmentVariable("MM3_IPCRECENT") == "1")
            {
                var recent = RecentAddresses.Recent(self, 5);
                sendRecent = " recent=[" + string.Join(" ", System.Array.ConvertAll(recent, a => $"0x{a:X8}")) + "]";
            }

            Console.Error.WriteLine($"IPCSEND {self} value={value:X4} peerQueue={OtherEnd(self).Sent.Count} ownQueue={Ends[(int)self].Sent.Count}{sendRecent}");
        }
        SystemClock.CatchUp(self);
        var end = Ends[(int)self];
        if ((end.Control & Enable) == 0)
        {
            if (s_dropLog < 10 && Environment.GetEnvironmentVariable("MM3_IPCLOG") == "1")
            {
                s_dropLog++;
                Console.Error.WriteLine($"IPCDROP {self} value={value:X4} control=0x{end.Control:X4} (send FIFO disabled)");
            }

            return;
        }

        if (end.Sent.Count == FIFOSize)
        {
            end.Control |= Error;
            return;
        }

        end.Sent.Enqueue(value);
        if (Environment.GetEnvironmentVariable("MM3_SENDIRQ") == "1")
        {
            var target = NTRModern.SystemClock.Other(self);
            var ti = Hardware.InterruptsOf(target);
            uint ifBefore = ti.IF;
            uint ctrl = Ends[(int)target].Control;
            bool cond = (ctrl & ReceiveNotEmptyIRQ) != 0 && Ends[(int)self].Sent.Count != 0;
            Console.Error.WriteLine($"SENDIRQ from={self} v={value:X4} target={target} ctrl=0x{ctrl:X4} peerQ={Ends[(int)self].Sent.Count} cond={cond} ifBefore=0x{ifBefore:X8}");
        }
        if (Environment.GetEnvironmentVariable("MM3_QDIAG") == "1" && s_qDiag++ < 20)
        {
            Console.Error.WriteLine($"QDIAG send {self} v={value:X4} -> arm9Sent={Ends[(int)Processor.ARM9].Sent.Count} arm7Recv(pending)={OtherEnd(Processor.ARM7).Sent.Count}");
        }

        UpdateIRQs();
        if (Environment.GetEnvironmentVariable("MM3_SENDIRQ") == "1")
        {
            var t2 = NTRModern.SystemClock.Other(self);
            Console.Error.WriteLine($"SENDIRQ after target={t2} ifAfter=0x{Hardware.InterruptsOf(t2).IF:X8}");
        }
    }

    /// <summary>How many FIFO words the ARM7 has consumed; used by the MM3_CMDRECEIPT shim.</summary>
    public static int ConsumedCount;

    /// <summary>Experiment (MM3_IPC32=1): model the FIFO as 32-bit entries, the way the reference environment behaves
    /// (melonDS logs pushes of 0x80004106 / 0x40400006, i.e. the high half carries protocol flags) (PC_REPORT §768).</summary>
    public static readonly bool ThirtyTwoBitFifo = Environment.GetEnvironmentVariable("MM3_IPC32") == "1";

    /// <summary>A 32-bit read of IPCFIFORECV consumes two 16-bit entries (low = first).</summary>
    private static int s_recvLog;

    public static uint ReceivePair(Processor self)
    {
        if (s_recvLog < 400 && Environment.GetEnvironmentVariable("MM3_IPCLOG") == "1")
        {
            s_recvLog++;
            var peek = OtherEnd(self).Sent.ToArray();
            string preview = peek.Length >= 2
                ? $"pair=0x{peek[0] | (peek[1] << 16):X8}"
                : peek.Length == 1 ? $"pair=0x{peek[0]:X8} (single)" : "pair=(empty)";
            string recentText = string.Empty;
            if (Environment.GetEnvironmentVariable("MM3_IPCRECENT") == "1")
            {
                var recent = RecentAddresses.Recent(self, 5);
                recentText = " recent=[" + string.Join(" ", System.Array.ConvertAll(recent, a => $"0x{a:X8}")) + "]";
            }

            Console.Error.WriteLine($"IPCRECV {self} count={peek.Length} remaining={Ends[(int)self].Sent.Count} {preview}{recentText}");
        }

        SystemClock.CatchUp(self);
        var end = Ends[(int)self];
        var receive = OtherEnd(self).Sent;
        if (receive.Count == 0)
        {
            end.Control |= Error;
            return end.LastReceived;
        }

        // Experiment (MM3_IPC32=1): one 32-bit entry per read, high half intact.
        if (ThirtyTwoBitFifo)
        {
            uint whole = receive.Dequeue();
            end.LastReceived = whole;
            end.Control &= ~Error;
            UpdateIRQs();
            return whole;
        }

        // IPCFIFORECV is a 32-bit register but each read pops exactly ONE 16-bit word (returned in the low half).
        // Popping two words per read desynchronised the two CPUs' message framing (PC_REPORT §126).
        uint word = receive.Dequeue();
        end.LastReceived = word;
        end.Control &= ~Error;
        UpdateIRQs();
        return word & 0xFFFF;
    }

    public static uint Receive(Processor self)
    {
        SystemClock.CatchUp(self);
        var end = Ends[(int)self];
        var receive = OtherEnd(self).Sent;
        if (receive.Count == 0)
        {
            end.Control |= Error;
            return end.LastReceived;
        }

        if ((end.Control & Enable) == 0)
        {
            // Reading the receive FIFO must consume the entry even when the FIFO is disabled,
            // otherwise a drain loop (as in the IPC interrupt handler) never terminates.
            end.LastReceived = receive.Dequeue();
            UpdateIRQs();
            return end.LastReceived;
        }

        end.LastReceived = receive.Dequeue();
        end.Control &= ~Error;
        UpdateIRQs();
        return end.LastReceived;
    }

    /// <summary>Experiment (MM3_A7AUTOACK=1): consume the words the ARM9 queued for the ARM7 and answer each one with
    /// the type-6 completion reply, so the rest of the pipeline can be exercised. This substitutes for the firmware's
    /// own receive path, which this investigation has not been able to locate (PC_REPORT §599-§607). Off by default.</summary>
    public static void AutoAcknowledgeArm7()
    {
        if (Environment.GetEnvironmentVariable("MM3_A7AUTOACK") != "1")
        {
            return;
        }

        // Lab-only (MM3_A7ACKASYNC=1): answering the ARM9's queued words immediately lets the guest's own handler
        // re-queue the next request inside the same call, which recurses through FUN_020098A4 until the stack dies
        // (A1.167). Defer each reply by one event cycle instead, so the answer arrives asynchronously the way the
        // hardware ARM7 IRQ would deliver it. Default off.
        if (Environment.GetEnvironmentVariable("MM3_A7ACKASYNC") == "1")
        {
            AutoAcknowledgeArm7Deferred();
            return;
        }

        for (int guard = 0; guard < 8 && PendingReceive(Processor.ARM7) > 0; guard++)
        {
            uint word = Receive(Processor.ARM7);
            uint reply = ((word >> 6) << 6) | 6u;
            Send(Processor.ARM7, reply);
            if (Environment.GetEnvironmentVariable("MM3_A7AUTOACKLOG") == "1")
            {
                Console.Error.WriteLine($"A7AUTOACK got=0x{word:X4} reply=0x{reply:X4} left={PendingReceive(Processor.ARM7)}");
            }
        }
    }

    private static readonly Queue<uint> s_deferredReplies = new();

    /// <summary>Lab-only (MM3_A7ACKASYNC=1): queue the ARM7's pending words now and deliver their reply on the
    /// NEXT call, so the guest's handler cannot re-enter itself (A1.167). Default off.</summary>
    private static void AutoAcknowledgeArm7Deferred()
    {
        // Deliver what was queued on the previous cycle first.
        while (s_deferredReplies.Count > 0)
        {
            uint reply = s_deferredReplies.Dequeue();
            Send(Processor.ARM7, reply);
            break;
        }

        for (int guard = 0; guard < 4 && PendingReceive(Processor.ARM7) > 0; guard++)
        {
            uint word = Receive(Processor.ARM7);
            s_deferredReplies.Enqueue(((word >> 6) << 6) | 6u);
        }
    }

    /// <summary>Re-asserts the level-triggered IPC requests. Public so the interrupt controller can call it after a guest acknowledgement (PC_REPORT §561).</summary>
    public static void UpdateIRQs()
    {
        for (var processor = Processor.ARM9; processor <= Processor.ARM7; processor++)
        {
            var end = Ends[(int)processor];
            bool sendEmpty = (end.Control & SendEmptyIRQ) != 0 && end.Sent.Count == 0;
            bool receiveNotEmpty = (end.Control & ReceiveNotEmptyIRQ) != 0 && OtherEnd(processor).Sent.Count != 0;
            // CMOS level semantics: while the condition holds the request stays asserted in IF, and the guest clears
            // it by writing IF. Raising only on the rising edge lost the request whenever it arrived before IME or IE
            // were set up, and then it was never repeated (PC_REPORT §501).
            if (sendEmpty)
            {
                Hardware.InterruptsOf(processor).Raise(Interrupt.IPCSendFIFOEmpty);
            }

            if (receiveNotEmpty)
            {
                Hardware.InterruptsOf(processor).Raise(Interrupt.IPCReceiveFIFONotEmpty);
            }

            if (Environment.GetEnvironmentVariable("MM3_UPLLOG") == "1" && s_uplLog++ < 20000)
            {
                Console.Error.WriteLine(
                    $"UPL {processor} ctrl=0x{end.Control:X4} peerSent={OtherEnd(processor).Sent.Count} "
                    + $"ownSent={end.Sent.Count} sendEmpty={sendEmpty} recvNotEmpty={receiveNotEmpty}");
            }

            (end.SendEmptyCondition, end.ReceiveNotEmptyCondition) = (sendEmpty, receiveNotEmpty);
        }
    }

    /// <summary>Debug hook: queue a word as if the given CPU had sent it (MM3_IPCINJECT).</summary>
    public static void DebugSend(Processor self, uint value) => Send(self, value & 0xFFFF);

    private static End OtherEnd(Processor self) => Ends[(int)SystemClock.Other(self)];

    private sealed class End
    {
        public readonly Queue<uint> Sent = new(FIFOSize);

        public uint Sync;
        public uint Control;
        public uint LastReceived;
        public bool SendEmptyCondition;
        public bool ReceiveNotEmptyCondition;
    }
}
