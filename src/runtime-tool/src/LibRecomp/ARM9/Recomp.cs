namespace LibRecomp.ARM9;

/// <summary>
/// <c>Recomp</c> is where the ARM9's recompiled code gets registered and looked up. Don't forget to pass
/// <c>Funcs.Sections</c> and <c>Funcs.OverlaySections</c> from the generated ARM9 code to
/// <see cref="RegisterSections"/> before the game starts.
/// </summary>
public static class Recomp
{
    /// <summary>This is read by recompiled code, so you won't need it yourself.</summary>
    public static bool IsUnwinding => CPU.ARM9.Functions.IsUnwinding;

    /// <summary>Registers the ARM9's generated function tables.</summary>
    public static void RegisterSections(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections, int[] overlaySections)
    {
        CPU.ARM9.Functions.Register(sections, overlaySections);
    }

    /// <summary>
    /// Runs the game's <c>OS_SaveContext</c> and remembers the thread it saved, so the game can switch back to that
    /// thread later. To use it, list <c>OS_SaveContext</c> in <c>returns_twice_funcs</c> and point its patch here.
    /// </summary>
    /// <example>
    /// <code>
    /// Funcs.Patches.OS_SaveContext = ctx => Recomp.SaveContext(ctx, Funcs.Original.OS_SaveContext);
    /// </code>
    /// </example>
    public static void SaveContext(RecompContext ctx, RecompFunc saveContext) => CPU.ARM9.Threads.SaveContext(ctx, saveContext);

    /// <summary>
    /// Continues the game at <paramref name="pc"/> with the registers in <paramref name="ctx"/>, on the stack that
    /// <c>ctx.R13</c> points to. Usually you may need this in a patch for game code that switches stacks by itself,
    /// in place of its jump to the other stack. Your patch carries on once the game gets back to
    /// <paramref name="resumePC"/> with <paramref name="resumeSP"/> in R13.
    /// </summary>
    /// <example>
    /// <code>
    /// // Switch to the task whose stack is in taskSP, and carry on here once the game switches back
    /// (uint resumePC, uint resumeSP) = (ctx.R14, ctx.R13);
    /// ctx.R13 = taskSP;
    /// Recomp.ContinueAt(ctx, taskPC, resumePC, resumeSP);
    /// </code>
    /// </example>
    public static void ContinueAt(RecompContext ctx, uint pc, uint resumePC, uint resumeSP)
    {
        CPU.ARM9.Threads.ContinueAt(ctx, pc, (resumePC & ~1u, resumeSP));
    }

    /// <summary>
    /// Runs the game's <c>CARDi_ReadRom</c>, and lets the game call the code of any overlay that it loads. Point the
    /// patch of <c>CARDi_ReadRom</c> here, otherwise the game can't run any overlay code.
    /// </summary>
    /// <example>
    /// <code>
    /// Funcs.Patches.CARDi_ReadRom = ctx => Recomp.ReadRom(ctx, Funcs.Original.CARDi_ReadRom);
    /// </code>
    /// </example>
    public static void ReadRom(RecompContext ctx, RecompFunc readRom)
    {
        CPU.ARM9.Functions.LoadOverlays(ctx.R1, ctx.R2, ctx.R3);
        readRom(ctx);
    }

    /// <summary>Returns the ARM9 function at an address. Please note that it throws if there isn't one there.</summary>
    public static RecompFunc LookupFunc(uint address) => CPU.ARM9.Functions.Lookup(address);

    /// <summary>Reads guest memory without side effects (debug probes).</summary>
    public static uint Peek32(uint address) => CPU.ARM9.Peek32(address);

    /// <summary>Lab-only (MM3_LDMPC_RET): true when <paramref name="address"/> is inside a recompiled code section.
    /// Generated POP{PC} epilogues use it to tell a real return from a cross-function tail jump, instead of
    /// unconditionally treating the epilogue as a return (A1.200).</summary>
    public static bool IsCode(uint address) => CPU.ARM9.Functions.IsCodeAddress(address);

