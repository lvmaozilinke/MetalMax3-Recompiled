namespace LibRecomp.ARM7;

/// <summary>
/// <c>Recomp</c> is where the ARM7's recompiled code gets registered and looked up. Don't forget to pass
/// <c>Funcs.Sections</c> and <c>Funcs.OverlaySections</c> from the generated ARM7 code to
/// <see cref="RegisterSections"/> before the game starts.
/// </summary>
public static class Recomp
{
    /// <summary>This is read by recompiled code, so you won't need it yourself.</summary>
    public static bool IsUnwinding => CPU.ARM7.Functions.IsUnwinding;

    /// <summary>Diagnostics: ARM7 timer counters/control/reload (the SDK tick is derived from these).</summary>
    public static string TimerState()
    {
        var t = NTRModern.Hardware.TimersOf(NTRModern.Processor.ARM7);
        return $"c0={t.ReadCounter(0)} ctl0=0x{t.ReadControl(0):X4} rl0=0x{t.ReadReload(0):X4} "
            + $"c1={t.ReadCounter(1)} ctl1=0x{t.ReadControl(1):X4} rl1=0x{t.ReadReload(1):X4}";
    }

    /// <summary>Diagnostics: the pending unwind targets, innermost last.</summary>
    public static uint[] UnwindTargets => CPU.ARM7.Functions.UnwindTargets;

    /// <summary>Registers the ARM7's generated function tables.</summary>
    public static void RegisterSections(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections, int[] overlaySections)
    {
        CPU.ARM7.Functions.Register(sections, overlaySections);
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
    public static void SaveContext(RecompContext ctx, RecompFunc saveContext) => CPU.ARM7.Threads.SaveContext(ctx, saveContext);

    /// <summary>Returns the ARM7 function at an address. Please note that it throws if there isn't one there.</summary>
    public static RecompFunc LookupFunc(uint address) => CPU.ARM7.Functions.Lookup(address);

    /// <summary>Reads guest memory without side effects (debug probes).</summary>
    public static uint Peek32(uint address) => CPU.ARM7.Peek32(address);

    /// <summary>Diagnostics only: writes one word through the ARM7's memory map (experiments such as
    /// <c>MM3_LOOPCUR</c> keep the guest's "current task" slot in sync with the single execution loop).</summary>
    public static void Poke32(uint address, uint value) => CPU.ARM7.Write32(address, value);

    /// <summary>Diagnostics (MM3_WAKEKEY): releases parked activations registered under one key.</summary>
    public static int WakeByKey(uint key) => CPU.ARM7.Threads.WakeByKey(key);

    /// <summary>Exact per-block hook emitted by the generator (diagnostics only).</summary>
    public static void NoteBlock(RecompContext ctx, uint address) => Functions.NoteBlock(ctx, address, 1);

    /// <summary>Unconditional per-function entry counter (cheap; only records when MM3_BLOCKCOUNT is set).</summary>
    /// <summary>Lab-only (A1.238): optional observer for ARM7 function entries. Set by a probe; null by default.</summary>
    public static Action<uint>? Arm7EntryHook;

    public static void NoteEntry(uint address)
    {
        Arm7EntryHook?.Invoke(address);
        CPU.NoteEntry(address);
    }

    /// <summary>Dumps the block-entry histogram collected with MM3_BLOCKCOUNT=1.</summary>
    public static void DumpBlocks(int top) => CPU.DumpBlocks(top);

    /// <summary>Host threads parked (blocked in the guest), for diagnostics.</summary>
    public static int ParkedThreads => CPU.ARM7.Threads.ParkedCount;

    /// <summary>Diagnostics: ARM7 interrupt controller state for the periodic probe (PC_REPORT §736).</summary>
    public static string IrqState()
    {
        var irq = NTRModern.Hardware.InterruptsOf(NTRModern.Processor.ARM7);
        return $"ime={irq.IME} ie=0x{irq.IE:X8} if=0x{irq.IF:X8}";
    }

    /// <summary>Diagnostics: instruction-level probe injected by the generator (MM3_PROBE).</summary>
    public static void Probe(RecompContext ctx, uint address) => Functions.Probe(ctx, address);

    /// <summary>Diagnostics: where each parked activation stopped.</summary>
    public static void DumpParked(string when) => CPU.ARM7.Threads.DumpParked(when);

    /// <summary>This is called by recompiled code, so you won't need it yourself.</summary>
    public static void IndirectJump(RecompContext ctx, uint target) => CPU.ARM7.Functions.IndirectJump(ctx, target);

    /// <summary>Is a mid-function entry waiting to be claimed by the function that owns it?</summary>
    public static bool HasPendingResume => CPU.ARM7.Functions.HasPendingResume;

    /// <summary>Registers the mid-function entry points generated for every function.</summary>
    public static void RegisterResumeTargets((uint Address, uint[] Targets)[] table) => CPU.ARM7.Functions.RegisterResumeTargets(table);
    public static void RegisterLabelTargets((uint Address, uint[] Targets)[] table) => CPU.ARM7.Functions.RegisterLabelTargets(table);
    public static void AddLabelTarget(uint owner, uint label) => CPU.ARM7.Functions.AddLabelTarget(owner, label);
    public static void PushActiveCall(uint ret) => CPU.ARM7.Functions.PushActiveCall(ret);
    public static void PopActiveCall() => CPU.ARM7.Functions.PopActiveCall();

    /// <summary>Patched around the OS context restore so the thread bookkeeping knows whose context is loaded.</summary>
    public static void RestoreContext(RecompContext ctx, RecompFunc restoreContext) => CPU.ARM7.Threads.RestoreContext(ctx, restoreContext);

    /// <summary>Claims a pending mid-function resume (label) for the calling function.</summary>
    public static bool TakePendingResume(uint label) => CPU.ARM7.Functions.TakePendingResume(label);

    /// <inheritdoc cref="IndirectJump"/>
    public static void TailJump(RecompContext ctx, uint link, uint returnAddress) => CPU.ARM7.Functions.TailJump(ctx, link, returnAddress);

    /// <inheritdoc cref="IndirectJump"/>
    public static bool TryResumeAt(uint address) => CPU.ARM7.Functions.TryResumeAt(address);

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
        CPU.ARM7.HandleEvents(ctx, address);
    }

    /// <inheritdoc cref="IndirectJump"/>
    public static void ReturnFromException(RecompContext ctx, uint target) => CPU.ARM7.Threads.ReturnFromException(ctx, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void SWI(RecompContext ctx, int function) => BIOS.Call(CPU.ARM7, ctx, function);

    /// <summary>Experiments: the guard depth that keeps a C# initialisation chain from being switched away.</summary>
    public static int InitGuardDepth
    {
        get => Threads.InitGuardDepth;
        set => Threads.InitGuardDepth = value;
    }
}
