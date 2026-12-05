namespace NTRModern;

/// <summary>
/// A host fiber: a stack of its own, switched to explicitly. Used by the MM3_FIBER experiment so a guest call chain
/// that is not an OS task keeps its C# frames across a CPU hand-off (PC_REPORT §939.13).
/// Windows-only (CreateFiber/SwitchToFiber); on other hosts the constructor throws and the caller falls back.
/// </summary>
public sealed class HostFiber
{
    private readonly Action _body;
    private nint _fiber;
    private nint _caller;
    private bool _finished;

    public HostFiber(Action body)
    {
        _body = body;
        if (OperatingSystem.IsWindows())
        {
            _fiber = CreateFiberEx(1024 * 1024, 64 * 1024 * 1024, 0, Trampoline, 0);
            if (_fiber == 0)
            {
                throw new InvalidOperationException("CreateFiber failed");
            }
        }
        else
        {
            throw new PlatformNotSupportedException("fibers are Windows-only");
        }
    }

    private void Trampoline()
    {
        t_current = this;
        try
        {
            _body();
        }
        finally
        {
            _finished = true;
        }

        // Returning is not allowed on a fiber: switch back to whoever resumed us and never come back.
        SwitchToFiber(_caller);
    }

    /// <summary>Runs the fiber until it next yields (or finishes). Returns whether it is still alive.</summary>
    public bool SwitchTo()
    {
        if (_finished)
        {
            return false;
        }

        _caller = ConvertThreadToFiber(0);
        SwitchToFiber(_fiber);
        ConvertFiberToThread();
        return !_finished;
    }

    /// <summary>The fiber currently executing on this host thread, so guest code can yield back to its caller.</summary>
    [ThreadStatic]
    private static HostFiber? t_current;

    /// <summary>Yields from inside the fiber back to whoever resumed it (PC_REPORT §940.4). No-op off a fiber.</summary>
    public static void YieldToCaller()
    {
        var self = t_current;
        if (self is not null && self._caller != 0)
        {
            SwitchToFiber(self._caller);
        }
    }

    private delegate void FiberStart();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateFiberEx(nuint commit, nuint reserve, uint flags, FiberStart start, nint parameter);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern void SwitchToFiber(nint fiber);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint ConvertThreadToFiber(nint parameter);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ConvertFiberToThread();
}
