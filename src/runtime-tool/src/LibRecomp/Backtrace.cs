using System.Diagnostics;
using System.Text;
using NTRModern;

namespace LibRecomp;

/// <summary>
/// Debug-only backtrace for recompiled code. It combines the three things that can be known at an arbitrary
/// transfer point: the managed call frames (real nesting for every direct <c>bl</c>, which the recompiler turns
/// into a C# call), the runtime's outstanding tail-jump frames, and a scan of the emulated stack for words that
/// land inside recompiled code (the game's own saved return addresses, which survive tail jumps).
/// </summary>
/// <remarks>
/// All of it is off unless <c>MM3_BT=1</c> is set. Triggers are <c>MM3_BT_R0=&lt;hex&gt;</c> (dump when R0 has that
/// value at a transfer), <c>MM3_BT_TARGET=&lt;hex&gt;</c> (dump when the transfer target is that address),
/// <c>MM3_BT_LOW=1</c> (dump on every transfer below <c>0x1000</c>) and <c>MM3_BT_MAX=&lt;n&gt;</c> (how many dumps
/// to print, default 5).
/// </remarks>
internal static class Backtrace
{
    private static readonly bool s_enabled = Environment.GetEnvironmentVariable("MM3_BT") == "1";
    private static readonly bool s_low = Environment.GetEnvironmentVariable("MM3_BT_LOW") == "1";
    private static readonly uint? s_r0 = ParseHex("MM3_BT_R0");
    private static readonly uint? s_target = ParseHex("MM3_BT_TARGET");
    private static readonly int s_max = ParseInt("MM3_BT_MAX", 5);
    private static int s_printed;
    private static readonly StringBuilder s_builder = new();
    private static readonly List<string> s_managed = [];
    private static readonly List<string> s_stack = [];

    public static bool IsEnabled => s_enabled;

    public static bool ShouldDump(RecompContext ctx, uint target)
    {
        if (!s_enabled || s_printed >= s_max)
        {
            return false;
        }

        if (s_r0 is uint r0 && ctx.R0 == r0)
        {
            return true;
        }

        if (s_target is uint wanted && (target & ~1u) == (wanted & ~1u))
        {
            return true;
        }

        return s_low && (target & ~1u) < 0x1000;
    }

