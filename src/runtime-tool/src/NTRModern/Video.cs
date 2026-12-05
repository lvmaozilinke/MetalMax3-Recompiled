namespace NTRModern;

/// <summary><c>Video</c> is the DS's two screens. Subscribe to <see cref="FrameFinished"/> to get each frame as soon as it's done.</summary>
public static class Video
{
    public const int VisibleLines = 192;
    public const int TotalLines = 263;

    internal const long CyclesPerLine = DotsPerLine * BusCyclesPerDot * SystemClock.BusCycle;

    private const int RenderingStartLine = 214;
    private const long DotsPerLine = 355;
    private const long BusCyclesPerDot = 6;
    private const ushort VBlankFlag = 1 << 0;
    private const ushort HBlankFlag = 1 << 1;
    private const ushort VCountFlag = 1 << 2;
    private const ushort VBlankIRQEnable = 1 << 3;
    private const ushort HBlankIRQEnable = 1 << 4;
    private const ushort VCountIRQEnable = 1 << 5;
    private const ushort VCountSettingBit8 = 1 << 7;
    private const ushort Writable = 0xFFB8;

    private static readonly long[] CyclesUntilHBlank = [1606 * SystemClock.BusCycle, 1613 * SystemClock.BusCycle];
    private static readonly ushort[] Settings = new ushort[2];
    private static readonly bool[] IsInHBlank = new bool[2];
    private static readonly SystemClock.Event[] HBlankEvents =
    [
        SystemClock.CreateEvent(_ => StartHBlank(Processor.ARM9)),
        SystemClock.CreateEvent(_ => StartHBlank(Processor.ARM7)),
    ];

    private static readonly SystemClock.Event LineEvent = SystemClock.CreateEvent(StartLine);
    private static readonly VideoFrame Frame = new();

    private static FramePacer? _pacer;
    private static int _line;
    private static long _startedAt;

    private static int s_dispLog;

    /// <summary>
    /// Gives you each frame once its last visible line is drawn. Please note that this isn't called on your own
    /// thread, and that you get the same <see cref="VideoFrame"/> every time, so copy whatever you need before you
    /// return.
    /// </summary>
    public static event Action<VideoFrame>? FrameFinished;

    internal static ushort VCOUNT => (ushort)_line;

    /// <summary>Diagnostics: the current scanline, for stall forensics.</summary>
    public static ushort VCountForDiagnostics => (ushort)_line;
    /// <summary>Lab-only (A1.246): expose clock facts to probes without widening SystemClock.</summary>
    /// <summary>Lab-only (A1.247): ARM9 cycle counter, read-only, for probes.</summary>
    /// <summary>Lab-only (A1.250): exact VBlank raise counts per processor.</summary>
    /// <summary>Lab-only (A1.254): compact VBlank raise counts, for time-series probes.</summary>
    public static string VblankCountsForProbes() =>
        $"{NTRModern.Interrupts.VblankRaises9},{NTRModern.Interrupts.VblankRaises7}";

    public static string VblankRaisesForProbes() =>
        $"vblank9={NTRModern.Interrupts.VblankRaises9} "
        + $"vblank7={NTRModern.Interrupts.VblankRaises7} "
        + $"sets9=0x{DispstatForProbes(Processor.ARM9):X4} sets7=0x{DispstatForProbes(Processor.ARM7):X4}";

    public static long Cyc9ForProbes() => SystemClock.CyclesForProbes(Processor.ARM9);

    /// <summary>Lab-only (A1.255): line-event lag statistics.</summary>
    public static string LineLagForProbes() =>
        $"lagCount={LineLagCount} lagAvg={(LineLagCount == 0 ? 0 : LineLagSum / LineLagCount)} "
        + $"lagMax={LineLagMax} cycPerLine={CyclesPerLine}";

    public static string Clockprobe() =>
        $"next={SystemClock.EarliestEventForProbes()} cyc9={SystemClock.CyclesForProbes(Processor.ARM9)} line={_line}";


    /// <summary>Lab-only read-only accessor (A1.236): expose the current DISPSTAT settings to a probe.</summary>
    public static ushort DispstatForProbes(Processor processor) => ReadDISPSTAT(processor);
    /// <summary>Lab-only (A1.239): expose engine A's DISPCNT to a probe.</summary>
    /// <summary>Lab-only (A1.239): expose a BGxCNT register to a probe.</summary>
    /// <summary>Lab-only (A1.240): expose DISP3DCNT (0x60) to a probe.</summary>
    public static ushort Disp3dCntForProbes(Processor processor) =>
        (processor == Processor.ARM9 ? Engine2D.A : Engine2D.B).RegisterAt(0x60u);

