using System.Numerics;
using NTRModern;

namespace LibRecomp;

internal static partial class BIOS
{
    /// <summary>Lab-only (A1.339): receives the R0 argument of every SVC #3 delay loop.</summary>
    public static Action<uint>? Swi3Sink;

    private const uint IRQMode = 0x12;
    private const uint ARM9Vectors = 0xFFFF0000;
    private const uint ARM7Vectors = 0x00000000;
    private const uint SWIVectorOffset = 0x08;
    private const uint IRQVectorOffset = 0x18;
    private const uint ARM9HandlerOffset = 0x3FFC;

    /// <summary>CPSR T-bit: 1 when executing Thumb instructions.</summary>
    private const uint ThumbBit = 1u << 5;
    private const uint ARM9CheckFlagsOffset = 0x3FF8;
    private const uint ARM7Handler = 0x0380FFFC;
    private const uint ARM7CheckFlags = 0x0380FFF8;
    private const uint ARM7BIOSEnd = 0x00004000;
    private const uint IME = 0x04000208;
    private const uint POSTFLG = 0x04000300;
    private static int s_swi6;
    private const uint HALTCNT = 0x04000301;
    private const byte Halt = 0x80;
    private const long ARM7CyclesPerWaitLoop = 8;
    private const long ARM9CyclesPerWaitLoop = 16;

    private static readonly int[] ARM9Functions = [0x00, 0x03, 0x04, 0x05, 0x06, 0x09, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x18, 0x1F];
    private static readonly int[] ARM7Functions = [0x00, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x1A, 0x1B, 0x1C, 0x1D, 0x1F];