    /// <summary>Diagnostics/experiments: installs a late-bound override that every dispatch path (direct call, indirect
    /// jump, IRQ Lookup) honours (PC_REPORT §989.7).</summary>
    public static void Intercept(uint address, RecompFunc function) => CPU.ARM9.Functions.Intercept(address, function);

    /// <summary>The real implementation of the function whose interceptor is currently running.</summary>
    public static RecompFunc? InterceptedOriginal => CPU.ARM9.Functions.InterceptedOriginal;

    /// <summary>Diagnostics: how many intercepted dispatches happened (proves the late-bound path is live).</summary>
    public static long InterceptDispatches => Functions.InterceptDispatches;

    /// <summary>Diagnostics (MM3_UWLOG2): counters for temporary instrumentation in generated code.</summary>
    public static int Uw2Count;
    public static int Uw2Depth => CPU.ARM9.Functions.UnwindDepth;

    /// <summary>Diagnostics (MM3_R6LOG): counters for temporary instrumentation in generated code.</summary>
    public static int R6LogCount;
    public static int R6LogCount2;

    /// <summary>Diagnostics: is this address currently on the unwind stack?</summary>
    public static bool UnwindHas(uint target) => CPU.ARM9.Functions.UnwindHas(target);

    /// <summary>Diagnostics: snapshot of the unwind stack.</summary>
    public static uint[] UnwindTargets => CPU.ARM9.Functions.UnwindTargetsSnapshot;

    /// <summary>Diagnostics: number of pending unwind targets.</summary>
    public static int UnwindDepth => CPU.ARM9.Functions.UnwindDepth;

    /// <summary>Phase 1 verification: resolve a guest context block to its owning host activation.</summary>
    public static bool TryFindActivation(uint block, out object? thread)
    {
        bool found = CPU.ARM9.Threads.TryFindActivationForBlock(block, out var t);
        thread = t;
        return found;
    }

    /// <summary>Experiments: deliver whatever interrupt is pending for this CPU right now, ignoring the emulated mask.
    /// An asserted level-triggered IPC request means exactly that on hardware (PC_REPORT §1019).</summary>
    public static void EnterPendingIRQ(RecompContext ctx) => BIOS.EnterIRQ(CPU.ARM9, ctx, null);

    /// <summary>Experiments: let the ARM7 run for one bounded slice from wherever the ARM9 currently is, then
    /// continue. Used at the single poll that waits for an ARM7-set registry bit (PC_REPORT §1006.6).</summary>
    public static void HandOffClockOnce() => NTRModern.SystemClockHelpers.HandOffOnce(NTRModern.Processor.ARM9);

    /// <summary>Diagnostics: the ARM9's last executed address, i.e. what MM3_CPU=1 samples on the reference.</summary>
    public static uint LastAddress => NTRModern.DebugState.LastARM9Address;

    /// <summary>Experiment (MM3_INITGUARD): depth of an initialisation chain whose C# frames must survive a
    /// block-boundary task switch (PC_REPORT §923.16).</summary>
    public static int InitGuardDepth
    {
        get => Threads.InitGuardDepth;
        set => Threads.InitGuardDepth = value;
    }

    /// <summary>Diagnostics (MM3_SETREG): writes guest memory from the host.</summary>
    public static void Poke32(uint address, uint value) => CPU.ARM9.Write32(address, value);

    /// <summary>Diagnostics (MM3_CLRBUSY): writes a halfword in guest memory.</summary>
    public static void Poke16(uint address, ushort value) => CPU.ARM9.Write16(address, value);

    /// <summary>Hooks the guest's context-load routine so the runtime can track thread blocks.</summary>
    public static void RestoreContext(RecompContext ctx, RecompFunc restoreContext) => CPU.ARM9.Threads.RestoreContext(ctx, restoreContext);

    /// <summary>Diagnostic dump of every known thread (MM3_THREADDUMP=1).</summary>
    public static void DumpThreads(string when) => CPU.ARM9.Threads.DumpThreads(when);

    /// <summary>Stage 1 diagnostics: dump the guest-task-keyed context table (MM3_TASKDUMP).</summary>
    public static void DumpTaskTable(string when) => Console.Error.WriteLine($"{when} {CPU.ARM9.TaskTable.Dump()}");

