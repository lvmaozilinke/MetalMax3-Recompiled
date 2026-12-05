namespace NTRModern;

/// <summary>
/// Debug-only write watch: <c>MM3_WATCH=&lt;hex address&gt;[,&lt;hex length&gt;][,max]</c> logs every write that lands in
/// the range with the CPU and the PC that made it.  Used to answer "who is supposed to set this flag?".
/// </summary>
public static class MemoryWatch
{
    private static readonly string Range = Environment.GetEnvironmentVariable("MM3_WATCH") ?? string.Empty;
    private static readonly long Start = Parse(Range.Split(',', StringSplitOptions.TrimEntries)[0], 0);
    private static readonly long Length = Range.Split(',', StringSplitOptions.TrimEntries) is { Length: > 1 } parts
        ? Parse(parts[1], 0x10)
        : 0x10;
    private static readonly int Limit = Range.Split(',', StringSplitOptions.TrimEntries) is { Length: > 2 } parts3
        ? (int)Parse(parts3[2], 200)
        : 200;

    private static int _count;

    public static bool Active => Range.Length != 0;

    public static void Write(Processor processor, uint address, int size, uint value)
    {
        if (!Active || _count >= Limit)
        {
            return;
        }

        if (address + (uint)size <= Start || address >= Start + Length)
        {
            return;
        }

        _count++;
        Console.Error.WriteLine(
            $"WATCH {processor} {(size == 4 ? "W" : size == 2 ? "H" : "B")} {address:X8} = {value:X8} " +
            $"pc={(processor == Processor.ARM9 ? DebugState.LastARM9Address : DebugState.LastARM7Address):X8}");

        if (s_watchStack)
        {
            foreach (string line in Environment.StackTrace.Split((char)10))
            {
                if (line.Contains("RecompiledFuncs.", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("        via " + line.Trim());
                }
            }
        }
    }

    private static readonly bool s_watchStack = Environment.GetEnvironmentVariable("MM3_WATCH_STACK") == "1";

    private static long Parse(string text, long fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        text = text.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        return long.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out long value) ? value : fallback;
    }

    private static readonly string ReadRange = Environment.GetEnvironmentVariable("MM3_WATCH_RD") ?? string.Empty;
    private static readonly long ReadStart = Parse(ReadRange.Split(',', StringSplitOptions.TrimEntries)[0], 0);
    private static readonly long ReadLength = ReadRange.Split(',', StringSplitOptions.TrimEntries) is { Length: > 1 } readParts
        ? Parse(readParts[1], 0x10)
        : 0x10;
    private static readonly int ReadLimit = ReadRange.Split(',', StringSplitOptions.TrimEntries) is { Length: > 2 } readParts3
        ? (int)Parse(readParts3[2], 40)
        : 40;
    private static int _readCount;

    public static bool ReadActive => ReadRange.Length != 0;

