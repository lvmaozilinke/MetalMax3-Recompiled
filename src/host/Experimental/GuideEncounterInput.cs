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
    private const uint CatalogRecordSize = 16;
    private const int NeighborRadius = 2;
    internal const int MaxCatalogEnemies = 6;

    internal static EncounterParty? ReadBountySelect(uint page, out byte background)
    {
        background = 0;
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
        uint start = NativeEncounterBackground.FormationAddress(formation);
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

        if (groups == 0)
            return null;
        background = NativeEncounterBackground.ForFormation(start);
        return EncounterParty.Create(enemies[..groups]);
    }

    // 图鉴更新函数会在本轮继续消费这次取消，按原版路径释放预览并返回上一层。
    internal static void RequestBack() => Memory.Poke<ushort>(PressedKeys) |= Cancel;

    // 在图鉴 ARM9 输入函数入口调用。原版按键状态只在按下的那一帧置位。
    internal static uint ReadSelect(uint guide)
    {
        if ((Memory.Peek<ushort>(PressedKeys) & Select) == 0 ||
            guide < 0x02000000u || guide > 0x023FFF90u ||
            Memory.Peek<uint>(guide + 0x30) != MonsterDataResource ||
            Memory.Peek<uint>(guide + 0x20) != 1 ||
            Memory.Peek<uint>(guide + 0x08) == 0)
            return 0;

        // 与图鉴预览共用选中记录中的编号，模型载入失败时记录仍可用。
        uint selected = Memory.Peek<uint>(guide + 0x64);
        return IsDiscovered(selected) ? selected : 0;
    }

    private static bool IsDiscovered(uint selected)
    {
        if (selected < 0x02000000u || selected > 0x023FFFF0u)
            return false;
        uint id = Memory.Peek<uint>(selected + 8);
        if (id is < 1 or > EncounterParty.MaxMonsterId)
            return false;

        // 图鉴用记录 +0xC 的高半字索引发现位图，未发现的条目显示问号。
        uint discoveryIndex = Memory.Peek<ushort>(selected + 0xE);
        return discoveryIndex <= EncounterParty.MaxMonsterId &&
            Memory.Peek<uint>(DiscoveryState) == DiscoveryStateMarker &&
            (Memory.Peek<byte>(DiscoveryBits + discoveryIndex / 8) & (1 << (int)(discoveryIndex % 8))) != 0;
    }

    internal static int MonsterId(uint record) => (int)Memory.Peek<uint>(record + 8);

    internal static EncounterParty CreateCatalogParty(uint guide, uint selected, bool mixNeighbors, int maxEnemies)
    {
        int total = Random.Shared.Next(1, maxEnemies + 1);
        Span<int> candidates = stackalloc int[NeighborRadius * 2];
        int candidateCount = 0;
        int target = MonsterId(selected);
        if (mixNeighbors && total > 1)
        {
            // 页面描述 +4 是条目数，+8 指向按图鉴顺序排列的完整记录数组。
            uint page = Memory.Peek<uint>(guide + 0x68);
            if (page is >= 0x02000000u and <= 0x023FFFF4u)
            {
                uint count = Memory.Peek<uint>(page + 4);
                uint first = Memory.Peek<uint>(page + 8);
                if (count is > 0 and <= EncounterParty.MaxMonsterId && first >= 0x02000000u &&
                    first <= 0x02400000u - count * CatalogRecordSize && selected >= first &&
                    (selected - first) % CatalogRecordSize == 0 && selected - first < count * CatalogRecordSize)
                {
                    int index = (int)((selected - first) / CatalogRecordSize);
                    for (int row = Math.Max(0, index - NeighborRadius); row <= Math.Min((int)count - 1, index + NeighborRadius); row++)
                    {
                        uint record = first + (uint)row * CatalogRecordSize;
                        if (record != selected && IsDiscovered(record))
                            candidates[candidateCount++] = MonsterId(record);
                    }
                }
            }
        }

        Span<EncounterEnemy> groups = stackalloc EncounterEnemy[MaxCatalogEnemies];
        groups[0] = new EncounterEnemy(target);
        int groupCount = 1;
        for (int index = 1; index < total; index++)
        {
            int id = candidateCount > 0 && Random.Shared.Next(2) == 0
                ? candidates[Random.Shared.Next(candidateCount)] : target;
            int group = 0;
            while (group < groupCount && groups[group].MonsterId != id)
                group++;
            if (group == groupCount)
                groups[groupCount++] = new EncounterEnemy(id);
            else
                groups[group] = groups[group] with { Count = groups[group].Count + 1 };
        }
        return EncounterParty.Create(groups[..groupCount], maxEnemies);
    }
}
