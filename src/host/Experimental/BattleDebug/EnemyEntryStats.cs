using LibRecomp.ARM9;
using NTRModern.ARM9;
using Memory = NTRModern.ARM9.Memory;
using F = RecompiledFuncs.ARM9.Funcs;
using static MetalMax3.Experimental.BattleDebug.BattleSlots;

namespace MetalMax3.Experimental.BattleDebug;

/// <summary>每次原版创建单只敌人后修改该槽。读档、每帧 HUD 采样均不重写属性。</summary>
internal static class EnemyEntryStats
{
    private sealed record Profile(int FixedHp, int Hp, int Attack, int Defense, int Speed, bool Force);
    private static volatile Profile? s_profile;
    private static volatile bool s_online;

    private const int DefaultMaxEnemyHpPct = 1000000;
    private const int DefaultMaxEnemyStatPct = 6553500;

#if !ANDROID
    internal static void Configure(HostSettings settings, bool multiplayerActive) =>
        Configure(settings.EnemyHpOverride, settings.EnemyHpPct, settings.EnemyAttackPct,
            settings.EnemyDefensePct, settings.EnemySpeedPct, settings.EnemyForceDefaults, multiplayerActive);
#endif

    internal static void Configure(
        int enemyHpOverride, int enemyHpPct, int enemyAttackPct,
        int enemyDefensePct, int enemySpeedPct, bool enemyForceDefaults, bool multiplayerActive)
    {
        s_online = multiplayerActive;
        bool force = enemyForceDefaults;
        int fixedHp = Math.Clamp(enemyHpOverride, 0, BattleDebugOptions.MaxHpOverride);
        int hp = enemyHpPct, attack = enemyAttackPct;
        int defense = enemyDefensePct, speed = enemySpeedPct;
        if (multiplayerActive || (!force && fixedHp == 0 && hp == 100 && attack == 100 && defense == 100 && speed == 100))
        {
            s_profile = null;
            return;
        }
        var old = s_profile;
        if (old == null || old.FixedHp != fixedHp || old.Hp != hp || old.Attack != attack ||
            old.Defense != defense || old.Speed != speed || old.Force != force)
            s_profile = new(fixedHp, hp, attack, defense, speed, force);
    }

    public static void Install()
    {
        var original = F.Patches.FUN_02087920;
        F.Patches.FUN_02087920 = ctx =>
        {
            uint slot = ctx.R0;
            if (!Recomp.HasPendingResume) EnemyHealth.ResetSlot(slot);
            original(ctx);
            if (Recomp.IsUnwinding || !IsEnemySlot(slot) || s_online) return;
            uint entry = Entry(slot);
            var debug = s_profile;
            var difficulty = NgDifficulty.Active;
            if ((debug == null && difficulty == null) || !IsOccupied(entry)) return;
            var basis = difficulty?.ForEnemy(Memory.Peek<ushort>(entry + MonsterIndexOffset),
                Memory.Peek<byte>(entry + ClassIdOffset)) ?? new EnemyRates();
            var rates = basis.Override(debug?.Force == true, debug?.Hp ?? 100, debug?.Attack ?? 100,
                debug?.Defense ?? 100, debug?.Speed ?? 100);
            var profile = new Profile(debug?.FixedHp ?? 0, rates.Hp, rates.Attack, rates.Defense, rates.Speed, false);
            if (profile.FixedHp > 0 || profile.Hp != 100)
            {
                var (hp, max) = EnemyHealth.Get(slot);
                uint Adjust(uint value) => profile.FixedHp > 0 ? (uint)profile.FixedHp : ScaleHp(value, profile.Hp);
                EnemyHealth.Set(slot, Adjust(hp), Adjust(max));
            }
            Apply(entry, AttackOffset, profile.Attack);
            Apply(entry, DefenseOffset, profile.Defense);
            Apply(entry, SpeedOffset, profile.Speed);
            if (BattleDebugOptions.TraceEnabled)
                GameLogger.Info("BATTLEDBG", $"entry slot={slot} {profile} {DumpTable()}");
        };
    }

    private static bool IsOccupied(uint entry) => Memory.Peek<byte>(entry + ActiveFlagOffset) != 0 &&
        (short)Memory.Peek<ushort>(entry + MonsterIndexOffset) >= 0;

    internal static uint ScaleHp(uint value, int percent) => value == 0 ? 0u :
        (uint)Math.Clamp(((long)value * Math.Clamp(percent, 1,
#if ANDROID
            DefaultMaxEnemyHpPct
#else
            HostSettings.MaxEnemyHpPct
#endif
            ) + 50) / 100, 1, EnemyHealth.Limit);

    internal static ushort Scale(ushort value, int percent) =>
        (ushort)Math.Min(ScaleHp(value, Math.Clamp(percent, 1,
#if ANDROID
            DefaultMaxEnemyStatPct
#else
            HostSettings.MaxEnemyStatPct
#endif
            )), ushort.MaxValue);

    private static void Apply(uint entry, uint offset, int percent)
    {
        if (percent == 100) return;
        uint addr = entry + offset;
        Memory.Poke<ushort>(addr) = Scale(Memory.Peek<ushort>(addr), percent);
    }

    // 与 Mm3DebugTelemetry.enemy_stats 对齐，空行用 0，怪物 0 编为 1。
    internal static unsafe void ReadHud(uint* row)
    {
        for (uint slot = FirstEnemySlot; slot <= LastEnemySlot; slot++, row += 6)
        {
            uint entry = Entry(slot);
            row[0] = 0;
            if (!IsOccupied(entry)) continue;
            row[0] = (ushort)(Memory.Peek<ushort>(entry + MonsterIndexOffset) + 1);
            (row[1], row[2]) = EnemyHealth.Get(slot);
            row[3] = Memory.Peek<ushort>(entry + AttackOffset);
            row[4] = Memory.Peek<ushort>(entry + DefenseOffset);
            row[5] = Memory.Peek<ushort>(entry + SpeedOffset);
        }
    }
}
