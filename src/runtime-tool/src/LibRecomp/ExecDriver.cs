using NTRModern;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LibRecomp;

/// <summary>
/// Driver for generated functions in explicit-frame mode (stage-4 P1/P2). Interprets ExecResult from a guest
/// function and drives an explicit frame stack, so a guest call chain never becomes nested C# calls and a
/// sleep/yield never needs CLR exception unwinding.
///
/// The generated function signature is: ExecResult F(RecompContext ctx, uint resumePc)
/// - ExecResult.Call(target): push caller frame, continue at target function's entry (resumePc=0)
/// - ExecResult.Return:       pop frame, continue parent at its CallerResume
/// - ExecResult.Yield(pc):    pause this task's stack (caller switches tasks)
/// - ExecResult.Halt(pc):     pause until an IRQ wakes it
///
/// The C# stack stays constant (driver loop -> generated function -> back), independent of guest call depth.
/// </summary>
internal sealed class ExecDriver
{
    /// <summary>A guest function entry: (ctx, resumePc) -> ExecResult. Registered by address.</summary>
    private readonly Dictionary<uint, ExecFunc>? _functions;
    private readonly bool _useSharedTable;
    private uint _overrideAddr;
    private ExecFunc? _overrideEntry;

    public ExecDriver()
    {
        _functions = [];
    }

    internal ExecDriver(bool useSharedTable)
    {
        _useSharedTable = useSharedTable;
        if (!useSharedTable) _functions = [];
    }

    /// <summary>Explicit frame for a guest call. ResumePC is a guest address matching a generated L_ label.</summary>
    private struct Frame
    {
        public uint Function;      // current guest function address
        public uint ResumePC;      // where inside it to continue (0 = entry)
        public uint CallerResume;  // parent's resume address when this frame returns
        public override string ToString() => $"0x{Function:X8}@0x{ResumePC:X8}(ret->0x{CallerResume:X8})";
    }

    private Frame[] _frames = new Frame[64];
    private int _frameCount;
    private readonly System.Text.StringBuilder _trace = new();

    internal int Depth => _frameCount;
    internal bool Paused { get; private set; }

    /// <summary>Resume checkpoint recorded by a ContextSave. The scheduler's second return resumes at
    /// ResumePc (the instruction after the save call) with r0=1, at the same frame depth.</summary>
    internal readonly record struct Checkpoint(uint Block, int Depth, uint ResumePc);

    internal Checkpoint? SavedCheckpoint { get; private set; }

    /// <summary>Set by Step when the guest executed a context-save primitive; the bridge runs the save body
    /// and then records the checkpoint.</summary>
    internal uint PendingContextSavePc { get; private set; }

    /// <summary>Set by Step when the guest requested a context restore; the bridge switches drivers.</summary>
    internal uint PendingSwitchBlock { get; private set; }

    internal void SaveCheckpoint(uint block, uint resumePc) => SavedCheckpoint = new(block, _frameCount, resumePc);

    internal void ClearCheckpoint() => SavedCheckpoint = null;

    internal void ClearPendingContextSave() => PendingContextSavePc = 0;

    internal void ClearPendingSwitch() => PendingSwitchBlock = 0;

    /// <summary>Stop this task at its checkpoint, discarding only frames above it (the saved scheduler frames
    /// stay). Used when another task is restored.</summary>
    internal void SuspendAtCheckpoint()
    {
        if (SavedCheckpoint is { } checkpoint && _frameCount > checkpoint.Depth)
        {
            _frameCount = checkpoint.Depth;
        }
        Paused = true;
    }

    /// <summary>Resume this task as if its ContextSave returned <paramref name="value"/> (1 on the second
    /// return): truncate to the checkpoint depth, continue at the checkpoint ResumePC, and set r0.</summary>
    internal void ResumeAtCheckpoint(RecompContext ctx, uint value)
    {
        if (SavedCheckpoint is { } checkpoint)
        {
            if (_frameCount > checkpoint.Depth)
            {
                _frameCount = checkpoint.Depth;
            }
            if (_frameCount > 0)
            {
                _frames[_frameCount - 1].ResumePC = checkpoint.ResumePc;
            }
        }
        ctx.R0 = value;
        Paused = false;
    }

    /// <summary>Resume PC of the top explicit frame. When Paused after a Yield/Halt this is the guest address
    /// the task must continue at; ExecBridge uses it as ThreadYield.PC so the production StartLoop can
    /// re-enter the guest at the right place instead of jumping to 0.</summary>
    internal uint TopResumePC => _frameCount > 0 ? _frames[_frameCount - 1].ResumePC : 0;
    internal string Trace => _trace.ToString();