    /// <summary>Same as <see cref="Write"/>, for reads: who is looking at this word?</summary>
    public static void Read(Processor processor, uint address, int size, uint value)
    {
        if (!ReadActive || _readCount >= ReadLimit)
        {
            return;
        }

        if (address + (uint)size <= ReadStart || address >= ReadStart + ReadLength)
        {
            return;
        }

        _readCount++;
        Console.Error.WriteLine(
            $"WATCHR {processor} {(size == 4 ? "W" : size == 2 ? "H" : "B")} {address:X8} = {value:X8} " +
            $"pc={(processor == Processor.ARM9 ? DebugState.LastARM9Address : DebugState.LastARM7Address):X8}");

        if (Environment.GetEnvironmentVariable("MM3_WATCH_STACK") == "1")
        {
            foreach (string line in Environment.StackTrace.Split((char)10))
            {
                if (line.Contains("RecompiledFuncs.", StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("        via " + line.Trim());
                }
            }
        }
    }

    /// <summary>Lab-only (A1.276): count write sites that land in the LCD/palette/VRAM windows, keyed by PC.
    /// This is the "reachable display path" census: it answers "which function actually writes pixels" without
    /// depending on any assumption about which chain should run.</summary>
    public static readonly System.Collections.Generic.Dictionary<uint,long> LcdAccessCounters = new();

    public static readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<uint,long>>
        LcdAccessByWindow = new();

    public static void RecordLcdAccess(uint targetAddress, uint pc)
    {
        bool inWindow = (targetAddress >= 0x04000000u && targetAddress < 0x04000070u)
            || (targetAddress >= 0x05000000u && targetAddress < 0x05000800u)
            || (targetAddress >= 0x06000000u && targetAddress < 0x07000000u);
        if (!inWindow)
        {
            return;
        }

        string window = targetAddress < 0x04000070u ? "io"
            : targetAddress < 0x05000800u ? "pal"
            : "vram";

        if (window == "pal")
        {
            RecordPaletteContext(targetAddress, pc);
        }

        lock (LcdAccessCounters)
        {
            LcdAccessCounters[pc & ~1u] = LcdAccessCounters.GetValueOrDefault(pc & ~1u) + 1;
            if (!LcdAccessByWindow.TryGetValue(window, out var dict))
            {
                dict = new();
                LcdAccessByWindow[window] = dict;
            }

            dict[pc & ~1u] = dict.GetValueOrDefault(pc & ~1u) + 1;
        }
    }

    /// <summary>Lab-only (A1.279): for every write into the palette window, capture the display registers
    /// that decide whether those colours can ever be shown: MASTER_BRIGHT (brighten/darken),
    /// DISPCNT (layer enables + forced blank), and BG0..3CNT (tile/map bases, colour depth, size).
    /// This answers "were the palette colours written while the screen could show them" by measurement.</summary>
    public static readonly System.Collections.Generic.Dictionary<string,long> PaletteWriteContext = new();

    public static readonly System.Collections.Generic.Dictionary<uint,long> PaletteWriteByOffset = new();

    private static void RecordPaletteContext(uint targetAddress, uint pc)
    {
        ushort bright = Engine2D.A.RegisterAt(0x6Cu);
        ushort dispcnt = Engine2D.A.RegisterAt(0x00u);
        ushort bg0 = Engine2D.A.RegisterAt(0x08u);
        ushort bg1 = Engine2D.A.RegisterAt(0x0Au);
        ushort bg2 = Engine2D.A.RegisterAt(0x0Cu);
        ushort bg3 = Engine2D.A.RegisterAt(0x0Eu);

        // Bucket by the brightness MODE (bits 14-15) so "written while brightening" is directly countable.
        string brightBucket = (bright >> 14) switch
        {
            0 => $"m0_f{bright & 0x1F:X2}",
            1 => $"m1_f{bright & 0x1F:X2}",
            2 => $"m2_f{bright & 0x1F:X2}",
            _ => "reserved",
        };

        string layers = $"bg0={((dispcnt >> 8) & 1)} bg1={((dispcnt >> 9) & 1)} "
            + $"bg2={((dispcnt >> 10) & 1)} bg3={((dispcnt >> 11) & 1)} obj={((dispcnt >> 12) & 1)} "
            + $"fb={((dispcnt >> 7) & 1)} mode={dispcnt & 7}";

        string key = $"bright=0x{bright:X4}({brightBucket}) dispcnt=0x{dispcnt:X4}({layers}) "
            + $"bg0cnt=0x{bg0:X4} bg1cnt=0x{bg1:X4} bg2cnt=0x{bg2:X4} bg3cnt=0x{bg3:X4}";

        lock (PaletteWriteContext)
        {
            PaletteWriteContext[key] = PaletteWriteContext.GetValueOrDefault(key) + 1;
            uint off = targetAddress - 0x05000000u;
            PaletteWriteByOffset[off] = PaletteWriteByOffset.GetValueOrDefault(off) + 1;
        }
    }

    /// <summary>Lab-only (A1.283): the complete MASTER_BRIGHT (0x0400006C) write series, with cycle, value and
    /// PC. This decides whether the white frame is a fade-in that never completes, or a value repeatedly reset.</summary>
    public static readonly System.Collections.Generic.List<string> BrightSeries = new();

    public static readonly System.Collections.Generic.Dictionary<uint,long> BrightWriteByPc = new();

    /// <summary>Lab-only (A1.317): reports writes landing in the 0x02100D84 table region.</summary>
    public static Action<uint, uint, uint>? TableWriteSink;

    public static void NoteTableWrite(uint address, uint value, uint pc) => TableWriteSink?.Invoke(address, value, pc);

    public static void RecordBrightWrite(uint targetAddress, uint pc, uint value)
    {
        lock (BrightSeries)
        {
            BrightWriteByPc[pc & ~1u] = BrightWriteByPc.GetValueOrDefault(pc & ~1u) + 1;
            if (BrightSeries.Count < 600)
            {
                long cyc = 0;
                try { cyc = SystemClock.CyclesOf(Processor.ARM9); } catch { }
                BrightSeries.Add($"{cyc},{value & 0xFFFF:X4},0x{pc:X8},chain={DebugState.Arm9Chain(6)}");
            }
        }
    }

    /// <summary>Lab-only (A1.322): the complete BLDCNT (0x04000050) write series. Measured behaviour is that
    /// the restore path writes 0x0037 yet the register reads back 0x00B7, so either a later write re-arms it or
    /// the write is transformed. Recording values with PCs and cycles decides which.</summary>
    public static readonly System.Collections.Generic.List<string> BldcntSeries = new();

    public static readonly System.Collections.Generic.Dictionary<uint,long> BldcntByPc = new();

    public static void RecordBldcntWrite(uint address, uint value, uint pc)
    {
        lock (BldcntSeries)
        {
            BldcntByPc[pc & ~1u] = BldcntByPc.GetValueOrDefault(pc & ~1u) + 1;
            if (BldcntSeries.Count < 400)
            {
                long cyc = 0;
                try { cyc = SystemClock.CyclesOf(Processor.ARM9); } catch { }
                BldcntSeries.Add($"{cyc},{value & 0xFFFF:X4},0x{pc:X8}");
            }
        }
    }
}
