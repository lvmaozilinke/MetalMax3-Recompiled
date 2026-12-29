using NTRModern.ARM9;

namespace MetalMax3.Experimental;

internal static class BattleActorHighlight
{
    public static bool Supported { get; set; }

    // 读档可直接恢复到指令循环内部，此时宿主尚未收到战斗相机事件。
    public static int CurrentSlot()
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