    public static void Dump(Functions functions, RecompContext ctx, string tag, uint target)
    {
        if (!s_enabled)
        {
            return;
        }

        s_printed++;
        s_builder.Clear();
        s_builder.AppendLine($"==== BT #{s_printed} {tag} target=0x{target:X8} ({functions.Describe(target)}) cpu={ctx.Processor}");
        s_builder.AppendLine($"     r0={ctx.R0:X8} r1={ctx.R1:X8} r2={ctx.R2:X8} r3={ctx.R3:X8} r4={ctx.R4:X8}");
        s_builder.AppendLine($"     r5={ctx.R5:X8} r6={ctx.R6:X8} r7={ctx.R7:X8} r8={ctx.R8:X8} r9={ctx.R9:X8}");
        s_builder.AppendLine($"     r10={ctx.R10:X8} r11={ctx.R11:X8} r12={ctx.R12:X8} sp={ctx.R13:X8} lr={ctx.R14:X8} cpsr={ctx.CPSR:X8}");

        s_managed.Clear();
        var trace = new StackTrace(1, fNeedFileInfo: true);
        for (int i = 0; i < trace.FrameCount; i++)
        {
            var frame = trace.GetFrame(i);
            var method = frame?.GetMethod();
            if (method is null)
            {
                continue;
            }

            string type = method.DeclaringType?.Name ?? "?";
            string file = frame!.GetFileName() is { } path ? Path.GetFileName(path) : "?";
            s_managed.Add($"     #{s_managed.Count,-2} {type}.{method.Name} ({file}:{frame.GetFileLineNumber()})");
        }

        s_builder.AppendLine("  managed stack (innermost first):");
        if (s_managed.Count == 0)
        {
            s_builder.AppendLine("     (none)");
        }

        foreach (string line in s_managed)
        {
            s_builder.AppendLine(line);
        }

        s_builder.AppendLine("  tail-jump frames (oldest first):");
        if (functions.Frames.Count == 0)
        {
            s_builder.AppendLine("     (none)");
        }
        else if (functions.Frames.Count > 16)
        {
            s_builder.AppendLine($"     ({functions.Frames.Count} frames, newest 16 shown)");
        }

        for (int i = 0; i < functions.Frames.Count && i < 16; i++)
        {
            var frame = functions.Frames[i];
            s_builder.AppendLine($"     [{i}] link=0x{frame.Link:X8} ({functions.Describe(frame.Link)}) ret=0x{frame.Ret:X8} sp=0x{frame.Sp:X8}");
        }

        s_builder.AppendLine("  emulated stack (words that point into recompiled code):");
        s_stack.Clear();
        uint baseAddress = ctx.R13;
        for (uint offset = 0; offset < 0x600; offset += 4)
        {
            uint address = baseAddress + offset;
            uint value;
            try
            {
                value = ctx.Processor == Processor.ARM9 ? CPU.ARM9.Peek32(address) : CPU.ARM7.Peek32(address);
            }
            catch
            {
                break;
            }

            if (functions.IsCodeAddress(value))
            {
                s_stack.Add($"     sp+0x{offset:X3} = 0x{value:X8}  {functions.Describe(value)}");
            }
        }

        if (s_stack.Count == 0)
        {
            s_builder.AppendLine("     (none)");
        }

        foreach (string line in s_stack)
        {
            s_builder.AppendLine(line);
        }

        Console.Error.Write(s_builder.ToString());
        Console.Error.Flush();
    }

    public static void DumpLow(Functions functions, RecompContext ctx, string tag, uint target)
    {
        if (s_enabled)
        {
            Dump(functions, ctx, tag, target);
        }
    }

    private static readonly bool s_jumpLog = Environment.GetEnvironmentVariable("MM3_JLOG") == "1";
    private static readonly uint? s_jumpLogStart = ParseHex("MM3_JLOG_START");
    private static readonly int s_jumpLogMax = ParseInt("MM3_JLOG_MAX", 400);
    private static bool s_jumpLogActive;
    private static int s_jumpLogCount;

    /// <summary>One line per indirect transfer, armed by the first transfer to <c>MM3_JLOG_START</c>.</summary>
    public static void JumpLog(RecompContext ctx, uint target, bool found)
    {
        if (!s_jumpLog)
        {
            return;
        }

        if (!s_jumpLogActive)
        {
            if (s_jumpLogStart is not uint start || (target & ~1u) != (start & ~1u))
            {
                return;
            }

            s_jumpLogActive = true;
        }

        if (s_jumpLogCount++ >= s_jumpLogMax)
        {
            return;
        }

        Console.Error.WriteLine(
            $"J{s_jumpLogCount,3} -> {target:X8} {(found ? "code" : "----")} sp={ctx.R13:X8} lr={ctx.R14:X8} r0={ctx.R0:X8}");
    }

    private static readonly bool s_filterLog = Environment.GetEnvironmentVariable("MM3_JLOG_TARGETS") is not null;
    private static readonly HashSet<uint> s_filterTargets = ParseHexSet("MM3_JLOG_TARGETS");
    private static readonly bool s_showCaller = Environment.GetEnvironmentVariable("MM3_JLOG_CALLER") == "1";
    private static int s_filterCount;

