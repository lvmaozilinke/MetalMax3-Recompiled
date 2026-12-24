using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LibRecomp;
using MetalMax3;
using MetalMax3.Experimental;
using MetalMax3.Experimental.BattleDebug;
using MetalMax3.NativeGame;
using NTRModern;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;
using Scheduler = NTRModern.ARM9.Scheduler;
using MetalMax3.Roguelike;

// 在独立进程内使用合成菜单和显存，避免接触玩家的 ROM 和存档。
static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

static void TestOriginalVehicleOccupancy()
{
    byte[] ram = new byte[0x400000];
    Array.Fill(ram, (byte)0xff, 0x19f7fc, 4); // live seats
    Array.Fill(ram, (byte)0xff, 0x19f804, 4); // committed seats

    Check(RoguelikeOriginalNative.ActiveVehicleRecords(ram).Count == 0,
        "empty original party seats expose no template vehicle");

    ram[0x19f7fc] = 4;       // slot 0 occupies vehicle record 4
    ram[0x19f7fd] = 7;       // slot 1 occupies vehicle record 7
    ram[0x19f806] = 4;       // slot 2 committed to same shared vehicle
    ram[0x19f807] = 5;       // slot 3 committed to another vehicle
    var active = RoguelikeOriginalNative.ActiveVehicleRecords(ram);
    Check(active.SetEquals([4, 5, 7]),
        "only live/committed vehicle records are exposed, shared seating is deduplicated");

    Array.Fill(ram, (byte)0xff, 0x19f7fc, 4);
    ram[0x19f7fc] = 0xff;    // invalid seat id must not select vehicle record 255
    Check(RoguelikeOriginalNative.ActiveVehicleRecords(ram).SetEquals([4, 5]),
        "empty live seats fall back to still-committed vehicles and reject out-of-range ids");
}

static void TestOriginalVehicleCacheRoundTrip()
{
    const int ramBase = 0x02000000;
    static int A(int address) => address - ramBase;
    static void WriteU16(byte[] ram, int address, int value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(A(address), 2), (ushort)value);
    static void WriteU32(byte[] ram, int address, uint value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(A(address), 4), value);
    byte[] ram = new byte[0x400000];
    Array.Fill(ram, (byte)0xff, A(0x0219F7FC), 4);
    Array.Fill(ram, (byte)0xff, A(0x0219F804), 4);
    ram[A(0x0219F7FC)] = 4;
    WriteU32(ram, 0x0219F768, 1234);
    const int vehicle = 0x021A1B8C + 4 * 0x256;
    int[] partIds = [1304, 0, 771, 0, 904, 951, 998, 1008, 997];
    for (int i = 0; i < partIds.Length; i++)
    {
        int at = A(vehicle + 0x14 + i * 0x14);
        Array.Fill(ram, (byte)0xAB, at, 0x14);
        WriteU16(ram, vehicle + 0x14 + i * 0x14, partIds[i]);
    }
    // 原版 chassis 的 20 字节缓存字段 +0x0C 同时是车辆货仓容量，必须最后写。
    WriteU16(ram, vehicle + 0x20, 2);
    int cargo = vehicle + 0xC8;
    Array.Fill(ram, (byte)0x5A, A(cargo), 0x14);
    WriteU16(ram, cargo, 663);
    var snapshot = RoguelikeOriginalNative.BuildSnapshot(ram);
    Check(snapshot.Connected && snapshot.Gold == 1234, "snapshot uses the supplied original RAM image");
    Check(snapshot.Vehicles.Count == 1, "only the occupied original vehicle is exposed");
    var v = snapshot.Vehicles[0];
    Check(v.Record == 4 && v.Capacity == 2, "vehicle identity and capacity come from original fields");
    Check(v.Parts.Count == 7 && v.Parts[0].Id == 1304 && v.Parts[0].Index == 0 && v.Parts[2].Id == 904 && v.Parts[2].Index == 4,
        "nine original 20-byte equipment slots are read, including sparse indices");
    Check(v.Slots.Count == 1 && v.Slots[0].Id == 663 && v.Slots[0].Index == 0,
        "original cargo reads a cached item even when its catalog category is 20, not a human bag category");

    Check(!RoguelikeOriginalNative.TryWriteVehicleCargo(ram, 4, 1, 982, out string note) && note.Contains("装备缓存"),
        "handwriting only an item id into an occupied equipment cache is rejected");
    Check(!RoguelikeOriginalNative.TryWriteVehicleCargo(ram, 5, 0, 982, out _),
        "reserved unused vehicle template cannot be modified");
    Check(RoguelikeOriginalNative.TryWriteVehicleCargo(ram, 4, 0, 663, out _) &&
          System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(A(cargo), 2)) == 663,
        "keeping the original cached item is an idempotent no-op");
    Check(ram.AsSpan(A(cargo) + 2, 8).ToArray().All(x => x == 0x5A),
        "keeping the item does not corrupt the cached attributes");
    Check(RoguelikeOriginalNative.TryWriteVehicleCargo(ram, 4, 0, 0, out _) &&
          ram.AsSpan(A(cargo), 0x14).ToArray().All(x => x == 0),
        "unloading clears the complete 20-byte original cache, not just its id");
    Check(RoguelikeOriginalNative.TryWriteVehicleCargo(ram, 4, 0, 0, out _),
        "unloading an already empty cargo slot is safe");
    Check(RoguelikeOriginalNative.BuildSnapshot(ram).Vehicles[0].Slots.Count == 0,
        "the cleared slot is no longer exposed as an item");
    string page = RoguelikeHtml.Build(snapshot, "vehicle", null, false, 1, 1);
    Check(page.Contains(snapshot.Vehicles[0].Label) && page.Contains("灵子加农炮") &&
          page.Contains("orig_clear_vehicle:4:0") && !page.Contains("orig.vehicle.4.0.id"),
        "vehicle page exposes verified original parts as read-only and only offers cache-safe unloading");
}

static void TestRomCache()
{
    var directory = Directory.CreateTempSubdirectory();
    string path = Path.Combine(directory.FullName, "test.nds");
    try
    {
        byte[] bytes = new byte[0x170];
        bytes[0x15C] = 0x56;
        bytes[0x15D] = 0xCF;
        string hash = Convert.ToHexString(SHA1.HashData(bytes));
        Game.RegisterConfigPath(directory.FullName);
        Game.Register(new GameEntry("test", "test", RomVersions.ChineseMerged, SaveType.EEPROM64K, hash));
        File.WriteAllBytes(path, bytes);
        Check(Game.IsROMValid("test"), "alternate ROM");
        File.Delete(path);
        Check(Game.GetValidatedRomHash("test") == hash, "cached alternate hash");
        Check(Game.GetValidatedRomHash("other") == null, "unrelated game");

        // 重新选择 ROM 也必须更新缓存，不能沿用前一份文件的身份。
        bytes[0] = 1;
        string nextHash = Convert.ToHexString(SHA1.HashData(bytes));
        Game.Register(new GameEntry("next", "next", nextHash, SaveType.EEPROM64K));
        File.WriteAllBytes(path, bytes);
        Check(Game.SelectROM(path, "next") == ROMValidationError.Good, "select ROM");
        Check(Game.GetValidatedRomHash("next") == nextHash && Game.GetValidatedRomHash("test") == null,
            "replace cached hash");
    }
    finally
    {
        if (File.Exists(path)) File.Delete(path);
        File.Delete(Path.Combine(directory.FullName, "next.nds"));
        directory.Delete();
    }
}

static void TestDedicatedSavePath()
{
    var directory = Directory.CreateTempSubdirectory();
    try
    {
        Game.RegisterConfigPath(directory.FullName);
        Game.SavePathOverride = null;
        string original = Path.GetFullPath(Path.Combine(directory.FullName, "saves", "mm3.sav"));
        Check(Path.GetFullPath(Game.GetSavePath("mm3")) == original,
            "ordinary mode must address the original saves/mm3.sav");

        string dedicated = Path.Combine(directory.FullName, "saves", "roguelike", "mm3.sav");
        Game.SavePathOverride = dedicated;
        Check(Path.GetFullPath(Game.GetSavePath("mm3")) == Path.GetFullPath(dedicated),
            "roguelike mode must use its dedicated battery save");
        Check(Path.GetFullPath(Game.GetSavePath("mm3")) != original,
            "roguelike save must never overwrite the original save");
        Game.SavePathOverride = null;
        Check(Path.GetFullPath(Game.GetSavePath("mm3")) == original,
            "leaving roguelike must restore the original save path");
    }
    finally
    {
        Game.SavePathOverride = null;
        directory.Delete(true);
    }
}