    public static void Call(CPU cpu, RecompContext ctx, int function)
    {
        if (!(cpu.Processor == Processor.ARM9 ? ARM9Functions : ARM7Functions).Contains(function))
        {
            throw new InvalidOperationException($"SWI 0x{function:X2} is not a BIOS function!");
        }

        switch (function)
        {
            case 0x03:
                // Lab-only (A1.339): report the delay-loop request so its cost can be measured.
                Swi3Sink?.Invoke(ctx.R0);
                WaitByLoop(cpu, ctx);
                break;
            case 0x04:
                IntrWait(cpu, ctx, discardOldFlags: ctx.R0 != 0, ctx.R1);
                break;
            case 0x05:
                (ctx.R0, ctx.R1) = (1, 1);
                IntrWait(cpu, ctx, discardOldFlags: true, (uint)Interrupt.VBlank);
                break;
            case 0x06:
                // Experiment (MM3_SWI6HALT=1): WaitByLoop is a hardware HALT, not an interrupt dispatch. On hardware
                // the CPU stops until an enabled interrupt is *requested* (IE & IF), then resumes - the request is
                // still in IF and the CPSR I bit decides whether it is delivered. The old path wrote HALTCNT and
                // returned after a single event check, which turned the wait into a fall-through; the ARM7 loop
                // (FUN_037FE6B0, I=1) then spun forever and never drained the IPC FIFO (A1.57/A1.62/A1.67).
                if (Environment.GetEnvironmentVariable("MM3_SWI6HALT") == "1")
                {
                    if (Environment.GetEnvironmentVariable("MM3_SWI6LOG") == "1" && s_swi6 < 20)
                    {
                        s_swi6++;
                        Console.Error.WriteLine(
                            $"SWI6 {cpu.Processor} n={s_swi6} cpsr=0x{ctx.CPSR:X8} "
                            + $"ie=0x{NTRModern.Hardware.InterruptsOf(cpu.Processor).IE:X8} "
                            + $"if=0x{NTRModern.Hardware.InterruptsOf(cpu.Processor).IF:X8}");
                    }

                    NTRModern.SystemClock.Halt(
                        cpu.Processor,
                        () => NTRModern.Hardware.InterruptsOf(cpu.Processor).IsRequested);
                    break;
                }

                // Experiment (MM3_HALTBLOCK=1): SWI 06 is "halt until an interrupt", so a single event check is not
                // enough - returning immediately turns the guest's idle wait into a fall-through (PC_REPORT §732).
                if (Environment.GetEnvironmentVariable("MM3_HALTBLOCK") == "1")
                {
                    int guard = 0;
                    while (!NTRModern.Hardware.InterruptsOf(cpu.Processor).IsPending && guard++ < 200_000)
                    {
                        HaltCPU(cpu);
                        cpu.HandleEvents(ctx, address: null);
                    }
                }
                else
                {
                    HaltCPU(cpu);
                    cpu.HandleEvents(ctx, address: null);
                }

                break;
            case 0x09:
                Div(cpu, ctx, (int)ctx.R0, (int)ctx.R1);
                break;
            case 0x0B:
                CpuSet(cpu, ctx, ctx.R0, ctx.R1, ctx.R2);
                break;
            case 0x0C:
                CpuFastSet(cpu, ctx, ctx.R0, ctx.R1, ctx.R2);
                break;
            case 0x0D:
                ctx.R0 = Sqrt(ctx.R0);
                break;
            case 0x0E:
                GetCRC16(cpu, ctx, (ushort)ctx.R0, ctx.R1, ctx.R2);
                break;
            case 0x0F:
                ctx.R0 = 0;
                break;
            case 0x10:
                BitUnPack(cpu, ctx, ctx.R0, ctx.R1, ctx.R2);
                break;
            case 0x11:
                LZ77UnComp(new Source(cpu, ctx, ctx.R0), new Output(cpu, ctx, ctx.R1, halfwords: false));
                break;
            case 0x12:
                LZ77UnComp(new Source(cpu, ctx, ctx.R0, ctx.R3, ctx.R2), new Output(cpu, ctx, ctx.R1, halfwords: true));
                break;
            case 0x13:
                HuffUnComp(cpu, ctx, new Source(cpu, ctx, ctx.R0, ctx.R3, ctx.R2), ctx.R1);
                break;
            case 0x14:
                RLUnComp(new Source(cpu, ctx, ctx.R0), new Output(cpu, ctx, ctx.R1, halfwords: false));
                break;
            case 0x15:
                RLUnComp(new Source(cpu, ctx, ctx.R0, ctx.R3, ctx.R2), new Output(cpu, ctx, ctx.R1, halfwords: true));
                break;
            case 0x1A:
                ctx.R0 = TableEntry(SineTable, ctx.R0, "GetSineTable");
                break;
            case 0x1B:
                ctx.R0 = TableEntry(PitchTable, ctx.R0, "GetPitchTable");
                break;
            case 0x1C:
                ctx.R0 = TableEntry(VolumeTable, ctx.R0, "GetVolumeTable");
                break;
            case 0x1F when cpu.Processor == Processor.ARM9:
                cpu.Write32(POSTFLG, ctx.R0);
                break;
            case 0x1F:
                cpu.Write8(HALTCNT, (byte)ctx.R2);
                cpu.HandleEvents(ctx, address: null);
                break;
            default:
                throw new NotSupportedException($"SWI 0x{function:X2} isn't supported on the {cpu.Processor}.");
        }
    }

    private static int s_irqEnter;

    /// <summary>Diagnostics: cumulative ARM9/ARM7 IRQ entries for the whole run.</summary>
    public static int Entered9 => s_irqEnter9;

    public static int Entered7 => s_irqEnter7;
    private static int s_e18;
    private static int s_e18Total;

    /// <summary>Diagnostics: ARM7 IRQ entries taken while IF.bit18 was set.</summary>
    public static int EnteredWith18 => s_e18Total;
    private static int s_irqSp;
    private static int s_irqStack;
    private static readonly bool s_irqTime = Environment.GetEnvironmentVariable("MM3_IRQTIME") == "1";
    private static long s_irqTicks;
    private static long s_irqCount;
    private static int s_irqEnter9;
    private static long s_arm9Irq;
    private static long s_arm9IrqBit18;
    private static long s_arm9Bit18First = -1;
    private static long s_arm9Bit18Last = -1;
    private static int s_irqEnter7;
    private static int s_irqRetLog7;
    private static int s_irqResched;
    private static int s_irqReschedLog;

    /// <summary>The guest's own scheduler entry for each CPU: calling it from the IRQ exit makes a spinner yield the
    /// way the SDK does (PC_REPORT §928.4).</summary>
    private static uint RescheduleAddress(Processor processor)
        => processor == Processor.ARM7 ? 0x037FC430u : 0x02003118u;

