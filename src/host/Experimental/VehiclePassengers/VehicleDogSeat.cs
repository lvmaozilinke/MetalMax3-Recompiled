using NTRModern;
using NTRModern.ARM9;

namespace MetalMax3.Experimental;

/// <summary>
/// 狗（第 4 名队伍成员）的乘车座位。
///
/// 原版座位表 <c>0x0219F804</c> 只有 3 个字节给人类，第 4 字节是牵引记录；
/// 队伍成员表 <c>0x0219F7F4</c> 的第 4 项（索引 3）才是狗。
/// 狗不会开车，所以它的座位必须落在「已经有人的可共乘车辆」上：
/// 车上没人、或者只剩摩托（单座）时，狗自动回到步行。
///
/// 座位值由乘降菜单里的狗行写入内存（见 <c>tools/CheatPatches/arm9_cheats.patch</c>），
/// 这里只负责按当前人类座位复核它，地图与战斗再据此决定是否绘制狗。
/// </summary>
internal static class VehicleDogSeat
{
    private const int OnFoot = VehicleBattleTargets.OnFoot;
    private const uint CommittedSeats = 0x0219F804;

    /// <summary>狗的座位字节：与人类座位表同区，值域与人类座位一致（-1 为步行）。</summary>
    public const uint DogSeat = 0x0219F808;

    private static Func<bool>? s_isInBattle;

    /// <summary>狗当前乘坐的车辆槽位（-1 为步行）。</summary>
    public static int Vehicle => Memory.Peek<sbyte>(DogSeat);

    /// <summary>狗是否在车上（地图绘制与战斗显示用）。</summary>
    public static bool Riding => Vehicle >= 0;

    public static void Reset() => Memory.Poke<sbyte>(DogSeat) = (sbyte)OnFoot;

    public static void Install(Func<bool>? isInBattle = null)
    {
        s_isInBattle = isInBattle;
        Reset();
    }

    /// <summary>
    /// 每帧调用。战斗中由 <c>VehiclePassengerCombat.DogVehicle()</c> 按战斗内的实际乘员复核，
    /// 这里只管地图：车上没人或狗离队时，把座位清回步行。
    /// </summary>
    public static void Update()
    {
        UpdateCore();
    }

    private static bool IsVersusOrPvp() =>
        WanMultiplayer.IsActive ||
        WanNativeBattleDriver.IsInNativeVersusMode ||
        Memory.Peek<sbyte>(0x021A5C9A) == 1;

    private static void UpdateCore()
    {
        // 联机对战期间 0x0219F808..0x0219F80B 是对手队伍的车辆座位表，严禁读写或清零！
        if (IsVersusOrPvp()) return;
        if (s_isInBattle?.Invoke() == true) return;
        VehicleDogRowHooks.TraceTransition();
        VehicleDogRowHooks.ResetDirectReseatQuery();
        TraceBattleActor();
        if (!VehiclePassengerHooks.Enabled || !VehicleDogRowHooks.AllowDogVehicle)
        {
            // 关闭「允许狗上车」后，下次回到地图即清除狗的乘车记录（战斗中由上面的分支跳过）。
            if (Vehicle != OnFoot) Reset();
            return;
        }
        // 乘降菜单里人类改选的车还在待定座位表，关闭菜单才提交；
        // 这期间狗的座位先保留，选车列表与菜单确认会分别复核待定/已提交座位。
        if (VehicleDogRowHooks.BoardingMenuOpen) return;

        Span<sbyte> humanSeats = stackalloc sbyte[3];
        for (uint i = 0; i < humanSeats.Length; i++)
            humanSeats[(int)i] = Memory.Peek<sbyte>(CommittedSeats + i);

        int current = Vehicle;
        int valid = Validate(current, humanSeats);
        if (valid != current) Memory.Poke<sbyte>(DogSeat) = (sbyte)valid;
    }

    private static uint s_lastActor = 0xFFFFFFFFu;
    private static int s_lastDogKey = -1;

    private static void TraceBattleActor()
    {
        if (!VehicleDogRowHooks.TraceEnabled) return;
        uint actor = Memory.Peek<uint>(0x021A5CB0);
        uint dog = 0x021A5EE8u + 3u * 0xB0u;
        int key = Memory.Read8(dog + 6) | (Memory.Read8(dog + 0x6E) << 8) | (Memory.Read8(dog + 0x2B) << 16);
        if (actor == s_lastActor && key == s_lastDogKey) return;
        s_lastActor = actor;
        s_lastDogKey = key;
        uint state = 0x021A5C98u;
        VehicleDogRowHooks.Trace(
            $"battleActor={actor} phase={Memory.Read8(state + 0x28)} sub={Memory.Read8(state + 0x18)} " +
            $"dogActive={Memory.Read8(dog + 6)} dogCmd={Memory.Read8(dog + 0x6E)} dog2b={Memory.Read8(dog + 0x2B)} " +
            $"dog43={Memory.Read8(dog + 0x43)} dogMp={Memory.Read8(dog + 0x3C)} " +
            $"humanCmd=[{Memory.Read8(0x021A5EE8u + 0x6E)},{Memory.Read8(0x021A5EE8u + 0xB0 + 0x6E)},{Memory.Read8(0x021A5EE8u + 0x160 + 0x6E)}]");
    }

    /// <summary>狗只能坐在「已经有人的可共乘车辆」上，否则回步行。</summary>
    internal static int Validate(int vehicle, ReadOnlySpan<sbyte> humans) =>
        VehicleDogRowHooks.AllowDogVehicle &&
        VehiclePassengerHooks.CanShareNumberedVehicle(vehicle) && humans.Contains((sbyte)vehicle)
            ? vehicle
            : OnFoot;

    /// <summary>在「有人的车」与步行之间循环切换（菜单与自动测试共用）。</summary>
    internal static int Next(int vehicle, ReadOnlySpan<sbyte> humans)
    {
        for (int candidate = vehicle + 1; candidate < VehiclePassengerHooks.MaxVehicleSlots; candidate++)
            if (Validate(candidate, humans) == candidate) return candidate;
        return OnFoot;
    }
}
