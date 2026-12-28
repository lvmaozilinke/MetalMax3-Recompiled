using System.Buffers.Binary;
namespace MetalMax3.Experimental;

internal static class ScrapService
{
    internal static int Id(ReadOnlySpan<byte> slot) => BinaryPrimitives.ReadUInt16LittleEndian(slot);
    internal static bool Ordinary(int id) => id is >= 678 and <= 687;
    internal static int Weight(ReadOnlySpan<byte> slot) => Id(slot) == 0 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(slot[18..]);
    private static void SetWeight(Span<byte> slot, int amount) => BinaryPrimitives.WriteUInt16LittleEndian(slot[18..], checked((ushort)amount));

    // The menu validates each slot against its own vehicle capacity.
    internal static bool TryTransfer(Span<byte> source, Span<byte> target, int amount)
    {
        if (source.Length != 20 || target.Length != 20 || source.Overlaps(target) || !Ordinary(Id(source))) return false;
        int remaining = Weight(source) - amount;
        int next = Weight(target) + amount;
        if (amount is < 1 or > 9999 || remaining < 0 || next > 9999) return false;
        if (Id(target) == 0) source.CopyTo(target);
        else if (!Ordinary(Id(target)) || Weight(target) == 0) return false;
        SetWeight(target, next);
        if (remaining == 0) source.Clear();
        else SetWeight(source, remaining);
        return true;
    }
}
