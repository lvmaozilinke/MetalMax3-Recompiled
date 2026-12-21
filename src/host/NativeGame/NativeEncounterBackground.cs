using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame;

internal static class NativeEncounterBackground
{
    private const uint EncounterAreas = 0x020E8D24;
    private const uint EncounterRules = 0x0210C218;
    private const uint Formations = 0x020E9F68;
    private const uint FormationSize = 22;

    // 两个中文版的地形和战斗背景包一致。按遭遇区编号索引。
    // 从 World/SubMap 的 LOC.200V 地形描述项统计每区最常见的有效背景。
    // 同票取较小编号，0 表示没有找到对应的场地。计数不代表遇敌概率。
    private static ReadOnlySpan<byte> AreaBackgrounds =>
    [
         0,  1,  1,  1,  8,  4,  1,  1,  1,  4,  3,  4,  1,  4,  1,  4,
        13,  1,  3,  0,  0,  1,  1,  1,  7,  0,  1,  8,  0,  0,  0,  0,
         0,  1,  1,  4,  4, 14,  1,  0,  0,  0,  0,  0,  0,  5,  0,158,
         0,  1,  0,  0, 16,  0,  5, 13,  0,  1,  0,  2,  0,  0,  1,  4,
        13, 17,  4,  6,  5, 13, 13, 10, 10, 10, 10, 12,  1,  1,  1, 15,
         2, 14, 14, 14, 14, 14, 14, 14, 14, 14,  7, 11,  9, 18,  0,  8,
         7,  0,  0,  1,
    ];

    internal static uint FormationAddress(uint index) => Formations + index * FormationSize;

    internal static byte ForFormation(uint address)
    {
        byte background = Memory.Peek<byte>(address + 20);
        // Battle/MAP 同时有 MOG 和 FMA 的编号范围。
        return background is >= 1 and <= 18 or >= 100 and <= 198 ? background : (byte)0;
    }

    internal static byte ForMonster(int monsterId)
    {
        Span<int> areaCounts = stackalloc int[256];
        areaCounts.Clear();
        ReadOnlySpan<byte> backgrounds = AreaBackgrounds;
        // 每个有该怪物的遭遇区各投一票，让多个栖息地的结果稳定可复现。
        for (int area = 1; area < backgrounds.Length; area++)
        {
            byte background = backgrounds[area];
            if (background != 0 && AreaContainsMonster((uint)area, monsterId))
                areaCounts[background]++;
        }

        byte best = 0;
        for (int background = 1; background < areaCounts.Length; background++)
            if (areaCounts[background] > areaCounts[best])
                best = (byte)background;
        return best;
    }

    private static bool AreaContainsMonster(uint area, int monsterId)
    {
        uint record = EncounterAreas + area * 38;
        uint rules = EncounterRules + Memory.Peek<byte>(record) * 112u;
        // FUN_020BBE2C 按权重选择条目，类型 0..2 是怪物，3 是编队。
        for (uint slot = 0; slot < 16; slot++)
        {
            ushort id = Memory.Peek<ushort>(record + 6 + slot * 2);
            if (id == 0 || Memory.Peek<byte>(rules + 16 + slot) == 0)
                continue;

            byte kind = Memory.Peek<byte>(rules + slot);
            if (kind <= 2 && id == monsterId)
                return true;
            if (kind != 3)
                continue;

            uint formation = FormationAddress(id);
            for (uint group = 0; group < 16; group += 4)
                if (Memory.Peek<ushort>(formation + group) == monsterId &&
                    Memory.Peek<ushort>(formation + group + 2) != 0)
                    return true;
        }
        return false;
    }
}