static void TestRoguelikeRunEngineFlow()
{
    var ram = new byte[0x400000];
    // Party: slot 0 = rec 0 (lead), slot 1 = -1 (open), slot 2 = -1, slot 3 = rec 3 (dog)
    ram[0x0219F7F4 - 0x02000000] = 0;
    ram[0x0219F7F5 - 0x02000000] = 0xFF;
    ram[0x0219F7F6 - 0x02000000] = 0xFF;
    ram[0x0219F7F7 - 0x02000000] = 3;
    // Record 0: lv 1, hp 50/100 (+0x18 is CurrentHp, +0x00..0x0B is 6-glyph Name)
    int r0 = 0x021A0BCC - 0x02000000;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x18, 2), 50);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x10, 2), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x1A, 2), 100);
    // Write 多拉姆坎 -男 (6 glyphs) in RAM to verify in-RAM sanitization
    ushort[] rawDrum = [0x51AC, 0x4ECA, 0x52E7, 0x52F2, (ushort)'-', 0x7537];
    for (int g = 0; g < rawDrum.Length; g++)
        BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + g * 2, 2), rawDrum[g]);
    // Record 1: recruitable human, lv 2, hp 0/120
    int r1 = r0 + 0x70;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r1 + 0x18, 2), 0);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r1 + 0x10, 2), 2);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r1 + 0x1A, 2), 120);
    // Record 3: dog, lv 1, hp 80/80
    int r3 = r0 + 0x70 * 3;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r3 + 0x18, 2), 80);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r3 + 0x10, 2), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r3 + 0x1A, 2), 80);

    // 0) Run start init: sanitize in-RAM gender suffix, set lead Lv.15 & full HP at +0x18
    RoguelikeOriginalNative.InitializeRunStartInRam(ram, 15);
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x10, 2)) == 15, "lead initialized to Lv.15");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x18, 2)) == BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x1A, 2)), "lead full HP at +0x18");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x08, 2)) == 0 && BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x0A, 2)) == 0, "gender suffix stripped in RAM");
    // Reset lead back to lv 1 / hp 50/100 for remaining deterministic progression checks
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x10, 2), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x1A, 2), 100);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r0 + 0x18, 2), 50);

    // 1) Item granting across bag categories + stacking + invalid category rejection
    Check(RoguelikeOriginalNative.TryGrantItem(ram, 29, 3, out _), "grant recovery capsule");
    Check(RoguelikeOriginalNative.TryGrantItem(ram, 29, 2, out _), "stack recovery capsule");
    Check(ram[0x0219F918 - 0x02000000] == 29 && ram[0x0219F919 - 0x02000000] == 5, "recovery stacked to 5");
    Check(RoguelikeOriginalNative.TryGrantItem(ram, 62, 2, out _), "grant battle item");
    // Auto-equip: weapon 557 goes into empty weapon slot (+0x2A) on lead human record 0
    Check(RoguelikeOriginalNative.TryGrantItem(ram, 557, 1, out string eqNote), "grant & auto-equip human weapon");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x2A, 2)) == 557, "weapon 557 auto-equipped into slot +0x2A");
    Check(eqNote.Contains("自动装备"), $"auto-equip note returned: {eqNote}");
    Check(!RoguelikeOriginalNative.TryGrantItem(ram, 1198, 1, out _), "reject chassis in human bags");

    // 1b) Name glyph decode + strip gender suffix
    Check(RoguelikeOriginalData.DecodeNameGlyphs([0x51AC, 0x4ECA, 0x52E7, 0x52F2]) == "多拉姆坎", "decode 多拉姆坎 from glyphs");
    Check(RoguelikeOriginalData.DecodeNameGlyphs([0x52AD, 0x5BEE, 0x52C5]) == "雅典娜", "decode 雅典娜 from glyphs");

    // 2) Recruit valid human, reject dog and duplicate
    Check(!RoguelikeOriginalNative.TryRecruitHuman(ram, 3, out _), "reject recruiting dog");
    Check(!RoguelikeOriginalNative.TryRecruitHuman(ram, 0, out _), "reject recruiting existing lead");
    Check(RoguelikeOriginalNative.TryRecruitHuman(ram, 1, out _), "recruit human record 1");
    Check(ram[0x0219F7F5 - 0x02000000] == 1, "recruited into party slot 1");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r1 + 0x18, 2)) == 120, "recruited human healed from 0");

    // 3) Run engine progression: Stage 1 battle -> support claim keeps OTHER 2 cards unchanged -> revive + skill restore
    var run = new RoguelikeRunState();
    var snap = RoguelikeOriginalNative.BuildSnapshot(ram);
    run.GenerateNodesForStage(snap);
    Check(run.CurrentNodes.Count == 3, "stage 1 generates 3 nodes");
    var battleTitlesBefore = run.CurrentNodes
        .Where(n => n.Kind is RogueEventKind.Battle or RogueEventKind.EliteBattle)
        .Select(n => n.Title)
        .ToList();
    var supportNode = run.CurrentNodes.FirstOrDefault(n => n.Kind == RogueEventKind.RecruitAlly || n.Kind == RogueEventKind.SupplyCache);
    Check(supportNode != null && run.ApplyNonBattleNode(ram, supportNode.Id, out _), "apply stage 1 support node");
    Check(run.Stage == 1 && run.ClaimedStageSupport, "support node must NOT skip current battle stage");
    Check(run.CurrentNodes.Count == 2, "only claimed support node removed");
    var battleTitlesAfter = run.CurrentNodes.Select(n => n.Title).ToList();
    Check(battleTitlesBefore.SequenceEqual(battleTitlesAfter), "remaining battle cards preserved unchanged after support claim");

    // Mark ally record 1 dead (+0x0E=1, hp=0) and seed a skill entry to verify revive + skill uses restore
    ram[r1 + 0x0E] = 1;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(r1 + 0x18, 2), 0);
    int skTbl = (0x020E6D4C - 0x02000000) + 1 * 0x0E;
    ram[skTbl + 0] = 1; // minLv
    ram[skTbl + 2] = 5; // baseUses
    ram[skTbl + 3] = 2; // lvStep
    ram[r0 + 0x3A] = 1; // skillId=1
    ram[r0 + 0x3B] = 1; // depleted uses=1

    run.GeneratePostBattleRewards(run.CurrentNodes[0], snap);
    Check(run.PendingRewards.Count == 3, "post-battle generates 3 rewards");
    Check(run.ApplyReward(ram, "train", out _), "apply instant train reward");
    Check(run.Stage == 2, "advance to stage 2");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4)) >= 200u, "gold updated after support + train");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x10, 2)) == 2, "lead leveled up immediately to Lv.2");
    Check(ram[r1 + 0x0E] == 0 && BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r1 + 0x18, 2)) > 0, "dead ally revived by train reward");
    Check(ram[r0 + 0x3B] == 5, $"lead skill uses restored to 5 (got {ram[r0 + 0x3B]})");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(r0 + 0x14, 4)) == 60u, "lead exp updated to 60");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(r1 + 0x14, 4)) == 60u, "ally exp updated to 60");

    // 3b) Shop offer generation & purchase
    BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4), 5000u);
    run.GenerateShopOffers(RoguelikeOriginalNative.BuildSnapshot(ram));
    Check(run.ShopOffers.Count >= 4, "shop offers generated");
    var firstOffer = run.ShopOffers[0];
    Check(run.TryBuyShopOffer(ram, firstOffer.Id, out _), "buy shop offer succeeds");
    Check(firstOffer.Sold, "bought shop offer marked sold");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4)) == (uint)(5000 - firstOffer.Price), "gold deducted after shop purchase");

    // 3c) Dog gear filtered out when no dog in party
    var noDogSnap = RoguelikeOriginalNative.BuildSnapshot(ram);
    Check(!RoguelikeOriginalData.CanPartyEquip(
        RoguelikeOriginalData.Items.FirstOrDefault(it => RoguelikeOriginalData.IsDogEquipment(it.Id))?.Id ?? 0,
        ["主角"], hasDog: false) || !RoguelikeOriginalData.Items.Any(it => RoguelikeOriginalData.IsDogEquipment(it.Id)),
        "dog equipment filtered when hasDog=false");

    run.GenerateNodesForStage(RoguelikeOriginalNative.BuildSnapshot(ram));
    run.GeneratePostBattleRewards(run.CurrentNodes[0], RoguelikeOriginalNative.BuildSnapshot(ram));
    Check(run.ApplyReward(ram, "train", out _), "apply merged train reward with full heal and repair");
    Check(run.Stage == 3, "advance to stage 3");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(r0 + 0x18, 2)) >= 118, "lead healed and leveled up after merged train reward");

    run.GenerateNodesForStage(RoguelikeOriginalNative.BuildSnapshot(ram));
    var boss = run.CurrentNodes.FirstOrDefault(n => n.Kind == RogueEventKind.BountyBoss);
    Check(boss != null && boss.EnemyGroups is { Length: > 0 }, "stage 3 has valid bounty boss node");

    // Seats start empty (0xFF = on foot)
    Array.Fill(ram, (byte)0xFF, 0x0219F7FC - 0x02000000, 4);
    Array.Fill(ram, (byte)0xFF, 0x0219F804 - 0x02000000, 4);
    Array.Fill(ram, (byte)0xFF, 0x021A4830 - 0x02000000, 4);
    // 4) Grant pre-initialized vehicle safely and reject uninitialized vehicle
    int v1 = 0x021A1B8C - 0x02000000 + 0x256 * 1;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x12, 2), 0);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x14, 2), 1221); // valid cat 11 chassis
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x20, 2), 7);    // capacity 7
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x26, 2), 200);  // chassis weight 200
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x3C, 2), 1001); // engine 1 id
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x48, 2), 1200); // engine 1 load
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x4E, 2), 100);  // engine 1 weight
    Check(!RoguelikeOriginalNative.TryGrantVehicle(ram, 2, out _), "reject uninitialized vehicle slot 2");
    Check(RoguelikeOriginalNative.TryGrantVehicle(ram, 1, out _), "grant pre-initialized vehicle slot 1");
    Check(!RoguelikeOriginalNative.TryGrantVehicle(ram, 1, out _), "reject duplicate grant of active vehicle");
    int expectedMaxSp = RoguelikeOriginalNative.ComputeVehicleMaxSp(ram, 0x021A1B8C + 0x256 * 1);
    Check(expectedMaxSp == 900, $"vehicle max SP computed as engine load - weight (got {expectedMaxSp})");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(v1 + 0x12, 2)) == 900, "vehicle SP restored from ComputeVehicleMaxSp");
    Check(RoguelikeOriginalNative.BuildSnapshot(ram).Vehicles.Any(v => v.Record == 1), "granted vehicle visible in snapshot");

    // 4b) Full vehicle repair: damaged part, SP, weapon ammo, special shells
    ram[v1 + 0x14 + 0x06] = 1; // chassis damaged flag
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v1 + 0x12, 2), 123); // low SP
    int wSlot = v1 + 0x14 + 4 * 0x14; // weapon slot 4
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(wSlot, 2), 900); // weapon present
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(wSlot + 0x0E, 2), 32); // max ammo 32
    ram[wSlot + 0x08] = 3; // current ammo 3
    ram[wSlot + 0x06] = 2; // weapon damaged flag
    int shellAddr = v1 + 0x230; // special shells
    ram[shellAddr] = 5;     // shell type 5
    ram[shellAddr + 1] = 1; // qty 1
    Check(RoguelikeOriginalNative.TryRepairActiveVehicles(ram, out string repNote), "repair active vehicles succeeds");
    Check(ram[v1 + 0x14 + 0x06] == 0, "chassis damage cleared");
    Check(ram[wSlot + 0x06] == 0, "weapon damage cleared");
    Check(ram[wSlot + 0x08] == 32, "weapon ammo refilled to max");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(v1 + 0x12, 2)) == 900, "vehicle SP refilled to max");
    Check(ram[shellAddr + 1] == 9, "special shell qty refilled to 9");
    Check(repNote.Contains("修复") && repNote.Contains("弹药") && repNote.Contains("炮弹"), $"repair note descriptive: {repNote}");

    // 4c) Item effects catalog loaded from Excel JSON
    Check(RoguelikeOriginalData.HasItemEffect(29), "item 29 has Excel effect");
    Check(!string.IsNullOrWhiteSpace(RoguelikeOriginalData.ItemEffectSummary(557)), "item 557 has effect summary");

    // 4d) Dynamic scaling & non-repeating bounties
    var (s1Hp, s1Dmg, _, _, _) = RoguelikeRunState.ComputeStageScaling(1, RogueEventKind.Battle, 2);
    var (s6Hp, s6Dmg, _, _, _) = RoguelikeRunState.ComputeStageScaling(6, RogueEventKind.BountyBoss, 2);
    var (s10Hp, s10Dmg, _, _, _) = RoguelikeRunState.ComputeStageScaling(10, RogueEventKind.BountyBoss, 2);
    Check(s1Hp > 0 && s6Hp > s1Hp && s10Hp > s6Hp, "stage target HP scales upward smoothly");
    Check(s1Dmg > 0f && s6Dmg > s1Dmg && s10Dmg >= s6Dmg, "stage damage scale increases smoothly (clamped at 4x)");
    var highAtkMon = RoguelikeOriginalData.Monsters.FirstOrDefault(m => m.Id is >= 1 and <= 514 && m.Atk >= 180);
    if (highAtkMon != null)
    {
        var (_, h6Dmg, _, _, _) = RoguelikeRunState.ComputeStageScaling(6, RogueEventKind.BountyBoss, highAtkMon.Id);
        var (_, h10Dmg, _, _, _) = RoguelikeRunState.ComputeStageScaling(10, RogueEventKind.BountyBoss, highAtkMon.Id);
        Check(h10Dmg > h6Dmg, "high-ATK monster scales strictly upward from stage 6 to 10");
    }
    var bgSet = new HashSet<byte>();
    for (int i = 0; i < 12; i++) bgSet.Add(run.PickRandomBackgroundId());
    Check(bgSet.Count >= 4, $"random backgrounds vary (got {bgSet.Count} unique)");
    var seenBossTitles = new HashSet<string>();
    var endlessRun = new RoguelikeRunState();
    for (int st = 6; st <= 14; st += 2)
    {
        endlessRun.ContinueEndless();
        while (endlessRun.Stage < st) endlessRun.ContinueEndless();
        endlessRun.GenerateNodesForStage(snap);
        var bNode = endlessRun.CurrentNodes.FirstOrDefault(n => n.Kind == RogueEventKind.BountyBoss);
        Check(bNode != null && bNode.TargetEnemyHp > 0 && bNode.EnemyDamageScale > 0f, $"stage {st} has scaled bounty");
        seenBossTitles.Add(bNode!.Title);
    }
    Check(seenBossTitles.Count >= 4, $"endless bounties do not repeat immediately (got {seenBossTitles.Count})");

    // 5) Regression: TryTakeResolution must not clear active plan before battle capture arrives
    NativeEncounterLauncher.Reset();
    NativeEncounterLauncher.Install();
    RoguelikeBattleBridge.ResetActive();
    var testPlan = new RogueBattlePlan { Title = "regression", Groups = [[2, 1]] };
    Check(RoguelikeBattleBridge.TryStartBattle(testPlan), "start test battle plan");
    Check(!RoguelikeBattleBridge.TryTakeResolution(out _, out _), "resolution unavailable before capture");
    Check(RoguelikeBattleBridge.HasActivePlan, "active plan preserved while awaiting battle");
    Check(!RoguelikeBattleBridge.TryTakeResolution(out _, out _), "second poll still preserves active plan");
    Check(RoguelikeBattleBridge.HasActivePlan, "active plan still preserved after second poll");
    // 6) Regression: enemies clearing ActiveFlag on death must still report enemyAlive=0 (win)
    M.Poke<ushort>(BattleSlots.Entry(0) + BattleSlots.MonsterIndexOffset) = 0;
    M.Poke<byte>(BattleSlots.Entry(0) + BattleSlots.ActiveFlagOffset) = 1;
    M.Poke<ushort>(BattleSlots.Entry(0) + BattleSlots.CurrentHpOffset) = 100;
    for (uint s = BattleSlots.FirstEnemySlot; s <= BattleSlots.LastEnemySlot; s++)
    {
        M.Poke<ushort>(BattleSlots.Entry(s) + BattleSlots.MonsterIndexOffset) = 0xFFFF;
        M.Poke<byte>(BattleSlots.Entry(s) + BattleSlots.ActiveFlagOffset) = 0;
        M.Poke<ushort>(BattleSlots.Entry(s) + BattleSlots.CurrentHpOffset) = 0;
    }
    M.Poke<ushort>(BattleSlots.Entry(7) + BattleSlots.MonsterIndexOffset) = 1;
    M.Poke<byte>(BattleSlots.Entry(7) + BattleSlots.ActiveFlagOffset) = 1;
    M.Poke<ushort>(BattleSlots.Entry(7) + BattleSlots.CurrentHpOffset) = 60;
    M.Poke<ushort>(BattleSlots.Entry(8) + BattleSlots.MonsterIndexOffset) = 4;
    M.Poke<byte>(BattleSlots.Entry(8) + BattleSlots.ActiveFlagOffset) = 1;
    M.Poke<ushort>(BattleSlots.Entry(8) + BattleSlots.CurrentHpOffset) = 8;
    var aliveCap = RoguelikeBattleBridge.Sample(testPlan);
    Check(aliveCap is { EnemyTotal: 2, EnemyAlive: 2, PartyAlive: 1 }, "initial battle sample 2/2 alive");
    M.Poke<byte>(BattleSlots.Entry(7) + BattleSlots.ActiveFlagOffset) = 0;
    M.Poke<ushort>(BattleSlots.Entry(7) + BattleSlots.CurrentHpOffset) = 0;
    M.Poke<byte>(BattleSlots.Entry(8) + BattleSlots.ActiveFlagOffset) = 0;
    M.Poke<ushort>(BattleSlots.Entry(8) + BattleSlots.CurrentHpOffset) = 0;
    var deadCap = RoguelikeBattleBridge.Sample(testPlan);
    Check(deadCap is { EnemyTotal: 2, EnemyAlive: 0, PartyAlive: 1 }, "cleared ActiveFlag enemies sample as 0/2 alive (win)");
    RoguelikeBattleBridge.ResetActive();
    NativeEncounterLauncher.Reset();
}

