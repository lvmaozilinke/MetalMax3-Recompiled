namespace NTRModern;

/// <summary>Ring buffer of the most recently executed guest addresses, for crash diagnostics.</summary>
public static class RecentAddresses
{
    private const int Capacity = 64;
    private static readonly uint[][] Rings = [new uint[Capacity], new uint[Capacity]];
    private static readonly int[] Positions = new int[2];

    public static void Record(Processor processor, uint address)
    {
        int index = (int)processor;
        Rings[index][Positions[index] % Capacity] = address;
        Positions[index]++;
    }

    /// <summary>The most recent addresses, oldest first.</summary>
    public static uint[] Recent(Processor processor, int count)
    {
        int index = (int)processor;
        var result = new List<uint>(count);
        for (int offset = count; offset >= 1; offset--)
        {
            if (Positions[index] < offset) continue;
            result.Add(Rings[index][(Positions[index] - offset) % Capacity]);
        }

        return result.ToArray();
    }
}