    /// <summary>Sparse trace: only transfers whose target is listed in <c>MM3_JLOG_TARGETS</c>, one line each.</summary>
    public static void FilteredJumpLog(RecompContext ctx, uint target, bool found)
    {
        if (!s_filterLog || s_filterCount >= 400)
        {
            return;
        }

        uint aligned = target & ~1u;
        if (!s_filterTargets.Contains(aligned))
        {
            return;
        }

        s_filterCount++;
        string caller = s_showCaller ? " from=" + InnermostCaller() : null!;
        Console.Error.WriteLine(
            $"T{s_filterCount,3} -> {target:X8} {(found ? "code" : "----")} sp={ctx.R13:X8} lr={ctx.R14:X8} r0={ctx.R0:X8} r1={ctx.R1:X8}{caller}");
    }

    /// <summary>The innermost recompiled function on the managed stack, i.e. who is making the transfer.</summary>
    private static string InnermostCaller()
    {
        foreach (string line in Environment.StackTrace.Split((char)10))
        {
            if (line.Contains("RecompiledFuncs.", StringComparison.Ordinal))
            {
                return line.Trim();
            }
        }

        return "?";
    }

    private static HashSet<uint> ParseHexSet(string name)
    {
        var set = new HashSet<uint>();
        foreach (string part in (Environment.GetEnvironmentVariable(name) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string text = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;
            if (uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out uint value))
            {
                set.Add(value & ~1u);
            }
        }

        return set;
    }

    /// <summary>Reports a return-forwarding match so a transfer log shows where the frame came from.</summary>
    public static void LogForward(int index, Functions.Frame frame, uint target)
    {
        if (s_jumpLog)
        {
            Console.Error.WriteLine(
                $"   FWD frame[{index}] ret={frame.Ret:X8} link={frame.Link:X8} sp={frame.Sp:X8} for target={target:X8}");
        }
    }

    /// <summary>Reports tail-jump frames being pushed and retired.</summary>
    public static void LogTailJump(string what, int frameId, uint link, uint ret, uint sp)
    {
        if (s_jumpLog)
        {
            Console.Error.WriteLine($"   TAIL {what} id={frameId} link={link:X8} ret={ret:X8} sp={sp:X8}");
        }
    }

    private static readonly uint? s_dumpNow = ParseHex("MM3_DUMP_NOW");
    private static readonly uint? s_dumpAddress = ParseHex("MM3_DUMP_AT");
    private static readonly int s_dumpLength = ParseInt("MM3_DUMP_LEN", 64);
    private static bool s_dumped;

    /// <summary>Dumps memory once: either at <c>MM3_DUMP_NOW</c> on the first transfer, or at a matching target.</summary>
    public static void DumpMemoryOnce(RecompContext ctx, uint target)
    {
        uint wanted;
        if (s_dumpNow is uint now)
        {
            wanted = now;
        }
        else if (s_dumpAddress is uint at)
        {
            if ((target & ~1u) != (at & ~1u))
            {
                return;
            }

            wanted = at;
        }
        else
        {
            return;
        }

        if (s_dumped)
        {
            return;
        }

        s_dumped = true;
        uint aligned = wanted & ~3u;
        var text = new StringBuilder();
        text.AppendLine($"MEM at 0x{aligned:X8} ({s_dumpLength} bytes):");
        for (int row = 0; row < s_dumpLength; row += 16)
        {
            var bytes = new StringBuilder();
            var words = new StringBuilder();
            for (int i = 0; i < 16 && row + i < s_dumpLength; i += 4)
            {
                uint address = aligned + (uint)(row + i);
                uint value = ctx.Processor == Processor.ARM9 ? CPU.ARM9.Peek32(address) : CPU.ARM7.Peek32(address);
                words.Append($"{value:X8} ");
            }

            text.AppendLine($"  +0x{row:X3}: {words}");
        }

        Console.Error.Write(text.ToString());
    }

    private static uint? ParseHex(string name)
    {
        string? text = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out uint value) ? value : null;
    }

    private static int ParseInt(string name, int fallback)
    {
        string? text = Environment.GetEnvironmentVariable(name);
        return int.TryParse(text, out int value) && value > 0 ? value : fallback;
    }
}