    /// <summary>Stage 3 self-test of the explicit guest execution-frame stack (MM3_EXECSTACKTEST).</summary>
    public static string ExecStackSelfTest() => GuestExecutionStack.SelfTest();

    /// <summary>Stage 4 P2 self-test of the ExecResult driver protocol (MM3_EXECDRIVERTEST).</summary>
    public static string ExecDriverSelfTest() => ExecDriver.SelfTest();

    /// <summary>Host threads parked (blocked in the guest), for diagnostics.</summary>
    public static int ParkedThreads => CPU.ARM9.Threads.ParkedCount;

    /// <summary>Diagnostics: instruction-level probe injected by the generator (MM3_PROBE).</summary>
    public static void Probe(RecompContext ctx, uint address) => Functions.Probe(ctx, address);

    /// <summary>Diagnostics: where each parked activation stopped.</summary>
    public static void DumpParked(string when) => CPU.ARM9.Threads.DumpParked(when);

    /// <summary>Experimental: resume one parked ARM9 activation (used by the MM3_WAKE shim).</summary>
    public static bool WakeParked() => CPU.ARM9.Threads.TryWakeParked(NTRModern.Processor.ARM9);

    /// <summary>Diagnostics: whether a unwind is pending right now.</summary>
    public static bool IsUnwindingNow => CPU.ARM9.Functions.IsUnwinding;

    /// <summary>Diagnostics: log lookups performed while the boot init runs.</summary>
    public static void SetLookupTrace(bool enabled) => CPU.ARM9.Functions.TraceLookups = enabled;

    /// <summary>Diagnostics: trace the blocks executed after the given thread block is resumed.</summary>
    public static void SetThreadTrace(uint block) => Threads.TraceBlock = block;

    /// <summary>Diagnostics: the guest's DTCM base (where the IRQ handler pointer lives at +0x3FFC).</summary>
    public static uint DtcmBaseNow => NTRModern.ARM9.CP15.DTCMBase;

    /// <summary>Diagnostics: the live CPSR of this CPU (I-bit included).</summary>
    public static uint CpsrNow => Boot.ContextOf(NTRModern.Processor.ARM9)?.CPSR ?? 0;

    /// <summary>Diagnostics: current untimed-section depth (events are suppressed while non-zero).</summary>
    public static int UntimedDepth => NTRModern.SystemClock.UntimedDepth;

    /// <summary>IME/IE/IF snapshot, for diagnostics.</summary>
    public static (uint Ime, uint Ie, uint If) IrqState() => (NTRModern.Hardware.InterruptsOf(NTRModern.Processor.ARM9).IME, NTRModern.Hardware.InterruptsOf(NTRModern.Processor.ARM9).IE, NTRModern.Hardware.InterruptsOf(NTRModern.Processor.ARM9).IF);

    /// <summary>
    /// Host fast path for <c>FUN_02000950</c>, the DS "LZ77 backwards" decompressor (PC_REPORT §271/§272). It reproduces the
    /// guest loop exactly: header words live just below <paramref name="end"/>, both pointers walk down, flag bits are read
    /// MSB first, and a back-reference is a 12-bit displacement (+2) with a length derived from the high byte in -0x10 steps.
    /// </summary>
    public static void FastLzBackward(RecompContext ctx)
    {
        uint end = ctx.R0;
        if (end == 0)
        {
            ctx.R0 = 0;
            return;
        }

        var cpu = CPU.ARM9;
        uint header0 = cpu.Peek32(end - 8);
        uint header1 = cpu.Peek32(end - 4);
        uint destEnd = end + header1;
        uint srcEnd = end - (header0 >> 24);
        uint start = end - (header0 & 0x00FFFFFF);

        uint src = srcEnd;
        uint dst = destEnd;
        int bits = 0;
        uint flags = 0;

        while (true)
        {
            if (bits == 0)
            {
                if (src <= start)
                {
                    break;
                }

                flags = cpu.Read8(--src);
                bits = 8;
            }

            bits--;
            if ((flags & 0x80) == 0)
            {
                byte literal = cpu.Read8(--src);
                cpu.Write8(--dst, literal);
            }
            else
            {
                uint b0 = cpu.Read8(--src);
                uint b1 = cpu.Read8(--src);
                uint displacement = ((b1 | (b0 << 8)) & 0x0FFF) + 2;
                int count = (int)((b0 + 0x20) >> 4);
                for (int index = 0; index <= count; index++)
                {
                    byte value = cpu.Read8(dst + displacement);
                    cpu.Write8(--dst, value);
                }
            }

            flags <<= 1;
            if (src <= start)
            {
                break;
            }
        }

        ctx.R0 = 0;
    }

