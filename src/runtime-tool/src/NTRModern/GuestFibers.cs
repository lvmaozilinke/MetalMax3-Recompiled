using System.Runtime.InteropServices;

namespace NTRModern;

/// <summary>
/// Host fibers that carry recompiled guest threads. The recompiler turns direct ARM `bl` into nested C# calls, so a
/// guest OS task switch that is implemented by unwinding those frames (a <see cref="ThreadYield"/> exception or a host
/// thread hand-off) loses the whole call chain. The reference ports avoid this by giving every guest thread its own
/// fiber: <c>OS_SaveContext</c> binds a token to the running fiber, and <c>OS_LoadContext</c> switches to the target
/// fiber with <c>SwitchToFiber</c>, which suspends the current C# stack in place
/// (FFCCEOT-Recomp runtime.cpp:815-844, DS-Kart-Recompiled hilos.c:98-150). When a fiber is switched back in it resumes
/// from its own previous switch point, with the shared <c>RecompContext</c> already holding that thread's registers.
///
/// This is opt-in via MM3_FIBERCTX=1. Windows-only; on other hosts every method is a no-op and <see cref="Has"/> is
/// false so callers fall back to the existing host-thread path.
/// </summary>
public static class GuestFibers
{
    private sealed class Entry
    {
        public required nint Handle;
        public required FiberProc KeepAlive;
        public bool Alive = true;
        /// <summary>Per-fiber control-flow snapshot (unwind stack, tail-call frames). Opaque to this layer.</summary>
        public object? Flow;
    }

    /// <summary>Registered by the recompiler layer to snapshot/restore per-guest-thread control flow across a switch.
    /// Kept as callbacks so NTRModern does not depend on LibRecomp. Null means no flow tracking (plain fibers).</summary>
    [ThreadStatic] private static Func<object?>? t_saveFlow;
    [ThreadStatic] private static Action<object?>? t_restoreFlow;

    public static void RegisterFlowTracking(Func<object?> save, Action<object?> restore)
    {
        t_saveFlow = save;
        t_restoreFlow = restore;
    }

    private delegate void FiberProc();

    private static readonly bool Enabled = OperatingSystem.IsWindows()
        && Environment.GetEnvironmentVariable("MM3_FIBERCTX") == "1";

    private static readonly bool Log = Environment.GetEnvironmentVariable("MM3_FIBERLOG") == "1";
    private static int s_log;

    // One root fiber per host thread: the ARM9 and ARM7 root activations each call ConvertThreadToFiber on their own
    // thread the first time they bind/switch. Switching back to root is how a guest fiber returns to the driver loop.
    [ThreadStatic] private static nint t_root;
    [ThreadStatic] private static uint t_currentKey;
    [ThreadStatic] private static bool t_rootCreated;

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, Entry> Fibers = [];

    public static bool Active => Enabled;

    public static int Count
    {
        get
        {
            lock (Gate)
            {
                return Fibers.Count;
            }
        }
    }

    private static void Note(string message)
    {
        if (Log && s_log++ < 200)
        {
            Console.Error.WriteLine($"FIBER {message} tid={Environment.CurrentManagedThreadId}");
        }
    }

    private static nint EnsureRoot()
    {
        if (!Enabled || t_rootCreated)
        {
            return t_root;
        }

        t_root = ConvertThreadToFiber(0);
        t_rootCreated = t_root != 0;
        Note($"root handle=0x{t_root:X} created={t_rootCreated}");
        return t_root;
    }

