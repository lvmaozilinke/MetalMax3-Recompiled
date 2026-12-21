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
    private const uint BountyRow = 0x021A4820u;
    private const uint BountyEntries = 0x021A4A08u;
    private const uint BountyDefinitions = 0x020E65F0u;
    private const uint BountyEntrySize = 0x10;
    private const uint BountyCount = 30;
    private const uint BountyDefeated = 3;
    private const uint BattleFormations = 0x020E9F68u;
    private const uint BattleFormationSize = 0x16;

    internal static EncounterParty? ReadBountySelect(uint page)
    {
        if ((Memory.Peek<ushort>(PressedKeys) & Select) == 0 || page >= BountyCount / 6)
            return null;

        uint row = Memory.Peek<uint>(BountyRow);
        if (row >= 6)
            return null;

        // 赏金首列表的空记录显示问号。有名字的记录通过通缉定义表索引原版战斗编队。
        uint entry = BountyEntries + (page * 6 + row) * BountyEntrySize;
        uint bountyId = Memory.Peek<uint>(entry);
        // +8 由列表构建函数写入，3 对应原版显示的「击破」。
        if (bountyId is < 1 or > BountyCount || Memory.Peek<uint>(entry + 8) != BountyDefeated)
            return null;

        byte formation = Memory.Peek<byte>(BountyDefinitions + bountyId * BountyEntrySize + 8);
        // 通缉编号 12 的默认编队指向杂兵，使用同名首领（怪物 442）的原版编队。
        if (bountyId == 12 && formation == 2)
            formation = 91;
        if (formation == 0)
            return null;

        // 原版编队最多四组，有些赏金首由多个敌人组成。
        Span<EncounterEnemy> enemies = stackalloc EncounterEnemy[4];
        int groups = 0;
        int total = 0;
        uint start = BattleFormations + formation * BattleFormationSize;
        for (uint offset = 0; offset < 16; offset += 4)
        {
            ushort monsterId = Memory.Peek<ushort>(start + offset);
            if (monsterId == 0)
                break;

            ushort count = Memory.Peek<ushort>(start + offset + 2);
            if (monsterId > EncounterParty.MaxMonsterId || count == 0 || count > EncounterParty.MaxEnemies - total)
                return null;

            enemies[groups++] = new EncounterEnemy(monsterId, count);
            total += count;
        }

        return groups == 0 ? null : EncounterParty.Create(enemies[..groups]);
    }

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
