using NTRModern;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LibRecomp;

/// <summary>
/// Bridge between the production void-based runtime and explicit-frame generated functions (stage-4 P2).
///
/// The production runtime calls RecompFunc = void F(RecompContext). Explicit generation produces ExecFunc =
/// ExecResult F(RecompContext, uint resumePc). ExecBridge.RegisterTable() accepts the generated ExecFunc table
/// and exposes void Adapter entries that the production function-table registration can use unchanged.
///
/// L1 EXPERIMENT (2026-11-24): driver ownership is the GUEST TASK BLOCK, not the host activation.
/// Production's concurrency unit is the host thread, but several guest OS tasks (context blocks such as
/// 0x02113B70) share one host activation. Keying the persistent driver by HostThread let task A's saved frames
/// leak into task B and let a nested adapter overwrite the task's driver. The key is now
/// (Processor, guest block); block 0 is the root/boot chain. The identity comes from the same source production
/// uses for its per-task flow save (Boot.LoopCurrentBlock, set from every ThreadYield.Block), so the scheduler
/// and the driver agree on which task owns a frame stack.
///
/// Nested Run() calls (a patch that drives the guest original, e.g. SaveContext/RestoreContext) get their own
/// transient driver and never touch the task's cached driver: the outer guest call chain keeps its frames.
/// </summary>
internal static class ExecBridge
{
    private static readonly Dictionary<uint, ExecFunc> s_entries = [];
    private static readonly int s_stepBudget =
        int.TryParse(Environment.GetEnvironmentVariable("MM3_EXECSTEPBUDGET"), out int configuredBudget) && configuredBudget > 0
            ? configuredBudget
            : 100000;

    internal static readonly bool PerfProfileEnabled = Environment.GetEnvironmentVariable("MM3_PERF_PROFILE") == "1";
    internal static readonly bool FastExecEnabled = Environment.GetEnvironmentVariable("MM3_FASTEXEC") == "1";
    private static readonly bool s_blockIrqGuard = Environment.GetEnvironmentVariable("MM3_IRQNOREENT") == "1";
    private static readonly bool s_schedulerEnabled = Environment.GetEnvironmentVariable("MM3_GUEST_SCHED") == "1";
    private static readonly bool s_skipIpcWait = Environment.GetEnvironmentVariable("MM3_SCHED2_SKIPIPC") == "1";
    private static readonly bool s_rootLrReset = Environment.GetEnvironmentVariable("MM3_ROOTLR") == "1";
    private static readonly bool s_restoreYieldCallerLr = Environment.GetEnvironmentVariable("MM3_YIELDLR") == "1";
    private static readonly bool s_restoreCallerLrForEveryFrame = Environment.GetEnvironmentVariable("MM3_LRRESUME") == "1";
    private static readonly bool s_rotateSchedulerTask = Environment.GetEnvironmentVariable("MM3_SCHEDROT") == "1";
    private static readonly bool s_persistentEnv = Environment.GetEnvironmentVariable("MM3_EXECPERSIST") == "1";
    private static readonly bool s_logEnabledEnv = Environment.GetEnvironmentVariable("MM3_EXECDRIVERLOG") == "1"
        || Environment.GetEnvironmentVariable("MM3_EXECPERSISTLOG") == "1";
    private static readonly bool s_entryRouteEnv = Environment.GetEnvironmentVariable("MM3_ENTRYROUTE") == "1";
    private static readonly bool s_budgetTraceEnv = Environment.GetEnvironmentVariable("MM3_EXECBUDGETTRACE") == "1";
    private static readonly bool s_childTraceEnv = Environment.GetEnvironmentVariable("MM3_EXECCHILDTRACE") == "1";
    private static long s_perfStepTotalTicks;
    private static long s_perfStepCount;
    private static long s_perfFuncTicks;
    private static long s_perfNewDriverTicks;
    private static long s_perfNewDriverCount;
    private static long s_perfHandleEventsTicks;
    private static long s_perfHandleEventsCount;
    private static readonly Dictionary<uint, (long Ticks, long Calls)> s_perfByFunc = [];

    internal static void RecordStepTotal(long ticks)
    {
        s_perfStepTotalTicks += ticks;
        s_perfStepCount++;
    }

    internal static void RecordFuncTiming(uint func, long ticks)
    {
        s_perfFuncTicks += ticks;
        if (s_perfByFunc.TryGetValue(func, out var cur))
            s_perfByFunc[func] = (cur.Ticks + ticks, cur.Calls + 1);
        else
            s_perfByFunc[func] = (ticks, 1);
    }

    // L1: persistent drivers, one per guest task block (never per host thread).
    private static readonly Dictionary<(Processor Processor, uint Block), ExecDriver> s_drivers = [];

    // The driver currently executing on this host thread. [ThreadStatic] because one guest task's chain can only
    // run on one activation at a time; nested adapters on the same activation see the outer driver.
    [ThreadStatic] private static ExecDriver? t_active;
    [ThreadStatic] private static uint t_activeBlock;
    [ThreadStatic] private static int t_depth;

    // Self-test only (MM3_EXECBRIDGETEST): deterministic task identity + forced persistence.
    private static uint s_testBlock;
    private static bool s_testPersistent;

    // Guest scheduler integration (S1). The host supplies the guest bodies for the two context-switch
    // primitives; the bridge invokes them for their CPU/hardware-state side effects and then applies the
    // explicit-driver switch. Null handlers keep the old behaviour byte-for-byte.
    internal static ExecFunc? ContextSaveHandler;
    internal static ExecFunc? ContextRestoreHandler;

    /// <summary>True while the bridge runs the guest RestoreContext body. Threads.ReturnFromException then
    /// returns instead of following the production ContinueAt/ThreadYield path.</summary>
    internal static bool CaptureReturnFromException { get; set; }

    /// <summary>Lab-only (MM3_IRQNOREENT=1): refuse a nested guest IRQ delivery (A1.173). Default off.</summary>
    internal static bool BlockIrqGuardEnabled => FastExecEnabled ? s_blockIrqGuard : Environment.GetEnvironmentVariable("MM3_IRQNOREENT") == "1";

    /// <summary>True while the guest IRQ body runs; set by CPU.HandleEvents around BIOS.EnterIRQ.</summary>
    internal static bool IrqHandlerActive { get; set; }

    /// <summary>True while a guest context-save/restore body runs. Guest event delivery is suppressed then:
    /// the scheduler runs with IRQs disabled, and re-entering the event path would recurse into the switch.</summary>
    internal static bool ContextSwitchActive { get; set; }

    internal static void RegisterContextHandlers(ExecFunc save, ExecFunc restore)
    {
        ContextSaveHandler = save;
        ContextRestoreHandler = restore;
    }

    internal static bool SchedulerEnabled => FastExecEnabled ? s_schedulerEnabled : Environment.GetEnvironmentVariable("MM3_GUEST_SCHED") == "1";

    /// <summary>Diagnostic only: skip the ARM9 IPC busy-wait FUN_02008760 so the display-init chain can be
    /// followed to its draw site. Default off; this does NOT emulate the ARM7 reply.</summary>
    internal static bool SkipIpcWait => FastExecEnabled ? s_skipIpcWait : Environment.GetEnvironmentVariable("MM3_SCHED2_SKIPIPC") == "1";

    /// <summary>Lab-only (MM3_ROOTLR=1): give a newly created root chain an LR that points at its own entry so its
    /// epilogue cannot compare against a value inherited from the previous chain (A1.207).</summary>
    internal static bool RootLrReset => FastExecEnabled ? s_rootLrReset : Environment.GetEnvironmentVariable("MM3_ROOTLR") == "1";

