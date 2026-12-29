using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NTRModern.ARM9;

internal sealed class Cache
{
    private const int Ways = 4;
    private const int IndexShift = 30;
    private const int LineShift = 5;
    private const uint LineMask = (1u << LineShift) - 1;
    private const uint Invalid = 1;

    private readonly uint[] _lines;
    private readonly byte[] _nextWays;
    private readonly uint _setMask;

    public Cache(int size)
    {
        int sets = size / (Ways << LineShift);
        _lines = new uint[sets * Ways];
        _nextWays = new byte[sets];
        _setMask = (uint)sets - 1;
        Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Load(uint address, bool isRoundRobin)
    {
        if (Contains(address))
        {
            return true;
        }

        if (!isRoundRobin)
        {
            throw new NotSupportedException("Pseudo-random cache replacement isn't supported.");
        }

        int set = SetOf(address);
        int replaced = _nextWays[set];
        _nextWays[set] = (byte)((replaced + 1) % Ways);
        _lines[(set << 2) + replaced] = address & ~LineMask;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(uint address)
    {
        uint line = address & ~LineMask;
        int first = SetOf(address) << 2;
        ref uint slot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_lines), first);
        return slot == line
            || Unsafe.Add(ref slot, 1) == line
            || Unsafe.Add(ref slot, 2) == line
            || Unsafe.Add(ref slot, 3) == line;
    }

    public void Invalidate(uint address)
    {
        uint line = address & ~LineMask;
        int first = SetOf(address) * Ways;
        for (int way = 0; way < Ways; way++)
        {
            if (_lines[first + way] == line)
            {
                _lines[first + way] = Invalid;
            }
        }
    }

    public void InvalidateAt(uint setAndIndex)
    {
        int way = (int)(setAndIndex >> IndexShift);
        _lines[(SetOf(setAndIndex) * Ways) + way] = Invalid;
    }

    public void InvalidateAll() => Array.Fill(_lines, Invalid);

    public (uint[] Lines, byte[] NextWays) Save() => ([.. _lines], [.. _nextWays]);

    public void Restore((uint[] Lines, byte[] NextWays) saved)
    {
        saved.Lines.CopyTo(_lines, 0);
        saved.NextWays.CopyTo(_nextWays, 0);
    }

    public void Reset()
    {
        InvalidateAll();
        Array.Clear(_nextWays);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int SetOf(uint address) => (int)((address >> LineShift) & _setMask);
}