    public static void EnterIRQ(CPU cpu, RecompContext ctx, uint? returnAddress)
    {
        long started = s_irqTime ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
        if (s_irqEnter < 1 && cpu.Processor == Processor.ARM7 && Environment.GetEnvironmentVariable("MM3_IRQTABLE") == "1")
        {
            var words = new System.Text.StringBuilder();
            for (uint k = 0; k < 8; k++) words.Append($"{cpu.Read32(0x0380520Cu + k * 4):X8} ");
            Console.Error.WriteLine($"IRQTABLE {words}");
        }
        // Unconditional per-CPU counters: the gated block below only controls printing. Counting inside the gate made
        // "enter9=0" look like "never entered an IRQ" (PC_REPORT §657).
        int perCpu = cpu.Processor == Processor.ARM9 ? ++s_irqEnter9 : ++s_irqEnter7;
        if (s_irqEnter < 900 && Environment.GetEnvironmentVariable("MM3_ENTERIRQ") == "1")
        {
            s_irqEnter++;
            if (perCpu <= 400)
            {
                Console.Error.WriteLine($"ENTERIRQ {cpu.Processor}#{perCpu} pc={returnAddress:X8} if_reg=0x{NTRModern.Hardware.InterruptsOf(cpu.Processor).IF:X} ie=0x{NTRModern.Hardware.InterruptsOf(cpu.Processor).IE:X}");
            }
        }
        if (cpu.Processor == Processor.ARM7 && Environment.GetEnvironmentVariable("MM3_ENTERIRQ18") == "1")
        {
            s_e18Total++;
            var irq = NTRModern.Hardware.InterruptsOf(cpu.Processor);
            if ((irq.IF & 0x40000u) != 0 && s_e18 < 20)
            {
                s_e18++;
                Console.Error.WriteLine($"ENTERIRQ18 #{s_e18} total={s_e18Total} pc={returnAddress:X8} if=0x{irq.IF:X8} ie=0x{irq.IE:X8} ime={irq.IME}");
            }
            if ((s_e18Total % 5000) == 0)
            {
                Console.Error.WriteLine($"ENTERIRQ7TOTAL {s_e18Total} if=0x{irq.IF:X8}");
            }
        }

        uint interruptedSP = ctx.R13;
        ctx.EnterException(IRQMode);
        if (s_irqSp < 12 && Environment.GetEnvironmentVariable("MM3_IRQSP") == "1" && cpu.Processor == Processor.ARM7)
        {
            s_irqSp++;
            Console.Error.WriteLine($"IRQSP ARM7 sp_irq=0x{ctx.R13:X8} (user_sp=0x{interruptedSP:X8}) cpsr=0x{ctx.CPSR:X8}");
        }
        // Experiment (MM3_IRQRET=lastblock): when the interrupt check has no address, R14 kept a stale value (which was
        // the IRQ vector 0x18 from an earlier entry), so the value pushed on the IRQ stack was 0x18 and the handler's
        // "popeq {pc}" jumped back into the vector (PC_REPORT §699).
        if (returnAddress is null && Environment.GetEnvironmentVariable("MM3_IRQRET") == "1")
        {
            var recent = NTRModern.RecentAddresses.Recent(cpu.Processor, 1);
            if (recent.Length > 0 && recent[0] >= 0x02000000u && recent[0] < 0x04000000u)
            {
                returnAddress = recent[0];
            }
        }

        if (returnAddress is { } address)
        {
            // The interrupted instruction is resumed, so the saved return address must skip the instruction that was
            // about to execute: 4 bytes in ARM state, 2 in Thumb (PC_REPORT §338). Using +4 unconditionally made an IRQ
            // taken inside the Thumb timer stub return to 0x02002B04 — four bytes in, i.e. mid-instruction.
            ctx.R14 = address + ((ctx.CPSR & ThumbBit) != 0 ? 2u : 4u);
        }

        uint interruptedLR = ctx.R14;
        if (Environment.GetEnvironmentVariable("MM3_IRQRETLOG") == "1" && s_irqRetLog7 < 40 && cpu.Processor != Processor.ARM9)
        {
            s_irqRetLog7++;
            Console.Error.WriteLine(
                $"IRQRETLOG n={s_irqRetLog7} ra={(returnAddress is { } ra ? $"0x{ra:X8}" : "null")} "
                + $"ctxR14_before=0x{interruptedLR:X8} thumb={(ctx.CPSR & ThumbBit) != 0} sp=0x{ctx.R13:X8} "
                + $"cpsr=0x{ctx.CPSR:X8} recent=[{string.Join(" ", System.Array.ConvertAll(NTRModern.RecentAddresses.Recent(cpu.Processor, 4), a => $"0x{a:X8}"))}]");
        }
        uint sp = ctx.R13 - 24;
        cpu.Write32(sp, ctx.R0);
        cpu.Write32(sp + 4, ctx.R1);
        cpu.Write32(sp + 8, ctx.R2);
        cpu.Write32(sp + 12, ctx.R3);
        cpu.Write32(sp + 16, ctx.R12);
        cpu.Write32(sp + 20, ctx.R14);
        if (Environment.GetEnvironmentVariable("MM3_IRQSTACK") == "1" && s_irqStack < 40)
        {
            s_irqStack++;
            Console.Error.WriteLine(
                $"IRQSTACK {cpu.Processor} n={s_irqStack} pushed=0x{ctx.R14:X8} ra={(returnAddress is { } ra ? $"0x{ra:X8}" : "null")} "
                + $"sp=0x{sp:X8} cpsr=0x{ctx.CPSR:X8}");
        }
        // Experiment (MM3_IRQFRAME=n): the guest's IRQ frame expects the interrupted context to start n bytes lower;
        // the pop at 0x037FBA54 read the vector slot because our frame was 4 bytes short (PC_REPORT §704).
        int gap = 0;
        if (int.TryParse(Environment.GetEnvironmentVariable("MM3_IRQFRAME"), out int gapCfg)) gap = gapCfg;
        ctx.R13 = sp - (uint)gap;

        bool isARM9 = cpu.Processor == Processor.ARM9;
        uint vector = (isARM9 ? ARM9Vectors : ARM7Vectors) + IRQVectorOffset;
        ctx.R14 = vector;
        uint handlerAddr = isARM9 ? NTRModern.ARM9.CP15.DTCMBase + ARM9HandlerOffset : ARM7Handler;
        uint handler = cpu.Read32(handlerAddr);
        if (isARM9)
        {
            s_arm9Irq++;
            var q = NTRModern.Hardware.InterruptsOf(Processor.ARM9);
            s_arm9IrqBit18 += ((q.IF & q.IE & 0x40000u) != 0) ? 1 : 0;
            bool b18 = (q.IF & q.IE & 0x40000u) != 0;
            if (b18)
            {
                if (s_arm9Bit18First < 0) s_arm9Bit18First = (long)NTRModern.SystemClock.CyclesOf(Processor.ARM9);
                s_arm9Bit18Last = (long)NTRModern.SystemClock.CyclesOf(Processor.ARM9);
            }

            if (Environment.GetEnvironmentVariable("MM3_IRQENTRY9") == "1" && (s_arm9Irq <= 12 || (s_arm9Irq % 100) == 0))
            {
                Console.Error.WriteLine(
                    $"IRQENTRY9 n={s_arm9Irq} bit18={b18} tot18={s_arm9IrqBit18} "
                    + $"first18={s_arm9Bit18First} last18={s_arm9Bit18Last} cyc={NTRModern.SystemClock.CyclesOf(Processor.ARM9)} "
                    + $"if=0x{q.IF:X8} ie=0x{q.IE:X8} lowbit={System.Numerics.BitOperations.TrailingZeroCount(q.IF & q.IE)} "
                    + $"lr=0x{interruptedLR:X8}");
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_IRQHANDLER") == "1"
            && Environment.GetEnvironmentVariable("MM3_NOPCSET") == "1")
        {
            var hq = NTRModern.Hardware.InterruptsOf(Processor.ARM9);
            Console.Error.WriteLine(
                $"IRQHANDLER cpu={cpu.Processor} addr=0x{handlerAddr:X8} handler=0x{handler:X8} "
                + $"if=0x{hq.IF:X8} ie=0x{hq.IE:X8} isCode={cpu.Functions.IsCodeAddress(handler)}");
        }

        cpu.Functions.Lookup(handler)(ctx);
        cpu.Functions.TryResumeAt(vector);
        // Diagnostic (2026-11-22): an IRQ handler may trigger a guest context switch, leaving an unwind whose target
        // is 0 (the WFI/interrupt-return path had no saved PC). Throwing here kills the whole run with "jumped to
        // 0x00000000". Clear that degenerate unwind so the IRQ return proceeds with the (already reloaded) registers.
        if (Environment.GetEnvironmentVariable("MM3_IRQUNWIND") == "1"
            && cpu.Functions.IsUnwinding
            && cpu.Functions.UnwindTargets is { Length: > 0 } uw
            && uw[^1] == 0)
        {
            cpu.Functions.ClearUnwind();
        }

        cpu.Functions.ThrowIfUnwinding();

        sp = ctx.R13;
        ctx.R0 = cpu.Read32(sp);
        ctx.R1 = cpu.Read32(sp + 4);
        ctx.R2 = cpu.Read32(sp + 8);
        ctx.R3 = cpu.Read32(sp + 12);
        ctx.R12 = cpu.Read32(sp + 16);
        ctx.R14 = cpu.Read32(sp + 20);
        ctx.R13 = sp + 24;

        uint returnLR = ctx.R14;

        // Experiment (MM3_IRQRESCHED=1): on hardware OS_IrqHandler_ThreadSwitch wakes the threads that were waiting
        // for an interrupt and marks a reschedule, which then runs on the way out of the handler. Without that the
        // guest only switches when it chooses to, and a spinner never yields (PC_REPORT §898/§928.4). Ported from
        // DS-Kart-Recompiled's despierta_hilos + flag_resched (§928.1).
        if (Environment.GetEnvironmentVariable("MM3_IRQRESCHED") == "1" && s_irqResched++ < 200)
        {
            try
            {
                cpu.Functions.Lookup(RescheduleAddress(cpu.Processor))(ctx);
            }
            catch (Exception reschedError)
            {
                if (s_irqReschedLog++ < 12)
                {
                    Console.Error.WriteLine($"IRQRESCHED-FAIL {cpu.Processor} {reschedError.GetType().Name}: {reschedError.Message}");
                }
            }
        }

        ctx.ReturnFromException();
        cpu.Threads.ContinueAt(ctx, returnLR - 4, ((interruptedLR - 4) & ~1u, interruptedSP));
            }
        finally
        {
            if (s_irqTime)
            {
                s_irqTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
                if (++s_irqCount % 10 == 0)
                {
                    double ms = (double)s_irqTicks / System.Diagnostics.Stopwatch.Frequency * 1000;
                    Console.Error.WriteLine($"IRQTIME {cpu.Processor} count={s_irqCount} totalMs={ms:F0} avgUs={ms * 1000 / s_irqCount:F0}");
                    s_irqTicks = 0;
                }
            }
        }
    }