static void TestPlaytestSixFixes()
{
    // 1. 职业映射校验（男 1..6，女 = 男 + 8）
    Check(RoguelikeOriginalData.JobName(0) == "主角", "class 0 is 主角");
    Check(RoguelikeOriginalData.JobName(1) == "猎人" && RoguelikeOriginalData.JobName(9) == "猎人", "class 1/9 is 猎人");
    Check(RoguelikeOriginalData.JobName(2) == "战士" && RoguelikeOriginalData.JobName(10) == "战士", "class 2/10 is 战士");
    Check(RoguelikeOriginalData.JobName(3) == "机械师" && RoguelikeOriginalData.JobName(11) == "机械师", "class 3/11 is 机械师");
    Check(RoguelikeOriginalData.JobName(4) == "护士" && RoguelikeOriginalData.JobName(12) == "护士", "class 4/12 is 护士");
    Check(RoguelikeOriginalData.JobName(5) == "摔跤手" && RoguelikeOriginalData.JobName(13) == "摔跤手", "class 5/13 is 摔跤手");
    Check(RoguelikeOriginalData.JobName(6) == "艺术家" && RoguelikeOriginalData.JobName(14) == "艺术家", "class 6/14 is 艺术家");
    Check(RoguelikeOriginalData.JobName(15) == "随行犬", "class 15 is 随行犬");

    // 2. 战车默认名称不回退成「原版物品 #xxxx」
    Check(RoguelikeOriginalData.VehicleDefaultName(1) == "巡逻车", "vehicle 1 default name is 巡逻车");
    Check(RoguelikeOriginalData.VehicleDefaultName(4) == "红狼战车", "vehicle 4 default name is 红狼战车");

    byte[] ram = new byte[0x400000];
    const int ramBase = 0x02000000;
    static int A(int addr) => addr - ramBase;
    static void W16(byte[] r, int addr, int val) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(A(addr), 2), (ushort)val);
    Array.Fill(ram, (byte)0xFF, A(0x0219F7F4), 4);
    Array.Fill(ram, (byte)0xFF, A(0x0219F7FC), 4);
    Array.Fill(ram, (byte)0xFF, A(0x0219F804), 4);
    Array.Fill(ram, (byte)0xFF, A(0x021A4830), 4);

    // 写入战车 #1 并验证快照名称为「巡逻车」而非「原版物品 #1221」
    ram[A(0x0219F7FC)] = 1;
    int v1 = 0x021A1B8C + 1 * 0x256;
    W16(ram, v1 + 0x14, 1221);
    W16(ram, v1 + 0x20, 7);
    var vSnap = RoguelikeOriginalNative.BuildSnapshot(ram);
    Check(vSnap.Vehicles.Count == 1 && vSnap.Vehicles[0].Name == "巡逻车" && !vSnap.Vehicles[0].Name.Contains("原版物品"),
        $"expected 巡逻车, got {vSnap.Vehicles.FirstOrDefault()?.Name}");

    // 3. 写入原版技能表条目 (0x020E6D4C + id*0x0E) 验证直接升到 Lv.15 自动补齐 5/10/15 级技能
    void SetSkillEntry(int id, byte minLv, byte hasUses, byte baseUses, byte lvStep)
    {
        int e = A(0x020E6D4C + id * 0x0E);
        ram[e] = minLv;
        ram[e + 1] = hasUses;
        ram[e + 2] = baseUses;
        ram[e + 3] = lvStep;
    }
    SetSkillEntry(4, 5, 0, 0, 0);
    SetSkillEntry(5, 10, 1, 5, 9);
    SetSkillEntry(6, 15, 1, 3, 10);
    SetSkillEntry(37, 1, 1, 5, 5);
    SetSkillEntry(38, 7, 1, 5, 3);
    SetSkillEntry(39, 15, 1, 5, 4);

    ram[A(0x0219F7F4)] = 0; // lead = rec 0
    int h0 = 0x021A0BCC;
    ram[A(h0 + 0x0C)] = 0; // 主角
    W16(ram, h0 + 0x10, 1);
    W16(ram, h0 + 0x1A, 100);
    RoguelikeOriginalNative.InitializeRunStartInRam(ram, 15);
    var heroSkills = Enumerable.Range(0, 9).Select(s => (Id: (int)ram[A(h0 + 0x3A + s * 2)], Uses: (int)ram[A(h0 + 0x3B + s * 2)])).ToList();
    Check(heroSkills.Any(x => x.Id == 4 && x.Uses == 0), "protagonist Lv.15 gets skill 4");
    Check(heroSkills.Any(x => x.Id == 5 && x.Uses == 5), "protagonist Lv.15 gets skill 5 with 5 uses");
    Check(heroSkills.Any(x => x.Id == 6 && x.Uses == 3), "protagonist Lv.15 gets skill 6 with 3 uses");

    // 招募摔跤手 (classId=5) 并同步到 Lv.15，验证自动补齐技能 37/38/39
    int h5 = 0x021A0BCC + 5 * 0x70;
    ram[A(h5 + 0x0C)] = 5;
    W16(ram, h5 + 0x10, 5);
    W16(ram, h5 + 0x1A, 200);
    Check(RoguelikeOriginalNative.TryRecruitHuman(ram, 5, out _), "recruit wrestler rec 5");
    var wSkills = Enumerable.Range(0, 9).Select(s => (int)ram[A(h5 + 0x3A + s * 2)]).ToHashSet();
    Check(wSkills.Contains(37) && wSkills.Contains(38) && wSkills.Contains(39), "wrestler synced to Lv.15 gets skills 37/38/39");

    // 4. 验证前 6 战区不会随机到激钢钻虎（怪物 ID 513）
    var run = new RoguelikeRunState();
    for (int trial = 0; trial < 30; trial++)
    {
        run.Reset();
        for (int stage = 1; stage <= 6; stage++)
        {
            while (run.Stage < stage) run.ContinueEndless();
            run.GenerateNodesForStage(null);
            Check(!run.CurrentNodes.Any(n => n.LeadMonsterId == 513 || (n.EnemyGroups != null && n.EnemyGroups.Any(g => g[0] == 513))),
                $"stage {stage} must not roll 激钢钻虎 (513)");
            Check(!run.CurrentNodes.Any(n => n.LeadMonsterId is 328 or 344 || (n.EnemyGroups != null && n.EnemyGroups.Any(g => g[0] is 328 or 344))),
                $"stage {stage} without vehicles must not roll 不安定粘液怪 (328) or 复制粘液怪 (344)");
        }
    }
}

