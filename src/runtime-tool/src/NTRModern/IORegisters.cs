namespace NTRModern;

internal static class IORegisters
{
    private static int s_cnt7Log;
    private static int s_cnt9Log;

    private static uint ReadCntLogged(Processor processor)
    {
        uint value = IPC.ReadIPCFIFOCNT(processor);
        if (processor == Processor.ARM7
            && Environment.GetEnvironmentVariable("MM3_CNT7") == "1" && s_cnt7Log < 40)
        {
            s_cnt7Log++;
            Console.Error.WriteLine(
                $"CNT7 n={s_cnt7Log} raw=0x{value:X4} ctrl=0x{IPC.RawControl(processor):X4} "
                + $"peerQ={IPC.PendingReceive(processor)} ownQ={IPC.PendingReceive(SystemClock.Other(processor))} "
                + $"bit4={((value & 0x10) != 0)} bit8={((value & 0x100) != 0)} "
                + $"pc=0x{((NTRModern.RecentAddresses.Recent(processor, 1)).Length > 0 ? NTRModern.RecentAddresses.Recent(processor, 1)[0] : 0u):X8}");
        }

        // A1.21: the ARM9 side of the same picture. `peerQ` is what the ARM9 can still receive.
        if (processor == Processor.ARM9
            && Environment.GetEnvironmentVariable("MM3_CNT9") == "1" && s_cnt9Log < 60)
        {
            s_cnt9Log++;
            Console.Error.WriteLine(
                $"CNT9 n={s_cnt9Log} raw=0x{value:X4} ctrl=0x{IPC.RawControl(processor):X4} "
                + $"recvPending={IPC.PendingReceive(processor)} ownSent={IPC.PendingReceive(SystemClock.Other(processor))} "
                + $"empty={((value & 0x100) != 0)} err={((value & 0x4000) != 0)} "
                + $"pc=0x{((NTRModern.RecentAddresses.Recent(processor, 1)).Length > 0 ? NTRModern.RecentAddresses.Recent(processor, 1)[0] : 0u):X8}");
        }

        return value;
    }

    private const uint DISPSTAT = 0x004;
    private const uint Timers0 = 0x100;
    private const uint TimersEnd = Timers0 + 0x10;
    private const uint KEYINPUT = 0x130;
    private const uint IPCSYNC = 0x180;
    private const uint IPCFIFOCNT = 0x184;
    private const uint IPCFIFOSEND = 0x188;
    private static int s_imeLog;
    private const uint IME = 0x208;
    private const uint IE = 0x210;
    private const uint IF = 0x214;
    private const uint IPCFIFORECV = 0x100000;

    public static (uint Word, int Shift, uint Mask) Locate(uint address, int size)
    {
        uint offset = address & 0x00FFFFFF;
        int shift = (int)(offset & 3) * 8;
        uint mask = (size == 4 ? uint.MaxValue : (1u << (size * 8)) - 1) << shift;
        return (offset & ~3u, shift, mask);
    }

    public static uint? Read(Processor processor, uint word, int size, uint mask)
    {
        var interrupts = Hardware.InterruptsOf(processor);
        var timers = Hardware.TimersOf(processor);
        uint? result = word switch
        {
            DISPSTAT => Video.ReadDISPSTAT(processor) | ((uint)Video.VCOUNT << 16),
            >= DMA.FirstRegister and <= DMA.LastRegister => Hardware.DMAOf(processor).Read(word),
            >= Timers0 and < TimersEnd => timers.ReadCounter(TimerOf(word)) | ((uint)timers.ReadControl(TimerOf(word)) << 16),
            KEYINPUT => Keypad.KEYINPUT | ((uint)Keypad.ReadKEYCNT(processor) << 16),
            IPCSYNC => IPC.ReadIPCSYNC(processor),
            IPCFIFOCNT => ReadCntLogged(processor),
            IME => interrupts.IME,
            IE => interrupts.IE,
            IF => interrupts.IF,
            IPCFIFORECV when size == 4 => IPC.ReceivePair(processor),
            IPCFIFORECV when size == 2 => IPC.Receive(processor),
            IPCFIFORECV => IPC.Receive(processor),
            >= SoundLab.Base and < SoundLab.End when SoundLab.Enabled => SoundLab.Read(processor, word, size),
            _ => GameCard.Read(processor, word, mask),
        };
        Trace(processor, "R", word, size, result ?? 0);
        return result;
    }

