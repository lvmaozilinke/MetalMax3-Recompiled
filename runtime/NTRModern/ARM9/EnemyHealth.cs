namespace NTRModern.ARM9;

/// <summary>MM3 单机敌人 HP。仅超出原生半字的对象占用扩展槽，原生地址仍为两个半字。</summary>
public static class EnemyHealth
{
    public const int Limit = 9_999_999;
    private const uint First = 0x021A5EE8 + 7 * 0xB0 + 0x48;
    private const uint Stride = 0xB0;
    private const int Count = 10;
    // 单次发布一对血量，避免显示线程读到两次写入之间的中间值。0 表示直接使用原版。
    private static readonly long[] values = new long[Count];
    private static long Pack(uint hp, uint max) => ((long)max << 32) | hp;
    private static bool Locate(uint address, out int index)
    {
        uint delta = address - First;
        index = (int)(delta / Stride);
        return index < Count && delta % Stride is 0 or 2;
    }

    public static void Clear() => Array.Clear(values);
    public static void ResetSlot(uint slot)
    {
        if (slot is >= 7 and <= 16) Volatile.Write(ref values[slot - 7], 0);
    }

    public static (uint Current, uint Maximum) Get(uint slot)
    {
        uint i = slot - 7;
        long pair = Volatile.Read(ref values[i]);
        if (pair != 0) return ((uint)pair, (uint)(pair >> 32));
        uint address = First + i * Stride;
        return (Memory.Peek<ushort>(address), Memory.Peek<ushort>(address + 2));
    }

    private static ushort Project(uint value, uint largest) => largest <= ushort.MaxValue ? (ushort)value :
        (ushort)(((ulong)value * ushort.MaxValue + largest - 1) / largest);

    public static void Set(uint slot, uint hp, uint max)
    {
        uint i = slot - 7;
        hp = Math.Min(hp, Limit);
        max = Math.Min(max, Limit);
        uint largest = Math.Max(hp, max);
        Volatile.Write(ref values[i], largest > ushort.MaxValue ? Pack(hp, max) : 0);
        uint address = First + i * Stride;
        Memory.Poke<ushort>(address) = Project(hp, largest);
        Memory.Poke<ushort>(address + 2) = Project(max, largest);
    }

    // 仍执行一次原生总线访问以保留周期。编译期只替换核对过的战斗指令。
    public static uint Read(uint address)
    {
        ushort raw = Memory.Read16(address);
        if (!Locate(address, out int i) || values[i] == 0) return raw;
        return (address & 2) == 0 ? (uint)values[i] : (uint)(values[i] >> 32);
    }

    public static bool Extended(uint address) => Locate(address, out int i) && values[i] != 0;

    // 只有变身保留 HP、分裂复制等路径允许将宽值带入新槽。
    public static void Transfer(uint address, uint value) => Store(address, value, true);
    public static void Write(uint address, uint value) => Store(address, value, false);

    private static void Store(uint address, uint value, bool transfer)
    {
        if (!Locate(address, out int i) || (values[i] == 0 && (!transfer || value <= ushort.MaxValue)))
        {
            Memory.Write16(address, (ushort)value);
            return;
        }
        uint slot = (uint)i + 7;
        var (hp, max) = Get(slot);
        if ((int)value < 0) value = 0;
        if ((address & 2) == 0) hp = value; else max = value;
        Set(slot, hp, max);
        Memory.Write16(address, Memory.Peek<ushort>(address));
    }

    internal static byte[]? Capture()
    {
        if (!values.Any(v => v != 0)) return null;
        byte[] bytes = new byte[Count * sizeof(long)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    internal static void Restore(byte[]? bytes)
    {
        Clear();
        if (bytes?.Length != Count * sizeof(long)) return;
        for (int i = 0; i < Count; i++)
        {
            long pair = BitConverter.ToInt64(bytes, i * sizeof(long));
            uint hp = (uint)pair, max = (uint)(pair >> 32);
            uint largest = Math.Max(hp, max);
            if (largest is <= ushort.MaxValue or > Limit) continue;
            var raw = Get((uint)i + 7);
            if (raw.Current == Project(hp, largest) && raw.Maximum == Project(max, largest))
                values[i] = pair;
        }
    }
}