    private static uint SWIVector(CPU cpu) => (cpu.Processor == Processor.ARM9 ? ARM9Vectors : ARM7Vectors) + SWIVectorOffset;

    private static void WaitByLoop(CPU cpu, RecompContext ctx)
    {
        int count = (int)ctx.R0;
        long remaining = Math.Max(count, 1) * (cpu.Processor == Processor.ARM9 ? ARM9CyclesPerWaitLoop : ARM7CyclesPerWaitLoop);
        ref long now = ref SystemClock.CyclesOf(cpu.Processor);
        while (remaining > 0)
        {
            long step = Math.Clamp(SystemClock.NextEventOf(cpu.Processor) - now, 1, remaining);
            now += step;
            remaining -= step;
            CheckEvents(cpu, ctx);
        }

        ctx.R0 = count > 0 ? 0 : (uint)(count - 1);
    }

    private static void IntrWait(CPU cpu, RecompContext ctx, bool discardOldFlags, uint flags)
    {
        cpu.Write32(IME, 1);

        uint checkFlags = cpu.Processor == Processor.ARM9 ? NTRModern.ARM9.CP15.DTCMBase + ARM9CheckFlagsOffset : ARM7CheckFlags;
        if (discardOldFlags)
        {
            cpu.Write32(checkFlags, cpu.Read32(checkFlags) & ~flags);
        }

        bool waitsForAnyInterrupt = cpu.Processor == Processor.ARM9 && !discardOldFlags;
        while (waitsForAnyInterrupt || (cpu.Read32(checkFlags) & flags) == 0)
        {
            waitsForAnyInterrupt = false;
            HaltCPU(cpu);
            cpu.HandleEvents(ctx, address: null);
        }

        cpu.Write32(checkFlags, cpu.Read32(checkFlags) & ~flags);
    }