static void TestVehicleGearChestAndSave()
{
    Check(RoguelikeOriginalData.VehicleParts.Count >= 100, "vehicle parts catalog loaded");
    var holes3 = RoguelikeOriginalData.VehicleChassisHoles(3);
    Check(holes3.Length == 5 && holes3[0] == 1 && holes3[1] == 2 && holes3[3] == 3, "tank #3 chassis holes match [1,2,2,3,3]");

    byte[] ram = new byte[0x400000];
    const int ramBase = 0x02000000;
    static int A(int addr) => addr - ramBase;
    static void W16(byte[] r, int addr, int val) =>
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(A(addr), 2), (ushort)val);
    static ushort R16(byte[] r, int addr) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(A(addr), 2));
    Array.Fill(ram, (byte)0xFF, A(0x0219F7F4), 4);
    Array.Fill(ram, (byte)0xFF, A(0x0219F7FC), 4);
    Array.Fill(ram, (byte)0xFF, A(0x0219F804), 4);
    Array.Fill(ram, (byte)0xFF, A(0x021A4830), 4);
    ram[A(0x0219F7F4)] = 0;
    ram[A(0x0219F7FC)] = 3; // owns tank #3
    int v3 = 0x021A1B8C + 3 * 0x256;
    W16(ram, v3 + 0x14, 1279);
    W16(ram, v3 + 0x20, 6);
    W16(ram, v3 + 0x3C, 730);
    W16(ram, v3 + 0x48, 1200); // Engine 1 load = 1200

    // 发放主炮 849（75mm炮）应自动装入孔位 0 (part[4])
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 849, out string gn) && gn.Contains("自动装备"),
        $"expected auto-equip main cannon, got {gn}");
    Check(R16(ram, v3 + 0x14 + 4 * 0x14) == 849, "main cannon written to weapon hole 0");

    // 发放引擎 716 应放入货架第 0 格
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 716, out string en) && en.Contains("货架"),
        $"expected engine in shelf, got {en}");
    Check(R16(ram, v3 + 0xC8) == 716, "engine written to shelf slot 0");

    // 校验合并后的 train 奖励与新增 chest 奖励
    int h0 = 0x021A0BCC;
    W16(ram, h0 + 0x10, 15);
    W16(ram, h0 + 0x18, 500);
    W16(ram, h0 + 0x1A, 500);
    var snap = RoguelikeOriginalNative.BuildSnapshot(ram);
    var run = new RoguelikeRunState();
    run.GenerateNodesForStage(snap);
    var battleNode = run.CurrentNodes.First(n => n.Kind == RogueEventKind.Battle);
    run.GeneratePostBattleRewards(battleNode, snap);
    Check(run.PendingRewards.Any(r => r.Id == "train" && r.LevelGain > 0 && r.RepairVehicles && r.FullHeal),
        "merged train reward upgrades level, heals, and repairs vehicles");
    Check(run.PendingRewards.Any(r => r.Id == "chest" && r.Items.Length >= 3 && r.VehicleItems is { Length: 1 }),
        "chest reward includes consumables, human gear, and compatible vehicle weapon");

    // 校验进度快照往返
    var dto = run.ExportSaveSnapshot(snap, RogueRunPhase.RewardSelect, true, "hunter_start");
    var restored = new RoguelikeRunState();
    restored.ImportSaveSnapshot(dto);
    Check(restored.Stage == run.Stage && restored.PendingRewards.Count == run.PendingRewards.Count && restored.CurrentNodes.Count == run.CurrentNodes.Count,
        "run save snapshot round-trips stage, nodes, and rewards");

    // 校验 32 种起步方案均引用有效原版物品 ID 且可随机抽取 3 个不重复方案
    Check(RogueStarterKits.All.Count >= 30, $"starter kit pool must be >= 30, got {RogueStarterKits.All.Count}");
    foreach (var kit in RogueStarterKits.All)
    {
        foreach (var (itemId, qty) in kit.Items)
        {
            var it = RoguelikeOriginalData.Item(itemId);
            Check(it != null && qty >= 1 && it.Cat is >= 1 and <= 9, $"starter kit {kit.Id} has invalid item {itemId}");
        }
    }
    run.RollStarterChoices();
    Check(run.CurrentStarterChoices.Count == 3 && run.CurrentStarterChoices.Select(k => k.Id).Distinct().Count() == 3,
        "RollStarterChoices produces 3 distinct kits");

    // 校验引擎自动升级与超重武器拦截（避免原版剥装甲片锁死移动）
    W16(ram, v3 + 0x3C, 716);
    W16(ram, v3 + 0x48, 400); // Engine 1 load = 400
    W16(ram, v3 + 0x12, 200);
    var heavyWep = RoguelikeOriginalData.VehicleParts.FirstOrDefault(p => p.Cat == 14 && p.Weight > 400);
    if (heavyWep != null)
    {
        Check(!RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, heavyWep.Id, out string ovNote) && ovNote.Contains("载重"),
            $"overweight weapon must be rejected, got {ovNote}");
    }
    var strongerEng = RoguelikeOriginalData.VehicleParts.First(p => p.Cat == 12 && p.Atk > 1000);
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, strongerEng.Id, out string upNote) && upNote.Contains("换装引擎"),
        $"stronger engine {strongerEng.Id} must auto-upgrade Engine 1, got {upNote}");

    // 校验无尽模式顶部进度条方块内显示实际层数
    while (run.Stage < 8) run.ContinueEndless();
    var trackSb = new System.Text.StringBuilder();
    RoguelikeHtml.AppendStageTrack(trackSb, run);
    string trackHtml = trackSb.ToString();
    Check(trackHtml.Contains(">7</div>") && trackHtml.Contains(">B8</div>"), "endless track boxes display actual floor numbers 7 and B8");

    // 校验未牵引战车超载检测（牵引位 3 不拦截出发）
    W16(ram, v3 + 0x3C, 716);
    W16(ram, v3 + 0x48, 200);
    W16(ram, v3 + 0x14 + 0x12, 500); // weight 500 > load 200 => rawNet = -300
    ram[A(0x0219F7FC)] = 3; // driven slot 0
    ram[A(0x0219F804)] = 3;
    Check(RoguelikeOriginalNative.FindOverloadedDrivenVehicles(ram).Count == 1, "driven overloaded vehicle detected");
    ram[A(0x0219F7FC)] = 0xFF;
    ram[A(0x0219F804)] = 0xFF;
    ram[A(0x0219F7FC + 3)] = 3; // towed slot 3
    ram[A(0x0219F804 + 3)] = 3;
    Check(RoguelikeOriginalNative.FindOverloadedDrivenVehicles(ram).Count == 0, "towed overloaded vehicle does not block departure");

    // 校验前 19 层不会随机到激钢钻虎（513）且前期商店价格合理
    var gateRun = new RoguelikeRunState();
    gateRun.GenerateShopOffers(snap);
    Check(gateRun.ShopOffers.All(o => o.Price <= 1200), "stage 1 shop prices are affordable (<= 1200G)");
    for (int trial = 0; trial < 15; trial++)
    {
        gateRun.Reset();
        for (int st = 1; st <= 19; st++)
        {
            while (gateRun.Stage < st) gateRun.ContinueEndless();
            gateRun.GenerateNodesForStage(null);
            Check(!gateRun.CurrentNodes.Any(n => n.LeadMonsterId == 513 || (n.EnemyGroups != null && n.EnemyGroups.Any(g => g[0] == 513))),
                $"stage {st} must not roll 激钢钻虎 (513)");
        }
    }
}

