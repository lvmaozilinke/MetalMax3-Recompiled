using System.Runtime.InteropServices;
using LibRecomp;
using NDSRenderer;
using NTRModern;
using Silk.NET.Vulkan;

namespace Mm3;

/// <summary>
/// A minimal Windows host: it owns the window (and therefore the Vulkan surface) that
/// NDSModernRuntime draws into, feeds the keyboard to <see cref="Keypad"/>, and starts the
/// recompiled game through <see cref="Game"/>.
/// </summary>
internal static unsafe class Program
{
    private const string GameId = "mm3";
    private const string RomPath = @"C:\Games\MM3\重装机兵3(JP)(泛游系&游趣星&α聯合漢化組)(512Mb)联机对战修复版.nds";
    private const string RomSha1 = "7D3208918257332B6B3C20E0CEB5FC94644DADC6";
    private const string Title = "Metal Max 3";

    private static nint _hwnd;
    private static nint _hinstance;
    private static int _width = 768;
    private static int _height = 768;
    private static volatile bool _running = true;
    private static FrameRenderer? _renderer;

    private static int ctxSepLog;

    [STAThread]
    private static int Main(string[] args)
    {
        int seconds = 0;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--seconds")
            {
                int.TryParse(args[i + 1], out seconds);
            }
        }

        string dataFolder = Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(dataFolder);

