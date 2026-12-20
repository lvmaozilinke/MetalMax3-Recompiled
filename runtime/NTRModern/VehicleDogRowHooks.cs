namespace NTRModern;

/// <summary>
/// 乘降菜单「狗行」钩子：让第 4 名队伍成员（狗）在乘车界面左侧列表里占一整行，
/// 位置排在「牵引」行之前，上下车表现与人类行完全一致（不是叠加层）。
///
/// 原版实现要点：
/// - 乘降菜单由 <c>FUN_0207A2DC</c> 构建。它只遍历队伍表 <c>0x0219F7F4</c> 的前 3 项，
///   并且会跳过角色类型 <c>0x0F</c>（狗），所以狗从来不出现在这个列表里。
/// - 面板（类型 <c>0x19</c>）的子元素个数来自 <c>FUN_02073724</c>，原版返回 11：
///   5 个行元素（全员搭乘 + 3 个人类行 + 牵引行）加 6 个非行元素。
/// - 面板类型表 <c>0x020EFAFC</c> 只有 4 项（<c>0x17/0x17/0x18/0x19</c>），
///   没有「6 行」的面板类型，因此必须在宿主侧把 <c>0x19</c> 扩成 6 个行元素。
///
/// 本类只提供「判断」与「地址换算」，真正的内存改动分别落在：
/// - 宿主侧 <c>MetalMax3.Experimental.VehicleDogRow</c>（面板扩容、行 Y 坐标）；
/// - <c>tools/CheatPatches/arm9_cheats.patch</c>（构建函数与行选择函数的分支）。
/// </summary>
public static class VehicleDogRowHooks
{
    /// <summary>队伍成员表（4 项，有符号字节，-1 为空位）。</summary>
    public const uint PartyTable = 0x0219F7F4;

    /// <summary>角色记录表，步长 <see cref="CharStride"/>；<c>+0xC</c> 是角色类型。</summary>
    public const uint CharRecords = 0x021A0BCC;

    /// <summary>角色记录步长。</summary>
    public const uint CharStride = 0x70;

    /// <summary>原版已提交座位表：前 3 字节是人类，第 4 字节是牵引记录。</summary>
    public const uint CommittedSeats = 0x0219F804;

    /// <summary>原版待定座位表（菜单里选中的值，关闭菜单时才提交）。</summary>
    public const uint PendingSeats = 0x021A4830;

    /// <summary>狗的座位字节（自建，紧跟原版座位表，值域与人类座位一致，-1 为步行）。</summary>
    public const uint DogSeat = 0x0219F808;

    /// <summary>乘降菜单的行数（构建函数写入，行选择函数读取）。</summary>
    public const uint RowCount = 0x021A4870;

    /// <summary>菜单状态块（<c>+0x78</c> 是当前模式，<c>+0x30</c> 是光标行）。</summary>
    public const uint MenuState = 0x021A47F0;

    /// <summary>乘降菜单行列表的模式值。</summary>
    public const uint BoardingListMode = 0x26;

    /// <summary>乘降菜单选车／确认子面板的模式值。</summary>
    public const uint BoardingSubMode = 0x2D;

    /// <summary>狗的角色类型值。</summary>
    public const uint DogCharType = 0x0F;

    /// <summary>狗固定占队伍表第 4 项（下标 3）。</summary>
    public const uint DogPartyIndex = 3;

    /// <summary>狗行在面板里的行号：全员搭乘占 0，人类行占 1~3，狗行占 4，牵引行占 5。</summary>
    public const uint DogRow = 4;

    /// <summary>牵引行在面板里的行号（启用狗行时）。</summary>
    public const uint TowRow = 5;

    /// <summary>启用狗行时的总行数。</summary>
    public const uint RowsWithDog = 6;

    /// <summary>乘降面板的元素类型（5 行面板，宿主会把它扩成 6 个行元素）。</summary>
    public const uint PanelType = 0x19;

    /// <summary>狗行总开关，由 <c>ExperimentalFeatures</c> 按配置与 ROM 哈希设置。</summary>
    public static bool Enabled { get; set; }

    /// <summary>
    /// 「允许狗上车」子开关。关闭后狗行不出现、狗的座位每帧复核回步行；
    /// 默认关闭，由 <c>ExperimentalFeatures</c> 按设置写入。
    /// </summary>
    public static bool AllowDogVehicle { get; set; } = false;

    private static bool s_latched;