    /// <summary>Exact per-block hook emitted by the generator (diagnostics only).</summary>
    public static void NoteBlock(RecompContext ctx, uint address) => Functions.NoteBlock(ctx, address, 0);

    /// <summary>Unconditional per-function entry counter (cheap; only records when MM3_BLOCKCOUNT is set).</summary>
    /// <summary>Optional diagnostic hook (S2.1): called for every recompiled entry with its address.</summary>
    internal static Action<uint>? EntryHook;

    public static void NoteEntry(uint address)
    {
        EntryHook?.Invoke(address);
        CPU.NoteEntry(address);
    }

    /// <summary>Dumps the block-entry histogram collected with MM3_BLOCKCOUNT=1.</summary>
    public static void DumpBlocks(int top) => CPU.DumpBlocks(top);

    /// <summary>This is called by recompiled code, so you won't need it yourself.</summary>
    public static void IndirectJump(RecompContext ctx, uint target) => CPU.ARM9.Functions.IndirectJump(ctx, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void TailJump(RecompContext ctx, uint link, uint returnAddress) => CPU.ARM9.Functions.TailJump(ctx, link, returnAddress);

    /// <inheritdoc cref="IndirectJump"/>
    public static bool TryResumeAt(uint address) => CPU.ARM9.Functions.TryResumeAt(address);

    /// <summary>Is a mid-function entry waiting to be claimed by the function that owns it?</summary>
    public static bool HasPendingResume => CPU.ARM9.Functions.HasPendingResume;

    /// <summary>Claims a pending mid-function resume (label) for the calling function.</summary>
    public static bool TakePendingResume(uint label) => CPU.ARM9.Functions.TakePendingResume(label);

    /// <summary>Registers the mid-function entry points generated for every function.</summary>
    public static void RegisterResumeTargets((uint Address, uint[] Targets)[] table) => CPU.ARM9.Functions.RegisterResumeTargets(table);
    public static void RegisterLabelTargets((uint Address, uint[] Targets)[] table) => CPU.ARM9.Functions.RegisterLabelTargets(table);
    public static void AddLabelTarget(uint owner, uint label) => CPU.ARM9.Functions.AddLabelTarget(owner, label);
    public static void PushActiveCall(uint ret) => CPU.ARM9.Functions.PushActiveCall(ret);
    public static void PopActiveCall() => CPU.ARM9.Functions.PopActiveCall();

    /// <inheritdoc cref="IndirectJump"/>
    public static Exception SwitchError(string function, uint address, uint target) => Functions.SwitchError(function, address, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static Exception JumpError(string function, uint address, uint target) => Functions.JumpError(function, address, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void HandleEvents(RecompContext ctx, uint address)
    {
        if (ExecBridge.ContextSwitchActive)
        {
            return;
        }

        // Lab-only (MM3_IRQNOREENT=1): the guest interrupt body can Send() to the other CPU, which raises an IPC
        // interrupt; the next block boundary then delivers it while the previous body is still running, and
        // FUN_020098A4 recurses until the stack dies (A1.172/A1.173). Refuse a nested delivery here, which is the
        // level where every guest block actually reaches the controller. Default off.
        if (ExecBridge.BlockIrqGuardEnabled)
        {
            if (ExecBridge.IrqHandlerActive)
            {
                return;
            }
        }

        CPU.ARM9.HandleEvents(ctx, address);
    }

    /// <inheritdoc cref="IndirectJump"/>
    public static void ReturnFromException(RecompContext ctx, uint target) => CPU.ARM9.Threads.ReturnFromException(ctx, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void SWI(RecompContext ctx, int function) => BIOS.Call(CPU.ARM9, ctx, function);
}
