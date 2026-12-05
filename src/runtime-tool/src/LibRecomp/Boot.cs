using System.Buffers.Binary;
using NTRModern;

namespace LibRecomp;

/// <summary>
/// <c>Boot</c> starts a game straight from its ROM, the same way the DS does once you pick the cartridge in its menu.
/// Usually you'd go through <see cref="Game.Start"/> instead, but this is handy for tests and tools. Don't forget to
/// register the generated function tables of both CPUs first.
/// </summary>
/// <example>
/// <code>
/// LibRecomp.ARM9.Recomp.RegisterSections(RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
/// LibRecomp.ARM7.Recomp.RegisterSections(RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);
///
/// // This only returns once both CPUs stop, or throws if the game runs into something unsupported
/// Boot.Run(rom, Model.DSLite, SaveType.EEPROM64K, settings);
/// </code>
/// </example>
public static class Boot
{
    private const int HeaderSize = 0x170;
    private const uint HeaderAddress = 0x027FFE00;
    private const uint ARM9Header = 0x20;
    private const uint ARM7Header = 0x30;
    private const int SecureAreaCRC = 0x6C;
    private const int HeaderCRC = 0x15E;
    private const int Logo = 0xC0;
    private const uint UserSettingsAddress = 0x027FFC80;
    private const uint IRQMode = 0x12;
    private const uint SupervisorMode = 0x13;
    private const uint SOUNDBIAS = 0x04000504;
    private const ushort FirmwareSoundBias = 0x200;

    /// <summary>
    /// Loads the game from <paramref name="rom"/> and runs it on a <paramref name="model"/>, with
    /// <paramref name="settings"/> as the player's DS settings.
    /// </summary>
    /// <param name="rom">The game.</param>
    /// <param name="model">Which DS to run the game on.</param>
    /// <param name="saveType">The save chip in the game's cartridge.</param>
    /// <param name="settings">The settings the player entered in the DS's own menu.</param>
    /// <param name="firmware">
    /// The firmware to start from. This can be a dump from a DS of the same model, or the firmware that a game changed
    /// on an earlier run. Leave it out to start a DS Lite or DSi with new firmware. Please note that an original DS
    /// always needs one.
    /// </param>
    /// <param name="save">What the save chip held at the end of an earlier run. Leave it out to start with an empty save.</param>
    /// <param name="paced">Set this to <c>true</c> to run at the DS's own speed, instead of as fast as your computer can.</param>
    public static void Run(byte[] rom, Model model, SaveType saveType, UserSettings settings, byte[]? firmware = null, byte[]? save = null, bool paced = false)
    {
        NTRModern.SystemClock.WakePartner = processor =>
            (processor == NTRModern.Processor.ARM9 ? CPU.ARM9 : CPU.ARM7).Threads.TryWakeParkedAndExit(processor);

        // Refactor (MM3_WFIIRQ): ARM's WFI wakes on a pending interrupt and runs the IRQ vector even while the idle
        // loop has CPSR.I=1. The emulated CP15 WFI calls this shim after Halt returns; deliver the pending interrupt
        // on the guest's own context so its handler runs and clears IF, breaking the OS_IdleLoop busy-wait.
        if (Environment.GetEnvironmentVariable("MM3_WFIIRQ") == "1")
        {
            int wfiIrqLog = 0;
            NTRModern.ARM9.CP15.WakeIrqShim = () =>
            {
                if (_arm9Context is not { } ctx)
                {
                    return;
                }

                var irq = NTRModern.Hardware.InterruptsOf(NTRModern.Processor.ARM9);
                if ((irq.IME & 1) == 0 || (irq.IE & irq.IF) == 0)
                {
                    return;
                }

                if (wfiIrqLog++ < 12)
                {
                    Console.Error.WriteLine($"WFIIRQ n={wfiIrqLog} if=0x{irq.IF:X8} ie=0x{irq.IE:X8} pc=0x{ctx.R14:X8}");
                }

                // Clear the I bit so EnterIRQ can run the handler. If the handler switches guest threads it throws
                // ThreadYield - let it propagate to StartLoop's catch, which performs the single-loop thread switch.
                uint savedCpsr = ctx.CPSR;
                ctx.WriteCPSR(savedCpsr & ~0x80u, 0xFF);
                BIOS.EnterIRQ(CPU.ARM9, ctx, null);
                ctx.WriteCPSR(ctx.CPSR | (savedCpsr & 0x80u), 0xFF);
            };
        }

        NTRModern.SystemClock.Sink = message =>
        {
            try { lock (TraceLock) { System.IO.File.AppendAllText(@"C:\Games\MM3\work\boottrace.log", "SYS " + message + Environment.NewLine); } } catch { }
        };

        NTRModern.SystemClock.KeepAlive = processor =>
        {
            var kaCtx = processor == NTRModern.Processor.ARM7 ? _arm7Context : _arm9Context;
            var kaCpu = processor == NTRModern.Processor.ARM7 ? CPU.ARM7 : CPU.ARM9;
            uint kaPc = processor == NTRModern.Processor.ARM7 ? 0x037FC968u : 0u;
            if (kaCtx is not null && kaPc != 0 && kaCpu.Functions.IsCodeAddress(kaPc))
            {
                kaCpu.Functions.RunFrom(kaCtx, kaPc);
            }
        };

        NTRModern.SystemClock.IdleRun = processor =>
        {
            var idleCtx = processor == NTRModern.Processor.ARM7 ? _arm7Context : _arm9Context;
            if (idleCtx is null)
            {
                return;
            }

            var idleCpu = processor == NTRModern.Processor.ARM7 ? CPU.ARM7 : CPU.ARM9;
            uint idlePc = processor == NTRModern.Processor.ARM7 ? 0x037FC968u : 0u;
            if (idlePc != 0 && idleCpu.Functions.IsCodeAddress(idlePc))
            {
                idleCpu.Functions.RunFrom(idleCtx, idlePc);
            }
        };

        // Experiment (MM3_IDLESCHED): run the guest scheduler on the waiting thread, so the CPU always executes it.
        NTRModern.SystemClock.UnwindProbe = processor =>
        {
            var state = (processor == NTRModern.Processor.ARM7 ? CPU.ARM7 : CPU.ARM9).Functions.SaveUnwindState();
            return state.Targets.Length == 0 ? null : string.Join(",", System.Array.ConvertAll(state.Targets, t => $"0x{t:X8}"));
        };

        NTRModern.SystemClock.IdleScheduler = () =>
        {
            var schedCtx = _arm7Context;
            if (schedCtx is null)
            {
                return;
            }

            uint q0 = schedCtx.R0, q1 = schedCtx.R1, q2 = schedCtx.R2, q3 = schedCtx.R3;
            uint q4 = schedCtx.R4, q5 = schedCtx.R5, q6 = schedCtx.R6, q7 = schedCtx.R7;
            uint q8 = schedCtx.R8, q9 = schedCtx.R9, q10 = schedCtx.R10, q11 = schedCtx.R11;
            uint q12 = schedCtx.R12, q13 = schedCtx.R13, q14 = schedCtx.R14;
            uint savedCpsr2 = schedCtx.CPSR;
            try
            {
                CPU.ARM7.Functions.Lookup(0x037FC430u)(schedCtx);
            }
            finally
            {
                (schedCtx.R0, schedCtx.R1, schedCtx.R2, schedCtx.R3) = (q0, q1, q2, q3);
                (schedCtx.R4, schedCtx.R5, schedCtx.R6, schedCtx.R7) = (q4, q5, q6, q7);
                (schedCtx.R8, schedCtx.R9, schedCtx.R10, schedCtx.R11) = (q8, q9, q10, q11);
                (schedCtx.R12, schedCtx.R13, schedCtx.R14) = (q12, q13, q14);
                schedCtx.WriteCPSR(savedCpsr2, 0xF);
            }
        };

        // Experiment (MM3_TICKPUMP): run the SDK tick updater on the waiting thread, preserving the parked context.
        int s_tickPumps = 0;
        NTRModern.SystemClock.TimerTickPump = () =>
        {
            var pumpCtx = _arm7Context;
            if (pumpCtx is null)
            {
                return;
            }

            uint s0 = pumpCtx.R0, s1 = pumpCtx.R1, s2 = pumpCtx.R2, s3 = pumpCtx.R3;
            uint s4 = pumpCtx.R4, s5 = pumpCtx.R5, s6 = pumpCtx.R6, s7 = pumpCtx.R7;
            uint s8 = pumpCtx.R8, s9 = pumpCtx.R9, s10 = pumpCtx.R10, s11 = pumpCtx.R11;
            uint s12 = pumpCtx.R12, s13 = pumpCtx.R13, s14 = pumpCtx.R14;
            uint savedCpsr = pumpCtx.CPSR;
            try
            {
                CPU.ARM7.Functions.Lookup(0x037FDA78u)(pumpCtx);
                if (Environment.GetEnvironmentVariable("MM3_TICKPUMPLOG") == "1" && s_tickPumps < 8)
                {
                    s_tickPumps++;
                    Console.Error.WriteLine(
                        $"TICKPUMP n={s_tickPumps} hi=0x{CPU.ARM7.Peek32(0x0380562Cu):X8} r0=0x{pumpCtx.R0:X8}");
                }
            }
            finally
            {
                (pumpCtx.R0, pumpCtx.R1, pumpCtx.R2, pumpCtx.R3) = (s0, s1, s2, s3);
                (pumpCtx.R4, pumpCtx.R5, pumpCtx.R6, pumpCtx.R7) = (s4, s5, s6, s7);
                (pumpCtx.R8, pumpCtx.R9, pumpCtx.R10, pumpCtx.R11) = (s8, s9, s10, s11);
                (pumpCtx.R12, pumpCtx.R13, pumpCtx.R14) = (s12, s13, s14);
                pumpCtx.WriteCPSR(savedCpsr, 0xF);
            }
        };

        // Experiment (MM3_TIMERPUMP): the timer chain is advanced from the hardware timer IRQ handler, but a parked
        // CPU never runs that handler, so no deadline in the chain is ever served and the boot thread that waits for a
        // posted message starves (PC_REPORT §882). Run the handler body on the waiting thread instead.
        NTRModern.SystemClock.TimerChainPump = () =>
        {
            var chainCtx = _arm7Context;
            if (chainCtx is null)
            {
                return;
            }

            uint c0 = chainCtx.R0, c1 = chainCtx.R1, c2 = chainCtx.R2, c3 = chainCtx.R3;
            uint c4 = chainCtx.R4, c5 = chainCtx.R5, c6 = chainCtx.R6, c7 = chainCtx.R7;
            uint c8 = chainCtx.R8, c9 = chainCtx.R9, c10 = chainCtx.R10, c11 = chainCtx.R11;
            uint c12 = chainCtx.R12, c13 = chainCtx.R13, c14 = chainCtx.R14;
            uint chainCpsr = chainCtx.CPSR;
            try
            {
                CPU.ARM7.Functions.Lookup(0x037FDF14u)(chainCtx);
            }
            finally
            {
                (chainCtx.R0, chainCtx.R1, chainCtx.R2, chainCtx.R3) = (c0, c1, c2, c3);
                (chainCtx.R4, chainCtx.R5, chainCtx.R6, chainCtx.R7) = (c4, c5, c6, c7);
                (chainCtx.R8, chainCtx.R9, chainCtx.R10, chainCtx.R11) = (c8, c9, c10, c11);
                (chainCtx.R12, chainCtx.R13, chainCtx.R14) = (c12, c13, c14);
                chainCtx.WriteCPSR(chainCpsr, 0xF);
            }
        };

        // Experiment (MM3_PARKIRQ): deliver a pending interrupt to a CPU whose only activation is parked, using that
        // activation's own registers (PC_REPORT §882/§883: without it the timer tick and every message post stop).
        NTRModern.SystemClock.DeliverParkedIrq = (processor, thread) =>
            (processor == NTRModern.Processor.ARM9 ? CPU.ARM9 : CPU.ARM7).Threads.TryDeliverParkedIrq(processor, thread);

        NTRModern.SystemClock.DeliverInterrupt = processor =>
        {
            var deliverCtx = processor == NTRModern.Processor.ARM7 ? _arm7Context : _arm9Context;
            var deliverCpu = processor == NTRModern.Processor.ARM7 ? CPU.ARM7 : CPU.ARM9;
            if (deliverCtx is not null)
            {
                BIOS.EnterIRQ(deliverCpu, deliverCtx, null);
            }
        };

        NTRModern.SystemClock.ReviveParked = processor =>
            (processor == NTRModern.Processor.ARM9 ? CPU.ARM9 : CPU.ARM7).Threads.TryReviveParked(processor);
        if (rom.Length < HeaderSize)
        {
            throw new ArgumentException("The ROM is too small to have a cartridge header.", nameof(rom));
        }

        Hardware.Reset(model);
        SaveMemory.Initialize(saveType);
        if (save is not null)
        {
            SaveMemory.Load(save);
        }

        GameCard.Insert(rom);
        CPU.ARM9.Threads.Reset();
        CPU.ARM7.Threads.Reset();
        Firmware.Build(settings, firmware);
        var arm9 = Load(rom, ARM9Header, CPU.ARM9);
        var arm7 = Load(rom, ARM7Header, CPU.ARM7);

        for (int offset = 0; offset < HeaderSize; offset++)
        {
            CPU.ARM9.Write8(HeaderAddress + (uint)offset, rom[offset]);
        }

        rom.AsSpan(Logo, NTRModern.ARM9.Memory.BIOSLogo.Length).CopyTo(NTRModern.ARM9.Memory.BIOSLogo);

        ushort headerCRC = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(HeaderCRC));
        ushort secureAreaCRC = BinaryPrimitives.ReadUInt16LittleEndian(rom.AsSpan(SecureAreaCRC));
        foreach (uint area in (uint[])[0x027FF800, 0x027FFC00])
        {
            CPU.ARM9.Write32(area, GameCard.ChipID);
            CPU.ARM9.Write32(area + 0x04, GameCard.ChipID);
            CPU.ARM9.Write16(area + 0x08, headerCRC);
            CPU.ARM9.Write16(area + 0x0A, secureAreaCRC);
        }

