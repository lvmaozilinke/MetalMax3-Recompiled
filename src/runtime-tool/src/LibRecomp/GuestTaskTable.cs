using NTRModern;

namespace LibRecomp;

/// <summary>
/// Per-guest-task context snapshot, keyed by the guest OS thread block address (0x0380xxxx / 0x0211xxxx).
///
/// Why a separate table: the port's concurrency unit is the host thread, but the guest's is the OS task block.
/// Several guest blocks can map to one host activation (measured 2026-11-23), so a host-thread-keyed map cannot
/// distinguish tasks. The guest's authoritative state (+0x64) and ready-list links (+0x68) remain in guest RAM;
/// this table caches a snapshot at switch points so a host-thread hand-off can restore the right context.
///
/// Design constraints (PC_REPORT §1067, PROGRESS_2026-11-22 fiber conclusion):
/// - Never use a host thread id as the guest task identity.
/// - Do not build a parallel state machine: cached state/sleep are read-only mirrors of guest RAM.
/// - Do not use fibers (CLR stack-scanning makes SwitchToFiber between managed frames crash).
///
/// Stage 1 (MM3_TASKDUMP): bookkeeping + observability only. No scheduling behaviour changes.
/// </summary>
internal sealed class GuestTaskTable(CPU cpu)
{
    internal sealed class Entry
    {
        public required uint Block;

        // Guest CPU snapshot at the last switch point. RecompContext already owns the canonical register set
        // (including banked registers); these fields are a plain copy for hand-off.
        public uint PC;
        public uint CPSR;
        public uint[] Registers = new uint[15]; // R0..R14

        /// <summary>Per-task recompiler control-flow snapshot (Functions.SaveFlowState result, opaque here).</summary>
        public object? Flow;

        /// <summary>STACKCHAIN-style continuation addresses captured for this task, if enabled.</summary>
        public System.Collections.Generic.List<uint> ReturnChain = [];

        /// <summary>
        /// Explicit guest execution-frame stack (stage 3). Optional: only created when a task is driven by the
        /// explicit-continuation model. Registers stay in RecompContext; this stack only tracks guest call frames.
        /// </summary>
        public GuestExecutionStack? ExecutionStack;

        // Read-only mirrors of the guest-authoritative fields in guest RAM.
        public uint CachedState;
        public uint CachedSleep;
        public uint CachedQueueNext;

        public bool HasContext;
    }

    private readonly System.Collections.Generic.Dictionary<uint, Entry> _byBlock = [];

    private static int s_dumpCount;

    /// <summary>Ensure an entry exists and refresh its read-only mirrors from guest RAM.</summary>
    public Entry Note(uint block)
    {
        if (block == 0)
        {
            return null!;
        }

        if (!_byBlock.TryGetValue(block, out var entry))
        {
            entry = new Entry { Block = block };
            _byBlock.Add(block, entry);
        }

        RefreshMirrors(entry);
        return entry;
    }

    private void RefreshMirrors(Entry entry)
    {
        try
        {
            entry.CachedState = cpu.Peek32(entry.Block + 0x64u);
            entry.CachedSleep = cpu.Peek32(entry.Block + 0x78u);
            entry.CachedQueueNext = cpu.Peek32(entry.Block + 0x68u);
        }
        catch (System.NotSupportedException)
        {
            // Block not mapped yet; mirrors stay at their previous values.
        }
    }

    /// <summary>Capture a full register snapshot for a task at a switch point.</summary>
    public void Save(uint block, RecompContext ctx, object? flow)
    {
        var entry = Note(block);
        if (entry is null)
        {
            return;
        }

        entry.PC = ctx.R14 & ~1u;
        entry.CPSR = ctx.CPSR;
        entry.Registers[0] = ctx.R0; entry.Registers[1] = ctx.R1; entry.Registers[2] = ctx.R2;
        entry.Registers[3] = ctx.R3; entry.Registers[4] = ctx.R4; entry.Registers[5] = ctx.R5;
        entry.Registers[6] = ctx.R6; entry.Registers[7] = ctx.R7; entry.Registers[8] = ctx.R8;
        entry.Registers[9] = ctx.R9; entry.Registers[10] = ctx.R10; entry.Registers[11] = ctx.R11;
        entry.Registers[12] = ctx.R12; entry.Registers[13] = ctx.R13; entry.Registers[14] = ctx.R14;
        entry.Flow = flow;
        entry.HasContext = true;
        RefreshMirrors(entry);
    }

    public bool TryGet(uint block, out Entry entry) => _byBlock.TryGetValue(block, out entry!);

    /// <summary>Save a task's recompiler control-flow state (unwind stack + per-task shadow call chain).</summary>
    public void SaveFlow(uint block, object flow)
    {
        var entry = Note(block);
        if (entry is not null)
        {
            entry.Flow = flow;
        }
    }

    /// <summary>Restore a task's saved flow into the shared recompiler, if it has one.</summary>
    public bool TryRestoreFlow(uint block, Functions functions)
    {
        if (block != 0 && _byBlock.TryGetValue(block, out var entry) && entry.Flow is Functions.FlowState flow)
        {
            functions.RestoreFlowState(flow);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Diagnose where a task's resume context can be obtained: either our snapshot (task was switched out via
    /// SaveContext) or the guest's OSThread context block (task never ran / was created but not yet switched out).
    /// PC_REPORT §1067: OSThread+0x38 points to the context block; saved PC is at context+0x40, SP at +0x38.
    /// Stage 2 diagnostic only - reports the plan, does not apply it.
    /// </summary>
    public string RestorePlan(uint block)
    {
        if (block == 0)
        {
            return "block=0";
        }

        string source;
        uint pc = 0, sp = 0;
        if (_byBlock.TryGetValue(block, out var entry) && entry.HasContext)
        {
            source = "snapshot";
            pc = entry.PC;
            sp = entry.Registers[13];
        }
        else
        {
            source = "guest-ctx";
            try
            {
                uint osThread = block;
                uint contextPtr = cpu.Peek32(osThread + 0x38u);
                if (contextPtr is >= 0x02000000u and < 0x04000000u)
                {
                    sp = cpu.Peek32(contextPtr + 0x38u);
                    pc = cpu.Peek32(contextPtr + 0x40u);
                    source = $"guest-ctx@{contextPtr:X8}";
                }
            }
            catch (System.NotSupportedException)
            {
                source = "unmapped";
            }
        }

        return $"block=0x{block:X8} source={source} pc=0x{pc:X8} sp=0x{sp:X8}";
    }

    public void Clear() => _byBlock.Clear();

    /// <summary>Diagnostic dump (MM3_TASKDUMP). Lists every known block, its guest-authoritative state mirrors,
    /// whether a context snapshot exists, and the cached resume PC.</summary>
    public string Dump()
    {
        var text = new System.Text.StringBuilder();
        text.Append($"TASKTABLE cpu={cpu.Processor} tasks={_byBlock.Count}:");
        foreach (var entry in _byBlock.Values)
        {
            text.Append($"\n  block=0x{entry.Block:X8} state=0x{entry.CachedState:X8} sleep=0x{entry.CachedSleep:X8} " +
                $"next=0x{entry.CachedQueueNext:X8} ctx={(entry.HasContext ? $"pc=0x{entry.PC:X8}" : "none")} " +
                $"chain={entry.ReturnChain.Count}");
        }
        return text.ToString();
    }

    public static bool DumpEnabled => Environment.GetEnvironmentVariable("MM3_TASKDUMP") == "1";
    public static bool Enabled => Environment.GetEnvironmentVariable("MM3_TASKTABLE") == "1";
}
