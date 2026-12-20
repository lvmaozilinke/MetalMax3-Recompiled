using NTRModern;

namespace LibRecomp;

/// <summary>低频 PC 采样（每 256 次 HandleEvents 记录一次），固定数组、零 GC。</summary>
public static class HotPc
{
    private const int Capacity = 256;
    private const int SampleMask = 255;
    private static readonly uint[] s_pc = new uint[2 * Capacity];
    private static readonly int[] s_count = new int[2 * Capacity];
    private static long s_calls;

    public static void Record(Processor processor, uint? address)
    {
        if ((Interlocked.Increment(ref s_calls) & SampleMask) != 0)
        {
            return;
        }

        uint pc = address ?? (processor == Processor.ARM9 ? ARM9.Recomp.LastPC : ARM7.Recomp.LastPC);
        int baseIndex = (int)processor * Capacity;
        int empty = -1;
        for (int i = 0; i < Capacity; i++)
        {
            int index = baseIndex + i;
            if (s_pc[index] == pc)
            {
                s_count[index]++;
                return;
            }

            if (empty < 0 && s_count[index] == 0)
            {
                empty = index;
            }
        }

        if (empty >= 0)
        {
            s_pc[empty] = pc;
            s_count[empty] = 1;
        }
    }

    /// <summary>取走并清零当前采样，返回 "ARM9: 0xPC:count ... | ARM7: ..."。</summary>
    public static string TakeReport()
    {
        return $"ARM9[{Top(0)}] ARM7[{Top(1)}]";
    }

    private static string Top(int processor)
    {
        int baseIndex = processor * Capacity;
        Span<int> best = stackalloc int[5];
        for (int k = 0; k < best.Length; k++)
        {
            best[k] = -1;
        }

        for (int i = 0; i < Capacity; i++)
        {
            int index = baseIndex + i;
            if (s_count[index] == 0)
            {
                continue;
            }

            for (int k = 0; k < best.Length; k++)
            {
                if (best[k] < 0 || s_count[index] > s_count[baseIndex + best[k]])
                {
                    for (int j = best.Length - 1; j > k; j--)
                    {
                        best[j] = best[j - 1];
                    }

                    best[k] = i;
                    break;
                }
            }
        }

        var text = new System.Text.StringBuilder();
        for (int k = 0; k < best.Length; k++)
        {
            int i = best[k];
            if (i < 0)
            {
                break;
            }

            int index = baseIndex + i;
            if (k > 0)
            {
                text.Append(' ');
            }

            text.Append("0x").Append(s_pc[index].ToString("X8")).Append(':').Append(s_count[index]);
            s_pc[index] = 0;
            s_count[index] = 0;
        }

        return text.Length > 0 ? text.ToString() : "-";
    }
}