    /// <summary>
    /// 狗行当前是否生效：开关打开，且队伍表第 4 项确实是一只狗。
    /// 关掉开关或队伍里没有狗时，所有钩子都退回原版行为。
    /// </summary>
    /// <remarks>
    /// 面板元素在整局游戏里只创建一次（<c>FUN_0206BF14</c> 会复用已有对象），
    /// 扩成 6 行后不能再退回 5 行，所以这里用闩锁：只要本局见过狗，之后就一直按 6 行布局。
    /// 狗离队时第 4 行会留空，但不会让牵引行和狗行抢同一个槽位。
    /// </remarks>
    public static bool DogRowActive
    {
        get
        {
            if (!Enabled || !AllowDogVehicle)
            {
                s_latched = false;
                return false;
            }
            if (PartyHasDog()) s_latched = true;
            return s_latched;
        }
    }

    /// <summary>队伍表第 4 项是不是一只有效的狗。</summary>
    public static bool PartyHasDog()
    {
        int id = ARM9.Memory.Peek<sbyte>(PartyTable + DogPartyIndex);
        if (id < 0 || id >= 0x20) return false;
        return ARM9.Memory.Peek<byte>(CharRecords + (uint)id * CharStride + 0xC) == DogCharType;
    }

    /// <summary>
    /// 构建函数遍历队伍表时的上界：原版是 3（只看前 3 位人类），启用狗行后是 4。
    /// </summary>
    public static uint PartyScanLimit => DogRowActive ? 4u : 3u;

    /// <summary>
    /// 构建函数统计/建行时是否要跳过「类型 0x0F」的角色。
    /// 原版一律跳过；启用狗行后只跳过前 3 位里的狗（正常队伍不会有），第 4 位的狗要保留。
    /// </summary>
    public static bool SkipDogType(uint partyIndex) => !(DogRowActive && partyIndex == DogPartyIndex);

    /// <summary>
    /// 构建函数统计出的人类数。启用狗行时固定为 4（3 人类 + 狗），
    /// 这样牵引行稳定落在第 6 行、总行数稳定为 6；队伍前 3 位有缺员时宁可留空行，
    /// 也不让牵引行和狗行抢同一个槽位。
    /// </summary>
    public static uint MenuHumanCount(uint counted) => DogRowActive ? 4u : counted;

    /// <summary>
    /// 面板类型表 <c>0x020EFAFC</c> 的查表结果修正：表只有 4 项，
    /// 人类数为 4 时查到的 0 是无效类型，启用狗行时复用 5 行面板类型 <c>0x19</c>。
    /// </summary>
    public static uint MenuPanelType(uint lookedUp) => DogRowActive ? PanelType : lookedUp;

    /// <summary>
    /// 构建函数按队伍下标读取「待定座位」时用：人类读原版待定表，
    /// 第 4 位的狗读狗座位字节（原版 <c>pend[3]</c> 是牵引记录，不能给狗用）。
    /// 共乘优化：已乘车成员未被改动时原版把待定值置 -2（显示为「不乘坐」），
    /// 但提交写回会保留其已提交座位，所以这里同步显示已提交座位，避免界面与结果不一致。
    /// 玩家显式选「不乘坐」会写入 -1，仍正常显示为「不乘坐」。
    /// </summary>
    public static uint ReadPendingForPartyIndex(uint partyIndex)
    {
        if (DogRowActive && partyIndex == DogPartyIndex)
        {
            // 狗座位是「选中即生效」的单一字节，没有独立的待定值。
            // 面板显示跟随 1 号人类的待定状态：全员下车态(pending[0]=-1)时狗也显示「不乘坐」，
            // 确认 OK 态(pending[0]>=0)时显示狗的实际座位。这样打开面板默认全员下车，
            // 狗行也显示不乘坐，而狗的实际座位(DogSeat)不变；按 Y 切到确认 OK 才显示实际座位。
            // 这样狗行显示/待定始终与人类三行同步。
            sbyte first = ARM9.Memory.Peek<sbyte>(PendingSeats);
            if (first < 0) return 0xFFFFFFFFu;
            return (uint)(int)ARM9.Memory.Peek<sbyte>(DogSeat);
        }
        int seat = (sbyte)ARM9.Memory.Read8(PendingSeats + partyIndex);
        if (Enabled && seat == -2)
        {
            int committed = LiveSeatForPartyIndex(partyIndex);
            if (committed >= 0) seat = committed;
        }
        return (uint)(int)seat;
    }

    /// <summary>当前光标行是否是狗行。</summary>
    public static bool IsDogRow(uint row) => DogRowActive && row == DogRow;

    /// <summary>按队伍下标判断是不是狗（第 4 位成员）。选车列表构建处拿到的就是队伍下标。</summary>
    public static bool IsDogPartyIndex(uint partyIndex) => DogRowActive && partyIndex == DogPartyIndex;

