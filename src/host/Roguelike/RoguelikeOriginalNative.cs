using System.Buffers.Binary;

namespace MetalMax3.Roguelike;

internal sealed class RogueOriginalStat
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Value { get; set; }
}

internal sealed class RogueOriginalHuman
{
    public int Record { get; set; }
    public int PartySlot { get; set; } = -1;
    public bool Active { get; set; }
    public int Level { get; set; }
    public int Exp { get; set; }
    public int Hp { get; set; }
    public int MaxHp { get; set; }
    public int ClassId { get; set; }
    public string JobName { get; set; } = "";
    public int VehicleRecord { get; set; } = -1;
    public string Name { get; set; } = "";
    public List<RogueOriginalStat> Stats { get; set; } = [];
    public bool IsAnimal => PartySlot == 3;
    public string Label => !string.IsNullOrWhiteSpace(Name) ? Name
        : IsAnimal ? "波奇" : Active ? $"队员 #{Record + 1}" : $"角色记录 {Record + 1}";
}

internal sealed class RogueOriginalBagSlot
{
    public int Index { get; set; }
    public int Id { get; set; }
    public int Qty { get; set; }
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
}

internal sealed class RogueOriginalBag
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Note { get; set; } = "";
    public int Capacity { get; set; }
    public int Used { get; set; }
    public List<RogueOriginalBagSlot> Slots { get; set; } = [];
}

internal sealed class RogueOriginalSnapshot
{
    public bool Connected { get; set; }
    public string Status { get; set; } = "";
    public int Gold { get; set; }
    public int[] Party { get; set; } = [-1, -1, -1, -1];
    public List<RogueOriginalHuman> Humans { get; set; } = [];
    public List<RogueOriginalBag> Bags { get; set; } = [];
    public List<RogueOriginalVehicle> Vehicles { get; set; } = [];
}

internal sealed class RogueOriginalVehicleSlot
{
    public int Index { get; set; }
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Stars { get; set; }
    public int Atk { get; set; }
    public int Weight { get; set; }
    public int MaxAmmo { get; set; }
}

internal sealed class RogueOriginalVehicle
{
    public int Record { get; set; }
    public int Capacity { get; set; }
    public int Sp { get; set; }
    public int MaxSp { get; set; }
    public int DamagedParts { get; set; }
    public string Name { get; set; } = "";
    public List<string> Riders { get; set; } = [];
    public bool IsTowed { get; set; }
    public string Label => !string.IsNullOrWhiteSpace(Name) ? Name : $"战车 #{Record + 1}";
    public List<RogueOriginalVehicleSlot> Parts { get; set; } = [];
    public List<RogueOriginalVehicleSlot> Slots { get; set; } = [];
}

/// <summary>
/// 原版当前主存的直接读写层（只改原版真实字段，不再把自定义肉鸽属性翻译进原版）。
/// 角色数值、队伍编号、金钱、背包及已占用车辆货架布局均来自运行时内存验证；
/// 仅允许修改原版队伍座位实际引用的车辆，尚未确认映射的车辆部件不开放写入。
/// </summary>
internal static class RoguelikeOriginalNative
{
    private const int RamBase = 0x02000000;
    private const int RamSize = 0x400000;
    private const int Gold = 0x0219F768;
    private const int Party = 0x0219F7F4;
    private const int LiveSeats = 0x0219F7FC;
    private const int CommittedSeats = 0x0219F804;
    private const int PendingSeats = 0x021A4830;
    private const int DogSeat = 0x0219F808;
    private const int HumanBase = 0x021A0BCC;
    private const int HumanStride = 0x70;
    private const int HumanCount = 10;
    private const int HumanHpOffset = 0x18;
    private const int StatOffset = 0x1A;
    private const int VehicleBase = 0x021A1B8C;
    private const int VehicleStride = 0x256;
    private const int VehicleCapacity = 0x20;
    private const int VehicleParts = 0x14;
    private const int VehiclePartCount = 9;
    private const int VehicleShelf = 0xC8;
    private const int VehicleShelfStride = 0x14;
    private const int VehicleShelfSlots = 18;
    private const int VehicleSpecialShells = 0x230;
    private const int VehicleSpecialShellSlots = 13;
    private const int VehicleCount = 12;
    private const int VehicleObjBase = 0x0219CEAC;
    private const int VehicleObjStride = 0x140;
    // 物种来自原版队伍第四位；一旦确认过就记住，避免清空犬位后把同一记录改写成人类。
    private static readonly HashSet<int> s_knownAnimals = [];

    // 10 段战车布局是原版预留模板，空档里也会带默认容量和示例物品。
    // 只有队伍实时座位或已提交座位实际引用的槽位才是玩家当前占用/搭乘的车辆。
    internal static HashSet<int> ActiveVehicleRecords(byte[] ram)
    {
        var active = new HashSet<int>();
        for (int slot = 0; slot < 4; slot++)
        {
            foreach (int seats in new[] { LiveSeats, CommittedSeats })
            {
                int seat = ram[At(seats + slot)];
                if (seat >= 0 && seat < VehicleCount) active.Add(seat);
            }
        }
        return active;
    }

    private static bool IsValidOwnedVehicleChassis(byte[] ram, int record)
    {
        int v = VehicleBase + record * VehicleStride;
        RogueOriginalItem? chassis = RoguelikeOriginalData.Item(U16(ram, v + VehicleParts));
        int capacity = U16(ram, v + VehicleCapacity);
        return chassis != null && chassis.Cat == 11 && capacity is >= 1 and <= VehicleShelfSlots;
    }

    /// <summary>已拥有战车并集：队伍座位实时引用 + 地图对象已标记拥有（0x0008）且底盘有效的战车，升序去重。</summary>
    internal static List<int> OwnedVehicleRecords(byte[] ram)
    {
        var owned = ActiveVehicleRecords(ram);
        if (ram.Length >= RamSize)
        {
            for (int rec = 0; rec < VehicleCount; rec++)
            {
                if (owned.Contains(rec)) continue;
                if (U16(ram, VehicleObjBase + rec * VehicleObjStride + 0x18) == 0x0008 && IsValidOwnedVehicleChassis(ram, rec))
                    owned.Add(rec);
            }
        }
        return owned.OrderBy(x => x).ToList();
    }

    private sealed record BagDef(string Key, string Title, string Note, int Address, int Capacity, int Width, string Rule);
    private static readonly BagDef[] BagDefs =
    [
        new("recovery", "恢复道具", "原版 36 槽：每槽 1 字节物品 ID + 1 字节数量；只允许原版治疗道具（类别 8）", 0x219F918, 36, 2, "recovery"),
        new("battle", "战斗道具", "原版 44 槽：每槽 1 字节物品 ID + 1 字节数量；只允许原版战斗道具（类别 9）", 0x219F960, 44, 2, "battle"),
        new("ordinary", "普通道具", "原版 182 槽：每槽 2 字节物品 ID + 2 字节数量；只允许原版道具表“其他道具”（类别 7）", 0x219FC78, 182, 4, "ordinary"),
        new("equipment", "人类武器与防具库", "原版连续 298 槽：每槽 2 字节物品 ID + 2 字节数量；对应人类武器（类别 1）与五类防具（类别 2..6），不是战车装备", 0x219FF6C, 298, 4, "equipment"),
    ];

    private static byte[] Ram
    {
        get
        {
            byte[]? ram = NTRModern.WanHooks.MainRam;
            if (ram == null || ram.Length < RamSize) throw new InvalidOperationException("ARM9 主存尚未就绪；请先载入原版存档并进入大世界");
            return ram;
        }
    }

