using NTRModern;

namespace LibRecomp;

internal sealed class Threads(CPU cpu)
{
    // Fiber mode: hand the recompiler's control-flow state (unwind stack, tail-call frames) to GuestFibers so it can
    // be saved per fiber on switch. Registered per Threads instance (one per CPU, each on its own host thread); the
    // callbacks close over this CPU's Functions instance. Field initializer runs for its side effect at construction.
    private readonly bool _flowRegistered = FiberCtx && Register(cpu);

    private static bool Register(CPU c)
    {
        GuestFibers.RegisterFlowTracking(
            () => c.Functions.SaveFlowState(),
            state =>
            {
                if (state is Functions.FlowState flow)
                {
                    c.Functions.RestoreFlowState(flow);
                }
            });
        return true;
    }

    // The ARM7 thread context block, verified by dumping a live block at 0x037FCC18 (`MM3_CTXLOG=1`):
    //   +0x00 CPSR, +0x04..0x38 r0-r14 + user SP, +0x3C user LR, +0x40 resume PC (the OS switch stub),
    //   +0x44 the SVC-mode SP. The restore the game runs leaves `ctx.R13` holding either stack depending on the
    //   path, so sp is recorded but is *not* part of the match key (see `_stopped`).
    // Both CPUs use the same thread-context shape: sp at +0x38, lr at +0x3C, pc+4 at +0x40 (verified from the CTXSAVE
    // dumps of both CPUs, PC_REPORT §122 — an earlier attempt to give the ARM9 different offsets was wrong).
    private const uint ContextSP = 0x38;
    private const uint ContextPCPlus4 = 0x40;

    // A game thread can be parked at the same (PC, SP) as another one (both idle at the same switch point), so a
    // key holds a stack of parked host threads. Replacing instead of stacking throws away a live C# stack.
    // Keyed by resume PC only: several ARM7 threads park at the same OS switch stub (0x037FCC48) and the sp the
    // game restores into `ctx.R13` before the exception return is the SVC stack on some paths and the user stack on
    // others, so an (pc, sp) key missed more often than it matched. The most recent park for a PC is resumed first.
    private readonly Dictionary<uint, List<(uint SP, SystemClock.HostThread Thread)>> _stopped = [];
    private readonly Dictionary<SystemClock.HostThread, (uint PC, uint SP)> _saved = [];

    // A game thread's identity is its context block (each thread owns exactly one), which the OS passes to
    // `OS_SaveContext` and `OS_RestoreContext`. Parking and resuming by block is exact; matching on (PC, SP)
    // could not tell apart several threads parked at the same switch stub.
    private readonly Dictionary<SystemClock.HostThread, uint> _blockOf = [];

    /// <summary>Phase 1 of the Guest/Host context separation (PC_REPORT §1067): the reverse of <see cref="_blockOf"/>,
    /// so a restore can find the activation that owns a guest context block WITHOUT writing a host token into the
    /// guest's saved-PC slot. Bookkeeping only for now - it does not change any behaviour.</summary>
    private readonly Dictionary<uint, SystemClock.HostThread> _activationOfBlock = [];
    private uint _restoringBlock;

    // Optional (MM3_TOKENS=1): give every guest thread a synthetic "resume address" (a token in an unmapped range)
    // and store it as the suspended thread's PC. Restoring that context and doing `subs pc,lr,#4` then lands on the
    // token, which identifies the thread exactly — the same trick the FFCCEOT-Recomp runtime uses with fibers
    // (`OS_SaveContext` stores `current_token() + 4`), without needing OS fibers here.
    private const uint TokenBase = 0xEE000000u;
    private readonly Dictionary<SystemClock.HostThread, uint> _tokenOf = [];

    // Experiment (MM3_BLOCKTOKENS=1): key the resume token on the *guest context block* instead of the host
    // activation. With one activation every SaveContext wrote the same token, so the two guest threads the game
    // creates ended up indistinguishable and every switch resumed "itself" (PC_REPORT §1044.3).
    private readonly Dictionary<uint, uint> _tokenOfBlock = [];

    private static int s_blockTokenLog;

    /// <summary>Diagnostic only, default OFF. Keying the resume token on the guest context block made the two guest
    /// threads distinguishable and produced real switches (PC_REPORT §1045.11), but it also writes a host token into
    /// the guest's saved-PC slot (+0x40), which then no longer matches the reference (PC_REPORT §1067/§1068). Phase 1
    /// therefore keeps the guest PC intact and leaves this experiment opt-in.</summary>
    private static readonly bool BlockTokens = Environment.GetEnvironmentVariable("MM3_BLOCKTOKENS") == "1";
    private readonly Dictionary<uint, SystemClock.HostThread> _parkedByToken = [];
    private uint _nextToken = TokenBase;

    /// <summary>Fiber model: the guest's real resume PC, captured before the token overwrites the saved-PC slot.</summary>
    private readonly Dictionary<uint, uint> _realPcOfBlock = [];
    private readonly Dictionary<uint, uint> _blockOfToken = [];
    private static int s_fiberLog;

    public static readonly bool Tokens = Environment.GetEnvironmentVariable("MM3_TOKENS") == "1";

    /// <summary>
    /// Guest-thread fiber model (MM3_FIBERCTX=1). Each guest OS thread runs on its own host fiber, so a guest context
    /// switch suspends the recompiled C# call chain in place instead of unwinding it with a ThreadYield exception or a
    /// host-thread hand-off (FFCCEOT-Recomp / DS-Kart-Recompiled model). Requires MM3_TOKENS=1 and MM3_BLOCKTOKENS=1:
    /// the token stored in the saved-PC slot is what identifies the fiber to resume.
    /// </summary>
    private static readonly bool FiberCtx = Environment.GetEnvironmentVariable("MM3_FIBERCTX") == "1";

    /// <summary>
    /// Host-thread context model (MM3_CTXHOST=1). The LOOP9 single-loop path intercepts every guest task switch at
    /// the block boundary, so all guest threads run on one host activation (creates=0, every token maps to the same
    /// thread) and a switch back is a self-handoff no-op. This switch lets ContinueAt use its original
    /// CreateThread / ResumeThreadAndWait path, giving each guest block its own host thread - which the CLR *does*
    /// support (unlike FiberCtx, which crashes on managed-stack switches). Mutually exclusive with FiberCtx.
    /// </summary>
    private static readonly bool CtxHost = Environment.GetEnvironmentVariable("MM3_CTXHOST") == "1"
        && !FiberCtx;

    /// <summary>
    /// Root-cause fix experiment (MM3_NOPCSET=1): do NOT overwrite the guest's saved-PC slot (context+0x40) with a
    /// host token. SESSION_SUMMARY.md gap #2 showed that pollution makes the guest context unrecoverable (a parked
    /// activation's PC is a token, so it cannot be resumed or given an interrupt). With the real PC preserved,
    /// `subs pc,lr,#4` lands on the genuine SaveContext-returns-1 address and token recognition (IsToken) no longer
    /// fires, so ContinueAt falls through to the native host-thread create/hand-off path - where each guest block can
    /// get its own activation with its C# stack preserved by the OS. Requires MM3_CTXHOST=1 (loop path must not eat
    /// the switch) and MM3_TOKENS off or harmless. Opt-in; default preserves the proven baseline.
    /// </summary>
    private static readonly bool NoPcSet = Environment.GetEnvironmentVariable("MM3_NOPCSET") == "1";

    public static bool IsToken(uint address)
    {
        uint aligned = address & ~3u;
        return Tokens && aligned >= TokenBase && aligned < TokenBase + 0x10000u;
    }

    /// <summary>Experiment (MM3_BLOCKTOKENS=1): one token per guest context block, so distinct guest threads stay
    /// distinguishable even though the port runs a single host activation (PC_REPORT §1044.4).</summary>
    private uint TokenForBlock(uint block)
    {
        if (!_tokenOfBlock.TryGetValue(block, out uint token))
        {
            token = _nextToken;
            _nextToken += 4;
            _tokenOfBlock[block] = token;
        }

        return token;
    }

    private uint TokenFor(SystemClock.HostThread thread)
    {
        if (!_tokenOf.TryGetValue(thread, out uint token))
        {
            token = _nextToken;
            _nextToken += 4;
            _tokenOf[thread] = token;
        }

        return token;
    }

    /// <summary>Resumes the guest thread a token stands for; returns when this thread runs again.</summary>
    public void ResumeFromToken(uint token)
    {
        var processor = cpu.Processor;
        uint key = token & ~3u;

        // Fiber model (MM3_FIBERCTX=1): the token identifies the guest thread whose fiber is parked inside its own
        // OS_LoadContext. Switch to that fiber so the recompiled C# call chain resumes exactly where it was
        // suspended - the behavior the reference ports get from SwitchToFiber (runtime.cpp:835 / hilos.c:148).
        if (FiberCtx && GuestFibers.Active)
        {
            // Ensure flow tracking is registered on this host thread (field initializer is not guaranteed to run).
            Register(cpu);

            if (GuestFibers.IsCurrent(key))
            {
                // Resuming our own context: OS_LoadContext already loaded our registers into the shared ctx, so just
                // return. FFCCEOT does the same (runtime.cpp:819-822) and lets the guest see "SaveContext returned 1".
                if (s_fiberLog++ < 40)
                {
                    Console.Error.WriteLine($"FCTX self-resume key=0x{key:X8}");
                }

                return;
            }

            if (GuestFibers.Has(key))
            {
                NTRModern.DebugState.ThreadSwitches++;
                GuestFibers.SwitchToExisting(key);
                return;
            }

            // A token with no fiber means a brand-new guest thread: its block has a real saved PC (captured before
            // SaveContext replaced it with the token). Start a fiber there; its body is the existing RunFrom driver.
            if (_blockOfToken.TryGetValue(key, out uint newBlock)
                && _realPcOfBlock.TryGetValue(newBlock, out uint startPc)
                && cpu.Functions.Contains(startPc))
            {
                NTRModern.DebugState.ThreadCreates++;
                GuestFibers.SwitchTo(key, startPc, () => RunFiberBody(startPc));
                if (s_fiberLog++ < 40)
                {
                    Console.Error.WriteLine($"FCTX new-fiber key=0x{key:X8} pc=0x{startPc:X8}");
                }

                return;
            }

            if (s_fiberLog++ < 40)
            {
                Console.Error.WriteLine($"FCTX no-fiber key=0x{key:X8} (falling back to host hand-off)");
            }
        }

        var current = SystemClock.CurrentThread(processor);
        uint mine = _tokenOf.TryGetValue(current, out uint own) ? own : 0;
        if (BlockTokens && s_blockTokenLog++ < 12)
        {
            Console.Error.WriteLine(
                $"BLOCKTOKENS resume token=0x{token & ~3u:X8} mine=0x{mine:X8} blocks={_tokenOfBlock.Count} "
                + $"parked={_parkedByToken.Count}");
        }
        if ((token & ~3u) == mine)
        {
            if (s_threadLog)
            {
                // Diagnostics (PC_REPORT §1035): a self-token means the scheduler asked to resume the activation that
                // is already running, so nothing switches. Report how many activations exist - with only one, every
                // token is necessarily "self" and the guest scheduler can never hand the CPU to another task.
                Console.Error.WriteLine(
                    $"THREAD token-self 0x{token & ~3u:X8} known={_tokenOf.Count} parked={_parkedByToken.Count} "
                    + $"total={_nextToken - TokenBase - 4}/{(_nextToken - TokenBase) / 4}");
            }

            return;
        }

        if (!_parkedByToken.Remove(token & ~3u, out var target))
        {
            throw new InvalidOperationException($"The {processor} resumed an unknown guest thread token 0x{token:X8}.");
        }

        if (s_threadLog)
        {
            Console.Error.WriteLine($"THREAD token-resume 0x{token & ~3u:X8}");
        }

        NTRModern.DebugState.ThreadSwitches++;
        SystemClock.ResumeThreadAndWait(processor, target);
    }

    /// <summary>Entry point for a brand-new guest fiber: run recompiled guest code at its saved PC, then park back.
    /// Kept tiny and exception-safe because it executes on a fiber with its own C# stack.</summary>
    private void RunFiberBody(uint startPc)
    {
        uint pc = startPc;
        for (int steps = 0; steps < 1_000_000; steps++)
        {
            try
            {
                cpu.Functions.RunFrom(_lastCtx ?? new RecompContext(cpu.Processor), pc);
                return;
            }
            catch (NTRModern.ThreadYield yield)
            {
                pc = yield.PC & ~1u;
                if (!cpu.Functions.Contains(pc))
                {
                    if (s_fiberLog++ < 40)
                    {
                        Console.Error.WriteLine($"FCTX body-yield-bad pc=0x{pc:X8}");
                    }

                    return;
                }
            }
            catch (NTRModern.ActivationRestart restart)
            {
                pc = restart.PC & ~1u;
            }
            catch (Exception error) when (error.GetType().Name is not ("Stopping" or "ThreadTerminated"))
            {
                if (s_fiberLog++ < 40)
                {
                    Console.Error.WriteLine($"FCTX body-stop {error.GetType().Name}: {error.Message}");
                }

                return;
            }
        }
    }

    public void Reset()
    {
        _stopped.Clear();
        _saved.Clear();
        _blockOf.Clear();
        _restoringBlock = 0;
        _realPcOfBlock.Clear();
        _blockOfToken.Clear();
        _tokenOf.Clear();
        _tokenOfBlock.Clear();
        _parkedByToken.Clear();
        _activationOfBlock.Clear();
        _nextToken = TokenBase;
        GuestFibers.Reset();
    }

    /// <summary>
    /// Diagnostic switch (MM3_CTXTRACE=1): four-point context trace required by the thread-switch audit.
    /// Nothing here changes execution; every branch below only prints. The fields keep the four coordinates
    /// distinct on purpose: GuestPC (the guest's own PC register), BlockPC (generated basic-block address),
    /// ResumePC (where the restored context says to continue) and HostContinuation (the C# frame that will run).
    /// </summary>
    private static readonly bool CtxTrace = Environment.GetEnvironmentVariable("MM3_CTXTRACE") == "1";
    private static int s_ctxTraceCount;

    /// <summary>
    /// The C# frame currently executing. Opt-in via MM3_CTXTRACE_STACK=1 because Environment.StackTrace is not safe to
    /// call from these hooks in this host: enabling it unconditionally crashed the run (probe showed frames=0) and, when
    /// it did run, it collapsed throughput (721 context saves -> 0 in 10 s). The four coordinates are still distinct
    /// without it; the host frame is a convenience only.
    /// </summary>
    private static readonly bool CtxTraceStack = Environment.GetEnvironmentVariable("MM3_CTXTRACE_STACK") == "1";

