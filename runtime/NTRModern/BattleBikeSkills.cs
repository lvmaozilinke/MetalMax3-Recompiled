namespace NTRModern;

public static class BattleBikeSkills
{
    public static bool Enabled;

    // 战斗对象 +0x0C：0 步行、1 摩托、2 战车。只修改比较值，保留真实坐骑。
    public static uint CheckRide(uint ride, uint skill, uint slot) =>
        Enabled && ride == 1 && slot < 4 && skill is 13 or 14 or 15 or 17 or 18 or 20 ? 0u : ride;
}