    /// <summary>Lab-only (E1): write an engine register through the port's normal write path.</summary>
    /// <summary>Lab-only (E1-v2): whether 0x06000000 currently maps to a VRAM bank, without throwing.</summary>
    /// <summary>Lab-only (E1-v4): report which 4 KiB pages of `base`..`base+len` map to a VRAM bank.</summary>
    public static string VramMapScanForProbes(uint baseAddress, uint length)
    {
        var sb = new System.Text.StringBuilder();
        for (uint off = 0; off < length; off += 0x4000u)
        {
            bool ok;
            try { _ = VRAM.LocateARM9(baseAddress + off); ok = true; } catch { ok = false; }
            if (ok) sb.Append('+').Append(off.ToString("X")).Append(' ');
        }
        return sb.Length == 0 ? "(none mapped)" : sb.ToString().TrimEnd();
    }

    /// <summary>Lab-only (A1.269): DMA transfer count and last destination, for probes.</summary>
    /// <summary>Lab-only (A1.270): full DMA transfer list for probes.</summary>
    public static string DmaLogForProbes() =>
        $"dmaLog count={ARM9.IO.DMA.ProbeLog.Count}|" + string.Join("|", ARM9.IO.DMA.ProbeLog);

    public static string DmaProbeForProbes() =>
        $"dma9 n={ARM9.IO.DMA.ProbeTransfers} lastDst=0x{ARM9.IO.DMA.ProbeLastDestination:X8}";

    /// <summary>Lab-only (A1.271): number of live OAM objects, so "OBJ layer has sprites" is measured.</summary>
    public static string ObjEngineStateForProbes()
    {
        // OAM is 0x800 bytes; each object is 8 bytes (3 attributes + 1 filler). Count non-zero objects.
        int nonZero = 0;
        for (uint off = 0; off < 0x800u; off += 8u)
        {
            uint a0 = NTRModern.ARM9.Memory.Peek32(0x07000000u + off);
            uint a1 = NTRModern.ARM9.Memory.Peek32(0x07000000u + off + 4u);
            if (a0 != 0 || a1 != 0)
            {
                nonZero++;
            }
        }

        return $"oamNonZeroSlots={nonZero}/256";
    }



    /// <summary>Lab-only (A1.304): the GX CLEAR_COLOR register (0x0350), which decides whether the 3D
    /// layer paints an opaque full-screen colour even with zero polygons.</summary>
    /// <summary>Lab-only (A1.306): POWCNT1, which gates both LCDs and each engine's power. The shader
    /// turns an unpowered engine into White, so this is a candidate cause of a white frame.</summary>
    /// <summary>Lab-only (A1.325): installs a sink receiving every blend-register write with its real
    /// managed call stack, for both 2D engines.</summary>
    public static void BlendWriteSinkForProbes(System.Action<uint, ushort, ushort, string> sink)
    {
        Engine2D.SharedWriteSink = sink;
    }

    public static ushort PowerControlForProbes() => ARM9.IO.GraphicsPowerControl;

    public static uint ClearColorForProbes()
    {
        var regs = RenderingEngine.ControlRegisters;
        return (uint)(regs[0x20] | (regs[0x21] << 8) | (regs[0x22] << 16) | (regs[0x23] << 24));
    }

    /// <summary>Lab-only: the live VRAM bytes, for comparing against a frame snapshot.</summary>
    public static ReadOnlySpan<byte> VramDataForProbes() => VRAM.Data;
    /// <summary>Lab-only: physical VRAM offset the CPU window maps to.</summary>
    public static int VramPhysForProbes(uint address) => VRAM.LocateARM9(address);
    /// <summary>Lab-only: write a VRAMCNT byte through the canonical path so the page
    /// table is rebuilt.</summary>
    public static void WriteVramCntForProbes(int bank, byte value) =>
        VRAM.WriteVRAMCNT(bank, value);

