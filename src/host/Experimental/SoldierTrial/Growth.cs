using MetalMax3.NativeGame.Service;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private static readonly bool Growth = Environment.GetEnvironmentVariable("MM3_SOLDIER_GROWTH") == "1";
    internal static int Level { get; private set; } = Growth ? 0 : 60;
    internal static uint Experience { get; private set; }
    private static string? notice;

    // 2R cumulative thresholds, indexed by attained level (including zero).
    private static ReadOnlySpan<uint> Thresholds =>
    [
        0, 12, 36, 78, 144, 240, 372, 552, 792, 1110,
        1524, 2058, 2730, 3558, 4566, 5814, 7362, 9270, 11658, 14646,
        18354, 23022, 28890, 36198, 45306, 56694, 71082, 89070, 111258, 138246,
        171234, 207234, 243234, 279234, 315234, 351234, 387234, 423234, 459234, 495234,
        537234, 579234, 621234, 663234, 705234, 747234, 789234, 831234, 873234, 915234,
        963234, 1011234, 1059234, 1107234, 1155234, 1203234, 1251234, 1299234, 1347234, 1395234,
        1455234, 1515234, 1575234, 1635234, 1695234, 1755234, 1815234, 1875234, 1935234, 1995234,
        2079234, 2163234, 2247234, 2331234, 2415234, 2499234, 2583234, 2667234, 2751234, 2835234,
        2919234, 3003234, 3087234, 3171234, 3255234, 3339234, 3423234, 3519234, 3615234, 3719998,
        3839998, 3959998, 4079998, 4199998, 4319998, 4439998, 4559998, 4679998, 4799998, 4919998,
    ];

    internal static int LevelAt(uint experience)
    {
        int level = 0;
        while (level < 99 && experience >= Thresholds[level + 1]) level++;
        return level;
    }

    private static void ResetGrowth()
    {
        Level = Growth ? 0 : 60;
        Experience = 0;
        Interlocked.Exchange(ref notice, null);
    }

    private static string Progress => Level == 99 ? "Lv.99 已满级" :
        $"Lv.{Level}  EXP {Experience}  距升级 {Thresholds[Level + 1] - Experience}";

    // Do not invoke the native UI from the emulation thread.
    internal static void PresentNotice()
    {
        if (Volatile.Read(ref notice) != null && Interlocked.Exchange(ref notice, null) is { } text)
            UiBridge.mm3_ui_show_toast("info", "副职业 · 士兵", text, 5000);
    }

    private static bool CanOpen(uint mask)
    {
        if (!Growth) return true;
        if (mask == 7)
        {
            Interlocked.Exchange(ref notice, Progress);
            return true;
        }
        // An empty battle list would fall through to the native "no skills" path.
        int first = 100;
        for (uint i = 0; i < 9; i++)
        {
            uint row = Record(i);
            if ((M.Peek<byte>(0x02106058u + M.Peek<byte>(row + 8)) & mask) == 0) continue;
            first = Math.Min(first, (int)M.Peek<byte>(row + 4));
        }
        if (Level >= first) return true;
        Interlocked.Exchange(ref notice, $"{Progress}，Lv.{first} 解锁首个{(mask == 1 ? "地图" : "战斗")}技能");
        return false;
    }

    private static void Award(uint amount)
    {
        if (amount == 0 || Experience == 9_999_999) return;
        if (!initialized) Refill();
        int before = Level;
        uint gain = Math.Min(amount, 9_999_999u - Experience);
        Experience += gain;
        Level = LevelAt(Experience);
        List<string> learned = [];
        for (uint i = 0; i < 9; i++)
        {
            int required = M.Peek<byte>(Record(i) + 4);
            if (before >= required || Level < required) continue;
            // A multi-level jump initializes only the newly unlocked skills.
            Uses[i] = (byte)Maximum(i);
            learned.Add(NativeSkillService.Find((int)Skill(i))?.Name ?? $"技能 {Skill(i)}");
        }
        string change = before == Level ? Progress : $"Lv.{before} → {Progress}";
        string skills = learned.Count == 0 ? "" : $"  习得 {string.Join("、", learned)}";
        Interlocked.Exchange(ref notice, $"+{gain} EXP  {change}{skills}");
    }

    private static void InstallGrowth()
    {
        if (!Growth) return;
        var level = Funcs.Patches.FUN_0209112C;
        Funcs.Patches.FUN_0209112C = ctx =>
        {
            // The same function grants scripted EXP. Only accept the battle payout call.
            uint reward = Fresh && !Multiplayer && ctx.R14 == 0x02091B17 &&
                ctx.R0 == 0 && ctx.R3 < 4 ? ctx.R1 : 0;
            level(ctx);
            if (Fresh && reward != 0) Award(reward);
        };
    }
}