    private static int At(int address) => checked(address - RamBase);
    private static ushort U16(byte[] r, int a) => BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(At(a), 2));
    private static uint U32(byte[] r, int a) => BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(At(a), 4));
    private static void W16(byte[] r, int a, int v) => BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(At(a), 2), checked((ushort)v));
    private static void W32(byte[] r, int a, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(At(a), 4), v);
    private static int RecordAddress(int record) => HumanBase + record * HumanStride + StatOffset;

    /// <summary>各职业每次升级的属性成长（HP、腕力、体力、速度、战斗、驾驶、破坏、男子气概）。</summary>
    private static (int Hp, int Str, int Sta, int Spd, int Combat, int Drive, int Destroy, int Man) GetJobGrowth(int classId) => classId switch
    {
        0 or 1 or 9 => (19, 2, 2, 2, 4, 4, 2, 2),
        2 or 10 => (23, 4, 3, 2, 4, 1, 2, 2),
        3 or 11 => (17, 2, 2, 2, 2, 4, 4, 2),
        4 or 12 => (16, 1, 2, 4, 2, 2, 2, 2),
        5 or 13 => (28, 5, 4, 2, 3, 1, 2, 3),
        6 or 14 => (17, 2, 2, 3, 3, 3, 4, 3),
        15 => (20, 3, 3, 5, 3, 0, 1, 2),
        _ => (18, 2, 2, 2, 3, 3, 2, 2),
    };

    public static RogueOriginalSnapshot Snapshot()
    {
        byte[] ram;
        try { ram = Ram; }
        catch (Exception ex) { return new RogueOriginalSnapshot { Status = ex.Message }; }
        SanitizeHumanNamesInRam(ram);
        return BuildSnapshot(ram);
    }

    /// <summary>直接清理原版主存角色名末尾的性别后缀（如「多拉姆坎 -男」→「多拉姆坎」）。</summary>
    internal static int SanitizeHumanNamesInRam(byte[] ram)
    {
        if (ram.Length < RamSize) return 0;
        int cleaned = 0;
        Span<ushort> glyphs = stackalloc ushort[6];
        for (int record = 0; record < HumanCount; record++)
        {
            int h = HumanBase + record * HumanStride;
            int len = 0;
            for (int g = 0; g < 6; g++)
            {
                ushort code = U16(ram, h + g * 2);
                glyphs[g] = code;
                if (code != 0) len = g + 1;
                else break;
            }
            if (len < 3) continue;
            // 常见末尾：「-男」「男」「-女」「女」「 -男」「 -女」（0x7537=男, 0x5973=女）
            ushort last = glyphs[len - 1];
            bool isGenderGlyph = last is 0x7537 or 0x5973;
            if (!isGenderGlyph) continue;
            int cutFrom = len - 1;
            while (cutFrom > 2 && glyphs[cutFrom - 1] is (ushort)' ' or (ushort)'-' or (ushort)'－' or 0xFF0D or 0x3000)
                cutFrom--;
            for (int g = cutFrom; g < len; g++)
                W16(ram, h + g * 2, 0);
            cleaned++;
        }
        return cleaned;
    }

    /// <summary>检查指定角色外观包（.mmchar）是否已放置在运行目录 data/character_packs 或 user/character_packs。</summary>
    internal static bool IsCharacterPackInstalled(string? packId)
    {
        if (string.IsNullOrWhiteSpace(packId)) return false;
        string fileName = packId.EndsWith(".mmchar", StringComparison.OrdinalIgnoreCase) ? packId : packId + ".mmchar";
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "data", "character_packs", fileName),
                Path.Combine(baseDir, "user", "character_packs", fileName),
            ];
            return candidates.Any(File.Exists);
        }
        catch { return false; }
    }

    /// <summary>肉鸽开局初始化原版主存：清理角色名性别后缀、按可选初始职业与偏向重算属性、拉到目标等级并确保存活满血满技能。</summary>
    internal static void InitializeRunStartInRam(byte[] ram, int startLevel = 15, RogueStarterProfile? starterProfile = null)
    {
        if (ram.Length < RamSize) return;
        SanitizeHumanNamesInRam(ram);
        int lead = unchecked((sbyte)ram[At(Party)]);
        if (lead >= 0 && lead < HumanCount)
        {
            int h = HumanBase + lead * HumanStride;
            int stats = h + StatOffset;
            if (starterProfile != null)
            {
                int targetClass = Math.Clamp(starterProfile.ClassId, 0, 14);
                ram[At(h + 0x0C)] = (byte)targetClass;
                var growth = GetJobGrowth(targetClass);
                var mod = starterProfile.StatMods;
                int lv = Math.Clamp(startLevel, 1, 99);
                int delta = Math.Max(0, lv - 1);
                W16(ram, h + 0x10, lv);
                int nextMaxHp = Math.Clamp(50 + growth.Hp * delta + (mod?.Hp ?? 0), 1, 9999);
                W16(ram, stats, nextMaxHp);
                ReadOnlySpan<int> gains = [growth.Str, growth.Sta, growth.Spd, growth.Combat, growth.Drive, growth.Destroy, growth.Man];
                ReadOnlySpan<int> extras =
                [
                    mod?.Str ?? 0, mod?.Sta ?? 0, mod?.Spd ?? 0,
                    mod?.Combat ?? 0, mod?.Drive ?? 0, mod?.Destroy ?? 0, mod?.Man ?? 0
                ];
                for (int i = 0; i < 7; i++)
                {
                    int addr = stats + 2 + i * 2;
                    W16(ram, addr, Math.Clamp(8 + gains[i] * delta + extras[i], 0, 9999));
                }
            }
            else
            {
                int curLv = U16(ram, h + 0x10);
                if (curLv < startLevel)
                {
                    int delta = startLevel - Math.Max(1, curLv);
                    var growth = GetJobGrowth(ram[At(h + 0x0C)]);
                    W16(ram, h + 0x10, startLevel);
                    int nextMaxHp = Math.Clamp(U16(ram, stats) + growth.Hp * delta, 1, 9999);
                    W16(ram, stats, nextMaxHp);
                    ReadOnlySpan<int> gains = [growth.Str, growth.Sta, growth.Spd, growth.Combat, growth.Drive, growth.Destroy, growth.Man];
                    for (int i = 0; i < 7; i++)
                    {
                        int addr = stats + 2 + i * 2;
                        W16(ram, addr, Math.Clamp(U16(ram, addr) + gains[i] * delta, 0, 9999));
                    }
                }
            }
            ram[At(h + 0x0E)] = 0;
            int maxHp = U16(ram, stats);
            if (maxHp > 0) W16(ram, h + HumanHpOffset, maxHp);
            SyncCharacterSkillsForLevel(ram, lead);
        }
        RestorePartySkillUses(ram);
    }

    /// <summary>进战前同步实时座位与已提交座位，确保菜单里切换乘降后战车能正常出战。</summary>
    internal static void SyncVehicleSeatsBeforeBattle(byte[] ram)
    {
        if (ram.Length < RamSize) return;
        for (int slot = 0; slot < 4; slot++)
        {
            int live = unchecked((sbyte)ram[At(LiveSeats + slot)]);
            int comm = unchecked((sbyte)ram[At(CommittedSeats + slot)]);
            if (comm is >= 0 and < VehicleCount && live != comm)
                ram[At(LiveSeats + slot)] = (byte)comm;
            else if (live is >= 0 and < VehicleCount && comm < 0)
                ram[At(CommittedSeats + slot)] = (byte)live;
        }
        SyncOwnedVehicleWorldState(ram);
    }

    /// <summary>
    /// 同步所有已拥有战车的世界对象状态：标记拥有（0x0008）、清除离队标记（+0x24E=0xFF），
    /// 并把任意一台有坐标战车的 6 字节地图坐标（v+0x250..0x255）补拷贝给坐标全 0 的战车，
    /// 修复换车/乘降后战车被留在地图 0 而丢车的问题。
    /// </summary>
    internal static void SyncOwnedVehicleWorldState(byte[] ram)
    {
        if (ram.Length < RamSize) return;
        var owned = OwnedVehicleRecords(ram);
        int refRecord = -1;
        foreach (int rec in owned)
        {
            int v = VehicleBase + rec * VehicleStride;
            for (int k = 0; k < 6; k++)
            {
                if (ram[At(v + 0x250 + k)] != 0) { refRecord = rec; break; }
            }
            if (refRecord >= 0) break;
        }
        foreach (int rec in owned)
        {
            int v = VehicleBase + rec * VehicleStride;
            W16(ram, VehicleObjBase + rec * VehicleObjStride + 0x18, 0x0008);
            ram[At(v + 0x24E)] = 0xFF;
            if (refRecord < 0 || rec == refRecord) continue;
            bool hasCoord = false;
            for (int k = 0; k < 6; k++)
            {
                if (ram[At(v + 0x250 + k)] != 0) { hasCoord = true; break; }
            }
            if (hasCoord) continue;
            int refV = VehicleBase + refRecord * VehicleStride;
            ram.AsSpan(At(refV + 0x250), 6).CopyTo(ram.AsSpan(At(v + 0x250), 6));
        }
    }

    /// <summary>
    /// 外部 UI 一键乘降：在「步行 + 所有已拥有战车」之间循环，允许多名队员同乘一台战车；
    /// 无人乘坐/未被牵引的已拥有战车会挂到牵引位 3 以保护不丢车，并同步世界坐标。
    /// </summary>
    internal static bool TryCycleMemberVehicleSeat(byte[] ram, int partySlot, out string note)
    {
        note = "";
        if (ram.Length < RamSize || partySlot is < 0 or > 3) return false;
        int member = unchecked((sbyte)ram[At(Party + partySlot)]);
        if (member < 0) return false;
        var owned = OwnedVehicleRecords(ram);
        if (owned.Count == 0) return false;
        int current;
        if (partySlot == 3)
        {
            current = unchecked((sbyte)ram[At(DogSeat)]);
            if (current is < 0 or >= VehicleCount) current = -1;
        }
        else
        {
            current = unchecked((sbyte)ram[At(LiveSeats + partySlot)]);
            if (current is < 0 or >= VehicleCount) current = -1;
        }
        var cycle = new List<int>(owned.Count + 1) { -1 };
        cycle.AddRange(owned);
        int idx = cycle.IndexOf(current);
        int nextVeh = cycle[idx >= 0 ? (idx + 1) % cycle.Count : 0];
        if (partySlot == 3)
        {
            ram[At(DogSeat)] = nextVeh < 0 ? (byte)0xFF : (byte)nextVeh;
        }
        else
        {
            ram[At(LiveSeats + partySlot)] = nextVeh < 0 ? (byte)0xFF : (byte)nextVeh;
            ram[At(CommittedSeats + partySlot)] = nextVeh < 0 ? (byte)0xFF : (byte)nextVeh;
            ram[At(PendingSeats + partySlot)] = 0xFF;
        }
        foreach (int rec in owned)
        {
            bool seated = false;
            for (int slot = 0; slot < 4; slot++)
            {
                if (ram[At(LiveSeats + slot)] == rec || ram[At(CommittedSeats + slot)] == rec) { seated = true; break; }
            }
            if (seated) continue;
            if (ram[At(LiveSeats + 3)] == 0xFF && ram[At(CommittedSeats + 3)] == 0xFF)
            {
                ram[At(LiveSeats + 3)] = (byte)rec;
                ram[At(CommittedSeats + 3)] = (byte)rec;
                ram[At(PendingSeats + 3)] = 0xFF;
            }
        }
        SyncOwnedVehicleWorldState(ram);
        note = nextVeh < 0
            ? "已切换为步行"
            : $"已切换为乘坐「{RoguelikeOriginalData.VehicleDefaultName(nextVeh)}」";
        return true;
    }

    /// <summary>从指定主存镜像生成快照；独立测试可使用合成证据，不接触正在运行的游戏。</summary>
    internal static RogueOriginalSnapshot BuildSnapshot(byte[] ram)
    {
        if (ram.Length < RamSize) throw new ArgumentException("主存镜像小于 4 MiB。", nameof(ram));
        var snap = new RogueOriginalSnapshot();
        snap.Connected = true;
        snap.Gold = checked((int)Math.Min(U32(ram, Gold), 9_999_999u));
        for (int i = 0; i < 4; i++) snap.Party[i] = unchecked((sbyte)ram[At(Party + i)]);
        if (snap.Party[3] is >= 0 and < HumanCount) s_knownAnimals.Add(snap.Party[3]);

        Span<ushort> nameGlyphs = stackalloc ushort[6];
        for (int record = 0; record < HumanCount; record++)
        {
            int h = HumanBase + record * HumanStride;
            int stats = h + StatOffset;
            int lv = U16(ram, h + 0x10);
            int hpMax = U16(ram, stats);
            int str = U16(ram, stats + 2);
            // 空记录不进入编辑列表；运行中的记录至少有一项原始非零数据。
            if (lv == 0 && hpMax == 0 && str == 0) continue;
            var row = new RogueOriginalHuman { Record = record, Level = lv, Exp = checked((int)Math.Min(U32(ram, h + 0x14), 9_999_999u)), Hp = U16(ram, h + HumanHpOffset), MaxHp = hpMax };
            row.PartySlot = Array.IndexOf(snap.Party, record);
            row.Active = row.PartySlot >= 0;
            row.ClassId = ram[At(h + 0x0C)];
            row.JobName = row.IsAnimal ? "随行犬" : RoguelikeOriginalData.JobName(row.ClassId);
            if (row.Active && row.PartySlot is >= 0 and < 3)
            {
                int commSeat = unchecked((sbyte)ram[At(CommittedSeats + row.PartySlot)]);
                int liveSeat = unchecked((sbyte)ram[At(LiveSeats + row.PartySlot)]);
                int seat = commSeat is >= 0 and < VehicleCount ? commSeat : (liveSeat is >= 0 and < VehicleCount ? liveSeat : -1);
                row.VehicleRecord = seat;
            }
            else if (row.Active && row.PartySlot == 3 && row.IsAnimal)
            {
                // 随行犬的乘降座椅独立存于 DogSeat，不占人类座位表。
                int dogSeat = unchecked((sbyte)ram[At(DogSeat)]);
                if (dogSeat is >= 0 and < VehicleCount) row.VehicleRecord = dogSeat;
            }
            for (int g = 0; g < 6; g++) nameGlyphs[g] = U16(ram, h + g * 2);
            string decodedName = RoguelikeOriginalData.DecodeNameGlyphs(nameGlyphs);
            if (!string.IsNullOrWhiteSpace(decodedName))
                row.Name = decodedName;
            else if (record == 0)
                row.Name = "剑齿";
            else if (row.IsAnimal)
                row.Name = "波奇";
            else
                row.Name = $"队员 #{record + 1}";
            row.Stats.Add(new() { Key = "hp", Label = "当前 HP", Value = row.Hp });
            row.Stats.Add(new() { Key = "maxhp", Label = "最大 HP", Value = row.MaxHp });
            string[] keys = ["strength", "stamina", "speed", "combat", "drive", "destroy", "manliness"];
            string[] labels = ["腕力", "体力", "速度", "战斗等级", "驾驶等级", "破坏", "男子气概"];
            for (int i = 0; i < keys.Length; i++) row.Stats.Add(new() { Key = keys[i], Label = labels[i], Value = U16(ram, stats + 2 + i * 2) });
            snap.Humans.Add(row);
        }

        foreach (BagDef def in BagDefs)
        {
            var bag = new RogueOriginalBag { Key = def.Key, Title = def.Title, Note = def.Note, Capacity = def.Capacity };
            for (int i = 0; i < def.Capacity; i++)
            {
                int at = def.Address + i * def.Width;
                int id = def.Width == 2 ? ram[At(at)] : U16(ram, at);
                int qty = def.Width == 2 ? ram[At(at + 1)] : U16(ram, at + 2);
                if (id == 0 && qty == 0) continue;
                RogueOriginalItem? item = RoguelikeOriginalData.Item(id);
                bag.Slots.Add(new RogueOriginalBagSlot
                {
                    Index = i, Id = id, Qty = qty,
                    Name = item?.DisplayName ?? $"未知物品 #{id}",
                    Category = item == null ? "目录外 ID" : RoguelikeOriginalData.CategoryName(item.Cat),
                });
            }
            bag.Used = bag.Slots.Count;
            snap.Bags.Add(bag);
        }
        // 原版固定预留 10 段战车布局模板，不把尚未拥有的模板车当成玩家车辆。
        HashSet<int> activeVehicles = ActiveVehicleRecords(ram);
        // 原版每段战车结构 0x256 字节：+0x14 起 9 条已装部件，+0xC8 起 18 条货架，
        // 每条都是原版 20 字节的装备缓存记录；容量在 +0x20。只读显示原始缓存首字段，
        // 不把手写 ID 得到的伪缓存写回原版装备系统。
        foreach (int record in activeVehicles.OrderBy(x => x))
        {
            int vehicle = VehicleBase + record * VehicleStride;
            int capacity = U16(ram, vehicle + VehicleCapacity);
            if (capacity is < 1 or > VehicleShelfSlots) continue;
            int sp = U16(ram, vehicle + 0x12);
            int maxSp = ComputeVehicleMaxSp(ram, vehicle);
            int damaged = 0;
            Span<ushort> vehNameGlyphs = stackalloc ushort[6];
            for (int g = 0; g < 6; g++) vehNameGlyphs[g] = U16(ram, vehicle + g * 2);
            string decodedVehName = RoguelikeOriginalData.DecodeNameGlyphs(vehNameGlyphs);
            bool isPlaceholderVehName = string.IsNullOrWhiteSpace(decodedVehName)
                || decodedVehName.Contains("あああ", StringComparison.Ordinal)
                || decodedVehName.All(c => char.IsDigit(c) || c is >= '０' and <= '９');
            string vehicleName = isPlaceholderVehName
                ? RoguelikeOriginalData.VehicleDefaultName(record)
                : decodedVehName;
            bool isTowed = ram[At(CommittedSeats + 3)] == record || ram[At(LiveSeats + 3)] == record;
            var riders = snap.Humans
                .Where(h => h.Active && h.VehicleRecord == record && (!h.IsAnimal || h.PartySlot == 3))
                .OrderBy(h => h.PartySlot)
                .Select(h => h.Name)
                .ToList();
            var row = new RogueOriginalVehicle
            {
                Record = record,
                Capacity = capacity,
                Sp = sp,
                MaxSp = maxSp,
                Name = vehicleName,
                Riders = riders,
                IsTowed = isTowed,
            };
            for (int i = 0; i < VehiclePartCount; i++)
            {
                int partAddr = vehicle + VehicleParts + i * VehicleShelfStride;
                int id = U16(ram, partAddr);
                if (id == 0) continue;
                if (ram[At(partAddr + 0x06)] != 0) damaged++;
                var item = RoguelikeOriginalData.Item(id);
                string partName = !string.IsNullOrWhiteSpace(item?.Name)
                    ? item.Name
                    : (item != null ? RoguelikeOriginalData.CategoryName(item.Cat) : $"部件#{i}");
                row.Parts.Add(new RogueOriginalVehicleSlot
                {
                    Index = i, Id = id,
                    Name = partName,
                    Stars = ram[At(partAddr + 0x09)],
                    Atk = U16(ram, partAddr + 0x0C),
                    Weight = U16(ram, partAddr + 0x12),
                    MaxAmmo = U16(ram, partAddr + 0x0E),
                });
            }
            row.DamagedParts = damaged;
            for (int i = 0; i < capacity; i++)
            {
                int id = U16(ram, vehicle + VehicleShelf + i * VehicleShelfStride);
                if (id == 0) continue;
                row.Slots.Add(new RogueOriginalVehicleSlot
                {
                    Index = i, Id = id,
                    Name = RoguelikeOriginalData.Item(id)?.DisplayName ?? $"未知道具 #{id}",
                });
            }
            snap.Vehicles.Add(row);
        }
        snap.Status = $"直接读取原版主存：原版角色记录 {snap.Humans.Count} 条、背包 {snap.Bags.Sum(b => b.Used)} 件。修改会立即写回当前原版数据。";
        return snap;
    }

    public static bool TryWriteGold(int value, out string note)
    {
        if (value < 0 || value > 9_999_999) { note = "金钱必须在 0..9999999 之间"; return false; }
        try { W32(Ram, Gold, (uint)value); note = $"已写回原版金钱：{value} G"; return true; }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    public static bool TryAddGold(int delta, out string note)
    {
        try { return TryAddGold(Ram, delta, out note); }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    internal static bool TryAddGold(byte[] ram, int delta, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法读取原版金钱。"; return false; }
        long next = Math.Clamp((long)U32(ram, Gold) + delta, 0L, 9_999_999L);
        W32(ram, Gold, (uint)next);
        note = $"原版金钱变动 {delta:+#;-#;0} G，当前 {next} G。";
        return true;
    }

    public static bool TryHealPartySlot0(out string note)
    {
        try { return TryHealPartySlot0(Ram, out note); }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    internal static bool TryHealPartySlot0(byte[] ram, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法回复队伍首位。"; return false; }
        int record = unchecked((sbyte)ram[At(Party)]);
        if (record < 0 || record >= HumanCount) { note = "队伍首位没有有效的原版角色记录，无法回复 HP。"; return false; }
        int h = HumanBase + record * HumanStride;
        int stats = h + StatOffset;
        int maxHp = U16(ram, stats);
        if (maxHp <= 0) { note = $"队伍首位角色记录 {record + 1} 的最大 HP 为 0，无法回复。"; return false; }
        W16(ram, h + HumanHpOffset, maxHp);
        note = $"已将队伍首位角色记录 {record + 1} 的 HP 回满：{maxHp}/{maxHp}。";
        return true;
    }

    public static bool TryHealAllParty(out string note)
    {
        try { return TryHealAllParty(Ram, out note); }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    private static ReadOnlySpan<byte> GetClassSkillIds(int classId) => classId switch
    {
        0 => [4, 5, 6, 7, 2, 9, 3, 12],
        1 or 9 => [4, 5, 6, 8, 10, 9, 11, 12],
        2 or 10 => [21, 22, 23, 60, 24, 25, 26, 27, 28],
        3 or 11 => [13, 14, 15, 59, 16, 17, 18, 19, 20],
        4 or 12 => [29, 30, 31, 61, 32, 33, 34, 35, 36],
        5 or 13 => [37, 38, 39, 58, 41, 43, 42, 40, 44],
        6 or 14 => [47, 45, 46, 48, 49, 50, 62, 51, 52],
        15 => [53, 56, 54, 55, 57],
        _ => [],
    };

    /// <summary>按原版技能表 0x020E6D4C 补齐角色当前等级应获得的职业技能并填满初始使用次数。</summary>
    internal static int SyncCharacterSkillsForLevel(byte[] ram, int record)
    {
        if (ram.Length < RamSize || record is < 0 or >= HumanCount) return 0;
        const int skillTableBase = 0x020E6D4C;
        const int skillTableStride = 0x0E;
        int h = HumanBase + record * HumanStride;
        int classId = ram[At(h + 0x0C)];
        int lv = U16(ram, h + 0x10);
        ReadOnlySpan<byte> classSkills = GetClassSkillIds(classId);
        if (classSkills.IsEmpty) return 0;

        int added = 0;
        foreach (byte skillId in classSkills)
        {
            int entry = skillTableBase + skillId * skillTableStride;
            if (At(entry) < 0 || At(entry + 4) > ram.Length) continue;
            byte minLv = ram[At(entry)];
            byte hasUses = ram[At(entry + 1)];
            byte baseUses = ram[At(entry + 2)];
            byte lvStep = ram[At(entry + 3)];
            if (minLv == 0 || lv < minLv) continue;

            bool exists = false;
            int emptySlot = -1;
            for (int s = 0; s < 9; s++)
            {
                byte curId = ram[At(h + 0x3A + s * 2)];
                if (curId == skillId) { exists = true; break; }
                if (curId == 0 && emptySlot < 0) emptySlot = s;
            }
            if (exists || emptySlot < 0) continue;

            ram[At(h + 0x3A + emptySlot * 2)] = skillId;
            byte uses = (hasUses == 0 || lvStep == 0)
                ? (byte)0
                : (byte)Math.Clamp(baseUses + Math.Max(0, (lv - minLv) / lvStep), 1, 99);
            ram[At(h + 0x3B + emptySlot * 2)] = uses;
            added++;
        }
        return added;
    }

    internal static int RestorePartySkillUses(byte[] ram)
    {
        if (ram.Length < RamSize) return 0;
        const int skillTableBase = 0x020E6D4C;
        const int skillTableStride = 0x0E;
        int restored = 0;
        for (int slot = 0; slot < 4; slot++)
        {
            int record = unchecked((sbyte)ram[At(Party + slot)]);
            if (record < 0 || record >= HumanCount) continue;
            SyncCharacterSkillsForLevel(ram, record);
            int h = HumanBase + record * HumanStride;
            int lv = U16(ram, h + 0x10);
            for (int s = 0; s < 9; s++)
            {
                byte skillId = ram[At(h + 0x3A + s * 2)];
                if (skillId == 0) continue;
                int entry = skillTableBase + skillId * skillTableStride;
                if (At(entry) < 0 || At(entry + 4) > ram.Length) continue;
                byte minLv = ram[At(entry)];
                byte baseUses = ram[At(entry + 2)];
                byte lvStep = ram[At(entry + 3)];
                if (lvStep == 0) continue;
                int maxUses = Math.Clamp(baseUses + Math.Max(0, (lv - minLv) / lvStep), 1, 99);
                int curAddr = At(h + 0x3B + s * 2);
                if (ram[curAddr] < maxUses)
                {
                    ram[curAddr] = (byte)maxUses;
                    restored++;
                }
            }
        }
        return restored;
    }

    internal static bool TryHealAllParty(byte[] ram, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法回复全队。"; return false; }
        int healed = 0, revived = 0;
        for (int slot = 0; slot < 4; slot++)
        {
            int record = unchecked((sbyte)ram[At(Party + slot)]);
            if (record < 0 || record >= HumanCount) continue;
            int h = HumanBase + record * HumanStride;
            int maxHp = U16(ram, h + StatOffset);
            if (maxHp <= 0) continue;
            if ((ram[At(h + 0x0E)] & 0x01) != 0 || U16(ram, h + HumanHpOffset) == 0) revived++;
            ram[At(h + 0x0E)] = 0;
            W16(ram, h + HumanHpOffset, maxHp);
            healed++;
        }
        int skillsRestored = RestorePartySkillUses(ram);
        if (healed == 0) { note = "队伍中没有可回复的有效原版角色记录。"; return false; }
        note = revived > 0
            ? $"复活 {revived} 人 · 全队回满 HP{(skillsRestored > 0 ? " 与技能次数" : "")}"
            : $"全队回满 HP{(skillsRestored > 0 ? " 与技能次数" : "")}";
        return true;
    }

    public static bool TryAddPartyExp(int expDelta, out string note)
    {
        try { return TryAddPartyExp(Ram, expDelta, out note); }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    internal static bool TryAddPartyExp(byte[] ram, int expDelta, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法增加经验。"; return false; }
        int updated = 0;
        for (int slot = 0; slot < 4; slot++)
        {
            int record = unchecked((sbyte)ram[At(Party + slot)]);
            if (record < 0 || record >= HumanCount) continue;
            int h = HumanBase + record * HumanStride;
            long next = Math.Clamp((long)U32(ram, h + 0x14) + expDelta, 0L, 9_999_999L);
            W32(ram, h + 0x14, (uint)next);
            updated++;
        }
        if (updated == 0) { note = "队伍中没有可获得经验的有效原版角色记录。"; return false; }
        note = $"已为 {updated} 名出战成员增加原版经验 {expDelta:+#;-#;0}。";
        return true;
    }

    public static bool TryTrainParty(int levelGain, int expGain, out string note)
    {
        try { return TryTrainParty(Ram, levelGain, expGain, out note); }
        catch (Exception ex) { note = "特训失败：" + ex.Message; return false; }
    }

    internal static bool TryTrainParty(byte[] ram, int levelGain, int expGain, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法执行全队特训。"; return false; }
        int trained = 0, revived = 0;
        for (int slot = 0; slot < 4; slot++)
        {
            int record = unchecked((sbyte)ram[At(Party + slot)]);
            if (record < 0 || record >= HumanCount) continue;
            int h = HumanBase + record * HumanStride;
            int stats = h + StatOffset;
            if ((ram[At(h + 0x0E)] & 0x01) != 0 || U16(ram, h + HumanHpOffset) == 0) revived++;
            ram[At(h + 0x0E)] = 0;
            if (expGain != 0)
            {
                long nextExp = Math.Clamp((long)U32(ram, h + 0x14) + expGain, 0L, 9_999_999L);
                W32(ram, h + 0x14, (uint)nextExp);
            }
            if (levelGain > 0)
            {
                var growth = GetJobGrowth(ram[At(h + 0x0C)]);
                ReadOnlySpan<int> gains = [growth.Str, growth.Sta, growth.Spd, growth.Combat, growth.Drive, growth.Destroy, growth.Man];
                int mainGrowth = 0;
                for (int i = 0; i < 7; i++) mainGrowth = Math.Max(mainGrowth, gains[i]);
                int nextLv = Math.Clamp(U16(ram, h + 0x10) + levelGain, 1, 99);
                W16(ram, h + 0x10, nextLv);
                int nextMaxHp = Math.Clamp(U16(ram, stats) + growth.Hp * levelGain, 1, 9999);
                W16(ram, stats, nextMaxHp);
                W16(ram, h + HumanHpOffset, nextMaxHp);
                for (int i = 0; i < 7; i++)
                {
                    int addr = stats + 2 + i * 2;
                    int perLevel = gains[i] + (gains[i] == mainGrowth ? 1 : 0);
                    int bonus = perLevel * levelGain;
                    int nextVal = Math.Clamp(U16(ram, addr) + bonus, 0, 9999);
                    W16(ram, addr, nextVal);
                }
            }
            else
            {
                int maxHp = U16(ram, stats);
                if (maxHp > 0)
                    W16(ram, h + HumanHpOffset, maxHp);
            }
            SyncCharacterSkillsForLevel(ram, record);
            trained++;
        }
        int skillsRestored = RestorePartySkillUses(ram);
        if (trained == 0) { note = "队伍中没有可特训的有效原版角色记录。"; return false; }
        note = levelGain > 0
            ? $"全队 +{levelGain} 级 · {(revived > 0 ? $"复活 {revived} 人 · " : "")}回满 HP{(skillsRestored > 0 ? " 与技能" : "")}"
            : $"全队 +{expGain} EXP";
        return true;
    }

    public static bool TryRepairActiveVehicles(out string note)
    {
        try { return TryRepairActiveVehicles(Ram, out note); }
        catch (Exception ex) { note = "战车整备失败：" + ex.Message; return false; }
    }

    internal static int ComputeVehicleNetSp(byte[] ram, int vehicleAddr)
    {
        int engineLoad = 0;
        if (U16(ram, vehicleAddr + 0x3C) != 0)
            engineLoad += U16(ram, vehicleAddr + 0x48);
        if (U16(ram, vehicleAddr + 0x50) != 0)
            engineLoad += U16(ram, vehicleAddr + 0x5C);

        int totalWeight = 0;
        if ((NTRModern.WanHooks.ActiveCheatFlags & (1UL << 19)) == 0UL)
        {
            for (int i = 0; i < VehiclePartCount; i++)
            {
                int p = vehicleAddr + VehicleParts + i * VehicleShelfStride;
                if (U16(ram, p) != 0) totalWeight += U16(ram, p + 0x12);
            }
            for (int i = 0; i < VehicleShelfSlots; i++)
            {
                int s = vehicleAddr + VehicleShelf + i * VehicleShelfStride;
                if (U16(ram, s) != 0) totalWeight += U16(ram, s + 0x12);
            }
        }
        return engineLoad - totalWeight;
    }

    internal static int ComputeVehicleMaxSp(byte[] ram, int vehicleAddr)
        => Math.Max(0, ComputeVehicleNetSp(ram, vehicleAddr));

    /// <summary>检查未被牵引（处于驾驶员位 0..2）的战车中是否存在超重车辆（净载重 &lt;= 0）。</summary>
    internal static List<(int Record, string Name, int Deficit)> FindOverloadedDrivenVehicles(byte[] ram)
    {
        var result = new List<(int Record, string Name, int Deficit)>();
        if (ram.Length < RamSize) return result;
        var seen = new HashSet<int>();
        for (int slot = 0; slot < 3; slot++)
        {
            int comm = ram[At(CommittedSeats + slot)];
            int live = ram[At(LiveSeats + slot)];
            int rec = comm < VehicleCount ? comm : (live < VehicleCount ? live : -1);
            if (rec < 0 || !seen.Add(rec)) continue;
            int v = VehicleBase + rec * VehicleStride;
            int net = ComputeVehicleNetSp(ram, v);
            if (net <= 0)
                result.Add((rec, RoguelikeOriginalData.VehicleDefaultName(rec), -net + 1));
        }
        return result;
    }

    internal static void RepairSingleVehicle(byte[] ram, int record, ref int partsFixed, ref int spRefilled, ref int ammoRefilled, ref int shellsRefilled)
    {
        int v = VehicleBase + record * VehicleStride;
        for (int i = 0; i < VehiclePartCount; i++)
        {
            int p = v + VehicleParts + i * VehicleShelfStride;
            if (U16(ram, p) == 0) continue;
            if (ram[At(p + 0x06)] != 0)
            {
                ram[At(p + 0x06)] = 0;
                partsFixed++;
            }
            int maxAmmo = U16(ram, p + 0x0E);
            if (i >= 4 && maxAmmo is >= 1 and <= 255 && ram[At(p + 0x08)] < maxAmmo)
            {
                ram[At(p + 0x08)] = (byte)maxAmmo;
                ammoRefilled++;
            }
        }
        int maxSp = ComputeVehicleMaxSp(ram, v);
        if (maxSp > 0 && U16(ram, v + 0x12) < maxSp)
        {
            W16(ram, v + 0x12, maxSp);
            spRefilled++;
        }
        for (int i = 0; i < VehicleSpecialShellSlots; i++)
        {
            int e = v + VehicleSpecialShells + i * 2;
            byte shellType = ram[At(e)];
            byte qty = ram[At(e + 1)];
            if (shellType != 0 && qty < 9)
            {
                ram[At(e + 1)] = 9;
                shellsRefilled++;
            }
        }
    }

    internal static bool TryRepairActiveVehicles(byte[] ram, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法整备战车。"; return false; }
        int partsFixed = 0, spRefilled = 0, ammoRefilled = 0, shellsRefilled = 0;
        var active = ActiveVehicleRecords(ram);
        foreach (int record in active)
            RepairSingleVehicle(ram, record, ref partsFixed, ref spRefilled, ref ammoRefilled, ref shellsRefilled);
        if (active.Count == 0)
        {
            note = "当前无出战战车需要整备。";
            return true;
        }
        var details = new List<string>();
        if (partsFixed > 0) details.Add($"修复破损部件 {partsFixed} 处");
        if (spRefilled > 0) details.Add($"补满装甲 SP {spRefilled} 台");
        if (ammoRefilled > 0) details.Add($"补满武器弹药 {ammoRefilled} 门");
        if (shellsRefilled > 0) details.Add($"补满特殊炮弹 {shellsRefilled} 种");
        note = details.Count > 0 ? "战车整备完成：" + string.Join("、", details) + "。" : "出战战车状态完好，无需修理补弹。";
        return true;
    }

    /// <summary>原版风格付费补给报价：按所有出战战车缺失的 SP 与武器/特殊炮弹数量计算。</summary>
    internal static (int MissingSp, int SpCost, int MissingAmmo, int AmmoCost) ComputeVehicleRefillCosts(byte[] ram)
    {
        if (ram.Length < RamSize) return (0, 0, 0, 0);
        int missingSp = 0;
        int missingAmmo = 0;
        foreach (int rec in ActiveVehicleRecords(ram))
        {
            int v = VehicleBase + rec * VehicleStride;
            int maxSp = ComputeVehicleMaxSp(ram, v);
            int curSp = U16(ram, v + 0x12);
            if (maxSp > curSp) missingSp += maxSp - curSp;
            for (int partIndex = 4; partIndex <= 8; partIndex++)
            {
                int p = v + VehicleParts + partIndex * VehicleShelfStride;
                if (U16(ram, p) == 0) continue;
                int maxAmmo = U16(ram, p + 0x0E);
                int curAmmo = ram[At(p + 0x08)];
                if (maxAmmo > curAmmo) missingAmmo += maxAmmo - curAmmo;
            }
        }
        var economy = RoguelikeConfig.Current.Economy;
        double spPerPoint = double.IsFinite(economy.SpRefillCostPerPoint) ? Math.Max(0, economy.SpRefillCostPerPoint) : 0.12;
        int spMinCost = Math.Max(0, economy.SpRefillMinCost);
        int ammoPerRound = Math.Max(0, economy.AmmoRefillCostPerRound);
        int ammoMinCost = Math.Max(0, economy.AmmoRefillMinCost);
        int spCost = missingSp > 0 ? Math.Max(spMinCost, (int)Math.Ceiling(missingSp * spPerPoint)) : 0;
        int ammoCost = missingAmmo > 0 ? Math.Max(ammoMinCost, missingAmmo * ammoPerRound) : 0;
        return (missingSp, spCost, missingAmmo, ammoCost);
    }

    /// <summary>原版风格付费补给：花 G 修复全部出战战车破损部件并补满 SP，或补满弹药与特殊炮弹。</summary>
    internal static bool TryPaidRefillVehicles(byte[] ram, bool refillSp, bool refillAmmo, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法补充战车。"; return false; }
        var (missingSp, spCost, missingAmmo, ammoCost) = ComputeVehicleRefillCosts(ram);
        bool doSp = refillSp && missingSp > 0;
        bool doAmmo = refillAmmo && missingAmmo > 0;
        if (!doSp && !doAmmo)
        {
            note = refillSp && refillAmmo
                ? "出战战车 SP 与弹药均已满，无需补给。"
                : refillSp
                    ? "出战战车 SP 已满，无需补充。"
                    : refillAmmo
                        ? "出战战车弹药已满，无需补充。"
                        : "未选择需要补充的项目。";
            return false;
        }
        int totalCost = (doSp ? spCost : 0) + (doAmmo ? ammoCost : 0);
        if (U32(ram, Gold) < (uint)totalCost)
        {
            note = $"资金不足（补给需要 {totalCost} G）。";
            return false;
        }
        if (totalCost > 0 && !TryAddGold(ram, -totalCost, out _)) { note = "扣款失败。"; return false; }

        int partsFixed = 0, spFilled = 0, ammoFilled = 0, shellsFilled = 0;
        foreach (int rec in ActiveVehicleRecords(ram))
        {
            int v = VehicleBase + rec * VehicleStride;
            if (doSp)
            {
                for (int i = 0; i < VehiclePartCount; i++)
                {
                    int p = v + VehicleParts + i * VehicleShelfStride;
                    if (U16(ram, p) == 0) continue;
                    if (ram[At(p + 0x06)] != 0) { ram[At(p + 0x06)] = 0; partsFixed++; }
                }
                int maxSp = ComputeVehicleMaxSp(ram, v);
                if (U16(ram, v + 0x12) < maxSp) { W16(ram, v + 0x12, maxSp); spFilled++; }
            }
            if (doAmmo)
            {
                for (int i = 4; i <= 8; i++)
                {
                    int p = v + VehicleParts + i * VehicleShelfStride;
                    if (U16(ram, p) == 0) continue;
                    int maxAmmo = U16(ram, p + 0x0E);
                    if (maxAmmo <= 0) continue;
                    int target = Math.Min(maxAmmo, 255);
                    if (ram[At(p + 0x08)] < target) { ram[At(p + 0x08)] = (byte)target; ammoFilled++; }
                }
                for (int i = 0; i < VehicleSpecialShellSlots; i++)
                {
                    int e = v + VehicleSpecialShells + i * 2;
                    byte shellType = ram[At(e)];
                    byte qty = ram[At(e + 1)];
                    if (shellType != 0 && qty < 9) { ram[At(e + 1)] = 9; shellsFilled++; }
                }
            }
        }

        var details = new List<string>();
        if (partsFixed > 0) details.Add($"修复破损部件 {partsFixed} 处");
        if (spFilled > 0) details.Add($"补满装甲 SP {spFilled} 台（{missingSp} 点）");
        if (ammoFilled > 0) details.Add($"补满武器弹药 {ammoFilled} 门（{missingAmmo} 发）");
        if (shellsFilled > 0) details.Add($"补满特殊炮弹 {shellsFilled} 种");
        note = $"战车补给完成（花费 {totalCost} G）：" + string.Join("、", details) + "。";
        return true;
    }

    public static bool TryRecruitHuman(int record, out string note)
    {
        try { return TryRecruitHuman(Ram, record, out note); }
        catch (Exception ex) { note = "招募失败：" + ex.Message; return false; }
    }

    internal static bool TryRecruitHuman(byte[] ram, int record, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法招募队友。"; return false; }
        if (record is < 0 or >= HumanCount) { note = "原版角色记录编号无效（须在 0..9）。"; return false; }
        int h = HumanBase + record * HumanStride;
        int lv = U16(ram, h + 0x10);
        int maxHp = U16(ram, h + StatOffset);
        int str = U16(ram, h + StatOffset + 2);
        if (lv == 0 && maxHp == 0 && str == 0)
        {
            note = $"原版角色记录 {record + 1} 为空记录，不能招募。";
            return false;
        }
        int currentDog = unchecked((sbyte)ram[At(Party + 3)]);
        if (record == currentDog || s_knownAnimals.Contains(record))
        {
            note = $"原版记录 {record + 1} 是随行犬，不能作为人类队友编入出战位。";
            return false;
        }
        for (int i = 0; i < 4; i++)
        {
            int existing = unchecked((sbyte)ram[At(Party + i)]);
            if (existing == record)
            {
                note = $"原版角色记录 {record + 1} 已在队伍第 {i + 1} 位。";
                return false;
            }
        }
        int openSlot = -1;
        for (int i = 0; i < 3; i++)
        {
            if (unchecked((sbyte)ram[At(Party + i)]) < 0)
            {
                openSlot = i;
                break;
            }
        }
        if (openSlot < 0)
        {
            note = "原版人类出战位（1..3）已满，无法继续招募。";
            return false;
        }
        ram[At(Party + openSlot)] = unchecked((byte)(sbyte)record);
        ram[At(LiveSeats + openSlot)] = 0xFF;
        ram[At(CommittedSeats + openSlot)] = 0xFF;
        ram[At(PendingSeats + openSlot)] = 0xFF;
        // 新加入队友等级与主角保持一致
        int leadRec = unchecked((sbyte)ram[At(Party)]);
        if (leadRec >= 0 && leadRec < HumanCount)
        {
            int leadLv = U16(ram, HumanBase + leadRec * HumanStride + 0x10);
            if (leadLv > lv)
            {
                int delta = leadLv - Math.Max(1, lv);
                var growth = GetJobGrowth(ram[At(h + 0x0C)]);
                W16(ram, h + 0x10, leadLv);
                int stats = h + StatOffset;
                maxHp = Math.Clamp(U16(ram, stats) + growth.Hp * delta, 1, 9999);
                W16(ram, stats, maxHp);
                ReadOnlySpan<int> gains = [growth.Str, growth.Sta, growth.Spd, growth.Combat, growth.Drive, growth.Destroy, growth.Man];
                for (int i = 0; i < 7; i++)
                {
                    int addr = stats + 2 + i * 2;
                    W16(ram, addr, Math.Clamp(U16(ram, addr) + gains[i] * delta, 0, 9999));
                }
                lv = leadLv;
            }
        }
        ram[At(h + 0x0E)] = 0;
        if (maxHp > 0) W16(ram, h + HumanHpOffset, maxHp);
        SyncCharacterSkillsForLevel(ram, record);
        RestorePartySkillUses(ram);
        string job = RoguelikeOriginalData.JobName(ram[At(h + 0x0C)]);
        note = $"已招募 {job}（Lv.{lv}，HP {maxHp}）至出战第 {openSlot + 1} 位";
        return true;
    }

    /// <summary>荒野救助随行犬波奇：复用/初始化原版犬类角色记录并编入第 4 动物槽位。</summary>
    internal static bool TryRecruitPochy(byte[] ram, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法救助随行犬。"; return false; }
        if (unchecked((sbyte)ram[At(Party + 3)]) >= 0)
        {
            note = "随行犬波奇已在队伍中。";
            return false;
        }

        int leadLv = 15;
        int leadRec = unchecked((sbyte)ram[At(Party)]);
        if (leadRec is >= 0 and < HumanCount)
        {
            int rawLeadLv = U16(ram, HumanBase + leadRec * HumanStride + 0x10);
            if (rawLeadLv > 0) leadLv = rawLeadLv;
        }
        leadLv = Math.Max(15, leadLv);

        int rec = -1;
        for (int r = 0; r < HumanCount; r++)
        {
            if (ram[At(HumanBase + r * HumanStride + 0x0C)] == 15)
            {
                rec = r;
                break;
            }
        }

        bool fresh = false;
        if (rec < 0)
        {
            bool IsHumanUsed(int r)
            {
                for (int slot = 0; slot < 3; slot++)
                    if (unchecked((sbyte)ram[At(Party + slot)]) == r) return true;
                return false;
            }
            bool IsEmptyRecord(int r)
            {
                int rh = HumanBase + r * HumanStride;
                return U16(ram, rh + 0x10) == 0 && U16(ram, rh + StatOffset) == 0;
            }

            if (!IsHumanUsed(8) && IsEmptyRecord(8))
            {
                rec = 8;
            }
            else
            {
                for (int r = 7; r <= 9; r++)
                {
                    if (IsHumanUsed(r) || !IsEmptyRecord(r)) continue;
                    rec = r;
                    break;
                }
            }
            if (rec < 0) { note = "找不到可用的随行犬角色记录槽（7..9 均被占用）。"; return false; }
            fresh = true;
        }

        int h = HumanBase + rec * HumanStride;
        var growth = GetJobGrowth(15);
        int maxHp = Math.Clamp(120 + 20 * (leadLv - 1), 120, 9999);
        if (fresh)
        {
            ram.AsSpan(At(h), HumanStride).Clear();
            W16(ram, h + 0, 0x5162);
            W16(ram, h + 2, 0x5165);
            ram[At(h + 0x0C)] = 15;
            ram[At(h + 0x0D)] = 15;
            ram[At(h + 0x0E)] = 0;
            ram[At(h + 0x51)] = 0xFF;
        }

        W16(ram, h + 0x10, leadLv);
        W16(ram, h + 0x18, maxHp);
        W16(ram, h + 0x1A, maxHp);
        ReadOnlySpan<int> gains = [growth.Str, growth.Sta, growth.Spd, growth.Combat, 0, growth.Destroy, growth.Man];
        for (int i = 0; i < 7; i++)
            W16(ram, h + StatOffset + 2 + i * 2, 12 + gains[i] * (leadLv - 1));
        ram[At(h + 0x0E)] = 0;

        SyncCharacterSkillsForLevel(ram, rec);
        ram[At(Party + 3)] = (byte)rec;
        ram[At(LiveSeats + 3)] = 0xFF;
        ram[At(CommittedSeats + 3)] = 0xFF;
        ram[At(PendingSeats + 3)] = 0xFF;
        s_knownAnimals.Add(rec);
        RestorePartySkillUses(ram);

        string weaponNote = "";
        if (U16(ram, h + 0x2A) == 0)
        {
            var dogWeapon = RoguelikeOriginalData.Items
                .Where(it => it.Cat == 1 && RoguelikeOriginalData.IsDogEquipment(it.Id))
                .OrderBy(it => RoguelikeOriginalData.ItemTier(it.Id))
                .ThenBy(it => it.Price)
                .ThenBy(it => it.Id)
                .FirstOrDefault();
            if (dogWeapon != null)
            {
                W16(ram, h + 0x2A, dogWeapon.Id);
                weaponNote = $" · 已配发犬用主手武器「{dogWeapon.DisplayName}」";
            }
        }

        note = $"{(fresh ? "已救助并编入" : "已同步")}随行犬波奇（记录 {rec + 1}，Lv.{leadLv}，HP {maxHp}/{maxHp}）至第 4 动物槽位{weaponNote}";
        return true;
    }

    /// <summary>战车武器火力升星或轻量化改造；返回是否实际改造成功。</summary>
    internal static bool TryModifyVehicleWeapon(byte[] ram, int vehicleRecord, int partIndex, bool lightweight, int costGold, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法改造战车武器。"; return false; }
        if (vehicleRecord is < 0 or >= VehicleCount) { note = "原版战车记录编号无效。"; return false; }
        if (!ActiveVehicleRecords(ram).Contains(vehicleRecord))
        {
            note = $"原版战车记录 {vehicleRecord + 1} 当前未被占用，不能改造其武器。";
            return false;
        }
        if (partIndex is < 4 or > 8) { note = "战车武器槽位必须在 4..8 之间。"; return false; }
        int v = VehicleBase + vehicleRecord * VehicleStride;
        int p = v + VehicleParts + partIndex * VehicleShelfStride;
        int id = U16(ram, p);
        if (id == 0) { note = $"战车「{RoguelikeOriginalData.VehicleDefaultName(vehicleRecord)}」第 {partIndex} 号武器槽为空。"; return false; }

        int cost = Math.Max(0, costGold);
        if (U32(ram, Gold) < (uint)cost)
        {
            note = $"资金不足（改造需要 {cost} G）。";
            return false;
        }

        int stars = ram[At(p + 0x09)];
        int atk = U16(ram, p + 0x0C);
        int maxAmmo = U16(ram, p + 0x0E);
        int wt = U16(ram, p + 0x12);
        string vehicleName = RoguelikeOriginalData.VehicleDefaultName(vehicleRecord);
        string weaponName = RoguelikeOriginalData.ItemDisplayName(id);

        if (!lightweight)
        {
            if (stars >= 3) { note = "该武器已达 3★ 改造上限"; return false; }
            int atkGain = Math.Max(20, (int)Math.Round(atk * 0.14));
            int nativeAtk = RoguelikeOriginalData.VehiclePart(id)?.Atk ?? atk;
            if (nativeAtk > atk)
            {
                int restoreStep = (int)Math.Ceiling((nativeAtk - atk) / (double)Math.Max(1, 3 - stars));
                atkGain = Math.Max(atkGain, restoreStep);
            }
            int wtGain = Math.Max(5, (int)Math.Round(wt * 0.05));
            if (ComputeVehicleNetSp(ram, v) - wtGain < Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin))
            {
                note = "净载重余量不足，请先轻量化或升级引擎";
                return false;
            }
            if (cost > 0 && !TryAddGold(ram, -cost, out _)) { note = "扣款失败。"; return false; }

            int nextAtk = Math.Min(9999, atk + atkGain);
            int nextWt = Math.Min(65000, wt + wtGain);
            ram[At(p + 0x09)] = (byte)(stars + 1);
            W16(ram, p + 0x0C, nextAtk);
            W16(ram, p + 0x12, nextWt);
            string ammoText = "";
            if (maxAmmo is >= 1 and < 99)
            {
                int nextAmmo = Math.Min(99, maxAmmo + 2);
                W16(ram, p + 0x0E, nextAmmo);
                ram[At(p + 0x08)] = (byte)nextAmmo;
                ammoText = $"，弹药上限 {maxAmmo}→{nextAmmo}";
            }
            int newMaxSp = ComputeVehicleMaxSp(ram, v);
            if (U16(ram, v + 0x12) > newMaxSp) W16(ram, v + 0x12, newMaxSp);
            note = $"「{vehicleName}」{weaponName} 火力升星 {stars}★→{stars + 1}★：攻击 +{atkGain}，重量 +{wtGain}{ammoText}{(cost > 0 ? $"，费用 {cost} G" : "")}";
            return true;
        }

        if (wt <= 15) { note = "该武器已达轻量化极限"; return false; }
        int wtDrop = Math.Max(15, (int)Math.Round(wt * 0.22));
        int newWt = Math.Max(10, wt - wtDrop);
        int freed = wt - newWt;
        if (cost > 0 && !TryAddGold(ram, -cost, out _)) { note = "扣款失败。"; return false; }

        W16(ram, p + 0x12, newWt);
        int spMax = ComputeVehicleMaxSp(ram, v);
        int curSp = Math.Min(spMax, U16(ram, v + 0x12) + freed);
        W16(ram, v + 0x12, curSp);
        note = $"「{vehicleName}」{weaponName} 轻量化：重量 {wt}→{newWt}，释放载重 {freed}，当前 SP {curSp}/{spMax}{(cost > 0 ? $"，费用 {cost} G" : "")}";
        return true;
    }

    /// <summary>战术芯片战后局部恢复：按百分比回复队伍 HP/SP 与武器弹药。</summary>
    internal static string ApplyPostBattleChipRecovery(byte[] ram, bool healParty, int healHpPct, bool reviveParty, bool recoverVehicle, int spPct, int ammoPct)
    {
        if (ram.Length < RamSize) return "战术芯片战后恢复失败：主存镜像小于 4 MiB。";
        var parts = new List<string>();
        if (healParty)
        {
            int pct = Math.Clamp(healHpPct, 0, 100);
            int healed = 0, revived = 0;
            for (int slot = 0; slot < 4; slot++)
            {
                int rec = unchecked((sbyte)ram[At(Party + slot)]);
                if (rec < 0 || rec >= HumanCount) continue;
                int h = HumanBase + rec * HumanStride;
                int maxHp = U16(ram, h + StatOffset);
                if (maxHp <= 0) continue;
                int hp = U16(ram, h + HumanHpOffset);
                bool wasDead = (ram[At(h + 0x0E)] & 0x01) != 0 || hp == 0;
                if (reviveParty)
                {
                    if (wasDead) revived++;
                    ram[At(h + 0x0E)] = 0;
                }
                if (pct > 0)
                {
                    int next = Math.Min(maxHp, hp + maxHp * pct / 100);
                    if (next > hp)
                    {
                        W16(ram, h + HumanHpOffset, next);
                        healed++;
                    }
                }
            }
            if (healed > 0) parts.Add($"全队回复 HP {pct}%（{healed} 人）");
            if (revived > 0) parts.Add($"复活 {revived} 人");
        }

        if (recoverVehicle)
        {
            int spRate = Math.Clamp(spPct, 0, 100);
            int ammoRate = Math.Clamp(ammoPct, 0, 100);
            int spRestored = 0, ammoRestored = 0;
            foreach (int rec in ActiveVehicleRecords(ram))
            {
                int v = VehicleBase + rec * VehicleStride;
                int maxSp = ComputeVehicleMaxSp(ram, v);
                if (spRate > 0 && maxSp > 0)
                {
                    int curSp = U16(ram, v + 0x12);
                    int nextSp = Math.Min(maxSp, curSp + maxSp * spRate / 100);
                    if (nextSp > curSp)
                    {
                        W16(ram, v + 0x12, nextSp);
                        spRestored++;
                    }
                }
                if (ammoRate <= 0) continue;
                for (int i = 4; i <= 8; i++)
                {
                    int p = v + VehicleParts + i * VehicleShelfStride;
                    if (U16(ram, p) == 0) continue;
                    int maxAmmo = U16(ram, p + 0x0E);
                    if (maxAmmo <= 0) continue;
                    int curAmmo = ram[At(p + 0x08)];
                    int nextAmmo = Math.Min(Math.Min(maxAmmo, 255), curAmmo + maxAmmo * ammoRate / 100);
                    if (nextAmmo > curAmmo)
                    {
                        ram[At(p + 0x08)] = (byte)nextAmmo;
                        ammoRestored++;
                    }
                }
            }
            if (spRestored > 0) parts.Add($"战车回复 SP {spRate}%（{spRestored} 台）");
            if (ammoRestored > 0) parts.Add($"回复武器弹药 {ammoRate}%（{ammoRestored} 门）");
        }

        return parts.Count > 0
            ? "战术芯片战后恢复：" + string.Join(" · ", parts) + "。"
            : "战术芯片战后恢复：当前没有可恢复目标。";
    }

    public static bool TryGrantItem(int itemId, int qty, out string note)
    {
        try { return TryGrantItem(Ram, itemId, qty, out note); }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    internal static bool TryGrantItem(byte[] ram, int itemId, int qty, out string note)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法发放原版物品。"; return false; }
        RogueOriginalItem? item = RoguelikeOriginalData.Item(itemId);
        if (item == null) { note = $"未知原版物品 #{itemId}，不能发放。"; return false; }
        BagDef? def = item.Cat switch
        {
            8 => BagDefs.First(b => b.Key == "recovery"),
            9 => BagDefs.First(b => b.Key == "battle"),
            7 => BagDefs.First(b => b.Key == "ordinary"),
            1 or 2 or 3 or 4 or 5 or 6 when itemId is >= 357 and <= 654
                => BagDefs.First(b => b.Key == "equipment"),
            _ => null,
        };
        if (def == null)
        {
            note = $"物品 #{itemId} {item.DisplayName} 属于 {RoguelikeOriginalData.CategoryName(item.Cat)}，不在可发放的原版人类背包范围内。";
            return false;
        }
        if (qty < 1) { note = "发放数量必须至少为 1。"; return false; }

        // 人类武器与防具：若出战角色对应装备槽为空，优先自动装备到身上。
        int autoEquipped = 0;
        if (item.Cat is >= 1 and <= 6 && itemId is >= 357 and <= 654)
        {
            int[] slotOffsets = item.Cat switch
            {
                1 => [0x2A, 0x2C, 0x2E],
                2 => [0x30],
                3 => [0x32],
                5 => [0x34],
                4 => [0x36],
                6 => [0x38],
                _ => [],
            };
            for (int pSlot = 0; pSlot < 3 && qty > 0; pSlot++)
            {
                int rec = unchecked((sbyte)ram[At(Party + pSlot)]);
                if (rec < 0 || rec >= HumanCount) continue;
                int h = HumanBase + rec * HumanStride;
                foreach (int off in slotOffsets)
                {
                    if (qty <= 0) break;
                    if (U16(ram, h + off) == 0)
                    {
                        W16(ram, h + off, itemId);
                        qty--;
                        autoEquipped++;
                    }
                }
            }
            if (qty == 0)
            {
                note = $"已自动装备「{item.DisplayName}」×{autoEquipped}";
                return true;
            }
        }

        int maxQty = def.Width == 2 ? 255 : 65535;
        if (qty > maxQty) { note = $"{def.Title}单槽数量上限为 {maxQty}，不能发放 {qty} 件。"; return false; }
        if (def.Width == 2 ? itemId > 255 : itemId > 65535)
        {
            note = $"物品 #{itemId} 超出{def.Title}的槽位 ID 宽度。";
            return false;
        }

        // 优先叠加到已有同类槽位；达到单槽上限时仍可另找空槽拆分存放。
        for (int i = 0; i < def.Capacity; i++)
        {
            int at = def.Address + i * def.Width;
            int existingId = def.Width == 2 ? ram[At(at)] : U16(ram, at);
            int existingQty = def.Width == 2 ? ram[At(at + 1)] : U16(ram, at + 2);
            if (existingId != itemId) continue;
            if ((long)existingQty + qty > maxQty) continue;
            int updated = existingQty + qty;
            if (def.Width == 2) ram[At(at + 1)] = (byte)updated;
            else W16(ram, at + 2, updated);
            note = $"已向{def.Title}第 {i + 1} 槽叠加发放 #{itemId} {item.DisplayName} × {qty}，该槽现有 {updated} 件。";
            return true;
        }

        for (int i = 0; i < def.Capacity; i++)
        {
            int at = def.Address + i * def.Width;
            int existingId = def.Width == 2 ? ram[At(at)] : U16(ram, at);
            int existingQty = def.Width == 2 ? ram[At(at + 1)] : U16(ram, at + 2);
            if (existingId != 0 || existingQty != 0) continue;
            if (def.Width == 2)
            {
                ram[At(at)] = (byte)itemId;
                ram[At(at + 1)] = (byte)qty;
            }
            else
            {
                W16(ram, at, itemId);
                W16(ram, at + 2, qty);
            }
            note = $"已向{def.Title}第 {i + 1} 槽发放 #{itemId} {item.DisplayName} × {qty}。";
            return true;
        }

        note = $"{def.Title}没有空槽，也没有可继续叠加 #{itemId} {item.DisplayName} 的空间，发放失败。";
        return false;
    }

    internal static string DumpVehicleProbe()
    {
        byte[]? ram = NTRModern.WanHooks.MainRam;
        if (ram == null || ram.Length < RamSize) return "[ROGUELIKE_VEH_PROBE] ram_not_ready";
        var sb = new System.Text.StringBuilder();
        for (int slot = 0; slot < VehicleCount; slot++)
        {
            int v = VehicleBase + slot * VehicleStride;
            int p0 = U16(ram, v + 0x14);
            int p1 = U16(ram, v + 0x28);
            int p2 = U16(ram, v + 0x3C);
            int sp = U16(ram, v + 0x12);
            int cap = U16(ram, v + VehicleCapacity);
            int armorMax = U16(ram, v + 0x26);
            int obj18 = U16(ram, VehicleObjBase + slot * VehicleObjStride + 0x18);
            string tail = Convert.ToHexString(ram.AsSpan(At(v + 0x24E), 8));
            sb.Append($"[ROGUELIKE_VEH_PROBE] slot={slot} p0={p0} p1={p1} p2={p2} sp={sp}/{armorMax} cap={cap} obj18=0x{obj18:X4} tail={tail}\n");
        }
        return sb.ToString().TrimEnd();
    }

    public static bool TryWriteVehicleCargo(int record, int slot, int id, out string note)
    {
        try { return TryWriteVehicleCargo(Ram, record, slot, id, out note); }
        catch (Exception ex) { note = "货架写回失败：" + ex.Message; return false; }
    }

    public static bool TryGrantVehicleEquipment(int itemId, out string note, bool autoEquip = false)
    {
        try { return TryGrantVehicleEquipment(Ram, itemId, out note, autoEquip); }
        catch (Exception ex) { note = "发放战车装备失败：" + ex.Message; return false; }
    }

    internal static int GetMaxVehicleSpareLoad(byte[] ram)
    {
        if (ram.Length < RamSize) return 0;
        int best = 0;
        foreach (int rec in ActiveVehicleRecords(ram))
        {
            int v = VehicleBase + rec * VehicleStride;
            int sp = ComputeVehicleMaxSp(ram, v);
            if (sp > best) best = sp;
        }
        return best;
    }

    internal static int GetMaxVehicleEngineLoad(byte[] ram)
    {
        if (ram.Length < RamSize) return 0;
        int best = 0;
        foreach (int rec in ActiveVehicleRecords(ram))
        {
            int v = VehicleBase + rec * VehicleStride;
            if (U16(ram, v + 0x3C) != 0)
                best = Math.Max(best, U16(ram, v + 0x48));
        }
        return best;
    }

    internal static bool TryBoostPartyCombatStats(byte[] ram, int bonus, out string note)
    {
        if (ram.Length < RamSize) { note = "主存尚未就绪"; return false; }
        int count = 0;
        for (int slot = 0; slot < 4; slot++)
        {
            int rec = unchecked((sbyte)ram[At(Party + slot)]);
            if (rec < 0 || rec >= HumanCount) continue;
            int stats = HumanBase + rec * HumanStride + StatOffset;
            foreach (int off in new[] { 2, 8, 10, 12 })
                W16(ram, stats + off, Math.Clamp(U16(ram, stats + off) + bonus, 0, 9999));
            count++;
        }
        if (count == 0) { note = "无出战队员可强化"; return false; }
        note = $"全队攻击/战斗/驾驶/破坏 +{bonus}";
        return true;
    }

    internal static bool TryApplyStarterTradeoffs(byte[] ram, RogueStarterKit kit, out string note)
    {
        var parts = new List<string>();
        int lead = unchecked((sbyte)ram[At(Party)]);
        if (kit.StartLevelOverride > 0 && lead is >= 0 and < HumanCount)
        {
            int h = HumanBase + lead * HumanStride;
            int stats = h + StatOffset;
            W16(ram, h + 0x10, kit.StartLevelOverride);
            int curMaxHp = U16(ram, stats);
            int adjMaxHp = Math.Clamp((int)Math.Round(curMaxHp * (kit.StartLevelOverride / 15.0)), 120, 9999);
            W16(ram, stats, adjMaxHp);
            W16(ram, h + HumanHpOffset, adjMaxHp);
            SyncCharacterSkillsForLevel(ram, lead);
            parts.Add($"代价：Lv.{kit.StartLevelOverride}");
        }
        if (kit.HpPenaltyPercent > 0 && lead is >= 0 and < HumanCount)
        {
            int h = HumanBase + lead * HumanStride;
            int stats = h + StatOffset;
            int maxHp = U16(ram, stats);
            int penalized = Math.Clamp((int)Math.Round(maxHp * (100 - kit.HpPenaltyPercent) / 100.0), 80, maxHp);
            W16(ram, stats, penalized);
            W16(ram, h + HumanHpOffset, penalized);
            parts.Add($"代价：HP -{kit.HpPenaltyPercent}%");
        }
        if (kit.StarterVehicleRecord >= 0)
        {
            if (TryGrantVehicle(ram, kit.StarterVehicleRecord, out string vn, stage: 1))
                parts.Add(vn);
        }
        if (kit.StarterRecruitClassId >= 0)
        {
            int targetRec = -1;
            for (int r = 0; r < HumanCount; r++)
            {
                if (r == lead || unchecked((sbyte)ram[At(Party + 3)]) == r) continue;
                int hr = HumanBase + r * HumanStride;
                if (U16(ram, hr + 0x10) == 0 && U16(ram, hr + StatOffset) == 0) continue;
                int cid = ram[At(hr + 0x0C)];
                if (cid == kit.StarterRecruitClassId || cid == kit.StarterRecruitClassId + 8)
                {
                    targetRec = r;
                    break;
                }
            }
            if (targetRec >= 0 && TryRecruitHuman(ram, targetRec, out string rn))
                parts.Add(rn);
        }
        note = string.Join(" · ", parts);
        return true;
    }

    internal static bool TryGrantVehicleEquipment(byte[] ram, int itemId, out string note, bool autoEquip = false)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法发放战车装备。"; return false; }
        RogueVehiclePartDef? part = RoguelikeOriginalData.VehiclePart(itemId);
        if (part == null) { note = $"未知战车装备 #{itemId}。"; return false; }
        var owned = ActiveVehicleRecords(ram).OrderBy(x => x).ToList();
        if (owned.Count == 0) { note = "当前没有战车，无法接收战车装备。"; return false; }

        Span<byte> cache = stackalloc byte[VehicleShelfStride];
        cache.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(cache[0..2], (ushort)part.Id);
        cache[0x06] = 0; // intact
        cache[0x07] = (byte)(part.Cat is 14 or 15 or 16 ? 1 : 0);
        // C 装置（类别 13）的 +0x08 是星级/状态字节，不能写 MaxAmmo；命中/回避分别走 +0x0C/+0x0E。
        cache[0x08] = part.Cat == 13 ? (byte)0 : (byte)Math.Clamp(part.MaxAmmo, 0, 255);
        BinaryPrimitives.WriteUInt16LittleEndian(cache[0x0A..0x0C], (ushort)Math.Clamp(part.Def, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(cache[0x0C..0x0E], (ushort)Math.Clamp(part.Atk, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(cache[0x0E..0x10], (ushort)Math.Clamp(part.MaxAmmo, 0, 65535));
        BinaryPrimitives.WriteUInt16LittleEndian(cache[0x12..0x14], (ushort)Math.Clamp(part.Weight, 0, 65535));

        // 引擎：若某台已拥有战车的 1 号引擎载重更低，自动换装并按新最大 SP 回满（仅 autoEquip=true 时）
        if (autoEquip && part.Cat == 12)
        {
            foreach (int rec in owned)
            {
                int v = VehicleBase + rec * VehicleStride;
                int engAddr = v + 0x3C;
                int curLoad = U16(ram, engAddr) != 0 ? U16(ram, engAddr + 0x0C) : 0;
                if (part.Atk > curLoad)
                {
                    cache.CopyTo(ram.AsSpan(At(engAddr), VehicleShelfStride));
                    int newMaxSp = ComputeVehicleMaxSp(ram, v);
                    if (newMaxSp > 0) W16(ram, v + 0x12, newMaxSp);
                    note = $"已为「{RoguelikeOriginalData.VehicleDefaultName(rec)}」换装引擎「{part.Name}」（最大 SP {newMaxSp}）";
                    return true;
                }
            }
        }

        // C 装置（类别 13）：若新件对某台已拥有战车的评分更高且装入后仍保留 >= 60 净载重，则直接写入 v+0x28（仅 autoEquip=true 时）。
        if (autoEquip && part.Cat == 13)
        {
            int minCDeviceSpMargin = Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin);
            int cSlot = 0x28;
            foreach (int rec in owned)
            {
                int v = VehicleBase + rec * VehicleStride;
                int cAddr = v + cSlot;
                int curId = U16(ram, cAddr);
                int curWeight = curId != 0 ? U16(ram, cAddr + 0x12) : 0;
                int curHit = curId != 0 ? U16(ram, cAddr + 0x0C) : 0;
                int curEva = curId != 0 ? U16(ram, cAddr + 0x0E) : 0;
                int curDef = curId != 0 ? U16(ram, cAddr + 0x0A) : 0;
                int curScore = curHit + curEva + curDef / 10;
                int newScore = part.Atk + part.MaxAmmo + part.Def / 10;
                if (newScore <= curScore) continue;
                if (ComputeVehicleNetSp(ram, v) + curWeight - part.Weight < minCDeviceSpMargin) continue;
                cache.CopyTo(ram.AsSpan(At(cAddr), VehicleShelfStride));
                int newMaxSp = ComputeVehicleMaxSp(ram, v);
                if (U16(ram, v + 0x12) > newMaxSp) W16(ram, v + 0x12, newMaxSp);
                if (U16(ram, cAddr) != part.Id) { note = $"战车「{RoguelikeOriginalData.VehicleDefaultName(rec)}」C 装置写入校验失败"; return false; }
                GameLogger.Info("ROGUELIKE", $"[VEH_EQUIP] rec={rec} cdevice=0x{cSlot:X2} id={part.Id} w={part.Weight} maxSp={newMaxSp}");
                note = $"已为「{RoguelikeOriginalData.VehicleDefaultName(rec)}」自动装备 C 装置「{part.Name}」（剩 SP {newMaxSp}）";
                return true;
            }
        }

        // 武器与车载道具：严格检查剩余引擎载重 >= 60，避免超出载重导致原版提示剥装甲片锁死移动
        int minSpMargin = Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin);
        int neededHole = autoEquip
            ? (part.Cat switch
            {
                14 => 1,
                15 => 2,
                16 => 3,
                _ => 0,
            })
            : 0;

        bool anyOverloadBlocked = false;
        if (autoEquip && neededHole > 0)
        {
            foreach (int rec in owned)
            {
                int[] holes = RoguelikeOriginalData.VehicleChassisHoles(rec);
                int v = VehicleBase + rec * VehicleStride;
                int spare = ComputeVehicleNetSp(ram, v);
                for (int h = 0; h < Math.Min(5, holes.Length); h++)
                {
                    if (holes[h] != neededHole) continue;
                    int slotAddr = v + VehicleParts + (4 + h) * VehicleShelfStride;
                    if (U16(ram, slotAddr) == 0)
                    {
                        if (part.Cat != 12 && spare - part.Weight < minSpMargin)
                        {
                            anyOverloadBlocked = true;
                            continue;
                        }
                        cache.CopyTo(ram.AsSpan(At(slotAddr), VehicleShelfStride));
                        int newMaxSp = ComputeVehicleMaxSp(ram, v);
                        if (U16(ram, v + 0x12) > newMaxSp) W16(ram, v + 0x12, newMaxSp);
                        if (U16(ram, slotAddr) != part.Id) { note = $"战车「{RoguelikeOriginalData.VehicleDefaultName(rec)}」写入校验失败"; return false; }
                        GameLogger.Info("ROGUELIKE", $"[VEH_EQUIP] rec={rec} hole={h} id={part.Id} w={part.Weight} maxSp={newMaxSp}");
                        note = $"已为「{RoguelikeOriginalData.VehicleDefaultName(rec)}」自动装备「{part.Name}」（剩 SP {newMaxSp}）";
                        return true;
                    }
                }
            }
        }

        foreach (int rec in owned)
        {
            int v = VehicleBase + rec * VehicleStride;
            if (autoEquip && part.Cat != 12)
            {
                int spare = ComputeVehicleNetSp(ram, v);
                if (spare - part.Weight < minSpMargin)
                {
                    anyOverloadBlocked = true;
                    continue;
                }
            }
            int cap = Math.Clamp((int)U16(ram, v + VehicleCapacity), 0, VehicleShelfSlots);
            for (int s = 0; s < cap; s++)
            {
                int slotAddr = v + VehicleShelf + s * VehicleShelfStride;
                if (U16(ram, slotAddr) == 0)
                {
                    cache.CopyTo(ram.AsSpan(At(slotAddr), VehicleShelfStride));
                    int newMaxSp = ComputeVehicleMaxSp(ram, v);
                    if (U16(ram, v + 0x12) > newMaxSp) W16(ram, v + 0x12, newMaxSp);
                    if (U16(ram, slotAddr) != part.Id) { note = $"战车「{RoguelikeOriginalData.VehicleDefaultName(rec)}」货架写入校验失败"; return false; }
                    GameLogger.Info("ROGUELIKE", $"[VEH_EQUIP] rec={rec} shelf={s} id={part.Id} w={part.Weight} maxSp={newMaxSp}");
                    note = autoEquip
                        ? $"已放入「{RoguelikeOriginalData.VehicleDefaultName(rec)}」货架第 {s + 1} 格：「{part.Name}」"
                        : $"已放入「{RoguelikeOriginalData.VehicleDefaultName(rec)}」仓库第 {s + 1} 格：「{part.Name}」";
                    return true;
                }
            }
        }

        note = anyOverloadBlocked
            ? "引擎载重不足（请先在荒野驿站升级引擎）"
            : "所有战车货架已满，无法接收战车装备。";
        return false;
    }

    internal static string BuildVehiclePreviewSummary(int vehicleRecord)
    {
        if (vehicleRecord is < 0 or >= VehicleCount) return "";
        int[] holes = RoguelikeOriginalData.VehicleChassisHoles(vehicleRecord);
        int main = holes.Count(h => h == 1);
        int sub = holes.Count(h => h == 2);
        int se = holes.Count(h => h == 3);
        string holeDesc = string.Join(" / ", new[]
        {
            main > 0 ? $"主炮×{main}" : "",
            sub > 0 ? $"副炮×{sub}" : "",
            se > 0 ? $"S-E×{se}" : "",
        }.Where(x => x.Length > 0));
        if (string.IsNullOrEmpty(holeDesc)) holeDesc = "标准孔位";
        var starterWep = RoguelikeConfig.GetStarterWeaponForVehicle(vehicleRecord);
        string wepText = starterWep != null
            ? (RoguelikeOriginalData.VehiclePart(starterWep.ItemId)?.Name ?? $"#{starterWep.ItemId}")
            : "获取时随机配装武器/引擎/C装置";
        return $"底盘孔位：{holeDesc} · 初始武装：{wepText}";
    }

    private static string RandomizeNewVehicleLoadout(byte[] ram, int vehicleRecord, int stage)
    {
        var rng = Random.Shared;
        int v = VehicleBase + vehicleRecord * VehicleStride;
        int[] holes = RoguelikeOriginalData.VehicleChassisHoles(vehicleRecord);
        var added = new List<string>();
        int minMargin = Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin);

        static void WritePart(byte[] r, int addr, RogueVehiclePartDef part)
        {
            Span<byte> buf = stackalloc byte[VehicleShelfStride];
            buf.Clear();
            BinaryPrimitives.WriteUInt16LittleEndian(buf[0..2], (ushort)part.Id);
            buf[0x06] = 0;
            buf[0x07] = (byte)(part.Cat is 14 or 15 or 16 ? 1 : 0);
            buf[0x08] = part.Cat == 13 ? (byte)0 : (byte)Math.Clamp(part.MaxAmmo, 0, 255);
            BinaryPrimitives.WriteUInt16LittleEndian(buf[0x0A..0x0C], (ushort)Math.Clamp(part.Def, 0, 65535));
            BinaryPrimitives.WriteUInt16LittleEndian(buf[0x0C..0x0E], (ushort)Math.Clamp(part.Atk, 0, 65535));
            BinaryPrimitives.WriteUInt16LittleEndian(buf[0x0E..0x10], (ushort)Math.Clamp(part.MaxAmmo, 0, 65535));
            BinaryPrimitives.WriteUInt16LittleEndian(buf[0x12..0x14], (ushort)Math.Clamp(part.Weight, 0, 65535));
            buf.CopyTo(r.AsSpan(At(addr), VehicleShelfStride));
        }

        int maxTier = Math.Clamp(1 + Math.Max(1, stage) / 3, 2, 5);

        // 1. 随机适配引擎（优先载重不低于原引擎）
        var engines = RoguelikeOriginalData.VehicleParts
            .Where(p => p.Cat == 12 && p.Atk > 0 && !string.IsNullOrWhiteSpace(p.Name))
            .Where(p => RoguelikeOriginalData.VehiclePartTier(p.Id) <= maxTier)
            .ToList();
        int curEngLoad = U16(ram, v + 0x3C) != 0 ? U16(ram, v + 0x48) : 0;
        var betterEng = engines.Where(p => p.Atk >= Math.Max(800, curEngLoad)).ToList();
        if (betterEng.Count > 0)
        {
            var eng = betterEng[rng.Next(betterEng.Count)];
            WritePart(ram, v + 0x3C, eng);
            added.Add($"引擎「{eng.Name}」");
        }

        // 2. 随机 C 装置（确保净载重安全）
        var cunits = RoguelikeOriginalData.VehicleParts
            .Where(p => p.Cat == 13 && !string.IsNullOrWhiteSpace(p.Name))
            .Where(p => RoguelikeOriginalData.VehiclePartTier(p.Id) <= maxTier)
            .ToList();
        if (cunits.Count > 0)
        {
            int curCWeight = U16(ram, v + 0x28) != 0 ? U16(ram, v + 0x28 + 0x12) : 0;
            int netSp = ComputeVehicleNetSp(ram, v) + curCWeight;
            var fitC = cunits.Where(p => netSp - p.Weight >= minMargin).ToList();
            if (fitC.Count > 0)
            {
                var cu = fitC[rng.Next(fitC.Count)];
                WritePart(ram, v + 0x28, cu);
                added.Add($"C装置「{cu.Name}」");
            }
        }

        // 3. 按底盘孔位随机配装 1~3 把武器
        int installed = 0;
        for (int h = 0; h < Math.Min(5, holes.Length) && installed < 3; h++)
        {
            int holeType = holes[h];
            int cat = holeType switch { 1 => 14, 2 => 15, 3 => 16, _ => 0 };
            if (cat == 0) continue;
            int slotAddr = v + VehicleParts + (4 + h) * VehicleShelfStride;
            if (U16(ram, slotAddr) != 0) { installed++; continue; }
            int netSp = ComputeVehicleNetSp(ram, v);
            var wPool = RoguelikeOriginalData.VehicleParts
                .Where(p => p.Cat == cat && p.Atk > 0 && !string.IsNullOrWhiteSpace(p.Name))
                .Where(p => RoguelikeOriginalData.VehiclePartTier(p.Id) <= maxTier && netSp - p.Weight >= minMargin)
                .ToList();
            if (wPool.Count == 0) continue;
            var w = wPool[rng.Next(wPool.Count)];
            WritePart(ram, slotAddr, w);
            added.Add(w.Name);
            installed++;
        }

        return added.Count > 0 ? $" · 随机配装：{string.Join("/", added)}" : "";
    }

    /// <summary>肉鸽模式：自动把战车货架里的废铁（679..687 / 693 / 695，不含近战武器 #549）直接回收折算为金钱。</summary>
    internal static int AutoRecycleScrapToGold(byte[] ram, out string note)
    {
        note = "";
        if (ram.Length < RamSize) return 0;
        int totalGold = 0;
        int totalCount = 0;
        foreach (int rec in ActiveVehicleRecords(ram))
        {
            int v = VehicleBase + rec * VehicleStride;
            int cap = Math.Clamp((int)U16(ram, v + VehicleCapacity), 0, VehicleShelfSlots);
            for (int s = 0; s < cap; s++)
            {
                int slotAddr = v + VehicleShelf + s * VehicleShelfStride;
                int itemId = U16(ram, slotAddr);
                bool isScrap = itemId is (>= 679 and <= 687) or 693 or 695;
                if (!isScrap) continue;
                var def = RoguelikeOriginalData.Item(itemId);
                int value = def?.Price is > 0 ? def.Price : 200;
                ram.AsSpan(At(slotAddr), VehicleShelfStride).Clear();
                totalGold += value;
                totalCount++;
            }
        }
        if (totalGold > 0)
        {
            TryAddGold(ram, totalGold, out _);
            note = $"废铁自动回收 {totalCount} 件 → +{totalGold} G";
            GameLogger.Info("ROGUELIKE", $"[AUTO_SCRAP] count={totalCount} gold={totalGold}");
        }
        return totalGold;
    }

    /// <summary>当 4 个战车槽位已满时，用新战车替换指定槽位的现有战车并随机配装。</summary>
    internal static bool TryReplaceVehicleInSlot(byte[] ram, int seatSlot, int newVehicleRecord, int stage, out string note)
    {
        note = "";
        if (ram.Length < RamSize) { note = "主存尚未就绪"; return false; }
        if (seatSlot is < 0 or > 3) { note = "战车槽位必须在 1..4 之间"; return false; }
        if (newVehicleRecord is < 0 or >= VehicleCount) { note = "新战车编号无效"; return false; }
        int oldRec = unchecked((sbyte)ram[At(LiveSeats + seatSlot)]);
        string oldName = oldRec is >= 0 and < VehicleCount ? RoguelikeOriginalData.VehicleDefaultName(oldRec) : "空位";
        if (oldRec is >= 0 and < VehicleCount)
        {
            // 解除旧战车占位
            W16(ram, VehicleObjBase + oldRec * VehicleObjStride + 0x18, 0x0000);
        }
        ram[At(LiveSeats + seatSlot)] = 0xFF;
        ram[At(CommittedSeats + seatSlot)] = 0xFF;
        ram[At(PendingSeats + seatSlot)] = 0xFF;

        if (!TryGrantVehicle(ram, newVehicleRecord, out string gNote, stage))
        {
            // 回滚旧战车占位
            if (oldRec is >= 0 and < VehicleCount)
            {
                W16(ram, VehicleObjBase + oldRec * VehicleObjStride + 0x18, 0x0008);
                ram[At(LiveSeats + seatSlot)] = (byte)oldRec;
                ram[At(CommittedSeats + seatSlot)] = (byte)oldRec;
            }
            note = gNote;
            return false;
        }
        note = $"已将「{oldName}」替换为：{gNote}";
        return true;
    }

    public static bool TryGrantVehicle(int vehicleRecord, out string note, int stage = 0)
    {
        try { return TryGrantVehicle(Ram, vehicleRecord, out note, stage); }
        catch (Exception ex) { note = "授予战车失败：" + ex.Message; return false; }
    }

    internal static bool TryGrantVehicle(byte[] ram, int vehicleRecord, out string note, int stage = 0)
    {
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法授予战车。"; return false; }
        if (vehicleRecord is < 0 or >= VehicleCount) { note = "原版战车槽位必须在 0..11 之间。"; return false; }
        int v = VehicleBase + vehicleRecord * VehicleStride;
        int chassisId = U16(ram, v + VehicleParts);
        int capacity = U16(ram, v + VehicleCapacity);
        RogueOriginalItem? chassis = RoguelikeOriginalData.Item(chassisId);
        if (chassis == null || chassis.Cat != 11 || capacity is < 1 or > VehicleShelfSlots)
        {
            note = $"原版战车槽位 #{vehicleRecord} 缺少有效的原版预初始化底盘或货架容量（chassis={chassisId}, cap={capacity}），拒绝伪造缓存。";
            return false;
        }
        if (ActiveVehicleRecords(ram).Contains(vehicleRecord))
        {
            note = $"原版战车槽位 #{vehicleRecord} 已由队伍成员乘坐/占用，无需重复授予。";
            return false;
        }
        int targetSlot = -1;
        for (int i = 0; i < 3; i++)
        {
            int member = unchecked((sbyte)ram[At(Party + i)]);
            if (member >= 0 && ram[At(LiveSeats + i)] == 0xFF && ram[At(CommittedSeats + i)] == 0xFF)
            {
                targetSlot = i;
                break;
            }
        }
        if (targetSlot < 0 && ram[At(LiveSeats + 3)] == 0xFF && ram[At(CommittedSeats + 3)] == 0xFF)
        {
            // 所有出战人类均已乘车时，放入第 4 牵引槽位，避免覆盖已有战车导致车辆消失。
            targetSlot = 3;
        }
        if (targetSlot < 0)
        {
            note = "所有驾驶员与牵引位均已占用战车，无法接收更多战车。";
            return false;
        }
        // 生化坦克（槽位 6，底盘 1338）等配置了初始武器的战车：若获得时 5 个武器槽均为空，
        // 自动预装配置表中的初始武器（默认 13mm机枪 #920 → partIndex=5），避免上阵无武器可用。
        string bioWeaponNote = "";
        var starterWeapon = RoguelikeConfig.GetStarterWeaponForVehicle(vehicleRecord);
        if (starterWeapon != null && starterWeapon.ItemId > 0 && starterWeapon.PartIndex is >= 4 and <= 8)
        {
            bool hasAnyWeapon = false;
            for (int partIndex = 4; partIndex <= 8; partIndex++)
            {
                if (U16(ram, v + VehicleParts + partIndex * VehicleShelfStride) != 0)
                {
                    hasAnyWeapon = true;
                    break;
                }
            }
            if (!hasAnyWeapon)
            {
                var starterPart = RoguelikeOriginalData.VehiclePart(starterWeapon.ItemId);
                if (starterPart != null && ComputeVehicleNetSp(ram, v) - starterPart.Weight >= Math.Max(0, RoguelikeConfig.Current.Vehicles.MinSafeSpMargin))
                {
                    Span<byte> wCache = stackalloc byte[VehicleShelfStride];
                    wCache.Clear();
                    BinaryPrimitives.WriteUInt16LittleEndian(wCache[0..2], (ushort)starterPart.Id);
                    wCache[0x06] = 0; // intact
                    wCache[0x07] = 1; // paint
                    wCache[0x08] = (byte)Math.Clamp(starterPart.MaxAmmo, 0, 255);
                    BinaryPrimitives.WriteUInt16LittleEndian(wCache[0x0A..0x0C], (ushort)Math.Clamp(starterPart.Def, 0, 65535));
                    BinaryPrimitives.WriteUInt16LittleEndian(wCache[0x0C..0x0E], (ushort)Math.Clamp(starterPart.Atk, 0, 65535));
                    BinaryPrimitives.WriteUInt16LittleEndian(wCache[0x0E..0x10], (ushort)Math.Clamp(starterPart.MaxAmmo, 0, 65535));
                    BinaryPrimitives.WriteUInt16LittleEndian(wCache[0x12..0x14], (ushort)Math.Clamp(starterPart.Weight, 0, 65535));
                    int hole2Addr = v + VehicleParts + starterWeapon.PartIndex * VehicleShelfStride;
                    wCache.CopyTo(ram.AsSpan(At(hole2Addr), VehicleShelfStride));
                    bioWeaponNote = $"（已预装「{starterPart.Name}」）";
                }
            }
        }
        // 为新获得战车随机配装武器、引擎与 C 装置（尊重孔位与安全载重）
        string randomGearNote = RandomizeNewVehicleLoadout(ram, vehicleRecord, stage);
        // 默认补满新战车的破损、SP、武器弹药与特殊炮弹，并标记地图对象为已拥有（0x0008）
        int pf = 0, sr = 0, ar = 0, shr = 0;
        RepairSingleVehicle(ram, vehicleRecord, ref pf, ref sr, ref ar, ref shr);
        // 前期强力战车按当前战区限幅初始武器攻击力（0★），可在驿站花钱升星恢复原版火力。
        int limitedWeapons = 0;
        int weaponCap = 0;
        int? earlyWeaponCap = RoguelikeConfig.GetEarlyWeaponAtkCap(stage);
        if (earlyWeaponCap is > 0)
        {
            int cap = earlyWeaponCap.Value;
            weaponCap = cap;
            for (int partIndex = 4; partIndex <= 8; partIndex++)
            {
                int p = v + VehicleParts + partIndex * VehicleShelfStride;
                if (U16(ram, p) == 0) continue;
                if (U16(ram, p + 0x0C) > cap)
                {
                    W16(ram, p + 0x0C, cap);
                    ram[At(p + 0x09)] = 0;
                    limitedWeapons++;
                }
            }
        }
        W16(ram, VehicleObjBase + vehicleRecord * VehicleObjStride + 0x18, 0x0008);
        if (U16(ram, v) == 0 && U16(ram, v + 2) == 0)
        {
            int num = vehicleRecord + 1;
            W16(ram, v, 0xFF10 + num / 10);
            W16(ram, v + 2, 0xFF10 + num % 10);
        }
        ram[At(LiveSeats + targetSlot)] = (byte)vehicleRecord;
        ram[At(CommittedSeats + targetSlot)] = (byte)vehicleRecord;
        ram[At(PendingSeats + targetSlot)] = 0xFF;
        // 同步所有已拥有战车的归队标记与地图坐标（从有坐标的在队战车拷贝，避免下车后消失在地图 0）。
        SyncOwnedVehicleWorldState(ram);
        string vehName = RoguelikeOriginalData.VehicleDefaultName(vehicleRecord);
        note = targetSlot == 3
            ? $"已接收战车「{vehName}」并编入牵引位"
            : $"已接收战车「{vehName}」并分配给第 {targetSlot + 1} 位驾驶员";
        if (!string.IsNullOrEmpty(bioWeaponNote))
            note += bioWeaponNote;
        if (!string.IsNullOrEmpty(randomGearNote))
            note += randomGearNote;
        if (limitedWeapons > 0)
            note += $"（武器已按当前战区限幅至 {weaponCap} 攻·0★，可在驿站升星解锁原版火力）";
        return true;
    }

    internal static bool TryWriteVehicleCargo(byte[] ram, int record, int slot, int id, out string note)
    {
        if (record is < 0 or >= VehicleCount) { note = "原版战车记录编号无效。"; return false; }
        if (!ActiveVehicleRecords(ram).Contains(record))
        {
            note = $"原版角色记录 {record + 1} 当前没有占用的战车，不能修改预留模板的货架。";
            return false;
        }
        int vehicle = VehicleBase + record * VehicleStride;
        int capacity = U16(ram, vehicle + VehicleCapacity);
        if (slot < 0 || slot >= capacity || capacity > VehicleShelfSlots)
        { note = $"该原版战车货架容量为 {capacity}，槽位须在 1..{capacity} 之间。"; return false; }
        if (id != 0 && RoguelikeOriginalData.Item(id) == null)
        { note = "货架物品必须使用原版物品表中的有效 ID；0 表示清空。"; return false; }
        int at = vehicle + VehicleShelf + slot * VehicleShelfStride;
        ushort existing = U16(ram, at);
        if (id == 0)
        {
            if (existing == 0)
            {
                note = $"角色记录 {record + 1} 的战车货架第 {slot + 1} 格已经是空槽。";
                return true;
            }
            ram.AsSpan(At(at), VehicleShelfStride).Clear();
            note = $"已清空角色记录 {record + 1} 的战车货架第 {slot + 1} 格。";
            return true;
        }
        if (existing != id)
        {
            // 20 字节是原版装备缓存，不仅是一个 ID。直接写 ID 会留下旧装备属性，
            // 因此在尚未调用原版背包转移/缓存初始化前，不开放凭空装入。
            note = "货架格子是原版 20 字节装备缓存；当前仅允许卸下已有格或保持原物，装入/移动请走原版操作。";
            return false;
        }
        note = $"角色记录 {record + 1} 的战车货架第 {slot + 1} 格保持原物：#{id} {RoguelikeOriginalData.Item(id)!.DisplayName}。";
        return true;
    }

    public static bool TryWriteHuman(int record, string field, int value, out string note)
    {
        if (record < 0 || record >= HumanCount) { note = "角色记录编号无效"; return false; }
        try
        {
            byte[] ram = Ram;
            int h = HumanBase + record * HumanStride;
            int stats = h + StatOffset;
            switch (field)
            {
                case "level":
                    if (value is < 1 or > 99) { note = "原版等级范围 1..99"; return false; }
                    W16(ram, h + 0x10, value);
                    SyncCharacterSkillsForLevel(ram, record);
                    note = $"已写回记录 {record + 1}：等级 {value}";
                    return true;
                case "exp":
                    if (value is < 0 or > 9_999_999) { note = "经验范围 0..9999999"; return false; }
                    W32(ram, h + 0x14, (uint)value); note = $"已写回记录 {record + 1}：经验 {value}"; return true;
                case "hp":
                {
                    int max = U16(ram, stats);
                    if (value < 0 || value > max) { note = $"当前 HP 必须在 0..最大 HP({max}) 之间"; return false; }
                    W16(ram, h + HumanHpOffset, value); note = $"已写回记录 {record + 1}：当前 HP {value}"; return true;
                }
                case "maxhp":
                    if (value is < 1 or > 9999) { note = "最大 HP 范围 1..9999"; return false; }
                    W16(ram, stats, value);
                    if (U16(ram, h + HumanHpOffset) > value) W16(ram, h + HumanHpOffset, value);
                    note = $"已写回记录 {record + 1}：最大 HP {value}"; return true;
                case "strength": return WriteStat(ram, stats + 2, record, "腕力", value, out note);
                case "stamina": return WriteStat(ram, stats + 4, record, "体力", value, out note);
                case "speed": return WriteStat(ram, stats + 6, record, "速度", value, out note);
                case "combat": return WriteStat(ram, stats + 8, record, "战斗等级", value, out note);
                case "drive": return WriteStat(ram, stats + 10, record, "驾驶等级", value, out note);
                case "destroy": return WriteStat(ram, stats + 12, record, "破坏", value, out note);
                case "manliness": return WriteStat(ram, stats + 14, record, "男子气概", value, out note);
                default: note = "未知原版角色属性字段"; return false;
            }
        }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    private static bool WriteStat(byte[] ram, int address, int record, string label, int value, out string note)
    {
        if (value is < 0 or > 9999) { note = $"{label}范围 0..9999"; return false; }
        W16(ram, address, value);
        note = $"已写回记录 {record + 1}：{label} {value}";
        return true;
    }

    public static bool TryWriteParty(int slot, int record, out string note)
    {
        if (slot is < 0 or > 3) { note = "队伍位置必须是 0..3"; return false; }
        if (record < -1 || record >= HumanCount) { note = "角色记录必须为 -1（空位）或 0..9"; return false; }
        try
        {
            byte[] ram = Ram;
            int currentDog = unchecked((sbyte)ram[At(Party + 3)]);
            if (slot == 3 && record >= 0 && record != currentDog)
            {
                note = "原版随行犬位只允许保留当前犬记录或把 0 写入清空；尚未确认其他记录的物种，不能把人类记录当作犬写入。";
                return false;
            }
            if (slot < 3 && record >= 0 && (record == currentDog || s_knownAnimals.Contains(record)))
            {
                note = $"原版记录 {record + 1} 当前是随行犬，不能编入人类出战位。";
                return false;
            }
            for (int i = 0; i < 4; i++)
            {
                if (i == slot) continue;
                int other = unchecked((sbyte)ram[At(Party + i)]);
                if (record >= 0 && other == record) { note = $"记录 {record + 1} 已在队伍第 {i + 1} 位，同一原版记录不能同时占两个位置"; return false; }
            }
            ram[At(Party + slot)] = unchecked((byte)(sbyte)record);
            // 未乘车保持 -1；只改队伍编号，不凭空授予或更换车辆。
            ram[At(LiveSeats + slot)] = 0xFF;
            ram[At(CommittedSeats + slot)] = 0xFF;
            ram[At(PendingSeats + slot)] = 0xFF;
            string seat = slot == 3 ? "原版第四位（随行犬位）" : $"原版人类出战位第 {slot + 1} 位";
            note = record < 0 ? $"已清空{seat}" : $"已将原版角色记录 {record + 1} 编入{seat}（未乘车）";
            return true;
        }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    private static bool ValidateBagWrite(BagDef def, int index, int id, int qty, out string note)
    {
        if (index < 0 || index >= def.Capacity) { note = $"{def.Title}槽位范围 0..{def.Capacity - 1}"; return false; }
        if (id == 0 && qty == 0)
        { note = ""; return true; }
        else
        {
            RogueOriginalItem? item = RoguelikeOriginalData.Item(id);
            if (item == null) { note = "物品 ID 必须来自内嵌原版目录 0..1606"; return false; }
            if (id == 0) { note = "清空槽位时数量也必须为 0；普通物品不能使用占位 ID 0"; return false; }
            bool allowed = def.Rule switch
            {
                "recovery" => item.Cat == 8,
                "battle" => item.Cat == 9,
                "ordinary" => item.Cat == 7,
                "equipment" => item.Cat is >= 1 and <= 6 && id >= 357 && id <= 654,
                _ => false,
            };
            if (!allowed)
            {
                note = def.Rule switch
                {
                    "recovery" => $"恢复道具区只接受原版治疗道具（类别 8）；#{id} 是 {RoguelikeOriginalData.CategoryName(item.Cat)}",
                    "battle" => $"战斗道具区只接受原版战斗道具（类别 9）；#{id} 是 {RoguelikeOriginalData.CategoryName(item.Cat)}",
                    "ordinary" => $"普通道具区只接受原版其他道具（类别 7）；#{id} 是 {RoguelikeOriginalData.CategoryName(item.Cat)}",
                    _ => $"人类装备库只接受原版人类武器与防具 ID 357..654；#{id} 是 {RoguelikeOriginalData.CategoryName(item.Cat)}",
                };
                return false;
            }
            int maxQty = def.Width == 2 ? 255 : 65535;
            if (qty < 1 || qty > maxQty) { note = $"数量必须在 1..{maxQty}；清空请把数量和 ID 都设为 0"; return false; }
        }
        note = "";
        return true;
    }

    public static bool TryWriteBag(string key, int index, int id, int qty, out string note)
    {
        BagDef? def = BagDefs.FirstOrDefault(b => b.Key == key);
        if (def == null) { note = "未知背包"; return false; }
        if (!ValidateBagWrite(def, index, id, qty, out note)) return false;
        try
        {
            byte[] ram = Ram;
            int at = def.Address + index * def.Width;
            if (def.Width == 2) { ram[At(at)] = checked((byte)id); ram[At(at + 1)] = checked((byte)qty); }
            else { W16(ram, at, id); W16(ram, at + 2, qty); }
            note = id == 0 && qty == 0 ? $"已清空{def.Title}第 {index + 1} 槽" : $"已写回{def.Title}第 {index + 1} 槽：#{id} {RoguelikeOriginalData.Item(id)?.DisplayName} × {qty}";
            return true;
        }
        catch (Exception ex) { note = "写回失败：" + ex.Message; return false; }
    }

    /// <summary>装备变卖回收价：原价 45%，无原价时按档位兜底。</summary>
    private static int ComputeSalvageValue(int itemId, bool isVehiclePart)
    {
        double rate = RoguelikeConfig.Current.Economy.SalvageRefundRate;
        if (!double.IsFinite(rate)) rate = 0.45;
        rate = Math.Clamp(rate, 0.05, 1.0);
        if (isVehiclePart)
        {
            int price = RoguelikeOriginalData.VehiclePart(itemId)?.Price ?? 0;
            int value = price > 0
                ? (int)Math.Round(price * rate)
                : RoguelikeOriginalData.VehiclePartTier(itemId) * 160;
            return Math.Clamp(value, 60, 3500);
        }
        int itemPrice = RoguelikeOriginalData.Item(itemId)?.Price ?? 0;
        int itemValue = itemPrice > 0
            ? (int)Math.Round(itemPrice * rate)
            : RoguelikeOriginalData.ItemTier(itemId) * 90;
        return Math.Clamp(itemValue, 40, 2500);
    }

    /// <summary>变卖人类背包槽位中的 1 件装备，按回收价返还金钱。</summary>
    internal static bool TrySellBagItem(byte[] ram, string bagKey, int slotIndex, out int refund, out string note, float salvageMult = 1.0f)
    {
        refund = 0;
        note = "";
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法变卖物品。"; return false; }
        BagDef? def = BagDefs.FirstOrDefault(b => b.Key == bagKey);
        if (def == null) { note = $"未知背包“{bagKey}”。"; return false; }
        if (slotIndex < 0 || slotIndex >= def.Capacity) { note = $"{def.Title}槽位范围 0..{def.Capacity - 1}"; return false; }
        int at = def.Address + slotIndex * def.Width;
        int id = def.Width == 2 ? ram[At(at)] : U16(ram, at);
        int qty = def.Width == 2 ? ram[At(at + 1)] : U16(ram, at + 2);
        if (id == 0 || qty <= 0) { note = $"{def.Title}第 {slotIndex + 1} 槽为空，无法变卖。"; return false; }

        int value = (int)Math.Round(ComputeSalvageValue(id, false) * Math.Clamp(salvageMult, 0.5f, 3.0f));
        if (def.Width == 2)
        {
            if (qty > 1) ram[At(at + 1)] = (byte)(qty - 1);
            else { ram[At(at)] = 0; ram[At(at + 1)] = 0; }
        }
        else
        {
            if (qty > 1) W16(ram, at + 2, qty - 1);
            else { W16(ram, at, 0); W16(ram, at + 2, 0); }
        }
        if (!TryAddGold(ram, value, out string goldNote)) { note = goldNote; return false; }
        refund = value;
        string name = RoguelikeOriginalData.ItemDisplayName(id);
        note = $"已变卖{def.Title}第 {slotIndex + 1} 槽「{name}」×1，回收 {value} G。{goldNote}";
        return true;
    }

    /// <summary>变卖已拥有战车货架槽位中的 1 件装备，清空 20B 缓存并释放重量。</summary>
    internal static bool TrySellVehicleShelfItem(byte[] ram, int vehicleRecord, int shelfSlot, out int refund, out string note, float salvageMult = 1.0f)
    {
        refund = 0;
        note = "";
        if (ram.Length < RamSize) { note = "主存镜像小于 4 MiB，无法变卖战车装备。"; return false; }
        if (vehicleRecord is < 0 or >= VehicleCount) { note = "原版战车记录编号无效。"; return false; }
        if (!ActiveVehicleRecords(ram).Contains(vehicleRecord))
        {
            note = $"原版战车记录 {vehicleRecord + 1} 当前未被占用，不能变卖其货架装备。";
            return false;
        }
        int v = VehicleBase + vehicleRecord * VehicleStride;
        int capacity = U16(ram, v + VehicleCapacity);
        if (shelfSlot < 0 || shelfSlot >= capacity || capacity > VehicleShelfSlots)
        { note = $"该原版战车货架容量为 {capacity}，槽位须在 1..{capacity} 之间。"; return false; }
        int at = v + VehicleShelf + shelfSlot * VehicleShelfStride;
        int id = U16(ram, at);
        if (id == 0) { note = $"角色记录 {vehicleRecord + 1} 的战车货架第 {shelfSlot + 1} 格为空，无法变卖。"; return false; }

        int value = (int)Math.Round(ComputeSalvageValue(id, true) * Math.Clamp(salvageMult, 0.5f, 3.0f));
        ram.AsSpan(At(at), VehicleShelfStride).Clear();
        int newMaxSp = ComputeVehicleMaxSp(ram, v);
        if (U16(ram, v + 0x12) > newMaxSp) W16(ram, v + 0x12, newMaxSp);
        if (!TryAddGold(ram, value, out string goldNote)) { note = goldNote; return false; }
        refund = value;
        string name = RoguelikeOriginalData.ItemDisplayName(id);
        note = $"已变卖战车「{RoguelikeOriginalData.VehicleDefaultName(vehicleRecord)}」货架第 {shelfSlot + 1} 格「{name}」×1，回收 {value} G（剩 SP {newMaxSp}）。{goldNote}";
        return true;
    }
}
