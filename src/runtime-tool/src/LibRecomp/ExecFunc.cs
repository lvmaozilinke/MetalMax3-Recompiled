namespace LibRecomp;

/// <summary>
/// Delegate for a generated function in explicit-frame mode (stage-4 P2). Returns an ExecResult that the
/// ExecDriver interprets to advance the guest call chain without CLR recursion. The production delegate
/// is RecompFunc (void); this one is used only when generation runs with explicit_frames=true.
/// </summary>
public delegate ExecResult ExecFunc(RecompContext ctx, uint resumePc);

/// <summary>Null-object ExecFunc used in the generated patch table for ignored/stub functions that have no
/// explicit implementation. Calling it throws, which is correct: those functions must not be reached in the
/// explicit execution model.</summary>
public static class ExecFuncs
{
    public static ExecResult Unavailable(RecompContext ctx, uint resumePc)
        => throw new System.NotImplementedException("An ignored/stub function was reached in explicit-frame mode.");
}