        CPU.ARM9.Write16(0x027FF850, 0x5835);
        CPU.ARM9.Write16(0x027FFC10, 0x5835);
        CPU.ARM9.Write32(0x027FF880, 7);
        CPU.ARM9.Write32(0x027FF884, 6);
        CPU.ARM9.Write16(0x027FFC40, 1);
        for (int offset = 0; offset < Firmware.UserSettingsSize; offset++)
        {
            CPU.ARM9.Write8(UserSettingsAddress + (uint)offset, Firmware.CurrentUserSettings[offset]);
        }

        (NTRModern.ARM9.Scheduler.Cycles, NTRModern.ARM7.Scheduler.Cycles) = (0, 0);
        CPU.ARM7.Write16(SOUNDBIAS, FirmwareSoundBias);
        Video.Start(paced);
        Sound.Start();

        var arm9Context = CreateContext(Processor.ARM9, arm9, 0x03002F7C, 0x03003F80, 0x03003FC0);
        var arm7Context = CreateContext(Processor.ARM7, arm7, 0x0380FD80, 0x0380FF80, 0x0380FFC0);
        if (Environment.GetEnvironmentVariable("MM3_NOARM7") == "1")
        {
            Console.Error.WriteLine("ARM7 thread disabled (MM3_NOARM7=1)");
            SystemClock.Run(() => Start(CPU.ARM9, arm9, arm9Context), () => { });
            return;
        }
        SystemClock.Run(() => Start(CPU.ARM9, arm9, arm9Context), () =>
        {
            try
            {
                Start(CPU.ARM7, arm7, arm7Context);
            }
            catch (Exception e) when (e.GetType().Name == "ThreadTerminated")
            {
                throw;
            }
            catch (Exception e)
            {
                // Metal Max 3's ARM7 boot code expects memory the DS doesn't have; park it and
                // let the ARM9 (which draws everything) carry on so the port can be looked at.
                Console.Error.WriteLine("ARM7 stopped: " + e.Message);
                NTRModern.SystemClock.Sink?.Invoke($"ARM7-SWALLOWED {e.GetType().Name}: {e.Message}");
                Console.Error.WriteLine(string.Format(
                    "ARM7 regs: r0={0:X8} r1={1:X8} r2={2:X8} r3={3:X8} r4={4:X8} r5={5:X8} r6={6:X8} r7={7:X8} " +
                    "r8={8:X8} r9={9:X8} r10={10:X8} r11={11:X8} r12={12:X8} sp={13:X8} lr={14:X8}",
                    arm7Context.R0, arm7Context.R1, arm7Context.R2, arm7Context.R3, arm7Context.R4,
                    arm7Context.R5, arm7Context.R6, arm7Context.R7, arm7Context.R8, arm7Context.R9,
                    arm7Context.R10, arm7Context.R11, arm7Context.R12, arm7Context.R13, arm7Context.R14));
            }
        });
    }

    private static uint Load(byte[] rom, uint header, CPU cpu)
    {
        uint romOffset = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan((int)header));
        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan((int)header + 4));
        uint address = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan((int)header + 8));
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan((int)header + 12));
        if ((ulong)romOffset + size > (ulong)rom.Length)
        {
            throw new ArgumentException($"The {cpu.Processor} boot code goes past the end of the ROM.", nameof(rom));
        }

        for (uint offset = 0; offset < size; offset++)
        {
            cpu.Write8(address + offset, rom[romOffset + offset]);
        }

        if (cpu.Processor == Processor.ARM9)
        {
            uint probe = address + 0x4037;
            uint mem = CPU.ARM9.Peek32(probe);
            uint expect = BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan((int)romOffset + 0x4037));
            Console.Error.WriteLine($"LOADVERIFY [0x{probe:X8}]=0x{mem:X8} rom=0x{expect:X8}");
            for (int i = 0; i < 8; i++)
            {
                Console.Error.WriteLine(
                    $"  byte[{i}] mem=0x{CPU.ARM9.Read8(probe + (uint)i):X2} rom=0x{rom[romOffset + 0x4037 + i]:X2}");
            }
        }

        // The NitroSDK autoload payload (ITCM, DTCM and the tables they need) lives *after* the main image in the
        // cartridge and is not covered by the header's size field. Without it the ARM9 reads garbage from 0x021139C0,
        // copies that into DTCM, and the boot sequence never reaches the display init (PC_REPORT §947).
        if (cpu.Processor == Processor.ARM9 && Environment.GetEnvironmentVariable("MM3_AUTOLOAD") != "0")
        {
            // The autoload payload sits after the *whole* ARM9 image, not after the header's size field: the header
            // covers 0xD1AF8 bytes but the image occupies 0x1139C0 (up to 0x021139C0), and the payload follows it
            // (PC_REPORT §948.11). Using romOffset+size pointed at an unrelated block and the DTCM seed stayed wrong.
            CopyAutoloadPayload(rom, autoloadFileOffset: 0x4000 + 0x1139C0);
        }

        return entry;
    }

    /// <summary>Copies the ARM9 autoload payload that follows the main image in the cartridge to 0x021139C0 (where
    /// the SDK's own copier, FUN_020009FC, expects it). The length comes from the autoload table at 0x02117FC0, which
    /// the payload itself supplies; a fixed fallback covers the observed size when the table is not readable yet.</summary>
    private static void CopyAutoloadPayload(byte[] rom, int autoloadFileOffset)
    {
        // Observed layout for MM3: 0x45A0 bytes to ITCM (0x01FF8000) + 0x60 bytes to DTCM (0x027E0000) + 0x20 BSS.
        // 0x45A0 (ITCM) + 0x60 (DTCM) = the payload proper; the autoload table itself sits right after it and must
        // be carried too, otherwise its entries read as zero (PC_REPORT §949.4).
        const int payloadSize = 0x45A0 + 0x60 + 0x48;
        const uint payloadStart = 0x021139C0u;
        if (autoloadFileOffset < 0 || autoloadFileOffset + payloadSize > rom.Length)
        {
            Console.Error.WriteLine($"AUTOLOAD payload missing: file 0x{autoloadFileOffset:X} size 0x{payloadSize:X}");
            return;
        }

        for (int offset = 0; offset < payloadSize; offset++)
        {
            CPU.ARM9.Write8(payloadStart + (uint)offset, rom[autoloadFileOffset + offset]);
        }

        Console.Error.WriteLine(
            $"AUTOLOAD payload copied: file 0x{autoloadFileOffset:X} -> 0x{payloadStart:X8} ({payloadSize:X} bytes)");
        Console.Error.WriteLine(
            $"AUTOLOAD verify: [0x{payloadStart:X8}]=0x{CPU.ARM9.Peek32(payloadStart):X8} "
            + $"expected=0x{BinaryPrimitives.ReadUInt32LittleEndian(rom.AsSpan(autoloadFileOffset)):X8} "
            + $"[0x02117FC0]=0x{CPU.ARM9.Peek32(0x02117FC0u):X8}");
    }

    /// <summary>The live context of each CPU, for diagnostics.</summary>
    public static RecompContext? ContextOf(Processor processor) => processor == Processor.ARM9 ? _arm9Context : _arm7Context;

    private static RecompContext? _arm9Context;
    private static RecompContext? _arm7Context;

    private static RecompContext CreateContext(Processor processor, uint entry, uint stack, uint irqStack, uint supervisorStack)
    {
        var ctx = new RecompContext(processor) { R12 = entry, R13 = stack, R14 = entry };
        ctx.SetBankedR13(IRQMode, irqStack);
        ctx.SetBankedR13(SupervisorMode, supervisorStack);
        if (processor == Processor.ARM9) _arm9Context = ctx; else _arm7Context = ctx;
        return ctx;
    }

    private static readonly object TraceLock = new();

    internal static void Trace(Processor cpu, string what)
    {
        if (Environment.GetEnvironmentVariable("MM3_FILETRACE") != "1") return;
        try { lock (TraceLock) { System.IO.File.AppendAllText(@"C:\Games\MM3\work\boottrace.log", what + " " + cpu + " tid=" + Environment.CurrentManagedThreadId + Environment.NewLine); } } catch { }
    }

    private const string IDLELOG = @"C:\Games\MM3\work\idleloop.log";

    /// <summary>
    /// Runs a root CPU entry, restarting it where the guest switched it back in (MM3_CTXPARK). Hardware never returns
    /// from OS_LoadContext, so the host stack that requested the switch is dropped and the thread re-entered at its own
    /// saved PC instead (PC_REPORT §766.6/§888).
    /// </summary>
    private static void Start(CPU cpu, uint entry, RecompContext ctx)
    {
        bool loop7 = (Environment.GetEnvironmentVariable("MM3_LOOP7") == "1"
            && cpu.Processor == Processor.ARM7)
            || Environment.GetEnvironmentVariable("MM3_LOOP9") == "1";
        if (loop7)
        {
            if (Environment.GetEnvironmentVariable("MM3_FIBER") == "1")
            {
                StartLoopFiber(cpu, entry, ctx);
            }
            else
            {
                StartLoop(cpu, entry, ctx);
            }

            return;
        }

        uint entryPc = entry;
        for (int restarts = 0; ; restarts++)
        {
            try
            {
                StartOnce(cpu, entryPc, ctx);
                break;
            }
            catch (NTRModern.ActivationRestart restart)
            {
                if (restarts >= 64)
                {
                    throw new InvalidOperationException(
                        $"The {cpu.Processor} root activation restarted 64 times without making progress (pc=0x{restart.PC:X8}).");
                }

                entryPc = restart.PC;
                ApplyRestart(ctx, restart);
                if (Environment.GetEnvironmentVariable("MM3_CTXPARKLOG") == "1")
                {
                    Console.Error.WriteLine($"CTXPARK root-enter pc=0x{entryPc:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
                }
            }
        }
    }

    /// <summary>
    /// Experiment (MM3_LOOP7): the ARM7's single execution loop. One host thread runs guest code for the whole CPU;
    /// an OS task switch is a <see cref="NTRModern.ThreadYield"/> that just continues at the switched-to task's PC,
    /// because the shared context already carries that task's registers (PC_REPORT §889, THREADMODEL_PLAN.md).
    /// When the running entry returns, the guest's own dispatcher is re-entered so the CPU keeps taking interrupts.
    /// </summary>
    /// <summary>Experiment (MM3_FIBER=1): runs the boot-time initialisation chain on its own host fiber. That chain
    /// is not an OS task (its block never appears in OS_SaveContext/OS_LoadContext - PC_REPORT §938.3), so the guest
    /// scheduler can never resume it once a block-boundary hand-off unwinds its C# frames. A fiber keeps the whole
    /// chain on its own stack: switching away and back resumes inside SwitchToFiber (DS-Kart-Recompiled's model,
    /// §928.1).</summary>
    private static void StartLoopFiber(CPU cpu, uint entry, RecompContext ctx)
    {
        bool done = false;
        Exception? failure = null;
        var fiber = new NTRModern.HostFiber(() =>
        {
            try
            {
                StartLoop(cpu, entry, ctx);
            }
            catch (Exception error)
            {
                failure = error;
            }
            finally
            {
                done = true;
            }
        });

        while (!done)
        {
            fiber.SwitchTo();
            if (!done)
            {
                // Nothing else runs it: the guest yielded out of the chain, so run one slice of the other CPU and
                // come back. Events and interrupts still advance through SystemClock.
                NTRModern.SystemClockHelpers.Yield(cpu.Processor == Processor.ARM9 ? Processor.ARM7 : Processor.ARM9);
            }
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    private static void StartLoop(CPU cpu, uint entry, RecompContext ctx)
    {
        uint pc = entry;
        int idleEntries = 0;
        int sameYield = 0;
        for (long steps = 0; ; steps++)
        {
            try
            {
                StartOnce(cpu, pc, ctx);
            }
            catch (NTRModern.ThreadYield yield)
            {
                if (Environment.GetEnvironmentVariable("MM3_CATCHTRACE") == "1" && s_catchTrace++ < 60)
                {
                    Console.Error.WriteLine($"CATCH1 {cpu.Processor} pc=0x{yield.PC:X8} block=0x{yield.Block:X8} away=0x{yield.AwayBlock:X8} unwind={cpu.Functions.UnwindTargets.Length}");
                }
                idleEntries = 0;
                LoopCurrentBlock = yield.Block;
                NoteSeenTask(yield.Block);

                // THREADMODEL_PLAN §3 stage 2 (MM3_TASKFLOW): the shadow guest call chain (_activeCalls) is global
                // per CPU and is never cleared. A sleep-yield skips PopActiveCall, so one task's return addresses
                // leak into the next task's chain. Save the yielding task's flow (including its call chain) into
                // its task-table entry, then restore the incoming task's flow so each task keeps its own chain.
                if (Environment.GetEnvironmentVariable("MM3_TASKFLOW") == "1")
                {
                    // Save the outgoing (yielding) task's flow BEFORE anything mutates the shared chain.
                    // Sleep-yields report awayBlock=0 (save-context type, not a thread switch); the task that was
                    // actually running is LoopCurrentBlock, tracked every time we continue at a task.
                    uint outgoing = yield.AwayBlock != 0 ? yield.AwayBlock : LoopCurrentBlock;
                    if (outgoing != 0)
                    {
                        cpu.TaskTable.SaveFlow(outgoing, cpu.Functions.SaveFlowState());
                    }

                    // The C# stack was fully unwound by ThreadYield; the live shadow chain is stale. Drop it before
                    // installing the incoming task's own chain, otherwise each switch accumulates duplicate frames.
                    cpu.Functions.ClearActiveCalls();

                    // Restore the incoming task's previously-saved flow, if any. This swaps in its own shadow call
                    // chain so a later sleep-yield rebuilds the correct continuation for THAT task.
                    if (cpu.TaskTable.TryRestoreFlow(yield.Block, cpu.Functions))
                    {
                        if (Environment.GetEnvironmentVariable("MM3_TASKFLOWLOG") == "1" && s_taskFlowLog++ < 30)
                        {
                            Console.Error.WriteLine($"TASKFLOW away=0x{yield.AwayBlock:X8} -> in=0x{yield.Block:X8} " +
                                $"chain=[{string.Join(",", System.Array.ConvertAll(cpu.Functions.ActiveCallChain(), c => $"0x{c:X8}"))}]");
                        }
                    }
                }

                // Experiment (MM3_FIBER=1): this is the fiber's yield point. Hand control back to the caller so it can
                // run the partner CPU, and resume here (inside our own C# frames) when the fiber is switched back.
                if (Environment.GetEnvironmentVariable("MM3_FIBER") == "1")
                {
                    NTRModern.HostFiber.YieldToCaller();
                }

                // MM3_IDLERESUME: minimal fix for the display-init chain being stranded. When a guest switch targets
                // the idle task (0x02003630), remember the interrupted chain's CallerLR and re-enter it instead of
                // idling. Unlike MM3_YIELDSAVE this does not save continuations for every yield (which changed the
                // early execution path and stopped FUN_02024D4C from being called at all).
                bool idleResume = Environment.GetEnvironmentVariable("MM3_IDLERESUME") == "1"
                    && cpu.Processor == Processor.ARM9
                    && yield.PC == 0x02003630u
                    && yield.CallerLR is >= 0x02000000u and < 0x04000000u;

                // MM3_RESUMECHAIN: LOOP9's catch(ThreadYield) continues at yield.PC (the idle task) without ever
                // consuming the unwind chain that MM3_STACKCHAIN built. When the switch targets the idle task,
                // re-enter the interrupted guest chain from its recorded return address instead of idling.
                // MM3_RESUMEWHICH: index into UnwindTargets (0 = outermost/original caller, -1/99 = innermost).
                if (Environment.GetEnvironmentVariable("MM3_RESUMECHAIN") == "1"
                    && cpu.Processor == Processor.ARM9
                    && yield.PC == 0x02003630u)
                {
                    uint[] targets = cpu.Functions.UnwindTargets;
                    string which = Environment.GetEnvironmentVariable("MM3_RESUMEWHICH") ?? "0";
                    uint resumed = 0;
                    if (which == "away")
                    {
                        // The task that yielded (yield.AwayBlock) is the interrupted display-init chain. Its
                        // TaskTable snapshot carries the PC/SP it must resume at - not the idle task it yielded to.
                        if (cpu.TaskTable.TryGet(yield.AwayBlock, out var awayEntry) && awayEntry.HasContext)
                        {
                            resumed = awayEntry.PC & ~1u;
                            if (s_resumeChainLog++ < 20)
                                Console.Error.WriteLine($"RESUME-AWAY block=0x{yield.AwayBlock:X8} pc=0x{resumed:X8} sp=0x{awayEntry.Registers[13]:X8}");
                        }
                        else
                        {
                            Console.Error.WriteLine($"RESUME-AWAY no-snapshot for away=0x{yield.AwayBlock:X8}");
                        }
                    }
                    else if (which.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(which.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out uint explicitPc))
                    {
                        // Explicit guest return address (e.g. 0x02024D52, the display-init chain's continuation).
                        resumed = explicitPc & ~1u;
                    }
                    else
                    {
                        int index = which == "last" ? targets.Length - 1 : (int.TryParse(which, out int w) ? w : 0);
                        if (targets.Length > 0 && index >= 0 && index < targets.Length)
                        {
                            resumed = targets[index] & ~1u;
                        }
                    }
                    if (resumed != 0)
                    {
                        if (s_resumeChainLog++ < 20)
                        {
                            Console.Error.WriteLine($"RESUMECHAIN n={targets.Length} which={which} pc=0x{resumed:X8} block=0x{yield.Block:X8}");
                        }
                        cpu.Functions.ClearUnwind();
                        // Restore the guest's full register file captured at the yield, so re-entering an interior
                        // return address sees its original arguments instead of the unwound (zeroed) context.
                        uint[]? savedRegs = LibRecomp.Threads.YieldRegisters;
                        // Only restore the yield-time register snapshot when resuming at an interior return point.
                        // A crt0-level resume (0x02000908) must keep its own freshly-set-up arguments; the yield
                        // snapshot holds the deep sleep function's r0 (=0), which would clobber them.
                        bool wantsRegs = Environment.GetEnvironmentVariable("MM3_RESUMEREGS") == "1";
                        if (savedRegs is { Length: >= 15 } && wantsRegs)
                        {
                            ctx.R0 = savedRegs[0]; ctx.R1 = savedRegs[1]; ctx.R2 = savedRegs[2]; ctx.R3 = savedRegs[3];
                            ctx.R4 = savedRegs[4]; ctx.R5 = savedRegs[5]; ctx.R6 = savedRegs[6]; ctx.R7 = savedRegs[7];
                            ctx.R8 = savedRegs[8]; ctx.R9 = savedRegs[9]; ctx.R10 = savedRegs[10]; ctx.R11 = savedRegs[11];
                            ctx.R12 = savedRegs[12]; ctx.R13 = savedRegs[13]; ctx.R14 = savedRegs[14];
                            ctx.WriteCPSR(LibRecomp.Threads.YieldCpsr, 0xFF);
                            if (s_resumeChainLog < 20)
                                Console.Error.WriteLine($"RESUMECHAIN regs r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                        }
                        // MM3_RESUMESP: re-enter the chain on its original (IRQ) stack, whose contents are still
                        // intact. Without this the resumed chain runs on the task stack (0x02113xxx) and its frame
                        // locals / return addresses are wrong.
                        string spHex = Environment.GetEnvironmentVariable("MM3_RESUMESP") ?? string.Empty;
                        if (spHex.Length > 0
                            && uint.TryParse(spHex, System.Globalization.NumberStyles.HexNumber, null, out uint savedSp))
                        {
                            ctx.R13 = savedSp;
                            if (s_resumeChainLog < 20)
                                Console.Error.WriteLine($"RESUMECHAIN sp=0x{savedSp:X8}");
                        }
                        idleEntries = 0;
                        pc = resumed;
                        continue;
                    }
                }
                if (idleResume)
                {
                    uint resumed = yield.CallerLR & ~1u;
                    if (s_idleResumeLog++ < 20)
                    {
                        Console.Error.WriteLine($"IDLERESUME ARM9 idle<-(0x{resumed:X8}) block=0x{yield.Block:X8} away=0x{yield.AwayBlock:X8}");
                    }
                    idleEntries = 0;
                    pc = resumed;
                    continue;
                }

                if (Environment.GetEnvironmentVariable("MM3_YIELDTRACE") == "1" && s_yieldTrace++ < 100)
                {
                    Console.Error.WriteLine($"YIELDTRACE {cpu.Processor} pc=0x{yield.PC:X8} stackPc=0x{yield.StackPC:X8} " +
                        $"block=0x{yield.Block:X8} away=0x{yield.AwayBlock:X8} r14=0x{ctx.R14:X8} " +
                        $"lr=0x{yield.CallerLR:X8}");
                }

                // Experiment (MM3_YIELDSAVE=1): record the interrupted chain's continuation FIRST, before any branch
                // rewrites ctx.R14 (MM3_TASKS replaces it with the creator's address, which is what lost the display
                // init chain - PC_REPORT §921.9).
                if (Environment.GetEnvironmentVariable("MM3_YIELDSAVE") == "1"
                    && yield.StackPC is >= 0x02000000u and < 0x04000000u)
                {
                    SaveContinuation(cpu.Processor, yield.StackPC & ~1u, yield.Block);
                }

                // Experiment (MM3_YIELDSAVE=1): unlike the failed re-entrant-yield ideas (PC_REPORT §903.5/§920),
                // this does not touch the unwind stack. It keeps a plain "continuation record" for the interrupted
                // chain (return address + register snapshot) so a later session can resume that chain by entering it
                // directly, without depending on the C# frames that the exception tore down.
                if (Environment.GetEnvironmentVariable("MM3_YIELDSAVE") == "1"
                    && ctx.R14 is >= 0x02000000u and < 0x04000000u
                    && (ctx.R14 & ~1u) != (yield.PC & ~1u))
                {
                    SaveContinuation(cpu.Processor, ctx.R14 & ~1u, yield.Block);
                }
                // Experiment (MM3_YIELDSAVE=1): a switch to the guest's idle task must not strand the chain that was
                // interrupted. Before entering the idle task, resume the recorded continuation instead (PC_REPORT
                // §921.8); the idle task itself has nothing to do until an interrupt arrives.
                if (Environment.GetEnvironmentVariable("MM3_YIELDSAVE") == "1"
                    && yield.PC == 0x02003630u
                    && TryTakeContinuation(cpu.Processor, out uint idleContPc))
                {
                    idleEntries = 0;
                    if (s_contLog++ < 40)
                    {
                        Console.Error.WriteLine($"YIELDIDLE-RESUME {cpu.Processor} pc=0x{idleContPc:X8}");
                    }

                    pc = idleContPc;
                    continue;
                }

                // Experiment (MM3_TASKS=1): recover the creator's return address (the guest LR at the moment of the
                // switch) so the chain that spawned this task can finish. The reference executes 0x027E015C right
                // after `bl 0x027E021C` (PC_REPORT §909.1); in the port the task starts immediately and the creator's
                // continuation is lost.
                // MM3_TASKSKIP: a SAVEPIN'd yield already carries the display-init resume point as yield.PC. Let it
                // through instead of queuing it and jumping to the creator - otherwise the display chain is stranded
                // in PendingTasks (a queue that is never drained) and never advances.
                bool taskRootReady = Environment.GetEnvironmentVariable("MM3_SAVEPINWAIT") != "1"
                    || CPU.ARM9.Peek32(0x021159E8u) != 0;
                bool pinnedResume = Environment.GetEnvironmentVariable("MM3_TASKSKIP") == "1"
                    && taskRootReady
                    && yield.Block is >= 0x02113B00u and < 0x02113C00u;

                if (Environment.GetEnvironmentVariable("MM3_TASKS") == "1"
                    && !pinnedResume
                    && ctx.R14 is >= 0x02000000u and < 0x04000000u
                    && (ctx.R14 & ~1u) != (yield.PC & ~1u))
                {
                    AddPendingTask(yield.PC, yield.Block, yield.SP, yield.CPSR);
                    if (s_loopResumeLog++ < 20)
                    {
                        Console.Error.WriteLine(
                            $"TASK queued pc=0x{yield.PC:X8} block=0x{yield.Block:X8} creator-lr=0x{ctx.R14:X8}");
                    }

                    uint creatorPc = ctx.R14 & ~1u;
                    (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (0x80u, ctx.R1, ctx.R2, ctx.R3);
                    pc = creatorPc;
                    continue;
                }
                // The ARM7 SDK resumes a saved thread through a trampoline: OS_LoadContext restores the thread's CPSR
                // and jumps to 0x037FCC48, which is SaveContext's final `bx lr`. Executing that `bx lr` is the same as
                // continuing at the thread's own LR, so do it directly (PC_REPORT §890).
                uint nextPc = yield.PC;
                if (nextPc == 0x037FCC48u)
                {
                    nextPc = ctx.R14;
                    if (nextPc is < 0x02000000u or >= 0x04000000u)
                    {
                        nextPc = ctx.R13 == 0 ? nextPc : ctx.R14;
                    }

                    if (s_loopResumeLog++ < 20)
                    {
                        Console.Error.WriteLine(
                            $"LOOP7 resume-trampoline block=0x{yield.Block:X8} -> lr=0x{nextPc:X8} sp=0x{ctx.R13:X8} "
                            + $"cpsr=0x{ctx.CPSR:X8} r0=0x{ctx.R0:X8} r6=0x{ctx.R6:X8} r7=0x{ctx.R7:X8}");
                    }
                }
                else
                {
                    if (s_loopResumeLog++ < 20)
                    {
                        Console.Error.WriteLine($"LOOP7 yield-enter pc=0x{nextPc:X8} block=0x{yield.Block:X8} cpsr=0x{ctx.CPSR:X8}");
                    }
                }

                if (nextPc == pc)
                {
                    if (++sameYield > 256)
                    {
                        Console.Error.WriteLine($"LOOP7 end: yielding to the same PC 0x{pc:X8} 256 times in a row");
                        return;
                    }
                }
                else
                {
                    sameYield = 0;
                }

                // Decisive experiment (MM3_FORCERESUMEPC): prove that rebuilding the display-init chain only needs
                // the right resume point. On the first sleep-yield from FUN_02024D4C, jump straight to 0x02000BD2
                // (FUN_02000BC4's call-return) so its next call is FUN_020CC1A4. If the display chain advances here,
                // the remaining work is purely choosing this address from the shadow chain.
                string forcePc = Environment.GetEnvironmentVariable("MM3_FORCERESUMEPC") ?? string.Empty;
                if (forcePc.Length > 0
                    && uint.TryParse(forcePc, System.Globalization.NumberStyles.HexNumber, null, out uint forced)
                    && (nextPc & ~1u) is >= 0x02003630u and < 0x0200363Cu
                    && ctx.R14 is >= 0x02000000u and < 0x04000000u)
                {
                    Console.Error.WriteLine($"FORCERESUME nextPc=0x{nextPc:X8} lr=0x{ctx.R14:X8} -> 0x{forced:X8}");
                    nextPc = forced;
                }

                // Experiment (MM3_BOOTPROG=1): run LAST so it wins over MM3_SAVEPIN, which rewrites the same yield
                // back to 0x02000BD2 and would otherwise pin the boot chain at its first call forever
                // (PC_REPORT §1087.5). Once inside the chain, advance call by call along the guest's own call sites.
                if (Environment.GetEnvironmentVariable("MM3_BOOTPROG") == "1"
                    && cpu.Processor == NTRModern.Processor.ARM9
                    && BootChainProgress > 0
                    && (nextPc is >= 0x02000BC4u and < 0x02000D84u || nextPc == 0x02003630u))
                {
                    int nextIndex = BootChainProgress + 1;
                    // The chain ends in `0x02000CBC b 0x02000CB8`, the per-frame draw loop. Once every call has been
                    // reached, keep re-entering at that loop instead of stopping: the guest itself never leaves it, so
                    // running it is exactly what the reference does (PC_REPORT §1126).
                    if (nextIndex >= BootChainContinuations.Length)
                    {
                        nextIndex = Array.IndexOf(BootChainContinuations, 0x02000CB8u);
                        if (nextIndex < 0)
                        {
                            nextIndex = BootChainContinuations.Length - 1;
                        }
                    }

                    if (true)
                    {
                        uint next = BootChainContinuations[nextIndex];
                        string pinSpText = Environment.GetEnvironmentVariable("MM3_BOOTPROGSP") ?? "027E3A58";
                        if (uint.TryParse(pinSpText, System.Globalization.NumberStyles.HexNumber, null, out uint bootSp))
                        {
                            ctx.R13 = bootSp;
                        }

                        BootChainProgress = nextIndex;
                        if (s_bootProgLog++ < 60)
                        {
                            Console.Error.WriteLine(
                                $"BOOTPROG-LAST #{nextIndex} yield=0x{yield.PC:X8} was=0x{nextPc:X8} -> 0x{next:X8} sp=0x{ctx.R13:X8}");
                        }

                        // An interior continuation has no _map entry, so handing it to StartOnce would throw
                        // "no code at ...". Point the loop at the owning function instead and let its
                        // HasPendingResume dispatch jump to the label (PC_REPORT §1090.5).
                        if (next is >= 0x02000BC4u and < 0x02000D84u)
                        {
                            // The forced jump takes over control flow, so the stale unwind record left by the
                            // previous tear-down no longer describes where execution is. Keeping it made the next
                            // call's TryResumeAt fail (stack=[0x02000BD2] vs target 0x02023AD2) and tore the whole
                            // chain down again (PC_REPORT §1095).
                            // Push the REST of the chain, not just this one label: every nested initialisation call
                            // unwinds its own frame, and each of them needs its own return address on the stack for
                            // TryResumeAt(itsReturn) to succeed (PC_REPORT §1097.8). The entries are pushed
                            // outermost-first so the innermost ends up on top, which is the order the exception
                            // unwinding reaches them in.
                            if (Environment.GetEnvironmentVariable("MM3_BOOTPROP") == "1")
                            {
                                // The chain's own call sites are only half of the story: the functions it calls have
                                // their own interior return points (FUN_020249A8's 0x020249BA, for example), and a
                                // nested sleep inside them needs that address on the stack too. Push the shadow call
                                // chain (PushActiveCall's record of the live nesting) first, then the remaining chain
                                // continuations, so both kinds of return address are present (PC_REPORT §1100.9).
                                uint[] shadow = cpu.Functions.ActiveCallChain();
                                cpu.Functions.ClearUnwind();
                                foreach (uint ret in shadow)
                                {
                                    cpu.Functions.PushUnwind(ret);
                                }

                                for (int i = nextIndex; i < BootChainContinuations.Length; i++)
                                {
                                    cpu.Functions.PushUnwind(BootChainContinuations[i]);
                                }

                                // The draw loop's own continuation is consumed by the first resume and would then
                                // never be available again, stopping the main loop after one frame (PC_REPORT §1128).
                                cpu.Functions.MakeUnwindSticky(0x02000CBCu);
                                cpu.Functions.MakeUnwindSticky(0x02000CB8u);
                                cpu.Functions.RePushUnwind(0x02000CBCu);

                                // FUN_020249A8 (the draw entry called at 0x02000CB8) is itself a long call chain, and
                                // its first `bl` needs its own return address (0x020249BA) on the stack or the whole
                                // draw body is skipped (PC_REPORT §1101). Its interior labels are fixed, so add them
                                // together with the main chain; TryResumeAt searches the whole stack, not just the top.
                                if (Environment.GetEnvironmentVariable("MM3_BOOTPROP") == "1")
                                {
                                    for (int i = 0; i < DrawRegionContinuations53.Length; i++)
                                    {
                                        cpu.Functions.PushUnwind(DrawRegionContinuations53[i]);
                                    }

                                    for (int i = 0; i < DrawCalleeContinuations.Length; i++)
                                    {
                                        cpu.Functions.PushUnwind(DrawCalleeContinuations[i]);
                                    }



                                    // Record the whole chain as "sticky" so a later control-flow takeover does not
                                    // drop it (PC_REPORT §1142.13).
                                    if (Environment.GetEnvironmentVariable("MM3_STICKYCHAIN") == "1")
                                    {
                                        for (int i = nextIndex; i < BootChainContinuations.Length; i++)
                                        {
                                            cpu.Functions.AddStickyChain(BootChainContinuations[i]);
                                        }

                                        for (int i = 0; i < DrawRegionContinuations53.Length; i++)
                                        {
                                            cpu.Functions.AddStickyChain(DrawRegionContinuations53[i]);
                                        }
                                    }

                                    // The draw entry's first continuation is the resume after its very first call; it
                                    // is consumed once and then missing from later frames (PC_REPORT §1144.2), which
                                    // stops the render branch from ever being entered.
                                }

                                if (s_bootProgLog < 60)
                                {
                                    Console.Error.WriteLine(
                                        $"BOOTPROG-PUSH shadow={shadow.Length} chain={BootChainContinuations.Length - nextIndex} " +
                                        $"depth={cpu.Functions.UnwindTargets.Length}");
                                }
                            }

                            Functions.PendingResume = next;
                            pc = 0x02000BC4u;
                            continue;
                        }

                        nextPc = next;
                    }
                }

                pc = nextPc;
                continue;
            }
            catch (NTRModern.ActivationRestart restart)
            {
                idleEntries = 0;
                pc = restart.PC;
                ApplyRestart(ctx, restart);
                continue;
            }
            catch (Exception error) when (error.GetType().Name is not ("Stopping" or "ThreadTerminated"))
            {
                // Guest code that dies on a corrupted return must not take the whole emulator with it; report once
                // every few hundred steps so a hot failure does not flood the log.
                if ((steps % 256) == 0)
                {
                    Console.Error.WriteLine($"LOOP7-FAIL step={steps} pc=0x{pc:X8} {error.GetType().Name}: {error.Message}");
                    if (Environment.GetEnvironmentVariable("MM3_FAILHIST") == "1")
                    {
                        string recent = string.Join(" <- ", System.Array.ConvertAll(
                            NTRModern.RecentAddresses.Recent(cpu.Processor, 12), a => $"0x{a:X8}"));
                        Console.Error.WriteLine("    pc-history: " + recent);
                    }
                }
            }

            // The entry returned: nothing is runnable. Let simulated time advance and take the pending interrupt, the
            // way a real CPU idles, then let the guest's dispatcher pick the next task.
            var loopIrq = NTRModern.Hardware.InterruptsOf(cpu.Processor);
            try
            {
                NTRModern.SystemClock.Halt(cpu.Processor, () => NTRModern.Hardware.InterruptsOf(cpu.Processor).IsPending);
            }
            catch (InvalidOperationException)
            {
                return;
            }

            loopIrq = NTRModern.Hardware.InterruptsOf(cpu.Processor);
            if (loopIrq.IsPending)
            {
                try
                {
                    BIOS.EnterIRQ(cpu, ctx, null);
                }
                catch (NTRModern.ThreadYield yield)
                {
                    idleEntries = 0;
                    pc = yield.PC;
                    continue;
                }
                catch (Exception irqError) when (irqError.GetType().Name is not ("Stopping" or "ThreadTerminated"))
                {
                    if ((steps % 256) == 0)
                    {
                        Console.Error.WriteLine($"LOOP7-IDLE-IRQ step={steps} {irqError.GetType().Name}: {irqError.Message}");
                    }
                }
            }

            // Experiment (MM3_YIELDSAVE=1): resume a chain that a task switch interrupted. The record carries the
            // guest return address that chain must re-enter at (PC_REPORT §921.4); entering it directly keeps the
            // work going without touching the unwind stack.
            if (Environment.GetEnvironmentVariable("MM3_YIELDSAVE") == "1"
                && TryTakeContinuation(cpu.Processor, out uint contPc))
            {
                idleEntries = 0;
                if (s_contLog++ < 40)
                {
                    Console.Error.WriteLine($"YIELDRESUME {cpu.Processor} pc=0x{contPc:X8}");
                }

                pc = contPc;
                continue;
            }

            // FIX (MM3_PENDINGRUN): MM3_TASKS captures switched-away guest threads into PendingTasks and hands control
            // to the creator/dispatcher, but that queue was never drained - so the display-init thread, once switched
            // out, never ran again. Before entering the dispatcher, resume the oldest pending task on its own SP and
            // CPSR. This is what the guest dispatcher would do when it selects that ready thread.
            if (Environment.GetEnvironmentVariable("MM3_PENDINGRUN") == "1"
                && cpu.Processor == Processor.ARM9
                && PendingTasks.Count > 0)
            {
                var task = PendingTasks[0];
                PendingTasks.RemoveAt(0);
                if (cpu.Functions.IsCodeAddress(task.PC & ~1u))
                {
                    // Restore the thread's stack/CPSR so guest context reads see its own frame.
                    ctx.R13 = task.SP;
                    ctx.WriteCPSR(task.CPSR, 0xFF);
                    if (s_pendingLog++ < 30)
                    {
                        Console.Error.WriteLine($"PENDINGRUN pc=0x{task.PC:X8} block=0x{task.Block:X8} sp=0x{task.SP:X8} left={PendingTasks.Count}");
                    }

                    idleEntries = 0;
                    pc = task.PC & ~1u;
                    continue;
                }
            }

            // The entry returned: hand control back to the guest's dispatcher, which picks the next task or idles.
            if (++idleEntries > 20000)
            {
                Console.Error.WriteLine($"LOOP7 end: dispatcher made no progress in 20000 entries (pc=0x{pc:X8})");
                return;
            }

            pc = cpu.Processor == Processor.ARM7 ? Loop7Dispatcher : Loop9Dispatcher;
            if (!cpu.Functions.Contains(pc))
            {
                Console.Error.WriteLine($"LOOP7 end: dispatcher 0x{pc:X8} is not recompiled");
                return;
            }
        }
    }

    /// <summary>ARM7 OS dispatcher (the SDK's task scheduler entry every idle path goes through).</summary>
    private const uint Loop7Dispatcher = 0x037FC430u;

    /// <summary>ARM9 OS dispatcher (the SDK task scheduler entry, PC_REPORT §911.1).</summary>
    private const uint Loop9Dispatcher = 0x02003118u;

    /// <summary>Experiment (MM3_TASKS=1): tasks that were *created* (not switched to) while the creator still had
    /// work to do. On hardware SDK task creation returns to the creator and the new task runs later when scheduled
    /// (the reference executes 0x027E015C right after `bl 0x027E021C`, PC_REPORT §909). The single execution loop
    /// runs these when its current chain finishes.</summary>
    private static readonly System.Collections.Generic.List<(uint PC, uint Block, uint SP, uint CPSR)> PendingTasks = [];

    public static int PendingTaskCount => PendingTasks.Count;

    /// <summary>
    /// Experiment (MM3_TASKS): true when the switch target is a task that already exists (queued, or on the guest
    /// ready list) rather than a freshly created one. Treating a plain task switch as a creation hands control to
    /// "the creator" - which, for a switch, is some unrelated address - and loses the interrupted chain (PC_REPORT
    /// §919.28).
    /// </summary>
    private static bool IsExistingTask(uint block, uint pc)
    {
        foreach (var task in PendingTasks)
        {
            if (task.PC == pc && task.Block == block)
            {
                return true;
            }
        }

        if (block is >= 0x02000000u and < 0x04000000u)
        {
            try
            {
                uint head = 0x02113AA8u;   // ARM9 ready-list head slot
                uint node = CPU.ARM9.Peek32(head);
                for (int guard = 0; guard < 8 && node != 0; guard++)
                {
                    if (node == block)
                    {
                        return true;
                    }

                    node = CPU.ARM9.Peek32(node + 0x68);
                }
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    /// <summary>Task blocks this CPU has switched to before (MM3_TASKS / MM3_YIELDRET bookkeeping).</summary>
    private static readonly System.Collections.Generic.HashSet<uint> SeenTasks = [];

    /// <summary>Experiment (MM3_YIELDSAVE): continuation records for chains interrupted by a task switch. Each record
    /// is the guest return address a chain must re-enter at, with the task block it belongs to (PC_REPORT §919.33).
    /// Deliberately *not* routed through the unwind stack, which is what made §903.5/§920 regress.</summary>
    private static readonly System.Collections.Generic.List<(uint PC, uint Block)> Continuations = [];

    private static int s_taskFlowLog;
    private static int s_catchTrace;
    /// <summary>The call continuations of the boot chain FUN_02000BC4 in the order the guest executes them
    /// (PC_REPORT §1085/§1086). Index 0 is already reached by MM3_SAVEPIN, so progress starts at 0.</summary>
    private static readonly uint[] BootChainContinuations =
    [
        0x02000BD2u, 0x02000BD6u, 0x02000BDEu, 0x02000BECu, 0x02000BF0u, 0x02000BFAu, 0x02000C00u,
        0x02000C06u, 0x02000C0Au, 0x02000C14u, 0x02000C1Au, 0x02000C2Au, 0x02000C3Au, 0x02000C40u,
        0x02000C44u, 0x02000C4Au, 0x02000C4Eu, 0x02000C56u, 0x02000C64u, 0x02000C68u, 0x02000C6Cu,
        0x02000C72u, 0x02000C76u, 0x02000C82u, 0x02000C86u, 0x02000C8Au, 0x02000C8Eu, 0x02000C92u,
        0x02000C98u, 0x02000CA4u, 0x02000CB0u, 0x02000CB8u, 0x02000CBCu, 0x02000CBEu, 0x02000CC8u,
        0x02000CCAu, 0x02000CD6u, 0x02000CDEu, 0x02000CE2u, 0x02000CE6u, 0x02000CECu, 0x02000CF0u,
        0x02000CF6u, 0x02000CFAu, 0x02000D08u, 0x02000D12u, 0x02000D16u, 0x02000D1Au, 0x02000D20u,
        0x02000D32u, 0x02000D3Au, 0x02000D3Eu, 0x02000D48u, 0x02000D4Au, 0x02000D4Eu, 0x02000D54u,
        0x02000D5Eu, 0x02000D64u, 0x02000D6Eu, 0x02000D74u, 0x02000D82u,
    ];

    /// <summary>Interior resume labels of the 24 functions the draw entry calls directly. A nested call unwinds its
    /// own frame, so each of those return sites must be resolvable or the render path returns early
    /// (PC_REPORT §1149).</summary>
    private static readonly uint[] DrawCalleeRegionContinuations =
    [
        0x0200185Au, 0x02001866u, 0x020018A0u, 0x020043B4u, 0x020043F2u, 0x020043F6u, 0x02004A18u, 0x02004A20u,
        0x02008C78u, 0x02008C84u, 0x02008C8Cu, 0x02008C92u, 0x02008C9Au, 0x02008CA4u, 0x02008CAAu, 0x02008CBCu,
        0x02008CCCu, 0x02008CD6u, 0x02008CDEu, 0x02008CF0u, 0x02008CFCu, 0x02008D02u, 0x02008D08u, 0x02008D10u,
        0x02008D14u, 0x02008D1Cu, 0x02008D24u, 0x02008D2Au, 0x02008D32u, 0x02008D36u, 0x02008D3Au, 0x02008D54u,
        0x02008D58u, 0x02008D5Cu, 0x02008D6Au, 0x02008D74u, 0x02008D7Cu, 0x02008D94u, 0x02008D9Cu, 0x02008DA0u,
        0x02008DA6u, 0x02008DAAu, 0x02008DB2u, 0x02008DBCu, 0x02008DD0u, 0x02008DDCu, 0x02008DE8u, 0x02008DEEu,
        0x02008DF4u, 0x02008DFCu, 0x02008E02u, 0x02008E08u, 0x02008E0Cu, 0x02008E1Au, 0x02008E22u, 0x02008E30u,
        0x02008E36u, 0x02008E44u, 0x02008E4Cu, 0x02024900u, 0x02024906u, 0x02024916u, 0x02024922u, 0x02024926u,
        0x02024930u, 0x0202493Au, 0x02024942u, 0x0202494Cu, 0x02024956u, 0x02024964u, 0x0202496Cu, 0x02024972u,
        0x02024978u, 0x02024BF6u, 0x02024BF8u, 0x02024BFCu, 0x02024C10u, 0x02024C2Cu, 0x02024C8Cu, 0x02024C98u,
        0x02024CB0u, 0x02024F14u, 0x02024F86u, 0x02026FF0u, 0x0202701Cu, 0x020292DCu, 0x020292E8u, 0x020292F4u,
        0x0202931Cu, 0x0202933Au, 0x0202933Cu, 0x02029356u, 0x02029358u, 0x02029362u, 0x02029372u, 0x020293A8u,
        0x020293C4u, 0x020293D6u, 0x0202958Cu, 0x0202958Eu, 0x02029596u, 0x020295A0u, 0x020295AAu, 0x020295B4u,
        0x020295BAu, 0x020295C2u, 0x020295CCu, 0x020295E4u, 0x020295F4u, 0x020295FAu, 0x02029600u, 0x02029610u,
        0x0202961Eu, 0x020299C6u, 0x0202D48Cu, 0x0202D49Eu, 0x0202D4A0u, 0x0202D4B0u, 0x0202D4BCu, 0x0202D4CAu,
        0x0202D4D8u, 0x0202D4DEu, 0x0202D4E0u, 0x0202D4E8u, 0x0202D4F0u, 0x02058A3Eu, 0x02058A40u, 0x02058A48u,
        0x02058A4Eu, 0x02058A6Au, 0x020CC2EEu, 0x020CC30Eu, 0x020CC33Cu, 0x020CC348u, 0x020CC34Cu, 0x020CC358u,
        0x020CC362u, 0x020CC366u, 0x020CC37Cu, 0x020CC398u, 0x020CC39Eu, 0x020CC3B0u, 0x020CC3D2u, 0x020CC3D4u,
        0x020CC3DCu, 0x020CC3FAu, 0x020CC40Cu, 0x020CC416u, 0x020CC41Au, 0x020CC41Eu, 0x020CC426u, 0x020CC42Au,
        0x020CC436u, 0x020CC43Au, 0x020CC43Eu, 0x020CC442u, 0x020CC446u, 0x020CC44Au, 0x020CC44Cu, 0x020CC450u,
        0x020CC454u, 0x020CC460u, 0x020CC464u, 0x020CC468u, 0x020CC46Eu, 0x020CC474u, 0x020CC478u, 0x020CC486u,
        0x020CC48Cu, 0x020CC490u, 0x020CC49Au, 0x020CC4A4u, 0x020CC4A8u, 0x020CC4BEu, 0x020CC4C2u, 0x020CC4CAu,
        0x020CC4D2u, 0x020CC4D6u, 0x020CC4DAu, 0x020CC4E8u, 0x020CC4F8u, 0x020CC506u, 0x020CC50Eu, 0x020CC51Au,
        0x020CC51Cu, 0x020CC520u, 0x020CC52Cu, 0x020CC534u, 0x020CC538u, 0x020CC540u, 0x020CC552u, 0x020CC560u,
        0x020CC564u, 0x020CC56Cu, 0x020CC578u, 0x020CC57Au, 0x020CC584u, 0x020CC58Au, 0x020CC59Au, 0x020CC5ACu,
        0x020CC5B0u, 0x020CC5B4u, 0x020CC5B8u, 0x020CC5C6u, 0x020D6EA4u, 0x020D6EDCu,
    ];

    /// <summary>Interior resume labels of the draw entry FUN_020249A8, taken from its generated TakePendingResume
    /// table (PC_REPORT §1101).</summary>
    /// <summary>Every interior resume label of every function in the drawing region 0x02024900..0x0202A000, taken
    /// from their generated TakePendingResume tables. A nested call inside the render path unwinds its own frame, so
    /// each of those return sites must be resolvable or the whole path returns early (PC_REPORT §1147.5).</summary>
    /// <summary>Interior resume labels of the draw entry FUN_020249A8 (its generated TakePendingResume table).
    /// Pushing every label of the whole drawing region made the resume search pick the wrong entry and stopped the
    /// loop entirely, so only this function's labels are used (PC_REPORT §1147).</summary>
    private static readonly uint[] DrawRegionContinuations53 =
    [
        0x020249BAu, 0x020249E0u, 0x020249E2u, 0x020249E8u, 0x020249ECu, 0x020249F8u, 0x02024A02u,
        0x02024A06u, 0x02024A1Eu, 0x02024A24u, 0x02024A28u, 0x02024A2Au, 0x02024A40u, 0x02024A46u,
        0x02024A4Au, 0x02024A50u, 0x02024A54u, 0x02024A5Cu, 0x02024A72u, 0x02024A76u, 0x02024A7Eu,
        0x02024A86u, 0x02024A8Au, 0x02024A90u, 0x02024AB8u, 0x02024AC8u, 0x02024AD6u, 0x02024ADAu,
        0x02024AEEu, 0x02024AF0u, 0x02024AFCu, 0x02024B0Cu, 0x02024B18u, 0x02024B1Eu, 0x02024B28u,
        0x02024B36u, 0x02024B3Cu, 0x02024B42u, 0x02024B46u, 0x02024B58u, 0x02024B5Cu, 0x02024B62u,
        0x02024B6Au, 0x02024B6Eu, 0x02024B74u, 0x02024B7Au, 0x02024B7Eu, 0x02024B82u, 0x02024B88u,
        0x02024B94u, 0x02024B98u, 0x02024B9Eu, 0x02024BAEu,
    ];

    /// <summary>Interior resume labels of the draw entry FUN_020249A8, taken from its generated TakePendingResume
    /// table (PC_REPORT §1101).</summary>
    /// <summary>Every interior resume label of every function in the drawing region 0x02024900..0x0202A000, taken
    /// from their generated TakePendingResume tables. A nested call inside the render path unwinds its own frame, so
    /// each of those return sites must be resolvable or the whole path returns early (PC_REPORT §1147.5).</summary>
    private static readonly uint[] DrawRegionContinuations =
    [
        0x02024996u, 0x020249A0u, 0x020249BAu, 0x020249E0u, 0x020249E2u, 0x020249E8u, 0x020249ECu, 0x020249F8u,
        0x02024A02u, 0x02024A06u, 0x02024A1Eu, 0x02024A24u, 0x02024A28u, 0x02024A2Au, 0x02024A40u, 0x02024A46u,
        0x02024A4Au, 0x02024A50u, 0x02024A54u, 0x02024A5Cu, 0x02024A72u, 0x02024A76u, 0x02024A7Eu, 0x02024A86u,
        0x02024A8Au, 0x02024A90u, 0x02024AB8u, 0x02024AC8u, 0x02024AD6u, 0x02024ADAu, 0x02024AEEu, 0x02024AF0u,
        0x02024AFCu, 0x02024B0Cu, 0x02024B18u, 0x02024B1Eu, 0x02024B28u, 0x02024B36u, 0x02024B3Cu, 0x02024B42u,
        0x02024B46u, 0x02024B58u, 0x02024B5Cu, 0x02024B62u, 0x02024B6Au, 0x02024B6Eu, 0x02024B74u, 0x02024B7Au,
        0x02024B7Eu, 0x02024B82u, 0x02024B88u, 0x02024B94u, 0x02024B98u, 0x02024B9Eu, 0x02024BAEu, 0x02024BF6u,
        0x02024BF8u, 0x02024BFCu, 0x02024C10u, 0x02024C2Cu, 0x02024C8Cu, 0x02024C98u, 0x02024CB0u, 0x02024CDAu,
        0x02024CE0u, 0x02024CE4u, 0x02024CE8u, 0x02024CEEu, 0x02024D02u, 0x02024D06u, 0x02024D14u, 0x02024D18u,
        0x02024D52u, 0x02024D56u, 0x02024D5Au, 0x02024D5Eu, 0x02024D68u, 0x02024D78u, 0x02024D7Cu, 0x02024D80u,
        0x02024D88u, 0x02024D92u, 0x02024D98u, 0x02024D9Cu, 0x02024DA0u, 0x02024DAAu, 0x02024DC0u, 0x02024DC4u,
        0x02024DCAu, 0x02024DCEu, 0x02024DD2u, 0x02024DDCu, 0x02024DECu, 0x02024DF0u, 0x02024E02u, 0x02024E0Cu,
        0x02024E14u, 0x02024E1Eu, 0x02024E28u, 0x02024E32u, 0x02024E3Cu, 0x02024E46u, 0x02024E50u, 0x02024E58u,
        0x02024ED0u, 0x02024EF2u, 0x02024F14u, 0x02024F86u, 0x02024F9Cu, 0x02024FA2u, 0x02024FA4u, 0x02024FBCu,
        0x02024FC2u, 0x02024FC4u, 0x02024FCEu, 0x02024FECu, 0x02024FF2u, 0x0202500Eu, 0x02025014u, 0x02025028u,
        0x0202502Eu, 0x02025044u, 0x0202508Au, 0x020250BAu, 0x020250C4u, 0x020250D4u, 0x020250DEu, 0x020250E8u,
        0x020250F6u, 0x020250FEu, 0x02025108u, 0x0202514Au, 0x0202518Eu, 0x02025190u, 0x020251B2u, 0x020251B4u,
        0x020251BCu, 0x020251C8u, 0x020251DAu, 0x020251F2u, 0x020251F4u, 0x02025210u, 0x02025216u, 0x020253CCu,
        0x020253D6u, 0x020253DAu, 0x020253DCu, 0x020253EAu, 0x020253F4u, 0x02025420u, 0x0202542Au, 0x0202542Eu,
        0x02025430u, 0x0202543Cu, 0x02025466u, 0x0202546Eu, 0x02025478u, 0x0202548Au, 0x020254A0u, 0x020254AAu,
        0x020254E2u, 0x020254F8u, 0x0202552Cu, 0x02025536u, 0x02025558u, 0x02025586u, 0x020255A0u, 0x020255B8u,
        0x020255BEu, 0x020255D4u, 0x020255DAu, 0x020255F4u, 0x02025604u, 0x02025632u, 0x02025636u, 0x02025640u,
        0x02025644u, 0x02025646u, 0x02025654u, 0x02025656u, 0x0202567Cu, 0x02025690u, 0x02025696u, 0x0202569Cu,
        0x020256ACu, 0x020256B2u, 0x020256BAu, 0x020256D2u, 0x020256DEu, 0x020256ECu, 0x020256F2u, 0x020256FAu,
        0x02025704u, 0x0202571Cu, 0x02025722u, 0x02025734u, 0x0202573Eu, 0x02025740u, 0x02025750u, 0x0202575Cu,
        0x02025768u, 0x02025772u, 0x02025780u, 0x0202578Cu, 0x020257A2u, 0x020257ACu, 0x020257B2u, 0x020257DEu,
        0x020257FCu, 0x02025812u, 0x02025818u, 0x02025822u, 0x02025824u, 0x0202582Eu, 0x0202584Au, 0x02025856u,
        0x02025864u, 0x02025866u, 0x0202587Eu, 0x02025898u, 0x020258B2u, 0x020258C0u, 0x020258C2u, 0x020258C8u,
        0x020258E6u, 0x020258FCu, 0x0202590Eu, 0x02025912u, 0x02025918u, 0x0202592Eu, 0x02025936u, 0x0202599Cu,
        0x020259A0u, 0x020259A4u, 0x020259A8u, 0x020259ACu, 0x020259B0u, 0x020259B4u, 0x020259B8u, 0x020259BCu,
        0x020259C0u, 0x020259C4u, 0x020259C8u, 0x020259CCu, 0x020259D0u, 0x020259D4u, 0x020259D8u, 0x020259E4u,
        0x02025A34u, 0x02025A3Cu, 0x02025A40u, 0x02025A96u, 0x02025A9Cu, 0x02025AA0u, 0x02025AB0u, 0x02025ABAu,
        0x02025AC2u, 0x02025AC8u, 0x02025AF2u, 0x02025AFCu, 0x02025B08u, 0x02025B40u, 0x02025B4Au, 0x02025B64u,
        0x02025B80u, 0x02025BB6u, 0x02025BBCu, 0x02025BC0u, 0x02025BD8u, 0x02025BE4u, 0x02025BF0u, 0x02025BF6u,
        0x02025BFAu, 0x02025BFEu, 0x02025C0Cu, 0x02025C0Eu, 0x02025C14u, 0x02025C22u, 0x02025C28u, 0x02025C30u,
        0x02025C36u, 0x02025C3Cu, 0x02025C46u, 0x02025C4Cu, 0x02025C52u, 0x02025C58u, 0x02025C66u, 0x02025C7Cu,
        0x02025C7Eu, 0x02025C92u, 0x02025CAEu, 0x02025CB8u, 0x02025CBEu, 0x02025CD6u, 0x02025CE6u, 0x02025CF0u,
        0x02025CF6u, 0x02025D04u, 0x02025D0Eu, 0x02025D1Eu, 0x02025D20u, 0x02025D26u, 0x02025D28u, 0x02025D2Eu,
        0x02025D4Au, 0x02025D50u, 0x02025D56u, 0x02025D5Eu, 0x02025D72u, 0x02025D7Cu, 0x02025D82u, 0x02025D86u,
        0x02025D8Cu, 0x02025D96u, 0x02025D9Cu, 0x02025DB8u, 0x02025DBEu, 0x02025DC4u, 0x02025DCCu, 0x02025DE0u,
        0x02025DEAu, 0x02025DF8u, 0x02025E02u, 0x02025E18u, 0x02025E1Au, 0x02025E2Eu, 0x02025E4Au, 0x02025E54u,
        0x02025E5Au, 0x02025E72u, 0x02025E82u, 0x02025E8Cu, 0x02025E92u, 0x02025EA0u, 0x02025EAAu, 0x02025EBAu,
        0x02025EBCu, 0x02025EC2u, 0x02025F24u, 0x02025F2Cu, 0x02025F3Au, 0x02025F40u, 0x02025F4Eu, 0x02025F52u,
        0x02025F54u, 0x02025F64u, 0x02025F6Cu, 0x02025F74u, 0x02025F7Cu, 0x02025FB0u, 0x02025FC6u, 0x02025FD8u,
        0x02025FE2u, 0x02025FEAu, 0x02025FECu, 0x02025FFAu, 0x02026002u, 0x0202600Au, 0x0202600Cu, 0x0202601Au,
        0x02026024u, 0x0202602Cu, 0x02026034u, 0x0202603Eu, 0x02026046u, 0x02026050u, 0x02026066u, 0x02026078u,
        0x02026082u, 0x0202608Au, 0x0202608Cu, 0x0202609Au, 0x020260A2u, 0x020260AAu, 0x020260ACu, 0x020260BAu,
        0x020260C4u, 0x020260CCu, 0x020260D4u, 0x020260DEu, 0x020260E6u, 0x020260F2u, 0x02026102u, 0x02026108u,
        0x0202610Eu, 0x0202612Cu, 0x02026138u, 0x0202615Cu, 0x02026166u, 0x02026170u, 0x02026184u, 0x0202618Eu,
        0x020261DAu, 0x020261E4u, 0x0202621Cu, 0x0202622Eu, 0x0202624Au, 0x0202625Au, 0x0202625Cu, 0x02026270u,
        0x02026280u, 0x02026290u, 0x0202629Eu, 0x020262A4u, 0x020262B0u, 0x020262BAu, 0x020262C2u, 0x020262D4u,
        0x020262DEu, 0x020262E2u, 0x020262E4u, 0x020262E8u, 0x020262FAu, 0x02026314u, 0x02026326u, 0x02026336u,
        0x02026344u, 0x0202634Cu, 0x02026350u, 0x02026356u, 0x0202635Au, 0x02026360u, 0x0202636Au, 0x02026372u,
        0x02026380u, 0x0202638Au, 0x020263A2u, 0x020263D8u, 0x020263DCu, 0x020263FCu, 0x02026420u, 0x0202643Eu,
        0x02026478u, 0x02026482u, 0x0202649Cu, 0x020264AAu, 0x020264B4u, 0x020264B6u, 0x020264BAu, 0x020264C6u,
        0x020264D0u, 0x020264DEu, 0x020264E8u, 0x02026522u, 0x02026546u, 0x02026572u, 0x0202658Au, 0x020265A8u,
        0x02026646u, 0x02026650u, 0x02026656u, 0x02026666u, 0x02026678u, 0x02026680u, 0x02026690u, 0x02026692u,
        0x020266A4u, 0x020266ACu, 0x020266B6u, 0x020266B8u, 0x020266D4u, 0x020266DAu, 0x020266E0u, 0x020266EAu,
        0x02026710u, 0x02026716u, 0x02026724u, 0x0202672Au, 0x02026742u, 0x0202675Eu, 0x0202677Au, 0x02026780u,
        0x0202679Au, 0x020267A0u, 0x020267BAu, 0x020267D6u, 0x0202682Eu, 0x02026864u, 0x020268D0u, 0x020268D2u,
        0x020268DAu, 0x020268F0u, 0x020268F4u, 0x0202690Au, 0x02026916u, 0x0202691Au, 0x0202691Cu, 0x02026924u,
        0x0202693Au, 0x0202693Eu, 0x02026952u, 0x0202696Cu, 0x02026978u, 0x02026984u, 0x02026990u, 0x020269A4u,
        0x020269A6u, 0x020269B0u, 0x020269B4u, 0x020269C8u, 0x020269DAu, 0x020269EAu, 0x020269ECu, 0x020269F2u,
        0x020269F4u, 0x02026A00u, 0x02026A14u, 0x02026A22u, 0x02026A28u, 0x02026A34u, 0x02026A38u, 0x02026A3Au,
        0x02026A40u, 0x02026A44u, 0x02026A58u, 0x02026A66u, 0x02026A6Cu, 0x02026A78u, 0x02026A7Cu, 0x02026A7Eu,
        0x02026A82u, 0x02026A88u, 0x02026A90u, 0x02026A92u, 0x02026ABEu, 0x02026ADEu, 0x02026AF8u, 0x02026B16u,
        0x02026BA0u, 0x02026BA2u, 0x02026BECu, 0x02026C40u, 0x02026C6Eu, 0x02026C74u, 0x02026C9Cu, 0x02026CA4u,
        0x02026CAEu, 0x02026CC6u, 0x02026CC8u, 0x02026CD8u, 0x02026CDAu, 0x02026CF2u, 0x02026CFAu, 0x02026D02u,
        0x02026D4Eu, 0x02026D52u, 0x02026D5Cu, 0x02026D7Cu, 0x02026D7Eu, 0x02026D80u, 0x02026D88u, 0x02026D8Eu,
        0x02026D96u, 0x02026DA8u, 0x02026DB2u, 0x02026DD2u, 0x02026DD4u, 0x02026DDCu, 0x02026DE0u, 0x02026DE6u,
        0x02026DFCu, 0x02026E0Au, 0x02026E1Au, 0x02026E30u, 0x02026E3Eu, 0x02026E42u, 0x02026E44u, 0x02026E5Au,
        0x02026E62u, 0x02026E6Au, 0x02026E7Eu, 0x02026E8Eu, 0x02026E94u, 0x02026EA4u, 0x02026EAAu, 0x02026EAEu,
        0x02026EB8u, 0x02026EC0u, 0x02026ED0u, 0x02026EE2u, 0x02026EE8u, 0x02026EEAu, 0x02026EF6u, 0x02026F0Eu,
        0x02026F20u, 0x02026F40u, 0x02026F58u, 0x02026F6Eu, 0x02026F76u, 0x02026F92u, 0x02026F9Au, 0x02026FBEu,
        0x02026FD0u, 0x02026FF0u, 0x0202701Cu, 0x02027036u, 0x02027050u, 0x02027058u, 0x0202708Au, 0x02027098u,
        0x020270A0u, 0x020270B2u, 0x020270D6u, 0x020270F0u, 0x020270F2u, 0x02027106u, 0x02027110u, 0x02027130u,
        0x02027142u, 0x0202714Eu, 0x02027160u, 0x02027168u, 0x02027196u, 0x020271B0u, 0x020271B8u, 0x020271D4u,
        0x020271DCu, 0x0202723Eu, 0x02027266u, 0x0202729Eu, 0x020272B6u, 0x020272E6u, 0x02027318u, 0x0202732Au,
        0x02027338u, 0x02027342u, 0x02027352u, 0x0202735Cu, 0x0202736Eu, 0x0202737Eu, 0x02027380u, 0x02027390u,
        0x020273AEu, 0x020273B8u, 0x020273BAu, 0x020273E2u, 0x020273FAu, 0x020273FCu, 0x02027406u, 0x02027412u,
        0x02027414u, 0x02027426u, 0x0202742Au, 0x0202742Cu, 0x02027488u, 0x0202749Au, 0x020274A2u, 0x020274AAu,
        0x020274B8u, 0x020274C2u, 0x020274D2u, 0x020274DCu, 0x020274F0u, 0x020274F8u, 0x02027502u, 0x0202750Cu,
        0x02027516u, 0x02027550u, 0x0202755Au, 0x0202755Cu, 0x02027568u, 0x02027572u, 0x0202758Eu, 0x020275A6u,
        0x020275BCu, 0x020275BEu, 0x020275D2u, 0x020275D4u, 0x020275E0u, 0x020275EEu, 0x020275F0u, 0x020275F6u,
        0x0202761Au, 0x0202761Cu, 0x02027640u, 0x02027642u, 0x02027654u, 0x02027656u, 0x02027660u, 0x02027688u,
        0x0202768Au, 0x0202768Eu, 0x020276A8u, 0x020276CAu, 0x020276E8u, 0x0202770Au, 0x02027714u, 0x02027780u,
        0x020277A4u, 0x020277BEu, 0x020277C0u, 0x020277D4u, 0x020277D6u, 0x020277E0u, 0x020277F0u, 0x020277F2u,
        0x020277F6u, 0x0202781Au, 0x0202781Cu, 0x02027840u, 0x02027842u, 0x02027856u, 0x02027858u, 0x02027862u,
        0x02027872u, 0x02027874u, 0x02027878u, 0x02027896u, 0x020278B8u, 0x020278D6u, 0x02027902u, 0x0202790Au,
        0x02027914u, 0x0202791Eu, 0x0202792Au, 0x02027938u, 0x02027948u, 0x0202794Au, 0x0202795Cu, 0x02027972u,
        0x0202798Eu, 0x020279AAu, 0x020279BCu, 0x020279D8u, 0x020279E4u, 0x02027A02u, 0x02027A12u, 0x02027A3Au,
        0x02027A4Eu, 0x02027A88u, 0x02027A9Au, 0x02027AD8u, 0x02027AFAu, 0x02027B08u, 0x02027B48u, 0x02027B5Cu,
        0x02027B66u, 0x02027B7Au, 0x02027B84u, 0x02027B8Eu, 0x02027BA0u, 0x02027BC4u, 0x02027BCCu, 0x02027BD4u,
        0x02027BF4u, 0x02027C20u, 0x02027C26u, 0x02027C34u, 0x02027CECu, 0x02027D80u, 0x02027EACu, 0x02027EFCu,
        0x02027F9Cu, 0x02027FF8u, 0x02028094u, 0x020280B4u, 0x020280E8u, 0x0202810Cu, 0x02028144u, 0x02028184u,
        0x02028190u, 0x020281ACu, 0x020281B8u, 0x020281CCu, 0x02028238u, 0x0202824Cu, 0x0202826Cu, 0x02028280u,
        0x02028290u, 0x020282B8u, 0x020282D0u, 0x020282D8u, 0x020282E8u, 0x020282ECu, 0x02028300u, 0x02028310u,
        0x02028328u, 0x02028338u, 0x0202833Cu, 0x02028340u, 0x020283A4u, 0x020283B0u, 0x020283BCu, 0x020283CCu,
        0x020283DCu, 0x020283ECu, 0x020283F0u, 0x02028444u, 0x02028454u, 0x02028480u, 0x02028494u, 0x020284A4u,
        0x020284A8u, 0x02028508u, 0x0202850Cu, 0x02028530u, 0x0202855Cu, 0x02028568u, 0x0202857Cu, 0x02028588u,
        0x0202858Cu, 0x02028598u, 0x0202859Cu, 0x020285ACu, 0x020285B8u, 0x020285BCu, 0x020285C4u, 0x020285D8u,
        0x02028604u, 0x02028610u, 0x02028624u, 0x02028630u, 0x02028634u, 0x02028640u, 0x02028644u, 0x02028654u,
        0x02028660u, 0x02028664u, 0x0202866Cu, 0x02028680u, 0x020286ACu, 0x020286B8u, 0x020286CCu, 0x020286D8u,
        0x020286DCu, 0x020286E8u, 0x020286ECu, 0x020286FCu, 0x02028708u, 0x0202870Cu, 0x02028714u, 0x02028718u,
        0x02028734u, 0x02028780u, 0x02028782u, 0x02028784u, 0x020287A0u, 0x020287A2u, 0x020287AEu, 0x020287B2u,
        0x020287B4u, 0x020287BAu, 0x020287BCu, 0x020287C8u, 0x020287CCu, 0x020287CEu, 0x020287D2u, 0x020287E8u,
        0x020287EEu, 0x020287FAu, 0x0202883Eu, 0x02028840u, 0x0202886Cu, 0x02028880u, 0x0202888Eu, 0x02028890u,
        0x02028896u, 0x020288E4u, 0x0202891Cu, 0x0202892Cu, 0x020289C4u, 0x020289D8u, 0x020289E8u, 0x020289ECu,
        0x02028A60u, 0x02028A64u, 0x02028AB4u, 0x02028AE0u, 0x02028AECu, 0x02028B00u, 0x02028B0Cu, 0x02028B10u,
        0x02028B1Cu, 0x02028B20u, 0x02028B30u, 0x02028B3Cu, 0x02028B40u, 0x02028B48u, 0x02028B64u, 0x02028B90u,
        0x02028B9Cu, 0x02028BB0u, 0x02028BBCu, 0x02028BC0u, 0x02028BCCu, 0x02028BD0u, 0x02028BE0u, 0x02028BECu,
        0x02028BF0u, 0x02028BF8u, 0x02028C14u, 0x02028C40u, 0x02028C4Cu, 0x02028C60u, 0x02028C6Cu, 0x02028C70u,
        0x02028C7Cu, 0x02028C80u, 0x02028C90u, 0x02028C9Cu, 0x02028CA0u, 0x02028CA8u, 0x02028CACu, 0x02028CD8u,
        0x02028D48u, 0x02028D4Cu, 0x02028D74u, 0x02028D7Cu, 0x02028D9Cu, 0x02028DB0u, 0x02028DCCu, 0x02028E24u,
        0x02028E28u, 0x02028E34u, 0x02028E54u, 0x02028E68u, 0x02028E70u, 0x02028E8Cu, 0x02028EDCu, 0x02028EE4u,
        0x02028F5Cu, 0x02028F6Cu, 0x02028F90u, 0x02028F98u, 0x02028FEEu, 0x02029000u, 0x02029006u, 0x02029008u,
        0x02029020u, 0x02029026u, 0x02029028u, 0x02029032u, 0x02029048u, 0x02029058u, 0x02029068u, 0x02029080u,
        0x0202908Au, 0x02029090u, 0x020290A8u, 0x020290B2u, 0x02029194u, 0x0202919Cu, 0x020291BCu, 0x020291D8u,
        0x020291F2u, 0x0202920Au, 0x02029242u, 0x02029252u, 0x0202925Au, 0x02029260u, 0x02029270u, 0x02029278u,
        0x0202927Eu, 0x020292DCu, 0x020292E8u, 0x020292F4u, 0x0202931Cu, 0x0202933Au, 0x0202933Cu, 0x02029356u,
        0x02029358u, 0x02029362u, 0x02029372u, 0x020293A8u, 0x020293C4u, 0x020293D6u, 0x020293EAu, 0x020293FEu,
        0x02029402u, 0x02029412u, 0x02029420u, 0x02029446u, 0x02029476u, 0x02029478u, 0x0202948Au, 0x02029490u,
        0x020294A2u, 0x020294B6u, 0x020294CAu, 0x020294CCu, 0x020294D4u, 0x020294D6u, 0x020294DCu, 0x020294ECu,
        0x02029502u, 0x02029504u, 0x02029514u, 0x02029530u, 0x02029534u, 0x02029536u, 0x02029546u, 0x02029556u,
        0x0202955Cu, 0x02029562u, 0x0202958Cu, 0x0202958Eu, 0x02029596u, 0x020295A0u, 0x020295AAu, 0x020295B4u,
        0x020295BAu, 0x020295C2u, 0x020295CCu, 0x020295E4u, 0x020295F4u, 0x020295FAu, 0x02029600u, 0x02029610u,
        0x0202961Eu, 0x0202966Eu, 0x02029670u, 0x02029674u, 0x02029676u, 0x02029684u, 0x0202968Cu, 0x0202968Eu,
        0x02029696u, 0x0202969Eu, 0x020296A6u, 0x020296AAu, 0x020296B2u, 0x020296C6u, 0x020296C8u, 0x020296D0u,
        0x020296D2u, 0x020296E4u, 0x020296F4u, 0x0202970Au, 0x0202970Cu, 0x0202971Cu, 0x02029734u, 0x0202973Eu,
        0x02029746u, 0x02029750u, 0x02029756u, 0x02029758u, 0x02029762u, 0x02029768u, 0x0202976Au, 0x02029776u,
        0x02029782u, 0x0202978Cu, 0x02029792u, 0x0202979Au, 0x020297B2u, 0x020297CAu, 0x020297DEu, 0x020297F4u,
        0x020297F8u, 0x0202981Cu, 0x02029820u, 0x02029822u, 0x02029830u, 0x0202983Au, 0x02029860u, 0x02029866u,
        0x02029878u, 0x02029882u, 0x0202989Au, 0x020298A0u, 0x020298A4u, 0x020298B2u, 0x020298B8u, 0x020298C4u,
        0x020298C6u, 0x020298CCu, 0x020298D6u, 0x020298EEu, 0x020298F8u, 0x0202994Cu, 0x02029958u, 0x02029970u,
        0x0202997Cu, 0x02029982u, 0x02029988u, 0x0202998Cu, 0x02029990u, 0x020299C6u, 0x020299E2u, 0x020299E8u,
        0x02029AB6u, 0x02029AEEu, 0x02029B24u, 0x02029B2Eu, 0x02029B38u, 0x02029B42u, 0x02029B82u, 0x02029B88u,
        0x02029B90u, 0x02029BB2u, 0x02029BC6u, 0x02029C00u, 0x02029C04u, 0x02029C0Eu, 0x02029C18u, 0x02029C42u,
        0x02029C4Cu, 0x02029C56u, 0x02029C5Cu, 0x02029C6Au, 0x02029C90u, 0x02029C9Cu, 0x02029CA2u, 0x02029CA8u,
        0x02029CB8u, 0x02029CC2u, 0x02029CD0u, 0x02029CE2u, 0x02029CF2u, 0x02029CF6u, 0x02029D00u, 0x02029D06u,
        0x02029D16u, 0x02029D20u, 0x02029D46u, 0x02029D50u, 0x02029D54u, 0x02029D5Eu, 0x02029D64u, 0x02029D74u,
        0x02029D9Eu, 0x02029DAEu, 0x02029DB8u, 0x02029DBEu, 0x02029DCEu, 0x02029DD8u, 0x02029DFEu, 0x02029E08u,
        0x02029E12u, 0x02029E18u, 0x02029E28u, 0x02029E32u, 0x02029E50u, 0x02029E5Eu, 0x02029E70u, 0x02029F02u,
        0x02029F06u, 0x02029F10u, 0x02029F14u, 0x02029F26u, 0x02029F2Cu, 0x02029F3Eu, 0x02029F44u, 0x02029F5Au,
        0x02029F68u, 0x02029F7Cu, 0x02029F7Eu, 0x02029F8Au, 0x02029F9Eu, 0x02029FA0u, 0x02029FC2u, 0x02029FCAu,
    ];

    /// <summary>Interior resume labels of the draw entry's own callee FUN_02024BE4 (PC_REPORT §1145.6). Its return
    /// sites were missing from the chain, so the first `bl` inside the draw body tore the whole render path down.</summary>
    private static readonly uint[] DrawCalleeContinuations = [0x02024BF6u, 0x02024BF8u, 0x02024BFCu];

    private static int BootChainProgress = 1;

    /// <summary>True while MM3_BOOTPROG is advancing FUN_02000BC4's call chain, so MM3_SAVEPIN must not re-pin it
    /// back to the first call every time (PC_REPORT §1087.8).</summary>
    public static bool BootChainAdvanceActive => BootChainProgress > 1;
    private static int s_bootProgLog;

    private static int s_resumeChainLog;
    private static int s_idleResumeLog;
    private static int s_yieldTrace;
    private static int s_contLog;
    private static int s_pendingLog;

    private static void SaveContinuation(Processor processor, uint returnAddress, uint block)
    {
        foreach (var existing in Continuations)
        {
            if (existing.PC == returnAddress && existing.Block == block)
            {
                return;
            }
        }

        Continuations.Add((returnAddress, block));
        if (s_contLog++ < 20)
        {
            Console.Error.WriteLine(
                $"YIELDSAVE {processor} n={Continuations.Count} pc=0x{returnAddress:X8} block=0x{block:X8}");
        }
    }

    /// <summary>Diagnostics: how many continuation records are held, and the most recent one.</summary>
    public static string ContinuationSummary()
    {
        if (Continuations.Count == 0)
        {
            return "none";
        }

        var last = Continuations[^1];
        return $"{Continuations.Count} last=0x{last.PC:X8}/blk0x{last.Block:X8}";
    }

    /// <summary>Experiment (MM3_YIELDSAVE): takes the continuation recorded for this CPU's most recent interrupted
    /// chain, so StartLoop can re-enter it directly (PC_REPORT §921.4).</summary>
    private static bool TryTakeContinuation(Processor processor, out uint pc)
    {
        pc = 0;
        if (s_contUsed >= 200)
        {
            return false;
        }

        for (int i = Continuations.Count - 1; i >= 0; i--)
        {
            uint target = Continuations[i].PC;
            if (target == 0 || !IsCodeAddressStatic(processor, target))
            {
                continue;
            }

            Continuations.RemoveAt(i);
            s_contUsed++;
            pc = target;
            return true;
        }

        return false;
    }

    private static int s_contUsed;

    /// <summary>True when the address lies in the code windows this build recompiled for that CPU.</summary>
    private static bool IsCodeAddressStatic(Processor processor, uint address)
        => processor == Processor.ARM7
            ? address is >= 0x02380000u and < 0x023A0000u or >= 0x027E0000u and < 0x02800000u or >= 0x037F8000u and < 0x03820000u
            : address is >= 0x01FF8000u and < 0x02000000u or >= 0x02000000u and < 0x02400000u;

    private static void NoteSeenTask(uint block)
    {
        if (block != 0)
        {
            SeenTasks.Add(block);
            // Stage 1 (MM3_TASKTABLE): register every observed guest task block in the task table. The authoritative
            // state/queue fields are read straight from guest RAM by GuestTaskTable.Note - no parallel state machine.
            if (GuestTaskTable.Enabled)
            {
                CPU.ARM9.TaskTable.Note(block);
            }
        }
    }

    public static void AddPendingTask(uint pc, uint block, uint sp, uint cpsr)
    {
        foreach (var task in PendingTasks)
        {
            if (task.PC == pc && task.Block == block)
            {
                return;
            }
        }

        PendingTasks.Add((pc, block, sp, cpsr));
    }

    /// <summary>Diagnostics (MM3_LOOPCUR): the guest task block the single execution loop last switched to. The
    /// SDK keeps "current thread" in [0x038053BC]; when it disagrees with what is really running the scheduler
    /// early-returns (`r6 == r7`) and a ready task is never picked (PC_REPORT §891/§895).</summary>
    public static uint LoopCurrentBlock;

    private static int s_loopResumeLog;

    /// <summary>Loads a saved activation state into the CPU's register file.</summary>
    private static void ApplyRestart(RecompContext ctx, NTRModern.ActivationRestart restart)
    {
        var regs = restart.Regs;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (regs[0], regs[1], regs[2], regs[3]);
        (ctx.R4, ctx.R5, ctx.R6, ctx.R7) = (regs[4], regs[5], regs[6], regs[7]);
        (ctx.R8, ctx.R9, ctx.R10, ctx.R11) = (regs[8], regs[9], regs[10], regs[11]);
        (ctx.R12, ctx.R13, ctx.R14) = (regs[12], regs[13], regs[14]);
        ctx.WriteCPSR(restart.CPSR, 0xF);
    }

    private static void StartOnce(CPU cpu, uint entry, RecompContext ctx)
    {
        if (Environment.GetEnvironmentVariable("MM3_ROOTLOG") == "1")
        {
            Console.Error.WriteLine($"ROOT enter {cpu.Processor} entry=0x{entry:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
        }

        // A loop iteration can be handed a resume token instead of a guest address (MM3_TOKENS: OS_SaveContext stores
        // the owning host activation's token in the saved PC). Resolve it before looking the address up, otherwise the
        // lookup rejects the token as "no code at 0xEE000000" (PC_REPORT §984.7).
        if (Threads.IsToken(entry))
        {
            Trace(cpu.Processor, "S-TOKEN");
            cpu.Threads.ResumeFromToken(entry);
            return;
        }

        Trace(cpu.Processor, "S-ENTER");
        cpu.Functions.Lookup(entry)(ctx);
        Trace(cpu.Processor, "S-LOOKUP-RETURNED");
        if (cpu.Processor == Processor.ARM7) Functions.DumpRecentToFile(@"C:\Games\MM3\work\ring7.log", "root-return", 1);

        if (Environment.GetEnvironmentVariable("MM3_ROOTLOG") == "1")
        {
            string recent = string.Join(" ", System.Array.ConvertAll(
                NTRModern.RecentAddresses.Recent(cpu.Processor, 10), a => $"0x{a:X8}"));
            Console.Error.WriteLine($"ROOT exit  {cpu.Processor} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} unwinding={cpu.Functions.IsUnwinding} recent=[{recent}]");
        }

        // The boot code can tail-call into an interior label: enter the owner through its pending-resume dispatch
        // instead of failing (PC_REPORT §120).
        var functions = cpu.Functions;
        while (functions.IsUnwinding && functions.TryResumeAtRoot(ctx))
        {
        }

        if (functions.IsUnwinding && Environment.GetEnvironmentVariable("MM3_ROOTLOG") == "1")
        {
            Functions.DumpRecent($"root-unwind-{cpu.Processor}", cpu.Processor == Processor.ARM9 ? 0 : 1);
            Console.Error.WriteLine(
                $"ROOT unwind-left {cpu.Processor} depth={functions.ResumeDepth} "
                + $"targets=[{string.Join(", ", System.Array.ConvertAll(functions.UnwindTargets, t => $"0x{t:X8}"))}] "
                + $"sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
        }

        // Experiment (MM3_ROOTIDLE=1): the ARM7 root returns through an unwind whose target is not code (0x2968).
        // Treat that as "the task ended" and keep the CPU resident instead of throwing the host thread away
        // (PC_REPORT §681).
        if (functions.IsUnwinding && Environment.GetEnvironmentVariable("MM3_ROOTIDLE") == "1")
        {
            functions.RestoreUnwindState(([], false));
            Console.Error.WriteLine($"ROOTIDLE {cpu.Processor} cleared bogus unwind, entering idle");
        }

        Trace(cpu.Processor, "S-BEFORE-THROW");
        functions.ThrowIfUnwinding();
        Trace(cpu.Processor, "S-AFTER-THROW");

        // Experiment (MM3_IDLELOOP=<hex pc>): rather than letting the CPU's root return (which freezes it and makes
        // SystemClock.Limit() unbounded for the partner), keep it resident by re-entering the guest's idle loop
        // (PC_REPORT §679).
        if (Environment.GetEnvironmentVariable("MM3_IDLELOOP") is { Length: > 0 } idleText
            && uint.TryParse(idleText.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint idlePc))
        {
            Trace(cpu.Processor, "S-IDLE-ENTER");
            long iteration = 0;
            try { System.IO.File.AppendAllText(IDLELOG, "ENTER " + cpu.Processor + " pc=0x{idlePc:X8}" + Environment.NewLine); } catch { }
            for (; iteration < 20_000_000; iteration++)
            {
                if ((iteration % 1_000_000) == 0 && iteration > 0)
                {
                    try { System.IO.File.AppendAllText(IDLELOG, "ITER " + cpu.Processor + " n=" + iteration + Environment.NewLine); } catch { }
                }
                try
                {
                    cpu.Functions.RunFrom(ctx, idlePc);
                }
                catch (Exception idleError)
                {
                    NTRModern.SystemClock.Sink?.Invoke($"IDLELOOP-FAIL {cpu.Processor} iter={iteration} {idleError.GetType().Name}: {idleError.Message}");
                    if (cpu.Functions.IsUnwinding)
                    {
                        cpu.Functions.RestoreUnwindState(([], false));
                    }

                    if (iteration > 8)
                    {
                        break;
                    }
                }

                NTRModern.SystemClock.Synchronize(cpu.Processor);

                if (Environment.GetEnvironmentVariable("MM3_ROOTLOG") == "1" && iteration < 5)
                {
                    Console.Error.WriteLine($"IDLELOOP {cpu.Processor} iter={iteration} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                }
                if (functions.IsUnwinding && functions.TryResumeAtRoot(ctx))
                {
                    continue;
                }

                functions.ThrowIfUnwinding();
            }

            if (Environment.GetEnvironmentVariable("MM3_ROOTLOG") == "1")
            {
                Console.Error.WriteLine($"IDLELOOP-DONE {cpu.Processor} iterations={iteration}");
            }
        }
    }
}