    /// <summary>
    /// 行对应的「已提交座位」地址。人类行读原版座位表，狗行读狗座位字节。
    /// </summary>
    public static uint SeatAddressForRow(uint row) =>
        IsDogRow(row) ? DogSeat : CommittedSeats + row - 1;

    /// <summary>
    /// 行对应的「待定座位」地址。人类行写原版待定表，狗行直接写狗座位字节
    /// （狗座位是自建的，没有原版提交步骤，选中即生效）。
    /// </summary>
    public static uint PendingAddressForRow(uint row) =>
        IsDogRow(row) ? DogSeat : PendingSeats + row - 1;

    /// <summary>乘降菜单（含选车／确认子面板）当前是否打开。</summary>
    public static bool BoardingMenuOpen
    {
        get
        {
            uint mode = ARM9.Memory.Peek<uint>(MenuState + 0x78);
            return mode == BoardingListMode || mode == BoardingSubMode;
        }
    }

    /// <summary>
    /// 狗能不能坐这辆车：狗不会开车，必须跟人坐有人的车。
    /// 车上没有任何人类乘员（或者只剩不可共乘的摩托）时返回 false。
    /// 菜单打开期间同时看「待定座位」，否则人类刚在菜单里选的车会让狗立刻被复核下车。
    /// </summary>
    public static bool CanDogRide(int vehicle)
    {
        if (!VehiclePassengerHooks.CanShareNumberedVehicle(vehicle)) return false;
        if (BoardingMenuOpen)
        {
            // 菜单打开期间按「提交后实际座位」判断：-1（不乘坐）会下车，-2（未改动）沿用已提交座位。
            for (uint i = 0; i < 3; i++)
                if (EffectivePendingSeat(i) == vehicle) return true;
            return false;
        }
        for (uint i = 0; i < 3; i++)
            if (ARM9.Memory.Peek<sbyte>(CommittedSeats + i) == vehicle) return true;
        return false;
    }

    /// <summary>
    /// 行对应的「已提交座位」值。人类行读原版座位表，狗行读狗座位字节
    /// （原版 <c>seats[3]</c> 是牵引记录，不能给狗用）。
    /// </summary>
    public static uint ReadCommittedSeatForRow(uint row) =>
        !Enabled
            ? (uint)(sbyte)ARM9.Memory.Read8(CommittedSeats + row - 1)
            : IsDogRow(row)
            ? (uint)ARM9.Memory.Peek<sbyte>(DogSeat)
            : (uint)LiveSeatForPartyIndex(row - 1);

    /// <summary>
    /// 给狗行生成选车列表：只列「已经有人的可共乘车辆」。
    /// 返回写入的条目数，原版随后会在该位置补上「不乘车」项并把余下位置填成空。
    /// </summary>
    public static uint BuildDogVehicleList(uint listBase)
    {
        uint count = 0;
        for (int slot = 0; slot < VehiclePassengerHooks.MaxVehicleSlots; slot++)
        {
            if (!CanDogRide(slot)) continue;
            ARM9.Memory.Write8(listBase + count, (byte)(sbyte)slot);
            count++;
        }
        return count;
    }

    /// <summary>
    /// 把狗的座位按当前人类座位复核一遍：车上没人就把狗放回步行。
    /// 返回复核后的座位值。
    /// </summary>
    public static int RevalidateDogSeat()
    {
        int current = ARM9.Memory.Peek<sbyte>(DogSeat);
        if (current < 0) return current;
        if (CanDogRide(current)) return current;
        ARM9.Memory.Poke<sbyte>(DogSeat) = -1;
        return -1;
    }

    /// <summary>
    /// 提交乘降菜单时的警告消息号（宿主拦截后显示提示并阻止提交）。
    /// 取一个远大于原版消息号表的值作为哨兵，避免与真实消息号冲突。
    /// </summary>
    public const uint DogAloneWarningId = 0x7F00D0EFu;

    /// <summary>座位上限提交拦截：某辆车新增乘员后超过上限时的警告消息号。</summary>
    public const uint SeatLimitWarningId = 0x7F00D0F0u;

    /// <summary>乘降行号 → 队伍成员下标的映射表（0x0219C12C，按 行号-1 索引）。</summary>
    public const uint RowMemberMap = 0x0219C12Cu;

    /// <summary>成员/车辆混合记录表基址，步长 0x140（0~3 是队伍成员，5+ 是车辆槽）。</summary>
    public const uint MemberStructs = 0x0219C9ACu;

