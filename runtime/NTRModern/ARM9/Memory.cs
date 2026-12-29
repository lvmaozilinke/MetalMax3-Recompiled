using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NTRModern.ARM9;

/// <summary>
/// <c>Memory</c> is how you read and write memory the way the ARM9 sees it. Keep in mind that Read and Write cost
/// cycles just like the game's own reads and writes do, so in your own code you'll usually want
/// <see cref="Peek{T}"/> and <see cref="Poke{T}"/> instead, they don't cost anything.
/// </summary>
public static class Memory
{
    private const int PaletteSize = 0x800;
    private const int OAMSize = 0x800;
    private const uint EngineBOffset = 0x400;
    private const long TCMCycles = 1;
    private const long CacheHitCycles = 1;
    private const long MainMemoryLineFillCycles = 23 * SystemClock.BusCycle;
    private const long BIOSLineFillCycles = 11 * SystemClock.BusCycle;
    private const uint BIOSLogoStart = 0xFFFF0020;
    private const int BIOSLogoSize = 0x9C;
    private const uint ExtendedRAMBase = 0x01F00000;
    private const uint ExtendedRAMSize = 0x40000;

    internal static readonly byte[] Palettes = new byte[PaletteSize];
    internal static readonly byte[] OAM = new byte[OAMSize];
    internal static readonly byte[] BIOSLogo = new byte[BIOSLogoSize];
    private static readonly byte[] ExtendedRAM = new byte[ExtendedRAMSize];

    private static readonly byte[] PoweredOffPalette = new byte[4];
    private static readonly byte[] UnmappedVRAM = new byte[4];

    private static readonly long[] HalfwordCycles = CreateCycles(mainMemory: 18, fast: 8, video: 8);
    private static readonly long[] WordCycles = CreateCycles(mainMemory: 20, fast: 8, video: 10);
    private static readonly long[] SequentialSavings = CreateCycles(mainMemory: 16, fast: 6, video: 6);
    private static readonly long[] ARMFetchCycles = CreateCycles(mainMemory: 18, fast: 8, video: 10);
    private static readonly long[] ThumbFetchCycles = CreateCycles(mainMemory: 9, fast: 4, video: 5);

