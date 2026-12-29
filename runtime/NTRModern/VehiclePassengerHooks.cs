namespace NTRModern;

/// <summary>
/// 人类共乘的运行时钩子：让“同一辆战车有多名乘员”只影响战斗/地图表现，
/// 而不改变原版座位表 <c>0x0219F804</c> 的“一人一条记录”结构。
///
/// 原版座位表 4 个字节（<c>0x0219F804..0x0219F807</c>，有符号字节读取）：
/// 第 0~2 字节是三名人类乘员乘坐的车辆槽位（0 对应 01 号车，-1 为步行），
/// 第 3 字节是原版牵引/狗用的记录。共乘补丁刻意让同车乘员的座位字节写入
/// 相同的车辆槽位，因此任何“按座位枚举车辆”的原版代码都会把同一辆车
/// 重复处理多次（例如洗车按座位收费、修理店按座位报价/扣款/写回）。
///
/// 约定：
/// - 需要“逐个角色判断是否乘车”的代码直接读原座位表即可；
/// - 需要“每辆被乘坐的车只处理一次”的枚举/计价/列表代码，改用
///   <see cref="ReadMenuVehicle"/> 读取座位字节。
/// 这样原版座位表和存档格式保持不动，也不用重写所有车辆相关系统。
/// </summary>
public static class VehiclePassengerHooks
{
    /// <summary>
    /// 共乘功能总开关。由 <c>ExperimentalFeatures</c> 根据配置
    /// <c>gameplay.vehicle_passengers</c> 与 ROM 哈希设置；关闭时所有钩子都退回原版行为。
    /// </summary>
    public static bool Enabled { get; set; }

    /// <summary>
    /// 联机对战中检测到任一方存在共乘车辆时置为 true，
    /// 确保双方客户端即使本地设置不同，也以完全对称的规则处理装甲共享与共乘战斗逻辑。
    /// </summary>
    public static bool PvpSharedActive { get; set; }

    // 战斗装甲数据有 3 份固定槽位（每份 0xB0 字节），战斗钩子在共乘时把它们重定向到
    // 选定的同车代表。仅这 3 个（联机 PvP 另含对手 11..13 槽）地址需要重定向，其余内存访问不受影响。
    internal const uint FirstArmor = 0x021A5F30 + 4 * 0xB0;
    internal const uint OpponentFirstArmor = 0x021A5F30 + 11 * 0xB0;

    /// <summary>由战斗模块提供：返回某个装甲槽地址在当前共乘状态下的实际数据地址。</summary>
    public static Func<uint, uint>? ResolveArmorAddress { get; set; }

    /// <summary>
    /// 装甲槽读取/写入前的地址重定向（只处理己方 4..6 与 PvP 对手 11..13 已知装甲槽地址，其他地址原样返回）。
    /// 这样原版战斗代码读写“自己”的装甲槽时，会落到同车代表那一份数据上。
    /// </summary>
    internal static uint TranslateArmorAddress(uint address)
    {
        if (!Enabled && !PvpSharedActive)
            return address;
        if (address is not (
            FirstArmor or FirstArmor + 0xB0 or FirstArmor + 0x160 or
            OpponentFirstArmor or OpponentFirstArmor + 0xB0 or OpponentFirstArmor + 0x160))
            return address;
        return ResolveArmorAddress?.Invoke(address) ?? address;
    }

