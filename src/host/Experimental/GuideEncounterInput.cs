using MetalMax3.NativeGame;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static class GuideEncounterInput
{
    private const uint PressedKeys = 0x0212919Au;
    private const ushort Select = 0x0004;
    private const ushort Cancel = 0x0002;
    private const uint MonsterDataResource = 0x01F07BE0u;
    private const uint DiscoveryState = 0x01F06BC0u;
    private const uint DiscoveryStateMarker = 0x39343742u;
    private const uint DiscoveryBits = DiscoveryState + 8;

    // 图鉴更新函数会在本轮继续消费这次取消，按原版路径释放预览并返回上一层。
    internal static void RequestBack() => Memory.Poke<ushort>(PressedKeys) |= Cancel;

    // 在图鉴 ARM9 输入函数入口调用。原版按键状态只在按下的那一帧置位。
    internal static EncounterParty? ReadSelect(uint guide)
    {
        if ((Memory.Peek<ushort>(PressedKeys) & Select) == 0 ||
            guide < 0x02000000u || guide > 0x023FFF90u ||
            Memory.Peek<uint>(guide + 0x30) != MonsterDataResource ||
            Memory.Peek<uint>(guide + 0x20) != 1 ||
            Memory.Peek<uint>(guide + 0x08) == 0)
            return null;

        // 与图鉴预览共用选中记录中的编号，模型载入失败时记录仍可用。
        uint selected = Memory.Peek<uint>(guide + 0x64);
        if (selected < 0x02000000u || selected > 0x023FFFF0u)
            return null;

        uint id = Memory.Peek<uint>(selected + 8);
        if (id is < 1 or > EncounterParty.MaxMonsterId)
            return null;

        // 图鉴用记录 +0xC 的高半字索引发现位图，未发现的条目显示问号。
        uint discoveryIndex = Memory.Peek<ushort>(selected + 0xE);
        if (discoveryIndex > EncounterParty.MaxMonsterId ||
            Memory.Peek<uint>(DiscoveryState) != DiscoveryStateMarker ||
            (Memory.Peek<byte>(DiscoveryBits + discoveryIndex / 8) & (1 << (int)(discoveryIndex % 8))) == 0)
            return null;

        return EncounterParty.Create([new EncounterEnemy((int)id)], maxEnemies: 1);
    }
}