    /// <summary>Lab-only (MM3_YIELDLR=1): restore the guest LR captured when a ThreadYield was thrown (A1.205).</summary>
    internal static bool RestoreYieldCallerLr => FastExecEnabled ? s_restoreYieldCallerLr : Environment.GetEnvironmentVariable("MM3_YIELDLR") == "1";

    private static uint s_lastYieldCallerLr;

    /// <summary>Lab-only (MM3_LRRESUME=1): restore the caller LR on every frame that carries a CallerResume, so
    /// interior resumes cannot take the stale-LR TailCall path (A1.152). Default off.</summary>
    internal static bool RestoreCallerLrForEveryFrame => FastExecEnabled ? s_restoreCallerLrForEveryFrame : Environment.GetEnvironmentVariable("MM3_LRRESUME") == "1";

    /// <summary>Lab-only (MM3_SCHEDROT=1): rotate the saved task to the guest scheduler's list tail after a
    /// ContextSave, reproducing the relink that the hardware save routine performs (A1.161/A1.162). Default off.</summary>
    internal static bool RotateSchedulerTask => FastExecEnabled ? s_rotateSchedulerTask : Environment.GetEnvironmentVariable("MM3_SCHEDROT") == "1";

    // Scheduler globals measured from the generated code: FUN_02003118 reads the head container at
    // [0x02113A84+0x8] (then dereferences it) and FUN_020034F8 walks the +0x68 chain from [0x02113A84+0x24].
    private const uint SchedulerGlobal = 0x02113A84u;
    private const uint HeadContainerOffset = 0x08u;
    private const uint TailOffset = 0x24u;
    private const uint NextOffset = 0x68u;

    private static int s_rotateCount;
    private static int s_rotateMiss;

    /// <summary>Lab-only diagnostics for MM3_SCHEDROT.</summary>
    internal static string SchedulerRotationState => $"rotated={s_rotateCount} miss={s_rotateMiss}";

    /// <summary>
    /// Lab-only helper: move <paramref name="task"/> to the tail of the +0x68 chain so the scheduler's next pass
    /// (which always starts at the head) selects a different task. Pure guest-memory edits; no host state changes.
    /// </summary>
    private static void RotateSchedulerTaskToTail(uint task)
    {
        try
        {
            uint headContainer = ARM9.Recomp.Peek32(SchedulerGlobal + HeadContainerOffset);
            if (headContainer == 0)
            {
                return;
            }

            uint head = ARM9.Recomp.Peek32(headContainer);
            if (head == 0)
            {
                return;
            }

            // The scheduler always saves the head, so head == task is the normal case here: unlink the head and
            // relink it behind the tail (A1.163).

            // Walk to the task's predecessor and unlink it.
            uint prev = 0;
            uint node = head;
            for (int guard = 0; guard < 64 && node != 0 && node != task; guard++)
            {
                prev = node;
                node = ARM9.Recomp.Peek32(node + NextOffset);
            }

            if (node != task)
            {
                s_rotateMiss++;
                return;
            }

            uint tail = ARM9.Recomp.Peek32(SchedulerGlobal + TailOffset);
            if (tail == 0 || tail == task)
            {
                return;
            }

            uint next = ARM9.Recomp.Peek32(task + NextOffset);
            ARM9.Recomp.Poke32(task + NextOffset, 0);
            if (prev != 0)
            {
                ARM9.Recomp.Poke32(prev + NextOffset, next);
            }
            else
            {
                ARM9.Recomp.Poke32(headContainer, next);
            }

            uint tailNext = ARM9.Recomp.Peek32(tail + NextOffset);
            while (tailNext != 0)
            {
                tail = tailNext;
                tailNext = ARM9.Recomp.Peek32(tail + NextOffset);
            }

            ARM9.Recomp.Poke32(tail + NextOffset, task);
            s_rotateCount++;
        }
        catch
        {
            // Lab-only: a failed rotation must not disturb the run.
        }
    }

    /// <summary>S2.1 diagnostic hook: (kind, block, depth, pc, r0) at every context transition. Null by default.</summary>
    internal static Action<string, uint, int, uint, uint>? ContextEvent;
    internal static Action<uint, RecompContext, uint>? FunctionEnter;
    internal static Action<uint, ExecResult, RecompContext>? FunctionExit;
    internal static uint ActiveBlock => t_activeBlock;
    internal static int ActiveDepth => t_active?.Depth ?? 0;

    /// <summary>Test hook: resolve a new thread's (entry, lr) without reading guest memory.</summary>
    internal static Func<uint, (uint Entry, uint Lr)?>? NewThreadResolver;

    /// <summary>Test/diagnostic accessor for the per-task driver table.</summary>
    internal static bool TryGetDriver(uint block, out ExecDriver driver)
    {
        return s_drivers.TryGetValue((Processor.ARM9, block), out driver!);
    }

    internal static bool PersistentEnabled => s_testPersistent
        || (FastExecEnabled ? s_persistentEnv : Environment.GetEnvironmentVariable("MM3_EXECPERSIST") == "1");

    internal static bool Enabled => Environment.GetEnvironmentVariable("MM3_EXECDRIVER") == "1";

    private static bool LogEnabled => FastExecEnabled
        ? s_logEnabledEnv
        : (Environment.GetEnvironmentVariable("MM3_EXECDRIVERLOG") == "1"
            || Environment.GetEnvironmentVariable("MM3_EXECPERSISTLOG") == "1");

    private static void Log(string message)
    {
        if (LogEnabled)
        {
            Console.Error.WriteLine("EXECDRIVER " + message);
        }
    }

    private const uint FastBase = 0x01FF0000u;
    private const uint FastSpan = 0x00410000u; // 0x01FF0000..0x02400000
    private static readonly ExecFunc?[]?[] s_fastPages = new ExecFunc?[FastSpan >> 12][];

    internal static bool TryLookupFast(uint addr, out ExecFunc? entry)
    {
        uint off = addr - FastBase;
        if (off < FastSpan)
        {
            var page = s_fastPages[off >> 12];
            if (page is not null)
            {
                entry = page[(off & 0xFFEu) >> 1];
                if (entry is not null) return true;
            }
        }
        return s_entries.TryGetValue(addr, out entry);
    }

