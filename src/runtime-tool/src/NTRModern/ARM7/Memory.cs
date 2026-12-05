using System.Runtime.CompilerServices;

namespace NTRModern.ARM7;

/// <summary>
/// <c>Memory</c> is how you read and write memory the way the ARM7 sees it. Keep in mind that Read and Write cost
/// cycles just like the game's own reads and writes do.
/// </summary>
public static class Memory
{
    private const int WRAMSize = 0x10000;
    private const uint WRAMStart = 0x03800000;
    private const uint BIOSSize = 0x4000;

    internal static readonly byte[] WRAM = new byte[WRAMSize];

    private static readonly byte[] ProtectedBIOS = new byte[4];

    private static readonly long[] HalfwordCycles = CreateCycles(mainMemory: 18, fast: 2);
    private static readonly long[] WordCycles = CreateCycles(mainMemory: 20, fast: 2);
    private static readonly long[] SequentialSavings = CreateCycles(mainMemory: 16, fast: 0);
    private static readonly long[] ARMJumpCycles = CreateCycles(mainMemory: 18 + 4, fast: 2 + 2);
    private static readonly long[] ThumbJumpCycles = CreateCycles(mainMemory: 16 + 2, fast: 2 + 2);

    /// <summary>Reads memory the same way the game does, so it costs cycles just like the game's own reads.</summary>
    public static uint Read32(uint address)
    {
        if (MemoryWatch.ReadActive)
        {
            MemoryWatch.Read(Processor.ARM7, address, 4, TryPeek32(address));
        }

        address &= ~3u;
        ref byte memory = ref Locate(address, isWrite: false, size: 4, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read32(Processor.ARM7, address) : Wifi.Contains(address) ? Wifi.Read32(address) : IO.Read32(address);
        }

        return Unsafe.ReadUnaligned<uint>(ref memory);
    }

    /// <inheritdoc cref="Read32"/>
    public static ushort Read16(uint address)
    {
        if (MemoryWatch.ReadActive)
        {
            MemoryWatch.Read(Processor.ARM7, address, 2, TryPeek32(address) & 0xFFFF);
        }

        address &= ~1u;
        ref byte memory = ref Locate(address, isWrite: false, size: 2, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read16(Processor.ARM7, address) : Wifi.Contains(address) ? Wifi.Read16(address) : IO.Read16(address);
        }

        return Unsafe.ReadUnaligned<ushort>(ref memory);
    }

    /// <inheritdoc cref="Read32"/>
    public static byte Read8(uint address)
    {
        ref byte memory = ref Locate(address, isWrite: false, size: 1, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read8(Processor.ARM7, address) : Wifi.Contains(address) ? Wifi.Read8(address) : IO.Read8(address);
        }

        return memory;
    }

    /// <summary>Writes memory the same way the game does, so it costs cycles just like the game's own writes.</summary>

    // --- debug: watch the ARM7 heap table at 0x02FFFDA0 (index-8 base lives at +0x20) ------
    private static int s_watchHits;
    private static int s_modHits;
    private static int s_shWrites;

    private static void WatchTable(uint address, uint size, uint value)
    {
        if (address >= 0x03000000u && address < 0x03008000u)
        {
            if (s_shWrites < 12)
            {
                s_shWrites++;
                Console.Error.WriteLine($"ARM7SHW {address:X8} size {size} value {value:X8} at pc {DebugState.LastARM7Address:X8}");
            }
            return;
        }
        if (address >= 0x027E0000u && address < 0x027F7000u)
        {
            if (s_modHits < 8)
            {
                s_modHits++;
                Console.Error.WriteLine($"ARM7MOD write {address:X8} size {size} value {value:X8} at pc {DebugState.LastARM7Address:X8}");
            }
            return;
        }
        if (address < 0x02FFFDA0u || address >= 0x02FFFF00u) return;
        if (s_watchHits >= 64) return;
        s_watchHits++;
        Console.Error.WriteLine($"ARM7WRITE {address:X8} size {size} value {value:X8} at pc {DebugState.LastARM7Address:X8}");
    }