    /// <summary>Reads memory the same way the game does, so it costs cycles just like the game's own reads.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Read32(uint address)
    {
        if (FastTiming)
        {
            uint aligned = address & ~3u;
            uint dtcmOff = aligned - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMReadSize)
            {
                Scheduler.Cycles += TCMCycles;
                return Unsafe.ReadUnaligned<uint>(ref CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)]);
            }

            if ((aligned >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                return Unsafe.ReadUnaligned<uint>(ref MainMemory.Data[aligned & MainMemory.Mask]);
            }
        }

        return Read32Slow(address);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint Read32Slow(uint address) => Read32(address, isCPU: true);

    /// <inheritdoc cref="Read32(uint)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Read16(uint address)
    {
        address = VehiclePassengerHooks.TranslateArmorAddress(address);
        if (FastTiming)
        {
            uint aligned = address & ~1u;
            uint dtcmOff = aligned - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMReadSize)
            {
                Scheduler.Cycles += TCMCycles;
                return Unsafe.ReadUnaligned<ushort>(ref CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)]);
            }

            if ((aligned >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                return Unsafe.ReadUnaligned<ushort>(ref MainMemory.Data[aligned & MainMemory.Mask]);
            }
        }

        return Read16Slow(address);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ushort Read16Slow(uint address) => Read16(address, isCPU: true);

    /// <inheritdoc cref="Read32(uint)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Read8(uint address)
    {
        if ((address >> 24) == 0x02 && ReadWatchCallback is null && !IsInITCM(address, isWrite: false) && !IsInDTCM(address, isWrite: false))
        {
            Scheduler.Cycles += CP15.IsDataCachable(address)
                ? (CP15.DataCache.Load(address, CP15.IsRoundRobin) ? CacheHitCycles : MainMemoryLineFillCycles)
                : 18;
            return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask));
        }

        CheckReadWatch('b', address, 1);
        if (FastTiming)
        {
            uint dtcmOff = address - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMReadSize)
            {
                Scheduler.Cycles += TCMCycles;
                return CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)];
            }

            if ((address >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                return MainMemory.Data[address & MainMemory.Mask];
            }
        }

        return Read8Slow(address);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte Read8Slow(uint address)
    {
        ref byte memory = ref Locate(address, isWrite: false, isCPU: true, size: 1, out long cycles);
        Scheduler.Cycles += ReadCycles(address, isCPU: true, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read8(Processor.ARM9, address) : IO.Read8(address);
        }

        return memory;
    }

    /// <summary>Writes memory the same way the game does, so it costs cycles just like the game's own writes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write32(uint address, uint value)
    {
        if (FastTiming)
        {
            uint aligned = address & ~3u;
            uint dtcmOff = aligned - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMWriteSize)
            {
                Scheduler.Cycles += TCMCycles;
                Unsafe.WriteUnaligned(ref CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)], value);
                return;
            }

            if ((aligned >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                Unsafe.WriteUnaligned(ref MainMemory.Data[aligned & MainMemory.Mask], value);
                return;
            }
        }

        Write32Slow(address, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Write32Slow(uint address, uint value) => Write32(address, value, isCPU: true);

    /// <inheritdoc cref="Write32(uint, uint)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write16(uint address, ushort value)
    {
        address = VehiclePassengerHooks.TranslateArmorAddress(address);
        if (FastTiming)
        {
            uint aligned = address & ~1u;
            uint dtcmOff = aligned - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMWriteSize)
            {
                Scheduler.Cycles += TCMCycles;
                Unsafe.WriteUnaligned(ref CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)], value);
                return;
            }

            if ((aligned >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                Unsafe.WriteUnaligned(ref MainMemory.Data[aligned & MainMemory.Mask], value);
                return;
            }
        }

        Write16Slow(address, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Write16Slow(uint address, ushort value) => Write16(address, value, isCPU: true);

    /// <inheritdoc cref="Write32(uint, uint)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Write8(uint address, byte value)
    {
        if ((address >> 24) == 0x02 && WatchCallback is null && !IsInITCM(address, isWrite: true) && !IsInDTCM(address, isWrite: true))
        {
            Scheduler.Cycles += CP15.IsWriteBack(address) && CP15.DataCache.Contains(address)
                ? CacheHitCycles
                : 18;
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask)) = value;
            return;
        }

        CheckWatch('B', address, value, 1);
        if (FastTiming)
        {
            uint dtcmOff = address - CP15.DTCMBase;
            if (dtcmOff < CP15.DTCMWriteSize)
            {
                Scheduler.Cycles += TCMCycles;
                CP15.DTCM[dtcmOff & (CP15.DTCMSize - 1)] = value;
                return;
            }

            if ((address >> 24) == 0x02)
            {
                Scheduler.Cycles += CacheHitCycles;
                MainMemory.Data[address & MainMemory.Mask] = value;
                return;
            }
        }

        Write8Slow(address, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Write8Slow(uint address, byte value)
    {
        ref byte memory = ref Locate(address, isWrite: true, isCPU: true, size: 1, out long cycles);
        Scheduler.Cycles += WriteCycles(address, isCPU: true, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            IO.Write8(address, value);
        }
        else if (address >> 24 is not (0x05 or 0x06 or 0x07))
        {
            memory = value;
        }
    }

    /// <summary>
    /// Fast bulk MainRAM copy for ITCM memcpy patches. Returns false if any safety condition
    /// (alignment/region/watchpoint/TCM overlap/forward overlap) is not satisfied.
    /// </summary>
    public static bool TryFastCopyMainRam(uint src, uint dst, uint len)
    {
        if (len < 16u || WatchCallback is not null || ReadWatchCallback is not null)
        {
            return false;
        }

        if ((src >> 24) != 0x02 || (dst >> 24) != 0x02)
        {
            return false;
        }

        uint srcEnd = src + len;
        uint dstEnd = dst + len;
        if (srcEnd < src || dstEnd < dst || ((srcEnd - 1u) >> 24) != 0x02 || ((dstEnd - 1u) >> 24) != 0x02)
        {
            return false;
        }

        uint srcOff = src & MainMemory.Mask;
        uint dstOff = dst & MainMemory.Mask;
        if (srcOff + len > (uint)MainMemory.Data.Length || dstOff + len > (uint)MainMemory.Data.Length)
        {
            return false;
        }

        if (src < CP15.ITCMReadEnd || dst < CP15.ITCMWriteEnd)
        {
            return false;
        }

        ulong dtcmEnd = (ulong)CP15.DTCMBase + CP15.DTCMSize;
        if ((src < dtcmEnd && srcEnd > CP15.DTCMBase) || (dst < dtcmEnd && dstEnd > CP15.DTCMBase))
        {
            return false;
        }

        if (dstOff > srcOff && dstOff < srcOff + len)
        {
            return false;
        }

        MainMemory.Data.AsSpan((int)srcOff, (int)len).CopyTo(MainMemory.Data.AsSpan((int)dstOff, (int)len));
        Scheduler.Cycles += (long)(len >> 1);
        return true;
    }

    /// <summary>Fast bulk MainRAM fill for ITCM memset patches.</summary>
    public static bool TryFastFillMainRam(uint dst, byte value, uint len)
    {
        if (len < 16u || WatchCallback is not null || (dst >> 24) != 0x02)
        {
            return false;
        }

        uint dstEnd = dst + len;
        if (dstEnd < dst || ((dstEnd - 1u) >> 24) != 0x02)
        {
            return false;
        }

        uint dstOff = dst & MainMemory.Mask;
        if (dstOff + len > (uint)MainMemory.Data.Length)
        {
            return false;
        }

        if (dst < CP15.ITCMWriteEnd)
        {
            return false;
        }

        ulong dtcmEnd = (ulong)CP15.DTCMBase + CP15.DTCMSize;
        if (dst < dtcmEnd && dstEnd > CP15.DTCMBase)
        {
            return false;
        }

        MainMemory.Data.AsSpan((int)dstOff, (int)len).Fill(value);
        Scheduler.Cycles += (long)(len >> 2);
        return true;
    }

    /// <summary>Fast bulk send from MainRAM to GXFIFO (0x04000400) for ITCM FUN_01FF97FC (MI_CpuSend32).</summary>
    public static bool TryFastSendGxFifo(uint src, uint len)
    {
        if (len < 4u || (len & 3u) != 0u || ReadWatchCallback is not null || WatchCallback is not null)
        {
            return false;
        }

        if ((src >> 24) != 0x02 || (src & 3u) != 0u)
        {
            return false;
        }

        uint srcEnd = src + len;
        if (srcEnd < src || ((srcEnd - 1u) >> 24) != 0x02)
        {
            return false;
        }

        if (src < CP15.ITCMReadEnd)
        {
            return false;
        }

        ulong dtcmEnd = (ulong)CP15.DTCMBase + CP15.DTCMSize;
        if (src < dtcmEnd && srcEnd > CP15.DTCMBase)
        {
            return false;
        }

        uint srcOff = src & MainMemory.Mask;
        if (srcOff + len > (uint)MainMemory.Data.Length)
        {
            return false;
        }

        uint count = len >> 2;
        ref byte srcBase = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)srcOff);
        for (uint i = 0; i < count; i++)
        {
            uint w = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcBase, (nint)(i * 4u)));
            GeometryEngine.Write(0x400u, w, uint.MaxValue);
        }

        Scheduler.Cycles += (long)count * 4L;
        return true;
    }

    /// <summary>
    /// Returns a struct straight from main RAM or the TCMs, without costing any cycles. Please note that it throws if
    /// the struct doesn't fit inside one of them.
    /// </summary>
    /// <example>
    /// <code>
    /// // The game keeps a pointer here, so follow it to the struct behind it
    /// uint dungeon = Memory.Peek&lt;uint&gt;(0x02353538);
    /// var camera = Memory.Peek&lt;Camera&gt;(dungeon + 0x1A21C);
    /// </code>
    /// </example>
    public static ref readonly T Peek<T>(uint address)
        where T : unmanaged
    {
        return ref MemoryMarshal.AsRef<T>(RAM(address, Unsafe.SizeOf<T>(), isWrite: false));
    }

    /// <summary>
    /// Same as <see cref="Peek{T}"/>, but you get the struct itself, so you can change it in place. This doesn't cost
    /// any cycles either, and it throws the same way.
    /// </summary>
    /// <example>
    /// <code>
    /// // Change a number that the game keeps in main RAM
    /// Memory.Poke&lt;int&gt;(0x02100000) = 99999;
    /// </code>
    /// </example>
    public static ref T Poke<T>(uint address)
        where T : unmanaged
    {
        return ref MemoryMarshal.AsRef<T>(RAM(address, Unsafe.SizeOf<T>(), isWrite: true));
    }

    /// <summary>
    /// 若给定地址区间完全落在 Main RAM 且不与 DTCM 阴影重叠、不跨越 4MB 镜像边界，则返回只读 32-bit Span。
    /// </summary>
    internal static bool TryGetMainRamReadOnlySpan(uint address, int wordCount, out ReadOnlySpan<uint> words)
    {
        if (wordCount <= 0 || (address & 3u) != 0 || (address >> 24) != 0x02)
        {
            words = default;
            return false;
        }

        int offset = (int)(address & MainMemory.Mask);
        int byteLen = wordCount * 4;
        if ((uint)offset + (uint)byteLen > (uint)MainMemory.Data.Length)
        {
            words = default;
            return false;
        }

        if (CP15.DTCMReadSize > 0)
        {
            ulong endAddr = (ulong)address + (ulong)byteLen;
            ulong dtcmStart = CP15.DTCMBase;
            ulong dtcmEnd = dtcmStart + CP15.DTCMReadSize;
            if (address < dtcmEnd && endAddr > dtcmStart)
            {
                words = default;
                return false;
            }
        }

        words = MemoryMarshal.Cast<byte, uint>(MainMemory.Data.AsSpan(offset, byteLen));
        return true;
    }

    /// <summary>
    /// Inspect mapped VRAM without charging guest cycles. The span ends at the page boundary
    /// and is empty for unmapped addresses. Do not retain it across bank remaps.
    /// </summary>
    public static ReadOnlySpan<byte> PeekVramPage(uint address)
    {
        if (address >> 24 != 0x06 || !VRAM.TryLocateARM9(address, out int offset)) return [];
        return VRAM.Data.AsSpan(offset, VRAM.PageSize - (offset % VRAM.PageSize));
    }

    internal static uint Peek32(uint address)
    {
        ref byte memory = ref Locate(address & ~3u, isWrite: false, isCPU: true, size: 4, out _);
        return Unsafe.IsNullRef(ref memory) ? throw new InvalidOperationException($"0x{address:X8} is I/O or the GBA slot, not memory.") : Unsafe.ReadUnaligned<uint>(ref memory);
    }

    internal static uint ReadBus32(uint address) => Read32(address, isCPU: false);

    internal static ushort ReadBus16(uint address) => Read16(address, isCPU: false);

    internal static void WriteBus32(uint address, uint value) => Write32(address, value, isCPU: false);

    internal static void WriteBus16(uint address, ushort value) => Write16(address, value, isCPU: false);

    internal static void Reset()
    {
        EnemyHealth.Clear();
        Array.Clear(Palettes);
        Array.Clear(OAM);
    }

    internal static long JumpCycles(uint target, bool isThumb)
    {
        return FetchCycles(target, 1, isThumb && (target & 2) == 0) + FetchCycles(target + (isThumb ? 2u : 4u), 1, isThumb);
    }

    /// <summary>
    /// 快速时间模型：跳过指令缓存/CP15 的精确模拟，只按区域查表计费。
    /// </summary>
    public static bool FastTiming = ReadFastTimingDefault();

    private static bool ReadFastTimingDefault()
    {
        string? raw = Environment.GetEnvironmentVariable("MM3_FAST_TIMING");
        if (raw == "1")
        {
            return true;
        }

        if (raw == "0")
        {
            return false;
        }

        return OperatingSystem.IsAndroid();
    }

    /// <summary>快速取指计费：只有 ITCM 与区域表两种情况。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static long FetchCyclesFast(uint address, int opcodes, bool isThumb)
    {
        if (address < CP15.ITCMWriteEnd)
        {
            return TCMCycles * opcodes;
        }

        long cycles = (isThumb ? ThumbFetchCycles : ARMFetchCycles)[address >> 24];
        return opcodes * (cycles != 0 ? cycles : 1);
    }

    /// <summary>快速连续访问折扣：只查区域表，不查 CP15 的 TCM/缓存状态。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static long SequentialSavingFast(uint address, bool isWrite) => SequentialSavings[address >> 24];

    /// <summary>快速读访问计费：只查区域表。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    internal static long ReadWordCyclesFast(uint address) => WordCycles[(address & ~3u) >> 24];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long FetchCycles(uint address, int opcodes, bool isThumb)
    {
        if (address >= CP15.ITCMWriteEnd && CP15.IsCodeCachable(address))
        {
            long first = CP15.InstructionCache.Load(address, CP15.IsRoundRobin) ? CacheHitCycles : LineFillCycles(address);
            return first + ((opcodes - 1) * CacheHitCycles);
        }

        return opcodes * BusFetchCycles(address, isThumb ? ThumbFetchCycles : ARMFetchCycles);
    }

    internal static long ReadWordCycles(uint address)
    {
        Locate(address & ~3u, isWrite: false, isCPU: true, size: 4, out long cycles);
        return ReadCycles(address, isCPU: true, cycles);
    }

    internal static long SequentialSaving(uint address, bool isWrite)
    {
        bool isCached = isWrite ? CP15.IsWriteBack(address) : CP15.IsDataCachable(address);
        return IsInITCM(address, isWrite) || IsInDTCM(address, isWrite) || isCached ? 0 : SequentialBusSaving(address);
    }

    internal static long SequentialBusSaving(uint address) => SequentialSavings[address >> 24];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Read32(uint address, bool isCPU)
    {
        address &= ~3u;
        if ((address >> 24) == 0x02 && ReadWatchCallback is null && (!isCPU || (!IsInITCM(address, isWrite: false) && !IsInDTCM(address, isWrite: false))))
        {
            Scheduler.Cycles += (!isCPU || !CP15.IsDataCachable(address))
                ? 20
                : (CP15.DataCache.Load(address, CP15.IsRoundRobin) ? CacheHitCycles : MainMemoryLineFillCycles);
            return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask)));
        }

        CheckReadWatch('w', address, 4);
        ref byte memory = ref Locate(address, isWrite: false, isCPU, size: 4, out long cycles);
        Scheduler.Cycles += ReadCycles(address, isCPU, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read32(Processor.ARM9, address) : IO.Read32(address);
        }

        return Unsafe.ReadUnaligned<uint>(ref memory);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort Read16(uint address, bool isCPU)
    {
        address &= ~1u;
        if ((address >> 24) == 0x02 && ReadWatchCallback is null && (!isCPU || (!IsInITCM(address, isWrite: false) && !IsInDTCM(address, isWrite: false))))
        {
            Scheduler.Cycles += (!isCPU || !CP15.IsDataCachable(address))
                ? 18
                : (CP15.DataCache.Load(address, CP15.IsRoundRobin) ? CacheHitCycles : MainMemoryLineFillCycles);
            return Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask)));
        }

        CheckReadWatch('h', address, 2);
        ref byte memory = ref Locate(address, isWrite: false, isCPU, size: 2, out long cycles);
        Scheduler.Cycles += ReadCycles(address, isCPU, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            return GBASlot.IsROM(address) ? GBASlot.Read16(Processor.ARM9, address) : IO.Read16(address);
        }

        return Unsafe.ReadUnaligned<ushort>(ref memory);
    }

    /// <summary>临时诊断：Observe writes overlapping [WatchStart, WatchEnd)。</summary>
    public static uint WatchStart;
    public static uint WatchEnd;
    public static Action<char, uint, uint, uint>? WatchCallback;
    public static Action<char, uint, uint, uint>? ReadWatchCallback;

    private static void CheckReadWatch(char kind, uint address, uint size)
    {
        var cb = ReadWatchCallback;
        if (cb is not null && address + size > WatchStart && address < WatchEnd)
        {
            cb(kind, address, 0, size);
        }
    }

    private static void CheckWatch(char kind, uint address, uint value, uint size)
    {
        var cb = WatchCallback;
        if (cb is not null && address + size > WatchStart && address < WatchEnd)
        {
            cb(kind, address, value, size);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write32(uint address, uint value, bool isCPU)
    {
        address &= ~3u;
        if ((address >> 24) == 0x02 && WatchCallback is null && (!isCPU || (!IsInITCM(address, isWrite: true) && !IsInDTCM(address, isWrite: true))))
        {
            Scheduler.Cycles += (!isCPU || !CP15.IsWriteBack(address))
                ? 20
                : (CP15.DataCache.Contains(address) ? CacheHitCycles : 20);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask)), value);
            return;
        }

        CheckWatch('W', address, value, 4);
        ref byte memory = ref Locate(address, isWrite: true, isCPU, size: 4, out long cycles);
        Scheduler.Cycles += WriteCycles(address, isCPU, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            IO.Write32(address, value);
        }
        else
        {
            Unsafe.WriteUnaligned(ref memory, value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write16(uint address, ushort value, bool isCPU)
    {
        address &= ~1u;
        if ((address >> 24) == 0x02 && WatchCallback is null && (!isCPU || (!IsInITCM(address, isWrite: true) && !IsInDTCM(address, isWrite: true))))
        {
            Scheduler.Cycles += (!isCPU || !CP15.IsWriteBack(address))
                ? 18
                : (CP15.DataCache.Contains(address) ? CacheHitCycles : 18);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(MainMemory.Data), (nint)(address & MainMemory.Mask)), value);
            return;
        }

        CheckWatch('H', address, value, 2);
        ref byte memory = ref Locate(address, isWrite: true, isCPU, size: 2, out long cycles);
        Scheduler.Cycles += WriteCycles(address, isCPU, cycles);
        if (Unsafe.IsNullRef(ref memory))
        {
            IO.Write16(address, value);
        }
        else
        {
            Unsafe.WriteUnaligned(ref memory, value);
        }
    }

    private static long BusFetchCycles(uint address, long[] regionCycles)
    {
        if (address < CP15.ITCMWriteEnd)
        {
            return TCMCycles;
        }

        long cycles = regionCycles[address >> 24];
        return cycles != 0 ? cycles : throw new NotSupportedException($"The ARM9 jumped to 0x{address:X8}, which has no code.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadCycles(uint address, bool isCPU, long busCycles)
    {
        if (FastTiming || !isCPU || IsInITCM(address, isWrite: false) || IsInDTCM(address, isWrite: false) || !CP15.IsDataCachable(address))
        {
            return busCycles;
        }

        return CP15.DataCache.Load(address, CP15.IsRoundRobin) ? CacheHitCycles : LineFillCycles(address);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long WriteCycles(uint address, bool isCPU, long busCycles)
    {
        if (FastTiming || !isCPU || IsInITCM(address, isWrite: true) || IsInDTCM(address, isWrite: true) || !CP15.IsWriteBack(address))
        {
            return busCycles;
        }

        return CP15.DataCache.Contains(address) ? CacheHitCycles : busCycles;
    }

    private static long LineFillCycles(uint address) => (address >> 24) switch
    {
        0x02 => MainMemoryLineFillCycles,
        0xFF => BIOSLineFillCycles,
        _ => throw new NotSupportedException($"The ARM9 cached 0x{address:X8}, which isn't supported."),
    };

    private static Span<byte> RAM(uint address, int size, bool isWrite)
    {
        var span = address switch
        {
            _ when address - ExtendedRAMBase < ExtendedRAMSize => ExtendedRAM.AsSpan((int)(address - ExtendedRAMBase)),
            _ when IsInITCM(address, isWrite) => CP15.ITCM.AsSpan((int)(address & (CP15.ITCMSize - 1))),
            _ when IsInDTCM(address, isWrite) => CP15.DTCM.AsSpan((int)((address - CP15.DTCMBase) & (CP15.DTCMSize - 1))),
            _ when address >> 24 == 0x02 => MainMemory.Data.AsSpan((int)(address & MainMemory.Mask)),
            _ => [],
        };

        return span.Length >= size ? span[..size] : throw new ArgumentOutOfRangeException(nameof(address), $"0x{address:X8} is not in RAM.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInITCM(uint address, bool isWrite) => address < (isWrite ? CP15.ITCMWriteEnd : CP15.ITCMReadEnd);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInDTCM(uint address, bool isWrite) => address - CP15.DTCMBase < (isWrite ? CP15.DTCMWriteSize : CP15.DTCMReadSize);

    private static ref byte Locate(uint address, bool isWrite, bool isCPU, int size, out long cycles)
    {
        if (address - ExtendedRAMBase < ExtendedRAMSize)
        {
            cycles = MainMemoryLineFillCycles;
            return ref ExtendedRAM[address - ExtendedRAMBase];
        }

        if (isCPU && IsInITCM(address, isWrite))
        {
            cycles = TCMCycles;
            return ref CP15.ITCM[address & (CP15.ITCMSize - 1)];
        }

        if (isCPU && IsInDTCM(address, isWrite))
        {
            cycles = TCMCycles;
            return ref CP15.DTCM[(address - CP15.DTCMBase) & (CP15.DTCMSize - 1)];
        }

        cycles = GBASlot.IsROM(address) ? GBASlot.Cycles(Processor.ARM9, size) : (size == 4 ? WordCycles : HalfwordCycles)[address >> 24];
        switch (address >> 24)
        {
            case 0x02:
                return ref MainMemory.Data[address & MainMemory.Mask];
            case 0x03:
                if (SharedWRAM.TryMapARM9(address, out int offset))
                {
                    return ref SharedWRAM.Data[offset];
                }

                throw new NotSupportedException($"The ARM9 accessed shared WRAM at 0x{address:X8} while none of it was given to the ARM9.");
            case 0x04:
                return ref Unsafe.NullRef<byte>();
            case 0x05 when !IO.IsEnginePowered((address & EngineBOffset) != 0):
                Array.Clear(PoweredOffPalette);
                return ref PoweredOffPalette[0];
            case 0x05:
                return ref VideoMemory(Palettes, VideoFrame.PalettesKilobyte, (int)(address & (PaletteSize - 1)), isWrite);
            case 0x06:
                if (VRAM.TryLocateARM9(address, out int vramOffset))
                {
                    return ref VideoMemory(VRAM.Data, 0, vramOffset, isWrite);
                }

                Array.Clear(UnmappedVRAM);
                return ref UnmappedVRAM[0];
            case 0x07 when !IO.IsEnginePowered((address & EngineBOffset) != 0):
                throw new NotSupportedException($"The ARM9 accessed OAM at 0x{address:X8} with its 2D engine off.");
            case 0x07:
                return ref VideoMemory(OAM, VideoFrame.OAMKilobyte, (int)(address & (OAMSize - 1)), isWrite);
            case 0x08 or 0x09 when !isWrite:
                return ref Unsafe.NullRef<byte>();
            case 0xFF when !isWrite && address - BIOSLogoStart < BIOSLogoSize:
                return ref BIOSLogo[address - BIOSLogoStart];
            default:
                throw new NotSupportedException($"The ARM9 accessed 0x{address:X8}, which isn't supported.");
        }
    }

    private static ref byte VideoMemory(byte[] memory, int firstKilobyte, int offset, bool isWrite)
    {
        if (isWrite)
        {
            Video.BeforeVideoMemoryWrite(firstKilobyte + (offset / VideoFrame.KilobyteSize));
        }

        return ref memory[offset];
    }

    private static long[] CreateCycles(long mainMemory, long fast, long video)
    {
        long[] cycles = new long[256];
        cycles[0x02] = mainMemory;
        cycles[0x03] = cycles[0x04] = cycles[0x07] = cycles[0xFF] = fast;
        cycles[0x05] = cycles[0x06] = video;
        return cycles;
    }
}