    public static bool Write(Processor processor, uint word, int size, uint value, uint mask)
    {
        var interrupts = Hardware.InterruptsOf(processor);
        var timers = Hardware.TimersOf(processor);
        Trace(processor, "W", word, size, value);
        switch (word)
        {
            case DISPSTAT when (mask & 0xFFFF0000) == 0:
                Video.WriteDISPSTAT(processor, (ushort)Merge(Video.ReadDISPSTAT(processor), value, mask));
                return true;
            case >= DMA.FirstRegister and <= DMA.LastRegister:
                var dma = Hardware.DMAOf(processor);
                dma.Write(word, Merge(dma.Read(word), value, mask));
                return true;
            case >= Timers0 and < TimersEnd:
                int timer = TimerOf(word);
                if ((mask & 0xFFFF) != 0)
                {
                    timers.WriteReload(timer, (ushort)Merge(timers.ReadReload(timer), value, mask));
                }

                if ((mask & 0xFFFF0000) != 0)
                {
                    timers.WriteControl(timer, (ushort)(Merge((uint)timers.ReadControl(timer) << 16, value, mask) >> 16));
                }

                return true;
            case KEYINPUT when (mask & 0xFFFF) == 0:
                Keypad.WriteKEYCNT(processor, (ushort)(Merge((uint)Keypad.ReadKEYCNT(processor) << 16, value, mask) >> 16));
                return true;
            case IPCSYNC:
                IPC.WriteIPCSYNC(processor, Merge(IPC.ReadIPCSYNC(processor), value, mask));
                return true;
            case IPCFIFOCNT:
                IPC.WriteIPCFIFOCNT(processor, Merge(IPC.ReadIPCFIFOCNT(processor) & IPC.WritableControl, value, mask));
                return true;
            case IPCFIFOSEND when size == 4:
                // IPCFIFOSEND is a 32-bit register but only its low half is queued (one 16-bit word per write).
                // Sending the full value made the two CPUs disagree about the message framing (PC_REPORT §108).
                // Experiment (MM3_IPC32=1): the reference environment pushes the whole 32-bit word
                // (0x80004106 / 0x40400006, melonDS MM3IPCPUSH), so the high half is part of the protocol.
                IPC.Send(processor, NTRModern.IPC.ThirtyTwoBitFifo ? value : value & 0xFFFF);
                return true;
            case IME:
                {
                    uint merged = Merge(interrupts.IME, value, mask);
                    if (s_imeLog < 4000 && Environment.GetEnvironmentVariable("MM3_IMEW") == "1")
                    {
                        s_imeLog++;
                        uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
                        Console.Error.WriteLine($"IMEw n={s_imeLog} p={processor} val=0x{value:X8} mask=0x{mask:X8} merged=0x{merged:X8} size={size} pc=0x{pc:X8}");
                    }

                    interrupts.WriteIME(merged);
                    return true;
                }
            case IE:
                interrupts.WriteIE(Merge(interrupts.IE, value, mask));
                return true;
            case IF:
                interrupts.Acknowledge(value & mask);
                if (processor == Processor.ARM9)
                {
                    GeometryEngine.UpdateInterrupt();
                }

                return true;
            case >= SoundLab.Base and < SoundLab.End when SoundLab.Enabled:
                SoundLab.Write(processor, word, size, value, mask);
                return true;
            default:
                return GameCard.Write(processor, word, value, mask);
        }
    }

    public static uint Merge(uint current, uint value, uint mask) => (current & ~mask) | (value & mask);

    private static int s_ioTrace;

    private static void Trace(Processor processor, string direction, uint word, int size, uint value)
    {
        if (s_ioTrace >= 600 || Environment.GetEnvironmentVariable("MM3_IO_TRACE") != "1")
        {
            return;
        }

        // DMA0-3, sound FIFO A/B, sound channels/control.
        if (!((word >= 0xA0 && word < 0xA8)
              || (word >= 0xB0 && word < 0xE0)
              || (word >= 0x400 && word < 0x520)))
        {
            return;
        }

        s_ioTrace++;
        uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
        Console.Error.WriteLine(
            $"IOTR {direction} {processor} addr=0x{0x04000000u + word:X8} size={size} val=0x{value:X8} pc=0x{pc:X8}");
    }

    public static NotSupportedException Unsupported(Processor processor, string access, uint address, int size)
    {
        return new NotSupportedException($"The {processor} tried to {access} {size * 8} bits of the I/O register at 0x{address:X8}, which isn't supported.");
    }

    private static int TimerOf(uint word) => (int)(word - Timers0) / 4;
}