    public const uint MemberStructStride = 0x140u;

    /// <summary>成员状态字偏移；bit9 表示「该成员当前在车上」。</summary>
    public const uint MemberStatusOffset = 0x100u;

    public const uint InVehicleStatusBit = 1u << 9;

    /// <summary>调试追踪开关（环境变量 MM3_DOGTRACE=1）。</summary>
    public static bool TraceEnabled =>
        Environment.GetEnvironmentVariable("MM3_DOGTRACE") == "1";

    public static void Trace(string message)
    {
        if (TraceEnabled) Console.Error.WriteLine("[DOGTRACE] " + message);
    }

    /// <summary>行号（1 基）对应成员的状态字地址。</summary>
    public static uint MemberStatusAddressForRow(uint row)
    {
        int member = (sbyte)ARM9.Memory.Read8(RowMemberMap + row - 1);
        return MemberStructs + (uint)member * MemberStructStride + MemberStatusOffset;
    }

    private static bool s_bypassInVehicleCheck;
    private static bool s_savedReseatContext;
    private static readonly sbyte[] s_savedPartyVehicles = new sbyte[4];
    private static readonly uint[] s_savedVehicleMasks = new uint[4];
    private static uint s_savedFlags3c;

    /// <summary>
    /// 原版 FUN_020606A8 在「成员状态字 bit9=1（已在车上）」时会拒绝所有车辆槽，
    /// 直接选车时临时放宽这一条，让已乘车队员也能像步行时一样枚举可乘车辆。
    /// </summary>
    public static bool BypassInVehicleRejection => s_bypassInVehicleCheck;

    /// <summary>乘降菜单里「各成员当前车辆」数组（-1 为步行），原版用它跳过已被占用的车辆槽。</summary>
    public const uint PartyVehicles = 0x0219C0D8u;

    /// <summary>候选车辆缓存字（bit31 为有效标记，低位为可用车辆槽位图）。</summary>
    public const uint VehicleCandidateCache = 0x0219C078u + 0x3Cu;

    /// <summary>
    /// 开始为人类行（含步行与已乘车）构建直接改选列表。
    /// 原版候选车枚举会排除「已被人占用」（<see cref="PartyVehicles"/>）的车辆槽并复用缓存；
    /// 共乘下步行成员也要能选到别人正在坐的车，所以不管该成员当前是否乘车，
    /// 都临时按全员步行来枚举并清掉缓存。
    /// <paramref name="rowIndex"/> 是传给 FUN_02060A1C 的索引（行号-1，人类行 0~2）。
    /// 返回 true 表示已临时改内存，结束后必须调用 <see cref="EndDirectReseatQuery"/> 还原。
    /// </summary>
    public static bool BeginDirectReseatQuery(uint rowIndex)
    {
        if (!Enabled || rowIndex > 2) return false;
        uint row = rowIndex + 1;
        s_bypassInVehicleCheck = true;
        for (uint i = 0; i < 4; i++)
            s_savedPartyVehicles[i] = ARM9.Memory.Peek<sbyte>(PartyVehicles + i);
        s_savedFlags3c = ARM9.Memory.Peek<uint>(VehicleCandidateCache);
        for (uint i = 0; i < 4; i++)
            s_savedVehicleMasks[i] = ARM9.Memory.Peek<uint>(0x0219C1D8u + i * 4u);
        s_savedReseatContext = true;
        // 原版枚举候选车时会跳过「已被人占用」的车辆槽（0x0219C0D8）并缓存结果；
        // 直接改选允许换乘/并入已有乘员的车辆，所以临时按全员步行来枚举并清掉缓存。
        for (uint i = 0; i < 4; i++)
            ARM9.Memory.Poke<sbyte>(PartyVehicles + i) = -1;
        ARM9.Memory.Poke<uint>(VehicleCandidateCache) = 0;
        Trace($"BeginDirectReseatQuery row={row} statusWord={ARM9.Memory.Peek<uint>(MemberStatusAddressForRow(row)):X8} flags3c={s_savedFlags3c:X8} " +
              $"c0d8=[{s_savedPartyVehicles[0]},{s_savedPartyVehicles[1]},{s_savedPartyVehicles[2]},{s_savedPartyVehicles[3]}] " +
              $"c078_1e={ARM9.Memory.Peek<ushort>(0x0219C078 + 0x1E):X4} c178_60={ARM9.Memory.Peek<uint>(0x0219C178 + 0x60):X8}");
        return true;
    }

