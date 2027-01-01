using NTRModern.ARM9;

namespace MetalMax3.Experimental;

internal static class BattleActorHighlight
{
    public static bool Supported { get; set; }

    // 读档可直接恢复到指令循环内部，此时宿主尚未收到战斗相机事件。
    // 高两位为槽号，接下来六位为混合强度，低 24 位为 RGB。
#if !ANDROID
    public static uint NameTint(HostSettings settings) =>
        NameTint(settings.BattleActorHighlight, settings.ActorColor, settings.ActorSpeed,
            settings.ActorRed, settings.ActorGreen, settings.ActorBlue);
#endif

    public static uint NameTint(bool enabled, int actorColor, int actorSpeed, int actorRed, int actorGreen, int actorBlue)
    {
        if (!enabled) return 0;
        int slot = CurrentSlot();
        if (slot < 0) return 0;
        uint rgb = actorColor switch
        {
            1 => 0xFF3737, 2 => 0x42FF5F, 3 => 0x3787FF, 4 => 0xC35AFF,
            5 => 0xFFFFFF, 6 => 0x1EF5FF,
            7 => (uint)(actorRed << 16 | actorGreen << 8 | actorBlue),
            _ => 0xFFC020
        };
        double phase = Environment.TickCount64 * actorSpeed % 100000 / 100000.0;
        double pulse = 0.5 + 0.5 * Math.Cos(Math.Tau * phase);
        // 白色与原字色相同，靠明暗变化保持可见。
        if (rgb == 0xFFFFFF && actorSpeed != 0)
        {
            rgb = 0x999999;
            pulse = 1 - pulse;
        }
        return (uint)slot << 30 | (uint)Math.Round(pulse * 63) << 24 | rgb;
    }

    private static int CurrentSlot()
    {
        const uint menu = 0x021A47F0;
        const uint battle = BattleDebug.BattleSlots.BattleState;
        if (!Supported || Memory.Peek<uint>(battle + 0x28) != 3 ||
            Memory.Peek<uint>(menu + 0x48) != 1 || Memory.Peek<uint>(menu + 0x78) != 4 ||
            Memory.Peek<uint>(menu + 0x50) is 0 or 0xBE)
            return -1;

        uint actor = Memory.Peek<uint>(battle + 0x18);
        return actor < 4 && Memory.Peek<byte>(BattleDebug.BattleSlots.TableBase + actor * BattleDebug.BattleSlots.EntrySize + 6) != 0 ? (int)actor : -1;
    }
}