    private static void HaltCPU(CPU cpu)
    {
        if (cpu.Processor == Processor.ARM9)
        {
            NTRModern.ARM9.CP15.Write(0, 7, 0, 4, 0);
        }
        else
        {
            cpu.Write8(HALTCNT, Halt);
        }
    }

    private static void Div(CPU cpu, RecompContext ctx, int number, int denominator)
    {
        if (denominator == 0)
        {
            throw new InvalidOperationException($"The {cpu.Processor} divided by zero with SWI 0x09.");
        }

        long quotient = (long)number / denominator;
        ctx.R0 = (uint)quotient;
        ctx.R1 = (uint)(number - (quotient * denominator));
        ctx.R3 = (uint)Math.Abs(quotient);
    }

    private static uint TableEntry<T>(T[] table, uint index, string function)
        where T : IBinaryInteger<T>
    {
        return index < table.Length
            ? uint.CreateTruncating(table[index])
            : throw new NotSupportedException($"The ARM7 called {function} with index 0x{index:X}, which is past the end of the table.");
    }

    private static uint Sqrt(uint value)
    {
        uint root = (uint)Math.Sqrt(value);
        while ((ulong)root * root > value)
        {
            root--;
        }

        while ((ulong)(root + 1) * (root + 1) <= value)
        {
            root++;
        }

        return root;
    }