    public static void Write32(uint address, uint value)
    {
        MemoryWatch.Write(Processor.ARM7, address, 4, value);
        address &= ~3u;
        WatchTable(address, 4, value);
        ref byte memory = ref Locate(address, isWrite: true, size: 4, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory) && Wifi.Contains(address))
        {
            Wifi.Write32(address, value);
        }
        else if (Unsafe.IsNullRef(ref memory))
        {
            IO.Write32(address, value);
        }
        else
        {
            Unsafe.WriteUnaligned(ref memory, value);
        }
    }

    /// <inheritdoc cref="Write32"/>
    public static void Write16(uint address, ushort value)
    {
        MemoryWatch.Write(Processor.ARM7, address, 2, value);
        address &= ~1u;
        WatchTable(address, 2, value);
        ref byte memory = ref Locate(address, isWrite: true, size: 2, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory) && Wifi.Contains(address))
        {
            Wifi.Write16(address, value);
        }
        else if (Unsafe.IsNullRef(ref memory))
        {
            IO.Write16(address, value);
        }
        else
        {
            Unsafe.WriteUnaligned(ref memory, value);
        }
    }

    /// <inheritdoc cref="Write32"/>
    public static void Write8(uint address, byte value)
    {
        MemoryWatch.Write(Processor.ARM7, address, 1, value);
        WatchTable(address, 1, value);
        ref byte memory = ref Locate(address, isWrite: true, size: 1, out long cycles);
        Scheduler.Cycles += cycles;
        if (Unsafe.IsNullRef(ref memory) && !Wifi.Contains(address))
        {
            IO.Write8(address, value);
        }
        else if (!Unsafe.IsNullRef(ref memory))
        {
            memory = value;
        }
    }

    internal static uint Peek32(uint address)
    {
        ref byte memory = ref Locate(address & ~3u, isWrite: false, size: 4, out _);
        if (Unsafe.IsNullRef(ref memory))
        {
            if (Environment.GetEnvironmentVariable("MM3_MEMSTACK") == "1")
            {
                Console.Error.WriteLine($"MEMSTACK ARM7 address=0x{address:X8}");
                foreach (string line in Environment.StackTrace.Split((char)10).Where(l => l.Contains("RecompiledFuncs.")).Take(6))
                {
                    Console.Error.WriteLine("    at " + line.Trim());
                }
            }

            throw new InvalidOperationException($"0x{address:X8} is I/O or the GBA slot, not memory.");
        }

        return Unsafe.ReadUnaligned<uint>(ref memory);
    }

    internal static void Reset() => Array.Clear(WRAM);

    internal static long JumpCycles(uint target, bool isThumb)
    {
        long cycles = (isThumb ? ThumbJumpCycles : ARMJumpCycles)[target >> 24];
        // Guest-thread tokens (see LibRecomp.Threads) live in a reserved, unmapped range: the "jump" is a thread
        // resume, handled by ReturnFromException, so only its timing matters here.
        // Accept resume tokens in both the old low range and the high one (PC_REPORT §984.7), so a switch hands the
        // loop a resolvable value instead of failing the fetch.
        if ((target & ~3u) is >= 0x0F000000u and < 0x0F010000u or >= 0xEE000000u and < 0xEE010000u)
        {
            return 4;
        }

        return cycles != 0 ? cycles : throw new NotSupportedException($"The ARM7 jumped to 0x{target:X8}, which has no code.");
    }

    internal static long SequentialSaving(uint address) => SequentialSavings[address >> 24];

    private static readonly byte[] Scratch = new byte[8];
    private static readonly bool s_openBus = Environment.GetEnvironmentVariable("MM3_OPENBUS") == "1";

    private static ref byte Locate(uint address, bool isWrite, int size, out long cycles)
    {
        cycles = GBASlot.IsROM(address) ? GBASlot.Cycles(Processor.ARM7, size)
            : Wifi.Contains(address) ? Wifi.Cycles(address, size)
            : (size == 4 ? WordCycles : HalfwordCycles)[address >> 24];
        switch (address >> 24)
        {
            case 0x00 when address < BIOSSize:
                Array.Fill(ProtectedBIOS, byte.MaxValue);
                return ref ProtectedBIOS[0];
            case 0x02 when address >= 0x02400000u && s_openBus:
                // Beyond the 4 MiB main RAM nothing responds. Aliasing it onto low memory (the default) invents data;
                // reads should see open bus and writes should vanish (PC_REPORT §615).
                return ref Scratch[0];
            case 0x02:
                return ref MainMemory.Data[address & MainMemory.Mask];
            case 0x03 when address < WRAMStart && SharedWRAM.TryMapARM7(address, out int offset):
                return ref SharedWRAM.Data[offset];
            case 0x03:
                return ref WRAM[address & (WRAMSize - 1)];
            case 0x04 when Wifi.Contains(address) && !IO.IsWifiPowered:
                throw new NotSupportedException($"The ARM7 accessed wifi at 0x{address:X8} with wifi power off.");
            case 0x04 when address < Wifi.RegionEnd:
            case 0x08 or 0x09 when !isWrite:
                return ref Unsafe.NullRef<byte>();
            case 0x08 or 0x09:
                // Writing to the unmapped 0x08xxxxxx region is a no-op on hardware (no device responds). Discard the
                // bytes instead of failing the run, so a guest that writes through a sentinel pointer keeps going.
                return ref Scratch[0];
            default:
                {
                    // No device responds to this region: on hardware the write simply has no effect. Discarding it keeps
                    // a guest that writes through a sentinel/invalid pointer running (the game does this during boot).
                    if (isWrite)
                    {
                        return ref Scratch[0];
                    }

                    var trace = Environment.StackTrace.Split((char)10);
                    var frames = string.Join(" <- ", trace.Skip(3).Take(4).Select(t => t.Trim()));
                    throw new NotSupportedException($"The ARM7 accessed 0x{address:X8}, which isn't supported (last address 0x{DebugState.LastARM7Address:X8}). Via: {frames}");
                }
        }
    }

    private static long[] CreateCycles(long mainMemory, long fast)
    {
        long[] cycles = new long[256];
        cycles[0x02] = mainMemory;
        cycles[0x00] = cycles[0x03] = cycles[0x04] = fast;
        return cycles;
    }

    /// <summary>Like <see cref="Peek32"/> but tolerates I/O addresses (used by the debug read watch).</summary>
    private static uint TryPeek32(uint address)
    {
        if (address < 0x04000000u || address >= 0x05000000u)
        {
            return Peek32(address);
        }

        try
        {
            return IO.Read32(address);
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