    /// <summary>还原 <see cref="BeginDirectReseatQuery"/> 临时改动的内存。</summary>
    public static void EndDirectReseatQuery()
    {
        if (s_savedReseatContext)
        {
            for (uint i = 0; i < 4; i++)
                ARM9.Memory.Poke<sbyte>(PartyVehicles + i) = s_savedPartyVehicles[i];
            ARM9.Memory.Poke<uint>(VehicleCandidateCache) = s_savedFlags3c;
            for (uint i = 0; i < 4; i++)
                ARM9.Memory.Poke<uint>(0x0219C1D8u + i * 4u) = s_savedVehicleMasks[i];
            s_savedReseatContext = false;
        }
        s_bypassInVehicleCheck = false;
    }

    /// <summary>每帧兜底清理（避免异常返回路径把临时改动留在内存里）。</summary>
    public static void ResetDirectReseatQuery() => EndDirectReseatQuery();

    private static string s_lastTransition = "";

    /// <summary>调试：状态（菜单模式/座位表/狗座位）变化时打印一行。</summary>
    public static void TraceTransition()
    {
        if (!TraceEnabled) return;
        string cur =
            $"mode={ARM9.Memory.Peek<uint>(MenuState + 0x78):X} " +
            $"cur={ARM9.Memory.Peek<uint>(MenuState + 0x30)} " +
            $"committed=[{ARM9.Memory.Peek<sbyte>(CommittedSeats)},{ARM9.Memory.Peek<sbyte>(CommittedSeats + 1)},{ARM9.Memory.Peek<sbyte>(CommittedSeats + 2)}] " +
            $"pending=[{ARM9.Memory.Peek<sbyte>(PendingSeats)},{ARM9.Memory.Peek<sbyte>(PendingSeats + 1)},{ARM9.Memory.Peek<sbyte>(PendingSeats + 2)}] " +
            $"tow=[{ARM9.Memory.Peek<sbyte>(CommittedSeats + 3)},{ARM9.Memory.Peek<sbyte>(PendingSeats + 3)},{ARM9.Memory.Peek<sbyte>(LiveSeats + 3)}] " +
            $"dogSeat={ARM9.Memory.Peek<sbyte>(DogSeat)} " +
            $"c0d8=[{ARM9.Memory.Peek<sbyte>(PartyVehicles)},{ARM9.Memory.Peek<sbyte>(PartyVehicles + 1)},{ARM9.Memory.Peek<sbyte>(PartyVehicles + 2)},{ARM9.Memory.Peek<sbyte>(PartyVehicles + 3)}]";
        if (cur == s_lastTransition) return;
        s_lastTransition = cur;
        Console.Error.WriteLine("[DOGTRACE] state " + cur);
    }

    /// <summary>调试：打印乘降菜单/选车列表关键状态（MM3_DOGTRACE=1 时生效）。</summary>
    public static void TraceMenuState(string tag)
    {
        if (!TraceEnabled) return;
        int[] committed = new int[3];
        int[] pending = new int[3];
        uint[] status = new uint[3];
        for (uint i = 0; i < 3; i++)
        {
            committed[i] = ARM9.Memory.Peek<sbyte>(CommittedSeats + i);
            pending[i] = ARM9.Memory.Peek<sbyte>(PendingSeats + i);
            status[i] = ARM9.Memory.Peek<uint>(MemberStatusAddressForRow(i + 1));
        }
        Console.Error.WriteLine(
            $"[DOGTRACE] {tag} mode={ARM9.Memory.Peek<uint>(MenuState + 0x78):X} " +
            $"committed=[{string.Join(",", committed)}] pending=[{string.Join(",", pending)}] " +
            $"dogSeat={ARM9.Memory.Peek<sbyte>(DogSeat)} status=[{string.Join(",", Array.ConvertAll(status, v => v.ToString("X8")))}]");
        if (TraceEnabled)
        {
            var slots = new List<string>();
            for (int slot = 0; slot < 15; slot++)
            {
                uint e = 0x0219C49Cu + (uint)slot * 16u;
                slots.Add($"{slot}:{ARM9.Memory.Peek<ushort>(e):X4}/{ARM9.Memory.Peek<ushort>(e + 2):X4}");
            }
            Console.Error.WriteLine(
                $"[DOGTRACE] {tag} c0d8=[{ARM9.Memory.Peek<sbyte>(0x0219C0D8)},{ARM9.Memory.Peek<sbyte>(0x0219C0D9)},{ARM9.Memory.Peek<sbyte>(0x0219C0DA)},{ARM9.Memory.Peek<sbyte>(0x0219C0DB)}] " +
                $"c078_1e={ARM9.Memory.Peek<ushort>(0x0219C078 + 0x1E):X4} c49c=[{string.Join(" ", slots)}]");
        }
    }