    private static void CpuSet(CPU cpu, RecompContext ctx, uint source, uint destination, uint control)
    {
        uint count = control & 0x1FFFFF;
        bool fill = (control & (1 << 24)) != 0;
        uint unit = (control & (1 << 26)) != 0 ? 4u : 2u;
        if (ReadsARM7BIOS(cpu, source, count * unit))
        {
            return;
        }

        uint filler = !fill ? 0 : unit == 4 ? cpu.Read32(source) : cpu.Read16(source);
        for (uint i = 0; i < count; i++)
        {
            if (unit == 4)
            {
                cpu.Write32(destination + (i * 4), fill ? filler : cpu.Read32(source + (i * 4)));
            }
            else
            {
                cpu.Write16(destination + (i * 2), (ushort)(fill ? filler : cpu.Read16(source + (i * 2))));
            }

            CheckEvents(cpu, ctx);
        }
    }

    private static void CpuFastSet(CPU cpu, RecompContext ctx, uint source, uint destination, uint control)
    {
        uint count = control & 0x1FFFFF;
        bool fill = (control & (1 << 24)) != 0;
        if (ReadsARM7BIOS(cpu, source, count * 4))
        {
            return;
        }

        uint filler = fill ? cpu.Read32(source) : 0;
        for (uint i = 0; i < count; i++)
        {
            cpu.Write32(destination + (i * 4), fill ? filler : cpu.Read32(source + (i * 4)));
            CheckEvents(cpu, ctx);
        }
    }

    private static bool ReadsARM7BIOS(CPU cpu, uint source, uint length)
    {
        return cpu.Processor == Processor.ARM7 && (source < ARM7BIOSEnd || source + length < ARM7BIOSEnd);
    }

    private static void GetCRC16(CPU cpu, RecompContext ctx, ushort crc, uint start, uint length)
    {
        for (uint offset = 0; offset < length; offset += 2)
        {
            ushort halfword = cpu.Read16(start + offset);
            crc = CRC16.Add(CRC16.Add(crc, (byte)halfword), (byte)(halfword >> 8));
            ctx.R3 = halfword;
            CheckEvents(cpu, ctx);
        }

        ctx.R0 = crc;
    }

    private static void CheckEvents(CPU cpu, RecompContext ctx)
    {
        if (SystemClock.CyclesOf(cpu.Processor) >= SystemClock.NextEventOf(cpu.Processor))
        {
            cpu.HandleEvents(ctx, address: null);
        }
    }
}