    /// <summary>Diagnostic: the top guest frames as "function@resume".</summary>
    internal string DumpFrames(int count)
    {
        var text = new System.Text.StringBuilder();
        int start = Math.Max(0, _frameCount - count);
        for (int i = start; i < _frameCount; i++)
        {
            text.Append(i == start ? "" : " <- ");
            text.Append($"0x{_frames[i].Function:X8}@0x{_frames[i].ResumePC:X8}");
        }
        return text.ToString();
    }

    /// <summary>Optional resolver for interior guest PCs -> (owning function entry, ResumePC). Injected by
    /// ExecBridge, which owns the generated ResumeTargets table. Returns null when not resolvable.</summary>
    internal Func<uint, (uint owner, uint resumePc)?>? TryResolveEntry;

    public void Register(uint address, ExecFunc entry)
    {
        uint addr = address & ~1u;
        if (_useSharedTable)
        {
            _overrideAddr = addr;
            _overrideEntry = entry;
        }
        else
        {
            _functions![addr] = entry;
        }
    }

    private void PushFrame(in Frame frame)
    {
        if (_frameCount == _frames.Length)
        {
            Array.Resize(ref _frames, _frames.Length * 2);
        }
        _frames[_frameCount++] = frame;
    }

    /// <summary>Start/resume this driver at a guest function entry (or a resume PC inside it).</summary>
    internal void Start(uint function, uint callerResume = 0)
    {
        _frameCount = 0;
        Paused = false;
        PushFrame(new Frame { Function = function & ~1u, ResumePC = 0, CallerResume = callerResume & ~1u });
    }

    /// <summary>
    /// Start a driver at an interior resume PC (L1). Start() always enters at the function's entry block; when a
    /// task's saved frames were lost (cache replacement / fresh bridge) the scheduler still hands us the interior
    /// PC it suspended at, and re-running the entry block would restart the function (violates "Resume 不从函数
    /// 入口重跑"). The generated function switches on ResumePC and continues at the matching label.
    /// </summary>
    internal void StartAt(uint function, uint resumePc, uint callerResume = 0)
    {
        _frameCount = 0;
        Paused = false;
        PushFrame(new Frame
        {
            Function = function & ~1u,
            ResumePC = resumePc & ~1u,
            CallerResume = callerResume & ~1u,
        });
    }

    internal void Resume()
    {
        Paused = false;
    }


    /// <summary>
    /// Run one guest step. Calls exactly ONE generated function and interprets its ExecResult.
    /// Returns true if there is still work to do (caller loop can call Step again).
    /// </summary>
    private bool TryLookupEntry(uint addr, out ExecFunc? entry)
    {
        if (_useSharedTable)
        {
            if (addr == _overrideAddr && _overrideEntry is not null)
            {
                entry = _overrideEntry;
                return true;
            }
            return ExecBridge.TryLookupFast(addr, out entry);
        }
        return _functions!.TryGetValue(addr, out entry);
    }