    /// <summary>Register an explicit generated function table: (offset, ExecFunc) per section.</summary>
    internal static void Register(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, ExecFunc Function)[] Functions)[] sections)
    {
        s_entries.Clear();
        Array.Clear(s_fastPages);
        foreach (var section in sections)
        {
            uint baseAddr = section.Address;
            foreach (var (offset, fn) in section.Functions)
            {
                uint addr = baseAddr + offset;
                s_entries[addr] = fn;
                uint off = addr - FastBase;
                if (off < FastSpan)
                {
                    uint p = off >> 12;
                    var page = s_fastPages[p] ??= new ExecFunc?[2048];
                    page[(off & 0xFFEu) >> 1] = fn;
                }
            }
        }
    }

    internal static bool Has(uint address) => s_entries.ContainsKey(address & ~1u);

    // interior guest PC -> owning function entry (from the generated ResumeTargets table). Needed because a
    // cross-function TailCall target may be an interior label, not a function entry; the driver can only start
    // at a registered function entry with a ResumePC.
    private static readonly Dictionary<uint, uint> s_resumeOwner = [];

    internal static void RegisterResume(
        (uint Address, uint[] Targets)[] resumeTargets, (uint Address, uint[] Targets)[] labelTargets)
    {
        s_resumeOwner.Clear();
        foreach (var (owner, targets) in resumeTargets)
            foreach (uint t in targets) s_resumeOwner[t & ~1u] = owner & ~1u;
        foreach (var (owner, targets) in labelTargets)
            foreach (uint t in targets) s_resumeOwner.TryAdd(t & ~1u, owner & ~1u);
    }

    /// <summary>Resolve a guest address to a (function entry, ResumePC) pair the driver can start at.</summary>
    private static (uint entry, uint resumePc) ResolveStart(uint address)
    {
        uint a = address & ~1u;
        if (s_entries.ContainsKey(a)) return (a, 0);
        if (s_resumeOwner.TryGetValue(a, out uint owner) && s_entries.ContainsKey(owner)) return (owner, a);
        return (a, 0);
    }

    /// <summary>
    /// Guest task identity for the chain about to run. Same source as production's per-task flow save
    /// (Boot.LoopCurrentBlock, written from every ThreadYield.Block), then the activation's last OS context block
    /// (a chain that has performed OS_SaveContext is that thread's chain), else 0 for the root/boot chain.
    /// </summary>
    private static uint CurrentBlock(RecompContext ctx)
    {
        if (s_testBlock != 0)
        {
            return s_testBlock;
        }

        uint loop = Boot.LoopCurrentBlock;
        if (loop != 0)
        {
            return loop;
        }

        return (ctx.Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7).Threads.ActivationBlock();
    }

    private static readonly Func<uint, (uint owner, uint resumePc)?> s_tryResolveEntry = (uint pc) =>
    {
        uint a = pc & ~1u;
        if (s_resumeOwner.TryGetValue(a, out uint owner) && s_entries.ContainsKey(owner))
            return (owner, a);
        return null;
    };

    private static ExecDriver NewDriver()
    {
        long t0 = PerfProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        ExecDriver driver;
        if (FastExecEnabled)
        {
            driver = new ExecDriver(useSharedTable: true);
            driver.TryResolveEntry = s_tryResolveEntry;
        }
        else
        {
            driver = new ExecDriver();
            foreach (var (addr, fn) in s_entries)
            {
                driver.Register(addr, (c, pc) => fn(c, pc));
            }
            // Let the driver resolve interior Call/TailCall targets (labels) to their owning function entry.
            driver.TryResolveEntry = s_tryResolveEntry;
        }
        if (PerfProfileEnabled)
        {
            s_perfNewDriverTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            s_perfNewDriverCount++;
        }
        return driver;
    }

    /// <summary>
    /// Build a production-shaped (void RecompFunc) section table whose entries are adapters that route into the
    /// explicit driver. This lets the untouched Boot.Start -> Functions.Lookup(entry)(ctx) drive explicit code:
    /// the adapter is a normal RecompFunc, but internally ExecBridge.Run drives the explicit frame stack.
    /// Requires Register() to have been called first.
    /// </summary>
    internal static (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[]
        BuildVoidAdapterSections(
            (uint ROMAddress, uint Address, uint Size, (uint Offset, ExecFunc Function)[] Functions)[] execSections)
    {
        return execSections.Select(section => (
            section.ROMAddress,
            section.Address,
            section.Size,
            section.Functions.Select(f =>
            {
                uint addr = section.Address + f.Offset;
                // void adapter: start explicit chain at the function entry, but honor Functions.PendingResume
                // (set by Functions.Lookup's resume thunk for interior PCs) as the function's internal ResumePC.
                // Without this, a yield at an interior PC re-enters at the function entry and loops forever.
                (uint Offset, RecompFunc Function) adapter = (f.Offset, ctx =>
                {
                    uint resume = Functions.PendingResume;
                    if (resume != 0) Functions.PendingResume = 0;
                    Run(ctx, addr, resume);
                });
                return adapter;
            }).ToArray()
        )).ToArray();
    }

    /// <summary>
    /// void adapter for a guest function entry. Drives the explicit call chain from `address` (or the task's
    /// saved resume point) until it returns, yields, or hits the step budget.
    /// </summary>
    internal static void Run(RecompContext ctx, uint address, uint resumePc = 0)
    {
        // A caller may pass an interior PC (from a TailCall target or ThreadYield). Resolve it to the owning
        // function entry + internal ResumePC so the driver can start there.
        var (startEntry, startResume) = ResolveStart(address);
        uint key = startEntry;
        if (resumePc == 0) resumePc = startResume;
        if (!s_entries.ContainsKey(key))
        {
            throw new InvalidOperationException($"ExecBridge: no explicit entry at 0x{key:X8} (requested 0x{address & ~1u:X8})");
        }

        bool nested = t_depth > 0;
        uint block = nested ? t_activeBlock : CurrentBlock(ctx);
        var taskKey = (ctx.Processor, block);

        // Lab-only diagnostics (MM3_ENTRYROUTE=1): record how an explicit driver is created for the two functions that
        // keep detaching the draw chain, so the entry route is measured instead of assumed (A1.206).
        if (FastExecEnabled ? s_entryRouteEnv : Environment.GetEnvironmentVariable("MM3_ENTRYROUTE") == "1")
        {
            Console.Error.WriteLine(
                $"ENTRYROUTE-RUN entry=0x{key:X8} resume=0x{resumePc:X8} lr=0x{ctx.R14:X8} "
                + $"nested={nested} block=0x{block:X8}");
        }

        ExecDriver driver;
        bool reused = false;
        if (!nested && PersistentEnabled && s_drivers.TryGetValue(taskKey, out var cached)
            && cached.Paused && cached.Depth > 0
            && (resumePc == 0 || (cached.TopResumePC & ~1u) == (resumePc & ~1u)))
        {
            // Resume this task on its saved frames. The guest LR/context was restored by production; the explicit
            // frames still describe where each guest call was suspended. Do NOT re-Start (that would rebuild a
            // fresh chain and lose the continuation - exactly the void path's bug).
            driver = cached;
            driver.Resume();
            reused = true;
            // Lab-only (MM3_YIELDLR=1, A1.205): the shared guest context was rewritten by the dispatcher frames that
            // caught the ThreadYield, so ctx.R14 no longer holds the interrupted chain's return address. A1.203
            // measured FUN_02002A00 re-entering with entryLr=0x0200348D instead of 0x02004A21, which detached the
            // draw chain. Restore the LR captured at the throw site. Default off.
            if (RestoreYieldCallerLr && s_lastYieldCallerLr != 0)
            {
                ctx.R14 = s_lastYieldCallerLr;
                s_lastYieldCallerLr = 0;
            }
            Log($"resume block=0x{block:X8} depth={driver.Depth} top=0x{driver.TopResumePC:X8} entry=0x{key:X8}");
        }
        else
        {
            if (!nested && PersistentEnabled && s_drivers.TryGetValue(taskKey, out var stale))
            {
                // The block's previous chain can no longer be resumed at this point (different ResumePC or not
                // paused). Replacing it is the only safe action; log it so block reuse is observable.
                Log($"replace block=0x{block:X8} oldDepth={stale.Depth} oldPaused={stale.Paused} " +
                    $"oldTop=0x{stale.TopResumePC:X8} newResume=0x{resumePc:X8}");
                s_drivers.Remove(taskKey);
            }

            driver = NewDriver();
            // Lab-only (MM3_ROOTLR=1, A1.207): a new ROOT chain (nested == false) has no caller, but ctx.R14 is a
            // shared object and still holds whatever the PREVIOUS chain left there. A1.203 measured FUN_02002A00
            // entering with entryLr=0x0200348D on block 0 at depth 1 - a stale value inherited across chains - and
            // that value detached the draw chain. Point the root's LR at its own entry so its epilogue compares
            // target against itself and takes the Return branch. Default off.
            if (!nested && RootLrReset)
            {
                ctx.R14 = key | ((ctx.CPSR & 0x20u) != 0 ? 1u : 0u);
            }

            if (resumePc != 0) driver.StartAt(key, resumePc); else driver.Start(key);
            if (PersistentEnabled && !nested)
            {
                s_drivers[taskKey] = driver;
            }
            Log($"new block=0x{block:X8} entry=0x{key:X8} resume=0x{resumePc:X8} nested={nested}");
        }

        Pump(ctx, driver, key, taskKey, ownsTaskEntry: !nested, reused);
    }

    /// <summary>
    /// Drive one guest original through a transient driver while bypassing its patch wrapper. Used by hosts whose
    /// patch must run the guest body itself (e.g. SaveContext/RestoreContext). Calling Run() for those entry
    /// points re-enters the patch and recurses (measured: 2502 nested saves, 0 restores before this existed).
    /// </summary>
    internal static void RunOriginal(RecompContext ctx, uint entryAddress, ExecFunc original, uint resumePc = 0)
    {
        uint entryKey = entryAddress & ~1u;
        var driver = NewDriver();
        driver.Register(entryKey, original);
        if (resumePc != 0) driver.StartAt(entryKey, resumePc); else driver.Start(entryKey);

        bool nested = t_depth > 0;
        uint block = nested ? t_activeBlock : CurrentBlock(ctx);
        Log($"original entry=0x{entryKey:X8} block=0x{block:X8} resume=0x{resumePc:X8} lr=0x{ctx.R14:X8}");
        Pump(ctx, driver, entryKey, (ctx.Processor, block), ownsTaskEntry: false, reused: false);
        Log($"original done entry=0x{entryKey:X8} depth={driver.Depth} paused={driver.Paused}");
    }

    /// <summary>Run the driver loop and interpret its end state (return / pause / budget / guest context switch).</summary>
    private static void Pump(
        RecompContext ctx,
        ExecDriver driver,
        uint key,
        (Processor Processor, uint Block) taskKey,
        bool ownsTaskEntry,
        bool reused)
    {
        var cpu = ctx.Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7;
        uint block = taskKey.Block;

        ExecDriver? previousActive = t_active;
        uint previousBlock = t_activeBlock;
        int previousDepth = t_depth;
        t_active = driver;
        t_activeBlock = block;
        t_depth = previousDepth + 1;

        int steps = 0;
        bool budgetTrace = FastExecEnabled ? s_budgetTraceEnv : Environment.GetEnvironmentVariable("MM3_EXECBUDGETTRACE") == "1";
        bool childTrace = !ownsTaskEntry && (FastExecEnabled ? s_childTraceEnv : Environment.GetEnvironmentVariable("MM3_EXECCHILDTRACE") == "1");
        try
        {
            while (steps < s_stepBudget)
            {
                if (!driver.Step(ctx, trace: budgetTrace))
                {
                    break;
                }

                steps++;

                if (childTrace)
                {
                    Console.Error.WriteLine($"CHILD step={steps} depth={driver.Depth} top=0x{driver.TopResumePC:X8} " +
                        $"paused={driver.Paused} save=0x{driver.PendingContextSavePc:X8} sw=0x{driver.PendingSwitchBlock:X8}");
                }

                if (ownsTaskEntry && PersistentEnabled)
                {
                    // Guest scheduler mechanism: ContextSave records a checkpoint and returns 0; the guest
                    // scheduler keeps running. ContextRestore hands control to the target task's driver.
                    if (driver.PendingContextSavePc is uint savePc && savePc != 0)
                    {
                        uint saveBlock = ctx.R0;
                        driver.ClearPendingContextSave();
                        if (saveBlock == 0)
                        {
                            saveBlock = block;
                        }

                        if (saveBlock != block)
                        {
                            if (TryRekeyDriver(ref taskKey, saveBlock, driver))
                            {
                                block = saveBlock;
                                t_activeBlock = block;
                            }
                        }

                        driver.SaveCheckpoint(saveBlock, savePc);
                        Log($"context-save block=0x{saveBlock:X8} depth={driver.Depth} resume=0x{savePc:X8}");
                        // S1 uses the bridge-owned context layout (B1). Running the guest SaveContext body through
                        // an explicit driver is unsafe: its `bx lr` resumes at an interior PC whose generated
                        // `returnAddress` is the resume PC, turning the epilogue into a TailCall into the scheduler.
                        // The layout is small and fully documented (see FUN_020036F8), so the bridge writes it.
                        SaveContextToBlock(ctx, saveBlock, savePc);
                        // Lab-only (MM3_SCHEDROT=1): the guest scheduler FUN_02003118 takes the task-list head at
                        // [0x02113A84+0x8] and never advances it, so it re-saves the same task forever (A1.161).
                        // On hardware the save routine FUN_020036F8 also relinks that task to the tail (the +0x68
                        // chain), which this ContextSave replacement omits. Rotate here so the next pass sees the
                        // following task. Default off: production keeps the shipped behaviour.
                        if (RotateSchedulerTask)
                        {
                            RotateSchedulerTaskToTail(saveBlock);
                        }

                        if (Environment.GetEnvironmentVariable("MM3_SCHED2_FRAMEDUMP") == "1")
                        {
                            Console.Error.WriteLine($"S2FRAMES save block=0x{saveBlock:X8} depth={driver.Depth} " +
                                driver.DumpFrames(14));
                        }
                        ContextEvent?.Invoke("save", saveBlock, driver.Depth, savePc, ctx.R0);
                        ctx.R0 = 0;
                        continue;
                    }

                    if (driver.PendingSwitchBlock is uint targetBlock && targetBlock != 0)
                    {
                        driver.ClearPendingSwitch();
                        Log($"context-restore from=0x{block:X8} to=0x{targetBlock:X8} depth={driver.Depth}");
                        ContextEvent?.Invoke("restore", targetBlock, driver.Depth, 0, 0);

                        driver.SuspendAtCheckpoint();
                        ExecDriver target = GetOrCreateTargetDriver(ctx, targetBlock);
                        driver = target;
                        taskKey = (ctx.Processor, targetBlock);
                        block = targetBlock;
                        t_active = driver;
                        t_activeBlock = block;
                        // B1: load the target's guest context (CPU registers/CPSR/SP) from its block,
                        // then inject the SaveContext second-return value r0=1 at the checkpoint.
                        LoadContextFromBlock(ctx, targetBlock);
                        if (driver.SavedCheckpoint is not null)
                        {
                            driver.ResumeAtCheckpoint(ctx, 1);
                            ContextEvent?.Invoke("resume", block, driver.Depth,
                                driver.SavedCheckpoint!.Value.ResumePc, 1);
                            Log($"context-switch resume block=0x{block:X8} depth={driver.Depth} " +
                                $"resume=0x{driver.SavedCheckpoint!.Value.ResumePc:X8} r0=1");
                        }
                        else
                        {
                            driver.Resume();
                            ContextEvent?.Invoke("start", block, driver.Depth, 0, 0);
                            Log($"context-switch start block=0x{block:X8} depth={driver.Depth}");
                        }
                        continue;
                    }
                }

                // Drive production event processing alongside the explicit driver. Guest wait loops poll flags that
                // only IRQs/timers set; without this the chain spins in a wait loop until the step budget expires.
                if (!ContextSwitchActive && (steps & 63) == 0)
                {
                    long tEv0 = PerfProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    cpu.HandleEvents(ctx, null);
                    if (PerfProfileEnabled)
                    {
                        s_perfHandleEventsTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tEv0;
                        s_perfHandleEventsCount++;
                    }
                    if (budgetTrace && (steps & 4095) == 0)
                    {
                        long c9 = SystemClock.CyclesOf(Processor.ARM9);
                        long c7 = SystemClock.CyclesOf(Processor.ARM7);
                        var irq9 = NTRModern.Hardware.InterruptsOf(Processor.ARM9);
                        Console.Error.WriteLine($"EXECPUMP step={steps} c9={c9} c7={c7} " +
                            $"if9=0x{irq9.IF:X8} ie9=0x{irq9.IE:X8} pending={irq9.IsPending} " +
                            $"handoffs={SystemClock.HandOffs} " +
                            $"[02115C7C]=0x{cpu.Peek32(0x02115C7Cu):X8}");
                    }
                }
            }

            if (steps >= s_stepBudget)
            {
                if (budgetTrace)
                {
                    var tail = driver.Trace.Split('\n').TakeLast(15);
                    Console.Error.WriteLine($"EXECBUDGET at 0x{key:X8} block=0x{block:X8} depth={driver.Depth} last steps:");
                    foreach (var tl in tail) Console.Error.WriteLine("  " + tl);
                }
                throw new InvalidOperationException($"ExecBridge: step budget exceeded at 0x{key:X8} block=0x{block:X8}");
            }

            if (driver.Paused)
            {
                // A chain can discover its guest block only after it has performed OS_SaveContext. If the driver was
                // created as the root chain (block 0) and the activation now names a guest block, adopt it here so
                // the next entry of this task finds the SAME driver (identity stability across the first yield).
                if (ownsTaskEntry && block == 0)
                {
                    uint discovered = CurrentBlock(ctx);
                    if (discovered != 0 && TryRekeyDriver(ref taskKey, discovered, driver))
                    {
                        block = discovered;
                        t_activeBlock = block;
                    }
                }

                uint yieldPc = driver.TopResumePC;
                Log($"yield block=0x{block:X8} entry=0x{key:X8} pc=0x{yieldPc:X8} depth={driver.Depth} reused={reused}");
                // Keep the paused driver cached so Resume continues its saved frames. The Block field is the same
                // guest-task identity used above, so Boot.StartLoop records it as LoopCurrentBlock and the next
                // entry of this task selects this driver (never another task's).
                s_lastYieldCallerLr = ctx.R14;
                throw new ThreadYield(yieldPc, block, 0, ctx.R13, ctx.CPSR, ctx.R14);
            }

            // Chain returned to empty: this task's execution is done; drop its cached driver.
            if (ownsTaskEntry && PersistentEnabled && driver.Depth == 0)
            {
                s_drivers.Remove(taskKey);
                Log($"drop (returned) block=0x{block:X8} entry=0x{key:X8}");
            }
        }
        finally
        {
            t_active = previousActive;
            t_activeBlock = previousBlock;
            t_depth = previousDepth;
        }
    }

    /// <summary>Move a driver from its old task key to the guest block named by OS_SaveContext. The driver
    /// instance is preserved (its frames are the point). Returns false on a conflict.</summary>
    private static bool TryRekeyDriver(ref (Processor Processor, uint Block) taskKey, uint block, ExecDriver driver)
    {
        var newKey = (taskKey.Processor, block);
        if (newKey == taskKey)
        {
            return true;
        }

        if (s_drivers.TryGetValue(newKey, out var existing) && !ReferenceEquals(existing, driver))
        {
            Log($"REKEY-CONFLICT old=0x{taskKey.Block:X8} new=0x{block:X8} (existing driver kept)");
            return false;
        }

        s_drivers.Remove(taskKey);
        s_drivers[newKey] = driver;
        Log($"rekey old=0x{taskKey.Block:X8} new=0x{block:X8} depth={driver.Depth}");
        taskKey = newKey;
        return true;
    }

    /// <summary>B1: write the guest's CPU context into a task block in the layout FUN_020036F8 produces
    /// (CPSR, r0..r14, link, SVC SP). Hardware DMA/IRQ state at +0x48 is not saved in S1.</summary>
    private static void SaveContextToBlock(RecompContext ctx, uint block, uint savePc)
    {
        var cpu = ctx.Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7;
        // The generated ContextSave result replaced the `blx`, so ctx.R14 is the caller's LR, not this call's
        // return address. The guest body would have had R14 = savePc|1 at this point.
        ctx.R14 = savePc | 1u;
        cpu.Write32(block + 0x00u, ctx.CPSR);
        cpu.Write32(block + 0x04u, ctx.R0);
        cpu.Write32(block + 0x08u, ctx.R1);
        cpu.Write32(block + 0x0Cu, ctx.R2);
        cpu.Write32(block + 0x10u, ctx.R3);
        cpu.Write32(block + 0x14u, ctx.R4);
        cpu.Write32(block + 0x18u, ctx.R5);
        cpu.Write32(block + 0x1Cu, ctx.R6);
        cpu.Write32(block + 0x20u, ctx.R7);
        cpu.Write32(block + 0x24u, ctx.R8);
        cpu.Write32(block + 0x28u, ctx.R9);
        cpu.Write32(block + 0x2Cu, ctx.R10);
        cpu.Write32(block + 0x30u, ctx.R11);
        cpu.Write32(block + 0x34u, ctx.R12);
        cpu.Write32(block + 0x38u, ctx.R13);
        cpu.Write32(block + 0x3Cu, ctx.R14);
        cpu.Write32(block + 0x40u, 0x02003740u);          // restore trampoline link (layout fidelity)
        cpu.Write32(block + 0x44u, ctx.GetBankedR13(0x13u)); // SVC SP
        Log($"context-save-layout block=0x{block:X8} cpsr=0x{ctx.CPSR:X8} sp=0x{ctx.R13:X8} " +
            $"svcsp=0x{ctx.GetBankedR13(0x13u):X8}");
    }

    /// <summary>B1: load a task block's CPU context (CPSR, r0..r14, SVC SP) into the live context.</summary>
    private static void LoadContextFromBlock(RecompContext ctx, uint block)
    {
        var cpu = ctx.Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7;
        uint cpsr = cpu.Peek32(block + 0x00u);
        uint r13 = cpu.Peek32(block + 0x38u);
        uint r14 = cpu.Peek32(block + 0x3Cu);
        uint svcSp = cpu.Peek32(block + 0x44u);
        ctx.WriteCPSR(cpsr, 0xF);
        ctx.R0 = cpu.Peek32(block + 0x04u);
        ctx.R1 = cpu.Peek32(block + 0x08u);
        ctx.R2 = cpu.Peek32(block + 0x0Cu);
        ctx.R3 = cpu.Peek32(block + 0x10u);
        ctx.R4 = cpu.Peek32(block + 0x14u);
        ctx.R5 = cpu.Peek32(block + 0x18u);
        ctx.R6 = cpu.Peek32(block + 0x1Cu);
        ctx.R7 = cpu.Peek32(block + 0x20u);
        ctx.R8 = cpu.Peek32(block + 0x24u);
        ctx.R9 = cpu.Peek32(block + 0x28u);
        ctx.R10 = cpu.Peek32(block + 0x2Cu);
        ctx.R11 = cpu.Peek32(block + 0x30u);
        ctx.R12 = cpu.Peek32(block + 0x34u);
        ctx.R13 = r13;
        ctx.R14 = r14;
        ctx.SetBankedR13(0x13u, svcSp);
        Log($"context-load block=0x{block:X8} cpsr=0x{cpsr:X8} sp=0x{r13:X8} lr=0x{r14:X8} svcsp=0x{svcSp:X8}");
    }

    /// <summary>Find the driver for a RestoreContext target, or create one at the new thread's entry
    /// (`[block+0x40] - 4`, written by FUN_0200368C).</summary>
    private static ExecDriver GetOrCreateTargetDriver(RecompContext ctx, uint block)
    {
        var key = (ctx.Processor, block);
        if (s_drivers.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (NewThreadResolver?.Invoke(block) is { } resolved)
        {
            var driver = NewDriver();
            driver.Start(resolved.Entry & ~1u, resolved.Lr);
            s_drivers[key] = driver;
            ContextEvent?.Invoke("new-thread", block, 1, resolved.Entry, 0);
            Log($"new-thread block=0x{block:X8} entry=0x{resolved.Entry:X8} lr=0x{resolved.Lr:X8} (resolver)");
            return driver;
        }

        var cpu = ctx.Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7;
        uint link = 0, exitLr = 0;
        try
        {
            link = cpu.Peek32(block + 0x40u);
            exitLr = cpu.Peek32(block + 0x3Cu);
        }
        catch (NotSupportedException)
        {
        }

        uint entry = (link & ~1u) - 4u;
        if (entry is < 0x02000000u or >= 0x04000000u)
        {
            throw new InvalidOperationException(
                $"ExecBridge: no start entry for guest block 0x{block:X8} (link=0x{link:X8})");
        }

        var created = NewDriver();
        created.Start(entry, exitLr);
        s_drivers[key] = created;
        ContextEvent?.Invoke("new-thread", block, 1, entry, 0);
        Log($"new-thread block=0x{block:X8} entry=0x{entry:X8} lr=0x{exitLr:X8}");
        return created;
    }

    /// <summary>Drop every cached driver owned by a guest task block (task teardown / block reuse).</summary>
    internal static void Forget(uint block)
    {
        foreach (var key in s_drivers.Keys.Where(k => k.Block == block).ToArray())
        {
            s_drivers.Remove(key);
        }
    }

    /// <summary>Diagnostics (MM3_EXECDRIVERLOG / L1 acceptance): one line per live per-task driver.</summary>
    internal static string DriverState()
    {
        var text = new StringBuilder($"EXECDRIVERS n={s_drivers.Count}");
        // Snapshot before enumerating: DriverState() is called from the host's dump path while the guest thread can
        // still create/drop drivers, and a live Dictionary enumeration threw "Collection was modified" mid-run
        // (A1.209). A diagnostic must never take the run down.
        (Processor Processor, uint Block)[] keys;
        try
        {
            keys = s_drivers.Keys.ToArray();
        }
        catch (InvalidOperationException)
        {
            return text.ToString();
        }

        foreach (var key in keys)
        {
            var (processor, block) = key;
            if (!s_drivers.TryGetValue(key, out var driver))
            {
                continue;
            }

            text.Append($"\n  cpu={processor} block=0x{block:X8} depth={driver.Depth} " +
                $"paused={driver.Paused} top=0x{driver.TopResumePC:X8} " +
                $"frames={driver.DumpFrames(10)}");
        }
        if (PerfProfileEnabled)
        {
            double freq = System.Diagnostics.Stopwatch.Frequency;
            double stepMs = s_perfStepTotalTicks * 1000.0 / freq;
            double funcMs = s_perfFuncTicks * 1000.0 / freq;
            double ovhMs = stepMs - funcMs;
            double newDrvMs = s_perfNewDriverTicks * 1000.0 / freq;
            double evMs = s_perfHandleEventsTicks * 1000.0 / freq;
            double cpuSec = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;
            text.Append($"\nPERF_PROFILE steps={s_perfStepCount} stepMs={stepMs:F1} funcMs={funcMs:F1} stepOvhMs={ovhMs:F1} " +
                $"newDriver={s_perfNewDriverCount}({newDrvMs:F1}ms) handleEvents={s_perfHandleEventsCount}({evMs:F1}ms) " +
                $"hostCpu={cpuSec:F2}s c9={SystemClock.CyclesOf(Processor.ARM9)} c7={SystemClock.CyclesOf(Processor.ARM7)} " +
                $"handoffs={SystemClock.HandOffs} pairWakes={SystemClock.PairWakes} spins={SystemClock.Spins}");
            foreach (var kv in s_perfByFunc.OrderByDescending(x => x.Value.Ticks).Take(15))
            {
                double ms = kv.Value.Ticks * 1000.0 / freq;
                double usPerCall = kv.Value.Calls > 0 ? (ms * 1000.0 / kv.Value.Calls) : 0;
                double pct = funcMs > 0 ? (ms * 100.0 / funcMs) : 0;
                text.Append($"\n  PERF_FN 0x{kv.Key:X8} ms={ms:F1} ({pct:F1}%) calls={kv.Value.Calls} us/call={usPerCall:F2}");
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// L1 self-test: two guest tasks on the SAME host thread must own different drivers and independent frame
    /// stacks, survive alternating Yield/Resume 100 times, resume at the saved PC (not the function entry), keep
    /// TailCall depth constant, and leave no cached driver after they return. Runs through the real Run()/Pump()
    /// path with a deterministic block override (MM3_EXECBRIDGETEST=1).
    /// </summary>
    internal static string SelfTest()
    {
        const uint A1 = 0x02030000, A2 = 0x02030020, A1_RESUME = 0x02030004, A2_RESUME = 0x02030024;
        const uint B1 = 0x02030040, B2 = 0x02030060, B1_RESUME = 0x02030044, B2_RESUME = 0x02030064;
        const uint T1 = 0x02030080, T2 = 0x020300A0, T2_RESUME = 0x020300A4;
        const uint BLOA = 0x0211A000, BLOB = 0x0211B000, BLOT = 0x0211C000;

        int iterations = 100;
        int a1Entry = 0, a1Resume = 0, a2Entry = 0, a2Resume = 0;
        int b1Entry = 0, b1Resume = 0, b2Entry = 0, b2Resume = 0;
        int t1Calls = 0, t2Entry = 0, t2Resume = 0;
        var trace = new List<string>();
        int failures = 0;

        // Save the live registry so a production run is unaffected if the test is only diagnostic.
        var savedEntries = new Dictionary<uint, ExecFunc>(s_entries);
        var savedResume = new Dictionary<uint, uint>(s_resumeOwner);
        var savedDrivers = new Dictionary<(Processor, uint), ExecDriver>(s_drivers);
        bool savedPersistent = s_testPersistent;
        uint savedBlock = s_testBlock;

        s_entries.Clear();
        s_resumeOwner.Clear();
        s_drivers.Clear();
        s_testPersistent = true;
        s_testBlock = BLOA;

        // Task A: A1 --Call--> A2 --Yield--> (resume) A2 returns, A1 returns.
        s_entries[A1] = (c, pc) =>
        {
            if (pc == A1_RESUME) { a1Resume++; return new ExecResult(ExecResultKind.Return); }
            a1Entry++;
            return new ExecResult(ExecResultKind.Call, A2, A1_RESUME);
        };
        s_entries[A2] = (c, pc) =>
        {
            if (pc == A2_RESUME) { a2Resume++; return new ExecResult(ExecResultKind.Return); }
            a2Entry++;
            return new ExecResult(ExecResultKind.Yield, A2_RESUME);
        };
        // Task B: same shape, different block.
        s_entries[B1] = (c, pc) =>
        {
            if (pc == B1_RESUME) { b1Resume++; return new ExecResult(ExecResultKind.Return); }
            b1Entry++;
            return new ExecResult(ExecResultKind.Call, B2, B1_RESUME);
        };
        s_entries[B2] = (c, pc) =>
        {
            if (pc == B2_RESUME) { b2Resume++; return new ExecResult(ExecResultKind.Return); }
            b2Entry++;
            return new ExecResult(ExecResultKind.Yield, B2_RESUME);
        };
        // Task T: TailCall must replace the frame (depth stays 1), then Yield.
        s_entries[T1] = (c, pc) =>
        {
            t1Calls++;
            return new ExecResult(ExecResultKind.TailCall, T2);
        };
        s_entries[T2] = (c, pc) =>
        {
            if (pc == T2_RESUME) { t2Resume++; return new ExecResult(ExecResultKind.Return); }
            t2Entry++;
            return new ExecResult(ExecResultKind.Yield, T2_RESUME);
        };

        var ctx = new RecompContext(Processor.ARM9);
        int tid = Environment.CurrentManagedThreadId;
        int clrStart = new System.Diagnostics.StackTrace().FrameCount;
        int clrMax = clrStart;
        var failureLog = new List<string>();
        string Fail(string why) { failures++; if (failureLog.Count < 12) failureLog.Add(why); return why; }
        var notes = new List<string>();

        try
        {
            ThreadYield FirstYield(uint block, uint entry)
            {
                s_testBlock = block;
                try
                {
                    Run(ctx, entry);
                }
                catch (ThreadYield y)
                {
                    return y;
                }
                throw new InvalidOperationException("expected a yield");
            }

            for (int i = 0; i < iterations; i++)
            {
                var ya = FirstYield(BLOA, A1);
                if (ya.Block != BLOA) notes.Add($"iter {i}: A yield block=0x{ya.Block:X8}");
                var yb = FirstYield(BLOB, B1);
                if (yb.Block != BLOB) notes.Add($"iter {i}: B yield block=0x{yb.Block:X8}");

                if (!s_drivers.TryGetValue((Processor.ARM9, BLOA), out var da) || da.Depth != 2)
                    Fail($"iter {i}: A driver missing/depth wrong");
                if (!s_drivers.TryGetValue((Processor.ARM9, BLOB), out var db) || db.Depth != 2)
                    Fail($"iter {i}: B driver missing/depth wrong");
                if (s_drivers.TryGetValue((Processor.ARM9, BLOA), out da) &&
                    s_drivers.TryGetValue((Processor.ARM9, BLOB), out db) && ReferenceEquals(da, db))
                    Fail($"iter {i}: A and B share one driver");

                // Resume each task at the exact PC its Yield reported (what the production adapter does).
                s_testBlock = BLOA;
                if (ya.PC != A2_RESUME) Fail($"iter {i}: A yield pc=0x{ya.PC:X8}");
                Run(ctx, A2, ya.PC);
                if (s_drivers.ContainsKey((Processor.ARM9, BLOA))) Fail($"iter {i}: A driver not dropped after return");

                s_testBlock = BLOB;
                if (yb.PC != B2_RESUME) Fail($"iter {i}: B yield pc=0x{yb.PC:X8}");
                Run(ctx, B2, yb.PC);
                if (s_drivers.ContainsKey((Processor.ARM9, BLOB))) Fail($"iter {i}: B driver not dropped after return");

                int clr = new System.Diagnostics.StackTrace().FrameCount;
                if (clr > clrMax) clrMax = clr;
            }

            // TailCall depth: 1 frame, no growth.
            var yt = FirstYield(BLOT, T1);
            if (!s_drivers.TryGetValue((Processor.ARM9, BLOT), out var dt)) Fail("T driver missing");
            else if (dt.Depth != 1) Fail($"T depth={dt.Depth} after TailCall (expected 1)");
            s_testBlock = BLOT;
            Run(ctx, T2, yt.PC);
            if (s_drivers.ContainsKey((Processor.ARM9, BLOT))) Fail("T driver not dropped after return");

            trace.Add($"A1={a1Entry}/{a1Resume} A2={a2Entry}/{a2Resume} " +
                      $"B1={b1Entry}/{b1Resume} B2={b2Entry}/{b2Resume} " +
                      $"T1={t1Calls} T2={t2Entry}/{t2Resume}");
            if (a1Entry != iterations) Fail($"A1 entry calls={a1Entry} expected {iterations}");
            if (a1Resume != iterations) Fail($"A1 CallerResume hits={a1Resume} expected {iterations}");
            if (a2Entry != iterations) Fail($"A2 entry calls={a2Entry} expected {iterations} (entry must run once)");
            if (a2Resume != iterations) Fail($"A2 resume calls={a2Resume} expected {iterations}");
            if (b1Entry != iterations) Fail($"B1 entry calls={b1Entry} expected {iterations}");
            if (b1Resume != iterations) Fail($"B1 CallerResume hits={b1Resume} expected {iterations}");
            if (b2Entry != iterations) Fail($"B2 entry calls={b2Entry} expected {iterations}");
            if (b2Resume != iterations) Fail($"B2 resume calls={b2Resume} expected {iterations}");
            if (t1Calls != 1) Fail($"T1 calls={t1Calls} expected 1");
            if (t2Entry != 1) Fail($"T2 entry calls={t2Entry} expected 1 (TailCall must not re-run it)");
            if (t2Resume != 1) Fail($"T2 resume calls={t2Resume} expected 1");
            if (Environment.CurrentManagedThreadId != tid)
                Fail($"test changed host thread {tid}->{Environment.CurrentManagedThreadId}");
            if (s_drivers.Count != 0) Fail($"driver table not empty after all chains returned ({s_drivers.Count})");
            if (clrMax - clrStart > 8) Fail($"CLR stack grew {clrStart}->{clrMax}");
        }
        catch (Exception error)
        {
            Fail($"exception {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            s_entries.Clear();
            foreach (var pair in savedEntries) s_entries[pair.Key] = pair.Value;
            s_resumeOwner.Clear();
            foreach (var pair in savedResume) s_resumeOwner[pair.Key] = pair.Value;
            s_drivers.Clear();
            foreach (var pair in savedDrivers) s_drivers[pair.Key] = pair.Value;
            s_testPersistent = savedPersistent;
            s_testBlock = savedBlock;
        }

        string head = failures == 0
            ? $"PASS: {iterations} alternating A/B rounds on one host thread (tid={tid}), " +
              $"distinct per-block drivers, depth 2/2, TailCall depth 1, constant CLR stack ({clrStart}->{clrMax})"
            : $"FAIL: {failures} failure(s): {string.Join(" | ", failureLog)}";
        if (notes.Count > 0) head += " | " + string.Join("; ", notes.Take(8));
        return head + " | " + string.Join(" ", trace);
    }

    /// <summary>
    /// S0.5 self-test: model the guest scheduler's SaveContext / RestoreContext cycle on one host thread.
    /// Task A runs A1->A2->A3, A3 saves (first return 0), A3 restores B; B starts on its own driver, sets a shared
    /// flag, saves, restores A; A resumes at its checkpoint with r0=1, sees the flag, and unwinds its three frames.
    /// Verifies checkpoint depth/ResumePC, rekey identity, driver isolation, r0=1, and 100 rounds.
    /// </summary>
    internal static string SchedulerSelfTest()
    {
        const uint A1 = 0x02031000, A1_RET = 0x02031004;
        const uint A2 = 0x02031020, A2_RET = 0x02031024;
        const uint A3 = 0x02031040, A_SAVE_RET = 0x02031060;
        const uint B1 = 0x02031080, B_SAVE_RET = 0x020310A0;
        const uint BLOCK_A = 0x0211A000, BLOCK_B = 0x0211B000;
        const int rounds = 100;

        var savedEntries = new Dictionary<uint, ExecFunc>(s_entries);
        var savedResume = new Dictionary<uint, uint>(s_resumeOwner);
        var savedDrivers = new Dictionary<(Processor, uint), ExecDriver>(s_drivers);
        bool savedPersistent = s_testPersistent;
        uint savedBlock = s_testBlock;
        ExecFunc? savedSave = ContextSaveHandler;
        ExecFunc? savedRestore = ContextRestoreHandler;
        var savedResolver = NewThreadResolver;

        s_entries.Clear();
        s_resumeOwner.Clear();
        s_drivers.Clear();
        s_testPersistent = true;
        s_testBlock = 0;

        ExecFunc fakeSave = (c, pc) => new ExecResult(ExecResultKind.Return);
        ExecFunc fakeRestore = (c, pc) => new ExecResult(ExecResultKind.Return);
        RegisterContextHandlers(fakeSave, fakeRestore);
        NewThreadResolver = block => block == BLOCK_B ? (B1, 0u) : null;

        var ctx = new RecompContext(Processor.ARM9);
        int tid = Environment.CurrentManagedThreadId;
        int clrStart = new System.Diagnostics.StackTrace().FrameCount;
        int clrMax = clrStart;
        int failures = 0;
        var failureLog = new List<string>();
        void Fail(string why) { failures++; if (failureLog.Count < 10) failureLog.Add(why); }

        try
        {
            for (int round = 0; round < rounds; round++)
            {
                s_drivers.Clear();
                bool bFlag = false;
                uint aResumeValue = 0xFFFFFFFF;
                bool aSawFlag = false;
                ExecDriver? aBefore = null, aAtB = null, bAtSave = null;
                int a1Returns = 0, a2Returns = 0;

                s_entries[A1] = (c, pc) =>
                {
                    if (pc == A1_RET) { a1Returns++; return new ExecResult(ExecResultKind.Return); }
                    return new ExecResult(ExecResultKind.Call, A2, A1_RET);
                };
                s_entries[A2] = (c, pc) =>
                {
                    if (pc == A2_RET) { a2Returns++; return new ExecResult(ExecResultKind.Return); }
                    return new ExecResult(ExecResultKind.Call, A3, A2_RET);
                };
                s_entries[A3] = (c, pc) =>
                {
                    if (pc == 0)
                    {
                        if (TryGetDriver(0, out var driverAtRoot)) aBefore = driverAtRoot;
                        c.R0 = BLOCK_A;
                        return new ExecResult(ExecResultKind.ContextSave, A_SAVE_RET);
                    }
                    if (pc == A_SAVE_RET)
                    {
                        if (c.R0 == 0)
                        {
                            c.R0 = BLOCK_B;
                            return new ExecResult(ExecResultKind.ContextRestore, BLOCK_B);
                        }
                        aResumeValue = c.R0;
                        aSawFlag = bFlag;
                        return new ExecResult(ExecResultKind.Return);
                    }
                    return new ExecResult(ExecResultKind.Return);
                };
                s_entries[B1] = (c, pc) =>
                {
                    if (pc == 0)
                    {
                        bFlag = true;
                        if (TryGetDriver(BLOCK_A, out var driverAtA)) aAtB = driverAtA;
                        c.R0 = BLOCK_B;
                        return new ExecResult(ExecResultKind.ContextSave, B_SAVE_RET);
                    }
                    if (pc == B_SAVE_RET)
                    {
                        if (TryGetDriver(BLOCK_B, out var driverAtB)) bAtSave = driverAtB;
                        if (c.R0 == 0)
                        {
                            c.R0 = BLOCK_A;
                            return new ExecResult(ExecResultKind.ContextRestore, BLOCK_A);
                        }
                        return new ExecResult(ExecResultKind.Return);
                    }
                    return new ExecResult(ExecResultKind.Return);
                };

                try
                {
                    Run(ctx, A1);
                }
                catch (Exception error)
                {
                    Fail($"round {round}: exception {error.GetType().Name}: {error.Message}");
                    continue;
                }

                if (aBefore is null) Fail($"round {round}: A driver not found under block 0 before save");
                if (aAtB is null) Fail($"round {round}: A driver not found under BLOCK_A after rekey");
                if (aBefore is not null && aAtB is not null && !ReferenceEquals(aBefore, aAtB))
                    Fail($"round {round}: rekey changed the driver instance");
                if (TryGetDriver(0, out _)) Fail($"round {round}: old key block 0 still present after rekey");
                if (bAtSave is null) Fail($"round {round}: B driver not found");
                if (aBefore is not null && bAtSave is not null && ReferenceEquals(aBefore, bAtSave))
                    Fail($"round {round}: B shares A's driver");
                if (aResumeValue != 1) Fail($"round {round}: A resumed with r0={aResumeValue} (expected 1)");
                if (!aSawFlag) Fail($"round {round}: A did not observe B's flag before resuming");
                if (a1Returns != 1 || a2Returns != 1)
                    Fail($"round {round}: CallerResume unwinds A1={a1Returns} A2={a2Returns} (expected 1/1)");
                if (aBefore?.SavedCheckpoint is not { } cp)
                    Fail($"round {round}: A has no checkpoint");
                else
                {
                    if (cp.Block != BLOCK_A) Fail($"round {round}: checkpoint block=0x{cp.Block:X8}");
                    if (cp.Depth != 3) Fail($"round {round}: checkpoint depth={cp.Depth} (expected 3)");
                    if (cp.ResumePc != A_SAVE_RET) Fail($"round {round}: checkpoint resume=0x{cp.ResumePc:X8}");
                }
                if (bAtSave?.SavedCheckpoint is not { } cpB)
                    Fail($"round {round}: B has no checkpoint");
                else if (cpB.Depth != 1)
                    Fail($"round {round}: B checkpoint depth={cpB.Depth} (expected 1, must not inherit A)");

                int clr = new System.Diagnostics.StackTrace().FrameCount;
                if (clr > clrMax) clrMax = clr;
            }

            if (Environment.CurrentManagedThreadId != tid) Fail("test changed host thread");
            if (clrMax - clrStart > 8) Fail($"CLR stack grew {clrStart}->{clrMax}");
        }
        catch (Exception error)
        {
            Fail($"exception {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            s_entries.Clear();
            foreach (var pair in savedEntries) s_entries[pair.Key] = pair.Value;
            s_resumeOwner.Clear();
            foreach (var pair in savedResume) s_resumeOwner[pair.Key] = pair.Value;
            s_drivers.Clear();
            foreach (var pair in savedDrivers) s_drivers[pair.Key] = pair.Value;
            s_testPersistent = savedPersistent;
            s_testBlock = savedBlock;
            ContextSaveHandler = savedSave;
            ContextRestoreHandler = savedRestore;
            NewThreadResolver = savedResolver;
        }

        return failures == 0
            ? $"PASS: {rounds} Save/Restore rounds on one host thread (tid={tid}), rekey identity preserved, " +
              "checkpoint depth 3/resume 0x02031060, r0=1 on second return, B independent (depth 1), " +
              $"constant CLR stack ({clrStart}->{clrMax})"
            : $"FAIL: {failures} failure(s): {string.Join(" | ", failureLog)}";
    }
}