    /// <summary>Lab-only: read one VRAMCNT byte without the CPU I/O path.</summary>
    public static byte VramCntByteForProbes(int bank) => VRAM.VRAMCNT[bank];
    /// <summary>Lab-only: write VRAM at a PHYSICAL offset, bypassing the CPU page map.</summary>
    public static void VramPhysicalWriteForProbes(int physicalOffset, byte value) =>
        VRAM.Data[physicalOffset] = value;

    /// <summary>Lab-only: read VRAM at a PHYSICAL offset.</summary>
    public static byte VramPhysicalReadForProbes(int physicalOffset) =>
        VRAM.Data[physicalOffset];




    public static bool VramMappedForProbes(uint address)
    {
        try { _ = VRAM.LocateARM9(address); return true; } catch { return false; }
    }

    /// <summary>Lab-only (E1-v2): VRAMCNT bytes, so the exact bank state can be logged.</summary>
    public static string VramCntForProbes()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 9; i++) sb.Append((char)('A' + i)).Append(":0x").Append(VRAM.VRAMCNT[i].ToString("X2")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    public static void WriteEngineRegisterForProbes(Processor processor, uint offset, ushort value) =>
        (processor == Processor.ARM9 ? Engine2D.A : Engine2D.B).Write(offset, value, 0xFFFFu);

    /// <summary>Lab-only (E1): read an engine register.</summary>
    public static ushort RegisterForProbes(Processor processor, uint offset) =>
        (processor == Processor.ARM9 ? Engine2D.A : Engine2D.B).RegisterAt(offset);

    /// <summary>Lab-only (A1.307): read a register from a chosen 2D engine. Both engines run on ARM9,
    /// so the Processor argument cannot distinguish them.</summary>
    public static ushort EngineRegisterForProbes(bool engineB, uint offset) =>
        (engineB ? Engine2D.B : Engine2D.A).RegisterAt(offset);

    public static ushort BgcntForProbes(Processor processor, int bg) =>
        (processor == Processor.ARM9 ? Engine2D.A : Engine2D.B).RegisterAt(0x08u + (uint)(bg * 2));

    public static ushort DispcntForProbes(Processor processor) =>
        (processor == Processor.ARM9 ? Engine2D.A : Engine2D.B).RegisterAt(0x00);



    internal static ushort ReadDISPSTAT(Processor processor)
    {
        int flags = Settings[(int)processor];
        // Diagnostics (MM3_DISPSTATLOG): the draw entry gates on the VBlank bit of the I/O mirror at 0x02FFFFA8
        // (PC_REPORT §1099), so report when the bit is observable and which scanline produced it.
        if (Environment.GetEnvironmentVariable("MM3_DISPSTATLOG") == "1" && s_dispLog++ < 24)
        {
            Console.Error.WriteLine($"DISPSTAT {processor} line={_line} raw=0x{flags:X4} settings=0x{Settings[(int)processor]:X4}");
        }

        if (_line is >= VisibleLines and < TotalLines - 1)
        {
            flags |= VBlankFlag;
        }

        if (IsInHBlank[(int)processor])
        {
            flags |= HBlankFlag;
        }

        if (_line == VCountSetting(processor))
        {
            flags |= VCountFlag;
        }

        return (ushort)flags;
    }

    internal static void WriteDISPSTAT(Processor processor, ushort value) => Settings[(int)processor] = (ushort)(value & Writable);

    internal static long NextVBlankAfter(long time)
    {
        long frame = TotalLines * CyclesPerLine;
        long firstVBlank = _startedAt + (VisibleLines * CyclesPerLine);
        long frames = time < firstVBlank ? 0 : ((time - firstVBlank) / frame) + 1;
        return firstVBlank + (frames * frame);
    }

    internal static void Start(bool paced)
    {
        _pacer = paced ? new FramePacer() : null;
        _line = 0;
        Array.Clear(IsInHBlank);
        _startedAt = SystemClock.CyclesOf(Processor.ARM9);
        BeginLine();
        ScheduleLine(_startedAt);
    }

    internal static void Reset()
    {
        (_line, _startedAt) = (0, 0);
        Array.Clear(Settings);
        Array.Clear(IsInHBlank);
    }

    internal static void BeforeVideoMemoryWrite(int kilobyte) => Frame.CopyBeforeWrite(kilobyte);

    private static int VCountSetting(Processor processor)
    {
        ushort settings = Settings[(int)processor];
        return (settings >> 8) | ((settings & VCountSettingBit8) << 1);
    }

    private static void ScheduleLine(long start)
    {
        HBlankEvents[(int)Processor.ARM9].ScheduleAt(start + CyclesUntilHBlank[(int)Processor.ARM9]);
        HBlankEvents[(int)Processor.ARM7].ScheduleAt(start + CyclesUntilHBlank[(int)Processor.ARM7]);
        LineEvent.ScheduleAt(start + CyclesPerLine);
    }

    private static void BeginLine()
    {
        if (_line == 0)
        {
            Engine2D.A.ReloadReferencePoints();
            Engine2D.B.ReloadReferencePoints();
        }

        Engine2D.A.UpdateWindows(_line);
        Engine2D.B.UpdateWindows(_line);
    }

    private static void StartHBlank(Processor processor)
    {
        IsInHBlank[(int)processor] = true;
        if ((Settings[(int)processor] & HBlankIRQEnable) != 0)
        {
            Hardware.InterruptsOf(processor).Raise(Interrupt.HBlank);
        }

        if (processor == Processor.ARM9 && _line < VisibleLines)
        {
            Frame.CaptureLine(_line);
            Engine2D.A.AdvanceReferencePoints();
            Engine2D.B.AdvanceReferencePoints();
            ARM9.IO.DMA.OnHBlank();
        }
    }

    // A line event per scanline forces a host thread handshake between the two CPUs every ~2k cycles, which
    // dominates the runtime's cost. Doing several lines of work per event trades cross-CPU granularity for
    // throughput; every line's own work (HBlank, line capture, window updates) still happens.
    private static readonly int CoalesceLines = ParseCoalesceLines();

    private static int ParseCoalesceLines()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_COALESCE_LINES");
        return int.TryParse(text, out int value) && value > 0 ? Math.Min(value, TotalLines) : 1;
    }

    /// <summary>Lab-only (A1.248): counters for probes. Not used by the emulator itself.</summary>
    /// <summary>Lab-only (A1.248): how many times the due-event pump ran.</summary>
    public static long RunDueProbeCalls;

    public static int LineProbeCalls;
    public static int LineProbeVblank;
    public static long LineProbeLastVblankCyc;

    /// <summary>Lab-only (A1.255): line-event lag statistics.</summary>
    public static long LineLagSum;
    public static long LineLagMax;
    public static long LineLagCount;

    private static void StartLine(long dueAt)
    {
        long nowCyc = SystemClock.CyclesForProbes(Processor.ARM9);
        long lag = nowCyc - dueAt;
        LineLagSum += lag;
        LineLagCount++;
        if (lag > LineLagMax) LineLagMax = lag;
        long lineStart = dueAt;
        int budget = CoalesceLines;
        while (true)
        {
            _line = (_line + 1) % TotalLines;
            Array.Clear(IsInHBlank);
            Keypad.CheckInterrupts();
            for (var processor = Processor.ARM9; processor <= Processor.ARM7; processor++)
            {
                ushort settings = Settings[(int)processor];
                if (_line == VCountSetting(processor) && (settings & VCountIRQEnable) != 0)
                {
                    Hardware.InterruptsOf(processor).Raise(Interrupt.VCount);
                }

                if (_line == VisibleLines && (settings & VBlankIRQEnable) != 0)
                {
                    Hardware.InterruptsOf(processor).Raise(Interrupt.VBlank);
                }
            }

            BeginLine();
            LineProbeCalls++;
            if (_line == VisibleLines) { LineProbeVblank++; LineProbeLastVblankCyc = SystemClock.CyclesForProbes(Processor.ARM9); }
            if (_line == VisibleLines)
            {
                Frame.CaptureMemory();
                FrameFinished?.Invoke(Frame);
                _pacer?.WaitForNextFrame();
                ARM9.IO.DMA.OnVBlank();
                ARM7.IO.DMA.OnVBlank();
            }
            else if (_line == RenderingStartLine)
            {
                Frame.CaptureRendering();
            }

            if (--budget <= 0 || _line is VisibleLines or 0)
            {
                ScheduleLine(lineStart);
                return;
            }

            // Next line inside this same event: advance the clock and do the line's own work.
            lineStart += CyclesPerLine;
            StartHBlank(Processor.ARM9);
            StartHBlank(Processor.ARM7);
        }
    }
}