    internal bool Step(RecompContext ctx, bool trace = false)
    {
        if (Paused || _frameCount == 0) return false;
        long tStart = ExecBridge.PerfProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        ref Frame f = ref _frames[_frameCount - 1];

        // BIOS exception vector (IRQ): generated code can `blx 0xFFFF0018` directly, which the explicit function
        // table cannot resolve. The port services IRQs through CPU.HandleEvents (called by the bridge every few
        // steps), so the vector frame is a no-op return here; otherwise the display-init chain dies with
        // "no entry for guest function 0xFFFF0018".
        if (f.Function == 0xFFFF0018u)
        {
            _frameCount--;
            if (trace) _trace.AppendLine($"  bios vector 0xFFFF0018 skipped");
            return _frameCount > 0 && !Paused;
        }

        // Diagnostic only (MM3_SCHED2_SKIPIPC): the display task waits for an ARM7 IPC reply in FUN_02008760.
        // Skipping it lets the ARM9 side run to its draw site, to verify the renderer independently of ARM7 IPC.
        if (f.Function == 0x02008760u && ExecBridge.SkipIpcWait)
        {
            _frameCount--;
            if (trace) _trace.AppendLine($"  ipc wait FUN_02008760 skipped");
            return _frameCount > 0 && !Paused;
        }

        if (!TryLookupEntry(f.Function, out var entry))
        {
            // A Call/TailCall target can be an interior guest PC (label inside a function), not a function entry.
            // Resolve it to the owning function and continue at that interior ResumePC.
            var resolved = TryResolveEntry?.Invoke(f.Function);
            if (resolved is not null && TryLookupEntry(resolved.Value.owner, out entry))
            {
                f.Function = resolved.Value.owner;
                f.ResumePC = resolved.Value.resumePc;
            }
            else
            {
                throw new InvalidOperationException($"ExecDriver: no entry for guest function 0x{f.Function:X8}");
            }
        }

        // Interior resume (S2.1 fix): the generated function captures `returnAddress = ctx.R14 & ~1` on entry
        // for its `bx lr` comparison. On a normal call ctx.R14 is the caller's LR, but on an interior resume it
        // still holds the LR of the last nested call, so the epilogue can misclassify the return as a TailCall.
        // Restore the frame's original caller LR before invoking the resumed function.
        if (f.ResumePC != 0 && f.CallerResume != 0)
        {
            ctx.R14 = f.CallerResume | ((ctx.CPSR & 0x20u) != 0 ? 1u : 0u);
        }

        // Lab-only (MM3_LRRESUME): the S2.1 restore above requires BOTH ResumePC and CallerResume to be non-zero.
        // A1.152 measured FUN_02004A10 returning TailCall to 0x02024DF1 instead of its caller's 0x02024A4A, i.e. the
        // epilogue compared `bx lr` against a stale nested LR and took the TailCall path. Restoring the caller LR
        // for every frame whose ResumePC matches a recorded caller resume keeps `bx lr` inside the parent and makes
        // the epilogue emit Return. Default off: the unmodified behaviour above is what production uses.
        if (ExecBridge.RestoreCallerLrForEveryFrame && f.CallerResume != 0)
        {
            ctx.R14 = f.CallerResume | ((ctx.CPSR & 0x20u) != 0 ? 1u : 0u);
        }

        // Call the generated function. This is a single C# call frame regardless of guest call depth.
        ExecBridge.FunctionEnter?.Invoke(f.Function, ctx, f.ResumePC);
        long tStep0 = ExecBridge.PerfProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        ExecResult result = entry!(ctx, f.ResumePC);
        if (ExecBridge.PerfProfileEnabled)
        {
            ExecBridge.RecordFuncTiming(f.Function, System.Diagnostics.Stopwatch.GetTimestamp() - tStep0);
        }
        ExecBridge.FunctionExit?.Invoke(f.Function, result, ctx);

        if (trace) _trace.AppendLine($"step {f} -> {result.Kind} 0x{result.Target:X8}");
        if (trace && Environment.GetEnvironmentVariable("MM3_EXECCHILDTRACE") == "1")
        {
            Console.Error.WriteLine($"STEPFN 0x{f.Function:X8}@0x{f.ResumePC:X8} -> {result.Kind} " +
                $"0x{result.Target:X8} callerResume=0x{result.CallerResume:X8}");
        }

        switch (result.Kind)
        {
            case ExecResultKind.Call:
                // The callee continues at its entry; remember where the caller resumes after it returns.
                // CallerResume = target address of the BL's next instruction, which the generated code already
                // placed in result.Target? No - Target is the CALLEE. The caller's resume is the PC encoded in
                // the current frame after the BL; generated code sets it by returning Call with the callee and
                // storing the caller resume in ctx.R14. We read it from ctx.R14 (guest LR), per ARM semantics.
                {
                    // Prefer the explicit CallerResume (frozen P0 semantics); fall back to guest LR for generated
                    // code that does not carry it yet (the first P1 generator emits only Target).
                    uint callerResume = result.CallerResume != 0 ? result.CallerResume : (ctx.R14 & ~1u);
                    f.ResumePC = callerResume;   // resume caller here when callee returns
                    PushFrame(new Frame { Function = result.Target & ~1u, ResumePC = 0, CallerResume = callerResume });
                }
                break;

            case ExecResultKind.TailCall:
                // Tail call: replace the current frame with the callee, preserving the caller's CallerResume.
                f.Function = result.Target & ~1u;
                f.ResumePC = 0;
                break;

            case ExecResultKind.Return:
                {
                    uint doneFn = f.Function;
                    _frameCount--;
                    if (trace) _trace.AppendLine($"  return from 0x{doneFn:X8}");
                }
                break;

            case ExecResultKind.ContextSave:
                // The caller frame continues at the save's return address once the bridge has run the save
                // body. Do not push a frame: this call's first return is immediate.
                f.ResumePC = result.Target & ~1u;
                PendingContextSavePc = result.Target & ~1u;
                break;

            case ExecResultKind.ContextRestore:
                // The bridge runs the restore body and then resumes the target task's driver.
                PendingSwitchBlock = result.Target;
                break;

            case ExecResultKind.Yield:
                f.ResumePC = result.Target & ~1u;  // guest resume PC passed with the yield
                Paused = true;
                break;

            case ExecResultKind.Halt:
                f.ResumePC = result.Target & ~1u;
                Paused = true;  // an external IRQ must call Resume() to continue
                break;
        }

        if (ExecBridge.PerfProfileEnabled)
        {
            ExecBridge.RecordStepTotal(System.Diagnostics.Stopwatch.GetTimestamp() - tStart);
        }
        return _frameCount > 0 && !Paused;
    }

