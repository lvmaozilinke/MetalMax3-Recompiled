namespace NTRModern;

/// <summary>Diagnostics only: the last address each CPU reported to HandleEvents.</summary>
public static class DebugState
{
    /// <summary>Counters for the thread switch machinery (profiling).</summary>
    public static long ThreadSwitches;
    public static long ThreadCreates;
    /// <summary>Last observed emulated cycle counts, for progress/profiling output.</summary>
    public static long Cycles9;
    public static long Cycles7;
    public static uint LastARM9Address;
    public static uint LastARM7Address;

    /// <summary>Lab-only (A1.284): ring buffer of the most recent ARM9 function ENTRIES (with the R14 the
    /// caller left). LastARM9Address alone is the innermost instruction, which after a BL belongs to the callee;
    /// this ring reconstructs the real call chain at the moment of an observed write.</summary>
    public static readonly uint[] Arm9EnterRing = new uint[16];

    public static readonly uint[] Arm9EnterLrRing = new uint[16];

    public static int Arm9EnterRingPos;

    public static void RecordArm9Entry(uint pc, uint lr)
    {
        int i = Arm9EnterRingPos & 15;
        Arm9EnterRing[i] = pc;
        Arm9EnterLrRing[i] = lr;
        Arm9EnterRingPos++;
    }

    /// <summary>Renders the most recent entries oldest-first.</summary>
    public static string Arm9Chain(int take)
    {
        var sb = new System.Text.StringBuilder();
        int n = Math.Min(Arm9EnterRingPos, 16);
        int count = Math.Min(take, n);
        for (int k = count - 1; k >= 0; k--)
        {
            int i = (Arm9EnterRingPos - 1 - k) & 15;
            sb.Append($"0x{Arm9EnterRing[i]:X8}");
            if (k != 0)
            {
                sb.Append('<');
            }
        }

        return sb.ToString();
    }
}