    /// <summary>Clears the table. Called from Threads.Reset so a restarted run cannot resume a stale fiber.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Fibers.Clear();
        }

        t_currentKey = 0;
        t_rootBound = false;
        Note("reset");
    }

    /// <summary>True when a fiber is registered for this token/block key.</summary>
    public static bool Has(uint key)
    {
        if (!Enabled)
        {
            return false;
        }

        lock (Gate)
        {
            return Fibers.ContainsKey(key);
        }
    }

    public static bool IsCurrent(uint key) => Enabled && key != 0 && key == t_currentKey;

    public static uint CurrentKey => t_currentKey;

    [ThreadStatic] private static bool t_rootBound;

    /// <summary>True if the root fiber has already been named after the initial guest thread on this host thread.
    /// Only the very first OS_SaveContext should bind root; later blocks need their own fibers.</summary>
    public static bool RootBound => t_rootBound;

    public static void MarkRootBound() => t_rootBound = true;

    /// <summary>
    /// Associates <paramref name="key"/> with the fiber that is currently executing, without creating a new fiber.
    /// Used by OS_SaveContext: the guest token now names the C# stack that owns that guest thread.
    /// </summary>
    public static void BindCurrent(uint key)
    {
        if (!Enabled || key == 0)
        {
            return;
        }

        nint root = EnsureRoot();
        nint handle = t_currentKey == 0 ? root : GetHandle(t_currentKey);
        if (handle == 0)
        {
            return;
        }

        lock (Gate)
        {
            if (!Fibers.TryGetValue(key, out var entry))
            {
                Fibers[key] = entry = new Entry { Handle = handle, KeepAlive = () => { } };
            }
            else
            {
                entry.Handle = handle;
            }
        }

        Note($"bind key=0x{key:X8} -> 0x{handle:X} current=0x{t_currentKey:X8}");
    }

    private static nint GetHandle(uint key)
    {
        lock (Gate)
        {
            return Fibers.TryGetValue(key, out var entry) ? entry.Handle : 0;
        }
    }

    /// <summary>Saves the outgoing fiber's control-flow state, restores the incoming one, performs the switch, then
    /// restores our own state again when another fiber switches us back in. This is what makes unwind stacks and
    /// tail-call frames belong to a guest thread rather than to the shared Functions instance.</summary>
    private static void SwitchCore(uint from, uint to, nint handle)
    {
        object? outgoingFlow = null;
        if (t_saveFlow is not null)
        {
            outgoingFlow = t_saveFlow();
            lock (Gate)
            {
                if (!Fibers.TryGetValue(from, out var fromEntry))
                {
                    Fibers[from] = fromEntry = new Entry { Handle = t_root, KeepAlive = () => { } };
                }

                fromEntry.Flow = outgoingFlow;
            }
        }

        object? incomingFlow = null;
        if (t_restoreFlow is not null)
        {
            lock (Gate)
            {
                incomingFlow = Fibers.TryGetValue(to, out var toEntry) ? toEntry.Flow : null;
            }
        }

        t_currentKey = to;
        if (t_restoreFlow is not null && incomingFlow is not null)
        {
            t_restoreFlow(incomingFlow);
        }

        Note($"switchcore {from:X8}->{to:X8} flowIn={(incomingFlow is null ? "none" : "yes")}");
        SwitchToFiber(handle);
        // Switched back in by another fiber. t_currentKey now names us again; restore the flow we saved on the way out.
        if (t_restoreFlow is not null && outgoingFlow is not null)
        {
            t_restoreFlow(outgoingFlow);
        }

        Note($"switchcore resume now={t_currentKey:X8}");
    }

    /// <summary>
    /// Suspends the current fiber and resumes the one registered for <paramref name="key"/>. If none exists, creates
    /// one that runs <paramref name="body"/> (a recompiled-thread driver); when that body returns the fiber switches
    /// back to root. Returns when another fiber switches this one back in.
    /// </summary>
    public static void SwitchTo(uint key, uint startPc, Action body)
    {
        if (!Enabled || key == 0)
        {
            body?.Invoke();
            return;
        }

        EnsureRoot();
        if (key == t_currentKey)
        {
            Note($"switch-self key=0x{key:X8}");
            return;
        }

        nint target;
        lock (Gate)
        {
            if (!Fibers.TryGetValue(key, out var entry))
            {
                FiberProc proc = () =>
                {
                    try
                    {
                        Note($"body-enter key=0x{key:X8} pc=0x{startPc:X8}");
                        body?.Invoke();
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"FIBER-BODY key=0x{key:X8} {error.GetType().Name}: {error.Message}");
                    }
                    finally
                    {
                        Note($"body-exit key=0x{key:X8}");
                        // The driver returned: this guest thread is done. Park this fiber on root so the next switch
                        // to it resumes here and immediately bounces back to the driver again.
                        t_currentKey = 0;
                        if (t_root != 0)
                        {
                            SwitchToFiber(t_root);
                        }
                    }
                };

                target = CreateFiberEx(1 << 20, 64 << 20, 0, proc, 0);
                if (target == 0)
                {
                    throw new InvalidOperationException("CreateFiberEx failed for a guest thread");
                }

                Fibers[key] = new Entry { Handle = target, KeepAlive = proc };
                Note($"create key=0x{key:X8} pc=0x{startPc:X8} handle=0x{target:X}");
            }
            else
            {
                target = entry.Handle;
            }
        }

        uint from = t_currentKey;
        Note($"switch 0x{from:X8} -> 0x{key:X8} handle=0x{target:X}");
        SwitchCore(from, key, target);
        // Resumed by another fiber switching back to `from`'s key. The shared RecompContext carries this thread's
        // registers and SwitchCore restored its control-flow state, so continue into the OS_LoadContext successor.
        Note($"resume  from=0x{from:X8} now=0x{t_currentKey:X8}");
    }

    /// <summary>Resumes a registered fiber without creating a new one. False when no fiber is registered.</summary>
    public static bool SwitchToExisting(uint key)
    {
        if (!Enabled || key == 0 || key == t_currentKey)
        {
            return false;
        }

        nint target = GetHandle(key);
        if (target == 0)
        {
            return false;
        }

        uint from = t_currentKey;
        Note($"switch-existing 0x{from:X8} -> 0x{key:X8} handle=0x{target:X}");
        SwitchCore(from, key, target);
        Note($"resume-existing from=0x{from:X8} now=0x{t_currentKey:X8}");
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateFiberEx(nuint dwStackCommitSize, nuint dwStackReserveSize, uint dwFlags, FiberProc lpStartAddress, nint lpParameter);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void SwitchToFiber(nint lpFiber);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint ConvertThreadToFiber(nint lpParameter);
}