        Game.RegisterConfigPath(dataFolder);
        Game.Register(new GameEntry(GameId, "METALMAX3", RomSha1, SaveType.EEPROM64K));
        LibRecomp.ARM9.Recomp.RegisterSections(RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);
        LibRecomp.ARM9.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM9.Funcs.ResumeTargets);
        LibRecomp.ARM7.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM7.Funcs.ResumeTargets);
        LibRecomp.ARM9.Recomp.RegisterLabelTargets(RecompiledFuncs.ARM9.Funcs.LabelTargets);
        LibRecomp.ARM7.Recomp.RegisterLabelTargets(RecompiledFuncs.ARM7.Funcs.LabelTargets);

        if (Environment.GetEnvironmentVariable("MM3_NOPCSET") == "1")
        {
            // With the real saved PC preserved, OS_SaveContext returns to an interior label (not a function entry).
            // Register those labels so TryResumeAt can re-enter the generated function exactly where SaveContext
            // "returned 1". ARM9 FUN_020036F8 -> 0x02003740; ARM7 FUN_037FCC18 -> 0x037FCC4C.
            LibRecomp.ARM9.Recomp.AddLabelTarget(0x020036F8u, 0x02003740u);
            LibRecomp.ARM7.Recomp.AddLabelTarget(0x037FCC18u, 0x037FCC4Cu);
            Console.Error.WriteLine("NOPCSET save-context resume labels registered");
        }

        if (Environment.GetEnvironmentVariable("MM3_BOOTLABEL") == "1")
        {
            // The main loop FUN_02000BC4 resumes at 0x02000BD2 after FUN_02024D4C returns, but that address is not in
            // the generated LabelTargets table, so TryResumeAtRoot refuses it when the owning activation is still on
            // the C# stack (PC_REPORT §1082) and the boot chain dies at its first call. Register it like the other
            // interior resume points.
            LibRecomp.ARM9.Recomp.AddLabelTarget(0x02000BC4u, 0x02000BD2u);
            LibRecomp.ARM9.Recomp.AddLabelTarget(0x02000BC4u, 0x02000BDAu);
            Console.Error.WriteLine("BOOTLABEL registered 0x02000BD2 and 0x02000BDA under FUN_02000BC4");
        }

        // OS_SaveContext (ARM7 0x037FCC18): the thread machinery needs to know each thread's (PC, SP) before the
        // game can park/resume it. Without this the game's switches destroy the caller's stack and init never
        // finishes (§70).
        RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCC18 =
            ctx => LibRecomp.ARM7.Recomp.SaveContext(ctx, RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCC18);
        if (Environment.GetEnvironmentVariable("MM3_IPCTYPE_FIX") == "1")
        {
            // Diagnostic: the ARM9 accepts a type-12 completion (0x02002CC1) but the ARM7 emits type 13. Map it and
            // see whether the boot wait clears without any injection (PC_REPORT §128).
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FEC48 = ctx =>
            {
                if (ctx.R0 == 0x0Du)
                {
                    ctx.R0 = 0x0Cu;
                }

                RecompiledFuncs.ARM7.Funcs.Original.FUN_037FEC48(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_A9WAITBOOT") == "1")
        {
            // Experiment (MM3_A9WAITBOOT): the ARM9's first decompression must run *after* the ARM7 boot stub has
            // copied the compressed payload into place; measured order in the port is the opposite (PC_REPORT §914.8).
            // Hold the ARM9 at FUN_02000950 until FUN_02380100 has run once, then let it through.
            bool arm7BootDone = false;
            var bootCopy = RecompiledFuncs.ARM7.Funcs.Original.FUN_02380100;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_02380100 = ctx =>
            {
                bootCopy(ctx);
                arm7BootDone = true;
                Console.Error.WriteLine("A9WAITBOOT arm7 boot copy done");
            };

            int s_srcFixLog = 0;
            var decompress = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000950;
            int gates = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000950 = ctx =>
            {
                int spins = 0;
                while (!arm7BootDone && spins++ < 200000)
                {
                    // Yield instead of spinning: the ARM7 boot stub runs on its own host thread, so a tight
                    // Thread.SpinWait never lets it progress (PC_REPORT §914.16).
                    NTRModern.SystemClockHelpers.Yield(NTRModern.Processor.ARM9);
                    System.Threading.Thread.Yield();
                }

                if (gates++ < 8)
                {
                    Console.Error.WriteLine($"A9WAITBOOT gate n={gates} spins={spins} bootDone={arm7BootDone}");
                }

                if (s_srcFixLog++ < 12)
                {
                    Console.Error.WriteLine(
                        $"SRCFIXPROBE src=0x{ctx.R0:X8} [027E0014]=0x{LibRecomp.ARM9.Recomp.Peek32(0x027E0014u):X8}");
                }

                decompress(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_INJECTCLEAR") == "1")
        {
            // Experiment (MM3_INJECTCLEAR): the guest spins on [0x02115CBA] waiting for a clear that only
            // FUN_020060B8 produces, but that function is never reached in the port because its whole caller chain
            // sits behind the initialisation the spin is blocking (PC_REPORT §980.3). Call it once right before the
            // spin: if the flag clears and the spinner exits, that single missing call is the whole gap.
            var clear = RecompiledFuncs.ARM9.Funcs.Original.FUN_020060B8;
            var spin = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008760;
            int injectLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008760 = ctx =>
            {
                if (injectLog++ == 0)
                {
                    Console.Error.WriteLine($"INJECTCLEAR before [0x02115CBA]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02115CBAu):X8}");
                    clear(ctx);
                    Console.Error.WriteLine($"INJECTCLEAR after  [0x02115CBA]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02115CBAu):X8}");
                }

                spin(ctx);
            };
            Console.Error.WriteLine("INJECTCLEAR installed on FUN_02008760");
        }

        if (Environment.GetEnvironmentVariable("MM3_DRAWTRACE") == "1")
        {
            // A-line (PC_REPORT §989): FUN_020249A8 is the draw entry. Distinguish "never entered" from "entered but
            // never returned" from "child calls never happen" - the three mean very different things.
            var draw = RecompiledFuncs.ARM9.Funcs.Original.FUN_020249A8;
            long entered = 0, returned = 0;
            uint firstPc = 0, lastPc = 0;
            long firstCycle = -1, lastCycle = -1;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020249A8 = ctx =>
            {
                uint pc = LibRecomp.ARM9.Recomp.LastAddress;
                long cyc = NTRModern.SystemClockHelpers.CyclesOf(NTRModern.Processor.ARM9);
                if (++entered == 1)
                {
                    firstPc = pc;
                    firstCycle = cyc;
                }

                lastPc = pc;
                lastCycle = cyc;
                if (entered <= 8)
                {
                    uint[] uw = LibRecomp.ARM9.Recomp.UnwindTargets;
                    Console.Error.WriteLine(
                        $"DRAW enter n={entered} pc=0x{pc:X8} sp=0x{ctx.R13:X8} uw={uw.Length} " +
                        $"has249BA={LibRecomp.ARM9.Recomp.UnwindHas(0x020249BAu)} " +
                        $"hasCB8={LibRecomp.ARM9.Recomp.UnwindHas(0x02000CB8u)} " +
                        $"head=[{string.Join(",", System.Array.ConvertAll(uw.Length > 6 ? uw[^6..] : uw, x => $"0x{x:X8}"))}]");
                }

                draw(ctx);
                returned++;
                if (returned <= 8)
                {
                    Console.Error.WriteLine($"DRAW return n={returned} entering={entered}");
                }

                // Report the running total periodically: the per-call log stops at 8, which hid that the loop
                // actually iterates hundreds of thousands of times (PC_REPORT §1130).
                if (returned % 5000 == 0)
                {
                    Console.Error.WriteLine($"DRAW total entered={entered} returned={returned}");
                }
            };
            Console.Error.WriteLine("DRAWTRACE installed on FUN_020249A8");

            // Periodic summary via the existing probe tick is handled below by MM3_DRAWTRACE in the stats block.
        }

        if (Environment.GetEnvironmentVariable("MM3_IDXTRACE") == "1")
        {
            // A-line (PC_REPORT §989): prove where the 0x0D dispatch index comes from. FUN_020060B8 never writes
            // [sp,#0xC] itself - it reads it as an incoming stack argument - so log the whole window around it on
            // entry together with who called us (IRQ dispatcher vs a BL caller). Read-only: nothing is poked.
            int idxTraceLog = 0;
            LibRecomp.ARM9.Recomp.Intercept(0x020060B8u, ctx =>
            {
                if (idxTraceLog++ < 8)
                {
                    var words = new System.Text.StringBuilder();
                    // FUN_020060B8 pushes 6 registers then subtracts 0x10, so it reads [sp,#0xC] at entry_sp-28.
                    for (int i = -12; i <= 6; i++)
                    {
                        uint address = ctx.R13 + (uint)(i * 4);
                        if (address is < 0x02000000u or >= 0x03000000u)
                        {
                            words.Append(" ????????");
                            continue;
                        }

                        try { words.Append($" {LibRecomp.ARM9.Recomp.Peek32(address):X8}"); }
                        catch { words.Append(" ????????"); }
                    }

                    // Peek32 rejects I/O addresses (FIFOCNT lives at 0x04000184), so read it through the I/O path;
                    // a throw here would be swallowed by EnterIRQ's catch and hide the whole trace (PC_REPORT §990).
                    uint fifo = NTRModern.SystemClockHelpers.ReadIO16(NTRModern.Processor.ARM9, 0x04000184u);
                    Console.Error.WriteLine(
                        $"IDXTRACE n={idxTraceLog} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} "
                        + $"r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} "
                        + $"fifo=0x{fifo:X4} cyc={NTRModern.SystemClockHelpers.CyclesOf(NTRModern.Processor.ARM9)}");
                    Console.Error.WriteLine($"IDXTRACE   stack[sp-16..sp+48]:{words}");
                }

                var original = LibRecomp.ARM9.Recomp.InterceptedOriginal;
                if (original is null)
                {
                    Console.Error.WriteLine("IDXTRACE original missing");
                    return;
                }

                original(ctx);
            });
            Console.Error.WriteLine(
                "IDXTRACE installed on FUN_020060B8 (late-bound) "
                + $"probe=0x{LibRecomp.ARM9.Recomp.Peek32(0x020060B8u):X8}");
        }

        if (Environment.GetEnvironmentVariable("MM3_CALLMODS") == "1")
        {
            // Diagnostic only: FUN_03801884 is the real ARM7 routine that registers modules 6, 9, 8 and 4 - exactly
            // the four bits the registry is missing (PC_REPORT §1002.10). It never runs because FUN_037F81C8 leaves
            // before reaching its call at 0x037F8252. Call the real function once to confirm that chain is the gap;
            // nothing is written by hand.
            // Diagnostic only (PC_REPORT §1002.11): FUN_03801884 is the real ARM7 routine that registers modules
            // 6, 9, 8 and 4 - exactly the four registry bits that are missing. The boot chain never reaches its call
            // because FUN_037F81C8 leaves first. Run it once on its own thread after boot settles, with a scratch
            // register file, and see whether the ARM9's wait at 0x0200883A then clears. Nothing is written by hand.
            var registerModules = RecompiledFuncs.ARM7.Funcs.Original.FUN_03801884;
            var callModules = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(4000);
                var scratch = new LibRecomp.RecompContext(NTRModern.Processor.ARM7)
                {
                    R0 = 2u,
                    R13 = 0x0380FF00u,
                    R14 = 0x037F8256u,
                };
                Console.Error.WriteLine($"CALLMODS enter [0x02FFFF8C]=0x{LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu):X8}");
                try { registerModules(scratch); }
                catch (Exception callError) { Console.Error.WriteLine($"CALLMODS threw {callError.GetType().Name}: {callError.Message}"); }
                Console.Error.WriteLine($"CALLMODS leave [0x02FFFF8C]=0x{LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu):X8}");
            }, 8 * 1024 * 1024) { IsBackground = true };
            callModules.Start();
            Console.Error.WriteLine("CALLMODS armed (calls FUN_03801884 once after 4s)");
        }

        if (Environment.GetEnvironmentVariable("MM3_RUNCCTORS") == "1")
        {
            // ROOT CAUSE of the missing FS root / display manager: the boot chain (FUN_02000800) calls FUN_0202B020,
            // which sleeps; the next call is FUN_0201AA1C, the C++ static-initializer dispatcher that sets up
            // [0x021159E8] (FS root) and [0x0211FA4C] (display manager). The sleep unwinds C# frames, so the
            // dispatcher is never reached. Run it explicitly after FUN_020009FC (autoload copier, right after BSS
            // clear) so the constructors populate the globals before the display chain starts.
            var autoload = RecompiledFuncs.ARM9.Funcs.Original.FUN_020009FC;
            var ctors = RecompiledFuncs.ARM9.Funcs.Original.FUN_0201AA1C;
            int runOnce = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020009FC = ctx =>
            {
                autoload(ctx);
                if (runOnce++ == 0)
                {
                    Console.Error.WriteLine("RUNCCTORS running C++ static initializers (FUN_0201AA1C)");
                    uint savedR14 = ctx.R14;
                    ctx.R14 = 0x0200090Cu;
                    ctors(ctx);
                    ctx.R14 = savedR14;
                    Console.Error.WriteLine($"RUNCCTORS done [0x021159E8]=0x{LibRecomp.ARM9.Recomp.Peek32(0x021159E8u):X8} [0x0211FA4C]=0x{LibRecomp.ARM9.Recomp.Peek32(0x0211FA4Cu):X8}");
                }
            };
            Console.Error.WriteLine("RUNCCTORS installed on FUN_020009FC");
        }

        if (Environment.GetEnvironmentVariable("MM3_CTORTABLE") == "1")
        {
            // Like RUNCCTORS but drives the constructor table directly, catching any ctor that dies (e.g. one that
            // needs an allocator not yet set up) and continuing with the rest. Goal: get as many globals initialised
            // as possible, especially FS root and the display manager, without one bad ctor aborting the chain.
            // Hook FUN_02000800 (the crt0 that performs BSS clear THEN calls the ctor dispatcher). Running the
            // constructors here - after BSS clear - is essential: hooking the earlier autoload copier left the
            // globals to be zeroed by the later BSS clear.
            var autoload = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000800;
            const uint ctorTable = 0x020F9DF0u;
            int runOnce = 0, okCount = 0, failCount = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000800 = ctx =>
            {
                // crt0 sleeps inside FUN_0202B020 and throws ThreadYield, unwinding the whole body. Catch it,
                // run the ctor table while BSS is already cleared, then rethrow so normal scheduling continues.
                NTRModern.ThreadYield? pendingYield = null;
                try
                {
                    autoload(ctx);
                }
                catch (NTRModern.ThreadYield yield)
                {
                    pendingYield = yield;
                }

                if (runOnce++ != 0)
                {
                    if (pendingYield is not null) throw pendingYield;
                    return;
                }

                // The ctor table jumps 0x020DD421 -> 0x020DD4D9, skipping 0x020DD441. That missing constructor
                // (FUN_020DD440) initialises the heap arena head at [0x02117758] via FUN_02056EE0. Without it, the
                // following heap ctor FUN_020DD4D9 reads the uninitialised arena (0x68689047) and dies. Insert it
                // explicitly before 0x020DD4D9 so arena state exists when the heap ctor runs.
                bool arenaDone = false;
                for (uint entry = ctorTable; entry < ctorTable + 0x400u; entry += 4u)
                {
                    uint target = LibRecomp.ARM9.Recomp.Peek32(entry);
                    if (target == 0) break;
                    if ((target & ~1u) < 0x02000000u || (target & ~1u) >= 0x04000000u) break;

                    bool ctorOk = false;
                    Exception? lastError = null;
                    // Some constructors depend on state set by a *later* ctor in a retry; the heap-init ctor notably
                    // fails on its first invocation but succeeds on a second with identical arguments. Retry a few
                    // times so ordering/one-shot dependencies settle.
                    for (int attempt = 0; attempt < 3 && !ctorOk; attempt++)
                    {
                        try
                        {
                            uint savedR14 = ctx.R14;
                            ctx.R0 = target;
                            ctx.R14 = 0x0201AA25u;
                            LibRecomp.ARM9.Recomp.LookupFunc(target & ~1u)(ctx);
                            ctx.R14 = savedR14;
                            ctorOk = true;
                            if (attempt > 0) Console.Error.WriteLine($"CTORTABLE ctor 0x{target:X8} succeeded on attempt {attempt + 1}");
                        }
                        catch (Exception e)
                        {
                            lastError = e;
                        }
                    }

                    if (ctorOk)
                    {
                        okCount++;
                    }
                    else
                    {
                        failCount++;
                        Console.Error.WriteLine($"CTORTABLE ctor 0x{target:X8} failed: {lastError?.GetType().Name}: {lastError?.Message}");
                    }
                }

                Console.Error.WriteLine($"CTORTABLE done ok={okCount} fail={failCount} [root]=0x{LibRecomp.ARM9.Recomp.Peek32(0x021159E8u):X8} [disp]=0x{LibRecomp.ARM9.Recomp.Peek32(0x0211FA4Cu):X8}");
                if (pendingYield is not null) throw pendingYield;
            };
            Console.Error.WriteLine("CTORTABLE installed on FUN_02000800");
        }

        if (Environment.GetEnvironmentVariable("MM3_WAKELOG") == "1")
        {
            // Refactor step (2026-11-22): trace OS_WakeupThread / OS_ExitThread - the only two places the guest sets
            // OSThread.state=1. With the scheduler now running (SAVERET/WFIIRQ), state still stays 0; this shows
            // whether the guest ever tries to wake a thread or the wake path itself is broken.
            // LOST-WAKEUP fix (MM3_LOSTWAKE): an IRQ can call OS_WakeupThread(queue) BEFORE the guest thread has
            // inserted itself into that queue (the IRQ arrives while the thread is still setting up the wait). The
            // wake hits an empty queue and the later insert sleeps forever. Remember such wakes and replay them as
            // soon as a thread appears in the queue.
            var pendingWakes = new System.Collections.Generic.HashSet<uint>();
            var wake = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003494;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003494 = ctx =>
            {
                uint queue = ctx.R0;
                uint before = queue >= 0x02000000u && queue < 0x04000000u
                    ? LibRecomp.ARM9.Recomp.Peek32(queue) : 0;
                Console.Error.WriteLine(
                    $"WAKELOG in queue=0x{queue:X8} head=0x{before:X8} lr=0x{ctx.R14:X8}");
                if (Environment.GetEnvironmentVariable("MM3_LOSTWAKE") == "1" && before == 0 && queue >= 0x02000000u)
                {
                    pendingWakes.Add(queue);
                    Console.Error.WriteLine($"LOSTWAKE remember queue=0x{queue:X8}");
                }

                wake(ctx);
                uint after = queue >= 0x02000000u && queue < 0x04000000u
                    ? LibRecomp.ARM9.Recomp.Peek32(queue) : 0;
                Console.Error.WriteLine($"WAKELOG out head=0x{after:X8}");
            };
            var exit = RecompiledFuncs.ARM9.Funcs.Original.FUN_020034DC;
            int exitLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020034DC = ctx =>
            {
                if (exitLog++ < 12)
                {
                    Console.Error.WriteLine($"WAKELOG exitThread block=0x{ctx.R0:X8}");
                }

                exit(ctx);
            };
            // FUN_02002FD8 inserts the current thread into a wait queue (used by OS_SleepThread).
            var insert = RecompiledFuncs.ARM9.Funcs.Original.FUN_02002FD8;
            int insertLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02002FD8 = ctx =>
            {
                if (insertLog++ < 12)
                {
                    Console.Error.WriteLine(
                        $"WAKELOG insert r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} [r0]=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R0):X8} lr=0x{ctx.R14:X8}");
                }

                insert(ctx);
                if (insertLog <= 12)
                {
                    Console.Error.WriteLine(
                        $"WAKELOG insert-out [r0]=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R0):X8} [r1+0x64]=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R1 + 0x64u):X8}");
                }

                // Replay a wake that arrived before this insert (lost-wakeup fix).
                if (Environment.GetEnvironmentVariable("MM3_LOSTWAKE") == "1" && pendingWakes.Remove(ctx.R0))
                {
                    uint threadBlock = LibRecomp.ARM9.Recomp.Peek32(ctx.R0);
                    Console.Error.WriteLine($"LOSTWAKE replay queue=0x{ctx.R0:X8} head=0x{threadBlock:X8}");

                    // Combine with the shadow call chain: a thread woken here was sleeping inside the display-init
                    // chain, whose C# frames were torn down by ThreadYield. Its saved PC is the WFI spin, so it would
                    // idle forever. Pin its resume PC to the display-init continuation from the shadow chain.
                    string pinPc = Environment.GetEnvironmentVariable("MM3_LOSTWAKEPIN") ?? string.Empty;
                    if (pinPc.Length > 0
                        && uint.TryParse(pinPc, System.Globalization.NumberStyles.HexNumber, null, out uint pinAddr)
                        && threadBlock >= 0x02000000u && threadBlock < 0x04000000u)
                    {
                        uint oldPc = LibRecomp.ARM9.Recomp.Peek32(threadBlock + 0x40u);
                        LibRecomp.ARM9.Recomp.Poke32(threadBlock + 0x40u, pinAddr + 4u);
                        Console.Error.WriteLine($"LOSTWAKE pin block=0x{threadBlock:X8} pc 0x{oldPc:X8}->0x{pinAddr:X8}");
                    }

                    uint savedR0 = ctx.R0, savedR14 = ctx.R14;
                    wake(ctx);
                    ctx.R0 = savedR0;
                    ctx.R14 = savedR14;
                }
            };
            Console.Error.WriteLine("WAKELOG installed on FUN_02003494 / FUN_020034DC / FUN_02002FD8");
        }

        if (Environment.GetEnvironmentVariable("MM3_SAVECTXLOG") == "1")
        {
            // Capture OS_SaveContext calls whose LR points into the display-init chain. The context block's saved
            // LR (block+0x38) is what OS_LoadContext uses for `subs pc,lr,#4` on resume - i.e. the real continuation.
            // If we can pin THAT (instead of hard-jumping the PC), the guest restores its own stack frame normally.
            var saveCtx = RecompiledFuncs.ARM9.Funcs.Original.FUN_020036F8;
            int ctxLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8 = ctx =>
            {
                uint block = ctx.R1;
                uint callerLr = ctx.R14;
                bool displayLr = callerLr is >= 0x02024D00u and < 0x02024F00u
                    or >= 0x02000B00u and < 0x02000D00u;
                if (ctxLog++ < 20)
                {
                    Console.Error.WriteLine($"SAVECTX block=0x{block:X8} lr=0x{callerLr:X8} sp=0x{ctx.R13:X8} display={displayLr}");
                }

                saveCtx(ctx);
                if (ctxLog <= 20)
                {
                    Console.Error.WriteLine($"SAVECTX-out [block+0x38]=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x38u):X8} [block+0x3c]=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x3cu):X8} [block+0x40]=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x40u):X8}");
                }
            };
            Console.Error.WriteLine("SAVECTXLOG installed on FUN_020036F8");
        }

        if (Environment.GetEnvironmentVariable("MM3_DRAWSITE") == "1")
        {
            // Diagnostic (2026-11-22): intercept the exact address 0x02000CB8 - the `bl FUN_020249A8` site inside the
            // display-init chain FUN_02000BC4. That chain runs only once at boot; this tells us whether that single
            // execution actually reaches the draw call, without relying on function-level patches.
            LibRecomp.ARM9.Recomp.Intercept(0x02000CB8u, ctx =>
            {
                Console.Error.WriteLine(
                    $"DRAWSITE hit pc=0x{LibRecomp.ARM9.Recomp.LastAddress:X8} r0=0x{ctx.R0:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                LibRecomp.ARM9.Recomp.InterceptedOriginal?.Invoke(ctx);
            });
            Console.Error.WriteLine("DRAWSITE installed on 0x02000CB8");
        }

        if (Environment.GetEnvironmentVariable("MM3_MODLOG") == "1")
        {
            // Diagnostic (2026-11-22): FUN_037FEBD0(module, ptr) sets bit `module` of the registry word
            // 0x02FFFF8C (funcs_7.cs:4751/4810/4813: r3 = 1 << module, OR'd into the word). Log every registration
            // so we can see exactly which module never registers in the fast-config run (where the word ends at
            // 0x37BF0 instead of 0x37FF0 - missing bit 10 = module 10).
            var register = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FEBD0;
            int modLog = 0;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FEBD0 = ctx =>
            {
                uint mod = ctx.R0;
                uint before = LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu);
                register(ctx);
                uint after = LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu);
                if (modLog++ < 120)
                {
                    Console.Error.WriteLine(
                        $"MODLOG n={modLog} module={mod} r1=0x{ctx.R1:X8} before=0x{before:X8} after=0x{after:X8}");
                }

                // Diagnostic (2026-11-22): in the fast config the boot chain stops after module 4, so module 10 never
                // registers and the word stays 0x37BF0 instead of 0x37FF0. When module 4 is registered, immediately
                // register module 10 too using the exact same real function and the argument values logged from the
                // baseline run (r1=0x400000BF). Nothing is written by hand; this only calls the game's own routine.
                if (Environment.GetEnvironmentVariable("MM3_FIXMOD10") == "1" && mod == 4)
                {
                    var scratch = new LibRecomp.RecompContext(NTRModern.Processor.ARM7)
                    {
                        R0 = 10u,
                        R1 = 0x400000BFu,
                        R13 = 0x0380FF00u,
                        R14 = 0x037F8256u,
                    };
                    Console.Error.WriteLine($"FIXMOD10 before=0x{LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu):X8}");
                    try { register(scratch); }
                    catch (Exception fixError) { Console.Error.WriteLine($"FIXMOD10 threw {fixError.GetType().Name}: {fixError.Message}"); }
                    Console.Error.WriteLine($"FIXMOD10 after=0x{LibRecomp.ARM7.Recomp.Peek32(0x02FFFF8Cu):X8}");
                }
            };
            Console.Error.WriteLine("MODLOG installed on FUN_037FEBD0");
        }

        if (Environment.GetEnvironmentVariable("MM3_ARM7GUARD") == "1")
        {
            // ARM7's module-initialisation chain (FUN_037F81C8) is cut at a block boundary before it reaches the
            // 0x037F8252 call that registers module 8, and the ARM9 then waits forever for that bit (PC_REPORT §999.10).
            // Guard the chain the same way the ARM9 side is guarded so it can reach its registration calls.
            // Narrow guard: only the two frames that must stay alive for the chain to reach its module-registration
            // call at 0x037F8252 (PC_REPORT §1026.3). A wider guard regressed the registry value in §1002.8.
            (string Name, LibRecomp.RecompFunc Original, Action<LibRecomp.RecompFunc> Set)[] arm7Guarded =
            [
                ("FUN_037F81C8", RecompiledFuncs.ARM7.Funcs.Original.FUN_037F81C8,
                    f => RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F81C8 = f),
                ("FUN_037F8314", RecompiledFuncs.ARM7.Funcs.Original.FUN_037F8314,
                    f => RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F8314 = f),
                ("FUN_027E0ED4", RecompiledFuncs.ARM7.Funcs.Original.FUN_027E0ED4,
                    f => RecompiledFuncs.ARM7.Funcs.Patches.FUN_027E0ED4 = f),
                ("FUN_037FCD2C", RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCD2C,
                    f => RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCD2C = f),
            ];
            foreach (var (name, original, set) in arm7Guarded)
            {
                set(ctx =>
                {
                    LibRecomp.ARM7.Recomp.InitGuardDepth++;
                    try
                    {
                        original(ctx);
                    }
                    finally
                    {
                        LibRecomp.ARM7.Recomp.InitGuardDepth--;
                    }
                });
                Console.Error.WriteLine($"ARM7GUARD installed on {name}");
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_SPINSPY") == "1")
        {
            // The ARM9 spins at 0x02008762 waiting for [0x02115CBA] bit 1, which only the IPC handler writes, yet the
            // ARM7's reply (0x4126, index 6) sits unread in the FIFO (PC_REPORT §1015). Log the ARM9's interrupt state
            // from inside that spin so it is clear whether the receive interrupt is actually being raised/delivered.
            var spinSpy = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008760;
            int spinLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008760 = ctx =>
            {
                if (spinLog++ < 8)
                {
                    var (ie, iff, ime, pending) = NTRModern.SystemClockHelpers.IRQState(NTRModern.Processor.ARM9);
                    Console.Error.WriteLine(
                        $"SPINSPY n={spinLog} cpsr=0x{ctx.CPSR:X8} "
                        + $"ie=0x{ie:X8} if=0x{iff:X8} ime={ime} pending={pending} "
                        + $"fifo9={NTRModern.SystemClockHelpers.IPCPending(NTRModern.Processor.ARM9)}");
                }

                spinSpy(ctx);
            };
            Console.Error.WriteLine("SPINSPY installed on FUN_02008760");
        }

        if (Environment.GetEnvironmentVariable("MM3_FORCESTATE") == "1")
        {
            // Diagnostic (PC_REPORT §1057): no scheduler list node ever reaches state 1, so FUN_020034F8 always
            // returns 0 and the scheduler never switches. Set that field on the list head before each pick and see
            // whether a real switch happens - this isolates "is the state field the blocker?" from everything else.
            var pick2 = RecompiledFuncs.ARM9.Funcs.Original.FUN_020034F8;
            int stateLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020034F8 = ctx =>
            {
                uint head = LibRecomp.ARM9.Recomp.Peek32(0x02113AA8u);
                if (head != 0 && stateLog++ < 8)
                {
                    uint before = LibRecomp.ARM9.Recomp.Peek32(head + 0x64u);
                    LibRecomp.ARM9.Recomp.Poke32(head + 0x64u, 1u);
                    Console.Error.WriteLine($"FORCESTATE head=0x{head:X8} state 0x{before:X8} -> 1");
                }

                pick2(ctx);
            };
            Console.Error.WriteLine("FORCESTATE installed on FUN_020034F8");
        }

        if (Environment.GetEnvironmentVariable("MM3_GEDUMP") == "1")
        {
            // The VRAM banks are configured MST=3 (3D engine), so the screen is produced by the geometry engine rather
            // than by CPU writes into 0x06000000 (PC_REPORT §1106.4).
            var geThread = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(6000);
                var (verts, polys, mv, mp, swap) = NTRModern.SystemClockHelpers.GeometryState();
                Console.Error.WriteLine($"GE verts={verts} polys={polys} marginVerts={mv} marginPolys={mp} swap={swap}");
            }, 4 * 1024 * 1024) { IsBackground = true };
            geThread.Start();
        }

        if (Environment.GetEnvironmentVariable("MM3_TDUMP") == "1")
        {
            // Uses the layout confirmed from the reference dump (PC_REPORT §1066): scheduler block at 0x02113A84 with
            // the runnable head at +0x20, thread nodes carrying state at +0x64 and next at +0x68.
            var dumpThread = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(6000);
                var text = new System.Text.StringBuilder();
                text.Append("TD base=02113A84:");
                for (uint i = 0; i < 0x30; i += 4)
                {
                    text.Append($" {LibRecomp.ARM9.Recomp.Peek32(0x02113A84u + i):X8}");
                }

                text.AppendLine();
                uint head = LibRecomp.ARM9.Recomp.Peek32(0x02113AA4u);
                for (int n = 0; n < 4 && head != 0; n++)
                {
                    text.Append($"TD node{n} addr={head:X8}:");
                    for (uint i = 0; i < 0xA4; i += 4)
                    {
                        text.Append($" {LibRecomp.ARM9.Recomp.Peek32(head + i):X8}");
                    }

                    text.AppendLine();
                    head = LibRecomp.ARM9.Recomp.Peek32(head + 0x68u);
                }

                Console.Error.WriteLine(text.ToString());
            }, 4 * 1024 * 1024) { IsBackground = true };
            dumpThread.Start();
        }

        if (Environment.GetEnvironmentVariable("MM3_PICKANY") == "1")
        {
            // Diagnostic (PC_REPORT §1055.10): FUN_020034F8 only returns threads whose state is 1, but in the port no
            // list node ever reaches that state, so it always returns 0 and the scheduler never switches. Return the
            // list head instead and see whether the game then makes progress - this tests "is the state field the only
            // blocker?" without changing the guest's own data.
            var pick = RecompiledFuncs.ARM9.Funcs.Original.FUN_020034F8;
            int pickLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020034F8 = ctx =>
            {
                pick(ctx);
                if (ctx.R0 == 0)
                {
                    uint head = LibRecomp.ARM9.Recomp.Peek32(0x02113AA8u);
                    if (head != 0)
                    {
                        ctx.R0 = head;
                        if (pickLog++ < 12)
                        {
                            Console.Error.WriteLine($"PICKANY head=0x{head:X8} state=0x{LibRecomp.ARM9.Recomp.Peek32(head + 0x64u):X8}");
                        }
                    }
                }
            };
            Console.Error.WriteLine("PICKANY installed on FUN_020034F8");
        }

        if (Environment.GetEnvironmentVariable("MM3_PICKNEXT") == "1")
        {
            // Diagnostic (2026-11-22): MM3_FORCESTATE and MM3_PICKANY both assign
            // Patches.FUN_020034F8, so enabling both silently drops the first. Worse, PICKANY forces the
            // runnable-list head, which is also the *current* thread (FUN_02003118 compares them at
            // 0x02003142 and returns without switching). Install one combined patch that optionally marks
            // every node RUNNABLE and, when the guest pick returns 0 or the current thread, returns the first
            // *different* node in the chain. This tests whether "state is the only blocker" honestly.
            var pickNextOriginal = RecompiledFuncs.ARM9.Funcs.Original.FUN_020034F8;
            bool forceAll = Environment.GetEnvironmentVariable("MM3_FORCEALL") == "1";
            int nextLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020034F8 = ctx =>
            {
                const uint sched = 0x02113A84u;
                uint currentList = LibRecomp.ARM9.Recomp.Peek32(sched + 0x08u);
                uint current = currentList != 0 ? LibRecomp.ARM9.Recomp.Peek32(currentList) : 0;
                uint head = LibRecomp.ARM9.Recomp.Peek32(sched + 0x24u);

                if (forceAll)
                {
                    uint node = head;
                    for (int i = 0; node != 0 && i < 16; i++)
                    {
                        LibRecomp.ARM9.Recomp.Poke32(node + 0x64u, 1u);
                        node = LibRecomp.ARM9.Recomp.Peek32(node + 0x68u);
                    }
                }

                pickNextOriginal(ctx);
                uint picked = ctx.R0;
                if (picked == 0 || picked == current)
                {
                    uint node = head;
                    for (int i = 0; node != 0 && i < 16; i++)
                    {
                        if (node != current && LibRecomp.ARM9.Recomp.Peek32(node + 0x64u) == 1u)
                        {
                            picked = node;
                            ctx.R0 = node;
                            break;
                        }

                        node = LibRecomp.ARM9.Recomp.Peek32(node + 0x68u);
                    }
                }

                if (nextLog++ < 16)
                {
                    Console.Error.WriteLine(
                        $"PICKNEXT current=0x{current:X8} guestPick=0x{picked:X8} head=0x{head:X8} forceAll={forceAll}");
                }
            };
            Console.Error.WriteLine("PICKNEXT installed on FUN_020034F8");
        }

        if (Environment.GetEnvironmentVariable("MM3_SKIPSPIN") == "1")
        {
            // Diagnostic (PC_REPORT §1033): FUN_02008760 is the 16-byte test the spin at 0x02008762 uses. Force it to
            // report "ready" so the spin ends, and see whether the boot chain then reaches the draw entry. This answers
            // "is the IPC handshake the last blocker?" without pretending the flag is really set.
            // FUN_02008760 loops until the tested bit is CLEAR (ldrh/tst/bne back to itself), so overriding its return
            // value cannot end the wait - the whole body has to be skipped. Diagnostic only.
            int spinSkips = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008760 = ctx =>
            {
                if (spinSkips++ < 20)
                {
                    Console.Error.WriteLine($"SKIPSPIN n={spinSkips} skipping the wait-until-clear loop");
                }
            };
            Console.Error.WriteLine("SKIPSPIN installed on FUN_02008760");
        }

        if (Environment.GetEnvironmentVariable("MM3_ARM9FIFO") == "1")
        {
            // The ARM9 acknowledges the receive interrupt once and then never sees it again even though the ARM7's
            // reply sits in the FIFO (PC_REPORT §1019). The non-guarded IRQ delivery loop in HandleEvents only runs
            // while the guest's CPSR allows IRQs; the ARM9 spends its time in a tight poll where the I bit may be set.
            // Deliver the level-triggered IPC receive request regardless of the mask - that is what an asserted level
            // means on hardware - and log each delivery so the count is visible.
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008760 = ctx =>
            {
                if (NTRModern.SystemClockHelpers.IPCPending(NTRModern.Processor.ARM9) > 0)
                {
                    LibRecomp.ARM9.Recomp.EnterPendingIRQ(ctx);
                }

                RecompiledFuncs.ARM9.Funcs.Original.FUN_02008760(ctx);
            };
            Console.Error.WriteLine("ARM9FIFO installed on FUN_02008760");
        }

        if (Environment.GetEnvironmentVariable("MM3_FIFOSPY") == "1")
        {
            // The ARM7 now emits the message that carries dispatch index 6 (0x4126 & 0x1F == 6), but the ARM9 never
            // reads it (PC_REPORT §1015). Log the ARM9's pending receive count each time the bit-18 handler runs, so
            // it is clear whether the message arrived before or after that interrupt.
            var fifoSpy = RecompiledFuncs.ARM9.Funcs.Original.FUN_020060B8;
            int fifoLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020060B8 = ctx =>
            {
                if (fifoLog++ < 12)
                {
                    Console.Error.WriteLine(
                        $"FIFOSPY n={fifoLog} arm9pending={NTRModern.SystemClockHelpers.IPCPending(NTRModern.Processor.ARM9)} "
                        + $"arm7pending={NTRModern.SystemClockHelpers.IPCPending(NTRModern.Processor.ARM7)} "
                        + $"lr=0x{ctx.R14:X8}");
                }

                fifoSpy(ctx);
            };
            Console.Error.WriteLine("FIFOSPY installed on FUN_020060B8");
        }

        if (Environment.GetEnvironmentVariable("MM3_SKIPWAIT") == "1")
        {
            // Diagnostic (PC_REPORT §1013): the ARM9's 15th boot step polls registry bit 8 forever because the ARM7
            // never registers it. Force that one poll to report "ready" and see how far the boot chain then gets -
            // this answers "is this wait the only blocker?" without pretending the registry is complete.
            var skipPoll = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200602C;
            int skipped = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200602C = ctx =>
            {
                uint index = ctx.R0;
                skipPoll(ctx);
                // Modules 4, 6, 8 and 9 are exactly what FUN_03801884 registers and exactly what the registry is
                // missing (PC_REPORT §1002.10/§1014.5). Release all four to find out whether that routine is the only
                // remaining gap: if the chain then reaches FUN_020249A8, it is.
                if (ctx.R0 == 0 && (index == 4 || index == 6 || index == 8 || index == 9))
                {
                    if (skipped++ < 20)
                    {
                        Console.Error.WriteLine($"SKIPWAIT n={skipped} forcing bit{index} ready");
                    }

                    ctx.R0 = 1;
                }
            };
            Console.Error.WriteLine("SKIPWAIT installed on FUN_0200602C");
        }

        if (Environment.GetEnvironmentVariable("MM3_HANDOFFMODS") == "1")
        {
            // The ARM9's 15th boot step (FUN_02008810) waits for registry bit 8, which only the ARM7 can set, but
            // under MM3_GUARD2 the ARM7 never gets the clock (PC_REPORT §1006.6). At that one point hand the clock to
            // ARM7 for a bounded slice, then let the poll re-test the bit. Scoped to this poll so the rest of the
            // timing baseline is unchanged.
            long handoffsGiven = 0;
            var originalPoll = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200602C;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200602C = ctx =>
            {
                originalPoll(ctx);
                if (ctx.R0 == 0 && handoffsGiven < 200_000)
                {
                    handoffsGiven++;
                    // InitGuardDepth is one shared counter, so while the ARM9 holds its guard the ARM7's own
                    // HandleEvents also returns early and the partner never runs (PC_REPORT §1007.2). Release the
                    // guard for this one slice, give the ARM7 real clock, then restore it.
                    int saved = LibRecomp.ARM7.Recomp.InitGuardDepth;
                    LibRecomp.ARM7.Recomp.InitGuardDepth = 0;
                    try
                    {
                        LibRecomp.ARM9.Recomp.HandOffClockOnce();
                    }
                    finally
                    {
                        LibRecomp.ARM7.Recomp.InitGuardDepth = saved;
                    }
                }
            };
            Console.Error.WriteLine("HANDOFFMODS installed on FUN_0200602C");
        }

        if (Environment.GetEnvironmentVariable("MM3_GUARDYIELD") == "1")
        {
            // GUARD2 keeps ARM9 on its C# stack and starves ARM7, but the ARM9 then waits at 0x0200883A for a registry
            // bit that only ARM7 can set (PC_REPORT §996.9.6). Let ARM7 run while the ARM9 is in that wait: hand the
            // clock over instead of spinning, then come back and re-test the bit.
            var yieldPoll = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200602C;
            int yieldCount = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200602C = ctx =>
            {
                uint index = ctx.R0, word = ctx.R1;
                yieldPoll(ctx);
                if (ctx.R0 == 0 && index == 8 && yieldCount < 4_000_000)
                {
                    yieldCount++;
                    NTRModern.SystemClockHelpers.Yield(NTRModern.Processor.ARM9);
                }
            };
            Console.Error.WriteLine("GUARDYIELD installed on FUN_0200602C");
        }

        if (Environment.GetEnvironmentVariable("MM3_POLLTRACE") == "1")
        {
            // The ARM9 waits at 0x0200883A until FUN_0200602C(8, 1) reports a set bit. It is a pure read of
            // [0x02FFFC04 + 0x388] = [0x02FFFF8C] (the module registry word), so log what the poll actually sees.
            int pollLog = 0;
            // Direct call sites reach this function through Funcs -> Patches, not through Lookup, so patch here
            // (the interceptor table only covers IRQ/indirect dispatch; PC_REPORT §989.7).
            var pollOriginal = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200602C;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200602C = ctx =>
            {
                uint index = ctx.R0, word = ctx.R1;
                pollOriginal(ctx);
                if (pollLog++ < 10)
                {
                    uint address = 0x02FFFC00u + (word << 2) + 0x388u;
                    Console.Error.WriteLine(
                        $"POLL n={pollLog} idx=0x{index:X8} word=0x{word:X8} addr=0x{address:X8} "
                        + $"word=0x{LibRecomp.ARM9.Recomp.Peek32(address):X8} bit=0x{1u << (int)index:X8} "
                        + $"-> r0=0x{ctx.R0:X8}");
                }
            };
            Console.Error.WriteLine("POLLTRACE installed on FUN_0200602C");
        }

        if (Environment.GetEnvironmentVariable("MM3_IDX6") == "1")
        {
            // Experiment (MM3_IDX6): FUN_020060B8 indexes its dispatch table with the *4th stack argument*, read from
            // [sp,#0xC] of its own frame - a slot nobody writes (PC_REPORT §978). On hardware that slot happens to
            // hold 6 (FUN_02008318 sets r5=6 just before calling FUN_0200602C), so the table yields FUN_020081AC and
            // the flag gets cleared; in the port the leftover is 0x0D, so it dispatches to an unrelated handler.
            // Seed the slot the way the reference sees it and check whether the idle spinner then exits.
            var idx6 = RecompiledFuncs.ARM9.Funcs.Original.FUN_020060B8;
            int idxLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020060B8 = ctx =>
            {
                Console.Error.WriteLine($"IDX6 ENTER sp=0x{ctx.R13:X8}");
                // The function reads its dispatch index from [sp,#0xC] of its own frame. On hardware that slot holds
                // the leftover 6 from the caller's earlier FUN_0200602C argument; in the port it holds 0x0D, so the
                // table yields an unrelated handler (PC_REPORT §978). Seed it the way the reference sees it.
                try
                {
                    LibRecomp.ARM9.Recomp.Poke32(ctx.R13 - 28u, 6u);
                    Console.Error.WriteLine(
                        $"IDX6 pre sp=0x{ctx.R13:X8} slot=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R13 - 28u):X8} "
                        + $"fifo=0x{LibRecomp.ARM9.Recomp.Peek32(0x04000184u) & 0xFFFF:X4}");
                }
                catch (Exception pokeError)
                {
                    Console.Error.WriteLine($"IDX6 poke FAIL {pokeError.GetType().Name}: {pokeError.Message}");
                }

                idx6(ctx);

                if (idxLog <= 6)
                {
                    Console.Error.WriteLine($"IDX6 post slot=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R13 - 28u):X8}");
                }
            };
            Console.Error.WriteLine("IDX6 installed on FUN_020060B8");
        }

        if (Environment.GetEnvironmentVariable("MM3_FLAGPROBE") == "1")
        {
            // Experiment (MM3_FLAGPROBE): FUN_02008318 gates its whole init block on [0x02115C80] != 0. When that flag
            // is set the port jumps to 0x02008352 and never stores 0x02115CBA (the halfword the idle spinner waits
            // on). Sample the flag right at the call so the branch cause is visible (PC_REPORT §959).
            int s_flagProbeLog = 0;
            var flagProbe = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008318;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008318 = ctx =>
            {
                if (s_flagProbeLog++ < 10)
                {
                    Console.Error.WriteLine(
                        $"FLAGPROBE [0x02115C80]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02115C80u):X8} "
                        + $"[0x02115CBA]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02115CBAu):X8}");
                }

                flagProbe(ctx);

                if (s_flagProbeLog <= 10)
                {
                    Console.Error.WriteLine(
                        $"FLAGPROBE after [0x02115CBA]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02115CBAu):X8}");
                }
            };
            Console.Error.WriteLine("FLAGPROBE installed on FUN_02008318");
        }

        if (Environment.GetEnvironmentVariable("MM3_DECPROBE") == "1")
        {
            // Experiment (MM3_DECPROBE): does the guest decompressor (FUN_02000950) actually fill its output window?
            // Its header says the output spans [0x020D1AF8, 0x02117FD8], which covers the region the idle spinner later
            // reads (PC_REPORT §955). Sample before/after so an unchanged region is told apart from a wrong value.
            var decompressProbe = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000950;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000950 = ctx =>
            {
                uint before = LibRecomp.ARM9.Recomp.Peek32(0x02115C80u & ~3u);
                uint beforeEnd = LibRecomp.ARM9.Recomp.Peek32(0x02117FD0u);
                decompressProbe(ctx);
                uint after = LibRecomp.ARM9.Recomp.Peek32(0x02115C80u & ~3u);
                uint afterEnd = LibRecomp.ARM9.Recomp.Peek32(0x02117FD0u);
                Console.Error.WriteLine(
                    $"DECPROBE src=0x{ctx.R0:X8} mid 0x{before:X8}->0x{after:X8} end 0x{beforeEnd:X8}->0x{afterEnd:X8}");
            };
            Console.Error.WriteLine("DECPROBE installed on FUN_02000950");
        }

        if (Environment.GetEnvironmentVariable("MM3_SRCFIX") == "1")
        {
            // Experiment (MM3_SRCFIX): [0x027E0014] is the decompressor's source pointer. The ARM7 boot stub stores
            // the correct 0x800A2201 there, but the ARM9's autoload copier overwrites it later with a garbage code
            // address, so the decompressor reads the wrong source and its output lands in the wrong place
            // (PC_REPORT §953.4). Restore it right before the decompressor runs.
            var decompress = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000950;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000950 = ctx =>
            {
                uint source = LibRecomp.ARM9.Recomp.Peek32(0x027E0014u);
                if (source is >= 0x02000000u and < 0x02400000u)
                {
                    Console.Error.WriteLine($"SRCFIX 0x{source:X8} -> 0x800A2201");
                    LibRecomp.ARM9.Recomp.Poke32(0x027E0014u, 0x800A2201u);
                }

                decompress(ctx);
            };
            Console.Error.WriteLine("SRCFIX installed on FUN_02000950");
        }

        if (Environment.GetEnvironmentVariable("MM3_DTCMRESTORE") == "1")
        {
            // Experiment (MM3_DTCMRESTORE): the ARM9's own autoload copier (FUN_020009FC) carries a DTCM entry that
            // overwrites [0x027E0014] right after the ARM7 boot stub stored the decompressor's source pointer there.
            // The reference's ARM9 never writes that word (only ARM7 does, PC_REPORT §944.11), so snapshot the first
            // 0x40 bytes before the copy and put them back immediately after.
            int stamp = Environment.TickCount;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020009FC = ctx =>
            {
                uint[] saved = new uint[0x10];
                for (int i = 0; i < saved.Length; i++)
                {
                    saved[i] = LibRecomp.ARM9.Recomp.Peek32(0x027E0000u + (uint)(i * 4));
                }

                RecompiledFuncs.ARM9.Funcs.Original.FUN_020009FC(ctx);

                for (int i = 0; i < saved.Length; i++)
                {
                    if (LibRecomp.ARM9.Recomp.Peek32(0x027E0000u + (uint)(i * 4)) != saved[i])
                    {
                        LibRecomp.ARM9.Recomp.Poke32(0x027E0000u + (uint)(i * 4), saved[i]);
                    }
                }

                Console.Error.WriteLine($"DTCMRESTORE done [0x027E0014]=0x{LibRecomp.ARM9.Recomp.Peek32(0x027E0014u):X8}");
            };
            Console.Error.WriteLine($"DTCMRESTORE installed (stamp {stamp})");
        }

        if (Environment.GetEnvironmentVariable("MM3_INITGUARD") == "1")
        {
            // Guard the display-initialisation chain (0x02000BC4 ... 0x02007FF0) against a block-boundary task switch:
            // switching unwinds those C# frames and the chain is never resumed (PC_REPORT §923.16).
            (string Name, LibRecomp.RecompFunc Original, Action<LibRecomp.RecompFunc> Set)[] guarded =
            [
                ("FUN_02000BC4", RecompiledFuncs.ARM9.Funcs.Original.FUN_02000BC4,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000BC4 = f),
                ("FUN_02024D4C", RecompiledFuncs.ARM9.Funcs.Original.FUN_02024D4C,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024D4C = f),
                ("FUN_0202D428", RecompiledFuncs.ARM9.Funcs.Original.FUN_0202D428,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_0202D428 = f),
                ("FUN_02008114", RecompiledFuncs.ARM9.Funcs.Original.FUN_02008114,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008114 = f),
                ("FUN_02007FF0", RecompiledFuncs.ARM9.Funcs.Original.FUN_02007FF0,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02007FF0 = f),
                ("FUN_020098A4", RecompiledFuncs.ARM9.Funcs.Original.FUN_020098A4,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_020098A4 = f),
                ("FUN_02002F08", RecompiledFuncs.ARM9.Funcs.Original.FUN_02002F08,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02002F08 = f),
                ("FUN_020069D0", RecompiledFuncs.ARM9.Funcs.Original.FUN_020069D0,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_020069D0 = f),
                ("FUN_020069E4", RecompiledFuncs.ARM9.Funcs.Original.FUN_020069E4,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_020069E4 = f),
                ("FUN_02004A24", RecompiledFuncs.ARM9.Funcs.Original.FUN_02004A24,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004A24 = f),
                ("FUN_0202829C", RecompiledFuncs.ARM9.Funcs.Original.FUN_0202829C,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_0202829C = f),
                ("FUN_02028218", RecompiledFuncs.ARM9.Funcs.Original.FUN_02028218,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_02028218 = f),
                ("FUN_0202814C", RecompiledFuncs.ARM9.Funcs.Original.FUN_0202814C,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_0202814C = f),
                ("FUN_020280F0", RecompiledFuncs.ARM9.Funcs.Original.FUN_020280F0,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_020280F0 = f),
                ("FUN_020280A0", RecompiledFuncs.ARM9.Funcs.Original.FUN_020280A0,
                    f => RecompiledFuncs.ARM9.Funcs.Patches.FUN_020280A0 = f),
            ];
            foreach (var (name, original, set) in guarded)
            {
                set(ctx =>
                {
                    LibRecomp.ARM9.Recomp.InitGuardDepth++;
                    try
                    {
                        original(ctx);
                    }
                    finally
                    {
                        LibRecomp.ARM9.Recomp.InitGuardDepth--;
                    }
                });
                Console.Error.WriteLine($"INITGUARD installed on {name}");
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_GUARDALL") == "1")
        {
            // Refactor step (2026-11-22): TRACE shows FUN_02000BC4 (display-init chain) being re-entered 3x from random
            // return addresses (0x020043F7 / 0x020CC231) - exception unwinding resumes it at stale points, so it never
            // runs once through to the draw loop at 0x02000CB8. Hold InitGuardDepth for the entire duration of the
            // chain's root call so every nested function stays in-place (no ThreadYield unwind) until it completes.
            var initRoot = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000BC4;
            int guardLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000BC4 = ctx =>
            {
                bool outermost = LibRecomp.ARM9.Recomp.InitGuardDepth == 0;
                if (outermost && guardLog++ < 4)
                {
                    Console.Error.WriteLine($"GUARDALL enter lr=0x{ctx.R14:X8} depth-in={LibRecomp.ARM9.Recomp.InitGuardDepth}");
                }

                if (outermost)
                {
                    LibRecomp.ARM9.Recomp.InitGuardDepth = 1;
                }

                try { initRoot(ctx); }
                finally
                {
                    if (outermost)
                    {
                        LibRecomp.ARM9.Recomp.InitGuardDepth = 0;
                        Console.Error.WriteLine("GUARDALL leave");
                    }
                }
            };
            Console.Error.WriteLine("GUARDALL installed on FUN_02000BC4");
        }

        if (Environment.GetEnvironmentVariable("MM3_DEFIRQ") == "1")
        {
            // Refactor step (2026-11-22): NitroSDK's OS_IdleLoop calls OS_DisableInterrupts then WFI. Real hardware
            // wakes on a pending interrupt even with CPSR.I=1 and services it when I is restored. The port's
            // HandleEvents will not deliver while I=1, so the IF flag is never cleared and the loop busy-waits.
            // Hook OS_RestoreInterrupts (FUN_020049C4): after it re-enables I, deliver any pending enabled IRQ right
            // here on the guest's own stack - the precise equivalent of the hardware deferred-IRQ behaviour.
            var restoreIrq = RecompiledFuncs.ARM9.Funcs.Original.FUN_020049C4;
            int defLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020049C4 = ctx =>
            {
                restoreIrq(ctx);
                var (ie, iff, ime, pending) = NTRModern.SystemClockHelpers.IRQState(NTRModern.Processor.ARM9);
                bool iEnabled = (ctx.CPSR & 0x80u) == 0;
                if (iEnabled && (ime & 1) != 0 && pending)
                {
                    if (defLog++ < 12)
                    {
                        Console.Error.WriteLine($"DEFIRQ n={defLog} if=0x{iff:X8} ie=0x{ie:X8} cpsr=0x{ctx.CPSR:X8}");
                    }

                    try { LibRecomp.ARM9.Recomp.EnterPendingIRQ(ctx); }
                    catch (Exception irqError)
                    {
                        Console.Error.WriteLine($"DEFIRQ-ERR {irqError.GetType().Name}: {irqError.Message}");
                    }
                }
            };
            Console.Error.WriteLine("DEFIRQ installed on FUN_020049C4 (OS_RestoreInterrupts)");
        }

        if (Environment.GetEnvironmentVariable("MM3_WAKEFIX") == "1")
        {
            // Simulation patch (2026-11-22): FUN_02009BF4 is an event loop that waits on bit3 of [0x02115DA4],
            // sleeps via OS_SleepThread, and re-checks on wake. Its event consumer (FUN_02009C90) clears bit3, so on
            // real hardware a *new* event must set it again for the next iteration. In the port that second event
            // never arrives, so the loop sleeps forever and display init never reaches the draw loop.
            // Precisely when OS_SleepThread is called from this loop's site (lr=0x02009C0F), re-arm bit3 on wake so
            // the next check succeeds - emulating the missing hardware event. Scoped to this one call site, unlike
            // MM3_KEEPFLAG (global, which stalled the scheduler).
            var sleep = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003460;
            int wakeLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003460 = ctx =>
            {
                uint lr = ctx.R14;
                bool fromWaitLoop = (lr & ~1u) == 0x02009C0Eu;
                sleep(ctx);
                if (fromWaitLoop)
                {
                    // We are back on the awakened thread. Re-arm the ready bit for the loop's next check.
                    uint flag = LibRecomp.ARM9.Recomp.Peek32(0x02115DA4u);
                    if ((flag & 0x8u) == 0)
                    {
                        LibRecomp.ARM9.Recomp.Poke32(0x02115DA4u, flag | 0x8u);
                    }

                    if (wakeLog++ < 16)
                    {
                        Console.Error.WriteLine(
                            $"WAKEFIX n={wakeLog} lr=0x{lr:X8} flag 0x{flag:X8}->0x{LibRecomp.ARM9.Recomp.Peek32(0x02115DA4u):X8}");
                    }
                }
            };
            Console.Error.WriteLine("WAKEFIX installed on FUN_02003460 (site 0x02009C0E)");
        }

        if (Environment.GetEnvironmentVariable("MM3_KEEPFLAG") == "1")
        {
            // Diagnostic (2026-11-22): FUN_02009C90 clears bit3 of [0x02115DA4] (bic 0x4C) before waking the waiting
            // thread, but FUN_02009BF4's poll loop re-checks that same bit after waking -> endless sleep/clear loop.
            // Force bit3 back on after the clear to test whether keeping it set lets display init reach the draw loop.
            var consume = RecompiledFuncs.ARM9.Funcs.Original.FUN_02009C90;
            int keepLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02009C90 = ctx =>
            {
                consume(ctx);
                uint flag = LibRecomp.ARM9.Recomp.Peek32(0x02115DA4u);
                if ((flag & 0x8u) == 0)
                {
                    LibRecomp.ARM9.Recomp.Poke32(0x02115DA4u, flag | 0x8u);
                    if (keepLog++ < 12)
                    {
                        Console.Error.WriteLine($"KEEPFLAG restored bit3 0x{flag:X8}->0x{flag | 0x8u:X8}");
                    }
                }
            };
            Console.Error.WriteLine("KEEPFLAG installed on FUN_02009C90");
        }

        if (Environment.GetEnvironmentVariable("MM3_FLAGLOG") == "1")
        {
            // Diagnostic (2026-11-22): trace the hardware-ready flag [0x02115DA0+4]. The display-init wait loop
            // FUN_02009BF4 needs bit3 (0x8); it stays 0x1 so the loop never exits. FUN_02009BA0 sets bit3 only when
            // its r1 != 0; FUN_020098A4 writes the word to 0x1. Log both to see the ordering.
            uint Flag() => LibRecomp.ARM9.Recomp.Peek32(0x02115DA4u);
            var setBit = RecompiledFuncs.ARM9.Funcs.Original.FUN_02009BA0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02009BA0 = ctx =>
            {
                uint before = Flag(), r1 = ctx.R1, lr = ctx.R14, r0 = ctx.R0;
                uint callback = 0;
                try { callback = LibRecomp.ARM9.Recomp.Peek32(0x02115DA0u + 0x4E8u); } catch { }
                Console.Error.WriteLine(
                    $"FLAGLOG set-in r0=0x{r0:X8} r1=0x{r1:X8} lr=0x{lr:X8} flag=0x{before:X8} cb[0x4E8]=0x{callback:X8}");
                setBit(ctx);
                Console.Error.WriteLine($"FLAGLOG set-out flag 0x{before:X8}->0x{Flag():X8}");
            };
            var resetBit = RecompiledFuncs.ARM9.Funcs.Original.FUN_020098A4;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020098A4 = ctx =>
            {
                uint before = Flag();
                resetBit(ctx);
                Console.Error.WriteLine($"FLAGLOG reset r0=0x{ctx.R0:X8} flag 0x{before:X8}->0x{Flag():X8}");
            };
            Console.Error.WriteLine("FLAGLOG installed");
        }

        if (Environment.GetEnvironmentVariable("MM3_INITPROBE") == "1")
        {
            // Diagnostic (2026-11-22): watch the display-init chain's first step and its return context. The chain
            // FUN_02000BC4 returns r0=0x80 right after FUN_02024D4C instead of continuing to FUN_020CC1A4; log SP/LR
            // around that call to see whether the caller's frame is being popped or LR corrupted.
            var step1 = RecompiledFuncs.ARM9.Funcs.Original.FUN_02024D4C;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024D4C = ctx =>
            {
                Console.Error.WriteLine(
                    $"INITPROBE step1-in  sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8}");
                step1(ctx);
                Console.Error.WriteLine(
                    $"INITPROBE step1-out sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} unw={LibRecomp.ARM9.Recomp.IsUnwinding}");
            };
            Console.Error.WriteLine("INITPROBE installed on FUN_02024D4C");
        }

        if (Environment.GetEnvironmentVariable("MM3_INITCHAIN") == "1")
        {
            // Diagnostic (2026-11-22): the display-init chain FUN_02000BC4 must reach its infinite draw loop at
            // 0x02000CB8 without a guest task switch unwinding its C# frames. INITGUARD protects each function body
            // but not the gaps *between* calls - the chain dies after FUN_02024D4C returns. Hold NoParkDepth from
            // that first step until the draw loop is entered, then release it (installed AFTER INITGUARD so it wins).
            var firstStep = RecompiledFuncs.ARM9.Funcs.Original.FUN_02024D4C;
            int chainLog = 0;
            bool held = false;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024D4C = ctx =>
            {
                if (!held)
                {
                    held = true;
                    NTRModern.SystemClockHelpers.BeginNoPark();
                    if (chainLog++ < 4)
                    {
                        Console.Error.WriteLine("INITCHAIN held at FUN_02024D4C");
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_INITPROBE") == "1")
                {
                    Console.Error.WriteLine($"INITPROBE step1-in  sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8}");
                }

                firstStep(ctx);
                if (Environment.GetEnvironmentVariable("MM3_INITPROBE") == "1")
                {
                    Console.Error.WriteLine(
                        $"INITPROBE step1-out sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} unw={LibRecomp.ARM9.Recomp.IsUnwinding}");
                }
            };

            var drawEntry = RecompiledFuncs.ARM9.Funcs.Original.FUN_020249A8;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020249A8 = ctx =>
            {
                if (held)
                {
                    held = false;
                    NTRModern.SystemClockHelpers.EndNoPark();
                    Console.Error.WriteLine("INITCHAIN released at FUN_020249A8 (draw loop reached)");
                }

                drawEntry(ctx);
            };
            Console.Error.WriteLine("INITCHAIN installed");
        }

        int s_autoloadLog = 0;
        var s_autoloadGuard = new int[1];
        if (Environment.GetEnvironmentVariable("MM3_AUTOLOADGUARD") == "1")
        {
            // Experiment (MM3_AUTOLOADGUARD): the SDK autoload copier (FUN_020009FC) walks a descriptor table whose
            // entries live in BSS. In the port those entries are still zero, so the loop runs with (dest=0, len=0)
            // and the "zero-fill" half writes wherever the leftovers point - it lands on ARM9 DTCM 0x027E0014, wiping
            // the value the ARM7 boot stub just stored there (PC_REPORT §945.11). Skip when the entry is empty.
            var autoload = RecompiledFuncs.ARM9.Funcs.Original.FUN_020009FC;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020009FC = ctx =>
            {
                // The table head lives at 0x02000B88: [start, end, source]. Its entries (start..end) are the ones
                // that must be non-empty; when they are still zero the copier has nothing to do and must not run its
                // zero-fill half (that is what lands on DTCM).
                // FUN_020009FC loads its own table head from 0x02000B88 at entry, so the check has to be made on
                // the state *before* the call: the entries (between the list start and end) must contain a real
                // (dest,len) pair. While they are all zero the zero-fill half wanders into DTCM (§945.11).
                if (s_autoloadLog < 2)
                {
                    Console.Error.WriteLine(
                        $"AUTOLOADGUARD ctx r1=0x{ctx.R1:X8} r3(src)=0x{ctx.R3:X8} "
                        + $"head=[0x02000B88]=0x{LibRecomp.ARM9.Recomp.Peek32(0x02000B88u):X8} "
                        + $"mem0=0x{LibRecomp.ARM9.Recomp.Peek32(0x021139C0u):X8} "
                        + $"srcmem=0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R3 & ~3u):X8}");
                }

                uint listStart = LibRecomp.ARM9.Recomp.Peek32(0x02000B88u);
                uint listEnd = LibRecomp.ARM9.Recomp.Peek32(0x02000B8Cu);
                uint entry = listStart is >= 0x02000000u and < 0x02400000u
                    ? LibRecomp.ARM9.Recomp.Peek32(listStart)
                    : 0u;
                if (s_autoloadLog++ < 4)
                {
                    Console.Error.WriteLine(
                        $"AUTOLOADGUARD peek start=0x{listStart:X8} end=0x{listEnd:X8} entry0=0x{entry:X8}");
                }

                if (s_autoloadLog < 2)
                {
                    for (int i = 0; i < 6; i++)
                    {
                        uint a = listStart + (uint)(i * 12);
                        Console.Error.WriteLine(
                            $"AUTOLOADGUARD entry[{i}] @0x{a:X8} dest=0x{LibRecomp.ARM9.Recomp.Peek32(a):X8} "
                            + $"len=0x{LibRecomp.ARM9.Recomp.Peek32(a + 4):X8} bss=0x{LibRecomp.ARM9.Recomp.Peek32(a + 8):X8}");
                    }
                }

                // Experiment (MM3_AUTOLOADSKIPDTCM): the reference's ARM9 never writes 0x027E0014 (watch shows only
                // ARM7 there, PC_REPORT §944.11), so skip the DTCM entry the port's table carries. That leaves the
                // ARM7 boot stub's 0x800A2201 in place, which is what the decompressor expects as its source.
                if (!ListEntriesSane(listStart, listEnd))
                {
                    Console.Error.WriteLine($"AUTOLOADGUARD skip start=0x{listStart:X8} end=0x{listEnd:X8}");
                    return;
                }

                autoload(ctx);
                if (s_autoloadLog++ < 3)
                {
                    Console.Error.WriteLine(
                        $"AUTOLOADGUARD after: [0x027E0000]=0x{LibRecomp.ARM9.Recomp.Peek32(0x027E0000u):X8} "
                        + $"[0x027E0014]=0x{LibRecomp.ARM9.Recomp.Peek32(0x027E0014u):X8} "
                        + $"[0x01FF8000]=0x{LibRecomp.ARM9.Recomp.Peek32(0x01FF8000u):X8}");
                }
            };
            Console.Error.WriteLine("AUTOLOADGUARD installed on FUN_020009FC");
        }

        static bool ListEntryTargetsDtcm(uint entryAddress)
        {
            uint dest = LibRecomp.ARM9.Recomp.Peek32(entryAddress);
            return dest is >= 0x027E0000u and < 0x02800000u;
        }

        static bool ListEntriesSane(uint start, uint end)
        {
            if (start is < 0x02000000u or >= 0x02400000u || end <= start)
            {
                return false;
            }

            for (uint a = start; a + 12 <= end && a < 0x02400000u; a += 12)
            {
                uint dest = LibRecomp.ARM9.Recomp.Peek32(a);
                uint len = LibRecomp.ARM9.Recomp.Peek32(a + 4);
                uint bss = LibRecomp.ARM9.Recomp.Peek32(a + 8);
                bool destOk = dest is >= 0x02000000u and < 0x02400000u
                    or >= 0x01FF8000u and < 0x02000000u
                    or >= 0x027E0000u and < 0x02800000u
                    or >= 0x06000000u and < 0x07000000u;
                if (!destOk || len > 0x400000u || bss > 0x400000u)
                {
                    Console.Error.WriteLine(
                        $"AUTOLOADGUARD bad entry dest=0x{dest:X8} len=0x{len:X8} bss=0x{bss:X8} at 0x{a:X8}");
                    return false;
                }
            }

            return true;
        }

        int s_dispatchLog = 0;
        if (Environment.GetEnvironmentVariable("MM3_TBPROBE") == "1")
        {
            var f = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200602C;
            int[] n = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200602C = ctx =>
            {
                if (n[0]++ < 6)
                {
                    Console.Error.WriteLine($"TB r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r4=0x{ctx.R4:X8}");
                }

                f(ctx);
            };
        }

        // MM3_IEPROBE: does the ARM9 reach the boot-time "enable interrupts" path?
        // Reference emulator shows IME=1 written from FUN_02024EFC (called at 0x02024DC0
        // inside FUN_02024D4C) on frame 29 (PC_REPORT §622).
        if (Environment.GetEnvironmentVariable("MM3_IEPROBE") == "1")
        {
            var fD4C = RecompiledFuncs.ARM9.Funcs.Original.FUN_02024D4C;
            int[] nD4C = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024D4C = ctx =>
            {
                if (nD4C[0]++ < 4)
                {
                    Console.Error.WriteLine($"IED4C n={nD4C[0]} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} sp=0x{ctx.R13:X8}");
                }

                fD4C(ctx);
            };

            var fEFC = RecompiledFuncs.ARM9.Funcs.Original.FUN_02024EFC;
            int[] nEFC = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024EFC = ctx =>
            {
                if (nEFC[0]++ < 8)
                {
                    Console.Error.WriteLine($"IEEFC n={nEFC[0]} lr=0x{ctx.R14:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8}");
                }

                fEFC(ctx);
            };
        }

        // MM3_WAITPROBE: the wait helper FUN_02008760 (0x02008762 = ldrh/tst/bne) and the
        // routine that clears the flag in the reference (FUN_020081AC contains 0x020082C0).
        if (Environment.GetEnvironmentVariable("MM3_WAITPROBE") == "1")
        {
            var fWait = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008760;
            int[] nWait = [0, 0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008760 = ctx =>
            {
                nWait[0]++;
                if (nWait[0] <= 6)
                {
                    Console.Error.WriteLine($"WAITin n={nWait[0]} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} lr=0x{ctx.R14:X8}");
                }

                fWait(ctx);
                nWait[1]++;
                if (nWait[1] <= 6)
                {
                    Console.Error.WriteLine($"WAITout n={nWait[1]}");
                }
            };

            var fClr = RecompiledFuncs.ARM9.Funcs.Original.FUN_020081AC;
            int[] nClr = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020081AC = ctx =>
            {
                if (nClr[0]++ < 6)
                {
                    Console.Error.WriteLine($"CLR n={nClr[0]} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} cpsr=0x{ctx.CPSR:X8}");
                }

                fClr(ctx);
            };
        }

        // MM3_IPCPROBE: ARM7 IPC receive path (reference: receives 0x4106 -> replies 0x4006
        // from FUN_037FEC78; dispatch index = (msg>>5)&0x1F through table 0x03805690).
        if (Environment.GetEnvironmentVariable("MM3_IPCPROBE") == "1")
        {
            var fRx = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FECBC;
            int[] nRx = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FECBC = ctx =>
            {
                if (nRx[0]++ < 12)
                {
                    Console.Error.WriteLine($"RX n={nRx[0]} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} lr=0x{ctx.R14:X8}");
                }

                fRx(ctx);
            };

            var fDisp = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FB9A0;
            int[] nDisp = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FB9A0 = ctx =>
            {
                if (nDisp[0]++ < 12)
                {
                    Console.Error.WriteLine($"DISP n={nDisp[0]} r0=0x{ctx.R0:X8} msgId=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} handler=0x{ctx.R3:X8} lr=0x{ctx.R14:X8}");
                }

                fDisp(ctx);
            };

            var fSend = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FEC78;
            int[] nSend = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FEC78 = ctx =>
            {
                if (nSend[0]++ < 12)
                {
                    Console.Error.WriteLine($"SEND7 n={nSend[0]} val=0x{ctx.R0:X8} lr=0x{ctx.R14:X8}");
                }

                fSend(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_A7FC430") == "1")
        {
            // Diagnostic: the 0x2968 unwind is produced by FUN_037FC430's `pop {r3-r7,lr}` + `bx lr`
            // (PC_REPORT §766). Print entry/exit SP and LR so the frame imbalance can be seen directly.
            var fc430 = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FC430;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FC430 = ctx =>
            {
                int k = ++n[0];
                if (k <= 40)
                {
                    Console.Error.WriteLine($"FC430 in  n={k} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} cpsr=0x{ctx.CPSR:X8}");
                }

                fc430(ctx);
                if (k <= 40)
                {
                    Console.Error.WriteLine($"FC430 out n={k} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} unwinding={LibRecomp.ARM7.Recomp.IsUnwinding}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_TIMERPROBE") == "1")
        {
            // Diagnostic: the ARM7 timer dispatch (FUN_037FDF14) compares its r0/r1 against the head node's
            // deadline fields ([+0xC] low, [+0x10] high) before calling the node callback at [+0]. Print the
            // head node and the comparison inputs so "not due" and "wrong callback" can be told apart.
            var timer = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FDF14;
            int[] n = [0];
            uint[] seen = new uint[1];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FDF14 = ctx =>
            {
                int k = ++n[0];
                uint head = 0, cb = 0, low = 0, high = 0;
                try
                {
                    head = LibRecomp.ARM7.Recomp.Peek32(0x03805638);
                    if (head != 0)
                    {
                        cb = LibRecomp.ARM7.Recomp.Peek32(head);
                        low = LibRecomp.ARM7.Recomp.Peek32(head + 0x1C);
                        high = LibRecomp.ARM7.Recomp.Peek32(head + 0x20);
                    }
                }
                catch (Exception)
                {
                }

                bool changed = seen[0] != head;
                seen[0] = head;
                if (k <= 40 || changed)
                {
                    Console.Error.WriteLine(
                        $"TIMER n={k} t=({ctx.R0:X8},{ctx.R1:X8}) head=0x{head:X8} cb=0x{cb:X8} low=0x{low:X8} high=0x{high:X8} p1c=0x{LibRecomp.ARM7.Recomp.Peek32(head + 0x1C):X8} p20=0x{LibRecomp.ARM7.Recomp.Peek32(head + 0x20):X8} p24=0x{LibRecomp.ARM7.Recomp.Peek32(head + 0x24):X8} p28=0x{LibRecomp.ARM7.Recomp.Peek32(head + 0x28):X8}");
                }

                timer(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_TIMERPROBE") == "1")
        {
            var create = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FDE0C;
            int[] created = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FDE0C = ctx =>
            {
                int k = ++created[0];
                if (k <= 10 || (k % 200) == 0)
                {
                    Console.Error.WriteLine($"TIMERCREATE n={k} node=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8}");
                }

                create(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_TIMERPROBE") == "1")
        {
            // The timer insert sorts by the tick this returns; print the value so it can be compared
            // with the reference emulator (probe its return site 0x037FDCAC).
            var tick = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FDADC;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FDADC = ctx =>
            {
                tick(ctx);
                int k = ++n[0];
                if (k <= 24 || (k % 500) == 0)
                {
                    Console.Error.WriteLine($"TIMERTICK n={k} r0=0x{ctx.R0:X8}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_VECPROBE") is { Length: > 0 } vecText
            && uint.TryParse(vecText, System.Globalization.NumberStyles.HexNumber, null, out uint vecIndex))
        {
            var bd = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FEBD0;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FEBD0 = ctx =>
            {
                if (ctx.R0 != vecIndex)
                {
                    bd(ctx);
                    return;
                }

                int k = ++n[0];
                if (k <= 6)
                {
                    Console.Error.WriteLine($"VEC in n={k} idx=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} lr=0x{ctx.R14:X8}");
                }

                bd(ctx);
                if (k <= 6)
                {
                    Console.Error.WriteLine($"VEC out n={k} r0=0x{ctx.R0:X8} unwinding={LibRecomp.ARM7.Recomp.IsUnwinding}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_SELLOG") == "1")
        {
            // Diagnostics: print the ready-list walk performed by the guest task selector (PC_REPORT §836).
            var sel = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FC95C;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FC95C = ctx =>
            {
                int hit = ++n[0];
                bool log = hit <= 12 || (hit % 200) == 0;
                if (log)
                {
                    var chain = new System.Text.StringBuilder();
                    uint node = LibRecomp.ARM7.Recomp.Peek32(0x038053C0);
                    for (int i = 0; i < 8 && node != 0; i++)
                    {
                        uint state = LibRecomp.ARM7.Recomp.Peek32(node + 0x48);
                        chain.Append($" {node:X8}(s={state})");
                        node = LibRecomp.ARM7.Recomp.Peek32(node + 0x4C);
                    }

                    Console.Error.WriteLine($"SEL n={hit} cyc={LibRecomp.ARM7.Recomp.Peek32(0x03805628)} chain:{chain}");
                }

                sel(ctx);
                if (log) Console.Error.WriteLine($"SEL n={hit} -> 0x{ctx.R0:X8}");
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_RECVLOG") == "1")
        {
            // Diagnostics: trace every message-queue receive for the boot queue, so the "block -> register -> post ->
            // wake -> consume" cycle can be counted directly (PC_REPORT §826).
            var recv = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCD2C;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCD2C = ctx =>
            {
                uint queue = ctx.R0;
                uint blocking = ctx.R2;
                bool log = queue == 0x03805758u && ++n[0] <= 24;
                if (log) Console.Error.WriteLine($"RECV in  n={n[0]} queue=0x{queue:X8} blocking={blocking} sp=0x{ctx.R13:X8}");
                recv(ctx);
                if (log) Console.Error.WriteLine($"RECV out n={n[0]} r0=0x{ctx.R0:X8} unwind={LibRecomp.ARM7.Recomp.IsUnwinding}");
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_PARKDUMPALL") == "1")
        {
            // Diagnostics only: print where every parked activation stopped, once both CPUs are idle.
            var t = new System.Threading.Timer(_ =>
            {
                try
                {
                    LibRecomp.ARM9.Recomp.DumpParked("arm9");
                    LibRecomp.ARM7.Recomp.DumpParked("arm7");
                }
                catch
                {
                    // diagnostics must never disturb the run
                }
            }, null, 3500, 100000);
        }

        // MM3_DISPATCHPROBE: the ARM9 IPC/system-call dispatcher FUN_0200877C polls state bits of [r4]
        // and the CPU mode (PC_REPORT §652). Log the pointers it works on.
        // MM3_MODEPROBE: FUN_020049E8 is the "get CPU mode" helper called from the dispatcher at 0x02008792.
        // It is counted by NoteEntry even when its caller is entered through TryResumeAt, so hook the callee and read
        // the caller's state pointer from the callee-saved registers (PC_REPORT §653/§654).
        // MM3_INITPROBE: FUN_02008478 stores the caller's r2 as the array base and writes a constant into every
        // 8-byte entry; landing on 0x02115CBA means that base is misaligned (PC_REPORT §666).
        if (Environment.GetEnvironmentVariable("MM3_INITPROBE") == "1")
        {
            var fInit = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008478;
            int[] nI = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008478 = ctx =>
            {
                if (nI[0]++ < 8)
                {
                    Console.Error.WriteLine($"INIT n={nI[0]} lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8}");
                }

                fInit(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_MODEPROBE") == "1")
        {
            var fMode = RecompiledFuncs.ARM9.Funcs.Original.FUN_020049E8;
            int[] nM = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020049E8 = ctx =>
            {
                if (nM[0]++ < 12)
                {
                    Console.Error.WriteLine($"MODE n={nM[0]} lr=0x{ctx.R14:X8} r4=0x{ctx.R4:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8} r7=0x{ctx.R7:X8} sp=0x{ctx.R13:X8}");
                }

                fMode(ctx);
                if (nM[0] <= 12)
                {
                    Console.Error.WriteLine($"MODEret n={nM[0]} r0=0x{ctx.R0:X8} cpsr=0x{ctx.CPSR:X8}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_DISPATCHPROBE") == "1")
        {
            var fDisp2 = RecompiledFuncs.ARM9.Funcs.Original.FUN_0200877C;
            int[] nD = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200877C = ctx =>
            {
                if (nD[0]++ < 20)
                {
                    Console.Error.WriteLine($"DISPATCH n={nD[0]} lr=0x{ctx.R14:X8} r4=0x{ctx.R4:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8} r7=0x{ctx.R7:X8}");
                }

                fDisp2(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_POLLPROBE") == "1")
        {
            var f = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008810;
            int[] n = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008810 = ctx =>
            {
                if (n[0]++ < 8)
                {
                    Console.Error.WriteLine($"POLL r4=0x{ctx.R4:X8} r2=0x{ctx.R2:X8} r1=0x{ctx.R1:X8} r5=0x{ctx.R5:X8}");
                }

                f(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_LCXPROBE") == "1")
        {
            var f = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCC4C;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCC4C = ctx =>
            {
                if (seen[0]++ < 2)
                {
                    Console.Error.WriteLine($"LCX in r0=0x{ctx.R0:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(4))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                f(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_CSLOG") == "1")
        {
            var ent = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FE740;
            var ext = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FE74C;
            int[] n = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FE740 = ctx =>
            {
                if (n[0]++ < 40) Console.Error.WriteLine("CS E");
                ent(ctx);
            };
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FE74C = ctx =>
            {
                if (n[0]++ < 40) Console.Error.WriteLine("CS X");
                ext(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_VENPROBE") == "1")
        {
            var v = RecompiledFuncs.ARM7.Funcs.Original.FUN_037F82E0;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F82E0 = ctx =>
            {
                if (seen[0]++ < 2)
                {
                    Console.Error.WriteLine($"VEN in r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(5))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                v(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_BCA4PROBE") == "1")
        {
            var f = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FBCA4;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FBCA4 = ctx =>
            {
                int n = ++seen[0];
                uint a1 = 0, d0 = 0;
                try { a1 = LibRecomp.ARM7.Recomp.Peek32(0x03805334); d0 = LibRecomp.ARM7.Recomp.Peek32(0x0380520C); } catch { }
                f(ctx);
                uint a1b = 0, d0b = 0;
                try { a1b = LibRecomp.ARM7.Recomp.Peek32(0x03805334); d0b = LibRecomp.ARM7.Recomp.Peek32(0x0380520C); } catch { }
                if (n <= 6)
                {
                    Console.Error.WriteLine($"BCA4 #{n} A1 {a1:X8}->{a1b:X8}  D0 {d0:X8}->{d0b:X8}  r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_BC30PROBE") == "1")
        {
            var f = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FBC30;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FBC30 = ctx =>
            {
                int n = ++seen[0];
                string before = "?";
                try { before = $"0x{LibRecomp.ARM7.Recomp.Peek32(0x03805328):X8}"; } catch { }
                f(ctx);
                string after = "?";
                try { after = $"0x{LibRecomp.ARM7.Recomp.Peek32(0x03805328):X8}"; } catch { }
                if (n <= 8)
                {
                    Console.Error.WriteLine($"BC30 #{n} A0_before={before} A0_after={after} sp=0x{ctx.R13:X8}");
                }
            };
        }


        if (Environment.GetEnvironmentVariable("MM3_RXPROBE") == "1")
        {
            var rx = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FECBC;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FECBC = ctx =>
            {
                if (seen[0]++ < 6)
                {
                    Console.Error.WriteLine($"RXPROBE in#{seen[0]} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} r4=0x{ctx.R4:X8} cpsr=0x{ctx.CPSR:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(3))
                    {
                        Console.Error.WriteLine("    via " + line.Trim());
                    }
                }

                rx(ctx);
                if (seen[0] <= 6)
                {
                    Console.Error.WriteLine($"RXPROBE out#{seen[0]} sp=0x{ctx.R13:X8} r3=0x{ctx.R3:X8}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_RETLOG") == "1")
        {
            var boot = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000BC4;
            int[] bootIn = [0], bootOut = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000BC4 = ctx =>
            {
                bootIn[0]++;
                boot(ctx);
                bootOut[0]++;
                Console.Error.WriteLine($"RETLOG FUN_02000BC4 in={bootIn[0]} out={bootOut[0]}");
            };

            var card = RecompiledFuncs.ARM9.Funcs.Original.FUN_02024D4C;
            int[] cardIn = [0], cardOut = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02024D4C = ctx =>
            {
                cardIn[0]++;
                card(ctx);
                cardOut[0]++;
                if (cardOut[0] <= 3 || (cardOut[0] % 50) == 0)
                {
                    Console.Error.WriteLine($"RETLOG FUN_02024D4C in={cardIn[0]} out={cardOut[0]}");
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_HALTBLOCK") == "1")
        {
            var halt = RecompiledFuncs.ARM9.Funcs.Original.FUN_02004C7C;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004C7C = ctx =>
            {
                if (seen[0]++ < 3)
                {
                    uint block = ctx.R4;
                    string fields = string.Empty;
                    try
                    {
                        fields = $" state=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x64):X8} savedPc=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x40):X8} sp=0x{LibRecomp.ARM9.Recomp.Peek32(block + 0x38):X8}";
                    }
                    catch (Exception)
                    {
                    }

                    Console.Error.WriteLine($"HALTBLOCK r4=0x{block:X8} r0=0x{ctx.R0:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}{fields}");
                }

                halt(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_CREATELOG") == "1")
        {
            var create = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003614;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003614 = ctx =>
            {
                if (seen[0]++ < 6)
                {
                    Console.Error.WriteLine($"CREATE r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} lr=0x{ctx.R14:X8}");
                    for (uint off = 0x00; off <= 0x4Cu; off += 4)
                    {
                        try
                        {
                            Console.Error.WriteLine($"    mgr+0x{off:X2} = 0x{LibRecomp.ARM9.Recomp.Peek32(ctx.R1 + off):X8}");
                        }
                        catch (Exception)
                        {
                        }
                    }
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(4))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                create(ctx);
                if (seen[0] <= 1)
                {
                    uint blk = 0x02113B70u;
                    for (uint off = 0x00; off <= 0x48u; off += 4)
                    {
                        try
                        {
                            Console.Error.WriteLine($"    A+0x{off:X2} = 0x{LibRecomp.ARM9.Recomp.Peek32(blk + off):X8}");
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_EXITSTACK") == "1")
        {
            var exit = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003328;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003328 = ctx =>
            {
                if (seen[0]++ < 2)
                {
                    Console.Error.WriteLine($"EXIT-IN r0=0x{ctx.R0:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                exit(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_HALTSTACK") == "1")
        {
            var halt = RecompiledFuncs.ARM9.Funcs.Original.FUN_02004C98;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004C98 = ctx =>
            {
                if (seen[0]++ < 2)
                {
                    Console.Error.WriteLine($"HALT-IN r0=0x{ctx.R0:X8} r14=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(8))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                halt(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_REGLOG") == "1")
        {
            var reg = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FF6F4;
            int[] seen = [0];
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FF6F4 = ctx =>
            {
                if (seen[0]++ < 12)
                {
                    Console.Error.WriteLine($"REG-IN r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} sp=0x{ctx.R13:X8}");
                }

                reg(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_COPYLOG") == "1")
        {
            var copy = RecompiledFuncs.ARM9.Funcs.Original.FUN_02008130;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02008130 = ctx =>
            {
                if (seen[0]++ < 3)
                {
                    Console.Error.WriteLine($"COPY-IN r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r14=0x{ctx.R14:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(5))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                copy(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_IRQENLOG") == "1")
        {
            var en = RecompiledFuncs.ARM9.Funcs.Original.FUN_02002C20;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02002C20 = ctx =>
            {
                if (seen[0]++ < 4)
                {
                    Console.Error.WriteLine($"IRQEN-IN lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} r13=0x{ctx.R13:X8}");
                }

                en(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_SLEEPLOG") == "1")
        {
            var sleep = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003460;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003460 = ctx =>
            {
                Console.Error.WriteLine($"SLEEP-IN r0=0x{ctx.R0:X8} r14=0x{ctx.R14:X8}");
                foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
                {
                    Console.Error.WriteLine("    at " + line.Trim());
                }

                sleep(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_SCHEDLOG") == "1")
        {
            var sched = RecompiledFuncs.ARM9.Funcs.Original.FUN_02003328;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003328 = ctx =>
            {
                Console.Error.WriteLine($"SCHED-IN r14=0x{ctx.R14:X8} r13=0x{ctx.R13:X8}");
                foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
                {
                    Console.Error.WriteLine("    at " + line.Trim());
                }

                sched(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_STUBLOG") == "1")
        {
            var stub = RecompiledFuncs.ARM9.Funcs.Original.FUN_02002B00;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02002B00 = ctx =>
            {
                if (seen[0]++ < 200 && ctx.R14 != 0x01FF92C0u)
                {
                    Console.Error.WriteLine($"STUB-IN r14=0x{ctx.R14:X8} r13=0x{ctx.R13:X8} r0=0x{ctx.R0:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                stub(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_WFISTACK") == "1")
        {
            var wfi = RecompiledFuncs.ARM9.Funcs.Original.FUN_02004CA4;
            int[] seen = [0];
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004CA4 = ctx =>
            {
                if (seen[0]++ < 3)
                {
                    Console.Error.WriteLine($"WFISTACK r14=0x{ctx.R14:X8} r13=0x{ctx.R13:X8}");
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(8))
                    {
                        Console.Error.WriteLine("    at " + line.Trim());
                    }
                }

                wfi(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_FASTLZ") == "1")
        {
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000950 = LibRecomp.ARM9.Recomp.FastLzBackward;
        }

        if (Environment.GetEnvironmentVariable("MM3_BOOTRET") == "1")
        {
            var boot = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000BC4;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000BC4 = ctx =>
            {
                boot(ctx);
                Console.Error.WriteLine($"BOOTRET r14=0x{ctx.R14:X8} unwinding={LibRecomp.ARM9.Recomp.IsUnwindingNow}");
                foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(10))
                {
                    Console.Error.WriteLine("    via " + line.Trim());
                }
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_TRACE_LOOKUPS") == "1")
        {
            var boot = RecompiledFuncs.ARM9.Funcs.Original.FUN_02000BC4;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02000BC4 = ctx =>
            {
                LibRecomp.ARM9.Recomp.SetLookupTrace(true);
                boot(ctx);
                LibRecomp.ARM9.Recomp.SetLookupTrace(false);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_TRACE_THREAD") is { Length: > 0 } traceText
            && uint.TryParse(traceText, System.Globalization.NumberStyles.HexNumber, null, out uint traceBlock))
        {
            LibRecomp.ARM9.Recomp.SetThreadTrace(traceBlock);
        }

        int s_wfiCount = 0;
        if (Environment.GetEnvironmentVariable("MM3_WFILOG") == "1")
        {
            var wfi = RecompiledFuncs.ARM9.Funcs.Original.FUN_02004CA4;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004CA4 = ctx =>
            {
                if (s_wfiCount++ < 10)
                {
                    Console.Error.WriteLine($"WFI-IN cpsr=0x{ctx.CPSR:X8} r13=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                }

                wfi(ctx);
            };
        }


        if (Environment.GetEnvironmentVariable("MM3_WAKE") == "1")
        {
            NTRModern.ARM9.CP15.WakeShim = LibRecomp.ARM9.Recomp.WakeParked;
        }

        if (Environment.GetEnvironmentVariable("MM3_NOSLEEP") == "1")
        {
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003460 = _ => { };
        }

        if (Environment.GetEnvironmentVariable("MM3_FORCEARM1") == "1")
        {
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_03801D90 = ctx =>
            {
                ctx.R0 = 1u;
                ctx.R14 = 0x03801D97u;
                RecompiledFuncs.ARM7.Funcs.FUN_03801A80(ctx);
            };
        }

        int s_postLog = 0;
        if (Environment.GetEnvironmentVariable("MM3_DISPATCHLOG") == "1")
        {
            var dispatcher = RecompiledFuncs.ARM7.Funcs.Original.FUN_027E0350;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_027E0350 = ctx =>
            {
                if (s_dispatchLog++ < 40)
                {
                    Console.Error.WriteLine($"DISPATCH r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} lr=0x{ctx.R14:X8}");
                }

                dispatcher(ctx);
            };
        }

        // The ARM9's own context save (0x020036F8, called from its scheduler at 0x02003152 with the thread block in
        // r0) must be hooked exactly like the ARM7's: without it every ARM9 thread switch had no saved context and
        // parked its host thread unrecoverably (PC_REPORT §119/§120).
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8 =
            ctx => LibRecomp.ARM9.Recomp.SaveContext(ctx, RecompiledFuncs.ARM9.Funcs.Original.FUN_020036F8);
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003744 =
            ctx => LibRecomp.ARM9.Recomp.RestoreContext(ctx, RecompiledFuncs.ARM9.Funcs.Original.FUN_02003744);

        if (Environment.GetEnvironmentVariable("MM3_CTXSEP") == "1")
        {
            // Phase 1 verification (PC_REPORT §1067): log every save/restore so it is visible (a) that the guest's
            // saved-PC slot (+0x40) holds a host token, and (b) that the owning activation can be found from the
            // context block alone via the new reverse map. Bookkeeping only - behaviour is unchanged.
            // Wrap whatever patch is already installed (SaveContext) instead of Original, otherwise this diagnostic
            // would bypass the very logic it is meant to observe (PC_REPORT §1068.3).
            var saveCtx = RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8 = ctx =>
            {
                uint block = ctx.R0;
                saveCtx(ctx);
                uint savedPc = LibRecomp.ARM9.Recomp.Peek32(block + 0x40u);
                bool found = LibRecomp.ARM9.Recomp.TryFindActivation(block, out _);
                int ctxLogLocal = ++ctxSepLog;
                if (ctxLogLocal <= 20)
                {
                    Console.Error.WriteLine(
                        $"CTXSEP save block=0x{block:X8} +0x40=0x{savedPc:X8} hostToken={(savedPc >= 0xEE000000u && savedPc < 0xEE010000u)} "
                        + $"activationFoundFromBlock={found}");
                }
            };
            var restoreCtx = RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003744;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_02003744 = ctx =>
            {
                uint block = ctx.R0;
                bool found = LibRecomp.ARM9.Recomp.TryFindActivation(block, out _);
                if (ctxSepLog++ <= 20)
                {
                    Console.Error.WriteLine($"CTXSEP restore block=0x{block:X8} activationFoundFromBlock={found}");
                }

                restoreCtx(ctx);
            };
            Console.Error.WriteLine("CTXSEP installed (bookkeeping only)");
        }


        RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCC4C =
            ctx => LibRecomp.ARM7.Recomp.RestoreContext(ctx, RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCC4C);

        // Diagnostic bridge (opt-in, MM3_BOOT_BRIDGE=1): the ARM7's main (0x037F81C8) runs the module registry
        // (0x03801884, sets bits 6/9/4/8 of 0x02FFFF8C) right after FUN_027E0ED4 returns, but that step is the one
        // our resume machinery keeps missing (§74). Run it once where main would, so the rest of the boot can be
        // investigated without the registry gate in the way.
        // Enabled by default: the ARM7's own init chain never reaches this step in the port (the SDK switches
        // threads on the way, which unwinds the host frames), and without it the module registry stays at 0x37CA0
        // instead of the reference's 0x37FF0 (PC_REPORT §1041.1). It calls the game's real registry routine - nothing
        // is fabricated. MM3_NOBRIDGE=1 turns it off to compare.
        if (Environment.GetEnvironmentVariable("MM3_BOOT_BRIDGE") != "0"
            && Environment.GetEnvironmentVariable("MM3_NOBRIDGE") != "1")
        {
            bool registered = false;
            Console.Error.WriteLine("BOOT BRIDGE installed on FUN_037F8304");
            var moduleStep = RecompiledFuncs.ARM7.Funcs.Original.FUN_037F8304;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F8304 = ctx =>
            {
                Console.Error.WriteLine("BOOT BRIDGE entered");
                moduleStep(ctx);
                Console.Error.WriteLine("BOOT BRIDGE after moduleStep");
                if (!registered)
                {
                    registered = true;
                    Console.Error.WriteLine("BOOT BRIDGE: running the module registry (FUN_03801884)");
                    // The registry function ends with `ldmia sp!,{r3}; bx r3` - it pops its return address from the
                    // stack it pushed on entry. Reusing the caller's ctx here made r3 = 0x00450058 (garbage), which
                    // poisoned ARM7's unwind state and killed the display-init chain (2026-11-22 backtrace). Give it
                    // its own register file and SVC stack so its push/pop are balanced, like MM3_CALLMODS does.
                    var registryCtx = new LibRecomp.RecompContext(NTRModern.Processor.ARM7)
                    {
                        R0 = 2u,
                        R13 = 0x0380FF00u,
                        R14 = 0x037F8256u,
                    };
                    RecompiledFuncs.ARM7.Funcs.FUN_03801884(registryCtx);
                }
            };
        }

        int s_queueLogCount = 0;
        if (Environment.GetEnvironmentVariable("MM3_QLOG2") == "1")
        {
            var post = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCCA0;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCCA0 = ctx =>
            {
                if (s_postLog++ < 200)
                {
                    static uint At(uint address) => LibRecomp.ARM7.Recomp.Peek32(address);
                    uint q = ctx.R0;
                    string waiters = q is >= 0x02000000u and < 0x04000000u
                        ? $" w8=0x{At(q + 0x08):X8} wc=0x{At(q + 0x0C):X8} count=0x{At(q + 0x1C):X8}"
                        : " w8=?";
                    Console.Error.WriteLine($"POST queue=0x{q:X8} value=0x{ctx.R1:X8} flags=0x{ctx.R2:X8}{waiters}");
                }

                post(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_QLOG") == "1")
        {
            var receive = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCD2C;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCD2C = ctx =>
            {
                uint queue = ctx.R0;
                if (s_queueLogCount++ < 40 && queue is >= 0x02000000u and < 0x04000000u)
                {
                    static uint At(uint address) => LibRecomp.ARM7.Recomp.Peek32(address);
                    Console.Error.WriteLine(
                        $"QLOG queue=0x{queue:X8} buf=0x{At(queue + 0x10):X8} size=0x{At(queue + 0x14):X8} " +
                        $"read=0x{At(queue + 0x18):X8} count=0x{At(queue + 0x1C):X8} " +
                        $"w8=0x{At(queue + 0x08):X8} wc=0x{At(queue + 0x0C):X8} " +
                        $"out=0x{ctx.R1:X8} block={ctx.R2:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
                }

                receive(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_LOOPCUR") == "1")
        {
            // Experiment (MM3_LOOPCUR): the SDK keeps "current thread" at [0x038053BC]; the single execution loop knows
            // which task block it actually resumed last. Keep the slot in sync before every scheduler run so the
            // scheduler does not early-return on `r6 == r7` and starve a ready task (PC_REPORT §895).
            var scheduler = RecompiledFuncs.ARM7.Funcs.Original.FUN_037FC430;
            int curLog = 0;
            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FC430 = ctx =>
            {
                uint slot = LibRecomp.ARM7.Recomp.Peek32(0x038053BC);
                uint real = LibRecomp.Boot.LoopCurrentBlock;
                if (real != 0 && slot != real)
                {
                    LibRecomp.ARM7.Recomp.Poke32(0x038053BC, real);
                    if (curLog++ < 12)
                    {
                        Console.Error.WriteLine($"LOOPCUR slot 0x{slot:X8} -> 0x{real:X8}");
                    }
                }

                scheduler(ctx);
            };
        }

        if (Environment.GetEnvironmentVariable("MM3_A9SEL") == "1")
        {
            // Diagnostics: the ARM9 task selector (0x020034F8) walks [0x02113AA8] via +0x68 and accepts +0x64==1.
            // Print the chain it actually visits and what it returned, so "not on the list" can be told apart from
            // "on the list but rejected" (PC_REPORT §911.12).
            var a9sel = RecompiledFuncs.ARM9.Funcs.Original.FUN_020034F8;
            int selLog = 0;
            RecompiledFuncs.ARM9.Funcs.Patches.FUN_020034F8 = ctx =>
            {
                int hit = ++selLog;
                var chain = new System.Text.StringBuilder();
                try
                {
                    uint node = LibRecomp.ARM9.Recomp.Peek32(0x02113AA8);
                    for (int i = 0; i < 6 && node != 0; i++)
                    {
                        chain.Append($" 0x{node:X8}(s={LibRecomp.ARM9.Recomp.Peek32(node + 0x64)})");
                        node = LibRecomp.ARM9.Recomp.Peek32(node + 0x68);
                    }
                }
                catch (NotSupportedException)
                {
                }

                a9sel(ctx);
                if (hit <= 12 || (hit % 200) == 0)
                {
                    Console.Error.WriteLine($"A9SEL n={hit} -> 0x{ctx.R0:X8} chain:{chain}");
                }
            };
        }

        TraceFunctions(Environment.GetEnvironmentVariable("MM3_TRACE_FUNCS"));

        if (!Game.IsROMValid(GameId))
        {
            var error = Game.SelectROM(RomPath, GameId);
            if (error != ROMValidationError.Good)
            {
                Console.Error.WriteLine("The ROM could not be accepted: " + error);
                return 1;
            }
        }

        if (!CreateWindowClass() || !CreateGameWindow())
        {
            return 1;
        }

        _renderer = new FrameRenderer(["VK_KHR_surface", "VK_KHR_win32_surface"], CreateVulkanSurface);
        var margins = new FrameMargins();
        long frames = 0;
        long _lastCycles9 = 0;
        int _lastDumpSec = -1;
        int _lastTaskDumpSec = -1;
        long s_spins = 0, s_handoffs = 0, s_partnerStopped = 0;
        long s_presentCount = 0;
        double s_presentTotalMs = 0;
        long _lastCycles7 = 0;

        Video.FrameFinished += frame =>
        {
            try
            {
                long presentStart = System.Diagnostics.Stopwatch.GetTimestamp();
                _renderer.Submit(frame, ScreenSizing.Even, margins);
                _renderer.Present(_width, _height);
                // MM3_FORCERENDER: also render the headless _output image so TakeScreenshot() sees the same frame the
                // window shows (Present draws to the swapchain image, not to _output which the screenshot reads).
                if (Environment.GetEnvironmentVariable("MM3_FORCERENDER") == "1")
                {
                    _renderer.Render((int)_width, (int)_height);
                }
                if (Environment.GetEnvironmentVariable("MM3_PRESENTTIME") == "1")
                {
                    double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - presentStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    s_presentTotalMs += ms;
                    if (++s_presentCount % 20 == 0)
                    {
                        Console.Error.WriteLine($"PRESENT count={s_presentCount} lastMs={ms:F1} avgMs={s_presentTotalMs / s_presentCount:F1}");
                    }
                }
                frames++;
                if (Environment.GetEnvironmentVariable("MM3_FRAMEHIST") is { Length: > 0 } fhText
                    && int.TryParse(fhText, out int fhMax)
                    && frames <= fhMax)
                {
                    // Reference-parity diagnostic: the emulator samples the ARM9 PC once per frame (MM3_CPU=1), so the
                    // port samples it the same way to line both traces up frame by frame (PC_REPORT §941.13).
                    Console.WriteLine(
                        $"CPU f={frames} pc={NTRModern.DebugState.LastARM9Address:X8}");
                }

                if (frames % 60 == 0)
                {
                    Console.WriteLine($"frame {frames}");
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("renderer: " + e);
                _running = false;
            }
        };

        var settings = new UserSettings("PLAYER", "", Language.English, 0, 1, 1);
        var startedAt = DateTime.UtcNow;
        if (!Game.Start(GameId, Model.DS, settings, message =>
            {
                Console.Error.WriteLine("GAME ERROR: " + message);
                _running = false;
            }))
        {
            return 1;
        }

        Console.WriteLine("running");

        // Stage 3 (MM3_EXECSTACKTEST): self-test of the explicit guest execution-frame stack. Pure in-memory,
        // does not touch guest state; verifies A->B->C yield/switch/resume continuation order.
        if (Environment.GetEnvironmentVariable("MM3_EXECSTACKTEST") == "1")
        {
            Console.Error.WriteLine("EXECSTACK " + LibRecomp.ARM9.Recomp.ExecStackSelfTest());
        }

        // Stage 4 (MM3_EXECDRIVERTEST): self-test of the ExecResult driver protocol (A->B->C yield/switch/resume).
        if (Environment.GetEnvironmentVariable("MM3_EXECDRIVERTEST") == "1")
        {
            Console.Error.WriteLine("EXECDRIVER " + LibRecomp.ARM9.Recomp.ExecDriverSelfTest());
        }

        // Isolated display-pipeline test (MM3_INJECTDISPLAY=<15-bit colour hex>): bypass the entire guest init
        // chain and repeatedly install a minimal solid-colour frame. If the screenshot shows that colour, the
        // renderer/VRAM path is fine and every remaining failure is in the guest chain; if it stays black, the
        // display path itself needs work before any thread/scheduler debugging is meaningful.
        // MM3_DISPMODEVAR: force the guest's display-mode variable at 0x021139C0 so FUN_020017B4 writes a real
        // DISPCNT value instead of the mode-0 default 0x00010000. Diagnostic: if画面 appears, this variable is the
        // missing piece of the display-init chain (PC_REPORT §30).
        string dispModeVar = Environment.GetEnvironmentVariable("MM3_DISPMODEVAR") ?? string.Empty;
        string setDispCnt = Environment.GetEnvironmentVariable("MM3_SETDISPCNT") ?? string.Empty;
        int s_dispModeLog = 0;
        if ((dispModeVar.Length > 0 && ushort.TryParse(dispModeVar, System.Globalization.NumberStyles.HexNumber, null, out ushort dmVar))
            || (setDispCnt.Length > 0 && ushort.TryParse(setDispCnt, System.Globalization.NumberStyles.HexNumber, null, out dmVar)))
        {
            var dmInjector = new System.Threading.Thread(() =>
            {
                while (_running)
                {
                    try
                    {
                        if (dispModeVar.Length > 0)
                        {
                            LibRecomp.ARM9.Recomp.Poke16(0x021139C0u, dmVar);
                            // High halfword 0x021139C2 gates FUN_02001654's display-off branch: when 0 it clears DISPCNT.
                            LibRecomp.ARM9.Recomp.Poke16(0x021139C2u, 0x0001);
                        }
                        if (setDispCnt.Length > 0)
                        {
                            LibRecomp.ARM9.Recomp.Poke16(0x04000000u, dmVar);
                        }
                        if (s_dispModeLog++ < 4) Console.Error.WriteLine($"DISPMODE set var/cnt=0x{dmVar:X4}");
                    }
                    catch { }
                    System.Threading.Thread.Sleep(30);
                }
            }) { IsBackground = true, Name = "dispmode-injector" };
            dmInjector.Start();
        }

        string injectColour = Environment.GetEnvironmentVariable("MM3_INJECTDISPLAY") ?? string.Empty;
        int s_injectLog = 0;
        if (injectColour.Length > 0 && ushort.TryParse(injectColour, System.Globalization.NumberStyles.HexNumber, null, out ushort injectVal))
        {
            var injector = new System.Threading.Thread(() =>
            {
                while (_running)
                {
                    try
                    {
                        string injectResult = NTRModern.SystemClockHelpers.InjectSolidDisplay(injectVal);
                        if (s_injectLog++ < 6) Console.Error.WriteLine("INJECTRESULT " + injectResult);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"INJECTDISPLAY error: {e.Message}");
                        break;
                    }

                    System.Threading.Thread.Sleep(50);
                }
            }) { IsBackground = true, Name = "display-injector" };
            injector.Start();
            Console.WriteLine($"INJECTDISPLAY started colour=0x{injectVal:X4}");
        }

        while (_running)
        {
            if (!PumpMessages())
            {
                break;
            }

            if (seconds > 0 && (DateTime.UtcNow - startedAt).TotalSeconds >= seconds)
            {
                if (Environment.GetEnvironmentVariable("MM3_BLOCKCOUNT") is { Length: > 0 } bcEnv && bcEnv != "0")
                {
                    LibRecomp.ARM9.Recomp.DumpBlocks(300);
                    LibRecomp.ARM7.Recomp.DumpBlocks(300);
                }

                break;
            }

            int sec = (int)(DateTime.UtcNow - startedAt).TotalSeconds;
            if (sec != _lastProbeSecond)
            {
                _lastProbeSecond = sec;
                s_spins = NTRModern.SystemClockHelpers.Spins;
                s_handoffs = NTRModern.SystemClockHelpers.HandOffs;
                s_partnerStopped = NTRModern.SystemClockHelpers.PartnerStoppedSpins;
                long cyc9 = NTRModern.DebugState.Cycles9;
                long cyc7 = NTRModern.DebugState.Cycles7;
                if (Environment.GetEnvironmentVariable("MM3_THREADDUMP") == "1" && sec > 0 && sec % 3 == 0 && _lastDumpSec != sec)
                {
                    _lastDumpSec = sec;
                    LibRecomp.ARM9.Recomp.DumpThreads($"t={sec}s");
                }

                // Stage 1 (MM3_TASKDUMP): guest-task-keyed table diagnostics. Separate cadence from THREADDUMP.
                if (Environment.GetEnvironmentVariable("MM3_TASKDUMP") == "1" && sec > 0 && sec % 3 == 0 && _lastTaskDumpSec != sec)
                {
                    _lastTaskDumpSec = sec;
                    LibRecomp.ARM9.Recomp.DumpTaskTable($"t={sec}s");
                }

                float mhz9 = (cyc9 - _lastCycles9) / 1_000_000f;
                float mhz7 = (cyc7 - _lastCycles7) / 1_000_000f;
                _lastCycles9 = cyc9;
                _lastCycles7 = cyc7;
                if (Environment.GetEnvironmentVariable("MM3_PEEK_AT") is { Length: > 0 } peekText
                    && uint.TryParse(peekText, System.Globalization.NumberStyles.HexNumber, null, out uint peekAt))
                {
                    foreach (var (label, read) in new (string, Func<uint, uint>)[]
                    {
                        ("peek", address => LibRecomp.ARM9.Recomp.Peek32(address)),
                        ("peek7", address => LibRecomp.ARM7.Recomp.Peek32(address)),
                    })
                    {
                        var text = new System.Text.StringBuilder($"{label} t={sec}s 0x{peekAt:X8}:");
                        for (uint offset = 0; offset < 0x20; offset += 4)
                        {
                            try
                            {
                                text.Append($" {read(peekAt + offset):X8}");
                            }
                            catch (NotSupportedException)
                            {
                                text.Append(" ????????");
                            }
                        }

                        Console.WriteLine(text.ToString());
                    }
                }

                if (sec == 3
                    && Environment.GetEnvironmentVariable("MM3_IPCINJECT") is { Length: > 0 } injectText)
                {
                    foreach (string part in injectText.Split(','))
                    {
                        if (uint.TryParse(part, System.Globalization.NumberStyles.HexNumber, null, out uint injectValue))
                        {
                            NTRModern.DebugHooks.SendIpc(NTRModern.Processor.ARM7, injectValue);
                            Console.Error.WriteLine($"IPCINJECT ARM7 -> 0x{injectValue:X4}");
                        }
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_A7RECENT") == "1")
                {
                    var recent = NTRModern.RecentAddresses.Recent(NTRModern.Processor.ARM7, 10);
                    Console.WriteLine($"a7recent t={sec}s [{string.Join(" ", System.Array.ConvertAll(recent, a => $"0x{a:X8}"))}]");
                }

                if (Environment.GetEnvironmentVariable("MM3_PEEK_IO") is { Length: > 0 } ioText)
                {
                    // Diagnostics: read I/O registers through the CPU's IO path (MM3_PEEK_AT cannot, because
                    // ARM9.Memory.Peek32 rejects I/O). Used to observe DISPCNT / VRAMCNT without touching the run.
                    foreach (string part in ioText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (uint.TryParse(part.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint ioAddr))
                        {
                            try
                            {
                                uint v9 = NTRModern.SystemClockHelpers.ReadIO16(NTRModern.Processor.ARM9, ioAddr);
                                uint v7 = NTRModern.SystemClockHelpers.ReadIO16(NTRModern.Processor.ARM7, ioAddr);
                                Console.WriteLine($"io t={sec}s 0x{ioAddr:X8}: arm9=0x{v9:X8} arm7=0x{v7:X8}");
                            }
                            catch (NotSupportedException)
                            {
                                Console.WriteLine($"io t={sec}s 0x{ioAddr:X8}: unsupported");
                            }
                        }
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_READYLIST") == "1")                {
                    // Diagnostics: the ARM7 ready-task list the scheduler walks (FUN_037FC95C): head at [0x038053C0],
                    // links at +0x4C, state at +0x48 (PC_REPORT §890.4/§891).
                    try
                    {
                        uint head = LibRecomp.ARM7.Recomp.Peek32(0x038053C0);
                        var list = new System.Text.StringBuilder();
                        uint node = head;
                        for (int n = 0; n < 12 && node != 0; n++)
                        {
                            list.Append($" 0x{node:X8}(st={LibRecomp.ARM7.Recomp.Peek32(node + 0x48)},pc=0x{LibRecomp.ARM7.Recomp.Peek32(node + 0x40) - 4:X8})");
                            node = LibRecomp.ARM7.Recomp.Peek32(node + 0x4C);
                        }

                        Console.WriteLine($"ready t={sec}s head=0x{head:X8}{list}");
                    }
                    catch (NotSupportedException)
                    {
                    }
                }

                {
                    // The old hash walked 0x06000000..0x06060000 through the *mapped* bus. While no VRAM bank is
                    // mapped every read throws and the hash collapses to the constant 0x56497340 - which is exactly
                    // what the port has been reporting, so it never measured VRAM at all (PC_REPORT §986.1). Read the
                    // physical bank bytes instead, and report the mapping separately.
                    var (vramSum, mapped, control) = NTRModern.SystemClockHelpers.VRAMState();
                    Console.WriteLine($"vram t={sec}s sum={vramSum:X8} mapped={mapped} cnt={control}");
                }

                // Probe (MM3_SETREG=<hex>[,<sec>]): forcibly set the module registry word so the ARM9's
                // wait can be bypassed. This is a diagnostic only - it tells us whether the registry bit is
                // the *only* thing keeping the ARM9 from continuing.
                if (Environment.GetEnvironmentVariable("MM3_SETREG") is { Length: > 0 } setRegText)
                {
                    string[] regParts = setRegText.Split(',', StringSplitOptions.TrimEntries);
                    int at = regParts.Length > 1 && int.TryParse(regParts[1], out int atSec) ? atSec : 2;
                    if (sec >= at
                        && uint.TryParse(regParts[0].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint regValue))
                    {
                        LibRecomp.ARM9.Recomp.Poke32(0x02FFFF8C, regValue);

                        Console.Error.WriteLine($"SETREG t={sec}s value=0x{regValue:X8}");
                    }
                }

                // Probe (MM3_CLRBUSY=<sec>): zero the ARM9 IPC busy halfword, the value its wait loop at
                // 0x02008762 polls. Diagnostic only: tells us whether that wait is the only ARM9 blocker.
                if (Environment.GetEnvironmentVariable("MM3_CLRBUSY") is { Length: > 0 } busyText
                    && int.TryParse(busyText, out int busySec)
                    && sec >= busySec)
                {
                    LibRecomp.ARM9.Recomp.Poke16(0x02115CBA, 0);
                    Console.Error.WriteLine($"CLRBUSY t={sec}s");
                }

                // Probe (MM3_FORCEREADY=<key>[,<sec>]): mark a parked task as ready (state +0x48 = 1) every second
                // from <sec> on, to test whether the guest scheduler then picks it up (PC_REPORT §822).
                if (Environment.GetEnvironmentVariable("MM3_FORCEREADY") is { Length: > 0 } readyText)
                {
                    string[] readyParts = readyText.Split(',', StringSplitOptions.TrimEntries);
                    int readyAt = readyParts.Length > 1 && int.TryParse(readyParts[1], out int rSec) ? rSec : 2;
                    if (sec >= readyAt
                        && uint.TryParse(readyParts[0].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint readyKey))
                    {
                        LibRecomp.ARM7.Recomp.Poke32(readyKey + 0x48, 1);
                    }
                }

                // Probe (MM3_FORCECURRENT=<hex>[,<sec>]): point the guest's "current task" global at another task,
                // so its scheduler sees the parked task as a *different* one and switches to it.
                if (Environment.GetEnvironmentVariable("MM3_FORCECURRENT") is { Length: > 0 } curText)
                {
                    string[] curParts = curText.Split(',', StringSplitOptions.TrimEntries);
                    int curAt = curParts.Length > 1 && int.TryParse(curParts[1], out int cSec) ? cSec : 2;
                    if (sec >= curAt
                        && uint.TryParse(curParts[0].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint curValue))
                    {
                        LibRecomp.ARM7.Recomp.Poke32(0x038053A4, curValue);
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_WAKEKEY") is { Length: > 0 } wakeText)
                {
                    string[] wakeParts = wakeText.Split(',', StringSplitOptions.TrimEntries);
                    int wakeAt = wakeParts.Length > 1 && int.TryParse(wakeParts[1], out int wSec) ? wSec : 3;
                    if (sec >= wakeAt
                        && uint.TryParse(wakeParts[0].Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, null, out uint wakeKey))
                    {
                        int woke = LibRecomp.ARM7.Recomp.WakeByKey(wakeKey);
                        if (woke > 0) Console.Error.WriteLine($"WAKEKEY t={sec}s key=0x{wakeKey:X8} released={woke}");
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_WAITDUMP") == "1")
                {
                    var ws = NTRModern.SystemClockHelpers.WakeStats();
                    Console.WriteLine($"waits t={sec}s sinceLast={ws.SinceLast:F2}s wakes={ws.Total} waiting={ws.Waiting} yields={NTRModern.SystemClockHelpers.IdleSchedulerRuns} | {NTRModern.SystemClockHelpers.WaitingDump()}");
                }

                if (Environment.GetEnvironmentVariable("MM3_STALLLOG") == "1")
                {
                    Console.WriteLine($"stall t={sec}s {NTRModern.SystemClockHelpers.StallState()}");
                }

                if (Environment.GetEnvironmentVariable("MM3_TIMERPROBE") == "1")
                {
                    Console.WriteLine($"tm7 t={sec}s {LibRecomp.ARM7.Recomp.TimerState()}");
                }

                var (ime, ie, ieF) = LibRecomp.ARM9.Recomp.IrqState();
                Console.WriteLine($"irq t={sec}s ime={ime:X2} ie=0x{ie:X8} if=0x{ieF:X8} untimed={LibRecomp.ARM9.Recomp.UntimedDepth} cpsr=0x{LibRecomp.ARM9.Recomp.CpsrNow:X8} dtcm=0x{LibRecomp.ARM9.Recomp.DtcmBaseNow:X8}");
                Console.WriteLine($"probe t={sec}s arm9pc={NTRModern.DebugState.LastARM9Address:X8} arm7pc={NTRModern.DebugState.LastARM7Address:X8} frames={frames} arm9MHz={mhz9:F1} arm7MHz={mhz7:F1} switches={NTRModern.DebugState.ThreadSwitches} creates={NTRModern.DebugState.ThreadCreates} spins={s_spins} handoffs={s_handoffs} partnerStopped={s_partnerStopped} stopReleases={NTRModern.SystemClockHelpers.StopReleases} parked9={LibRecomp.ARM9.Recomp.ParkedThreads} parked7={LibRecomp.ARM7.Recomp.ParkedThreads} a7={LibRecomp.ARM7.Recomp.IrqState()} ict={LibRecomp.ARM9.Recomp.InterceptDispatches}");
            }

            if (Environment.TickCount64 >= _nextSampleTicks)
            {
                _nextSampleTicks = Environment.TickCount64 + 20;
                foreach (var key in new[] { $"a9:{NTRModern.DebugState.LastARM9Address:X8}", $"a7:{NTRModern.DebugState.LastARM7Address:X8}" })
                    _pcHist[key] = _pcHist.GetValueOrDefault(key) + 1;
            }
            Thread.Sleep(1);
        }

        if (Environment.GetEnvironmentVariable("MM3_PCHIST_DUMP") == "1")
        {
            Console.WriteLine("pc9: " + string.Join(" <- ", NTRModern.RecentAddresses.Recent(NTRModern.Processor.ARM9, 24).Select(a => $"0x{a:X8}")));
            Console.WriteLine("pc7: " + string.Join(" <- ", NTRModern.RecentAddresses.Recent(NTRModern.Processor.ARM7, 24).Select(a => $"0x{a:X8}")));
        }

        if (Environment.GetEnvironmentVariable("MM3_BLOCKCOUNT") is { Length: > 0 } blockCount
            && int.TryParse(blockCount, out int blockTop))
        {
            LibRecomp.ARM9.Recomp.DumpBlocks(blockTop);
        }

        Console.WriteLine($"stopping after {frames} frames");
        foreach (var entry in _pcHist.OrderByDescending(e => e.Value).Take(24))
            Console.WriteLine($"PCHIST {entry.Key} x{entry.Value}");
        var shot = _renderer.TakeScreenshot();
        if (shot is not null)
        {
            File.WriteAllBytes(@"C:\Games\MM3\work\pc_shot.bin", shot.Pixels);
            Console.WriteLine($"shot {shot.Width}x{shot.Height} bytes {shot.Pixels.Length}");
        }
        else Console.WriteLine("shot: null");
        Game.Quit();
        _renderer.Dispose();
        return 0;
    }

    // ---------------------------------------------------------------- tracing
    /// <summary>
    /// Debug-only: <c>MM3_TRACE_FUNCS=FUN_AAAA,FUN_BBBB</c> (or <c>arm9:FUN_…</c>) wraps those generated functions'
    /// patch entries so each call is printed once with its entry registers and the caller's managed frame.
    /// </summary>
    private static void TraceFunctions(string? list)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return;
        }

        foreach (string entry in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string name = entry;
            bool arm7 = true;
            if (entry.StartsWith("arm9:", StringComparison.OrdinalIgnoreCase))
            {
                arm7 = false;
                name = entry[5..];
            }
            else if (entry.StartsWith("arm7:", StringComparison.OrdinalIgnoreCase))
            {
                name = entry[5..];
            }

            Type patches = arm7
                ? typeof(RecompiledFuncs.ARM7.Funcs.Patches)
                : typeof(RecompiledFuncs.ARM9.Funcs.Patches);
            var field = patches.GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (field is null)
            {
                Console.Error.WriteLine($"TRACE unknown function {name}");
                continue;
            }

            if (field.GetValue(null) is not LibRecomp.RecompFunc original)
            {
                Console.Error.WriteLine($"TRACE {name} is not a function");
                continue;
            }

            string label = (arm7 ? "arm7:" : "arm9:") + name;
            int hits = 0;
            int depth = 0;
            field.SetValue(null, new LibRecomp.RecompFunc(ctx =>
            {
                int traceMax = int.TryParse(Environment.GetEnvironmentVariable("MM3_TRACE_MAX"), out int tm) && tm > 0 ? tm : 12;
                bool log = hits++ < traceMax;
                if (log)
                {
                    Console.Error.WriteLine(
                        $"TRACE {label} in  r0={ctx.R0:X8} r1={ctx.R1:X8} r2={ctx.R2:X8} r3={ctx.R3:X8} lr={ctx.R14:X8} sp={ctx.R13:X8} depth={depth}");
                }

                depth++;
                try
                {
                    original(ctx);
                }
                catch (Exception traceError)
                {
                    Console.Error.WriteLine($"TRACE {label} threw {traceError.GetType().Name}: {traceError.Message}");
                    throw;
                }
                finally
                {
                    depth--;
                    if (log)
                    {
                        // Use the traced CPU's Recomp, not a hard-coded ARM7: tracing arm9:FUN_x while reading ARM7's
                        // unwind state reported the wrong value and misled the 2026-11-22 display-chain diagnosis.
                        bool unwinding = arm7 ? LibRecomp.ARM7.Recomp.IsUnwinding : LibRecomp.ARM9.Recomp.IsUnwinding;
                        string unwind = unwinding && arm7
                            ? " [" + string.Join(", ", System.Array.ConvertAll(LibRecomp.ARM7.Recomp.UnwindTargets, t => $"0x{t:X8}")) + "]"
                            : string.Empty;
                        Console.Error.WriteLine($"TRACE {label} out r0={ctx.R0:X8} unwinding={unwinding}{unwind}");
                    }
                }
            }));
        }
    }

    // ---------------------------------------------------------------- window
    private static int _lastProbeSecond = -1;
    private static readonly Dictionary<string, int> _pcHist = new();
    private static long _nextSampleTicks;

    private const int CS_HREDRAW = 0x0002;
    private const int CS_VREDRAW = 0x0001;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const int SW_SHOW = 5;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const uint WM_SYSKEYUP = 0x0105;
    private const int PM_REMOVE = 0x0001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left, top, right, bottom;
    }

    private delegate nint WndProc(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW descriptor);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool UpdateWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG message, nint hwnd, uint min, uint max, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern nint DispatchMessageW(ref MSG message);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, char[] text, int count);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(nint hwnd, out RECT rect);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);

    private static WndProc? _wndProc;
    private static string _className = "MM3Host";

    private static bool CreateWindowClass()
    {
        _hinstance = GetModuleHandleW(null);
        _wndProc = WindowProc;
        var descriptor = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            style = CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hinstance,
            lpszClassName = Marshal.StringToHGlobalUni(_className),
        };
        return RegisterClassExW(ref descriptor) != 0;
    }

    private static bool CreateGameWindow()
    {
        _hwnd = CreateWindowExW(0, _className, Title, WS_OVERLAPPEDWINDOW,
            40, 40, _width, _height, 0, 0, _hinstance, 0);
        if (_hwnd == 0)
        {
            Console.Error.WriteLine("CreateWindowEx failed: " + Marshal.GetLastWin32Error());
            return false;
        }

        ShowWindow(_hwnd, SW_SHOW);
        UpdateWindow(_hwnd);
        return true;
    }

    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        switch (message)
        {
            case WM_SIZE:
                if (GetClientRect(hwnd, out var rect))
                {
                    _width = Math.Max(1, rect.right - rect.left);
                    _height = Math.Max(1, rect.bottom - rect.top);
                }

                return 0;

            case WM_KEYDOWN:
            case WM_SYSKEYDOWN:
                Press((int)wParam, true);
                return 0;

            case WM_KEYUP:
            case WM_SYSKEYUP:
                Press((int)wParam, false);
                return 0;

            case WM_CLOSE:
                _running = false;
                return 0;

            case WM_DESTROY:
                PostQuitMessage(0);
                _running = false;
                return 0;
        }

        return DefWindowProcW(hwnd, message, wParam, lParam);
    }

    private static void Press(int virtualKey, bool down)
    {
        var button = virtualKey switch
        {
            0x5A => Buttons.A,        // Z
            0x58 => Buttons.B,        // X
            0x0D => Buttons.Start,    // Enter
            0x08 => Buttons.Select,   // Backspace
            0x26 => Buttons.Up,
            0x28 => Buttons.Down,
            0x25 => Buttons.Left,
            0x27 => Buttons.Right,
            0x41 => Buttons.L,        // A
            0x53 => Buttons.R,        // S
            _ => Buttons.None,
        };
        if (button == Buttons.None)
        {
            return;
        }

        var pressed = Keypad.Pressed;
        Keypad.Pressed = down ? pressed | button : pressed & ~button;
    }

    private static bool PumpMessages()
    {
        while (PeekMessageW(out var message, 0, 0, 0, PM_REMOVE))
        {
            if (message.message == 0x0012) // WM_QUIT
            {
                return false;
            }

            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }

        return _running;
    }

    // ---------------------------------------------------------------- vulkan
    [StructLayout(LayoutKind.Sequential)]
    private struct Win32SurfaceCreateInfo
    {
        public uint SType;
        public nint PNext;
        public uint Flags;
        public nint Hinstance;
        public nint Hwnd;
    }

    private const uint Win32SurfaceCreateInfoKhr = 1000009000;

    private static ulong CreateVulkanSurface(nint instance)
    {
        var vk = Vk.GetApi();
        nint pointer = vk.GetInstanceProcAddr(new Instance(instance), "vkCreateWin32SurfaceKHR");
        if (pointer == 0)
        {
            throw new InvalidOperationException("the Vulkan instance has no vkCreateWin32SurfaceKHR");
        }

        var create = (delegate* unmanaged<nint, Win32SurfaceCreateInfo*, nint, ulong*, int>)pointer;
        var info = new Win32SurfaceCreateInfo
        {
            SType = Win32SurfaceCreateInfoKhr,
            Hinstance = _hinstance,
            Hwnd = _hwnd,
        };
        ulong surface = 0;
        int result = create(instance, &info, 0, &surface);
        if (result != 0)
        {
            throw new InvalidOperationException($"vkCreateWin32SurfaceKHR failed with {result}");
        }

        return surface;
    }
}
