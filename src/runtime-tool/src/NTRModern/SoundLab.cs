namespace NTRModern;

/// <summary>
/// A2.1 experiment: minimal ARM7 sound register window (0x04000400-0x0400041F).
/// Default-off; production behavior is unchanged unless MM3_SOUND_LAB=1.
/// This only stores/returns the guest-visible channel registers. It does not
/// start DMA, raise IRQs or fabricate completion.
/// </summary>
internal static class SoundLab
{
    public const uint Base = 0x00000400;
    public const uint End = 0x00000520;

    private static readonly uint[] Regs = new uint[72]; // 0x400..0x51F

    private static int s_readLog;
    private static int s_writeLog;

    internal static bool Enabled => Environment.GetEnvironmentVariable("MM3_SOUND_LAB") == "1";

    private static int Index(uint word) => (int)((word - Base) >> 2);

    internal static uint Read(Processor processor, uint word, int size)
    {
        uint value = Regs[Index(word)];
        if (Environment.GetEnvironmentVariable("MM3_SOUND_REG_LOG") == "1" && s_readLog < 80)
        {
            s_readLog++;
            uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
            Console.Error.WriteLine(
                $"SOUND_RD {processor} addr=0x{word:X8} size={size} val=0x{value:X8} pc=0x{pc:X8}");
        }

        return value;
    }

    internal static void Write(Processor processor, uint word, int size, uint value, uint mask)
    {
        int index = Index(word);
        Regs[index] = IORegisters.Merge(Regs[index], value, mask);

        if (Environment.GetEnvironmentVariable("MM3_SOUND_REG_LOG") == "1" && s_writeLog < 120)
        {
            s_writeLog++;
            uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
            Console.Error.WriteLine(
                $"SOUND_WR {processor} addr=0x{word:X8} size={size} val=0x{value:X8} mask=0x{mask:X8} "
                + $"merged=0x{Regs[index]:X8} pc=0x{pc:X8}");
        }

        // SOUNDxCNT bit 31 (byte +3 bit 7) is the channel start bit in the MM3 driver.
        if (index == 0 && (mask & 0x80000000u) != 0 && (value & 0x80000000u) != 0)
        {
            if (Environment.GetEnvironmentVariable("MM3_SOUND_REG_LOG") == "1")
            {
                uint pc = RecentAddresses.Recent(processor, 1) is { Length: > 0 } r ? r[0] : 0;
                Console.Error.WriteLine($"SOUND_START {processor} cnt=0x{Regs[0]:X8} pc=0x{pc:X8}");
            }
        }
    }
}