    /// <summary>调试：打印刚构建出的选车列表。</summary>
    public static void TraceReseatList(string tag, uint count, uint listBase)
    {
        if (!TraceEnabled) return;
        var seats = new List<int>();
        for (uint i = 0; i < count && i < 18; i++)
            seats.Add(ARM9.Memory.Peek<sbyte>(listBase + i));
        Console.Error.WriteLine(
            $"[DOGTRACE] {tag} count={count} dogSeat={ARM9.Memory.Peek<sbyte>(DogSeat)} " +
            $"committed=[{ARM9.Memory.Peek<sbyte>(CommittedSeats)},{ARM9.Memory.Peek<sbyte>(CommittedSeats + 1)},{ARM9.Memory.Peek<sbyte>(CommittedSeats + 2)}] " +
            $"pending=[{ARM9.Memory.Peek<sbyte>(PendingSeats)},{ARM9.Memory.Peek<sbyte>(PendingSeats + 1)},{ARM9.Memory.Peek<sbyte>(PendingSeats + 2)}] " +
            $"flags3c={ARM9.Memory.Peek<uint>(0x0219C078 + 0x3C):X8} flags60={ARM9.Memory.Peek<uint>(0x0219C178 + 0x60):X8} " +
            $"list=[{string.Join(",", seats)}]");
    }

    /// <summary>调试：打印成员状态字（用于确认 bit9 是否因乘车置位）。</summary>
    public static void TraceMemberStatus(string tag)
    {
        if (!TraceEnabled) return;
        var vals = new List<string>();
        for (uint i = 0; i < 3; i++)
            vals.Add($"{ARM9.Memory.Peek<uint>(MemberStatusAddressForRow(i + 1)):X8}");
        Console.Error.WriteLine($"[DOGTRACE] {tag} status=[{string.Join(",", vals)}]");
    }

    /// <summary>
    /// 方案一：已乘车的队员行与狗行按 A 时也直接进入「选车列表」流程，
    /// 不再走原版只能选「下来/保持不动」的两项面板。
    /// 仅处理队伍行（1~4），「全员下车」和牵引行保持原版。
    /// </summary>
    public static bool AllowDirectReseat(uint row) =>
        Enabled && row >= 1 && row <= DogRow;

    /// <summary>
    /// 人类行选中车辆后（FUN_02080DE0 写回待定座位处）检查：若选中的正是当前「牵引」车辆，
    /// 自动解除牵引（待定牵引写 -1），这样可以直接把队员换乘到被牵引的车上，
    /// 不用先到牵引行选「不牵引」并保存。
    /// </summary>
    public static void OnHumanSeatSelected(uint row, int seat)
    {
        if (!Enabled || row < 1 || row > 3 || seat < 0) return;
        if (ARM9.Memory.Peek<sbyte>(PendingSeats + 3) == seat)
        {
            ARM9.Memory.Write8(PendingSeats + 3, 0xFF);
            Trace($"autoClearTow row={row} seat={seat}");
        }
    }

    /// <summary>
    /// 「全员下车」批量动作（菜单里按 Y / 第一行「全员下车」）逐个人类成员写待定座位。
    /// 原版给已在车上的成员写 -2（提交时下车），但共乘补丁里 -2 已表示
    /// 「未改动、沿用已提交座位」，所以这里改写成 -1（不乘坐）：界面显示与提交结果一致。
    /// </summary>
    public static void OnGroupDismountMember(uint partyIndex)
    {
        if (partyIndex > 2) return;
        sbyte pending = Enabled ? (sbyte)-1 : (sbyte)-2;
        ARM9.Memory.Write8(PendingSeats + partyIndex, unchecked((byte)pending));
        Trace($"groupDismountMember party={partyIndex} pending={pending}");
    }

    /// <summary>
    /// 「全员下车」切换时不再真写狗座位：狗行显示已通过 ReadPendingForPartyIndex
    /// 跟随人类待定值（全员下车态显示「不乘坐」、确认 OK 态显示实际座位）。
    /// 这样 Y 只是显示切换，狗的实际座位保留，切回确认 OK 时还能显示出来。
    /// 狗真正下车由玩家在狗行主动选「不乘坐」或提交流程处理。
    /// </summary>
    public static void DismountDogOnGroupDismount()
    {
        Trace("groupDismount dog hook (display-only, no actual write)");
    }