TestOriginalVehicleOccupancy();
TestOriginalVehicleCacheRoundTrip();
TestPlaytestSixFixes();
TestVehicleGearChestAndSave();
TestRomCache();
TestDedicatedSavePath();
TestRoguelikeRunEngineFlow();
var ctx = new RecompContext(Processor.ARM9) { R14 = 0x0200AFE5 };
var settings = new HostSettings();
var startup = new ExperimentalFeatures(settings);
var original = F.Patches.FUN_02079128;
settings.TankMenuYSwitch = true;
startup.Install(RomVersions.ChineseMerged);
Check(F.Patches.FUN_02079128 == original, "requires restart");
new ExperimentalFeatures(settings).Install("unknown");
Check(F.Patches.FUN_02079128 == original, "unsupported ROM");
foreach (bool enabled in new[] { false, true, false })
{
    settings.EncounterRateOpt = enabled;
    ExperimentalFeatures.ApplyLiveSettings(settings);
    foreach (uint steps in new uint[] { 0, 4, 5, 12, 84 })
    {
        ctx.R0 = steps;
        F.EXT_FUN_01F20400(ctx);
        uint expected = enabled && steps > 4 ? 4 + (steps - 4) / 8 : steps;
        Check(ctx.R4 == expected && ctx.R0 == 255, "live encounter curve");
    }
}

const uint menu = 0x021A47F0, keys = 0x0212919A;
static ref uint Field(uint offset) => ref M.Poke<uint>(menu + offset);
F.Patches.FUN_02024C38 = _ => { };
F.Patches.FUN_02079128 = _ => { };
F.Patches.FUN_02078AD8 = _ => { };
F.Patches.FUN_02078BA8 = _ => { };
int refresh = 0;
F.Patches.FUN_0207A6E0 = c => { Check(c.R0 == 7 && c.R1 == 1, "items"); refresh = 1; };
F.Patches.FUN_0207B5E0 = c => { Check(c.R0 == 7 && c.R1 == 2, "equipment"); refresh = 2; };
new ExperimentalFeatures(settings).Install(RomVersions.ChineseMerged);
M.Write8(0x04000242, 0x84); // VRAM C -> Engine B BG
void Frame()
{
    ctx.R14 = 0x02024B83;
    F.FUN_02024C38(ctx);
}

ctx.R0 = 2048;
ctx.R14 = 0x02081C4F;
F.FUN_02079128(ctx);
Check(ctx.R0 == 2048, "unrelated Y");
ctx.R14 = 0x02081C4D;
F.FUN_02079128(ctx);
Check(ctx.R0 == 4, "SELECT sorts");
ctx.R4 = menu;
Field(0) = 1;
Field(0x20) = 3;
Field(0xC8 + 12) = 2;
Field(0x98 + 12) = 7;
Field(0x28) = 1;
for (uint cell = 0; cell < 9; cell++)
{
    foreach (bool toItems in new[] { true, false })
    {
        Field(0x48) = toItems ? 28u : 25u;
        Field(0x50) = toItems ? 249u : 242u;
        Field(0x30) = cell;
        M.Poke<ushort>(keys) = 2048;
        Frame();
        Check(Field(0x50) == 0x11A && Field(0x30) == (toItems ? 1 : 0), "switch");
        Check(M.Peek<ushort>(keys) == 0, "consume Y");
        Field(0x78) = toItems ? 0x3Eu : 0x36u;
        refresh = 0;
        ctx.R14 = toItems ? 0x02083125u : 0x02083107u;
        if (toItems) F.FUN_02078BA8(ctx);
        else F.FUN_02078AD8(ctx);
        Check(Field(0x30) == cell && refresh == (toItems ? 1 : 2), "cursor");
    }
}

// 角色道具页不能切换。背包进入强度页时，按 ID 找回重排后的同一辆车。
Field(0) = 0;
Field(0x48) = 25;
Field(0x50) = 242;
Field(0x30) = 5;
Field(0xC8 + 12) = 1;
M.Poke<ushort>(keys) = 2048;
Frame();
Check(Field(0x50) == 242 && M.Peek<ushort>(keys) == 2048, "character items");
Field(0xC8 + 12) = 2;
// 这个菜单布局的第 5 项是特技，强度移到了第 7 项。
M.Poke<byte>(0x0219F7B4) = 2;
M.Poke<byte>(0x0219F8C0 + 2 * 12 + 4) = 3;
M.Poke<byte>(0x0219F8C0 + 2 * 12 + 6) = 5;
Frame();
Check(Field(0x50) == 100 && Field(0x30) == 6, "bag selects strength in current menu layout");
Field(0x50) = 250;
Field(0x48) = 26;
Field(0x98 + 12) = 1;
Field(0x98 + 4) = 7;
Frame();
Check(Field(0x50) == 0x118 && Field(0x30) == 1, "vehicle roster");
Field(0) = 1;
Field(0x50) = 0x119;
Frame();
Check(Field(0x50) == 0x11A && Field(0x30) == 0, "vehicle tab");
Field(0x20) = 1;
Field(0xC8 + 4) = 2;
Field(0x78) = 0x36;
ctx.R14 = 0x02083107;
F.FUN_02078AD8(ctx);
Check(Field(0x30) == 5, "bag cursor");

