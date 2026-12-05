using NTRModern;
using System.Diagnostics.CodeAnalysis;

namespace LibRecomp;

internal sealed class Functions
{
    private readonly Dictionary<uint, RecompFunc> _map = [];
    private readonly List<(int Section, uint Address)> _loadedOverlays = [];

    private (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] _sections = [];
    private int[] _overlaySections = [];
    private uint _unwindTarget;

    /// <summary>Jumps below this address are reported by <c>MM3_LOWJUMP=1</c> (default 0x1000, widen to catch data).</summary>
    private static readonly uint LowJumpLimit = ParseLowJumpLimit();
    private static int s_frameDumps;

    private static uint ParseLowJumpLimit()
    {
        string? text = Environment.GetEnvironmentVariable("MM3_LOWJUMP_LIMIT");
        return text is { Length: > 0 } && uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out uint limit)
            ? limit
            : 0x1000u;
    }
    private static long s_jumpCount;

    public bool IsUnwinding { get; private set; }

    /// <summary>Diagnostics (MM3_STACKDEPTHSTALE): how many times a resume had to be re-derived from stack depth.</summary>
    private static int s_staleDepth;

    public Processor Processor { get; init; }

    public void Register(
        (uint ROMAddress, uint Address, uint Size, (uint Offset, RecompFunc Function)[] Functions)[] sections, int[] overlaySections)
    {
        (_sections, _overlaySections) = (sections, overlaySections);
        _map.Clear();
        _loadedOverlays.Clear();
        for (int section = 0; section < sections.Length; section++)
        {
            if (!overlaySections.Contains(section))
            {
                Load(section, sections[section].Address);
            }
        }
    }

    public void LoadOverlays(uint romAddress, uint ramAddress, uint size)
    {
        foreach (int section in _overlaySections.Where(s => s >= 0))
        {
            var (sectionROMAddress, _, sectionSize, _) = _sections[section];
            if (sectionROMAddress >= romAddress && (ulong)sectionROMAddress + sectionSize <= (ulong)romAddress + size)
            {
                uint address = sectionROMAddress - romAddress + ramAddress;
                UnloadOverlays(address, sectionSize);
                Load(section, address);
                _loadedOverlays.Add((section, address));
            }
        }
    }

    public void UnloadOverlays(uint ramAddress, uint size)
    {
        _loadedOverlays.RemoveAll(loaded =>
        {
            var (_, _, loadedSize, functions) = _sections[loaded.Section];
            if ((ulong)ramAddress + size <= loaded.Address || ramAddress >= (ulong)loaded.Address + loadedSize)
            {
                return false;
            }

            foreach (var (offset, _) in functions)
            {
                _map.Remove(loaded.Address + offset);
            }

            return true;
        });
    }

    /// <summary>Diagnostics: log every lookup while set (MM3_TRACE_LOOKUPS).</summary>
    public bool TraceLookups;

    /// <summary>Diagnostics: exact per-block hook (cheap when disabled; enabled with MM3_BLOCKTRACE).</summary>
    public static readonly bool BlockTraceEnabled = Environment.GetEnvironmentVariable("MM3_BLOCKTRACE") is { Length: > 0 };
    private static int s_blockTraceCounter;
    private static uint s_lastBlockTrace = 0xFFFFFFFFu;

    private static long s_decompBlocks;
    private static bool s_inDecomp;
    private static int s_decompLog;
    private static int s_wfiCallerLog;

    private static bool _sawFirstWait;

    private static uint[]? s_blockWatch;
    private static int s_blockWatchLog;

    /// <summary>Diagnostics (MM3_BLOCKWATCH=0xADDR[,0xADDR...]): logs registers each time a watched block starts.
    /// Block-level observation is the only reliable one for code entered through TryResumeAt (PC_REPORT §653).</summary>
    private static void WatchBlock(RecompContext ctx, uint address)
    {
        if (s_blockWatch is null)
        {
            var e = Environment.GetEnvironmentVariable("MM3_BLOCKWATCH");
            if (e is null)
            {
                s_blockWatch = [];
                return;
            }

            s_blockWatch = e.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => Convert.ToUInt32(t.Trim().Replace("0x", ""), 16))
                .ToArray();
        }

        if (s_blockWatch.Length == 0 || s_blockWatchLog >= 60)
        {
            return;
        }

        if (System.Array.IndexOf(s_blockWatch, address) < 0)
        {
            return;
        }

        s_blockWatchLog++;
        if (Environment.GetEnvironmentVariable("MM3_TASKDUMP") == "1" && address == 0x037FC430u)
        {
            try
            {
                uint baseAddr = NTRModern.ARM7.Memory.Read32(0x037FC4F0u);
                uint head = NTRModern.ARM7.Memory.Read32(baseAddr + 4);
                var sb = new System.Text.StringBuilder();
                sb.Append("TASKDUMP base=0x").Append(baseAddr.ToString("X8"))
                  .Append(" cur=0x").Append(head.ToString("X8"));
                uint node = NTRModern.ARM7.Memory.Read32(baseAddr + 0x24);
                for (int hop = 0; hop < 8 && node != 0; hop++)
                {
                    uint next = NTRModern.ARM7.Memory.Read32(node + 0x4C);
                    uint state = NTRModern.ARM7.Memory.Read32(node + 0x48);
                    sb.Append(" [").Append(hop).Append(": node=0x").Append(node.ToString("X8"))
                      .Append(" state=").Append(state).Append(" next=0x").Append(next.ToString("X8")).Append("]");
                    node = next;
                }

                sb.Append(Environment.NewLine);
                System.IO.File.AppendAllText(@"C:\Games\MM3\work\taskdump.log", sb.ToString());
            }
            catch { }
        }

        if (Environment.GetEnvironmentVariable("MM3_BLOCKWATCH_MEM") == "1")
        {
            bool arm7 = (address >= 0x037F0000u && address < 0x03830000u) || (address >= 0x02380000u && address < 0x023A0000u);
            uint sp = ctx.R13;
            uint atSp = arm7 ? NTRModern.ARM7.Memory.Read32(sp) : NTRModern.ARM9.Memory.Read32(sp);
            uint atSp4 = arm7 ? NTRModern.ARM7.Memory.Read32(sp - 4) : NTRModern.ARM9.Memory.Read32(sp - 4);
            Console.Error.WriteLine($"  BW-MEM block=0x{address:X8} sp=0x{sp:X8} [sp]=0x{atSp:X8} [sp-4]=0x{atSp4:X8}");
        }
        Console.Error.WriteLine(
            $"BLOCKWATCH 0x{address:X8} n={s_blockWatchLog} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} "
            + $"r3=0x{ctx.R3:X8} r4=0x{ctx.R4:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8} r7=0x{ctx.R7:X8} "
            + $"sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8} cpsr=0x{ctx.CPSR:X8}");
    }

    private static readonly (uint Addr, uint Lr, uint Sp)[][] Ring =
        [new (uint, uint, uint)[256], new (uint, uint, uint)[256]];
    private static readonly int[] RingPos = new int[2];

    /// <summary>Diagnostics: the last blocks executed, oldest first, with the LR/SP they ran under.</summary>
    private static int s_probeCount;

    /// <summary>Diagnostics (MM3_PROBE): prints the guest state at one exact instruction address.</summary>
    public static void Probe(RecompContext ctx, uint address)
    {
        if (s_probeCount++ >= 40) return;
        bool arm7 = (address >= 0x037F0000u && address < 0x03830000u) || (address >= 0x02380000u && address < 0x023A0000u);
        uint sp = ctx.R13;
        uint atSp = arm7 ? NTRModern.ARM7.Memory.Read32(sp) : NTRModern.ARM9.Memory.Read32(sp);
        uint atSp4 = arm7 ? NTRModern.ARM7.Memory.Read32(sp - 4) : NTRModern.ARM9.Memory.Read32(sp - 4);
        Console.Error.WriteLine(
            $"PROBE addr=0x{address:X8} sp=0x{sp:X8} [sp]=0x{atSp:X8} [sp-4]=0x{atSp4:X8} "
            + $"r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} "
            + $"r4=0x{ctx.R4:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8} r7=0x{ctx.R7:X8} "
            + $"lr=0x{ctx.R14:X8} cpsr=0x{ctx.CPSR:X8}");
    }

    /// <summary>Diagnostics: writes the block ring to a file (stderr is lost when the process is torn down).</summary>
    public static void DumpRecentToFile(string path, string tag, int cpu = 0)
    {
        var ring = Ring[cpu];
        int count = Math.Min(RingPos[cpu], ring.Length);
        var sb = new System.Text.StringBuilder();
        sb.Append("RING ").Append(tag).Append(" count=").Append(count).Append(Environment.NewLine);
        for (int i = 0; i < count; i++)
        {
            var e = ring[(RingPos[cpu] - count + i) & (ring.Length - 1)];
            sb.Append("  block=0x").Append(e.Addr.ToString("X8"))
              .Append(" lr=0x").Append(e.Lr.ToString("X8"))
              .Append(" sp=0x").Append(e.Sp.ToString("X8")).Append(Environment.NewLine);
        }

        try { System.IO.File.AppendAllText(path, sb.ToString()); } catch { }
    }

    public static void DumpRecent(string tag, int cpu = 0)
    {
        var ring = Ring[cpu];
        int count = Math.Min(RingPos[cpu], ring.Length);
        Console.Error.WriteLine($"RECENT {tag} count={count}");
        for (int i = 0; i < count; i++)
        {
            var e = ring[(RingPos[cpu] - count + i) & (ring.Length - 1)];
            Console.Error.WriteLine($"  RECENT {tag} block=0x{e.Addr:X8} lr=0x{e.Lr:X8} sp=0x{e.Sp:X8}");
        }
    }

    public static void NoteBlock(RecompContext ctx, uint address, int cpu = 0)
    {
        WatchBlock(ctx, address);
        Ring[cpu][RingPos[cpu]++ & (Ring[cpu].Length - 1)] = (address, ctx.R14, ctx.R13);
        if (!_sawFirstWait && address == 0x02005F8Au && Environment.GetEnvironmentVariable("MM3_FIRSTSYNC") == "1")
        {
            _sawFirstWait = true;
            Console.Error.WriteLine($"FIRSTSYNC ARM9 first wait at cycles={NTRModern.SystemClock.CyclesOf(NTRModern.Processor.ARM9)}");
        }

        if (Environment.GetEnvironmentVariable("MM3_DECOMPLOG") == "1")
        {
            if (address == 0x02000950u)
            {
                s_inDecomp = true;
                s_decompBlocks = 0;
            }
            else if (s_inDecomp)
            {
                s_decompBlocks++;
                if ((address < 0x02000950u || address >= 0x020009C0u) && s_decompLog++ < 100000)
                {
                    s_inDecomp = false;
                    Console.Error.WriteLine($"DECOMP done len=0x{ctx.R2:X8} blocks={s_decompBlocks}");
                }
            }
        }

        if (!BlockTraceEnabled || s_blockTraceCounter >= 2000000)
        {
            return;
        }

        string? spec = Environment.GetEnvironmentVariable("MM3_BLOCKTRACE");
        if (spec == "all" || spec is null)
        {
            if (address != s_lastBlockTrace)
            {
                s_blockTraceCounter++;
                s_lastBlockTrace = address;
                Console.Error.WriteLine($"BLOCK 0x{address:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8}");
            }

            return;
        }

        string[] parts = spec.Split('-');
        if (parts.Length == 2
            && uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint start)
            && uint.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out uint end)
            && address >= start && address < end)
        {
            s_blockTraceCounter++;
            Console.Error.WriteLine($"BLOCK 0x{address:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r2=0x{ctx.R2:X8} r3=0x{ctx.R3:X8} r5=0x{ctx.R5:X8} r6=0x{ctx.R6:X8} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
        }
    }

    /// <summary>Diagnostics: log entry/return for these targets (MM3_PROBE=hex,hex,...).</summary>
    public static readonly System.Collections.Generic.HashSet<uint> ProbeTargets = ParseProbes();
    private static int s_probeDepth;

    private static System.Collections.Generic.HashSet<uint> ParseProbes()
    {
        var set = new System.Collections.Generic.HashSet<uint>();
        string? text = Environment.GetEnvironmentVariable("MM3_PROBE");
        if (text is { Length: > 0 })
        {
            foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (uint.TryParse(part.Trim(), System.Globalization.NumberStyles.HexNumber, null, out uint value))
                {
                    set.Add(value);
                }
            }
        }

        return set;
    }

    /// <summary>Late-bound interceptors keyed by normalized guest address (PC_REPORT §989.7). Recompiled code reaches
    /// a function through several paths - a direct call, an indirect jump, or the IRQ dispatcher's Lookup - and the old
    /// design froze the delegate at load time, so a patch installed later only affected the direct path. Lookup consults
    /// this table on every call instead of capturing the delegate it was built from.</summary>
    private readonly Dictionary<uint, RecompFunc> _interceptors = [];

    /// <summary>Diagnostics: how many times an interceptor was actually dispatched (PC_REPORT §989.7).</summary>
    public static long InterceptDispatches;

    /// <summary>Installs a late-bound override for one guest address (normalized, Thumb bit ignored).</summary>
    public void Intercept(uint address, RecompFunc function) => _interceptors[address & ~1u] = function;

    /// <summary>Removes a late-bound override, restoring the original delegate.</summary>
    public void ClearIntercept(uint address) => _interceptors.Remove(address & ~1u);

    private static int s_selfRetLog;
    private int _traceLookupBudget;

    /// <summary>The original delegate seen by the interceptor currently running (PC_REPORT §989.7). An interceptor
    /// that wants to wrap the real implementation reads this instead of capturing it at install time.</summary>
    public RecompFunc? InterceptedOriginal;

    public RecompFunc Lookup(uint address)
    {
        if (TraceLookups && _traceLookupBudget < 5000)
        {
            _traceLookupBudget++;
            Console.Error.WriteLine($"LOOKUP 0x{address & ~1u:X8}");
        }

        if (TryLookup(address, out var function))
        {
            // Late-bound dispatch (PC_REPORT §989.7): when an interceptor is installed, return a thunk that reads the
            // table on every call. The thunk also keeps the original accessible to the interceptor through the argument,
            // so a patch can wrap rather than replace the real implementation.
            if (_interceptors.Count != 0 && _interceptors.TryGetValue(address & ~1u, out var interceptor))
            {
                uint key = address & ~1u;
                RecompFunc original = function;
                return ctx =>
                {
                    System.Threading.Interlocked.Increment(ref InterceptDispatches);
                    if (_interceptors.TryGetValue(key, out var current))
                    {
                        InterceptedOriginal = original;
                        current(ctx);
                        return;
                    }

                    original(ctx);
                };
            }

            if (ProbeTargets.Contains(address & ~1u))
            {
                var probed = function;
                string name = $"0x{address & ~1u:X8}";
                return ctx =>
                {
                    Console.Error.WriteLine($"{(ProbeTargets.Contains(0) ? "" : "")}PROBE enter (lookup) {name}");
                    probed(ctx);
                    Console.Error.WriteLine($"PROBE leave (lookup) {name}");
                };
            }

            if (address == 0x02000BC4u && Environment.GetEnvironmentVariable("MM3_BOOTRET") == "1")
            {
                return ctx =>
                {
                    function(ctx);
                    Console.Error.WriteLine($"BOOTRET r14=0x{ctx.R14:X8} unwinding={IsUnwinding} sp=0x{ctx.R13:X8}");
                };
            }

            return function;
        }

        // A mid-function resume point (a saved context PC, a call return, a branch label) is a legal entry: enter
        // the owning function through its pending-resume dispatch instead of failing. Context switches save interior
        // PCs constantly (PC_REPORT §114).
        if (CanResumeAt(address, out _, out var resumeOwner))
        {
            uint resume = address & ~1u;
            return ctx =>
            {
                PendingResume = resume;
                resumeOwner(ctx);
            };
        }

        // A bare `bx lr` (Thumb 0x4770) or `bx lr` in ARM (0xE12FFF1E) in a gap the symbol map does not cover is
        // a plain return stub: NDS games are full of them, and calling one is exactly "return to lr".
        if (IsReturnStub(address))
        {
            return ReturnStub;
        }

        string detail = Environment.GetEnvironmentVariable("MM3_LOOKUPLOG") == "1"
            ? "\n" + string.Join("\n", Environment.StackTrace.Split((char)10).Skip(2).Take(10).Select(line => line.Trim()))
            : string.Empty;
        // Feedback loop (ported from DS-Kart-Recompiled's cpu_missing): append the address the port could not
        // enter to a file the symbol generator reads back, so the next recompilation includes it (§928.2).
        NoteMissingFunction(address);

        throw new InvalidOperationException($"No recompiled function at 0x{address & ~1u:X8}.{detail}");
    }

    private static readonly RecompFunc ReturnStub = static ctx => { };

    private bool IsReturnStub(uint address)
    {
        uint pinned = address & ~1u;
        uint word = Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Peek32(pinned) : NTRModern.ARM7.Memory.Peek32(pinned);
        return (address & 1) != 0 ? (word & 0xFFFF) == 0x4770 : word == 0xE12FFF1E;
    }

    public bool Contains(uint address) => TryLookup(address, out _);

    private static readonly bool s_softThread = Environment.GetEnvironmentVariable("MM3_SOFTTHREAD") == "1";
    private static int s_softThreads;

    public void RunFrom(RecompContext ctx, uint address)
    {
        // The thread's "return address" is whatever the context carried when it was created. A stale value (e.g.
        // the previous thread's LR, which is a stack or interior address) used to send the root loop chasing it
        // thousands of times per second (PC_REPORT §97). Only an address that can hold code is a real exit point.
        uint link = IsCodeAddress(ctx.R14) ? ctx.R14 : 0u;
        if (s_softThread && !Contains(address))
        {
            if (s_softThreads++ < 40)
                Console.Error.WriteLine($"MISSINGTHREAD 0x{address:X8}");
            return;
        }
        if (Environment.GetEnvironmentVariable("MM3_NEWTHREAD") == "1")
        {
            Console.Error.WriteLine($"RUNFROM {Processor} pc=0x{address & ~1u:X8} found={TryLookup(address, out _)} sp=0x{ctx.R13:X8} lr=0x{ctx.R14:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.") || l.Contains("Threads")).Take(10))
            {
                Console.Error.WriteLine("        at " + line.Trim());
            }
        }

        Lookup(address)(ctx);
        while (true)
        {
            // An unwind that reached the thread root was not claimed by any call site: if the function
            // that owns the target can be entered there, do that instead of failing.
            if (IsUnwinding && TryResumeAtRoot(ctx))
            {
                link = ctx.R14;
                continue;
            }

            // A thread whose continuation is not code and cannot be resumed has ended (a stale LR or a return into
            // data). Failing the whole emulator there stops the other CPU for no reason; log it and end the thread.
            if (IsUnwinding && !IsCodeAddress(_unwindStack.Count > 0 ? _unwindStack[^1] : 0u))
            {
                if (Environment.GetEnvironmentVariable("MM3_THREADENDLOG") == "1")
                {
                    Console.Error.WriteLine($"THREADEND {Processor} target=0x{(_unwindStack.Count > 0 ? _unwindStack[^1] : 0u):X8}");
                }

                // The guest thread has no valid continuation, but the CPU must stay alive: idle it like a halted
                // core so its clock keeps advancing and interrupts keep being delivered. The guest's own IRQ
                // handlers can then schedule a thread again (they do that through the context-load path, which
                // creates a host thread). PC_REPORT §104.
                while (PendingResume == 0)
                {
                    try
                    {
                        SystemClock.Halt(Processor, () => PendingResume != 0 || Hardware.InterruptsOf(Processor).IsPending);
                    }
                    catch (InvalidOperationException)
                    {
                        return; // both cores are idle and nothing can wake us: the run is over
                    }

                    if (Hardware.InterruptsOf(Processor).IsPending)
                    {
                        // Deliver through the guest's own IRQ path so its handlers can schedule a thread again.
                        // A handler that dies on a corrupted return must not take the whole emulator with it.
                        try
                        {
                            if (Processor == Processor.ARM7) ARM7.Recomp.HandleEvents(ctx, 0u);
                            else ARM9.Recomp.HandleEvents(ctx, 0u);
                        }
                        catch (InvalidOperationException error)
                        {
                            if (s_idleIrqFailures++ < 50)
                            {
                                Console.Error.WriteLine($"IDLE-IRQ-FAIL {Processor}: {error.Message}");
                                Console.Error.WriteLine("    pc-history: " + string.Join(" <- ", NTRModern.RecentAddresses.Recent(Processor, 12).Select(a => $"0x{a:X8}")));
                            }

                            _unwindStack.Clear();
                            IsUnwinding = false;
                            Hardware.InterruptsOf(Processor).Acknowledge(Hardware.InterruptsOf(Processor).IF);
                        }
                    }
                }

                uint resume = PendingResume;
                PendingResume = 0;
                _unwindStack.Clear();
                IsUnwinding = false;
                Lookup(resume)(ctx);
                continue;
            }

            // An unclaimed unwind whose destination is a known mid-function resume point can be entered directly:
            // context switches save interior PCs all the time (PC_REPORT §114).
            if (IsUnwinding && _unwindStack.Count > 0
                && CanResumeAt(_unwindStack[^1], out _, out var resumeOwner))
            {
                uint resume = _unwindStack[^1] & ~1u;
                _unwindStack.Clear();
                IsUnwinding = false;
                PendingResume = resume;
                resumeOwner(ctx);
                continue;
            }

            ThrowIfUnwinding();
            uint target = link;
            if (target == 0)
            {
                return; // the thread's entry returned and the context carried no continuation
            }

            link = ctx.R14;
            IndirectJump(ctx, target);
        }
    }

    /// <summary>Last resort for an unclaimed unwind: re-enter the owning function at the target.</summary>
    /// <summary>Snapshot of the pending-unwind state, so it can travel with a parked guest thread.</summary>
    /// <summary>Diagnostics: the pending unwind targets, innermost last.</summary>
    public uint[] UnwindTargets => [.. _unwindStack];

    /// <summary>Diagnostics: how many root resumes were attempted.</summary>
    public int ResumeDepth => _resumeDepth;

    public (uint[] Targets, bool Unwinding) SaveUnwindState()
    {
        if (s_unwindTrace) LogUnwind("save", [.. _unwindStack]);
        return ([.. _unwindStack], IsUnwinding);
    }

    /// <summary>
    /// Fiber-mode control-flow snapshot. These fields describe the *host call chain* (unwind targets, outstanding
    /// tail-call frames, the active frame id), so they are per-guest-thread state. Fibers share one Functions instance
    /// per CPU; without saving/restoring around SwitchToFiber, thread B's frames overwrite thread A's and returning
    /// to A jumps through a stale frame (the MM3_FIBERCTX segfault, 2026-11-22).
    /// </summary>
    public FlowState SaveFlowState() => new(
        [.. _unwindStack], IsUnwinding, _unwindTarget,
        [.. _frames], _activeFrameId, _nextFrameId, _resumeDepth, _restarts,
        [.. _activeCalls]);

    public void RestoreFlowState(FlowState state)
    {
        _unwindStack.Clear();
        _unwindStack.AddRange(state.Targets);
        IsUnwinding = state.Unwinding;
        _unwindTarget = state.UnwindTarget;
        _frames.Clear();
        _frames.AddRange(state.Frames);
        _activeFrameId = state.ActiveFrameId;
        _nextFrameId = state.NextFrameId;
        _resumeDepth = state.ResumeDepth;
        _restarts = state.Restarts;
        // Per-guest-task shadow call chain. Without this, a sleep-yield (which skips PopActiveCall) leaves one
        // task's return addresses on the shared per-CPU chain and the next task's rebuild mixes them together
        // (THREADMODEL_PLAN §3 stage 2, 2026-11-23).
        _activeCalls.Clear();
        _activeCalls.AddRange(state.ActiveCalls);
    }

    internal sealed record FlowState(
        uint[] Targets, bool Unwinding, uint UnwindTarget,
        Frame[] Frames, int ActiveFrameId, int NextFrameId, int ResumeDepth, int Restarts,
        uint[] ActiveCalls);

    /// <summary>Experiment (MM3_YIELDSTACK): records a return address the activation must come back to after being
    /// switched away from the middle of a call chain (PC_REPORT §903.4).</summary>
    // REFACTOR (PC recomp): a thread-local shadow of the guest call chain. Every generated `bl` pushes its return
    // address before the call and pops it after. When a guest sleep throws ThreadYield, the exception skips all the
    // pops, leaving the full chain here; the yield site copies it into _unwindStack so every unwound C# frame can
    // TryResumeAt its own return address. Static per-CPU because each CPU has its own recompiler instance, but the
    // chain must survive across calls, so it lives on the Functions instance.
    private readonly System.Collections.Generic.List<uint> _activeCalls = [];

    /// <summary>Push a call return address onto the shadow chain (emitted before every generated `bl`).</summary>
    public void PushActiveCall(uint ret)
    {
        uint a = ret & ~1u;
        if (a != 0)
        {
            _activeCalls.Add(a);
        }
    }

    /// <summary>Pop the most recent call return address (emitted after every generated `bl`, skipped on exception).</summary>
    public void PopActiveCall()
    {
        if (_activeCalls.Count > 0)
        {
            _activeCalls.RemoveAt(_activeCalls.Count - 1);
        }
    }

    /// <summary>Snapshot the live guest call chain, innermost last, for rebuilding _unwindStack at a yield.</summary>
    public uint[] ActiveCallChain() => [.. _activeCalls];

    /// <summary>Diagnostics: current unwind depth (how many resume targets are pending).</summary>
    public int UnwindDepth => _unwindStack.Count;

    /// <summary>Diagnostics (MM3_R6LOG): independent counters used by temporary instrumentation in generated code.</summary>
    public static int R6LogCount;
    public static int R6LogCount2;

    /// <summary>Diagnostics: does the pending unwind stack contain this address right now?</summary>
    public bool UnwindHas(uint target) => _unwindStack.Contains(target & ~1u);

    /// <summary>Diagnostics: the pending unwind targets, for reproducing a resume decision.</summary>
    public uint[] UnwindTargetsSnapshot => [.. _unwindStack];


    /// <summary>Drop the stale shadow call chain. A ThreadYield unwinds the whole C# stack without running the
    /// generated PopActiveCall() epilogues, so the chain no longer describes a live C# stack and must be discarded
    /// at the catch boundary before the incoming task's chain is installed.</summary>
    public void ClearActiveCalls() => _activeCalls.Clear();

    /// <summary>Re-adds a target that an earlier TryResumeAt already consumed. The plain <see cref="PushUnwind"/>
    /// de-duplicates, which is right for one unwind pass but wrong for a loop: the guest's per-frame draw loop
    /// re-enters its own continuation every iteration, so after the first resume that address is gone and the whole
    /// main loop returns (PC_REPORT §1128).</summary>
    /// <summary>Addresses that must survive being consumed: the guest's per-frame draw loop re-enters its own
    /// continuation on every iteration, so removing it after one resume ends the loop (PC_REPORT §1129).</summary>
    private readonly System.Collections.Generic.HashSet<uint> _stickyUnwind = [];

    public void MakeUnwindSticky(uint target) => _stickyUnwind.Add(target & ~1u);

    public void RePushUnwind(uint target)
    {
        uint a = target & ~1u;
        if (a == 0)
        {
            return;
        }

        _unwindStack.Add(a);
        _unwindTarget = a;
        IsUnwinding = true;
    }

    public void PushUnwind(uint target)
    {
        uint a = target & ~1u;
        if (a == 0 || _unwindStack.Contains(a))
        {
            return;
        }

        _unwindStack.Add(a);
        _unwindTarget = a;
        IsUnwinding = true;
        if (s_unwindTrace)
        {
            LogUnwind("yield-push", [.. _unwindStack]);
        }
    }

    private static int s_takeLog;

    internal static readonly bool s_unwindTrace = Environment.GetEnvironmentVariable("MM3_UNWIND_TRACE") == "1";

    private static int s_unwindLog;

    private static void LogUnwind(string what, uint[] targets)
    {
        if (s_unwindLog++ >= 400)
        {
            return;
        }

        Console.Error.WriteLine(
            $"UNWIND {what} depth={targets.Length} top=0x{(targets.Length > 0 ? targets[^1] : 0u):X8} "
            + $"all=[{string.Join(" ", targets.Select(t => $"0x{t:X8}"))}] host={HostCaller()}");
    }

    /// <summary>Diagnostics: one generated-frame caller name, for correlating unwind snapshots.</summary>
    private static string HostCaller()
    {
        foreach (string line in Environment.StackTrace.Split((char)10))
        {
            if (line.Contains("RecompiledFuncs.", StringComparison.Ordinal))
            {
                int at = line.LastIndexOf("FUN_", StringComparison.Ordinal);
                return at >= 0 ? line[at..].Split('(')[0] : line.Trim();
            }
        }

        return "?";
    }

    /// <summary>Installs a snapshot taken by <see cref="SaveUnwindState"/>.</summary>
    public void RestoreUnwindState((uint[] Targets, bool Unwinding) state)
    {
        if (s_unwindTrace)
        {
            LogUnwind($"restore(before depth={_unwindStack.Count})", state.Targets);
        }

        _unwindStack.Clear();
        _unwindStack.AddRange(state.Targets);
        IsUnwinding = state.Unwinding;
        _unwindTarget = _unwindStack.Count > 0 ? _unwindStack[^1] : 0;
    }

    /// <summary>Drops any pending unwind (used when a context switch takes over control flow).</summary>
    public void ClearUnwind()
    {
        _unwindStack.Clear();

        // A sticky chain (the guest's own main-loop call sites) must survive a control-flow takeover: the guest
        // re-enters every one of those returns on each frame, so dropping them ends the loop after one pass
        // (PC_REPORT §1142.13). Re-seed them here instead of leaving the stack empty.
        if (Environment.GetEnvironmentVariable("MM3_STICKYCHAIN") == "1" && _stickyChain.Count != 0)
        {
            foreach (uint entry in _stickyChain)
            {
                _unwindStack.Add(entry);
            }

            _unwindTarget = _unwindStack.Count > 0 ? _unwindStack[^1] : 0;
            IsUnwinding = _unwindStack.Count > 0;
            return;
        }

        IsUnwinding = false;
    }

    /// <summary>The guest call sites that must be available after any control-flow takeover (MM3_STICKYCHAIN).</summary>
    private readonly System.Collections.Generic.HashSet<uint> _stickyChain = [];

    public void AddStickyChain(uint target) => _stickyChain.Add(target & ~1u);

    internal bool TryResumeAtRoot(RecompContext ctx)
    {
        if (Environment.GetEnvironmentVariable("MM3_LABELRESUME") != "1" || _unwindStack.Count == 0 || _resumeDepth >= 64)
        {
            return false;
        }

        for (int i = _unwindStack.Count - 1; i >= 0; i--)
        {
            uint target = _unwindStack[i];
            if (!CanResumeAt(target, out _, out var owner) || IsActivationLive(owner))
            {
                continue;
            }

            _unwindStack.RemoveRange(i, _unwindStack.Count - i);
            IsUnwinding = _unwindStack.Count > 0;
            if (IsUnwinding)
            {
                _unwindTarget = _unwindStack[^1];
                return false;
            }

            PendingResume = target;
            _resumeDepth++;
            try
            {
                if (Environment.GetEnvironmentVariable("MM3_RESUMELOG") == "1")
                {
                    Console.Error.WriteLine($"RESUME root 0x{target:X8} ({Describe(target)})");
                }

                owner(ctx);
            }
            finally
            {
                _resumeDepth--;
            }

            return true;
        }

        return false;
    }

    /// <summary>Address inside a function that a transfer wants to resume at (mid-function label).</summary>
    public static uint PendingResume;

    /// <summary>Called at the top of every generated function: claim a pending mid-function resume.</summary>
    public bool TakePendingResume(uint label)
    {
        if (PendingResume != (label & ~1u)) return false;
        if (Environment.GetEnvironmentVariable("MM3_RESUMELOG") == "1")
        {
            Console.Error.WriteLine($"RESUME take 0x{label & ~1u:X8}");
        }

        PendingResume = 0;
        return true;
    }

    /// <summary>The recompiled function that contains <paramref name="address"/>, if any.</summary>
    public RecompFunc? OwnerOf(uint address)
    {
        return TryResolveOwner(address, out _, out var owner) ? owner : null;
    }

    /// <summary>Is there a mid-function entry waiting to be claimed by the function that owns it?</summary>
    public bool HasPendingResume => PendingResume != 0;

    /// <summary>Registers the mid-function entry points generated for every function.</summary>
    public void RegisterResumeTargets((uint Address, uint[] Targets)[] table)
    {
        _resumeTargets.Clear();
        foreach (var (address, targets) in table)
        {
            _resumeTargets[address] = [.. targets];
        }
    }

    /// <summary>Registers the pure branch targets (computed jumps into a function), kept apart from call returns.</summary>
    public void RegisterLabelTargets((uint Address, uint[] Targets)[] table)
    {
        _labelTargets.Clear();
        foreach (var (address, targets) in table)
        {
            _labelTargets[address] = [.. targets];
        }
    }

    /// <summary>Adds one resume label to a function without rebuilding the whole table (for runtime experiments such
    /// as MM3_NOPCSET, where the guest's saved PC is a SaveContext return label not listed in the generated table).
    /// </summary>
    public void AddLabelTarget(uint owner, uint label)
    {
        uint a = label & ~1u;
        var targets = _labelTargets.TryGetValue(owner, out var existing) ? new List<uint>(existing) : [];
        if (!targets.Contains(a))
        {
            targets.Add(a);
        }

        _labelTargets[owner] = [.. targets];
    }

    /// <summary>True when <paramref name="address"/> is a branch target inside a function, not a call return.</summary>
    private bool IsLabelTarget(uint address, uint owner)
    {
        foreach (var (entry, targets) in _labelTargets)
        {
            if (entry == owner && targets.Contains(address & ~1u))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves the function that contains <paramref name="address"/> to its entry address.</summary>
    private bool TryResolveOwner(uint address, out uint entry, [NotNullWhen(true)] out RecompFunc? owner)
    {
        entry = 0;
        owner = null;
        uint target = address & ~1u;
        if (_sections is null)
        {
            return false;
        }

        foreach (var section in _sections)
        {
            if (target < section.Address || target >= section.Address + section.Size)
            {
                continue;
            }

            uint delta = target - section.Address;
            uint bestOffset = uint.MaxValue;
            foreach (var (offset, function) in section.Functions)
            {
                if (offset <= delta && (bestOffset == uint.MaxValue || offset > bestOffset))
                {
                    bestOffset = offset;
                    owner = function;
                }
            }

            if (owner is not null)
            {
                entry = section.Address + bestOffset;
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the function that owns <paramref name="address"/> has a generated entry for it.</summary>
    /// <summary>Public wrapper for the guest call-chain rebuild: true when <paramref name="address"/> is a known
    /// mid-function resume target (a call return) that exception unwinding can legitimately continue at.</summary>
    public bool IsValidResumePoint(uint address) => CanResumeAt(address, out _, out _);

    private bool CanResumeAt(uint address, out uint entry, [NotNullWhen(true)] out RecompFunc? owner)
    {
        if (!TryResolveOwner(address, out entry, out owner))
        {
            return false;
        }

        // Experiment (MM3_EPILOGUEGUARD=1): a mid-function entry that points at the function's *epilogue* is not a
        // suspended thread's resume point - entering there skips the prologue and pops a frame that was never pushed,
        // which is where the bogus unwind targets (0x027F5950, 0x027F59D8) come from (PC_REPORT §901.10).
        if (s_epilogueGuard && (address & ~1u) != entry && IsEpilogue(address))
        {
            if (s_epilogueGuardLog++ < 20)
            {
                Console.Error.WriteLine($"EPILOGUEGUARD reject 0x{address & ~1u:X8} entry=0x{entry:X8}");
            }

            return false;
        }

        return _resumeTargets.TryGetValue(entry, out var targets) && targets.Contains(address & ~1u);
    }

    private static readonly bool s_epilogueGuard = Environment.GetEnvironmentVariable("MM3_EPILOGUEGUARD") == "1";
    private static int s_epilogueGuardLog;

    /// <summary>True when the instruction at <paramref name="address"/> is a function epilogue (pop/ldm into pc,
    /// bx lr, mov pc, lr): entering a function there cannot be a legitimate resume point.</summary>
    private bool IsEpilogue(uint address)
    {
        uint a = address & ~1u;
        if (Processor == Processor.ARM7)
        {
            ushort half = (ushort)NTRModern.ARM7.Memory.Peek32(a);
            if ((address & 1) != 0)
            {
                return (half & 0xFF00) == 0xBC00      // pop {…}
                    || (half & 0xFF00) == 0xBD00      // pop {…, pc}
                    || (half & 0xFF87) == 0x4700;     // bx / blx
            }

            uint word = NTRModern.ARM7.Memory.Peek32(a);
            return (word & 0x0FFF0000u) == 0x08BD0000u    // ldm sp!, {…}
                || (word & 0x0FFF0000u) == 0x089D0000u    // ldm sp!, {…, pc}
                || word == 0xE12FFF1Eu                    // bx lr
                || (word & 0x0FFFFFFFu) == 0x01A0F00Eu    // mov pc, lr
                || word == 0xE49DF004u;                   // ldr pc, [sp], #4
        }

        ushort arm9Half = (ushort)NTRModern.ARM9.Memory.Peek32(a);
        if ((address & 1) != 0)
        {
            return (arm9Half & 0xFF00) == 0xBC00 || (arm9Half & 0xFF00) == 0xBD00 || (arm9Half & 0xFF87) == 0x4700;
        }

        uint arm9Word = NTRModern.ARM9.Memory.Peek32(a);
        return (arm9Word & 0x0FFF0000u) == 0x08BD0000u
            || (arm9Word & 0x0FFF0000u) == 0x089D0000u
            || arm9Word == 0xE12FFF1Eu
            || (arm9Word & 0x0FFFFFFFu) == 0x01A0F00Eu
            || arm9Word == 0xE49DF004u;
    }

    /// <summary>How deep the current chain of mid-function re-entries is.</summary>
    private int _resumeDepth;

    private static int s_jumpLog;

    /// <summary>True when the address lies in one of the ARM7/ARM9 code windows this build knows about.</summary>
    private static bool LooksLikeCode(uint address)
    {
        uint a = address & ~1u;
        return (a >= 0x02000000u && a < 0x02400000u)
            || (a >= 0x027E0000u && a < 0x02800000u)
            || (a >= 0x037F8000u && a < 0x03820000u)
            || (a >= 0x01FF8000u && a < 0x02000000u)
            || (a >= 0x02380000u && a < 0x02390000u);
    }

    private void NoteBadJump(string site, RecompContext ctx, uint target)
    {
        if (Environment.GetEnvironmentVariable("MM3_BADJUMPDUMP") == "1")
        {
            DumpRecent("badjump-arm9", 0);
            DumpRecent("badjump-arm7", 1);
            Console.Error.WriteLine($"BADJUMP target=0x{target:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8}");
        }

        if (Environment.GetEnvironmentVariable("MM3_BADJUMP") != "1" || LooksLikeCode(target))
        {
            return;
        }

        if (s_badJumpLog < 8)
        {
            DumpRecent("realsrc9", 0);
            DumpRecent("realsrc7", 1);
        }

        if (s_badJumpLog++ >= 8)
        {
            return;
        }

        Console.Error.WriteLine($"BADJUMP {site} target=0x{target:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} cpsr=0x{ctx.CPSR:X8} mode=0x{(ctx.CPSR & 0x1F):X2} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r4=0x{ctx.R4:X8} r12=0x{ctx.R12:X8}");
        for (int i = 0; i < 6; i++)
        {
            try
            {
                Console.Error.WriteLine($"    [sp+0x{i * 4:X2}] = 0x{(Processor == Processor.ARM9 ? NTRModern.ARM9.Memory.Peek32(ctx.R13 + (uint)(i * 4)) : NTRModern.ARM7.Memory.Peek32(ctx.R13 + (uint)(i * 4))):X8}");
            }
            catch (Exception)
            {
                break;
            }
        }
        foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
        {
            Console.Error.WriteLine("    at " + line.Trim());
        }
    }

    private static int s_badJumpLog;

    /// <summary>Feedback loop for missing code (PC_REPORT §928.2): addresses this port could not enter are appended
    /// to work/faltan_arm9.txt or work/faltan_arm7.txt, which the symbol generator folds into its entry set - the same
    /// closed loop DS-Kart-Recompiled uses (its cpu_missing + faltan.txt).</summary>
    private void NoteMissingFunction(uint address)
    {
        if (Environment.GetEnvironmentVariable("MM3_MISSINGLOG") == "1")
        {
            string mode = (address & 1) != 0 ? "thumb" : "arm";
            Console.Error.WriteLine($"MISSING {Processor} 0x{address & ~1u:X8} mode={mode}");
            return;
        }

        uint pinned = address & ~1u;
        if (pinned < 0x02000000u || pinned >= 0x04000000u)
        {
            return;
        }

        if (!s_missingSeen.Add(pinned))
        {
            return;
        }

        try
        {
            string path = Processor == Processor.ARM9
                ? MissingFileArm9
                : MissingFileArm7;
            string prefix = (address & 1) != 0 ? "T:" : "A:";
            System.IO.File.AppendAllText(path, prefix + pinned.ToString("X8") + Environment.NewLine);
        }
        catch (Exception)
        {
        }
    }

    private const string MissingFileArm9 = @"C:\Games\MM3\workaltan_arm9.txt";
    private const string MissingFileArm7 = @"C:\Games\MM3\workaltan_arm7.txt";

    private static readonly System.Collections.Generic.HashSet<uint> s_missingSeen = [];

    public void IndirectJump(RecompContext ctx, uint target)
    {
        NoteBadJump("indirect", ctx, target);
        if (Environment.GetEnvironmentVariable("MM3_PCLOG") is { Length: > 0 } w
            && uint.TryParse(w, System.Globalization.NumberStyles.HexNumber, null, out uint want)
            && (target & ~1u) == (want & ~1u))
        {
            Console.Error.WriteLine($"PCLOG indirect-jump target=0x{target:X8} lr=0x{ctx.R14:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(4))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        if (s_jumpLog < 40 && Environment.GetEnvironmentVariable("MM3_JUMPLOG") == "1" && (target & ~1u) == 0x03803F1Cu && ((ctx.R0 & ~1u) != 0x03807984u || (ctx.R0 != 0 && NTRModern.ARM7.Memory.Read32(ctx.R0 + 8) > 0x03FFFFFFu)))
        {
            s_jumpLog++;
            Console.Error.WriteLine($"JUMPLOG target=0x{target:X8} r0=0x{ctx.R0:X8} r1=0x{ctx.R1:X8} r3=0x{ctx.R3:X8} sp=0x{ctx.R13:X8} buf=0x{(ctx.R0 == 0 ? 0u : NTRModern.ARM7.Memory.Read32(ctx.R0 + 8)):X8}");
        }

        IndirectJumpCore(ctx, target);
    }

    private static int s_rangeJumps;

    private void IndirectJumpCore(RecompContext ctx, uint target)
    {
        if (s_rangeJumps < 40
            && Environment.GetEnvironmentVariable("MM3_JUMPRANGE") == "1"
            && ((target & ~1u) >= 0x02033000u && (target & ~1u) < 0x0203A000u
                || (target & ~1u) >= 0x020A5000u && (target & ~1u) < 0x020A6000u))
        {
            s_rangeJumps++;
            string caller = Environment.StackTrace.Split((char)10)
                .FirstOrDefault(l => l.Contains("RecompiledFuncs."))?.Trim() ?? "?";
            Console.Error.WriteLine($"JUMPRANGE target=0x{target:X8} r0=0x{ctx.R0:X8} lr=0x{ctx.R14:X8} from {caller}");
        }

        if (Backtrace.ShouldDump(ctx, target))
        {
            Backtrace.Dump(this, ctx, "INDIRECT", target);
        }

        if (Environment.GetEnvironmentVariable("MM3_FRAMELOG") == "1" && (++s_jumpCount & 0x3FFF) == 0)
        {
            Console.Error.WriteLine($"FRAMES count={_frames.Count} unwinding={IsUnwinding} pc=0x{target & ~1u:X8}");
        }

        // A token is not code: it identifies a suspended guest thread and means "let that thread run again".
        if (Threads.IsToken(target))
        {
            (Processor == Processor.ARM9 ? CPU.ARM9 : CPU.ARM7).Threads.ResumeFromToken(target);
            return;
        }

        if (Environment.GetEnvironmentVariable("MM3_FRAMEDUMP") is { Length: > 0 } dumpTarget
            && uint.TryParse(dumpTarget, System.Globalization.NumberStyles.HexNumber, null, out uint wantedTarget)
            && (target & ~1u) == wantedTarget && s_frameDumps++ < 6)
        {
            Console.Error.WriteLine($"FRAMEDUMP target=0x{target:X8} active={_activeFrameId} unwinding={IsUnwinding} frames={_frames.Count}");
            foreach (var frame in _frames)
            {
                Console.Error.WriteLine($"    frame {frame.Id} link=0x{frame.Link:X8} ret=0x{frame.Ret:X8} sp=0x{frame.Sp:X8}");
            }

            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("LibRecomp") || l.Contains("RecompiledFuncs")).Take(8))
            {
                Console.Error.WriteLine("    via " + line.Trim());
            }
        }

        if ((target & ~1u) == 0x02004CA4u && s_wfiCallerLog < 8 && Environment.GetEnvironmentVariable("MM3_WFICALLER") == "1")
        {
            s_wfiCallerLog++;
            Console.Error.WriteLine($"WFICALL lr=0x{ctx.R14:X8} r0=0x{ctx.R0:X8} r13=0x{ctx.R13:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        if (Environment.GetEnvironmentVariable("MM3_JUMPSPY") is { Length: > 0 } spy
            && uint.TryParse(spy, System.Globalization.NumberStyles.HexNumber, null, out uint spyTarget)
            && (target & ~1u) == spyTarget && s_jumpSpy < 6)
        {
            s_jumpSpy++;
            Console.Error.WriteLine($"JUMPSPY target=0x{target:X8} lr=0x{ctx.R14:X8} unwinding={IsUnwinding} unwindTarget=0x{_unwindTarget & ~1u:X8}");
            foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
            {
                Console.Error.WriteLine("    at " + line.Trim());
            }
        }

        s_jumpRing[s_jumpRingIndex++ & 7] = target;
        if (s_jumpSpy < 6 && Environment.GetEnvironmentVariable("MM3_JUMPSPY") is { Length: > 0 } spy2
            && uint.TryParse(spy2, System.Globalization.NumberStyles.HexNumber, null, out uint spyTarget2)
            && (target & ~1u) == spyTarget2)
        {
            s_jumpSpy++;
            var ring = new System.Text.StringBuilder();
            for (int index = 0; index < 8; index++)
            {
                ring.Append($"0x{s_jumpRing[(s_jumpRingIndex - 8 + index) & 7]:X8} ");
            }

            Console.Error.WriteLine($"JUMPSPY target=0x{target:X8} r3=0x{ctx.R3:X8} r14=0x{ctx.R14:X8} recent=[{ring}]");
        }

        bool found = TryLookup(target, out var function);
        // The IRQ dispatcher and every indirect jump come through here, not through Lookup, so the late-bound table has
        // to be consulted here too or a patch only affects the direct-call path (PC_REPORT §989.7).
        if (found && _interceptors.Count != 0 && _interceptors.TryGetValue(target & ~1u, out var interceptor))
        {
            System.Threading.Interlocked.Increment(ref InterceptDispatches);
            InterceptedOriginal = function;
            interceptor(ctx);
            return;
        }

        if (found && ProbeTargets.Contains(target & ~1u))
        {
            string name = $"0x{target & ~1u:X8}";
            Console.Error.WriteLine($"{new string(' ', Math.Min(s_probeDepth, 20) * 2)}PROBE enter {name}");
            s_probeDepth++;
            function(ctx);
            s_probeDepth--;
            Console.Error.WriteLine($"{new string(' ', Math.Min(s_probeDepth, 20) * 2)}PROBE leave {name}");
            return;
        }

        if (found && (target & ~1u) == 0x02000BC4u && Environment.GetEnvironmentVariable("MM3_BOOTRET") == "1")
        {
            var original = function;
            Console.Error.WriteLine("BOOTRET entered");
            original(ctx);
            Console.Error.WriteLine($"BOOTRET returned r14=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} unwinding={IsUnwinding}");
            return;
        }

        Backtrace.JumpLog(ctx, target, found);
        Backtrace.FilteredJumpLog(ctx, target, found);
        Backtrace.DumpMemoryOnce(ctx, target);
        if (found)
        {
            function(ctx);
        }
        else
        {
            // Experiment (MM3_SELFRET=1): a `bx lr` that targets its own link register and lands on a plain data
            // address is a return to the caller, not a jump to a new chain. Pushing an unwind frame here made every
            // frame above it bail out, which is exactly how ARM7's module-init chain died at FUN_037FC94C / FUN_037FCD2C
            // (lr == target, PC_REPORT §1025). Only skip when it is not a resumable continuation either.
            if (Environment.GetEnvironmentVariable("MM3_SELFRET") == "1"
                && (target & ~1u) == (ctx.R14 & ~1u)
                && IsEpilogue(target))
            {
                if (s_selfRetLog < 20)
                {
                    s_selfRetLog++;
                    Console.Error.WriteLine($"SELFRET target=0x{target & ~1u:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8}");
                }

                return;
            }

            if (Environment.GetEnvironmentVariable("MM3_UNWINDLOG") == "1")
                Console.Error.WriteLine($"PUSH 0x{target & ~1u:X8} depth {_unwindStack.Count + 1}");
            // A return to a call site whose frame was replaced by a tail jump: forward it to that
            // frame's link instead of re-entering the owner. The frame of the chain we are running
            // right now must not match: reaching its return address means the chain is over, and the
            // return has to be delivered to the caller (which the unwind path below does).
            for (int i = _frames.Count - 1; i >= 0; i--)
            {
                if (_frames[i].Id == _activeFrameId)
                {
                    continue;
                }

                if ((_frames[i].Ret & ~1u) == (target & ~1u))
                {
                    uint link = _frames[i].Link;

                    // Only forward when the chain really continues in code. A frame whose link is not inside any
                    // recompiled section (a stack or data address) came from a clobbered R14; forwarding there
                    // sends execution into data and kills the caller chain (MM3's notify path, PC_REPORT §97).
                    if (!IsCodeAddress(link))
                    {
                        Backtrace.LogForward(i, _frames[i], target);
                        _frames.RemoveAt(i);
                        continue;
                    }

                    Backtrace.LogForward(i, _frames[i], target);
                    _frames.RemoveAt(i);
                    IndirectJump(ctx, link);
                    return;
                }
            }

            if (Environment.GetEnvironmentVariable("MM3_LABELRESUME") == "1"
                && _resumeDepth < 64
                && CanResumeAt(target, out var resumeEntry, out var resumeOwner)
                && (!IsActivationLive(resumeOwner) || IsLabelTarget(target, resumeEntry)))
            {
                PendingResume = target & ~1u;
                if (Environment.GetEnvironmentVariable("MM3_RESUMELOG") == "1")
                {
                    Console.Error.WriteLine(
                        $"RESUME jump 0x{target & ~1u:X8} owner=0x{resumeEntry:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} depth={_resumeDepth}");
                }

                _resumeDepth++;
                try
                {
                    resumeOwner(ctx);
                }
                finally
                {
                    _resumeDepth--;
                }

                return;
            }
            if ((target & ~1u) < LowJumpLimit && Environment.GetEnvironmentVariable("MM3_LOWJUMP") == "1")
            {
                var trace = Environment.StackTrace.Split((char)10);
                Console.Error.WriteLine($"LOWJUMP 0x{target:X8} <- " + string.Join(" <- ", trace.Skip(3).Take(4).Select(t => t.Trim())));
                Backtrace.DumpLow(this, ctx, "LOWJUMP", target);
            }

            // Diagnostics (MM3_PUSHLOG=1): every unwind push, with the host caller, so the origin of a bogus target
            // (an epilogue re-entry vs a `bx lr` whose target differs from the saved return address) can be told apart
            // (PC_REPORT §902.2).
            if (s_pushLog)
            {
                Console.Error.WriteLine(
                    $"PUSHLOG target=0x{target & ~1u:X8} lr=0x{ctx.R14:X8} sp=0x{ctx.R13:X8} "
                    + $"depth={_unwindStack.Count + 1} frames={_frames.Count} host={HostCaller()}");
            }
            _unwindStack.Add(target & ~1u);
            _unwindTarget = target & ~1u;
            IsUnwinding = true;
        }
    }

    public void TailJump(RecompContext ctx, uint link, uint returnAddress)
    {
        // A veneer that tail-branches to the function it was called as (link == returnAddress, e.g. the Thumb->ARM
        // `ldr pc` stubs the SDK uses for every API) has no chain to follow. Pushing a frame for it would make a
        // later return to `returnAddress` forward to itself, which is what made the ARM7 spin through
        // `bl 0x037FE584` 14k times per second (PC_REPORT §97).
        if ((link & ~1u) == (returnAddress & ~1u))
        {
            return;
        }

        // The frame only describes the tail-call chain this call is following. It has to stay visible while
        // the chain runs (a nested return may forward to it) and must disappear the moment the chain ends,
        // otherwise a later return to the same address is mistaken for a return into this long-dead chain.
        var frame = new Frame(++_nextFrameId, link, returnAddress, ctx.R13);
        _frames.Add(frame);
        Backtrace.LogTailJump("push", frame.Id, link, returnAddress, ctx.R13);
        int outerActive = _activeFrameId;
        _activeFrameId = frame.Id;
        try
        {
            while (!IsUnwinding && (link & ~1u) != (returnAddress & ~1u))
            {
                uint target = link;
                link = ctx.R14;
                IndirectJump(ctx, target);
            }
        }
        finally
        {
            _activeFrameId = outerActive;
            for (int i = _frames.Count - 1; i >= 0; i--)
            {
                if (_frames[i].Id == frame.Id)
                {
                    _frames.RemoveAt(i);
                    Backtrace.LogTailJump("pop", frame.Id, link, returnAddress, ctx.R13);
                    break;
                }
            }
        }
    }

    /// <summary>True when the function has a live managed activation, i.e. re-entering it would double it.</summary>
    private static bool IsActivationLive(RecompFunc owner)
    {
        string name = owner.Method.Name;
        foreach (string line in Environment.StackTrace.Split((char)10))
        {
            if (line.Contains("RecompiledFuncs.", StringComparison.Ordinal)
                && line.Contains('.' + name + '(', StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static readonly bool s_pushLog = Environment.GetEnvironmentVariable("MM3_PUSHLOG") == "1";
    private static int s_pushLogCount;

    private static int s_failLog;
    private static int s_jumpSpy;
    private static readonly uint[] s_jumpRing = new uint[8];
    private static int s_jumpRingIndex;

    public bool TryResumeAt(uint address)
    {
        if (Environment.GetEnvironmentVariable("MM3_PCLOG") is { Length: > 0 } watchPc
            && uint.TryParse(watchPc, System.Globalization.NumberStyles.HexNumber, null, out uint wantPc)
            && (address & ~1u) == (wantPc & ~1u))
        {
            Console.Error.WriteLine($"PCLOG resume-at 0x{address & ~1u:X8} depth={_unwindStack.Count}");
        }

        if (Environment.GetEnvironmentVariable("MM3_UNWINDLOG") == "1")
            Console.Error.WriteLine($"TRY 0x{address & ~1u:X8} depth {_unwindStack.Count} top=0x{(_unwindStack.Count > 0 ? _unwindStack[^1] : 0u):X8} host={HostCaller()}");
        uint key = address & ~1u;
        // Experiment (MM3_TOPMATCH=1): only the top of the resume stack may satisfy a return. Searching the whole
        // stack let a deep entry match a call site it did not belong to, which silently corrupted the guest's return
        // order (PC_REPORT §1147). With top-only matching each frame consumes its own return site, exactly like a
        // real call stack.
        int idx = Environment.GetEnvironmentVariable("MM3_TOPMATCH") == "1"
            ? (_unwindStack.Count > 0 && _unwindStack[^1] == key ? _unwindStack.Count - 1 : -1)
            : _unwindStack.LastIndexOf(key);
        if (Environment.GetEnvironmentVariable("MM3_RESUMETAKELOG") == "1" && s_takeLog++ < 200)
        {
            // Print the CPU too: the two CPUs have separate Functions instances, so a "depth=1" log can be the
            // partner's stack rather than the one that was just filled (PC_REPORT §1142.10).
            Console.Error.WriteLine(
                $"RESUMETAKE {Processor} 0x{key:X8} found={idx >= 0} depth={_unwindStack.Count}");
        }

        if (idx >= 0) _unwindStack.RemoveAt(idx);
        if (idx >= 0 && _stickyUnwind.Contains(key))
        {
            // Sticky continuations stay available so a loop's next iteration can resume as well.
            _unwindStack.Add(key);
        }



        if (idx < 0 && (_unwindTarget & ~1u) != (address & ~1u))
        {
            // MM3_FAILRESUMEONLY=<hex> narrows the log to one address, so a specific call site can be inspected past
            // the 40-entry cap that otherwise stops logging (PC_REPORT §1095.3).
            string onlyPc = Environment.GetEnvironmentVariable("MM3_FAILRESUMEONLY") ?? string.Empty;
            bool onlyMatch = onlyPc.Length > 0
                && uint.TryParse(onlyPc, System.Globalization.NumberStyles.HexNumber, null, out uint only)
                && (address & ~1u) == (only & ~1u);
            if ((onlyMatch ? s_failLog < 4000 : s_failLog < 4000)
                && Environment.GetEnvironmentVariable("MM3_FAILRESUME") == "1"
                && (onlyPc.Length == 0 || onlyMatch))
            {
                s_failLog++;
                string stackStr = string.Join(",", System.Array.ConvertAll([.. _unwindStack], a => $"0x{a:X8}"));
                Console.Error.WriteLine($"FAILRESUME at=0x{address & ~1u:X8} target=0x{_unwindTarget & ~1u:X8} depth {_unwindStack.Count} stack=[{stackStr}]");
            }

            return false;
        }

        // Experiment (MM3_CLEARAFTER=1): a successful resume means the frame that asked for it is running again, so the
        // CPU is no longer unwinding. Keeping IsUnwinding true whenever the stack is non-empty makes every following
        // call site sit in "unwinding" state, and the first miss then tears the whole chain down (PC_REPORT §1147.5).
        // A successful resume means this frame is executing again, so the CPU is NOT unwinding. Deriving the flag
        // from stack depth kept it true forever whenever the stack held other pending sites, and every following
        // call site then sat in "unwinding" state (PC_REPORT §1151.6).
        if (Environment.GetEnvironmentVariable("MM3_NOFLAGDERIVE") == "1")
        {
            IsUnwinding = false;
        }
        else if (Environment.GetEnvironmentVariable("MM3_CLEARAFTER") == "1")
        {
            IsUnwinding = false;
        }
        else
        {
            IsUnwinding = _unwindStack.Count > 0;
            if (IsUnwinding && ++s_staleDepth < 20
                && Environment.GetEnvironmentVariable("MM3_STACKDEPTHSTALE") == "1")
            {
                Console.Error.WriteLine(
                    $"STALEDEPTH resume 0x{key:X8} re-derived unwinding from depth {_unwindStack.Count}");
            }
        }

        if (IsUnwinding) _unwindTarget = _unwindStack[^1];
        return true;
    }

    private readonly System.Collections.Generic.List<uint> _unwindStack = new();
    private readonly System.Collections.Generic.List<Frame> _frames = new();
    private readonly Dictionary<uint, HashSet<uint>> _resumeTargets = [];
    private readonly Dictionary<uint, uint[]> _labelTargets = [];
    private int _restarts;
    private static int s_idleIrqFailures;
    private int _nextFrameId;
    private int _activeFrameId;

    /// <summary>One outstanding tail-call frame: where the chain continues, where it must end, and its stack.</summary>
    internal readonly record struct Frame(int Id, uint Link, uint Ret, uint Sp);

    public void ThrowIfUnwinding()
    {
        if (IsUnwinding)
        {
            if (Environment.GetEnvironmentVariable("MM3_SOFTMISS") == "1")
            {
                Console.Error.WriteLine($"SOFTMISS drop 0x{_unwindTarget:X8}");
                _unwindStack.Clear();
                IsUnwinding = false;
                return;
            }
            throw new InvalidOperationException($"The game jumped to 0x{_unwindTarget:X8}, which is not a recompiled function or anywhere a call returns to.");
        }
    }

    public static Exception SwitchError(string function, uint address, uint target)
    {
        return new InvalidOperationException(
            $"The jump table dispatch at 0x{address:X8} in {function} went to 0x{target:X8}, which is not one of its cases.");
    }

    public static Exception JumpError(string function, uint address, uint target)
    {
        return new InvalidOperationException(
            $"The jump at 0x{address:X8} in {function} went to 0x{target:X8}, which the recompiled code can't follow.");
    }

    private void Load(int section, uint address)
    {
        foreach (var (offset, function) in _sections[section].Functions)
        {
            _map[address + offset] = function;
        }
    }

    /// <summary>The tail-jump frames currently outstanding (link, return address, stack pointer).</summary>
    internal IReadOnlyList<Frame> Frames => _frames;

    /// <summary>True when <paramref name="address"/> falls inside a section of recompiled code.</summary>
    public bool IsCodeAddress(uint address)
    {
        uint target = address & ~1u;
        if (_sections is null)
        {
            return false;
        }

        foreach (var section in _sections)
        {
            if (target >= section.Address && target < section.Address + section.Size)
            {
                return true;
            }
        }

        // Experiment (MM3_WIDECODE=1): the ARM7 firmware's static region (0x037F8000+) and the ROM-loaded ARM7 image
        // (0x02380000+) are not listed as sections, so jumps into them were classified as bad and the link register was
        // blanked to 0 (PC_REPORT §691).
        // Experiment (MM3_FWENTRY=1): the ARM7 image (0x02380000) legitimately calls the firmware entry at 0x037F8000
        // (Thumb 0x037F8001). Accept exactly that address (PC_REPORT §693).
        if (Environment.GetEnvironmentVariable("MM3_FWENTRY") == "1" && target == 0x037F8000u)
        {
            return true;
        }

        if (Environment.GetEnvironmentVariable("MM3_WIDECODE") == "1")
        {
            if (target >= 0x037F8000u && target < 0x03820000u) return true;
            if (target >= 0x02380000u && target < 0x023A0000u) return true;
            if (target >= 0x01FF8000u && target < 0x02120000u) return true;
        }

        return false;
    }

    /// <summary>A short human-readable description of a code address: function name plus offset.</summary>
    public string Describe(uint address)
    {
        uint target = address & ~1u;
        if (_sections is null)
        {
            return $"0x{target:X8}";
        }

        foreach (var section in _sections)
        {
            if (target < section.Address || target >= section.Address + section.Size)
            {
                continue;
            }

            uint delta = target - section.Address;
            (uint Offset, RecompFunc Function)? best = null;
            foreach (var entry in section.Functions)
            {
                if (entry.Offset <= delta && (best is null || entry.Offset > best.Value.Offset))
                {
                    best = entry;
                }
            }

            if (best is null)
            {
                return $"0x{target:X8} (section +0x{delta:X})";
            }

            uint entryAddress = section.Address + best.Value.Offset;
            uint extra = delta - best.Value.Offset;
            string name = best.Value.Function.Method.Name;
            return extra == 0 ? $"0x{entryAddress:X8} {name}" : $"0x{entryAddress:X8} {name}+0x{extra:X}";
        }

        return $"0x{target:X8} (not code)";
    }

    private bool TryLookup(uint address, [MaybeNullWhen(false)] out RecompFunc function) => _map.TryGetValue(address & ~1u, out function);
}
