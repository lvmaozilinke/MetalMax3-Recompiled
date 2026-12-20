using System.Runtime.CompilerServices;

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

    /// <summary>This is called by recompiled code, so you won't need it yourself.</summary>
    public static void IndirectJump(RecompContext ctx, uint target) => CPU.ARM7.Functions.IndirectJump(ctx, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void TailJump(RecompContext ctx, uint link, uint returnAddress) => CPU.ARM7.Functions.TailJump(ctx, link, returnAddress);

    /// <inheritdoc cref="IndirectJump"/>
    public static bool TryResumeAt(uint address) => CPU.ARM7.Functions.TryResumeAt(address);

    /// <inheritdoc cref="IndirectJump"/>
    public static Exception SwitchError(string function, uint address, uint target) => Functions.SwitchError(function, address, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static Exception JumpError(string function, uint address, uint target) => Functions.JumpError(function, address, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void HandleEvents(RecompContext ctx, uint address) => CPU.ARM7.HandleEvents(ctx, address);

    /// <inheritdoc cref="IndirectJump"/>
    public static void ReturnFromException(RecompContext ctx, uint target) => CPU.ARM7.Threads.ReturnFromException(ctx, target);

    /// <inheritdoc cref="IndirectJump"/>
    public static void SWI(RecompContext ctx, int function) => BIOS.Call(CPU.ARM7, ctx, function);

    /// <summary>Last guest block address observed (for lightweight hang diagnostics).</summary>
    // 只用于卡死诊断；不能是 volatile —— 那是每个基本块一次 store-release 屏障，实测是热路径成本。
        public static uint LastPC;

    private static int s_spWarnings;

    public static void NoteEntry(uint address) { }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void NoteBlock(RecompContext ctx, uint address)
    {
        LastPC = address;
        if (Savestate.FreezePending)
        {
            Savestate.OnBlock(NTRModern.Processor.ARM7, ctx, address);
        }

        if (DriverMode && ctx.R13 is >= 0x03000000 and < 0x03800000 && s_spWarnings < 40)
        {
            s_spWarnings++;
            Console.Error.WriteLine(
                $"[SPWARN] block pc=0x{address:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} mode=0x{ctx.CPSR & 0x1F:X2}");
        }

        if (PcTrace.Enabled)
        {
            PcTrace.Note(NTRModern.Processor.ARM7, ctx, address);
        }
    }

    /// <summary>登记 <c>Funcs.ResumeTargets</c>;即时存档恢复线程时靠它把保存的 PC 映射回续点。</summary>
    public static void RegisterResumeTargets((uint Address, uint[] Targets)[] targets) => CPU.ARM7.Functions.RegisterResumeTargets(targets);

    /// <summary>是否有等待消费的中间续点(生成函数入口的分发代码读它)。</summary>
    public static bool HasPendingResume
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => CPU.ARM7.Functions.HasPendingResume;
    }

    /// <summary>驱动模式(见 ARM9.Recomp.DriverMode)。</summary>
    public static bool DriverMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => CPU.ARM7.Functions.DriverMode;
    }

    /// <summary>驱动模式的下一段 PC(生成代码写,RunDriver 读)。</summary>
    public static uint DriverNextPc
    {
        get => CPU.ARM7.Functions.DriverNextPc;
        set => CPU.ARM7.Functions.DriverNextPc = value;
    }

    /// <summary>生成函数入口的分发代码调用;地址匹配则消费并返回 true。</summary>
    public static bool TakePendingResume(uint address) => CPU.ARM7.Functions.TakePendingResume(address);

    /// <summary>驱动模式下的 guest 调用深度;只有 0(最外层激活)才由驱动接管返回。</summary>
    public static int DriverDepth => CPU.ARM7.Functions.DriverDepth;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PushActiveCall(uint address) => CPU.ARM7.Functions.PushActiveCall(address);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PopActiveCall() => CPU.ARM7.Functions.PopActiveCall();
}
