namespace LibRecomp;

/// <summary>
/// Result returned by a guest function generated in explicit-frame mode (stage-4 P1 experiment).
/// The driver engine interprets these to advance an explicit GuestExecutionStack instead of relying on
/// CLR method nesting / exception unwinding. Production (non-explicit) generated functions stay void.
/// </summary>
public enum ExecResultKind : byte
{
    /// <summary>Guest function ran to its normal end; pop the current frame.</summary>
    Return = 0,
    /// <summary>Guest BL: push a callee frame, engine resumes at Target.</summary>
    Call = 1,
    /// <summary>Guest sleep/yield: pause task, no exception, no CLR unwind. ResumePC is where to continue.</summary>
    Yield = 2,
    /// <summary>Guest halt / wait-for-interrupt: task blocked until an IRQ wakes it.</summary>
    Halt = 3,
    /// <summary>Guest tail call: replace the current frame with the callee (no new frame pushed).</summary>
    TailCall = 4,
    /// <summary>
    /// Guest context-save primitive (OS_SaveContext). The driver records a resume checkpoint at Target
    /// (the return address) and continues with r0=0; when the task is later restored the driver resumes at
    /// that checkpoint with r0=1, which is the guest's "second return".
    /// </summary>
    ContextSave = 5,
    /// <summary>
    /// Guest context-restore primitive (OS_RestoreContext). Target is the destination context block; the driver
    /// suspends the current task and continues on that block's driver instead of following the CLR stack.
    /// </summary>
    ContextRestore = 6,
}

/// <summary>
/// Execution result. Target = callee entry (Call) or resume PC (Yield/Halt).
/// CallerResume = the guest address where the caller continues after the callee returns (Call only).
/// Carrying CallerResume explicitly avoids relying on the ctx.R14 side effect and matches the frozen P0
/// semantics ("parent frame's post-call resume position is set by the call site").
/// </summary>
public readonly record struct ExecResult(ExecResultKind Kind, uint Target = 0, uint CallerResume = 0);