    /// <summary>
    /// 乘降面板打开时（FUN_0207D454 初始化完待定表、调用 FUN_0207A2DC 建行之前）重算人类行的待定值：
    /// - 已提交座位 &gt;= 0 的在乘成员直接写已提交座位（界面显示当前车、提交保持原座位）；
    /// - 步行成员写 -1（不乘坐），覆盖原版「记忆上次车辆 / 自动分配空闲车」的残留。
    /// 不再使用 -2：原版全员上下车切换（Y）直接按待定值判断是否全员在乘，
    /// 写 -2 会被当成未乘车，导致第一次按 Y 变成「全员搭乘」、按两次才下车。
    /// </summary>
    /// <summary>实际生效的座位：已提交表(f804)非负时优先，否则看场景座位表(f7fc)。</summary>
    public const uint LiveSeats = 0x0219F7FC;

    public static int LiveSeatForPartyIndex(uint partyIndex)
    {
        int committed = (sbyte)ARM9.Memory.Read8(CommittedSeats + partyIndex);
        if (committed >= 0) return committed;
        return (sbyte)ARM9.Memory.Read8(LiveSeats + partyIndex);
    }

    public static void NormalizePendingForMenuOpen()
    {
        if (!Enabled) return;
        // 面板打开时默认「全员下车」：3 个人类 + 牵引全部写 -1（不乘坐/不牵引）。
        // 这只是待定显示，不动已提交/实际座位，人仍在车上；按 Y 触发原版 toggle 后才按实际座位分配。
        for (uint i = 0; i < 3; i++)
            ARM9.Memory.Poke<sbyte>(PendingSeats + i) = -1;
        ARM9.Memory.Poke<sbyte>(PendingSeats + 3) = -1;
        Trace("normalizePending all-dismount");
    }

    /// <summary>
    /// 打开选车列表时把「当前乘坐的车」和「当前被牵引的车」补进候选列表（若原版列表没列出）。
    /// 被牵引的车尤其重要：原版 FUN_020606A8 的过滤读已提交牵引表 0x0219F804+3，
    /// 而牵引可能只在实际生效表 0x0219F7FC+3 里有值，导致被牵引车被当成普通车过滤掉，
    /// 玩家无法把队员换乘到它上面。这里无条件补上，提交阶段再由原版校验判断合法性。
    /// <paramref name="row"/> 是 1 基行号（1~3 人类，4 狗，5 牵引）。
    /// </summary>
    public static uint IncludeCurrentVehicleInList(uint listBase, uint row, uint count)
    {
        if (!Enabled || count >= 0x11) return count;

        // 1) 当前乘坐的车（仅人类行，避免狗/牵引行重复补同一辆）。
        if (row >= 1 && row <= 3)
        {
            int seat = LiveSeatForPartyIndex(row - 1);
            if (seat >= 0)
            {
                bool found = false;
                for (uint i = 0; i < count; i++)
                    if (ARM9.Memory.Peek<sbyte>(listBase + i) == seat) { found = true; break; }
                if (!found && count < 0x11)
                {
                    ARM9.Memory.Poke<sbyte>(listBase + count) = (sbyte)seat;
                    count++;
                }
            }
        }

        // 1b) 所有「当前有人乘坐的车」都补进列表：06 这类车在换地图后可能被原版距离/可见性
        // 过滤排除，但上面有人坐着说明它就在身边；狗行没有当前车，靠这一步才能选到 06。
        // 合法性（狗不能独自留车、有人开的车不能牵引等）仍交给提交阶段校验。
        for (uint member = 0; member < 3; member++)
        {
            int occupied = LiveSeatForPartyIndex(member);
            if (occupied < 0) continue;
            bool found = false;
            for (uint i = 0; i < count; i++)
                if (ARM9.Memory.Peek<sbyte>(listBase + i) == occupied) { found = true; break; }
            if (!found && count < 0x11)
            {
                ARM9.Memory.Poke<sbyte>(listBase + count) = (sbyte)occupied;
                count++;
                Trace($"includeOccupiedVehicle row={row} seat={occupied}");
            }
        }

        // 2) 当前被牵引的车：优先实际生效表，回退已提交表。
        int tow = (sbyte)ARM9.Memory.Read8(LiveSeats + 3);
        if (tow < 0) tow = (sbyte)ARM9.Memory.Read8(CommittedSeats + 3);
        if (tow >= 0)
        {
            bool found = false;
            for (uint i = 0; i < count; i++)
                if (ARM9.Memory.Peek<sbyte>(listBase + i) == tow) { found = true; break; }
            if (!found && count < 0x11)
            {
                ARM9.Memory.Poke<sbyte>(listBase + count) = (sbyte)tow;
                count++;
                Trace($"includeTowVehicle row={row} seat={tow}");
            }
        }
        return count;
    }