Field(0x50) = 0xF2;
M.Write16(0x062005A0, 0x9093);
M.Write16(0x062005AC, 0x9099);
Frame();
Check(M.Read16(0x06201D8E) == 0x93CE && M.Read16(0x06201DA0) == 0x93D7, "hints");
long cycles = Scheduler.Cycles;
Frame();
Check(Scheduler.Cycles == cycles, "unchanged prompts must not charge guest cycles");
M.Write32(0x0620F9C0, 0);
Frame();
Check(M.Read32(0x0620F9C0) == uint.MaxValue, "redraw overwritten tile");
Field(0x50) = 0xF9;
Frame();
Check(M.Read16(0x06201D8E) == 0x2C7 && M.Read16(0x06201DA0) == 0x93D7, "equipment hints");
Field(0x50) = 0xF0;
Frame();
Check(M.Read16(0x06201D9A) == 0x93CE && M.Read16(0x06201DAC) == 0x93DD, "sort without Y");
M.Write16(0x062005AC, 0);
M.Write16(0x06201D8E, 0x1234);
Frame();
Check(M.Read16(0x06201D8E) == 0x1234 && M.Read16(0x06201DAC) == 0x2D6, "clean only own tiles");
// Two enemies with independent HP and class flags. Never reuse a cursor from a previous frame.
static void TestEnemyHp()
{
    const uint target = 0x02200000, first = 0x021A63B8;
    NDSRenderer.TopOverlay? Select(byte slot, int scope, int style = 0)
    {
        M.Poke<byte>(target + 0x6D) = slot;
        EnemyHp.OnCursor(0x02097BD9, target);
        return EnemyHp.TakeOverlay(true, scope, style);
    }
    for (uint i = 0; i < 2; i++)
    {
        uint entry = first + 0xB0 * i;
        M.Poke<byte>(entry + 6) = 1;
        M.Poke<byte>(entry + 0x44) = (byte)(2 + i);
        M.Poke<ushort>(entry + 0x48) = (ushort)(30 - 20 * i);
        M.Poke<ushort>(entry + 0x4A) = 30;
    }
    Check(new HostSettings().EnemyHpScope == 1, "default to all enemies");
    M.Poke<uint>(0x021A5CB0) = 0;
    M.Poke<ushort>(0x021A5EEA) = 0;
    M.Poke<ushort>(0x021A5EEA + 0xB0) = 2;
    const uint eye = 0x021A0BCC + 0x3A + 5 * 2;
    M.Poke<byte>(eye) = 0;
    Check(Select(7, 1) == null, "requires Hunter's Eye");
    M.Poke<byte>(eye) = 9;
    Check(Select(7, 1) is { Width: 134, Pixels.Length: 134 * 9 }, "narrow Hunter's Eye HUD");
    M.Poke<uint>(0x021A5CB0) = 1;
    Check(Select(7, 1) == null, "other character without Hunter's Eye");
    M.Poke<uint>(0x021A5CB0) = 0;
    Check(Select(7, 0) == null && Select(6, 1) == null, "disabled or friendly");
    Check(Select(7, 2) == null && Select(8, 3) == null, "enemy scope");
    var normal = Select(7, 3);
    var boss = Select(8, 2);
    Check(normal != null && boss != null && !normal.Pixels.Span.SequenceEqual(boss.Pixels.Span), "switch target");
    Check(EnemyHp.TakeOverlay(true, 1, 0) == null, "cancel selection");
    Check(Select(7, 1, 1) != normal && Select(7, 1, 2)?.Width == 84, "HP styles");
    M.Poke<ushort>(first + 0x4A) = 0;
    Check(Select(7, 1) == null, "invalid max HP");
    var config = new HostSettings { EnemyHpScope = 3, EnemyHpStyle = 2 };
    var restored = new HostSettings();
    restored.FromNative(config.ToNative());
    Check(restored.EnemyHpScope == 3 && restored.EnemyHpStyle == 2, "HP UI settings");
}
TestEnemyHp();
static void TestVehicleBattleTargets()
{
    const int tank = 1, motorcycle = 2;
    VehicleBattleTargets.Rider[] party =
    [
        new(true, tank), new(true, tank), new(true, motorcycle), new(true, tank)
    ];
    Span<VehicleBattleTargets.Target> targets = stackalloc VehicleBattleTargets.Target[VehicleBattleTargets.PartySize];
    ReadOnlySpan<short> allocatedVehicles = [tank, tank, motorcycle];
    Span<ushort> armor = [200, 0, 200];
    int secondRiderArmor = VehicleBattleTargets.ResolveVehicleBackingSlot(allocatedVehicles, 1);
    armor[secondRiderArmor] -= 17;
    Check(armor[VehicleBattleTargets.ResolveVehicleBackingSlot(allocatedVehicles, 0)] == 183,
        "both riders read and write one armor value");
    Check(armor[VehicleBattleTargets.ResolveVehicleBackingSlot(allocatedVehicles, 2)] == 200,
        "motorcycle armor is independent");
    Check(VehicleBattleTargets.Collect(party, targets) == 2, "one target per occupied vehicle");
    Check(targets[0].VehicleNumber == tank && targets[1].VehicleNumber == motorcycle, "both vehicles are targets");
    Check(VehicleBattleTargets.Resolve(party, 1) == targets[0], "second rider shares the tank target");
    Check(VehicleBattleTargets.Resolve(party, 3) == targets[0], "dog shares the tank target");
    Check(!VehicleBattleTargets.DrawRider(party, 3), "mounted dog uses the tank model");
    Check(VehicleBattleTargets.DrawVehicleForRider(party, 0) &&
          !VehicleBattleTargets.DrawVehicleForRider(party, 1) &&
          VehicleBattleTargets.DrawVehicleForRider(party, 2) &&
          !VehicleBattleTargets.DrawVehicleForRider(party, 3), "one model per occupied vehicle");

    party[0] = new(true, VehicleBattleTargets.OnFoot);
    Check(VehicleBattleTargets.Collect(party, targets) == 3, "dismounted rider is a separate target");
    Check(targets[1] == new VehicleBattleTargets.Target(tank, 1), "tank identity survives a change of representative");
    Check(VehicleBattleTargets.Resolve(party, 3) == targets[1], "dog stays in the tank");
    Check(VehicleBattleTargets.DrawRider(party, 0), "show the dismounted rider");
    Check(armor[VehicleBattleTargets.ResolveVehicleBackingSlot(allocatedVehicles, 1)] == 183,
        "dismount preserves shared armor");
    Check(VehicleBattleTargets.DrawVehicleForRider(party, 1), "other rider keeps the tank visible");
    party[0] = new(true, tank);
    Check(VehicleBattleTargets.Collect(party, targets) == 2, "remount rejoins the existing target");

    party[0] = new(false, tank);
    Check(VehicleBattleTargets.Collect(party, targets) == 2, "an inactive actor cannot represent the tank");
    Check(targets[0] == new VehicleBattleTargets.Target(tank, 1), "next active rider represents the tank");
}
TestVehicleBattleTargets();
Check(!VehiclePassengerHooks.CanShareNumberedVehicle(1), "stock boarding stays single-seat by default");
VehiclePassengerHooks.Enabled = true;
try
{
    Check(VehiclePassengerHooks.CanShareNumberedVehicle(1), "numbered tank can be shared");
    // 「允许狗上车」默认关闭(玩家自己打开),下面的狗相关用例先显式打开它。
    Check(!VehicleDogRowHooks.AllowDogVehicle, "dog boarding is off by default");
    VehicleDogRowHooks.AllowDogVehicle = true;
    ReadOnlySpan<sbyte> pending = [1, 1, 2];
    Check(VehicleDogSeat.Next(-1, pending) == 1, "dog can choose the tank used by two humans");
    Check(VehicleDogSeat.Next(1, pending) == -1, "dog cycles past the motorcycle to on foot");
    Check(VehicleDogSeat.Validate(1, [-1, -1, 2]) == -1,
        "dog seat clears if nobody confirms the selected tank");
    var nativeSettings = new HostSettings { VehiclePassengers = true }.ToNative();
    var restoredSettings = new HostSettings();
    restoredSettings.FromNative(nativeSettings);
    Check(restoredSettings.VehiclePassengers, "vehicle settings survive the native UI bridge");
    // 新增设置:狗上车默认关闭(由玩家自己打开)、座位上限默认 4;ABI 往返保持一致。
    Check(new HostSettings().VehiclePassengers, "multi-person vehicles default to on since 1.9.2");
    Check(!new HostSettings().AllowDogVehicle, "dog boarding defaults to off");
    Check(new HostSettings().VehicleSeatLimits.All(v => v == 4), "seat limits default to 4");
    var dogOff = new HostSettings { AllowDogVehicle = false, VehiclePassengers = true };
    dogOff.VehicleSeatLimits[1] = 2;
    var restoredDogOff = new HostSettings();
    restoredDogOff.FromNative(dogOff.ToNative());
    Check(!restoredDogOff.AllowDogVehicle && restoredDogOff.VehicleSeatLimits[1] == 2,
        "dog switch and seat limits survive the native UI bridge");
    // 旧版 mm3_ui.dll 全 0 的追加字段不能把配置清零。
    var legacy = dogOff.ToNative();
    unsafe
    {
        for (int i = 0; i < 15; i++) legacy.VehicleSeatLimits[i] = 0;
    }
    legacy.AllowDogVehicle = 0;
    var kept = new HostSettings { AllowDogVehicle = false };
    kept.VehicleSeatLimits[1] = 2;
    kept.FromNative(legacy);
    Check(!kept.AllowDogVehicle && kept.VehicleSeatLimits[1] == 2, "legacy UI block keeps saved values");
    // 共用「能否新增乘员」判断:摩托固定 1 席,其他车按配置上限,超员只禁新增不清座。
    VehiclePassengerHooks.SetSeatLimits(dogOff.VehicleSeatLimits);
    Check(VehiclePassengerHooks.SeatLimit(0) == 1, "motorcycle seat limit is fixed at 1");
    Check(VehiclePassengerHooks.SeatLimit(1) == 2, "configured seat limit is read back");
    Check(VehiclePassengerHooks.CanAddPassenger(1, 1) && !VehiclePassengerHooks.CanAddPassenger(1, 2),
        "seat limit blocks a new rider only once full");
    Check(!VehiclePassengerHooks.CanAddPassenger(0, 1), "motorcycle stays single-seat");
    Check(VehiclePassengerHooks.SeatLimit(VehiclePassengerHooks.MaxVehicleSlots) == 0, "invalid slot has no limit");
    foreach (int motorcycle in new[] { 0, 2, 8 })
        Check(!VehiclePassengerHooks.CanShareNumberedVehicle(motorcycle), "motorcycles stay single-seat");
    Check(VehiclePassengerHooks.CanShareNumberedVehicle(12), "taxi slots can be shared");
    Check(!VehiclePassengerHooks.CanShareNumberedVehicle(-1) &&
          !VehiclePassengerHooks.CanShareNumberedVehicle(VehiclePassengerHooks.MaxVehicleSlots),
          "reject unknown slots");
    // 狗不会开车：只能坐在已经有人的可共乘车辆上。
    Check(VehicleDogSeat.Validate(1, [1, 1, 2]) == 1, "dog may ride a tank that has a human");
    Check(VehicleDogSeat.Validate(2, [-1, -1, -1]) == -1, "dog cannot ride an empty tank");
    Check(VehicleDogSeat.Validate(0, [0, -1, -1]) == -1, "dog cannot ride a single-seat motorcycle");
    // 「允许狗上车」开关:打开后狗行出现、座位可用;关掉后狗行隐藏、座位复核回步行。
    VehicleDogRowHooks.AllowDogVehicle = true;
    Check(VehicleDogSeat.Validate(1, [1, -1, -1]) == 1, "dog riding works when boarding is enabled");
    VehicleDogRowHooks.AllowDogVehicle = false;
    Check(VehicleDogSeat.Validate(1, [1, -1, -1]) == -1, "dog seat clears when boarding is disabled");
    Check(!VehicleDogRowHooks.DogRowActive, "dog row hides when boarding is disabled");
    // 直接改乘：提交时未改动(-2)的已乘车队员保留原座位；界面同步显示当前车辆。
    VehicleDogRowHooks.Enabled = true;
    Check(VehicleDogRowHooks.PreserveCommittedSeat(-2, 0), "untouched rider keeps committed seat");
    Check(!VehicleDogRowHooks.PreserveCommittedSeat(-1, 0), "explicit off still disembarks");
    Check(!VehicleDogRowHooks.PreserveCommittedSeat(-2, 3), "traction record is not preserved");
    M.Poke<sbyte>(0x0219F804) = 4;
    M.Poke<sbyte>(0x021A4830) = -2;
    Check((sbyte)VehicleDogRowHooks.ReadPendingForPartyIndex(0) == 4,
        "untouched rider displays current vehicle");
    M.Poke<sbyte>(0x021A4830) = -1;
    Check((sbyte)VehicleDogRowHooks.ReadPendingForPartyIndex(0) == -1,
        "explicit not-riding stays off");
    // 狗单独留在一辆没有人类的车上时阻止提交。
    M.Poke<sbyte>(0x0219F808) = 4;
    M.Poke<sbyte>(0x0219F804) = 4;
    M.Poke<sbyte>(0x0219F805) = -1;
    M.Poke<sbyte>(0x0219F806) = -1;
    M.Poke<sbyte>(0x021A4830) = -1;
    M.Poke<sbyte>(0x021A4831) = -2;
    M.Poke<sbyte>(0x021A4832) = -2;
    Check(VehicleDogRowHooks.DogLeftAloneAtSubmit(), "dog alone on vehicle blocks submit");
    M.Poke<sbyte>(0x021A4830) = -2;
    Check(!VehicleDogRowHooks.DogLeftAloneAtSubmit(), "untouched human still rides with dog");
    VehicleDogRowHooks.Enabled = false;
    Check((sbyte)VehicleDogRowHooks.ReadPendingForPartyIndex(0) == -2,
        "disabled shared boarding passes through the original dismount value");
    M.Poke<sbyte>(0x0219F804) = -1;
    M.Poke<sbyte>(VehicleDogRowHooks.LiveSeats) = 4;
    Check((sbyte)VehicleDogRowHooks.ReadCommittedSeatForRow(1) == -1,
        "disabled shared boarding reads only the original committed seat");
    VehicleDogRowHooks.OnGroupDismountMember(0);
    Check(M.Peek<sbyte>(0x021A4830) == -2,
        "disabled shared boarding writes the original group-dismount value");
}
finally
{
    VehiclePassengerHooks.Enabled = false;
}

