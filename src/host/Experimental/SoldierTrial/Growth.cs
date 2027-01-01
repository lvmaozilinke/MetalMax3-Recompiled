using MetalMax3.Ui;
using MetalMax3.NativeGame.Service;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private static bool Growth = Environment.GetEnvironmentVariable("MM3_SOLDIER_GROWTH") == "1";
    internal static int Level => Growth ? LevelAt(Experience) : 60;
    internal static uint Experience { get => Growth ? Current.Exp : Thresholds[60]; private set => Current.Exp = value; }
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(string Title, string Text)> notices = new();
    private static string PlayerName()
    {
        Span<ushort> name = stackalloc ushort[6];
        for (uint i = 0; i < 6; i++) name[(int)i] = M.Peek<ushort>(Player(owner) + i * 2);
        string text = NativeGlyphMap.Decode(name);
        return string.IsNullOrWhiteSpace(text) || text.Contains('?') ? $"队员 #{owner}" : text;
    }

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
        owner = 0;
        for (int i = 0; i < Members.Length; i++) Members[i] = new Member();
        notices.Clear();
    }


    // Do not invoke the native UI from the emulation thread.
    internal static void PresentNotice()
    {
        DrawManager();
        if (notices.TryDequeue(out var message))
            UiBridge.mm3_ui_show_toast("info", message.Title, message.Text, 5000);
    }

    private static bool CanOpen(uint mask)
    {
        if (Suppressed(owner)) return false;
        if (mask == 7) return true;
        for (uint i = 0; i < 9; i++)
        {
            uint row = Record(i);
            if ((M.Peek<byte>(0x02106058u + M.Peek<byte>(row + 8)) & mask) == 0 ||
                Level < M.Peek<byte>(row + 4)) continue;
            if (!Limited(i) || (Current.Initialized ? Uses[i] : Maximum(i)) > 0) return true;
        }
        return false;
    }

#if ANDROID
    private sealed record SubjobAward(string Name, string Job, int Before, int After, uint Gain, string[] Learned);
    private static SubjobAward? Award(uint amount)
#else
    private static BattleSettlement.Subjob? Award(uint amount)
#endif
    {
        if (amount == 0 || Experience == 9_999_999) return null;
        if (!Current.Initialized) Refill();
        int before = Level;
        uint gain = Math.Min(amount, 9_999_999u - Experience);
        Experience += gain;
        List<string> learned = [];
        for (uint i = 0; i < 9; i++)
        {
            int required = M.Peek<byte>(Record(i) + 4);
            if (before >= required || Level < required) continue;
            // A multi-level jump initializes only the newly unlocked skills.
            Uses[i] = (byte)Maximum(i);
            if (!Suppressed(owner)) learned.Add(NativeSkillService.Find((int)Skill(i))?.Name ?? $"技能 {Skill(i)}");
        }
        return new(PlayerName(), Names[job], before, Level, gain, learned.ToArray());
    }

    private static void InstallGrowth()
    {
        if (!Growth) return;
        var level = Funcs.Patches.FUN_0209112C;
        Funcs.Patches.FUN_0209112C = ctx =>
        {
            uint id = ctx.R0;
            bool battle = ctx.R14 == 0x02091B17 && ctx.R3 < 4;
            // 086B02 grants party EXP outside combat. 07FB6E passes zero for a
            // native level check and must not grant the same experience twice.
            bool field = ctx.R14 == 0x02086B07 && ctx.R3 == uint.MaxValue;
            uint reward = Fresh && (field || battle) && Human(id) ? ctx.R1 : 0;
            level(ctx);
            if (!Fresh || reward == 0) return;
#if ANDROID
            SubjobAward? message = null;
            ForMember(id, () => message = Award(reward));
            if (message == null) return;
#else
            BattleSettlement.Subjob? message = null;
            ForMember(id, () => message = Award(reward));
            if (message == null || (battle && BattleSettlement.AddSubjob(message))) return;
#endif
            if (message.Before != message.After)
                ShowLevel(ctx, [$"{message.Name}的副职业{message.Job}\n升到了{message.After}级！",
                    .. message.Learned.Select(name => $"习得了{name}！")]);
        };
    }
}
