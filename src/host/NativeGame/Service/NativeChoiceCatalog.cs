using LibRecomp;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

/// <summary>读取 FUN_02045898 的零结尾消息 ID 参数，保留原版选项编号。</summary>
internal static class NativeChoiceCatalog
{
    internal readonly record struct Entry(int NativeResult, uint MessageId, string? Text);

    internal static Entry[] Read(RecompContext ctx)
    {
        uint stack = ctx.R13;
        if ((stack & 3) != 0 || stack > uint.MaxValue - 8) return [];

        // 前四个参数在寄存器中，只有四项全部非零才需要读取 ARM9 栈（可能位于 DTCM）。
        ReadOnlySpan<uint> registers = [ctx.R0, ctx.R1, ctx.R2, ctx.R3];
        var entries = new List<Entry>(7);
        try
        {
            for (int index = 0; index < 7; index++)
            {
                uint id = index < registers.Length ? registers[index] : Memory.Peek<uint>(stack + (uint)(index - 4) * 4);
                if (id == 0) break;
                entries.Add(new Entry(index, id, NpcDialogueCatalog.Find(id)));
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return [];
        }
        return entries.ToArray();
    }
}