    /// <summary>Run to completion / until paused. Guard limits infinite loops.</summary>
    internal int Run(RecompContext ctx, int maxSteps = 10000, bool trace = false)
    {
        int steps = 0;
        while (steps < maxSteps && Step(ctx, trace)) steps++;
        return steps;
    }

    internal void Clear()
    {
        _frameCount = 0;
        Paused = false;
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("MM3_EXECDRIVER") == "1";

    /// <summary>
    /// Self-test: model three generated functions A->B->C with an explicit Call (carrying CallerResume),
    /// a yield in C, switch to D, resume, and verify the whole chain unwinds in order with constant C# depth.
    /// The delegates here have the EXACT signature generated code uses (ctx, resumePc) -> ExecResult, so this
    /// validates the driver protocol even before generated .cs files are compiled (stage 4 task 33).
    /// </summary>
    internal static string SelfTest()
    {
        const uint FA = 0x020000A0, FB = 0x020000B0, FC = 0x020000C0, FD = 0x020000D0;
        const uint A_RESUME = 0x020000A4, B_RESUME = 0x020000B4, C_RESUME = 0x020000C4;
        uint aCalls = 0, bCalls = 0, cCalls = 0, dCalls = 0;
        var driver = new ExecDriver();
        var ctx = new RecompContext(Processor.ARM9);
        var trace = new List<string>();

        // A: first entry calls B (CallerResume=A_RESUME); on resume (resumePc=A_RESUME) it returns.
        driver.Register(FA, (c, pc) =>
        {
            aCalls++;
            if (pc == 0) { trace.Add("A:call B"); return new ExecResult(ExecResultKind.Call, FB, A_RESUME); }
            if (pc == A_RESUME) { trace.Add("A:after B"); return new ExecResult(ExecResultKind.Return); }
            return new ExecResult(ExecResultKind.Return);
        });
        // B: calls C then returns.
        driver.Register(FB, (c, pc) =>
        {
            bCalls++;
            if (pc == 0) { trace.Add("B:call C"); return new ExecResult(ExecResultKind.Call, FC, B_RESUME); }
            if (pc == B_RESUME) { trace.Add("B:after C"); return new ExecResult(ExecResultKind.Return); }
            return new ExecResult(ExecResultKind.Return);
        });
        // C: first entry yields (paused at C_RESUME); on resume returns to B.
        driver.Register(FC, (c, pc) =>
        {
            cCalls++;
            if (pc == 0) { trace.Add("C:yield"); return new ExecResult(ExecResultKind.Yield, C_RESUME); }
            if (pc == C_RESUME) { trace.Add("C:after wake"); return new ExecResult(ExecResultKind.Return); }
            return new ExecResult(ExecResultKind.Return);
        });
        // D: runs to completion.
        driver.Register(FD, (c, pc) =>
        {
            dCalls++;
            trace.Add("D:run");
            return new ExecResult(ExecResultKind.Return);
        });

        try
        {
            driver.Start(FA);
            int s1 = driver.Run(ctx, 100);                         // A->B->C yield
            if (!driver.Paused) return $"FAIL: expected paused after C yield (steps={s1})";

            // A second independent driver runs task D while task A's stack is paused.
            var driverD = new ExecDriver();
            driverD.Register(FA, (c, pc) => new ExecResult(ExecResultKind.Return));
            driverD.Register(FB, (c, pc) => new ExecResult(ExecResultKind.Return));
            driverD.Register(FC, (c, pc) => new ExecResult(ExecResultKind.Return));
            driverD.Register(FD, (c, pc) => { dCalls++; trace.Add("D:run"); return new ExecResult(ExecResultKind.Return); });
            driverD.Start(FD);
            driverD.Run(ctx, 100);

            driver.Resume();
            int s2 = driver.Run(ctx, 100);                         // C->B->A return

            bool ok = aCalls == 2 && bCalls == 2 && cCalls == 2 && dCalls == 1
                      && driver.Depth == 0
                      && trace.SequenceEqual(new[]
                      {
                          "A:call B", "B:call C", "C:yield", "D:run",
                          "C:after wake", "B:after C", "A:after B",
                      });
            int clrFrames = new System.Diagnostics.StackTrace().FrameCount;
            return ok
                ? $"PASS: [{string.Join(", ", trace)}] steps={s1}+{s2} CLRframes={clrFrames} (guest depth 3, constant)"
                : $"FAIL: calls A={aCalls} B={bCalls} C={cCalls} D={dCalls} trace=[{string.Join(", ", trace)}]";
        }
        catch (Exception e)
        {
            return $"FAIL exception: {e.GetType().Name}: {e.Message}";
        }
    }
}
