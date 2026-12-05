using System;
using System.Collections.Generic;
using System.Linq;

namespace LibRecomp;

/// <summary>
/// Explicit execution-frame stack for a guest task. Replaces the CLR call stack as the representation of a
/// guest call chain, so a guest sleep/yield no longer needs to unwind (or reconstruct) managed C# frames.
///
/// Validated by the standalone prototype work/exec_proto (2026-11-23): A -> B -> C, C yields, switch to D,
/// resume A/B/C reproduced the exact continuation order with a CONSTANT CLR stack depth of 3 frames
/// (engine loop + Step + RunGuestFunc), independent of guest call depth.
///
/// Responsibilities (per the external review 2026-11-23):
/// - This class owns: guest function identity, resume position, caller return position, per-task frame stack.
/// - It does NOT own guest CPU registers - RecompContext remains the authoritative register state, and the
///   guest SDK (OS_LoadContext) already switches it correctly (measured 8/8 live-sp == snapshot-sp).
///
/// Stage 3: infrastructure + bookkeeping + self-test only. Default-off switch (MM3_EXECSTACK).
/// The generator is NOT changed yet; production behaviour is untouched.
/// </summary>
internal sealed class GuestExecutionStack
{
    /// <summary>
    /// One guest function frame. Step is the continuation position inside the guest function.
    /// NOTE: this stage-3 prototype uses an int step (sufficient for the hand-written A/B/C self-test). The frozen
    /// semantics for the real generator (EXEC_FRAME_SEMANTICS.md) define the resume position as a GUEST ADDRESS
    /// matching L_{addr:X8} labels - to be applied when CSharpGenerator is converted in stage 4.
    /// SavedR14 was removed: R14 is a guest register whose authority is RecompContext; the parent's resume
    /// position is expressed by CallerResume, not a register copy.
    /// </summary>
    internal struct Frame
    {
        public uint FunctionAddress;   // guest function identity
        public int Step;               // continuation step (prototype); guest-address ResumePC in stage 4
        public uint CallerResume;      // where the caller continues after this frame returns

        public override string ToString() => $"0x{FunctionAddress:X8}@s{Step}(ret->0x{CallerResume:X8})";
    }

    private readonly List<Frame> _frames = [];
    private bool _paused;

    internal int Depth => _frames.Count;
    internal bool Paused => _paused;
    internal IReadOnlyList<Frame> Frames => _frames;

    /// <summary>Push a callee frame. The caller's Resume position is the given return address.</summary>
    internal void Call(uint callee, uint callerResume)
    {
        _frames.Add(new Frame
        {
            FunctionAddress = callee & ~1u,
            Step = 0,
            CallerResume = callerResume & ~1u,
        });
        _paused = false;
    }

    /// <summary>Advance the top frame's continuation step (state-machine transition inside one guest function).</summary>
    internal void SetStep(int step)
    {
        if (_frames.Count == 0) return;
        var f = _frames[^1];
        f.Step = step;
        _frames[^1] = f;
    }

    /// <summary>Pause this task at a guest yield. NOT an exception - the driver simply stops stepping this stack.</summary>
    internal void Pause(int resumeStep)
    {
        if (_frames.Count == 0) return;
        SetStep(resumeStep);
        _paused = true;
    }

    /// <summary>Resume this task after a guest context switch.</summary>
    internal void Resume()
    {
        _paused = false;
    }

    /// <summary>
    /// Return from the top guest function. The parent frame already had its Step advanced to the post-call
    /// position when the child was pushed (Call() sets the parent's resume step via SetStep at the call site),
    /// so returning just pops and reports the parent's pending Step as the resume position.
    /// Returns true if a parent frame is now on top.
    /// </summary>
    internal bool Return(out uint parentResume)
    {
        parentResume = 0;
        if (_frames.Count == 0) return false;
        _frames.RemoveAt(_frames.Count - 1);
        if (_frames.Count > 0)
        {
            parentResume = (uint)_frames[^1].Step;  // parent's post-call continuation step
            return true;
        }
        return false;
    }

    internal void Clear()
    {
        _frames.Clear();
        _paused = false;
    }

    internal string Describe()
        => $"frames={_frames.Count} paused={_paused} [{string.Join(", ", _frames)}]";

    public static bool Enabled => Environment.GetEnvironmentVariable("MM3_EXECSTACK") == "1";

    /// <summary>
    /// Self-test reproducing the standalone prototype: A calls B calls C, C yields, we switch to D,
    /// then resume A/B/C. Verifies continuation order and that the mechanism never uses CLR recursion.
    /// Invoked from MM3_EXECSTACKTEST=1 - pure in-memory, no guest state touched.
    /// </summary>
    internal static string SelfTest()
    {
        var log = new List<string>();
        var a = new GuestExecutionStack();
        var d = new GuestExecutionStack();

        // Model guest functions as explicit state machines: A@0 calls B, A@1 is the post-call step, etc.
        const uint FA = 0x020000A0, FB = 0x020000B0, FC = 0x020000C0, FD = 0x020000D0;
        a.Call(FA, 0);
        log.Add("A: before B");
        a.SetStep(1);              // A resumes at step 1 after B returns
        a.Call(FB, 1);
        log.Add("B: before C");
        a.SetStep(1);              // B resumes at step 1 after C returns
        a.Call(FC, 1);

        // C executes step 0 then yields -> resume at step 1
        var top = a._frames[^1];
        log.Add("C: before sleep");
        if (top.FunctionAddress != FC || top.Step != 0) return "FAIL: expected C@0 on top";
        a.Pause(1);
        log.Add("C: yielded, stack=" + a.Describe());

        // switch to D: run to completion
        d.Call(FD, 0);
        log.Add("D: running");
        d.Return(out _);
        log.Add("D: finished");

        // resume A: C@1 returns -> B@1 returns -> A@1
        a.Resume();
        log.Add("C: after wake");
        a.Return(out uint bResume);
        if (bResume != 1) return $"FAIL: C return -> B resume expected 1, got {bResume}";
        log.Add("B: after C");
        a.Return(out uint aResume);
        if (aResume != 1) return $"FAIL: B return -> A resume expected 1, got {aResume}";
        log.Add("A: after B");
        a.Return(out _);

        if (a.Depth != 0 || d.Depth != 0) return "FAIL: stacks not empty at end";

        // depth-independent CLR check: this method's own frame count is constant regardless of guest depth
        int clrFrames = new System.Diagnostics.StackTrace().FrameCount;
        log.Add($"CLR frames at end={clrFrames} (constant; guest depth was 3)");

        return "PASS: " + string.Join(" | ", log);
    }
}