// ---------------------------------------------------------------------------
// 战斗调试：敌人入场 HP 覆盖 + 敌方伤害倍率
// ---------------------------------------------------------------------------
{
    // ABI 守卫：C# 与 C++ 的 Mm3UiSettings 必须完全一致。
    // Mm3UiSettings 在后续批次追加过字段；这里检查当前 C++ 头文件声明的完整大小。
    Check(Unsafe.SizeOf<UiBridge.Mm3UiSettings>() == 612,
        $"UI settings struct size matches the native layout (actual {Unsafe.SizeOf<UiBridge.Mm3UiSettings>()})");

    // 默认值：HP 覆盖关闭、伤害倍率 ×1。
    var defaults = new HostSettings();
    Check(defaults.EnemyHpOverride == 0, "enemy HP override defaults to off");
    Check(defaults.EnemyDamageMultiplier == 1, "enemy damage multiplier defaults to x1");

    // ABI 往返：数值能穿过原生 UI 桥。
    var debug = new HostSettings
    {
        EnemyHpOverride = 500,
        EnemyDamageMultiplier = 3,
        BattleRoarArmorPercent = 30,
        BattleRoarExtraActionPercent = 40,
        BattleSteelClawDamagePercent = 140,
        BattleAtSlashDamagePercent = 80,
        BattleHunterKillerDamagePercent = 200,
    };
    var restoredDebug = new HostSettings();
    restoredDebug.FromNative(debug.ToNative());
    Check(restoredDebug.BattleRoarArmorPercent == 30 && restoredDebug.BattleRoarExtraActionPercent == 40,
        "roar probabilities survive the native UI bridge");
    Check(restoredDebug.BattleSteelClawDamagePercent == 140 && restoredDebug.BattleAtSlashDamagePercent == 80 &&
        restoredDebug.BattleHunterKillerDamagePercent == 200, "Blade Tooth skills retain independent damage settings");
    Check(restoredDebug.EnemyHpOverride == 500, "enemy HP override survives the native UI bridge");
    Check(restoredDebug.EnemyDamageMultiplier == 3,
        "enemy damage multiplier survives the native UI bridge");

    // 战斗光标记忆的三档设置应能原样穿过 UI 桥。
    for (int mode = 0; mode <= 2; mode++)
    {
        var memory = new HostSettings { BattleAttackMemoryMode = mode };
        var restoredMemory = new HostSettings();
        restoredMemory.FromNative(memory.ToNative());
        Check(restoredMemory.BattleAttackMemoryMode == mode, "battle attack memory mode survives the native UI bridge");
    }

    // 变身可控开关应能原样穿过 UI 桥。
    foreach (bool enabled in new[] { false, true })
    {
        var transform = new HostSettings { BattleTransformControl = enabled, BattleTransformAutoRelease = !enabled, BattleTransformReleaseHpPercent = 20 };
        var restoredTransform = new HostSettings();
        restoredTransform.FromNative(transform.ToNative());
        Check(restoredTransform.BattleTransformControl == enabled, "battle transform control survives the native UI bridge");
        Check(restoredTransform.BattleTransformReleaseHpPercent == 20, "manual HP cost survives the native UI bridge");
        Check(restoredTransform.BattleTransformAutoRelease == !enabled, "automatic reversion has a separate UI setting");
    }

    // 越界值在 ToNative / FromNative 两端都会被裁剪到界面范围(敌人 HP 是 u16,上限 65535)。
    var wild = new HostSettings { EnemyHpOverride = 999999, EnemyDamageMultiplier = 99 };
    var restoredWild = new HostSettings();
    restoredWild.FromNative(wild.ToNative());
    Check(restoredWild.EnemyHpOverride == 65535, "enemy HP override is clamped to the UI range");
    Check(restoredWild.EnemyDamageMultiplier == 5, "enemy damage multiplier is clamped to the UI range");

    // 上限本身要能原样传过去(65535 = 0xFFFF)。
    var ceiling = new HostSettings { EnemyHpOverride = 65535 };
    var restoredCeiling = new HostSettings();
    restoredCeiling.FromNative(ceiling.ToNative());
    Check(restoredCeiling.EnemyHpOverride == 65535, "enemy HP override keeps the u16 ceiling");

    // 旧版 mm3_ui.dll 两个字段都留 0 时，保留 settings.ini 里已加载的值。
    var legacy = debug.ToNative();
    legacy.BattleEnemyHpOverride = 0;
    legacy.BattleEnemyDamageMult = 0;
    var kept = new HostSettings { EnemyHpOverride = 1200, EnemyDamageMultiplier = 4 };
    kept.FromNative(legacy);
    Check(kept.EnemyHpOverride == 1200 && kept.EnemyDamageMultiplier == 4,
        "legacy UI block keeps the saved battle debug values");

    // INI 键：battle.enemy_hp_override / battle.enemy_damage_multiplier。
    var iniDir = Directory.CreateTempSubdirectory();
    try
    {
        string iniPath = Path.Combine(iniDir.FullName, "settings.ini");
        File.WriteAllText(iniPath,
            "battle.enemy_hp_override = 800\nbattle.enemy_damage_multiplier = 4\n");
        var loaded = HostSettings.Load(iniPath);
        Check(loaded.EnemyHpOverride == 800, "INI battle.enemy_hp_override is parsed");
        Check(loaded.EnemyDamageMultiplier == 4, "INI battle.enemy_damage_multiplier is parsed");
        // 越界的 INI 值同样被裁剪。
        File.WriteAllText(iniPath,
            "battle.enemy_hp_override = 99999\nbattle.enemy_damage_multiplier = 0\n");
        var clamped = HostSettings.Load(iniPath);
        Check(clamped.EnemyHpOverride == 65535, "INI enemy HP override is clamped");
        Check(clamped.EnemyDamageMultiplier == 1, "INI enemy damage multiplier falls back to x1");

        // 保存后重新加载必须还在：Save() 写的是固定键表，漏写就会把配置丢掉。
        var saved = new HostSettings { EnemyHpOverride = 640, EnemyDamageMultiplier = 2 };
        saved.Save(iniPath);
        var reloaded = HostSettings.Load(iniPath);
        Check(reloaded.EnemyHpOverride == 640, "saved enemy HP override survives a reload");
        Check(reloaded.EnemyDamageMultiplier == 2, "saved enemy damage multiplier survives a reload");

        // 变身可控：INI 键 battle.transform_control 的读取/保存往返。
        File.WriteAllText(iniPath, "battle.transform_control = true\n");
        Check(HostSettings.Load(iniPath).BattleTransformControl, "INI battle.transform_control is parsed");
        Check(!HostSettings.Load(iniPath).BattleTransformAutoRelease, "automatic reversion defaults off in existing INI files");
        var savedTransform = new HostSettings { BattleTransformControl = true, BattleTransformAutoRelease = true, BattleTransformReleaseHpPercent = 99 };
        savedTransform.Save(iniPath);
        Check(HostSettings.Load(iniPath).BattleTransformControl, "saved battle.transform_control survives a reload");

        Check(HostSettings.Load(iniPath).BattleTransformReleaseHpPercent == 99, "saved manual HP cost survives a reload");
        Check(HostSettings.Load(iniPath).BattleTransformAutoRelease, "saved automatic reversion survives a reload");

        debug.Save(iniPath);
        var restoredForm = HostSettings.Load(iniPath);
        Check(restoredForm.BattleRoarExtraActionPercent == 40 &&
            restoredForm.BattleSteelClawDamagePercent == 140 && restoredForm.BattleAtSlashDamagePercent == 80 &&
            restoredForm.BattleHunterKillerDamagePercent == 200, "Blade Tooth combat settings survive an INI reload");
    }
    finally
    {
        iniDir.Delete(true);
    }

    // 联机时两个开关强制关闭（避免两端数值不一致导致状态不同步）。
    BattleDebugOptions.ApplyLiveSettings(debug, multiplayerActive: true);
    Check(EnemyHpOverride.OverrideHp == 0, "multiplayer disables the enemy HP override");
    Check(EnemyDamageMultiplier.Multiplier == 1,
        "multiplayer resets the enemy damage multiplier");
    BattleDebugOptions.ApplyLiveSettings(debug, multiplayerActive: false);
    Check(EnemyHpOverride.OverrideHp == 500, "single player applies the enemy HP override");
    Check(EnemyDamageMultiplier.Multiplier == 3,
        "single player applies the enemy damage multiplier");
}