    private static string HostContinuation()
    {
        if (!CtxTraceStack)
        {
            return "(off)";
        }

        try
        {
            foreach (string line in Environment.StackTrace.Split((char)10))
            {
                int at = line.IndexOf("RecompiledFuncs.", System.StringComparison.Ordinal);
                if (at >= 0)
                {
                    return line.Substring(at).Trim();
                }
            }
        }
        catch (System.Exception)
        {
        }

        return "?";
    }

    private void TraceContext(string phase, uint block, RecompContext ctx)
    {
        if (!CtxTrace || s_ctxTraceCount >= 400)
        {
            return;
        }

        s_ctxTraceCount++;
        Console.Error.WriteLine(
            $"CTXTRACE #{s_ctxTraceCount} {phase} cpu={cpu.Processor} block=0x{block:X8}" +
            $" guestPc=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
    }

    /// <summary>Patched around the OS context restore: remembers whose context is being restored.</summary>
    /// <summary>
    /// Diagnostic (MM3_THREADDUMP=1): print every thread this runtime knows about — its park key, block, saved PC/SP and
    /// whether it is currently parked. This answers "how many ARM9 threads are there, and which one never yields"
    /// without inferring from stack traces (PC_REPORT §436).
    /// </summary>
    public void DumpThreads(string when)
    {
        if (Environment.GetEnvironmentVariable("MM3_THREADDUMP") != "1")
        {
            return;
        }

        Console.Error.WriteLine($"THREADS {when}: saved={_saved.Count} blocks={_blockOf.Count} stoppedKeys={_stopped.Count}");
        foreach (var (thread, blockOnly) in _blockOf)
        {
            if (_saved.ContainsKey(thread))
            {
                continue;
            }

            string onlyFields = string.Empty;
            try
            {
                onlyFields = $" state=0x{cpu.Read32(blockOnly + 0x64):X8} sleep={cpu.Read32(blockOnly + 0x78)}";
            }
            catch (NotSupportedException)
            {
            }

            Console.Error.WriteLine($"   block-only 0x{blockOnly:X8}{onlyFields}");
        }

        foreach (var (thread, saved) in _saved)
        {
            _blockOf.TryGetValue(thread, out uint block);
            bool parked = false;
            foreach (var list in _stopped.Values)
            {
                if (list.Exists(entry => ReferenceEquals(entry.Thread, thread)))
                {
                    parked = true;
                    break;
                }
            }

            string fields = string.Empty;
            if (block != 0)
            {
                try
                {
                    // +0x64 is the scheduler state word, +0x78 the sleep counter (PC_REPORT §304/§335).
                    fields = $" state=0x{cpu.Read32(block + 0x64):X8} sleep={cpu.Read32(block + 0x78)}";
                }
                catch (NotSupportedException)
                {
                }
            }

            Console.Error.WriteLine(
                $"   thread block=0x{block:X8} savedPc=0x{saved.PC:X8} savedSp=0x{saved.SP:X8} parked={parked}{fields}");
        }

        foreach (var (key, list) in _stopped)
        {
            foreach (var entry in list)
            {
                Console.Error.WriteLine($"   park key=0x{key:X8} sp=0x{entry.SP:X8}");
            }
        }
    }

    /// <summary>Number of "no target activation, continue in place" fallbacks taken. Used by the
    /// <c>MM3_CTXGUARD</c> experiment to know that the caller's registers were replaced by the loaded context.</summary>
    private int _inlineContinues;

    /// <summary>Phase 1 verification (PC_REPORT §1067): can the activation that owns a guest context block be found
    /// without consulting the guest's saved-PC slot (which currently holds a host token)?</summary>
    public bool TryFindActivationForBlock(uint block, out SystemClock.HostThread? thread)
        => _activationOfBlock.TryGetValue(block, out thread);

    /// <summary>
    /// L1 read-only diagnostic: the guest context block last saved or restored on the host activation executing
    /// now, or 0 when this chain has never been through OS_SaveContext/OS_RestoreContext. ExecBridge uses this only
    /// as a fallback identity for a chain that has not yielded yet; it never changes scheduling.
    /// </summary>
    public uint ActivationBlock()
    {
        var thread = SystemClock.CurrentThread(cpu.Processor);
        if (thread is not null && _blockOf.TryGetValue(thread, out uint block))
        {
            return block;
        }
        return _restoringBlock;
    }

    public void RestoreContext(RecompContext ctx, RecompFunc restoreContext)
    {
        if (Environment.GetEnvironmentVariable("MM3_SPLOG") == "1")
        {
            Console.Error.WriteLine($"SPLOG restore-in  lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} r0=0x{ctx.R0:X8} cpsr=0x{ctx.CPSR:X8}");
        }

        // Experiment (MM3_CTXGUARD=1): the guest's OS_LoadContext is not a call on hardware - it never returns. When
        // this port cannot hand the loaded context to a parked activation it executes it in place and then lets the
        // caller continue with the *loaded* registers, so the caller's frame ends up popping another thread's stack
        // (that is where the ARM7's bogus 0x2968 return address comes from, PC_REPORT §766). Snapshot the caller's
        // registers and put them back only when that in-place path actually ran.
        bool guard = Environment.GetEnvironmentVariable("MM3_CTXGUARD") == "1";
        uint[]? own = null;
        uint ownCpsr = 0;
        (uint[] Targets, bool Unwinding) ownUnwind = ([], false);
        int inlineBefore = _inlineContinues;
        if (guard)
        {
            own =
            [
                ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7,
                ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14,
            ];
            ownCpsr = ctx.CPSR;
            ownUnwind = cpu.Functions.SaveUnwindState();
        }

        _restoringBlock = ctx.R0;
        if (CtxTrace && s_ctxTraceCount < 4000 && ctx.R0 != 0)
        {
            uint b = ctx.R0;
            Console.Error.WriteLine(
                $"CTXTRACE #{++s_ctxTraceCount} restore-in cpu={cpu.Processor} block=0x{b:X8}" +
                $" ctxCpsr=0x{cpu.Peek32(b + 0x00):X8} ctxPc=0x{cpu.Peek32(b + 0x40):X8}" +
                $" ctxSp=0x{cpu.Peek32(b + 0x38):X8} ctxLr=0x{cpu.Peek32(b + 0x3C):X8}" +
                $" ctxSvcSp=0x{cpu.Peek32(b + 0x44):X8}" +
                $" host={HostContinuation()}");
        }

        restoreContext(ctx);
        if (guard && own is not null && _inlineContinues != inlineBefore && !cpu.Functions.IsUnwinding)
        {
            ctx.R0 = own[0]; ctx.R1 = own[1]; ctx.R2 = own[2]; ctx.R3 = own[3];
            ctx.R4 = own[4]; ctx.R5 = own[5]; ctx.R6 = own[6]; ctx.R7 = own[7];
            ctx.R8 = own[8]; ctx.R9 = own[9]; ctx.R10 = own[10]; ctx.R11 = own[11];
            ctx.R12 = own[12]; ctx.R13 = own[13]; ctx.R14 = own[14];
            ctx.WriteCPSR(ownCpsr, 0xFF);
            cpu.Functions.RestoreUnwindState(ownUnwind);
            if (s_ctxGuardLog++ < 20)
            {
                Console.Error.WriteLine(
                    $"CTXGUARD restore cpu={cpu.Processor} sp=0x{own[13]:X8} lr=0x{own[14]:X8} (discarded 0x{ctx.R13:X8})");
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_SPLOG") == "1")
        {
            Console.Error.WriteLine($"SPLOG restore-out lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} unwinding={cpu.Functions.IsUnwinding}");
        }
    }

    private static int s_restorePlanLog;
    private static int s_taskSaveLog;
    private static int s_blockMapLog;
    private static int s_ctxGuardLog;

    public void SaveContext(RecompContext ctx, RecompFunc saveContext)
    {
        uint context = ctx.R0;
        if (Environment.GetEnvironmentVariable("MM3_SPLOG") == "1")
        {
            Console.Error.WriteLine($"SPLOG save-in     lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} r0=0x{ctx.R0:X8}");
        }
        if (CtxTrace && s_ctxTraceCount < 4000)
        {
            TraceContext($"save-in context=0x{context:X8}", context, ctx);
        }

        saveContext(ctx);
        if (Environment.GetEnvironmentVariable("MM3_SPLOG") == "1")
        {
            Console.Error.WriteLine($"SPLOG save-out    lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} unwinding={cpu.Functions.IsUnwinding}");
        }
        var thread = SystemClock.CurrentThread(cpu.Processor);
        if (Tokens)
        {
            uint token = BlockTokens
                ? TokenForBlock(context)
                : TokenFor(thread);

            // Fiber model: the token's saved-PC slot is about to be overwritten. Keep the guest's real resume PC so a
            // fiber that has never run before can be started at its own entry point (PC_REPORT §1067).
            if (FiberCtx && !_realPcOfBlock.ContainsKey(context))
            {
                try { _realPcOfBlock[context] = (cpu.Peek32(context + ContextPCPlus4) - 4) & ~1u; }
                catch (System.NotSupportedException) { }
            }

            if (!NoPcSet)
            {
                cpu.Write32(context + ContextPCPlus4, token + 4);
            }
            else if (Environment.GetEnvironmentVariable("MM3_NOPCSETLOG") == "1" && s_fiberLog++ < 12)
            {
                Console.Error.WriteLine(
                    $"NOPCSET keep real PC at block=0x{context:X8} token=0x{token:X8} pc=0x{cpu.Peek32(context + ContextPCPlus4):X8}");
            }

            _blockOfToken[token] = context;
            if (BlockTokens)
            {
                // A block token must be resolvable by ResumeFromToken, otherwise the switch throws
                // "unknown guest thread token" and stops both CPUs (PC_REPORT §1044.11).
                _parkedByToken[token] = thread;
            }

            if (FiberCtx)
            {
                // Only the initial guest thread runs on root. Bind it once: the first SaveContext executed while
                // CurrentKey==0 names the root fiber. Every other block gets its own fiber later, created from the
                // saved real PC when ResumeFromToken first sees its token (FFCCEOT runtime.cpp:826-833). Binding a
                // fresh key here would alias all guest threads onto root and defeat the whole model.
                uint fiberKey = BlockTokens ? token : context;
                int before = GuestFibers.Count;
                if (!GuestFibers.RootBound)
                {
                    GuestFibers.BindCurrent(fiberKey);
                    GuestFibers.MarkRootBound();
                }

                if (s_fiberLog++ < 40)
                {
                    Console.Error.WriteLine(
                        $"FCTX save block=0x{context:X8} token=0x{token:X8} realPc=0x{(_realPcOfBlock.TryGetValue(context, out var rp) ? rp : 0):X8} "
                        + $"fibers {before}->{GuestFibers.Count} cur=0x{GuestFibers.CurrentKey:X8}");
                }
            }
        }

        uint pcSlot = ContextPCPlus4;
        if (Environment.GetEnvironmentVariable("MM3_PCOFFSET") is { Length: > 0 } pcOff
            && uint.TryParse(pcOff, System.Globalization.NumberStyles.HexNumber, null, out uint pcOffV))
        {
            pcSlot = pcOffV;
        }

        // FIX (MM3_FIXCTXLINK): when a display-init thread is saved with the scheduler's LR in +0x3C, OS_LoadContext
        // will `subs pc,lr,#4` into the scheduler and SAVERET follows it there - losing the display chain. Pin the
        // saved LR (block+0x3C) to the display-init continuation instead. Unlike hard-jumping the PC (SAVEPIN), this
        // lets the guest's own LoadContext restore its stack frame, so no prologue/initialisation is skipped.
        string fixCtxLr = Environment.GetEnvironmentVariable("MM3_FIXCTXLINK") ?? string.Empty;
        // MM3_FIXCTXLINKWAIT: do not pin/resume the display chain until the FS root is initialised. Pinning too early
        // lets the display thread preempt the crt0 constructor chain, leaving root at 0 and file opens failing.
        bool rootReady = Environment.GetEnvironmentVariable("MM3_FIXCTXLINKWAIT") != "1"
            || cpu.Peek32(0x021159E8u) != 0;
        if (fixCtxLr.Length > 0
            && rootReady
            && cpu.Processor == Processor.ARM9
            && uint.TryParse(fixCtxLr, System.Globalization.NumberStyles.HexNumber, null, out uint fixLr)
            && context == 0x02113B70u)
        {
            uint curLr = cpu.Peek32(context + 0x3Cu);
            // Only rewrite when LR is the scheduler (not already pinned).
            if ((curLr & ~1u) is >= 0x02003100u and < 0x02003200u)
            {
                cpu.Write32(context + 0x3Cu, fixLr | 1u);
                if (s_ctxLinkLog++ < 12)
                {
                    Console.Error.WriteLine($"FIXCTXLINK block=0x{context:X8} lr 0x{curLr:X8}->0x{fixLr | 1u:X8}");
                }
            }
        }

        _saved[thread] = ((cpu.Peek32(context + pcSlot) - 4) & ~1u, cpu.Peek32(context + ContextSP));
        if (pcSlot != ContextPCPlus4 && s_pcOffLog++ < 10)
        {
            Console.Error.WriteLine($"PCOFFSET slot=0x{pcSlot:X} raw=0x{cpu.Peek32(context + pcSlot):X8} savedPc=0x{_saved[thread].Item1:X8}");
        }
        if (s_pinLog < 8
            && cpu.Processor == NTRModern.Processor.ARM9
            && _saved[thread].Item1 is (>= 0x02000BC4u and < 0x02000CC0u) or (>= 0x02024D4Cu and < 0x02024EC0u))
        {
            s_pinLog++;
            Console.Error.WriteLine($"PINCANDIDATE block=0x{context:X8} savedPc=0x{_saved[thread].Item1:X8} sp=0x{_saved[thread].Item2:X8}");
        }
        _blockOf[thread] = context;
        _activationOfBlock[context] = thread;

        // Stage 1 (MM3_TASKTABLE): capture a guest-task-keyed context snapshot. Bookkeeping only - no behaviour
        // change. The task identity is the guest block, never the host thread (multiple blocks share a thread).
        if (GuestTaskTable.Enabled)
        {
            cpu.TaskTable.Save(context, ctx, cpu.Functions.SaveFlowState());
            if (Environment.GetEnvironmentVariable("MM3_TASKSAVELOG") == "1" && s_taskSaveLog++ < 40)
            {
                Console.Error.WriteLine($"TASKSAVE cpu={cpu.Processor} block=0x{context:X8} pc=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_BLOCKMAPLOG") == "1" && s_blockMapLog++ < 25)
        {
            int distinct = _activationOfBlock.Values.Distinct().Count();
            Console.Error.WriteLine($"BLOCKMAP save block=0x{context:X8} thread={thread?.GetHashCode():X} distinct={distinct}/blocks={_activationOfBlock.Count}");
        }
        if (CtxTrace && s_ctxTraceCount < 4000)
        {
            s_ctxTraceCount++;
            Console.Error.WriteLine(
                $"CTXTRACE #{s_ctxTraceCount} save-out cpu={cpu.Processor}" +
                $" block=0x{context:X8} ctxCpsr=0x{cpu.Peek32(context + 0x00):X8}" +
                $" ctxPc=0x{cpu.Peek32(context + 0x40):X8} ctxSp=0x{cpu.Peek32(context + 0x38):X8}" +
                $" ctxLr=0x{cpu.Peek32(context + 0x3C):X8} resumePc=0x{_saved[thread].Item1:X8}" +
                $" resumeSp=0x{_saved[thread].Item2:X8} host={HostContinuation()}");
        }

        if (Environment.GetEnvironmentVariable("MM3_CTXLOG") == "1")
        {
            var words = new System.Text.StringBuilder();
            for (uint offset = 0x30; offset <= 0x50; offset += 4)
            {
                words.Append($" +0x{offset:X2}={(offset == 0x48 ? "sp?" : "")}{cpu.Peek32(context + offset):X8}");
            }

            Console.Error.WriteLine($"CTXSAVE block=0x{context:X8} savedPc=0x{_saved[thread].Item1:X8} savedSp=0x{_saved[thread].Item2:X8} livePc=0x{ctx.R14:X8}{words}");
        }
    }

    public void ReturnFromException(RecompContext ctx, uint target)
    {
        // Explicit guest scheduler (S1): the bridge runs OS_RestoreContext's body only for its CPU/hardware-state
        // side effects. Its final ReturnFromException must not follow the production ContinueAt/ThreadYield path;
        // the bridge switches explicit drivers itself. This is inert unless the bridge sets the flag.
        if (ExecBridge.CaptureReturnFromException)
        {
            _restoringBlock = 0;
            return;
        }

        // Decisive experiment (MM3_EXCPIN): the display-init thread resumes through SaveContext's epilogue
        // (target 0x0200373C) with the scheduler LR, so it re-enters the dispatcher instead of its guest chain.
        // Force the resume target to the display-init continuation. The guest stack frame is intact (we do not
        // hard-jump into a function body), so unlike SAVEPIN this should keep the frame consistent.
        string excPin = Environment.GetEnvironmentVariable("MM3_EXCPIN") ?? string.Empty;
        if (excPin.Length > 0
            && cpu.Processor == Processor.ARM9
            && (target & ~1u) == 0x0200373Cu
            && ctx.R13 is >= 0x027E3000u and < 0x027E4000u
            && uint.TryParse(excPin, System.Globalization.NumberStyles.HexNumber, null, out uint excPc))
        {
            Console.Error.WriteLine($"EXCPIN sp=0x{ctx.R13:X8} target 0x{target:X8}->0x{excPc:X8}");
            target = excPc;
        }

        if (Environment.GetEnvironmentVariable("MM3_PCLOG") is { Length: > 0 } watch
            && uint.TryParse(watch, System.Globalization.NumberStyles.HexNumber, null, out uint want)
            && (target & ~1u) == (want & ~1u))
        {
            Console.Error.WriteLine($"PCLOG exception-ret target=0x{target:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(5))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        var current = SystemClock.CurrentThread(cpu.Processor);
        if (Environment.GetEnvironmentVariable("MM3_EXCLOG") == "1")
        {
            Console.Error.WriteLine($"EXCRET target=0x{target:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} cpsr=0x{ctx.CPSR:X8}");
            Console.Error.WriteLine("   " + string.Join("\n   ", Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(4)));
        }

        _saved.Remove(current, out var saved);
        uint pullingBlock = _blockOf.Remove(current, out var awayBlock) ? awayBlock : 0;
        uint resumeBlock = _restoringBlock;
        _restoringBlock = 0;
        // A real thread switch already transferred control (the OS restored the other thread's context); the trailing
        // jump belongs only to the same-thread path, and doing it after a switch pushed a stale target onto the
        // resumed thread's unwind state (PC_REPORT §141).
        if (ContinueAt(ctx, target, saved, pullingBlock, resumeBlock))
        {
            return;
        }

        // The generated code for OS_LoadContext leaves ctx.R14 holding the *user-mode* lr restored by `ldm …^`
        // (ARM: LDM with the caret writes the user bank), while `subs pc, lr, #4` used the SVC lr — i.e. the saved
        // PC. Jumping to ctx.R14 therefore follows the wrong register and lands on whatever the thread's user lr was
        // (for the init thread that is 0x02003329, the shutdown routine). Continue at the computed target instead
        // (PC_REPORT §451).
        if (Environment.GetEnvironmentVariable("MM3_BADJUMP") == "1"
            && (target & ~1u) is not (>= 0x02000000u and < 0x02400000u)
            && (target & ~1u) is not (>= 0x027E0000u and < 0x02800000u)
            && (target & ~1u) is not (>= 0x037F8000u and < 0x03820000u)
            && (target & ~1u) is not (>= 0x01FF8000u and < 0x02000000u))
        {
            Console.Error.WriteLine($"BADJUMP exception-ret target=0x{target:X8} lr=0x{ctx.R14:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(5))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        cpu.Functions.IndirectJump(ctx, target);
    }

    public bool ContinueAt(RecompContext ctx, uint pc, (uint PC, uint SP)? stoppedAt)
        => ContinueAt(ctx, pc, stoppedAt, 0, 0);

    private static int s_a7BogusLog;
    private static int s_swLog;
    private static int s_parkBudgetUsed;
    private static int s_parkBudgetLog;
    private static int s_takeLog;
    private static int s_ctxWriteback;
    private static int s_threadIpLog;
    private static int s_pinLog;
    private static int s_pcOffLog;
    private static int s_ctxLinkLog;

    private static int s_pumpSwitchLog;

    /// <summary>Scaffolding for the same-thread trampoline (PC_REPORT §865 / HANDOVER §14): how deep the nested
    /// RunFrom chain currently is. Only tracked while MM3_TRAMPOLINE is enabled; the fast path itself is not
    /// implemented yet, so behaviour is unchanged.</summary>
    [ThreadStatic]
    private static int t_trampolineDepth;

    /// <summary>Diagnostics: deepest nested RunFrom chain observed (MM3_TRAMPOLINE=1).</summary>
    public static int MaxTrampolineDepth { get; private set; }

    /// <summary>Same-thread trampoline (PC_REPORT §865 / HANDOVER §14). Implemented as a stub: it returns false so the
    /// caller keeps using the existing host-thread hand-off, but the call site and depth bookkeeping are in place.
    /// The real implementation stores the current context, loads the target activation's registers and runs it inline
    /// with <c>cpu.Functions.RunFrom(ctx, targetPc)</c> while <see cref="t_trampolineDepth"/> stays below 64.</summary>
    private bool TryTrampoline(RecompContext ctx, NTRModern.Processor processor, uint targetPc, uint awayBlock, uint resumeBlock)
    {
        if (t_trampolineDepth >= 64 || _stopped.Count == 0)
        {
            return false;
        }

        // Pick another parked activation of this CPU and run it inline. This avoids the host-thread hand-off (a kernel
        // context switch) for the common ping-pong case.
        SystemClock.HostThread? pickThread = null;
        ParkedCtx? pickCtx = null;
        uint pickKey = 0;
        // Prefer activations parked under a guest task block (0x02..0x04 range): those carry guest-visible state, so
        // resuming them keeps the guest scheduler consistent (PC_REPORT §822/§835).
        static bool LooksLikeBlock(uint k) => k is >= 0x02000000u and < 0x04000000u;
        for (int pass = 0; pass < 2 && pickThread is null; pass++)
        {
            foreach (var (key, list) in _stopped)
            {
                if (list.Count == 0 || LooksLikeBlock(key) != (pass == 0))
                {
                    continue;
                }

                var entry = list[^1];
                if (entry.Thread == SystemClock.CurrentThread(processor))
                {
                    continue;
                }

                if (_parkedCtx.TryGetValue(entry.Thread, out var parked))
                {
                    pickThread = entry.Thread;
                    pickCtx = parked;
                    pickKey = key;
                    break;
                }
            }
        }

        if (pickThread is null || pickCtx is null)
        {
            return false;
        }

        // Save our own registers so the caller's frame stays consistent.
        uint s0 = ctx.R0, s1 = ctx.R1, s2 = ctx.R2, s3 = ctx.R3, s4 = ctx.R4, s5 = ctx.R5, s6 = ctx.R6, s7 = ctx.R7;
        uint s8 = ctx.R8, s9 = ctx.R9, s10 = ctx.R10, s11 = ctx.R11, s12 = ctx.R12, s13 = ctx.R13, s14 = ctx.R14;
        uint savedCpsr = ctx.CPSR;
        try
        {
            var regs = pickCtx.Regs;
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (regs[0], regs[1], regs[2], regs[3]);
            (ctx.R4, ctx.R5, ctx.R6, ctx.R7) = (regs[4], regs[5], regs[6], regs[7]);
            (ctx.R8, ctx.R9, ctx.R10, ctx.R11) = (regs[8], regs[9], regs[10], regs[11]);
            (ctx.R12, ctx.R13) = (regs[12], regs[13]);
            ctx.WriteCPSR(pickCtx.CPSR, 0xF);
            t_trampolineDepth++;
            try
            {
                cpu.Functions.RunFrom(ctx, pickCtx.PC == 0 ? pickCtx.Regs[14] : pickCtx.PC);
            }
            finally
            {
                t_trampolineDepth--;
            }
        }
        catch (Exception trampolineError)
        {
            Console.Error.WriteLine($"TRAMPOLINE-ERR {trampolineError.GetType().Name}: {trampolineError.Message}");
        }
        finally
        {
            // Write the activation's post-run context back into its guest task block (layout from PC_REPORT §835),
            // so the guest scheduler sees the same state the port does.
            if (pickKey is >= 0x02000000u and < 0x04000000u)
            {
                try
                {
                    cpu.Write32(pickKey, ctx.CPSR);
                    uint[] regsAfter = [ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7, ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12];
                    for (int i = 0; i < regsAfter.Length; i++)
                    {
                        cpu.Write32(pickKey + 4 + (uint)(i * 4), regsAfter[i]);
                    }

                    cpu.Write32(pickKey + 0x38, ctx.R13);
                    cpu.Write32(pickKey + 0x3C, ctx.R14);
                    cpu.Write32(pickKey + 0x40, ctx.R14);
                    cpu.Write32(pickKey + 0x44, ctx.R13);
                }
                catch (Exception) { }
            }

            (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (s0, s1, s2, s3);
            (ctx.R4, ctx.R5, ctx.R6, ctx.R7) = (s4, s5, s6, s7);
            (ctx.R8, ctx.R9, ctx.R10, ctx.R11) = (s8, s9, s10, s11);
            (ctx.R12, ctx.R13, ctx.R14) = (s12, s13, s14);
            ctx.WriteCPSR(savedCpsr, 0xF);
        }

        return true;
    }

    /// <summary>Diagnostics (MM3_CTXPARK): restart/entry events, capped.</summary>
    private static int s_ctxParkLog;

    /// <summary>Experiment (MM3_CTXPARK): the register state an activation must resume with, captured at the moment
    /// the guest switched to it (the shared context holds the loaded target's registers then).</summary>
    private readonly System.Collections.Generic.Dictionary<SystemClock.HostThread, NTRModern.ActivationRestart> _pendingRestart = [];

    /// <summary>
    /// True when a "resume PC" is really the ARM7's own context-switch routine (OS_SaveContext 0x037FCC18 /
    /// OS_LoadContext 0x037FCC4C and the scheduler around 0x037FC430). Resuming a thread *there* is not a thread
    /// resume at all - it is the switcher re-entering itself - so MM3_CTXPARK must leave those alone.
    /// </summary>
    private static bool IsArm7SwitchRoutine(uint pc) => (pc & ~1u) is >= 0x037FC400u and < 0x037FCD00u;

    private static uint[] SnapshotRegs(RecompContext ctx)        =>
        [
            ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7,
            ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14, 0u,
        ];

    /// <summary>Experiment (MM3_YIELDSTACKSCAN): reads the interrupted chain's continuation from the *guest stack*.
    /// The return address of a call that a task switch interrupted is pushed on the guest stack (measured: 0x02000BD3
    /// at sp=0x027E3A90), never in ctx.R14 - by the time the exception is thrown that register belongs to the SDK
    /// scheduler (PC_REPORT §921.12/§921.13).</summary>
    /// <summary>
    /// PC recomp refactor: rebuild the full guest call chain for exception-unwind resume. A sleeping guest thread
    /// throws ThreadYield, which unwinds every nested recompiled C# frame. Each frame resumes only if its return
    /// address is on Functions._unwindStack. The guest's own stack still holds those return addresses (each `bl`
    /// pushed LR). Scan it, keep only addresses that are genuine resume targets, and push them innermost-first so the
    /// C# frames unwind in the same order and every one can call TryResumeAt successfully.
    /// Returns the number of addresses pushed.
    /// </summary>
    private int PushGuestCallChain(uint sp, uint currentLr)
    {
        const uint maxScan = 0x200u;
        if (sp < 0x02000000u || sp >= 0x04000000u)
        {
            return 0;
        }

        var found = new System.Collections.Generic.List<uint>();
        var seen = new System.Collections.Generic.HashSet<uint>();
        for (uint offset = 0; offset < maxScan; offset += 4)
        {
            uint value;
            try { value = cpu.Peek32(sp + offset); }
            catch { break; }

            uint target = value & ~1u;
            if (target == 0 || !seen.Add(target))
            {
                continue;
            }

            if (cpu.Functions.IsValidResumePoint(target))
            {
                found.Add(target);
            }
        }

        // Push high-address (outermost) first so low-address (innermost) lands on top of the unwind stack, matching
        // the innermost-first order in which the C# frames unwind.
        found.Reverse();
        foreach (uint target in found)
        {
            cpu.Functions.PushUnwind(target);
        }

        // The LR of the call that initiated the switch is the innermost return address; make sure it is on top.
        uint lr = currentLr & ~1u;
        if (lr != 0 && cpu.Functions.IsValidResumePoint(lr))
        {
            cpu.Functions.PushUnwind(lr);
        }

        return found.Count;
    }

    private uint ScanGuestStackForReturn(uint sp)
    {
        if (sp < 0x02000000u || sp >= 0x03000000u)
        {
            return 0;
        }

        for (uint offset = 0; offset < 0x40; offset += 4)
        {
            uint value;
            try
            {
                value = cpu.Peek32(sp + offset);
            }
            catch (Exception)
            {
                return 0;
            }

            uint target = value & ~1u;
            if (target is >= 0x02000000u and < 0x02400000u or >= 0x01FF8000u and < 0x02000000u)
            {
                return target;
            }
        }

        return 0;
    }

    /// <summary>Experiment (MM3_INITGUARD): nesting depth of an initialisation chain whose C# frames must survive a
    /// block-boundary task switch (PC_REPORT §923.16).</summary>
    public static int InitGuardDepth;

    /// <summary>Full register file at the last sleep yield (MM3_RESUMECHAIN). Captured at the throw site because
    /// exception unwinding rewrites ctx before the LOOP9 catch can read it.</summary>
    public static uint[]? YieldRegisters;
    public static uint YieldCpsr;
    private static int s_yieldTraceA;
    private static int s_contLog;

    /// <summary>Experiments: when set, the init guard only applies to the ARM9, so the ARM7 keeps its own scheduling
    /// while an ARM9 chain is protected (PC_REPORT §1007.2).</summary>
    public static readonly bool OnlyArm9Guard =
        Environment.GetEnvironmentVariable("MM3_ARM9FULLGUARD") == "1";

    /// <summary>Diagnostics: token check usable before the instance is created.</summary>
    private static bool StaticIsToken2(uint address)
    {
        uint aligned = address & ~3u;
        return Tokens && aligned >= TokenBase && aligned < TokenBase + 0x10000u;
    }

    private static int s_initGuardLog;

    private static int s_loopYields;
    private static int s_loopLocal;
    private static int s_loopRequests;
    private static int s_reschedLog;

    /// <summary>Experiment (MM3_LOOPRESCHED): finds a ready ARM7 task other than <paramref name="current"/>
    /// (list head 0x038053C0, links at +0x4C, state at +0x48; PC_REPORT §891/§896).</summary>
    private bool FindReadyArm7TaskOtherThan(uint current, out uint found)
    {
        found = 0;
        try
        {
            uint node = cpu.Peek32(0x038053C0);
            for (int guard = 0; guard < 16 && node != 0; guard++)
            {
                if (cpu.Peek32(node + 0x48) == 1 && node != current)
                {
                    found = node;
                    return true;
                }

                node = cpu.Peek32(node + 0x4C);
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    /// <summary>Diagnostics: the ARM7 ready list as "0xnode(s=state)" entries.</summary>
    private string Arm7ReadyChain()
    {
        var text = new System.Text.StringBuilder();
        try
        {
            uint node = cpu.Peek32(0x038053C0);
            for (int guard = 0; guard < 8 && node != 0; guard++)
            {
                text.Append($" 0x{node:X8}(s={cpu.Peek32(node + 0x48)})");
                node = cpu.Peek32(node + 0x4C);
            }
        }
        catch (Exception)
        {
        }

        return text.ToString();
    }

    private static int s_loopBlocks;

    private static int s_parkIrqLog;
    private static int s_parkIrqFail;

    /// <summary>
    /// Experiment (MM3_PARKIRQ=1): a CPU whose only activation is parked still has to take its enabled interrupts, or
    /// the guest's timer tick, message posts and wakeups all stop (PC_REPORT §882/§883). Run the guest's IRQ path with
    /// this activation's own saved registers, on the parked host thread, exactly where the interrupted thread would
    /// have resumed. The register file is shared per CPU, so the saved context is loaded before and stored back after.
    /// </summary>
    public bool TryDeliverParkedIrq(NTRModern.Processor processor, NTRModern.SystemClock.HostThread thread)
    {
        if (_lastCtx is not { } ctx || !_parkedCtx.TryGetValue(thread, out var parked))
        {
            return false;
        }

        var regs = parked.Regs;
        uint savedCpsr = parked.CPSR;

        // A parked activation whose PC is a host token (0xEE000000) has no real guest context to return to - its
        // registers are a synthetic host continuation. Delivering an IRQ into it makes BIOS.EnterIRQ jump to the
        // token and die ("jumped to 0x00000000"). Only deliver to activations parked at a real guest code address.
        if (IsToken(parked.PC) || !cpu.Functions.IsCodeAddress(parked.PC & ~1u))
        {
            return false;
        }

        // Hardware only takes an interrupt when the interrupted state has IRQs unmasked. Delivering into a masked
        // critical section (the OS context-switch path runs with CPSR.I=1) jumps into the guest's handler at a point it
        // was never written for and lands on garbage (measured: "jumped to 0x400", PC_REPORT §887).
        if ((savedCpsr & 0x80u) != 0)
        {
            return false;
        }

        try
        {
            (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (regs[0], regs[1], regs[2], regs[3]);
            (ctx.R4, ctx.R5, ctx.R6, ctx.R7) = (regs[4], regs[5], regs[6], regs[7]);
            (ctx.R8, ctx.R9, ctx.R10, ctx.R11) = (regs[8], regs[9], regs[10], regs[11]);
            (ctx.R12, ctx.R13, ctx.R14) = (regs[12], regs[13], regs[14]);
            ctx.WriteCPSR(savedCpsr, 0xF);

            NTRModern.SystemClock.NoParkDepth++;
            try
            {
                BIOS.EnterIRQ(cpu, ctx, parked.PC);
            }
            finally
            {
                NTRModern.SystemClock.NoParkDepth--;
            }
        }
        catch (Exception error)
        {
            if (s_parkIrqFail++ < 8)
            {
                Console.Error.WriteLine($"PARKIRQ-FAIL {processor} {error.GetType().Name}: {error.Message}");
            }

            return false;
        }

        regs[0] = ctx.R0; regs[1] = ctx.R1; regs[2] = ctx.R2; regs[3] = ctx.R3;
        regs[4] = ctx.R4; regs[5] = ctx.R5; regs[6] = ctx.R6; regs[7] = ctx.R7;
        regs[8] = ctx.R8; regs[9] = ctx.R9; regs[10] = ctx.R10; regs[11] = ctx.R11;
        regs[12] = ctx.R12; regs[13] = ctx.R13; regs[14] = ctx.R14;
        parked.CPSR = ctx.CPSR;
        parked.SP = ctx.R13;

        if (s_parkIrqLog++ < 20)
        {
            var irq = NTRModern.Hardware.InterruptsOf(processor);
            Console.Error.WriteLine(
                $"PARKIRQ {processor} n={s_parkIrqLog} pc=0x{parked.PC:X8} sp=0x{ctx.R13:X8} "
                + $"if=0x{irq.IF:X8} ie=0x{irq.IE:X8} ime={irq.IME}");
        }

        return true;
    }

    public bool ContinueAt(RecompContext ctx, uint pc, (uint PC, uint SP)? stoppedAt, uint awayBlock, uint resumeBlock)
    {
        if (Environment.GetEnvironmentVariable("MM3_CONTTRACE") == "1" && (pc & ~1u) == 0x0200373Cu)
        {
            Console.Error.WriteLine($"CONTTRACE pc=0x{pc:X8} r14=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} initGuard={InitGuardDepth} loop7={Environment.GetEnvironmentVariable("MM3_LOOP7")} ctxHost={CtxHost} noPcSet={NoPcSet} saveret={Environment.GetEnvironmentVariable("MM3_SAVERET")} unwinding={cpu.Functions.IsUnwinding}");
        }

        if (Environment.GetEnvironmentVariable("MM3_TRAMPOLINE") == "1")
        {
            if (t_trampolineDepth > MaxTrampolineDepth)
            {
                MaxTrampolineDepth = t_trampolineDepth;
            }

            if (t_trampolineDepth >= 64)
            {
                Console.Error.WriteLine($"TRAMPOLINE-DEPTH {t_trampolineDepth} pc=0x{pc & ~1u:X8}");
            }
        }

        // Lab-only diagnostics (MM3_CONTLOG=1, A1.211): the block-0 root chain that enters FUN_02002A00 at depth 1 has
        // no legitimate caller, and A1.203 measured its LR as a value inherited from the previous chain. Log every
        // ContinueAt with the requested PC, block and current LR so the legal value becomes derivable instead of
        // guessed.
        if (Environment.GetEnvironmentVariable("MM3_CONTLOG") == "1" && s_contLog++ < 200)
        {
            Console.Error.WriteLine(
                $"CONTLOG n={s_contLog} pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} "
                + $"lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
        }

        _lastCtx = ctx;

        // Experiment (MM3_LOOP7=1): one host thread per CPU, no parked activations. When the guest's own
        // OS_LoadContext switches tasks, the shared context already holds the *target* task's registers, so the only
        // thing the execution loop has to do is continue at that task's PC (PC_REPORT §889, THREADMODEL_PLAN.md).
        // Anything else (a token, the switch routine's own address) is not a task switch and must simply continue in
        // place - parking or creating a host activation here would break the single-thread invariant.
        // Experiment (MM3_INITGUARD=1): while a long initialisation chain is on the C# stack, a block-boundary
        // task switch would unwind it and the chain could never be resumed (PC_REPORT §923.16). Continue in place
        // instead - the same shape as NoParkDepth, but scoped to the chain being initialised.
        // Experiment (MM3_ARM9FULLGUARD=1): guard only the ARM9 chain. The shared counter is what starved the ARM7
        // while the ARM9 held its guard (PC_REPORT §1007.2); a per-CPU flag lets the partner keep scheduling.
        // Experiment (MM3_WFISWITCH=1): the ARM9's idle loop (FUN_02003630, a `blx WFI; b self`) must stay
        // switchable. Guarding it pinned the ARM9 there forever and no other task could ever run (PC_REPORT §1046.4).
        bool wfiSpin = Environment.GetEnvironmentVariable("MM3_WFISWITCH") == "1"
            && (pc & ~1u) is >= 0x02003630u and < 0x0200363Cu;
        if (InitGuardDepth > 0 && !wfiSpin && (cpu.Processor == NTRModern.Processor.ARM9 || !OnlyArm9Guard))
        {
            if (s_initGuardLog++ < 20)
            {
                Console.Error.WriteLine(
                    $"INITGUARD in-place pc=0x{pc & ~1u:X8} resume=0x{resumeBlock:X8} depth={InitGuardDepth} token={IsToken(pc)}");
            }

            // Experiment (MM3_GUARDTOKEN=1): a resume token is not a task switch that would unwind this chain - it is
            // the address of an activation that already owns its own stack. Swallowing it here left the token path
            // dead whenever a guarded chain was running (PC_REPORT §1016.4), so let those through.
            if (!(Environment.GetEnvironmentVariable("MM3_GUARDTOKEN") == "1" && StaticIsToken2(pc)))
            {
                return false;
            }
        }

        // CtxHost targets ARM9 only: ARM7's module-registration chain is already correct under LOOP7 and changing
        // its hand-off path regresses the registry word from 0x37FF0 to 0x37BF0 (missing module bit 0x400).
        if ((Environment.GetEnvironmentVariable("MM3_LOOP7") == "1"
                && cpu.Processor == NTRModern.Processor.ARM7)
            || (!CtxHost && Environment.GetEnvironmentVariable("MM3_LOOP9") == "1"
                && cpu.Processor == NTRModern.Processor.ARM9))
        {
            if (Environment.GetEnvironmentVariable("MM3_LOOPLOG") == "1" && s_loopRequests++ < 80)
            {
                Console.Error.WriteLine(
                    $"LOOPREQ n={s_loopRequests} pc=0x{pc & ~1u:X8} resume=0x{resumeBlock:X8} away=0x{awayBlock:X8} "
                    + $"stoppedAt={(stoppedAt is { } sa ? $"0x{sa.PC:X8}" : "none")} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
            }

            // Stage 2 diagnostic: where would the target task's context come from? Reports only; no behaviour change.
            if (Environment.GetEnvironmentVariable("MM3_RESTOREPLAN") == "1" && resumeBlock != 0 && s_restorePlanLog++ < 40)
            {
                Console.Error.WriteLine($"RESTOREPLAN reqpc=0x{pc & ~1u:X8} {cpu.TaskTable.RestorePlan(resumeBlock)} " +
                    $"live-sp=0x{ctx.R13:X8} live-lr=0x{ctx.R14:X8}");
            }

            // Fiber model: a token jump is a real guest thread switch. The single-loop path below would treat it as
            // "continue in place" and swallow it, so route it into ResumeFromToken (which does SwitchToFiber).
            if (FiberCtx && GuestFibers.Active && IsToken(pc) && !cpu.Functions.IsUnwinding)
            {
                ResumeFromToken(pc);
                return false;
            }

            // Refactor experiment (MM3_SAVERET=1): with MM3_NOPCSET, a resumed guest thread continues at the
            // SaveContext `bx lr` site (0x0200373C ARM9 / 0x037FCC48 ARM7), which has no block/token metadata and
            // is therefore treated as "in-place" forever. That `bx lr` returns to the *user* LR - the real caller
            // of OS_SaveContext - which is the correct continuation for the restored thread. Follow that LR once
            // instead of re-executing the switch stub.
            if (NoPcSet && Environment.GetEnvironmentVariable("MM3_SAVERET") == "1"
                && (pc & ~1u) is 0x0200373Cu or 0x037FCC48u
                && cpu.Functions.IsCodeAddress(ctx.R14 & ~1u)
                && (ctx.R14 & ~1u) != (pc & ~1u))
            {
                uint contPc = ctx.R14 & ~1u;
                if (Environment.GetEnvironmentVariable("MM3_SAVERETLOG") == "1" && s_fiberLog++ < 20)
                {
                    Console.Error.WriteLine($"SAVERET pc=0x{pc & ~1u:X8} -> lr=0x{contPc:X8} sp=0x{ctx.R13:X8}");
                }

                // Decisive experiment (MM3_SAVEPIN): the resumed thread's LR is the scheduler (0x02003156), but the
                // guest expects it to continue at the display-init chain's next call, whose C# frames were torn down
                // by ThreadYield. Its guest SP is still on that chain's stack (0x027E3xxx). Pin the continuation to
                // the display-init resume address to test whether choosing the right PC is all that is missing.
                string savePin = Environment.GetEnvironmentVariable("MM3_SAVEPIN") ?? string.Empty;
                // MM3_SAVEPINROOT: the display-chain resume happens before the crt0 constructors initialise FS root,
                // so resource opens fail even if the chain is resumed correctly. Force the known-good root value at
                // this point so both conditions hold: display chain resumes AND filesystem works.
                string rootVal = Environment.GetEnvironmentVariable("MM3_SAVEPINROOT") ?? string.Empty;
                if (rootVal.Length > 0 && cpu.Processor == Processor.ARM9
                    && uint.TryParse(rootVal, System.Globalization.NumberStyles.HexNumber, null, out uint rv)
                    && cpu.Peek32(0x021159E8u) == 0)
                {
                    cpu.Write32(0x021159E8u, rv);
                    cpu.Write32(0x021159ECu, rv);
                    Console.Error.WriteLine($"SAVEPINROOT set root=0x{rv:X8}");
                }

                bool saveRootReady = Environment.GetEnvironmentVariable("MM3_SAVEPINWAIT") != "1"
                    || cpu.Peek32(0x021159E8u) != 0;
                if (savePin.Length > 0
                    && saveRootReady
                    && cpu.Processor == Processor.ARM9
                    && ctx.R13 is >= 0x027E3000u and < 0x027E4000u
                    && uint.TryParse(savePin, System.Globalization.NumberStyles.HexNumber, null, out uint pinPc))
                {
                    // With MM3_BOOTPROG the boot chain is advanced call by call from Boot's catch, so this pin must
                    // only fire once (to get *into* the chain). Re-pinning every yield held the chain at its first
                    // call forever (PC_REPORT §1087.8).
                    bool bootProgOwnsChain = Environment.GetEnvironmentVariable("MM3_BOOTPROG") == "1"
                        && Boot.BootChainAdvanceActive;
                    if (!bootProgOwnsChain)
                    {
                        Console.Error.WriteLine($"SAVEPIN sp=0x{ctx.R13:X8} lr=0x{contPc:X8} -> 0x{pinPc:X8}");
                        contPc = pinPc;
                    }
                    else if (s_pinLog++ < 8)
                    {
                        Console.Error.WriteLine($"SAVEPIN skipped (BOOTPROG owns the chain) sp=0x{ctx.R13:X8}");
                    }

                    // MM3_PINSP: pinning PC into the middle of FUN_02000BC4 skipped its prologue, so the guest SP
                    // still points at the sleep-point frame. The `ldmia sp!,{r3-r7,pc}` in FUN_02021250 then reads a
                    // code word as its return address. Move SP to the frame this resume point expects. MM3_PINSP is
                    // an absolute SP; MM3_PINSPDELTA is a signed delta applied to the current SP.
                    string pinSp = Environment.GetEnvironmentVariable("MM3_PINSP") ?? string.Empty;
                    string pinDelta = Environment.GetEnvironmentVariable("MM3_PINSPDELTA") ?? string.Empty;
                    if (pinSp.Length > 0
                        && uint.TryParse(pinSp, System.Globalization.NumberStyles.HexNumber, null, out uint newSp))
                    {
                        Console.Error.WriteLine($"PINSP sp=0x{ctx.R13:X8} -> 0x{newSp:X8}");
                        ctx.R13 = newSp;
                    }
                    else if (pinDelta.Length > 0
                        && int.TryParse(pinDelta, System.Globalization.NumberStyles.HexNumber, null, out int delta))
                    {
                        uint adjusted = unchecked((uint)((int)ctx.R13 + delta));
                        Console.Error.WriteLine($"PINSPDELTA sp=0x{ctx.R13:X8} delta={delta} -> 0x{adjusted:X8}");
                        ctx.R13 = adjusted;
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_YIELDTRACE") == "1" && s_yieldTraceA++ < 20)
                {
                    Console.Error.WriteLine($"YIELDTRACE-A {cpu.Processor} pc=0x{contPc:X8} block=0x{resumeBlock:X8} away=0x{awayBlock:X8} r0=0x{ctx.R0:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                }
                YieldRegisters = [ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7,
                    ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14];
                YieldCpsr = ctx.CPSR;
                throw new NTRModern.ThreadYield(contPc, resumeBlock, awayBlock, ctx.R13, ctx.CPSR, ctx.R14);
            }

            if (resumeBlock != 0 && !IsToken(pc))
            {
                if (s_loopYields < 40 || (s_loopYields % 2000) == 0)
                {
                    string stack = string.Empty;
                    if (Environment.GetEnvironmentVariable("MM3_YIELDMEM") == "1")
                    {
                        var words = new System.Text.StringBuilder();
                        for (uint o = 0; o < 0x18; o += 4)
                        {
                            try { words.Append($" {cpu.Peek32(ctx.R13 + o):X8}"); } catch { words.Append(" ????????"); }
                        }

                        stack = $" mem=[{words}]";
                    }

                    Console.Error.WriteLine(
                        $"LOOP7 yield n={s_loopYields} pc=0x{pc & ~1u:X8} block=0x{resumeBlock:X8} away=0x{awayBlock:X8} "
                        + $"sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} lr=0x{ctx.R14:X8} "
                        + $"stoppedAt={(stoppedAt is { } sa ? $"0x{sa.PC:X8}/0x{sa.SP:X8}" : "none")} "
                        + $"host={HostContinuation()}{stack}");
                }

                // Experiment (MM3_YIELDSTACK=1): a thread that is switched away from the middle of a call chain must
                // be able to come back to it. The generated call sites already resume via TryResumeAt(return), so
                // record the return address the pending switch was requested from; the thread's own unwind snapshot
                // carries it across the switch (PC_REPORT §903.4).
                if (Environment.GetEnvironmentVariable("MM3_YIELDSTACK") == "1" && stoppedAt is { } yieldAt)
                {
                    cpu.Functions.PushUnwind(yieldAt.PC & ~1u);
                }

                // Experiment (MM3_YIELDSTACK2=1): the value that actually matters is the *guest* return address of
                // the call the switch was requested from - it lives in ctx.R14, not in stoppedAt (which is always the
                // SDK trampoline 0x037FCC48). Pushing it lets the generated `TryResumeAt(return)` take over when the
                // task is scheduled again, which is how the rest of the module init (0x027E0228, 0x027E0238 …) gets
                // to run (PC_REPORT §908.7).
                if (Environment.GetEnvironmentVariable("MM3_YIELDSTACK2") == "1" && cpu.Functions.IsCodeAddress(ctx.R14))
                {
                    cpu.Functions.PushUnwind(ctx.R14 & ~1u);
                }

                // REFACTOR (PC recomp): rebuild the ENTIRE guest call chain so exception unwinding can resume every
                // C# frame. When a guest thread sleeps, ThreadYield unwinds all nested recompiled functions; each one
                // calls TryResumeAt(itsReturnAddress) and only continues if that address is on _unwindStack. Pushing a
                // single LR (YIELDSTACK2) restores just one frame, so the outer display-init chain stays broken. Here
                // we push every plausible return address found on the guest stack, ordered so the innermost (lowest
                // address) ends up on top - matching the innermost-first order in which C# frames unwind.
                // Only rebuild the chain for a genuine sleep-yield (the WFI spin at 0x02003630), where the guest
                // expects to resume the exact C# call chain after the interrupt. Ordinary switches must not inject
                // unwind targets or they divert boot/init flow into bogus mid-function resumes.
                bool sleepYield = (pc & ~1u) is >= 0x02003630u and < 0x0200363Cu;
                if (Environment.GetEnvironmentVariable("MM3_STACKCHAIN") == "1" && sleepYield)
                {
                    // Prefer the shadow call chain maintained by generated PushActiveCall/PopActiveCall: guest LR is
                    // held in ctx.R14, not on the guest stack, so the guest-memory scan finds nothing. The exception
                    // skipped the pops, so ActiveCallChain() is the complete innermost-last list of return addresses.
                    uint[] chain = cpu.Functions.ActiveCallChain();
                    int pushed = 0;
                    // ActiveCallChain is [outermost .. innermost]. PushUnwind appends, so pushing as-is puts the
                    // innermost on top - but RunFrom consumes the unwind stack from the top as the FIRST resume,
                    // and exception unwinding reaches the innermost frame first. MM3_STACKCHAINREV tests pushing
                    // reversed so the outermost (the display-init caller) is consumed last, letting the chain
                    // rebuild outward from the sleep point.
                    bool rev = Environment.GetEnvironmentVariable("MM3_STACKCHAINREV") == "1";
                    var toPush = rev ? (uint[])chain.Clone() : chain;
                    if (rev) System.Array.Reverse(toPush);
                    foreach (uint ret in toPush)
                    {
                        cpu.Functions.PushUnwind(ret);
                        pushed++;
                    }

                    // MM3_CHAININNER: the sleep-yield's innermost C# frame is the scheduler's OS_DisableInterrupts
                    // (FUN_02003328), whose blx return 0x0200332E is NOT in the guest shadow chain (it is an IRQ/WFI
                    // path, not a generated bl). Exception unwinding reaches this frame FIRST, so its return address
                    // must be on top of the unwind stack or the first TryResumeAt fails and the whole chain is lost.
                    string innerPc = Environment.GetEnvironmentVariable("MM3_CHAININNER") ?? string.Empty;
                    if (innerPc.Length > 0
                        && uint.TryParse(innerPc, System.Globalization.NumberStyles.HexNumber, null, out uint inner)
                        && !System.Array.Exists(toPush, c => c == inner))
                    {
                        cpu.Functions.PushUnwind(inner);
                        pushed++;
                    }

                    if (Environment.GetEnvironmentVariable("MM3_STACKCHAINLOG") == "1" && s_loopYields < 20)
                    {
                        Console.Error.WriteLine($"STACKCHAIN n={s_loopYields} pushed={pushed} depthNow={cpu.Functions.UnwindTargets.Length} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} chain=[{string.Join(",", System.Array.ConvertAll(chain, c => $"0x{c:X8}"))}]");
                    }
                }

                s_loopYields++;
                uint stackPc = Environment.GetEnvironmentVariable("MM3_YIELDSTACKSCAN") == "1"
                    ? ScanGuestStackForReturn(ctx.R13)
                    : 0u;
                // MM3_RESUMECHAIN: preserve the FULL register file at the sleep yield so the LOOP9 catch can
                // re-enter the interrupted guest chain at an interior return address with its original context.
                // Without this, resuming at e.g. FUN_02024D4C's +0x6 arrives with r0-r3 zeroed and the chain writes
                // garbage to DISPCNT (PC_REPORT §27).
                YieldRegisters = [ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7,
                    ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14];
                YieldCpsr = ctx.CPSR;
                throw new NTRModern.ThreadYield(pc & ~1u, resumeBlock, awayBlock, ctx.R13, ctx.CPSR, ctx.R14, stackPc);
            }

            if (s_loopLocal < 20)
            {
                s_loopLocal++;
                Console.Error.WriteLine(
                    $"LOOP7 in-place pc=0x{pc & ~1u:X8} block=0x{resumeBlock:X8} token={IsToken(pc)} sp=0x{ctx.R13:X8}");
            }

            // Experiment (MM3_LOOPRESCHED=1): an interrupt return is the natural point to notice a task that
            // became ready while the CPU was executing someone else. Without it a woken task is never picked up
            // (PC_REPORT §896). The scheduler may switch, which surfaces as ThreadYield for the loop to handle.
            if (Environment.GetEnvironmentVariable("MM3_LOOPRESCHED") == "1"
                && stoppedAt is not null
                && !IsArm7SwitchRoutine(pc)
                && FindReadyArm7TaskOtherThan(Boot.LoopCurrentBlock, out uint readyTask))
            {
                if (s_reschedLog++ < 20)
                {
                    Console.Error.WriteLine(
                        $"LOOPRESCHED at pc=0x{pc & ~1u:X8} current=0x{Boot.LoopCurrentBlock:X8} ready=0x{readyTask:X8} chain={Arm7ReadyChain()}");
                }

                cpu.Functions.Lookup(0x037FC430u)(ctx);
                if (s_reschedLog <= 20)
                {
                    Console.Error.WriteLine($"LOOPRESCHED after slot=0x{cpu.Peek32(0x038053BC):X8} chain={Arm7ReadyChain()}");
                }
            }

            if (resumeBlock is >= 0x02000000u and < 0x04000000u && s_loopBlocks++ < 12)
            {
                try
                {
                    Console.Error.WriteLine(
                        $"LOOP7 block=0x{resumeBlock:X8} pc=0x{pc & ~1u:X8} "
                        + $"[+0x38]=0x{cpu.Peek32(resumeBlock + 0x38):X8} [+0x3C]=0x{cpu.Peek32(resumeBlock + 0x3C):X8} "
                        + $"[+0x40]=0x{cpu.Peek32(resumeBlock + 0x40):X8} [+0x44]=0x{cpu.Peek32(resumeBlock + 0x44):X8} "
                        + $"[+0x48]=0x{cpu.Peek32(resumeBlock + 0x48):X8} [+0x00]=0x{cpu.Peek32(resumeBlock):X8}");
                }
                catch (Exception) { }
            }

            return false;
        }

        // A host-side pump (MM3_TIMERPUMP) is running guest code on this CPU's parked activation. Parking again would
        // double-park the same host thread and lose the activation, so every requested switch continues in place.
        if (NTRModern.SystemClock.NoParkDepth > 0)
        {
            if (s_pumpSwitchLog < 20)
            {
                s_pumpSwitchLog++;
                Console.Error.WriteLine($"PUMP-SWITCH-INPLACE pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} sp=0x{ctx.R13:X8}");
            }

            return false;
        }

        // The ARM7 firmware's own task switch pops the target PC from a per-task save area. When that area was never
        // initialised the popped value is garbage (0x18, 0xFFFFFFFC, ...) and following it destroys the execution
        // stream (PC_REPORT §461/§465). With MM3_A7FALLBACK=1 a bogus ARM7 target is reported and the switch is
        // treated as "no other task": the current activation keeps its saved PC instead of jumping into garbage.
        if (Environment.GetEnvironmentVariable("MM3_A7FALLBACK") == "1"
            && cpu.Processor == NTRModern.Processor.ARM7
            && !IsToken(pc)
            && (pc & ~1u) is not (>= 0x02380000u and < 0x02390000u)
            && (pc & ~1u) is not (>= 0x027E0000u and < 0x02800000u)
            && (pc & ~1u) is not (>= 0x037F8000u and < 0x03820000u))
        {
            if (s_a7BogusLog++ < 12)
            {
                Console.Error.WriteLine($"A7BOGUSSWITCH target=0x{pc:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} stoppedAt=0x{(stoppedAt?.PC ?? 0):X8}");
            }

            var current = SystemClock.CurrentThread(NTRModern.Processor.ARM7);
            if (_saved.TryGetValue(current, out var stored))
            {
                pc = stored.PC;
                ctx.R13 = stored.SP;
            }

            return false;
        }

        if (IsToken(pc))
        {
            ResumeFromToken(pc);
            return false;
        }

        if (CtxTrace && s_ctxTraceCount < 4000)
        {
            s_ctxTraceCount++;
            Console.Error.WriteLine(
                $"CTXTRACE #{s_ctxTraceCount} continueAt cpu={cpu.Processor} resumePc=0x{pc & ~1u:X8}" +
                $" guestPc=0x{ctx.R14:X8} guestSp=0x{ctx.R13:X8} away=0x{awayBlock:X8} resumeBlock=0x{resumeBlock:X8}" +
                $" host={HostContinuation()}");
        }

        if (Environment.GetEnvironmentVariable("MM3_LRLOG") == "1" && (pc & ~1u) == 0x0200373Cu)
        {
            Console.Error.WriteLine($"LRLOG resume=0x0200373C lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} stoppedPc=0x{(stoppedAt?.PC ?? 0):X8}");
        }

        var key = (PC: pc & ~1u, SP: ctx.R13);
        if (stoppedAt == key)
        {
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD continue-in-place pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8}");
            }

            return false;
        }

        // Experiment (MM3_PARKBUDGET=<n>): allow a task to skip up to n consecutive parks, so one wake-up lets it
        // run several scheduler steps instead of blocking again immediately (PC_REPORT §853).
        if (cpu.Processor == NTRModern.Processor.ARM7
            && int.TryParse(Environment.GetEnvironmentVariable("MM3_PARKBUDGET"), out int parkBudget)
            && parkBudget > 0)
        {
            if (s_parkBudgetUsed < parkBudget)
            {
                s_parkBudgetUsed++;
                if (s_parkBudgetLog++ < 8)
                {
                    Console.Error.WriteLine($"PARKBUDGET used={s_parkBudgetUsed} pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8}");
                }

                return false;
            }

            s_parkBudgetUsed = 0;
        }

        // Experiment (MM3_A7NOPARK=1): never park the ARM7 - treat every ARM7 thread-switch as "continue in place".
        // Tests whether the guest really parks there or whether our switch detection is too eager (PC_REPORT §669).
        if (cpu.Processor == NTRModern.Processor.ARM7
            && Environment.GetEnvironmentVariable("MM3_A7NOPARK") == "1")
        {
            if (s_a7NoPark < 6)
            {
                s_a7NoPark++;
                Console.Error.WriteLine($"A7NOPARK pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} stopped=0x{(stoppedAt?.PC ?? 0):X8}");
            }

            return false;
        }

        // Experiment (MM3_IRQRET_INPLACE=1): an exception return that carries no task context at all (an IRQ return)
        // must continue in place. Treating it as a switch parked the activation under a synthetic key and produced the
        // "away=0/resume=0" entries in MM3_SWLOG (PC_REPORT §799).
        if (Environment.GetEnvironmentVariable("MM3_IRQRET_INPLACE") == "1"
            && awayBlock == 0
            && resumeBlock == 0
            && stoppedAt is null)
        {
            if (s_threadIpLog++ < 12)
            {
                Console.Error.WriteLine($"IRQRET-INPLACE pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8}");
            }

            return false;
        }

        // The game restored the context of the very thread that is running: there is nothing to switch to, and
        // treating it as a new thread (or as a park) would abandon the C# stack that is already executing it.
        if (awayBlock != 0 && resumeBlock == awayBlock)
        {
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD same-block pc=0x{pc & ~1u:X8} block=0x{resumeBlock:X8}");
            }

            return false;
        }

        var processor = cpu.Processor;
        SystemClock.HostThread? target = null;

        // This game's ARM9 saves the *scheduler's* return address in the context block, so the block's "PC" is not a
        // resume point at all (§123). A thread's stack pointer is its real identity, so look a parked activation up
        // by SP first whenever a saved context is available.
        if (stoppedAt is { SP: not 0 } parkedContext)
        {
            // Experiment (MM3_VALIDCTX=1): pick a parked activation whose saved PC is a plausible ARM7 code address,
            // preferring the entry parked under the key the guest is asking for. Matching by SP alone always missed
            // and taking an arbitrary entry resumed at PC=0 (PC_REPORT §676/§677).
            if (Environment.GetEnvironmentVariable("MM3_VALIDCTX") == "1" && cpu.Processor == NTRModern.Processor.ARM7)
            {
                (uint Key, int Index)? best = null;
                foreach (var (k, list) in _stopped)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (!_parkedCtx.TryGetValue(list[i].Thread, out var pc2))
                        {
                            continue;
                        }

                        uint c = pc2.PC & ~1u;
                        bool code = (c >= 0x037F8000u && c < 0x03820000u) || (c >= 0x02380000u && c < 0x023A0000u);
                        if (!code)
                        {
                            continue;
                        }

                        if (best is null)
                        {
                            best = (k, i);
                        }
                    }
                }

                if (best is { } chosen)
                {
                    var list = _stopped[chosen.Key];
                    target = list[chosen.Index].Thread;
                    list.RemoveAt(chosen.Index);
                    if (list.Count == 0)
                    {
                        _stopped.Remove(chosen.Key);
                    }

                    if (s_validCtxLog < 12)
                    {
                        s_validCtxLog++;
                        var pc2 = _parkedCtx[target];
                        Console.Error.WriteLine($"VALIDCTX key=0x{chosen.Key:X8} pc=0x{pc2.PC:X8} sp=0x{pc2.SP:X8} stoppedSp=0x{parkedContext.SP:X8}");
                    }
                }
            }

            foreach (var (parkKey, parkedList) in target is null ? _stopped : new Dictionary<uint, List<(uint SP, SystemClock.HostThread Thread)>>())
            {
                // Experiment (MM3_KEYONLY=1): match by task key only. The ARM7 identifies a task by its task-structure
                // address and its stack depth changes between park and resume, so requiring SP equality makes every
                // switch miss (PC_REPORT §676).
                int index = Environment.GetEnvironmentVariable("MM3_KEYONLY") == "1"
                    ? (parkedList.Count > 0 ? parkedList.Count - 1 : -1)
                    : parkedList.FindIndex(entry => entry.SP == parkedContext.SP);
                if (index < 0)
                {
                    continue;
                }

                target = parkedList[index].Thread;
                parkedList.RemoveAt(index);
                if (parkedList.Count == 0)
                {
                    _stopped.Remove(parkKey);
                }

                if (s_threadLog)
                {
                    Console.Error.WriteLine($"THREAD resume-by-saved-sp pc=0x{pc & ~1u:X8} sp=0x{parkedContext.SP:X8}");
                }

                break;
            }
        }

        // Never key a parked thread by its saved PC: this game's ARM9 saves the scheduler's return address there, so
        // two different threads produce the same "PC" and become interchangeable in the lookup (PC_REPORT §125).
        // The SP is unique per thread.
        uint lookupKey = resumeBlock != 0 ? resumeBlock : key.SP;
        if (Environment.GetEnvironmentVariable("MM3_SWLOG") == "1" && s_swLog < 80)
        {
            s_swLog++;
            Console.Error.WriteLine(
                $"SW n={s_swLog} pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} "
                + $"key=0x{lookupKey:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} tid={Environment.CurrentManagedThreadId} "
                + $"stoppedAt={(stoppedAt is { } sa ? $"0x{sa.PC:X8}/0x{sa.SP:X8}" : "none")}");
        }

        if (s_switchLog < 80 && Environment.GetEnvironmentVariable("MM3_SWITCHLOG") == "1" && processor == NTRModern.Processor.ARM9 && awayBlock != 0)
        {
            s_switchLog++;
            Console.Error.WriteLine($"SWITCH pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} key=0x{lookupKey:X8} parked=[{string.Join(", ", _stopped.Keys.Select(k => $"0x{k:X8}"))}]");
        }
        if (Environment.GetEnvironmentVariable("MM3_ARM9THREAD") == "1" && processor == NTRModern.Processor.ARM9)
        {
            Console.Error.WriteLine($"A9LOOK key=0x{lookupKey:X8} resumeBlock=0x{resumeBlock:X8} pc=0x{key.PC:X8} sp=0x{key.SP:X8} parked=[{string.Join(", ", _stopped.Keys.Select(k => $"0x{k:X8}"))}]");
        }
        if (target is null && s_threadLog && s_resumeMisses++ < 6)
        {
            var sps = string.Join(", ", _stopped.Values.SelectMany(list => list).Select(e => $"0x{e.SP:X8}"));
            Console.Error.WriteLine($"THREAD resume-miss stoppedSp=0x{(stoppedAt?.SP ?? 0):X8} key=0x{lookupKey:X8} parkedSps=[{sps}]");
        }

        if (target is null && _stopped.TryGetValue(lookupKey, out var parked) && parked.Count > 0)
        {
            (uint SP, SystemClock.HostThread Thread) entry = parked[^1];
            if (Environment.GetEnvironmentVariable("MM3_TAKELOG") == "1" && s_takeLog++ < 40)
            {
                Console.Error.WriteLine(
                    $"TAKE key=0x{lookupKey:X8} sp=0x{entry.SP:X8} remain={parked.Count - 1} "
                    + $"saved={(_saved.TryGetValue(entry.Thread, out var sv) ? $"0x{sv.PC:X8}" : "none")}");
            }
            parked.RemoveAt(parked.Count - 1);
            if (parked.Count == 0)
            {
                _stopped.Remove(lookupKey);
            }

            NTRModern.DebugState.ThreadSwitches++;
            target = entry.Thread;

            // Remember which task block this activation now belongs to. A later park needs it as its key; without it
            // awayBlock degrades to a stack pointer and the switch can never match again (PC_REPORT §477).
            if (Environment.GetEnvironmentVariable("MM3_BLOCKKEY") == "1" && resumeBlock != 0)
            {
                _blockOf[target] = resumeBlock;
                _activationOfBlock[resumeBlock] = target;
            }
            if (s_threadLog && entry.SP != key.SP)
            {
                Console.Error.WriteLine($"THREAD resume key=0x{lookupKey:X8} pc=0x{key.PC:X8} parkedSp=0x{entry.SP:X8} liveSp=0x{key.SP:X8}");
            }
        }

        // The parked key and the resumed key are two names for the same thread (a block address on one side, a
        // resume PC or nothing on the other). A thread's stack pointer is unique, so fall back to it when the keys
        // disagree — otherwise every switch starts a brand-new host thread and loses the activation (PC_REPORT §106).
        if (target is null && key.SP != 0)
        {
            foreach (var (_, parkedList) in _stopped)
            {
                int index = parkedList.FindIndex(entry => entry.SP == key.SP);
                if (index < 0)
                {
                    continue;
                }

                target = parkedList[index].Thread;
                parkedList.RemoveAt(index);
                if (s_threadLog)
                {
                    Console.Error.WriteLine($"THREAD resume-by-sp pc=0x{pc & ~1u:X8} sp=0x{key.SP:X8}");
                }

                break;
            }
        }

        // The ARM7 firmware identifies a task by its task-structure address (0x038054F4 / 0x038057A4); the stack
        // pointer only reflects how deep that task currently is. Its switches therefore park under one key and resume
        // under another, so every switch misses and a fresh host thread is created instead (PC_REPORT §476). Match by
        // block address for the ARM7 when MM3_BLOCKKEY=1, and take the parked activation even if its SP differs.
        if (target is null
            && Environment.GetEnvironmentVariable("MM3_BLOCKKEY") == "1"
            && cpu.Processor == NTRModern.Processor.ARM7
            && resumeBlock != 0)
        {
            foreach (var (_, parkedList) in _stopped)
            {
                int index = parkedList.FindIndex(entry =>
                    _blockOf.TryGetValue(entry.Thread, out uint parkedBlock) && parkedBlock == resumeBlock);
                if (index < 0)
                {
                    continue;
                }

                target = parkedList[index].Thread;
                parkedList.RemoveAt(index);
                if (s_threadLog)
                {
                    Console.Error.WriteLine($"THREAD resume-by-block pc=0x{pc & ~1u:X8} block=0x{resumeBlock:X8}");
                }

                break;
            }
        }

        // Experiment (MM3_NOTARGETNEW=1): when no parked activation matches the restored context, still treat the
        // transfer as a real switch (park this activation, start a new host activation for the restored context)
        // instead of executing it inline on the caller's frames. Executing it inline is what leaves the caller's
        // generated code running with another thread's registers (PC_REPORT §766).
        bool noTargetNew = Environment.GetEnvironmentVariable("MM3_NOTARGETNEW") == "1";
        if (target is null && _stopped.Count > 0 && !noTargetNew)
        {
            // Other activations are parked but none matches this switch: continuing in place keeps the CPU running
            // (and therefore time, IRQ delivery and time-based hardware progressing) instead of blocking everything
            // in a terminal all-parked state (PC_REPORT §206/§207).
            // MM3_CTXGUARD uses this counter to know the caller's registers were replaced by the loaded context.
            _inlineContinues++;
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD no-target-continue pc=0x{pc & ~1u:X8} key=0x{lookupKey:X8} sp=0x{key.SP:X8} away=0x{awayBlock:X8} resumeBlock=0x{resumeBlock:X8} parked=[{string.Join(", ", _stopped.Keys.Select(k => $"0x{k:X8}"))}]");
            }

            return false;
        }

        if (target is null)
        {
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD new pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} block=0x{resumeBlock:X8} away=0x{awayBlock:X8} stopped=[{string.Join(", ", _stopped.Keys.Select(k => $"0x{k:X8}"))}]");
            }
            if (!cpu.Functions.Contains(pc))
            {
                if (Environment.GetEnvironmentVariable("MM3_DUMP_AT") is { Length: > 0 } dumpAt
                    && uint.TryParse(dumpAt.TrimStart('0', 'x', 'X'), System.Globalization.NumberStyles.HexNumber, null, out uint dumpAddress))
                {
                    var text = new System.Text.StringBuilder();
                    text.AppendLine($"MEM at 0x{dumpAddress & ~3u:X8} (switch target 0x{pc & ~1u:X8}):");
                    for (int row = 0; row < 64; row += 16)
                    {
                        text.Append("  +0x").Append(row.ToString("X3")).Append(':');
                        for (int i = 0; i < 16; i += 4)
                        {
                            text.Append($" {cpu.Peek32((dumpAddress & ~3u) + (uint)(row + i)):X8}");
                        }

                        text.AppendLine();
                    }

                    Console.Error.Write(text.ToString());
                }

                throw new InvalidOperationException(
                    $"The {processor} switched to a thread at 0x{pc & ~1u:X8}, which isn't a recompiled function.");
            }

            if (Environment.GetEnvironmentVariable("MM3_NEWTHREAD") == "1")
            {
                Console.Error.WriteLine($"NEWTHREAD {processor} pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(8))
                {
                    Console.Error.WriteLine("        at " + line.Trim());
                }
            }

            NTRModern.DebugState.ThreadCreates++;
            int s_actLog = 0;
            _created++;
            target = SystemClock.CreateThread(processor, () =>
            {
                if (s_actLog < 20 && Environment.GetEnvironmentVariable("MM3_ACTLOG") == "1")
                {
                    s_actLog++;
                    Console.Error.WriteLine($"ACTLOG {processor} enter pc=0x{pc:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
                }

                // With MM3_CTXPARK an activation can be restarted at its own saved PC instead of returning through the
                // OS_LoadContext call that switched it away (NTRModern.ActivationRestart).
                uint entryPc = pc;
                // Lab-only (MM3_ACTLR=1, A1.208): a fresh activation has no caller, yet it runs on the SHARED context
                // whose R14 still holds whatever the previous chain left there. A1.203 measured FUN_02002A00 starting
                // with entryLr=0x0200348D (inside the scheduler spin) because of this inheritance, and that stale LR
                // detached the draw chain. Point the activation's LR at its own entry so its epilogue cannot compare
                // against an unrelated value. Default off.
                if (Environment.GetEnvironmentVariable("MM3_ACTLR") == "1" && ctx.R14 != (entryPc | 1u))
                {
                    if (s_actLog < 20 && Environment.GetEnvironmentVariable("MM3_ACTLRLOG") == "1")
                    {
                        s_actLog++;
                        Console.Error.WriteLine($"ACTLR pc=0x{entryPc:X8} lr was=0x{ctx.R14:X8} -> 0x{(entryPc | 1u):X8}");
                    }

                    ctx.R14 = entryPc | 1u;
                }

                for (int restarts = 0; ; restarts++)
                {
                    try
                    {
                        cpu.Functions.RunFrom(ctx, entryPc);
                        break;
                    }
                    catch (NTRModern.ThreadYield activationYield)
                        when (Environment.GetEnvironmentVariable("MM3_ACTYIELD") == "1")
                    {
                        // Experiment (MM3_ACTYIELD=1): an explicit-engine adapter throws ThreadYield out of this
                        // activation instead of letting the outer loop handle it. Catch it here so the activation
                        // continues at the guest's own resume PC rather than tearing the whole CPU down
                        // (PC_REPORT §1140).
                        if (Environment.GetEnvironmentVariable("MM3_ACTYIELDLOG") == "1" && s_actLog < 40)
                        {
                            s_actLog++;
                            Console.Error.WriteLine(
                                $"ACTYIELD {processor} n={restarts} pc=0x{activationYield.PC:X8} sp=0x{ctx.R13:X8}");
                        }

                        if ((activationYield.PC & ~1u) == 0)
                        {
                            break;
                        }

                        // The yield target is usually the sleep primitive's own resume point. Re-entering it
                        // immediately just sleeps again, so let the clock advance and the partner run first; that is
                        // what production's scheduler does when it picks the next task.
                        try
                        {
                            NTRModern.SystemClock.Halt(
                                processor,
                                () => NTRModern.Hardware.InterruptsOf(processor).IsPending);
                        }
                        catch (InvalidOperationException)
                        {
                            break;
                        }

                        entryPc = activationYield.PC & ~1u;
                        continue;
                    }
                    catch (NTRModern.ActivationRestart restart)
                    {
                        if (restarts >= 64)
                        {
                            throw new InvalidOperationException(
                                $"The {processor} activation restarted 64 times without making progress (pc=0x{restart.PC:X8}).");
                        }

                        entryPc = restart.PC;
                        var restartRegs = restart.Regs;
                        (ctx.R0, ctx.R1, ctx.R2, ctx.R3) = (restartRegs[0], restartRegs[1], restartRegs[2], restartRegs[3]);
                        (ctx.R4, ctx.R5, ctx.R6, ctx.R7) = (restartRegs[4], restartRegs[5], restartRegs[6], restartRegs[7]);
                        (ctx.R8, ctx.R9, ctx.R10, ctx.R11) = (restartRegs[8], restartRegs[9], restartRegs[10], restartRegs[11]);
                        (ctx.R12, ctx.R13, ctx.R14) = (restartRegs[12], restartRegs[13], restartRegs[14]);
                        ctx.WriteCPSR(restart.CPSR, 0xF);
                        cpu.Functions.ClearUnwind();
                        if (s_ctxParkLog++ < 24)
                        {
                            Console.Error.WriteLine(
                                $"CTXPARK enter pc=0x{entryPc:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} n={restarts + 1}");
                        }
                    }
                }

                if (Environment.GetEnvironmentVariable("MM3_ACTLOG") == "1")
                {
                    var rr = NTRModern.RecentAddresses.Recent(processor, 3);
                    Console.Error.WriteLine(
                        $"ACTLOG {processor} exit pc=0x{pc:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} "
                        + $"recent=[{string.Join(" ", System.Array.ConvertAll(rr, x => $"0x{x:X8}"))}] "
                        + $"isCode={cpu.Functions.IsCodeAddress(pc)}");
                }

                // Experiment (MM3_RESIDENT=1): an activation created here is just "run a slice of guest code"; when it
                // returns the thread ends and the CPU is marked IsStopped, which makes the partner's Limit() unbounded
                // and freezes the whole hand-off (PC_REPORT §712). Keep it resident instead.
                if (Environment.GetEnvironmentVariable("MM3_RESIDENT") == "1")
                {
                    uint idlePc = 0x037FC968u;
                    if (uint.TryParse((Environment.GetEnvironmentVariable("MM3_IDLEPC") ?? "037FC968").Replace("0x", ""),
                            System.Globalization.NumberStyles.HexNumber, null, out uint cfgIdle))
                    {
                        idlePc = cfgIdle;
                    }

                    try
                    {
                        for (long again = 0; again < 2_000_000; again++)
                        {
                            uint resume = cpu.Functions.IsCodeAddress(idlePc) ? idlePc : pc;
                            if (!cpu.Functions.IsCodeAddress(resume))
                            {
                                break;
                            }

                            cpu.Functions.RunFrom(ctx, resume);
                        }
                    }
                    catch (Exception residentError)
                    {
                        Console.Error.WriteLine($"RESIDENT {processor} stopped: {residentError.GetType().Name}");
                    }
                }
            }, $"activation-0x{pc:X8}");
        }

        if (target is null && Environment.GetEnvironmentVariable("MM3_LOOKUPFAIL") == "1" && s_lookupFail < 20)
        {
            s_lookupFail++;
            var keys = string.Join(", ", _stopped.Select(kv => $"0x{kv.Key:X8}[{string.Join("/", kv.Value.Select(e => $"0x{e.SP:X8}"))}]"));
            Console.Error.WriteLine(
                $"LOOKUPFAIL {cpu.Processor} n={s_lookupFail} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} "
                + $"pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} stoppedKeys={_stopped.Count} "
                + $"parked=[{keys}] saved={_saved.Count}");
        }

        // Experiment (MM3_LASTPARK=1): never let parking leave the CPU with no runnable host thread, otherwise the
        // guest can never run code again (PC_REPORT §740/§741).
        if (target is null
            && Environment.GetEnvironmentVariable("MM3_LASTPARK") == "1"
            && cpu.Threads.ParkedCount + 1 >= cpu.Threads.LiveCount)
        {
            return false;
        }

        // Experiment (MM3_PENDPARK=1): a CPU with a pending, enabled interrupt must be given the CPU now - parking it
        // means the interrupt is never taken (PC_REPORT §737).
        if (target is null
            && Environment.GetEnvironmentVariable("MM3_PENDPARK") == "1"
            && NTRModern.Hardware.InterruptsOf(cpu.Processor).IsPending)
        {
            return false;
        }

        if (Environment.GetEnvironmentVariable("MM3_PARKLOG") == "1")
        {
            try
            {
                lock (s_parkLogLock)
                {
                    System.IO.File.AppendAllText(@"C:\Games\MM3\work\park.log",
                        $"PARK {cpu.Processor} pc=0x{pc & ~1u:X8} away=0x{awayBlock:X8} resume=0x{resumeBlock:X8} "
                        + $"targetNull={(target is null)} sp=0x{ctx.R13:X8} tid={Environment.CurrentManagedThreadId} "
                        + $"parkedCount={cpu.Threads.ParkedCount}{Environment.NewLine}");
                }
            }
            catch { }
        }

        if (stoppedAt is { } at)
        {
            // Same-thread trampoline fast path (PC_REPORT §865, HANDOVER §14). Not implemented yet: the hook always
            // returns false so behaviour is unchanged, but this is the exact insertion point for the next session.
            if (Environment.GetEnvironmentVariable("MM3_TRAMPOLINE") == "1"
                && TryTrampoline(ctx, cpu.Processor, at.PC, awayBlock, resumeBlock))
            {
                return false;
            }

            // Same reasoning as the lookup: park by the block when known, otherwise by the (unique) stack pointer.
            uint parkKey = awayBlock != 0 ? awayBlock : at.SP;
            if (awayBlock == 0
                && Environment.GetEnvironmentVariable("MM3_BLOCKKEY") == "1"
                && cpu.Processor == NTRModern.Processor.ARM7
                && _blockOf.TryGetValue(SystemClock.CurrentThread(cpu.Processor), out uint knownBlock)
                && knownBlock != 0)
            {
                parkKey = knownBlock;
            }
            if (Environment.GetEnvironmentVariable("MM3_ARM9THREAD") == "1" && cpu.Processor == NTRModern.Processor.ARM9)
            {
                Console.Error.WriteLine($"A9PARK key=0x{parkKey:X8} awayBlock=0x{awayBlock:X8} pc=0x{at.PC:X8} sp=0x{at.SP:X8}");
            }
            if (!_stopped.TryGetValue(parkKey, out var parkedList))
            {
                _stopped[parkKey] = parkedList = [];
            }

            // Experiment (MM3_CTXWRITEBACK=1): the guest's own OS_LoadContext restores a task from its context block
            // (CPSR at +0, r0..r12 at +4.., sp/lr/return at +0x38..+0x44). The port keeps parked activations in host
            // threads only, so write the registers back into that block or the guest scheduler resumes garbage
            // (PC_REPORT §834).
            if (Environment.GetEnvironmentVariable("MM3_CTXWRITEBACK") == "1"
                && cpu.Processor == NTRModern.Processor.ARM7
                && parkKey is >= 0x02000000u and < 0x04000000u)
            {
                uint block = parkKey;
                cpu.Write32(block, ctx.CPSR);
                uint[] regsToWrite = [ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7, ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12];
                for (int wi = 0; wi < regsToWrite.Length; wi++)
                {
                    cpu.Write32(block + 4 + (uint)(wi * 4), regsToWrite[wi]);
                }

                cpu.Write32(block + 0x38, at.SP);
                cpu.Write32(block + 0x3C, at.PC + 4);
                cpu.Write32(block + 0x40, at.PC + 4);
                cpu.Write32(block + 0x44, at.SP);
                if (Environment.GetEnvironmentVariable("MM3_CTXWRITEBACKLOG") == "1" && s_ctxWriteback++ < 8)
                {
                    Console.Error.WriteLine($"CTXWB key=0x{block:X8} pc=0x{at.PC:X8} sp=0x{at.SP:X8} cpsr=0x{ctx.CPSR:X8}");
                }
            }

            var parkedThread = SystemClock.CurrentThread(processor);
            parkedList.Add((at.SP, parkedThread));
            _parkedCtx[parkedThread] = new ParkedCtx
            {
                Regs = new[] { ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R4, ctx.R5, ctx.R6, ctx.R7, ctx.R8, ctx.R9, ctx.R10, ctx.R11, ctx.R12, ctx.R13, ctx.R14, 0u },
                CPSR = ctx.CPSR,
                PC = _saved.TryGetValue(parkedThread, out var savedPc)
                    ? savedPc.PC
                    : (cpu.Processor == NTRModern.Processor.ARM7 ? Arm7ResumePc(parkKey, ctx) : at.PC),
                SP = at.SP,
                Unwind = cpu.Functions.SaveUnwindState(),
            };
            if (cpu.Processor == NTRModern.Processor.ARM7
                && Environment.GetEnvironmentVariable("MM3_A7PARKDUMP") == "1" && s_a7ParkDump < 24)
            {
                s_a7ParkDump++;
                Console.Error.WriteLine(
                    $"A7PARK n={s_a7ParkDump} atPC=0x{at.PC:X8} atSP=0x{at.SP:X8} key=0x{parkKey:X8} "
                    + $"resume=0x{pc & ~1u:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} "
                    + $"sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} cpsr=0x{ctx.CPSR:X8} "
                    + $"parkedHere={parkedList.Count} parkedTotal={ParkedCount}");
            }
            if (Tokens && _tokenOf.TryGetValue(parkedThread, out uint parkedToken))
            {
                _parkedByToken[parkedToken] = parkedThread;
            }
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD park block=0x{parkKey:X8} (pc=0x{at.PC:X8}) sp=0x{ctx.R13:X8} and resume 0x{pc & ~1u:X8} (block=0x{resumeBlock:X8})");
                if (s_threadStack)
                {
                    foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(18))
                    {
                        Console.Error.WriteLine("        at " + line.Trim());
                    }
                }
            }

            // A context switch consumes any pending unwind: the switch itself is the control transfer. Leaving it on
            // the stack made the *switched-away* thread abort its caller on resume (`TRY 0x02000BD2 top=0x02003156`,
            // PC_REPORT §139).
            // A context switch is not instantaneous: charge a small quantum so time-based hardware conditions (timer
            // ticks, the SPI busy window, DMA completion) can make progress even when the guest's scheduler ping-pongs
            // between threads without executing anything (PC_REPORT §205/§206).
            NTRModern.SystemClock.CyclesOf(processor) += 64;

            NTRModern.DebugState.ThreadSwitches++;

            // Hardware resumes a saved thread through the SaveContext epilogue: the context block's r0 slot holds 1
            // (SaveContext stores `mov r0,#1` before the stm), so after `bx lr` the scheduler's `cmp r0,#0; bne 0x0200317E`
            // takes the branch and *returns from the scheduler* to the thread's own caller. Our host-frame resume never
            // executes that epilogue, so the guest's r0 stayed 0 and the resumed thread fell through to LoadContext again
            // — the endless ping-pong of PC_REPORT §351. Restoring r0 from the block restores the documented behaviour.
            if (Environment.GetEnvironmentVariable("MM3_RESUMER0") == "1" && lookupKey >= 0x02000000u && lookupKey < 0x02400000u)
            {
                try
                {
                    ctx.R0 = cpu.Peek32(lookupKey + 0x04);
                }
                catch (System.NotSupportedException)
                {
                }
            }

            BeginTrace(lookupKey);

            // Experiment (MM3_CTXPARK=1, ARM7): hardware never returns from OS_LoadContext. The context loaded by the
            // guest (ctx holds the *target* thread's registers at this point, see PC_REPORT §766.6) is remembered for
            // the target activation, so when it is switched back in it resumes at its own PC with its own registers
            // instead of letting the caller continue after the switch call.
            if (Environment.GetEnvironmentVariable("MM3_CTXPARK") == "1"
                && processor == NTRModern.Processor.ARM7
                && resumeBlock != 0
                && !IsArm7SwitchRoutine(pc))
            {
                _pendingRestart[target] = new NTRModern.ActivationRestart(pc & ~1u, ctx.R13, SnapshotRegs(ctx), ctx.CPSR);
                if (s_ctxParkLog++ < 24)
                {
                    Console.Error.WriteLine(
                        $"CTXPARK snapshot pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} block=0x{resumeBlock:X8}");
                }
            }

            SystemClock.ResumeThreadAndWait(processor, target);

            if (Environment.GetEnvironmentVariable("MM3_CTXPARK") == "1"
                && _pendingRestart.Remove(parkedThread, out var restart))
            {
                _parkedCtx.Remove(parkedThread);
                if (s_ctxParkLog++ < 24)
                {
                    Console.Error.WriteLine(
                        $"CTXPARK resume pc=0x{restart.PC:X8} sp=0x{restart.SP:X8} cpsr=0x{restart.CPSR:X8} tid={Environment.CurrentManagedThreadId}");
                }

                throw restart;
            }

            return true;
        }
        else
        {
            // No saved context to park under (this switch happens from inside an interrupt, where the OS saves the
            // *interrupted* thread rather than the handler). Discarding the current stack there made the IRQ
            // handler "return" into garbage (PC_REPORT §105), so park it under a synthetic key derived from where
            // it stands and wait: if the guest ever switches back to that point it resumes normally.
            uint syntheticKey = ((ctx.R13 & 0xFFFF) << 16) | 1;
            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD park-synthetic key=0x{syntheticKey:X8} pc=0x{pc & ~1u:X8} sp=0x{ctx.R13:X8}");
            }

            if (!_stopped.TryGetValue(syntheticKey, out var parkedList))
            {
                _stopped[syntheticKey] = parkedList = [];
            }

            parkedList.Add((ctx.R13, SystemClock.CurrentThread(processor)));
            // A context switch consumes any pending unwind: the switch itself is the control transfer. Leaving it on
            // the stack made the *switched-away* thread abort its caller on resume (`TRY 0x02000BD2 top=0x02003156`,
            // PC_REPORT §139).
            // A context switch is not instantaneous: charge a small quantum so time-based hardware conditions (timer
            // ticks, the SPI busy window, DMA completion) can make progress even when the guest's scheduler ping-pongs
            // between threads without executing anything (PC_REPORT §205/§206).
            NTRModern.SystemClock.CyclesOf(processor) += 64;

            NTRModern.DebugState.ThreadSwitches++;
            BeginTrace(lookupKey);
            SystemClock.ResumeThreadAndWait(processor, target);
            return true;
        }
    }

    /// <summary>Number of host threads currently parked (blocked in the guest), for diagnostics.</summary>
    /// <summary>Host threads currently parked (blocked in the guest), for diagnostics.</summary>
    /// <summary>The ARM7's task structure sits at (parkKey + 4); the switcher saves the thread's user LR at [task+0x38]
    /// and its own return address at [task+0x3C]. Only the user LR is a usable resume point (PC_REPORT §678).</summary>
    private uint Arm7ResumePc(uint parkKey, RecompContext ctx)
    {
        if (Environment.GetEnvironmentVariable("MM3_PARKPC") != "task")
        {
            return ctx.R14 & ~1u;
        }

        uint task = parkKey + 4;
        uint userLr = cpu.Read32(task + 0x38);
        if (s_taskPcLog < 10)
        {
            s_taskPcLog++;
            Console.Error.WriteLine(
                $"TASKPC key=0x{parkKey:X8} task=0x{task:X8} lr38=0x{userLr:X8} pc3c=0x{cpu.Read32(task + 0x3C):X8} sp40=0x{cpu.Read32(task + 0x40):X8}");
        }

        uint pc = userLr & ~1u;
        if (pc >= 0x02000000u && pc < 0x04000000u)
        {
            return pc;
        }

        return ctx.R14 & ~1u;
    }

    /// <summary>Experiment (MM3_IDLEREVIVE=1): when a CPU runs out of work it must not freeze - on hardware it keeps
    /// executing an idle activation that a later interrupt can preempt. Reviving a parked activation here happens on the
    /// idle path (not inside an IRQ), which is the natural place (PC_REPORT §671).</summary>
    internal bool TryReviveParked(NTRModern.Processor processor)
    {
        if (Environment.GetEnvironmentVariable("MM3_IDLEREVIVE") != "1")
        {
            return false;
        }

        foreach (var (key, list) in _stopped)
        {
            if (list.Count == 0)
            {
                continue;
            }

            var entry = list[^1];
            if (!_parkedCtx.TryGetValue(entry.Thread, out var saved) || _lastCtx is not { } reviveCtx)
            {
                continue;
            }

            list.RemoveAt(list.Count - 1);
            if (list.Count == 0)
            {
                _stopped.Remove(key);
            }

            _parkedCtx.Remove(entry.Thread);
            if (s_reviveLog < 20)
            {
                s_reviveLog++;
                Console.Error.WriteLine($"IDLEREVIVE {processor} key=0x{key:X8} pc=0x{saved.PC:X8} sp=0x{saved.SP:X8} cpsr=0x{saved.CPSR:X8} lr=0x{saved.Regs[14]:X8}");
            }

            uint pc = saved.PC & ~1u;
            var regs = saved.Regs;
            uint cpsr = saved.CPSR;
            var unwind = saved.Unwind;
            _created++;
            NTRModern.SystemClock.CreateThread(processor, () =>
            {
                cpu.Functions.RestoreUnwindState(unwind);
                reviveCtx.R0 = regs[0]; reviveCtx.R1 = regs[1]; reviveCtx.R2 = regs[2]; reviveCtx.R3 = regs[3];
                reviveCtx.R4 = regs[4]; reviveCtx.R5 = regs[5]; reviveCtx.R6 = regs[6]; reviveCtx.R7 = regs[7];
                reviveCtx.R8 = regs[8]; reviveCtx.R9 = regs[9]; reviveCtx.R10 = regs[10]; reviveCtx.R11 = regs[11];
                reviveCtx.R12 = regs[12]; reviveCtx.R13 = regs[13]; reviveCtx.R14 = regs[14];
                cpu.Functions.RunFrom(reviveCtx, pc);
            });
            return true;
        }

        return false;
    }

    /// <summary>Diagnostics: every parked activation's saved resume PC/SP, so a total stall can be read off directly.</summary>
    public void DumpParked(string when)
    {
        int n = 0;
        foreach (var (key, list) in _stopped)
        {
            foreach (var entry in list)
            {
                if (n++ >= 12) return;
                string extra = _parkedCtx.TryGetValue(entry.Thread, out var c)
                    ? $"pc=0x{c.PC:X8} sp=0x{c.SP:X8} cpsr=0x{c.CPSR:X8}"
                    : "pc=?";
                Console.Error.WriteLine($"PARKDUMP {when} key=0x{key:X8} {extra} parkedSp=0x{entry.SP:X8}");
            }
        }
    }

    public int ParkedCount => _stopped.Values.Sum(list => list.Count);

    /// <summary>Diagnostics (MM3_WAKEKEY): releases the parked activations registered under one key, so a stalled
    /// round-robin can be nudged from outside (PC_REPORT §841).</summary>
    public int WakeByKey(uint key)
    {
        if (!_stopped.TryGetValue(key, out var list) || list.Count == 0)
        {
            return 0;
        }

        int released = 0;
        foreach (var entry in list)
        {
            try
            {
                entry.Thread.Running.Release();
                released++;
            }
            catch (Exception)
            {
                // already released
            }
        }

        return released;
    }

    private int _created;

    /// <summary>Diagnostics (MM3_LASTPARK): host threads this CPU has created (never decremented).</summary>
    public int LiveCount => _created;

    /// <summary>
    /// Experimental (MM3_WAKE=1): resume one parked activation. The guest's SDK tick subsystem never runs in our build
    /// (PC_REPORT §218–§236), so a slept thread would otherwise never come back. Used only when the CPU would idle
    /// forever, this emulates the missing "the tick made a thread ready".
    /// </summary>
    /// <summary>
    /// Experimental (MM3_A7WAKE=1): hand the CPU to one parked ARM7 activation without blocking the caller. The ARM7's
    /// two tasks both park and nothing inside the guest ever wakes them (PC_REPORT §467), so IRQ delivery and the
    /// timer tick stop. This emulates "the tick arrived" from outside the guest.
    /// </summary>
    internal bool TryWakeParkedAndExit(NTRModern.Processor processor)
    {
        foreach (var (key, list) in _stopped)
        {
            if (list.Count == 0)
            {
                continue;
            }

            var entry = list[^1];
            list.RemoveAt(list.Count - 1);
            if (list.Count == 0)
            {
                _stopped.Remove(key);
            }

            bool haveCtx = _parkedCtx.TryGetValue(entry.Thread, out var saved);
            if (Environment.GetEnvironmentVariable("MM3_PARKRUNFROM") == "1"
                && _lastCtx is { } wakeCtx
                && haveCtx)
            {
                if (s_runFromLog++ < 10)
                {
                    Console.Error.WriteLine($"PARKRUNFROM key=0x{key:X8} pc=0x{saved.PC:X8} sp=0x{saved.SP:X8} cpsr=0x{saved.CPSR:X8}");
                }

                _parkedCtx.Remove(entry.Thread);
                uint wpc = saved.PC & ~1u;
                uint wsp = saved.SP;
                var unwind = saved.Unwind;
                var fresh = NTRModern.SystemClock.CreateThread(processor, () =>
                {
                    // A parked activation carries its own pending-unwind state; without restoring it the fresh thread
                    // starts inside the abandoned activation's unwind and ThrowIfUnwinding() aborts the run (§645.5).
                    cpu.Functions.RestoreUnwindState(unwind);
                    wakeCtx.R13 = wsp;
                    cpu.Functions.RunFrom(wakeCtx, wpc);
                });

                // Hand the CPU over to the fresh activation. ResumeThreadAndExit throws ThreadTerminated, which the
                // scheduler's Run() turns into "release next"; without the handoff the new host thread stays blocked on
                // its resume semaphore and the CPU never runs again (PC_REPORT §643).
                if (Environment.GetEnvironmentVariable("MM3_PARKRUNFROM_HANDOFF") == "1")
                {
                    NTRModern.SystemClock.EnqueueRunnable(processor, fresh);
                }

                return true;
            }
            NTRModern.SystemClock.ResumeThreadAndExit(processor, entry.Thread);
            return true;
        }

        return false;
    }

    internal bool TryWakeParked(NTRModern.Processor processor)
    {
        foreach (var (key, list) in _stopped)
        {
            if (list.Count == 0)
            {
                continue;
            }

            var entry = list[^1];
            list.RemoveAt(list.Count - 1);
            if (list.Count == 0)
            {
                _stopped.Remove(key);
            }

            if (s_threadLog)
            {
                Console.Error.WriteLine($"THREAD wake-by-shim key=0x{key:X8} sp=0x{entry.SP:X8}");
            }

            NTRModern.SystemClock.ResumeThreadAndWait(processor, entry.Thread);
            return true;
        }

        return false;
    }

    private static int s_resumeMisses;
    private static int s_switchLog;

    /// <summary>Diagnostics: log the blocks executed right after this block is resumed (MM3_TRACE_THREAD=hex).</summary>
    internal static uint TraceBlock;
    internal static int TraceBudget;

    internal static void BeginTrace(uint block)
    {
        if (TraceBlock != 0 && block == TraceBlock)
        {
            TraceBudget = 30;
            Console.Error.WriteLine($"TRACETHREAD resume block=0x{block:X8}");
        }
    }

    internal static void TraceAddress(NTRModern.Processor processor, uint address)
    {
        if (TraceBudget > 0 && processor == NTRModern.Processor.ARM9)
        {
            TraceBudget--;
            Console.Error.WriteLine($"TRACETHREAD block=0x{address:X8}");
        }
    }
    private readonly System.Collections.Generic.Dictionary<SystemClock.HostThread, (uint[] Targets, bool Unwinding)> _unwindOf = [];
    private static int s_a7ParkDump;
    private RecompContext? _lastCtx;
    private static int s_runFromLog;
    private static int s_a7NoPark;
    private static int s_reviveLog;
    private static int s_lookupFail;
    private static readonly object s_parkLogLock = new();
    private static int s_validCtxLog;
    private static int s_taskPcLog;

    // Parked activations' recoverable context (PC/SP/CPSR), recorded at park time. _saved only covers contexts the
    // guest itself saved, which never included the activation that got parked (PC_REPORT §642).
    private readonly Dictionary<SystemClock.HostThread, ParkedCtx> _parkedCtx = new();

    /// <summary>Full guest snapshot of a parked activation: the ARM7 switcher saves 15 registers + CPSR + SP + a resume
    /// point (see PC_REPORT §673), so a partial (PC/SP/CPSR) restore lands back inside the switcher.</summary>
    private sealed class ParkedCtx
    {
        public uint[] Regs = new uint[16];
        public uint CPSR;
        public uint PC;
        public uint SP;
        public (uint[] Targets, bool Unwinding) Unwind;
    }
    private static readonly bool s_threadLog = Environment.GetEnvironmentVariable("MM3_THREADLOG") == "1";
    private static readonly bool s_threadStack = Environment.GetEnvironmentVariable("MM3_THREADSTACK") == "1";
}