    /// <summary>
    /// 提交写回循环（L_02081632）遇到待定值 -2 时原版一律往已提交表写 -1（下车）。
    /// 共乘优化下，本次未改动（-2）的已乘车成员保留原已提交座位；
    /// 玩家主动选「不乘坐」会往待定表写 -1，仍按下车处理。仅限人类三行，牵引记录不变。
    /// </summary>
    public static bool PreserveCommittedSeat(int pendingSeat, uint partyIndex) =>
        Enabled && partyIndex < 3 && pendingSeat == -2;

    /// <summary>
    /// 待定座位表里第 <paramref name="partyIndex"/> 位人类本次提交后的实际座位：
    /// -2 表示沿用已提交值，其余负值按步行处理。
    /// </summary>
    public static int EffectivePendingSeat(uint partyIndex)
    {
        int seat = ARM9.Memory.Peek<sbyte>(PendingSeats + partyIndex);
        if (seat == -2) seat = LiveSeatForPartyIndex(partyIndex);
        return seat < 0 ? -1 : seat;
    }

    /// <summary>
    /// 确认提交前检查：根据本次待定座位（含 -2 沿用已提交值），
    /// 狗是否被单独留在一辆没有任何人类乘员的车上。
    /// </summary>
    public static bool DogLeftAloneAtSubmit()
    {
        if (!Enabled) return false;
        // 面板显示态优先：全员下车态（1 号人类待定 <0，狗行显示「不乘坐」）时，
        // 狗应随全员一起真正下车，不能因为「实际座位还在车上」而误判为狗单独留车。
        // 这样显示与校验一致：狗行没选车就不弹「只有狗狗是无法驾驶的啊！」。
        bool allDismount = true;
        for (uint i = 0; i < 3; i++)
            if (ARM9.Memory.Peek<sbyte>(PendingSeats + i) != -1) { allDismount = false; break; }
        if (allDismount)
        {
            int actual = ARM9.Memory.Peek<sbyte>(DogSeat);
            if (actual >= 0)
            {
                ARM9.Memory.Poke<sbyte>(DogSeat) = -1;
                Trace($"dog dismount with all-dismount submit: {actual}->-1");
            }
            return false;
        }
        // 确认 OK 态：狗行显示实际座位，按原版语义校验是否单独留在一辆空车上。
        int dog = ARM9.Memory.Peek<sbyte>(DogSeat);
        if (dog < 0) return false;
        for (uint i = 0; i < 3; i++)
            if (EffectivePendingSeat(i) == dog) return false;
        return true;
    }

    /// <summary>
    /// 提交前按各车座位上限复核：只拒绝「新增乘员使车辆超过上限」的提交。
    /// 旧存档已超员时，只要没人再上车（车位没有新增），就保留现有座位放行。
    /// 牵引记录单独存放，不占乘员席；狗占一席。
    /// </summary>
    public static bool SeatLimitExceededAtSubmit()
    {
        if (!VehiclePassengerHooks.Enabled) return false;
        const int slots = VehiclePassengerHooks.MaxVehicleSlots;
        Span<int> before = stackalloc int[slots];
        Span<int> after = stackalloc int[slots];

        // 提交前的实际座位（牵引记录 +3 不计入）。
        for (uint i = 0; i < 3; i++)
        {
            int seat = LiveSeatForPartyIndex(i);
            if (seat >= 0 && seat < slots) before[seat]++;
        }
        int dog = (sbyte)ARM9.Memory.Peek<sbyte>(DogSeat);
        if (dog >= 0 && dog < slots) before[dog]++;

        // 提交后的待定座位：狗仍随全员下车时不计入，-2 沿用当前座位。
        bool dogOff = AllHumansDismount();
        for (uint i = 0; i < 3; i++)
        {
            int seat = EffectivePendingSeat(i);
            if (seat >= 0 && seat < slots) after[seat]++;
        }
        int dogAfter = dogOff ? -1 : dog;
        if (dogAfter >= 0 && dogAfter < slots) after[dogAfter]++;

        // 摩托固定一席；其余车辆由配置决定上限。新增超过上限才拦截。
        for (int slot = 0; slot < slots; slot++)
        {
            if (before[slot] >= after[slot]) continue;
            if (!VehiclePassengerHooks.CanAddPassenger(slot, after[slot] - 1)) return true;
        }
        return false;
    }

    private static bool AllHumansDismount()
    {
        for (uint i = 0; i < 3; i++)
            if (ARM9.Memory.Peek<sbyte>(PendingSeats + i) != -1) return false;
        return true;
    }
}