{
    const uint character = 0;
    byte[] originalSkills = BattleSkillSlots.Capture(character);
    try
    {
        BattleSkillSlots.Replace(character, [new(0x44, 99), new(0x45, 25), new(0x48, 1)]);
        byte[] slots = BattleSkillSlots.Capture(character);
        Check(slots.AsSpan(0, 6).SequenceEqual(new byte[] { 0x44, 99, 0x45, 25, 0x48, 1 }),
            "native skill IDs and remaining uses are written as pairs");
        Check(slots.Skip(6).All(value => value == 0), "replacing the skill list clears unused slots");
        BattleSkillSlots.Remove(character, 1);
        slots = BattleSkillSlots.Capture(character);
        Check(slots[2] == 0 && slots[3] == 0 && slots[4] == 0x48,
            "removing a native skill clears only its slot");
    }
    finally
    {
        BattleSkillSlots.Restore(character, originalSkills);
    }
    Check(BattleSkillSlots.Capture(character).SequenceEqual(originalSkills), "restoring skill slots preserves their raw state");
}

Check(BattleTransformHooks.HpAfterManualRelease(700, 1000, 20) == 500, "manual cost uses maximum HP");
Check(BattleTransformHooks.HpAfterManualRelease(700, 1000, 0) == 700, "zero manual cost preserves HP");
Check(BattleTransformHooks.HpAfterManualRelease(700, 1000, 99) == 1, "manual cost keeps a living actor at 1 HP");
Check(BattleTransformHooks.HpAfterManualRelease(0, 1000, 20) == 0, "manual HP cost never revives an actor");

{
    const uint buffer = 0x02200000u;
    uint id = NativeMessage.Register(0xFFFF, [0x4F1C, 0x53CE, 0x000A, 0x5121]);
    M.Poke<ushort>(buffer + 8) = 0xFFFF;
    Check(!NativeMessage.TryWrite(0x8E, buffer), "stock messages use the original resource loader");
    Check(NativeMessage.TryWrite(id, buffer), "registered native messages can be copied into the dialog");
    Check(M.Peek<ushort>(buffer) == 0x4F1C && M.Peek<ushort>(buffer + 2) == 0x53CE &&
          M.Peek<ushort>(buffer + 4) == 0x000A && M.Peek<ushort>(buffer + 6) == 0x5121 &&
          M.Peek<ushort>(buffer + 8) == 0, "native message copying preserves codes and terminates the string");
}

{
    Check(NativeEncounterCatalog.ListEnemies().Length == EncounterParty.MaxMonsterId, "all enemy IDs are indexed");
    Check(NativeEncounterCatalog.GetEnemy(426) is { Name: "火星水母", Hp: 2500 }, "jellyfish ROM stats");
    Check(NativeEncounterCatalog.GetBounty(7)?.FormationId == 86 &&
          NativeEncounterCatalog.GetFormation(86) is { BgmId: 8, BackgroundId: null }, "jellyfish native formation");
    Check(NativeEncounterCatalog.GetBackground(176)?.Asset == "BGB176", "native bounty background");
    Check(NativeEncounterCatalog.ListBgm().Count() == 37 && NativeEncounterCatalog.GetBgm(28) is null &&
          NativeEncounterCatalog.GetBgm(35)?.SequenceId == 10, "game BGM IDs and SDAT sequence IDs are distinct");

    var originalMusic = F.Patches.FUN_020CCD6C;
    var originalBackground = F.Patches.FUN_02093708;
    var originalBattle = F.Patches.FUN_02092A80;
    try
    {
        uint played = 0, background = 0;
        F.Patches.FUN_020CCD6C = c => played = c.R0;
        F.Patches.FUN_02093708 = c => background = c.R0;
        F.Patches.FUN_02092A80 = _ => { };
        NativeEncounterLauncher.Reset();
        NativeEncounterLauncher.Install();
        Check(NativeEncounterLauncher.TryRequest([new(426), new(1, 2)], background: 176, bgm: 0), "queue custom encounter");
        Check(!NativeEncounterLauncher.TryRequest([new(1)]), "queued encounter is retained");
        Check(NativeEncounterHooks.PrepareRequestedParty!(), "prepare custom encounter");
        var call = new RecompContext(Processor.ARM9) { R0 = 2, R14 = 0x02066AA3 };
        F.Patches.FUN_02093708(call);
        Check(background == 176, "requested background reaches field setter");
        call.R0 = 2;
        F.Patches.FUN_02093708(call);
        Check(background == 2, "background is consumed once");
        call.R0 = 6;
        call.R14 = 0x02057101;
        F.Patches.FUN_020CCD6C(call);
        Check(played == 6, "unrelated music request is preserved");
        call.R14 = 0x020888DF;
        F.Patches.FUN_020CCD6C(call);
        Check(played == 0, "BGM zero is a valid override");
        call.R0 = 6;
        F.Patches.FUN_020CCD6C(call);
        Check(played == 6, "BGM is consumed once");
    }
    finally
    {
        NativeEncounterLauncher.Reset();
        F.Patches.FUN_020CCD6C = originalMusic;
        F.Patches.FUN_02093708 = originalBackground;
        F.Patches.FUN_02092A80 = originalBattle;
    }
}

Console.WriteLine("Experimental features: ALL PASS");