    /// <summary>
    /// 按车辆去重的座位读取：供“按座位遍历车辆”的原版代码使用（便利列表、全满服务、
    /// 洗车、修理店、车辆物品查找等）。
    ///
    /// 行为：<paramref name="address"/> 是原版 <c>ldrsb [座位表, 下标]</c> 的有效地址。
    /// 若该位置属于可共乘车辆，且下标更小的乘员已经记录了同一辆车，则返回 -1
    /// （<see cref="uint.MaxValue"/>，与原版“未乘车”一致），让调用方按原有分支跳过；
    /// 否则返回原座位字节（有符号车辆槽位）。
    ///
    /// 注意：不要用在“判断某个角色是否乘车”或“把结果写回某角色座位”的地方，
    /// 那些地方需要真实的座位值。无论返回什么，本方法都不修改座位表。
    /// </summary>
    public static uint ReadMenuVehicle(uint address)
    {
        const uint assignments = 0x0219F804;
        byte vehicle = ARM9.Memory.Read8(address);
        uint member = address - assignments;
        if (member < 3 && CanShareNumberedVehicle(vehicle))
        {
            // 同车只让座位表中最靠前（下标最小）的乘员作为该车的代表被遍历到。
            for (uint earlierMember = 0; earlierMember < member; earlierMember++)
            {
                if (ARM9.Memory.Peek<byte>(assignments + earlierMember) == vehicle)
                    return uint.MaxValue;
            }
        }
        return (uint)(sbyte)vehicle;
    }

    /// <summary>
    /// 地图载具对象表（<c>0x0219CEAC</c>，步长 <c>0x140</c>）共 15 项，
    /// 车辆槽位下标为 0~14。其中 0~11 是普通战车，12~14 是出租车等特殊载具。
    /// </summary>
    public const int MaxVehicleSlots = 15;

    /// <summary>
    /// 该车辆槽位是否允许人类共乘（同时用于过滤座位表中的重复车辆）。
    /// 槽位 0、2、8 对应 01、03、09 号车，是原版固定单座的摩托，不参与共乘；
    /// 其余槽位（含 12~14 的出租车）在开关打开时允许保留重复的乘员座位记录。
    /// </summary>
    public static bool CanShareNumberedVehicle(int slot) =>
        Enabled && IsShareableVehicleSlot(slot);

    /// <summary>不依赖本地共乘开关，判断某车辆编号本身是否为可共乘非摩托载具（供联机 PvP 对称适配）。</summary>
    public static bool IsShareableVehicleSlot(int slot) =>
        slot is >= 0 and < MaxVehicleSlots && !IsMotorcycle(slot);

    /// <summary>原版固定单座的摩托槽位（01 / 03 / 09 号车）。</summary>
    private static bool IsMotorcycle(int slot) => slot is 0 or 2 or 8;

    /// <summary>
    /// 各车座位上限（按内部车辆槽位 0..14）。默认 4；摩托固定 1 席。
    /// 由宿主在启动时按配置写入（重启生效），运行期只读。
    /// </summary>
    private static readonly int[] s_seatLimits = CreateDefaultSeatLimits();

    private static int[] CreateDefaultSeatLimits()
    {
        var limits = new int[MaxVehicleSlots];
        Array.Fill(limits, 4);
        return limits;
    }

    /// <summary>由宿主按配置写入；每项裁剪到 1..4，摩托固定 1。</summary>
    public static void SetSeatLimits(ReadOnlySpan<int> limits)
    {
        for (int i = 0; i < s_seatLimits.Length; i++)
            s_seatLimits[i] = i < limits.Length ? Math.Clamp(limits[i], 1, 4) : 4;
    }

    /// <summary>指定车辆槽位的座位上限；非法槽位返回 0。</summary>
    public static int SeatLimit(int slot) =>
        slot >= 0 && slot < MaxVehicleSlots ? (IsMotorcycle(slot) ? 1 : s_seatLimits[slot]) : 0;

    /// <summary>
    /// 共用的「能否新增乘员」判断。<paramref name="currentOccupants"/> 是目标车当前乘员数
    /// （三名人类 + 狗；牵引记录单独存放，不占乘员席）。关闭共乘时保持原版行为。
    /// 只拒绝「再上人」，不改动已超员存档的现有座位。
    /// </summary>
    public static bool CanAddPassenger(int vehicle, int currentOccupants)
    {
        if (!Enabled) return true;
        if (vehicle < 0 || vehicle >= MaxVehicleSlots) return false;
        if (IsMotorcycle(vehicle)) return currentOccupants == 0;
        return currentOccupants < s_seatLimits[vehicle];
    }
}
