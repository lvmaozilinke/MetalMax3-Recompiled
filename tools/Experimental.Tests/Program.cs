using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LibRecomp;
using MetalMax3;
using MetalMax3.Experimental;
using MetalMax3.Experimental.BattleDebug;
using MetalMax3.NativeGame;
using NTRModern;
using F = RecompiledFuncs.ARM9.Funcs;
using HP = NTRModern.ARM9.EnemyHealth;
using M = NTRModern.ARM9.Memory;
using Scheduler = NTRModern.ARM9.Scheduler;
using MetalMax3.Roguelike;

// 在独立进程内使用合成菜单和显存，避免接触玩家的 ROM 和存档。
if (args is ["--roguelike-profiles"])
{
    TestRoguelikeStarterProfiles();
    Console.WriteLine("ROGUELIKE_PROFILES PASS");
    return;
}

if (args is ["--crash-reporter"])
{
    TestCrashReporter();
    Console.WriteLine("CRASH_REPORTER PASS");
    return;
}

if (args is ["--mmfx"])
{
    uint observed = 0;
    BattleSprite? drawn = null;
    F.Patches.FUN_0206BBC8 = _ => { };
    F.Patches.FUN_0206E464 = c => drawn = BattleSprite.Drawing;
    F.Patches.FUN_0206E914 = c => observed = M.Peek<uint>(c.R0 + 4 + 4u * M.Peek<ushort>(c.R3));
    TestSkillOwnership();
    TestBattleEffects();
    const uint sprite = 0x02140200, clip = 0x02140408;
    M.Poke<ushort>(sprite + 0xB4) = 0;
    F.Patches.FUN_0206E914(new RecompContext(Processor.ARM9) { R14 = 0x0206EE87, R0 = clip, R3 = sprite + 0xB4 });
    Check(observed == 0x0104002A && M.Peek<uint>(clip + 4) == 0x01040003, "pose, timing and restoration");
    // Compose the second frame of motion 11 and the first frame of motion 33.
    M.Poke<byte>(clip + 1) = M.Poke<byte>(clip + 133) = 1;
    M.Poke<uint>(clip + 8) = 0x00070004;
    M.Poke<ushort>(clip + 132 + 8) = 55;
    var combo = new BattleEffects.Pack(1, [new(0, 7, 33)], 1, 1, 0, [], null,
        [new(11, 1), new(33, 0)], true);
    using var stream = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(combo));
    BattleEffects.Add(stream);
    SoldierTrial.ResolveMotion(0x02140000, 33);
    Check(BattleEffects.NextFrame(true).IsEmpty, "pose only has no overlay");
    for (ushort i = 0; i < 2; i++)
    {
        M.Poke<ushort>(sprite + 0xB4) = i;
        F.Patches.FUN_0206E914(new RecompContext(Processor.ARM9) { R14 = 0x0206EE87, R0 = clip, R3 = sprite + 0xB4 });
        Check(observed == (i == 0 ? 0x01040037u : 0x00070003u), "custom sequence frame and events");
    }
    byte[] rgba = new byte[64 * 64 * 4];
    rgba[3] = 255;
    var imported = combo with { Sequence = [new(-1, 0), new(11, 1)], SpritePixels = [rgba] };
    using var custom = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(imported));
    BattleEffects.Add(custom);
    SoldierTrial.ResolveMotion(0x02140000, 33);
    void DrawPart(ushort frame, uint part)
    {
        M.Poke<ushort>(sprite + 0xB4) = frame;
        F.Patches.FUN_0206E914(new RecompContext(Processor.ARM9) { R14 = 0x0206EE87, R0 = clip, R3 = sprite + 0xB4 });
        F.Patches.FUN_0206E464(new RecompContext(Processor.ARM9) { R14 = 0x0206EDA7, R4 = part, R5 = sprite });
    }
    DrawPart(0, 0);
    Check(drawn == null, "keep shadow");
    DrawPart(0, 1);
    Check(drawn?.Pixels[3] == 255 && BattleSprite.Drawing == null && observed == 0x01040003, "import tag and timing");
    DrawPart(1, 1);
    Check(drawn == null && observed == 0x00070037, "return to native pose");
    if (Environment.GetEnvironmentVariable("MMFX_SPRITE_SAMPLE") is string sample)
    {
        using var input = File.OpenRead(sample);
        BattleEffects.Add(input);
        SoldierTrial.ResolveMotion(0x02140000, 33);
        DrawPart(0, 1);
        Check(drawn != null && drawn.Pixels.AsSpan().ContainsAnyExcept((byte)0), "browser sprite import");
    }
    if (Environment.GetEnvironmentVariable("MMFX_TYPHOON_SAMPLE") is string typhoon)
    {
        using var input = File.OpenRead(typhoon);
        BattleEffects.Add(input);
        const uint carrier = clip + 132;
        M.Poke<ushort>(0x02140102) = 39;
        foreach (var (motion, length, hits) in new[] { (54, 15, 3), (97, 19, 4) })
        {
            var art = BattleEffects.Trigger(0, 39, motion)!;
            Check(art.Sequence?.Length == length, "typhoon variant length");
            Check(SoldierTrial.ResolveMotion(0x02140000, (uint)motion) == 11, "missing pose uses carrier");
            int strikes = 0;
            for (ushort i = 0; i < length; i++)
            {
                M.Poke<ushort>(sprite + 0xB4) = i;
                F.Patches.FUN_0206E914(new RecompContext(Processor.ARM9) { R14 = 0x0206EE87, R0 = carrier, R3 = sprite + 0xB4 });
                if ((observed & 0x03000000) == 0x01000000) strikes++;
                F.Patches.FUN_0206E464(new RecompContext(Processor.ARM9) { R14 = 0x0206EDA7, R4 = 1, R5 = sprite });
                Check(drawn == art.Sprites[art.Sequence![i].Frame], "wrestler frame selected over fallback");
            }
            Check(strikes == hits, "typhoon hit count");
            F.Patches.FUN_0206BBC8(new RecompContext(Processor.ARM9) { R0 = sprite, R1 = 6 });
            F.Patches.FUN_0206E464(new RecompContext(Processor.ARM9) { R14 = 0x0206EDA7, R4 = 1, R5 = sprite });
            Check(drawn == null, "hero restored on idle");
        }
    }
    if (Environment.GetEnvironmentVariable("MMFX_GROUP_SAMPLES") is string samples)
    {
        BattleEffects.Clear();
        foreach (var name in new[] { "roles.mmfx", "all.mmfx" })
        {
            using var input = File.OpenRead(Path.Combine(samples, name));
            BattleEffects.Add(input);
        }
        for (int id = 0; id <= 8; id++)
        {
            foreach (int motion in new[] { 61, 62, 63, 64, 99 })
                Check((BattleEffects.Trigger(id, 46, motion) != null) == (id is 2 or 3 or 5), "group membership");
            foreach (int motion in new[] { 65, 98, 100 })
                Check(BattleEffects.Trigger(id, 49, motion)?.Sequence?.Length > 0, "shared motion variant");
        }
        var personal = combo with { Bindings = [new(3, 49, 65)] };
        using var single = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(personal));
        BattleEffects.Add(single);
        Check(BattleEffects.Trigger(3, 49, 65)?.Sequence?.Length == 2 &&
            BattleEffects.Trigger(2, 49, 65)?.Sequence?.Length == 20, "personal overrides shared");
    }
    Console.WriteLine("MMFX PASS");
    return;
}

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
    var supportNode = run.CurrentNodes.FirstOrDefault(n =>
        n.Kind is RogueEventKind.RecruitAlly or RogueEventKind.SupplyCache or RogueEventKind.WastelandEncounter);
    bool supportApplied = false;
    if (supportNode != null)
    {
        if (supportNode.Kind == RogueEventKind.WastelandEncounter)
        {
            var enc = RoguelikeNarrative.FindEncounter(supportNode.ChoiceEncounterId);
            supportApplied = enc != null && run.OpenChoiceEncounter(enc.Id) &&
                run.ApplyChoiceOption(ram, enc.Options[0].Id, out _);
        }
        else
        {
            supportApplied = run.ApplyNonBattleNode(ram, supportNode.Id, out _);
        }
    }
    Check(supportApplied, "apply stage 1 support node");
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

    static void TestV11DataNumbersAndEconomy()
    {
        const int RamBase = 0x02000000;
        static int A(int address) => address - RamBase;
        static void P8(byte[] ram, int address, byte value) => ram[A(address)] = value;
        static void P16(byte[] ram, int address, int value) =>
            BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(A(address), 2), (ushort)value);
        static void P32(byte[] ram, int address, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(A(address), 4), value);
        static ushort G16(byte[] ram, int address) =>
            BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(A(address), 2));
        static uint G32(byte[] ram, int address) =>
            BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan(A(address), 4));
        static bool StageTier(int stage, int tier) => stage switch
        {
            <= 2 => tier is >= 1 and <= 2,
            <= 5 => tier is >= 2 and <= 4,
            _ => tier is >= 3 and <= 5,
        };
        static int ExpectedShopPrice(int stage, int tier, int nativePrice, bool vehiclePart, float discount)
        {
            int zoneBase;
            if (vehiclePart)
            {
                zoneBase = stage switch
                {
                    <= 2 => 440,
                    <= 4 => 780,
                    <= 6 => 1250,
                    _ => Math.Min(2800, 1300 + (stage - 6) * 135),
                };
            }
            else
            {
                zoneBase = stage switch
                {
                    <= 2 => 260,
                    <= 4 => 480,
                    <= 6 => 780,
                    _ => Math.Min(1900, 820 + (stage - 6) * 95),
                };
            }
            float tierMult = tier switch
            {
                <= 1 => 0.65f,
                2 => 1.00f,
                3 => 1.50f,
                4 => 2.10f,
                _ => 2.65f,
            };
            float nativeTweak = nativePrice > 0
                ? 0.94f + 0.08f * Math.Clamp(nativePrice / (float)Math.Max(1, zoneBase * 2), 0f, 1f)
                : 0.98f;
            const int minPrice = 50;
            int maxPrice = Math.Max(minPrice, (int)Math.Ceiling(zoneBase * 2.65 * 1.02));
            double raw = (double)zoneBase * tierMult * nativeTweak * discount;
            return Math.Clamp((int)Math.Round(raw), minPrice, maxPrice);
        }

        // 1. v1.1 数据覆盖与 1..5 档位有效性。
        Check(RoguelikeOriginalData.VehicleParts.Any(p => p.Cat == 13), "v1.1 C devices are present in VehicleParts");
        Check(RoguelikeOriginalData.Items.Count > 0 && RoguelikeOriginalData.Items.All(it =>
        {
            int tier = RoguelikeOriginalData.ItemTier(it.Id);
            return tier is >= 1 and <= 5 && RoguelikeOriginalData.ItemTier(it.Id) == tier;
        }), "v1.1 ItemTier returns valid 1..5 tiers for every item");
        Check(RoguelikeOriginalData.VehicleParts.Count > 0 && RoguelikeOriginalData.VehicleParts.All(p =>
        {
            int tier = RoguelikeOriginalData.VehiclePartTier(p.Id);
            return tier is >= 1 and <= 5 && RoguelikeOriginalData.VehiclePartTier(p.Id) == tier;
        }), "v1.1 VehiclePartTier returns valid 1..5 tiers for every vehicle part");

        // 2. 双轨自适应难度与无尽上限。
        var footStage2 = RoguelikeRunState.ComputeStageScaling(2, RogueEventKind.Battle, 1, ownedVehicles: 0);
        var vehicleStage2 = RoguelikeRunState.ComputeStageScaling(2, RogueEventKind.Battle, 1, ownedVehicles: 1);
        var endStage20 = RoguelikeRunState.ComputeStageScaling(20, RogueEventKind.Battle, 1, ownedVehicles: 0);
        Check(vehicleStage2.TargetHp > footStage2.TargetHp, "stage 2 vehicle track has more HP than on-foot track");
        Check(endStage20.TargetAtk <= 1150f, "endless stage 20 target attack is capped at 1150");
        Check(endStage20.TargetDef <= 550f, "endless stage 20 target defense is capped at 550");
        Check(endStage20.TargetHp <= 60000, "endless stage 20 target HP is capped at 60000");

        // 3. 摔跤手(classId=5)与护士(classId=4)同升 3 级的职业差异化成长。
        byte[] growthRam = new byte[0x400000];
        Array.Fill(growthRam, (byte)0xFF, A(0x0219F7F4), 4);
        Array.Fill(growthRam, (byte)0xFF, A(0x0219F7FC), 4);
        Array.Fill(growthRam, (byte)0xFF, A(0x0219F804), 4);
        P8(growthRam, 0x0219F7F4, 0);
        P8(growthRam, 0x0219F7F5, 1);
        int wrestler = 0x021A0BCC;
        int nurse = 0x021A0BCC + 0x70;
        foreach (var (human, classId) in new[] { (wrestler, 5), (nurse, 4) })
        {
            P8(growthRam, human + 0x0C, (byte)classId);
            P16(growthRam, human + 0x10, 1);
            P16(growthRam, human + 0x18, 200);
            P16(growthRam, human + 0x1A, 200);
            for (int i = 0; i < 7; i++) P16(growthRam, human + 0x1C + i * 2, 20);
        }
        Check(RoguelikeOriginalNative.TryTrainParty(growthRam, 3, 0, out string growthNote), $"synthetic party trains: {growthNote}");
        int wrestlerHpGain = G16(growthRam, wrestler + 0x1A) - 200;
        int nurseHpGain = G16(growthRam, nurse + 0x1A) - 200;
        int wrestlerStrGain = G16(growthRam, wrestler + 0x1A + 2) - 20;
        int nurseStrGain = G16(growthRam, nurse + 0x1A + 2) - 20;
        int wrestlerSpdGain = G16(growthRam, wrestler + 0x1A + 6) - 20;
        int nurseSpdGain = G16(growthRam, nurse + 0x1A + 6) - 20;
        Check(wrestlerHpGain > nurseHpGain, $"wrestler HP growth {wrestlerHpGain} beats nurse {nurseHpGain}");
        Check(wrestlerStrGain > nurseStrGain, $"wrestler strength growth {wrestlerStrGain} beats nurse {nurseStrGain}");
        Check(nurseSpdGain > wrestlerSpdGain, $"nurse speed growth {nurseSpdGain} beats wrestler {wrestlerSpdGain}");

        // 4. 高分 C 装置写入车辆 +0x28 的 20B 缓存，并验证超载拒收。
        byte[] MakeVehicleRam()
        {
            byte[] ram = new byte[0x400000];
            Array.Fill(ram, (byte)0xFF, A(0x0219F7F4), 4);
            Array.Fill(ram, (byte)0xFF, A(0x0219F7FC), 4);
            Array.Fill(ram, (byte)0xFF, A(0x0219F804), 4);
            Array.Fill(ram, (byte)0xFF, A(0x021A4830), 4);
            P8(ram, 0x0219F7FC, 1);
            P8(ram, 0x0219F804, 1);
            int v = 0x021A1B8C + 1 * 0x256;
            P16(ram, v + 0x14, 1221);
            P16(ram, v + 0x20, 6);
            P16(ram, v + 0x3C, 1001);
            return ram;
        }
        var cDevice = RoguelikeOriginalData.VehicleParts
            .Where(p => p.Cat == 13)
            .OrderByDescending(p => p.Atk + p.MaxAmmo + p.Def / 10)
            .First();
        byte[] cRam = MakeVehicleRam();
        int cv = 0x021A1B8C + 1 * 0x256;
        int cSlot = cv + 0x28;
        P16(cRam, cv + 0x48, 30000);
        Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(cRam, cDevice.Id, out string cNote, autoEquip: true), $"high-grade C device installs: {cNote}");
        Check(G16(cRam, cSlot) == cDevice.Id, "C device id is written at vehicle +0x28");
        Check(cRam[A(cSlot + 0x08)] == 0, "C device hit type byte at +0x08 is zero");
        Check(G16(cRam, cSlot + 0x0A) == Math.Clamp(cDevice.Def, 0, 65535), "C device def matches native part at +0x0A");
        Check(G16(cRam, cSlot + 0x0C) == Math.Clamp(cDevice.Atk, 0, 65535), "C device hit matches native part at +0x0C");
        Check(G16(cRam, cSlot + 0x0E) == Math.Clamp(cDevice.MaxAmmo, 0, 65535), "C device eva matches native part at +0x0E");
        Check(G16(cRam, cSlot + 0x12) == Math.Clamp(cDevice.Weight, 0, 65535), "C device weight matches native part at +0x12");
        byte[] overloadRam = MakeVehicleRam();
        P16(overloadRam, cv + 0x48, 1);
        Check(!RoguelikeOriginalNative.TryGrantVehicleEquipment(overloadRam, cDevice.Id, out string overloadNote, autoEquip: true), "overloaded C device install is rejected");
        Check(G16(overloadRam, cSlot) == 0, "rejected overloaded C device leaves +0x28 empty");

        // 5. 背包与战车货架的变卖回收：清空槽位、refund >= 40、原版金钱增加。
        byte[] sellRam = new byte[0x400000];
        Array.Fill(sellRam, (byte)0xFF, A(0x0219F7F4), 4);
        Array.Fill(sellRam, (byte)0xFF, A(0x0219F7FC), 4);
        Array.Fill(sellRam, (byte)0xFF, A(0x0219F804), 4);
        Array.Fill(sellRam, (byte)0xFF, A(0x021A4830), 4);
        P8(sellRam, 0x0219F7FC, 1);
        P8(sellRam, 0x0219F804, 1);
        int sv = 0x021A1B8C + 1 * 0x256;
        P16(sellRam, sv + 0x14, 1221);
        P16(sellRam, sv + 0x20, 6);
        P16(sellRam, sv + 0x3C, 1001);
        P16(sellRam, sv + 0x48, 30000);
        P32(sellRam, 0x0219F768, 5000);
        Check(RoguelikeOriginalNative.TryGrantItem(sellRam, 29, 1, out string bagGrantNote), $"recovery item granted: {bagGrantNote}");
        const int RecoveryBagSlot0 = 0x0219F918;
        Check(sellRam[A(RecoveryBagSlot0)] == 29 && sellRam[A(RecoveryBagSlot0 + 1)] == 1, "synthetic recovery bag slot holds item 29 x1");
        uint goldBeforeBag = G32(sellRam, 0x0219F768);
        Check(RoguelikeOriginalNative.TrySellBagItem(sellRam, "recovery", 0, out int bagRefund, out string bagSellNote), $"bag item sells: {bagSellNote}");
        Check(bagRefund >= 40, $"bag salvage refund {bagRefund} is at least 40G");
        Check(sellRam[A(RecoveryBagSlot0)] == 0 && sellRam[A(RecoveryBagSlot0 + 1)] == 0, "sold bag slot is cleared");
        Check(G32(sellRam, 0x0219F768) == goldBeforeBag + (uint)bagRefund, "bag salvage adds refund to native gold");
        int shelfPartId = RoguelikeOriginalData.VehicleParts.First(p => p.Id != 659).Id;
        P16(sellRam, sv + 0xC8, shelfPartId);
        uint goldBeforeShelf = G32(sellRam, 0x0219F768);
        Check(RoguelikeOriginalNative.TrySellVehicleShelfItem(sellRam, 1, 0, out int shelfRefund, out string shelfSellNote), $"vehicle shelf item sells: {shelfSellNote}");
        Check(shelfRefund >= 40, $"vehicle shelf salvage refund {shelfRefund} is at least 40G");
        bool shelfCleared = true;
        for (int i = 0; i < 20; i++) shelfCleared &= sellRam[A(sv + 0xC8 + i)] == 0;
        Check(shelfCleared, "sold vehicle shelf slot clears its 20-byte record");
        Check(G32(sellRam, 0x0219F768) == goldBeforeShelf + (uint)shelfRefund, "vehicle shelf salvage adds refund to native gold");

        // 6. 分层稀有度定价、C 装置/引擎交替上架与赏金首节点悬赏金。
        byte[] shopRam = new byte[0x400000];
        Array.Fill(shopRam, (byte)0xFF, A(0x0219F7F4), 4);
        Array.Fill(shopRam, (byte)0xFF, A(0x0219F7FC), 4);
        Array.Fill(shopRam, (byte)0xFF, A(0x0219F804), 4);
        Array.Fill(shopRam, (byte)0xFF, A(0x021A4830), 4);
        for (int i = 0; i < 4; i++) P8(shopRam, 0x0219F7F4 + i, (byte)i);
        for (int i = 0; i < 4; i++)
        {
            int human = 0x021A0BCC + i * 0x70;
            P8(shopRam, human + 0x0C, 5);
            P16(shopRam, human + 0x10, 15);
            P16(shopRam, human + 0x18, 300);
            P16(shopRam, human + 0x1A, 300);
        }
        P8(shopRam, 0x0219F7FC, 1);
        P8(shopRam, 0x0219F804, 1);
        int shopV = 0x021A1B8C + 1 * 0x256;
        P16(shopRam, shopV + 0x14, 1221);
        P16(shopRam, shopV + 0x20, 6);
        P16(shopRam, shopV + 0x3C, 1001);
        P16(shopRam, shopV + 0x48, 30000);
        var shopSnap = RoguelikeOriginalNative.BuildSnapshot(shopRam);
        Check(shopSnap.Vehicles.Count > 0, "shop fixture snapshot has an owned vehicle");
        var run = new RoguelikeRunState();
        run.Reset();
        bool sawCUnitOffer = false;
        bool sawEngineOffer = false;
        for (int i = 0; i < 4; i++)
        {
            run.GenerateShopOffers(shopSnap);
            Check(run.ShopOffers.All(o => o.Price > 0), "all stage 1 shop offers have positive prices");
            Check(run.ShopOffers.All(o => o.Price <= 1200), "stage 1 shop prices stay affordable (<= 1200G)");
            foreach (var offer in run.ShopOffers)
            {
                if (!offer.IsVehiclePart) continue;
                var part = RoguelikeOriginalData.VehiclePart(offer.ItemId);
                if (part?.Cat == 13) sawCUnitOffer = true;
                if (part?.Cat == 12) sawEngineOffer = true;
            }
        }
        Check(sawCUnitOffer && sawEngineOffer, "owned-vehicle shop alternates C device and engine utility offers");
        run.Reset();
        run.GenerateShopOffers(shopSnap);
        var stage1HumanGear = run.ShopOffers.Where(o =>
        {
            var it = RoguelikeOriginalData.Item(o.ItemId);
            return !o.IsVehiclePart && o.ItemId is >= 357 and <= 654 && it?.Cat is >= 1 and <= 6;
        }).ToList();
        Check(stage1HumanGear.Count == 2, "stage 1 vehicle-owner shop stocks exactly two human gear offers");
        Check(stage1HumanGear.All(o => StageTier(1, RoguelikeOriginalData.ItemTier(o.ItemId))), "stage 1 human gear respects target Tier 1-2");
        foreach (var offer in run.ShopOffers.Where(o =>
                 {
                     var it = RoguelikeOriginalData.Item(o.ItemId);
                     return !o.IsVehiclePart && o.ItemId is >= 357 and <= 654 && it?.Cat is >= 1 and <= 6;
                 }))
        {
            var it = RoguelikeOriginalData.Item(offer.ItemId)!;
            int expected = ExpectedShopPrice(1, RoguelikeOriginalData.ItemTier(offer.ItemId), it.Price, false, 1f);
            Check(offer.Price == expected, $"stage 1 human gear #{offer.ItemId} is tier-priced at {expected}G, got {offer.Price}G");
        }
        while (run.Stage < 6) run.ContinueEndless();
        run.GenerateShopOffers(shopSnap);
        float shopDiscount = (100 - Math.Clamp(run.CurrentMutator.ShopDiscountPct, 0, 50)) / 100f;
        var stage6HumanGear = run.ShopOffers.Where(o =>
        {
            var it = RoguelikeOriginalData.Item(o.ItemId);
            return !o.IsVehiclePart && o.ItemId is >= 357 and <= 654 && it?.Cat is >= 1 and <= 6;
        }).ToList();
        Check(stage6HumanGear.Count == 2, "stage 6 vehicle-owner shop stocks two human gear offers");
        Check(stage6HumanGear.All(o => StageTier(6, RoguelikeOriginalData.ItemTier(o.ItemId))), "stage 6 human gear respects target Tier 3-5");
        foreach (var offer in stage6HumanGear)
        {
            var it = RoguelikeOriginalData.Item(offer.ItemId)!;
            int expected = ExpectedShopPrice(6, RoguelikeOriginalData.ItemTier(offer.ItemId), it.Price, false, shopDiscount);
            Check(offer.Price == expected, $"stage 6 human gear #{offer.ItemId} uses tier price {expected}G, got {offer.Price}G");
        }
        var stage6VehicleParts = run.ShopOffers.Where(o => o.IsVehiclePart).ToList();
        Check(stage6VehicleParts.Count > 0, "stage 6 vehicle-owner shop stocks vehicle parts");
        foreach (var offer in stage6VehicleParts)
        {
            var part = RoguelikeOriginalData.VehiclePart(offer.ItemId);
            Check(part != null, $"vehicle shop offer #{offer.ItemId} resolves in VehicleParts");
            int expected = ExpectedShopPrice(6, RoguelikeOriginalData.VehiclePartTier(offer.ItemId), part!.Price, true, shopDiscount);
            Check(offer.Price == expected, $"stage 6 vehicle part #{offer.ItemId} uses tier price {expected}G, got {offer.Price}G");
        }
        run.Reset();
        run.GenerateNodesForStage(shopSnap);
        Check(run.CurrentNodes.Where(n => n.Kind is RogueEventKind.Battle or RogueEventKind.EliteBattle)
            .All(n => n.BountyRewardGold > 0), "normal and elite battle nodes carry expedition bounty gold");
        while (run.Stage < 3) run.ContinueEndless();
        run.GenerateNodesForStage(shopSnap);
        var bountyNode = run.CurrentNodes.FirstOrDefault(n => n.Kind == RogueEventKind.BountyBoss);
        Check(bountyNode != null && bountyNode.BountyRewardGold > 0, "bounty boss node carries positive BountyRewardGold");
        Check(bountyNode!.Description.Contains($"悬赏金 +{bountyNode.BountyRewardGold} G"), "bounty boss description shows its gold reward");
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
    Check(holes3.Length == 5 && holes3[0] == 1 && holes3[1] == 2 && holes3[2] == 3, "tank #3 chassis holes match CHASSIS.ARR [1,2,3,0,0]");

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

    // 发放主炮 849（75mm炮）显式 autoEquip=true 应自动装入孔位 0 (part[4])
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 849, out string gn, autoEquip: true) && gn.Contains("自动装备"),
        $"expected auto-equip main cannon, got {gn}");
    Check(R16(ram, v3 + 0x14 + 4 * 0x14) == 849, "main cannon written to weapon hole 0");

    // 发放引擎 716（默认仓库模式）应放入仓库/货架第 0 格
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 716, out string en) && (en.Contains("货架") || en.Contains("仓库")),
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
    Check(run.PendingRewards.Any(r => r.Id == "train" && r.LevelGain > 0 && !r.RepairVehicles && r.FullHeal),
        "train reward upgrades level and heals party without free full vehicle repair");
    Check(run.PendingRewards.Any(r => r.Id == "chest" && r.Items.Length >= 2 && r.FreeWeaponStarUp),
        "v1.3 chest reward includes consumables and free vehicle weapon star-up when vehicle owned");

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
        Check(!RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, heavyWep.Id, out string ovNote, autoEquip: true) && ovNote.Contains("载重"),
            $"overweight weapon must be rejected, got {ovNote}");
    }
    var strongerEng = RoguelikeOriginalData.VehicleParts.First(p => p.Cat == 12 && p.Atk > 1000);
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, strongerEng.Id, out string upNote, autoEquip: true) && upNote.Contains("换装引擎"),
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
    TestV11DataNumbersAndEconomy();
    TestPlaytestSixFixes();
TestVehicleGearChestAndSave();
TestRomCache();
TestDedicatedSavePath();
TestRoguelikeRunEngineFlow();
static void TestSubjobs()
{
    var dir = Directory.CreateTempSubdirectory();
    try
    {
        Game.RegisterConfigPath(dir.FullName);
        string raw = Game.GetSavePath("mm3"), export = Path.Combine(dir.FullName, "backup.mm3save");
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        var save = new byte[65536];
        save[123] = 42;
        File.WriteAllBytes(raw, save);
        var config = new HostSettings { Subjobs = true, SubjobDedup = true, NgDifficulty = true, EnemyForceDefaults = true, EnemyHpPct = 50000 };
        string ini = Path.Combine(dir.FullName, "settings.ini");
        config.Save(ini);
        var loaded = new HostSettings();
        loaded.FromNative(HostSettings.Load(ini).ToNative());
        Check(loaded.Subjobs && loaded.SubjobDedup, "subjobs settings");
        Check(loaded.NgDifficulty && loaded.EnemyForceDefaults && loaded.EnemyHpPct == 50000, "difficulty INI and native ABI");
        config.EnemyAttackPct = 5000;
        config.EnemyDefensePct = 50000;
        config.EnemySpeedPct = 6553500;
        config.Save(ini);
        loaded.FromNative(HostSettings.Load(ini).ToNative());
        Check(loaded.EnemyAttackPct == 5000 && loaded.EnemyDefensePct == 50000 && loaded.EnemySpeedPct == 6553500,
            "high stat rates survive INI and native ABI");
        File.WriteAllText(ini, "gameplay.subjobs = true");
        Check(!HostSettings.Load(ini).SubjobDedup, "legacy settings preserve independent pools");
        for (int i = 0; i < 3; i++)
        {
            var data = Enumerable.Range(0, 9).Select(id => new { Job = i, Jobs = Enumerable.Range(0, 6)
                .Select(j => new { Exp = 100*i + id + j, Uses = new byte[9] }) });
            File.WriteAllText(raw + $".subjobs-{i+1}.json", System.Text.Json.JsonSerializer.Serialize(
                new { Version = 1, Slot = i, Fingerprint = new string('A', 64), Data = data }));
        }
        SoldierTrial.PreparePackage();
        int points = 0;
        RecordExtensions.Begin();
        RecordExtensions.Register("test.points", 2, () => System.Text.Json.JsonSerializer.SerializeToElement(points),
            () => points = 0, (version, data) => points = data.GetInt32() + (version == 1 ? 10 : 0));
        var legacy = new Dictionary<string, SaveExtensions.Part> { ["test.points"] = new(1, System.Text.Json.JsonSerializer.SerializeToElement(7)) };
        RecordExtensions.Restore(legacy);
        Check(points == 17, "module migration");
        SoldierTrial.CommitRecord(1, new string('B', 64), () => true);
        RecordExtensions.Begin();
        SoldierTrial.PreparePackage();
        SoldierTrial.CommitRecord(1, new string('B', 64), () => true);
        Check(SoldierTrial.ExportSave(export, out var info), info);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(export))
        {
            Check(zip.Entries.Count == 5, "package layout");
            for (int i = 0; i < 3; i++)
            {
                using var input = zip.GetEntry($"subjobs-{i+1}.json")!.Open();
                using var json = System.Text.Json.JsonDocument.Parse(input);
                var root = json.RootElement;
                Check(root.GetProperty("Fingerprint").GetString() == new string(i == 1 ? 'B' : 'A', 64), "disabled rebind");
                if (i == 1) Check(root.GetProperty("Modules").GetProperty("test.points").GetProperty("Data").GetInt32() == 17, "unknown module preserved");
                var member = root.GetProperty("Data")[8];
                Check(member.GetProperty("Job").GetInt32() == i && member.GetProperty("Jobs")[5].GetProperty("Exp").GetInt32() == 100*i+13, "disabled progress");
            }
        }
        // 在相同完整包内验证三槽独立难度，不覆盖已有副职业或未注册模块。
        SaveExtensions.Begin(RomVersions.ChineseMerged);
        RecordExtensions.Begin();
        NgDifficulty.RegisterModules();
        const string module = "mm3.difficulty";
        int[] modes = [2, 1, 10];
        for (uint i = 0; i < 3; i++)
        {
            RecordExtensions.Restore(new() { [module] = new(1, System.Text.Json.JsonSerializer.SerializeToElement(new { Id = modes[i] })) });
            SoldierTrial.CommitRecord(i, new string((char)('A' + i), 64), () => true);
        }
        SoldierTrial.PreparePackage();
        using (var zip = System.IO.Compression.ZipFile.OpenRead(Path.ChangeExtension(raw, ".mm3save")))
        {
            for (int i = 0; i < 3; i++)
            {
                using var stream = zip.GetEntry($"subjobs-{i+1}.json")!.Open();
                using var doc = System.Text.Json.JsonDocument.Parse(stream);
                var modules = doc.RootElement.GetProperty("Modules");
                Check(modules.GetProperty(module).GetProperty("Data").GetProperty("Id").GetInt32() == modes[i], "difficulty slot isolation");
                Check(doc.RootElement.GetProperty("Data")[8].GetProperty("Job").GetInt32() == i, "subjobs preserved");
                if (i == 1) Check(modules.GetProperty("test.points").GetProperty("Data").GetInt32() == 17, "unknown module retained");
            }
        }
        string snapshot = Path.Combine(dir.FullName, "ng.mm3state");
        SaveExtensions.Commit(snapshot, [1, 2, 3]);
        RecordExtensions.Restore(null);
        int CurrentMode() => RecordExtensions.Capture(null)![module].Data.GetProperty("Id").GetInt32();
        Check(CurrentMode() == 1, "legacy record defaults to normal");
        SaveExtensions.Restore(snapshot, File.ReadAllBytes(snapshot));
        Check(CurrentMode() == 10, "difficulty snapshot restore");
        RecordExtensions.Begin();
        SaveExtensions.Begin(null);
        NgDifficulty.RegisterSaveData();
        File.WriteAllBytes(raw, new byte[65536]);
        SoldierTrial.PreparePackage();
        Check(File.ReadAllBytes(raw).SequenceEqual(save), "package priority");
        Check(SoldierTrial.ImportSave(raw, out info), info);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(Path.ChangeExtension(raw, ".mm3save")))
            Check(zip.GetEntry("subjobs-2.json")!.Length == 4, "plain import clears progress");
        Check(SoldierTrial.ImportSave(export, out info), info);
        using (var zip = System.IO.Compression.ZipFile.Open(export, System.IO.Compression.ZipArchiveMode.Update))
        using (var stream = zip.GetEntry("original.sav")!.Open()) stream.WriteByte(17);
        Check(!SoldierTrial.ImportSave(export, out _) && File.ReadAllBytes(raw).SequenceEqual(save), "reject corrupt package");
    }
    finally { dir.Delete(true); }
}
TestSubjobs();
static void TestLevelText()
{
    const uint buffer = 0x02100000;
    var oldFormat = F.Patches.FUN_020258D4;
    var oldMessage = F.Patches.FUN_02079510;
    F.Patches.FUN_020258D4 = c => M.Poke<ushort>(c.R1) = 33;
    SoldierTrial.InstallLevelText();
    var context = new RecompContext(Processor.ARM9) { R0 = 7 };
    int count = 0;
    F.Patches.FUN_02079510 = c =>
    {
        Check(c.R0 == 0x80, "native level message");
        c.R14 = 0x0205D1D3;
        c.R1 = buffer;
        F.FUN_020258D4(c);
        Check(M.Peek<ushort>(buffer) != 33, "custom native text");
        F.FUN_020258D4(c);
        Check(M.Peek<ushort>(buffer) == 33, "ordinary text unaffected");
        count++;
    };
    SoldierTrial.ShowLevel(context, ["主角的副职业士兵\n升到了10级！", "习得了速攻！"]);
    Check(count == 2 && context.R0 == 7, "level and skill pages");
    F.Patches.FUN_02079510 = oldMessage;
    F.Patches.FUN_020258D4 = oldFormat;
}
TestLevelText();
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
    Check(VehicleBattleTargets.FreeSeats([0, -1, 1], -1) is [{ Id: 1, Occupants: 1, Limit: 2 }],
        "battle boarding excludes motorcycles and vacant slots");
    Check(VehicleBattleTargets.FreeSeats([1, 1, -1], -1).Length == 0 &&
          VehicleBattleTargets.FreeSeats([1, -1, -1], 1).Length == 0, "battle boarding accounts for all seats");
    Check(VehicleBattleTargets.FreeSeats([3, 3, 1], -1) is [{ Id: 3, Occupants: 2 }, { Id: 1 }],
        "shared battle vehicles appear once in party order");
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
    // ABI 守卫：与 mm3_ui_api.h 对齐，包括行动者高亮及末尾的扩展战斗指令。
    Check(Unsafe.SizeOf<UiBridge.Mm3UiSettings>() == 760 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleCommands)) == 756 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.PipBorderWidthBias)) == 640 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleActionGap)) == 668 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleMessageSpeed)) == 672 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleAnimationSpeed)) == 676 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleSettlement)) == 680 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.Subjobs)) == 684 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.SubjobDedup)) == 688 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleBikeSkills)) == 692 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.ScrapTransfer)) == 696 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.EnemyHpPct)) == 700 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.EnemyStatsHud)) == 716 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.NgDifficulty)) == 720 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.EnemyForceDefaults)) == 724,
        $"UI settings struct size matches the native layout (actual {Unsafe.SizeOf<UiBridge.Mm3UiSettings>()})");

    // 默认值：HP 覆盖关闭、伤害倍率 ×1。
    var defaults = new HostSettings();
    Check(defaults.EnemyHpOverride == 0, "enemy HP override defaults to off");
    Check(defaults.EnemyDamageMultiplier == 1, "enemy damage multiplier defaults to x1");
    Check(!defaults.PipPreferOutside, "overlay optimization defaults to off");
    Check(defaults.ToNative().PipPreferOutside == 0, "native UI defaults overlay optimization to off");
    Check(!new NDSRenderer.ViewOptions().PipPreferOutside, "renderer defaults overlay optimization to off");

    // 「叠加视口位置优化」关闭时，画面绑定布局和 F12 编辑都不能越过总开关。
    {
        var saved = new NDSRenderer.OverlayLayout(0.05f, 0.30f, 0.30f, 0.45f, 0.90f, 0.80f, 0.10f, 0.10f, 0.70f, 0.70f);
        var editor = saved with { X = 0.20f };
        var presets = new List<OverlayLayoutPreset>
        {
            new() { Layout = saved },
            new() { Layout = saved with { Width = 0.40f } },
        };
        Check(OverlayLayoutPolicy.GetActiveLayout(false, false, editor, 0, presets) is null,
            "disabled overlay optimization ignores a matched recorded layout");
        Check(OverlayLayoutPolicy.GetActiveLayout(false, true, editor, 0, presets) is null,
            "disabled overlay optimization ignores an active F12 editor");
        Check(OverlayLayoutPolicy.GetActiveLayout(true, true, editor, 0, presets) == editor,
            "enabled overlay optimization keeps the F12 preview");
        Check(OverlayLayoutPolicy.GetActiveLayout(true, false, editor, 1, presets) == presets[1].Layout,
            "enabled overlay optimization applies the matched layout");
        Check(OverlayLayoutPolicy.GetActiveLayout(true, false, editor, -1, presets) is null,
            "enabled overlay optimization uses ordinary PiP when no layout matches");
        Check(!OverlayLayoutPolicy.ShouldDetect(false, true, true, false, false),
            "disabled overlay optimization stops screenshot matching");
        Check(OverlayLayoutPolicy.ShouldDetect(true, true, true, false, false),
            "enabled overlay optimization resumes screenshot matching");

        var off = new HostSettings { PipPreferOutside = false };
        var nativeOff = off.ToNative();
        Check(nativeOff.PipPreferOutside == 0, "native UI receives the disabled overlay optimization flag");
        var received = new HostSettings { PipPreferOutside = true };
        received.FromNative(in nativeOff);
        Check(!received.PipPreferOutside, "turning overlay optimization off crosses the native UI bridge");
    }

    // ABI 往返：数值能穿过原生 UI 桥。
    var debug = new HostSettings
    {
        EnemyHpOverride = 500,
        EnemyDamageMultiplier = 3,
        BattleActionGap = 2,
        BattleMessageSpeed = 4,
        BattleAnimationSpeed = 2,
        BattleRoarArmorPercent = 30,
        BattleRoarExtraActionPercent = 40,
        BattleSteelClawDamagePercent = 140,
        BattleAtSlashDamagePercent = 80,
        BattleHunterKillerDamagePercent = 200,
    };
    var restoredDebug = new HostSettings();
    restoredDebug.FromNative(debug.ToNative());
    Check(restoredDebug.BattleActionGap == 2 && restoredDebug.BattleMessageSpeed == 4 &&
        restoredDebug.BattleAnimationSpeed == 2,
        "action gap, animation speed and message speed survive the native UI bridge");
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

    // 越界值在 ToNative / FromNative 两端都会被裁剪到界面范围(扩展 HP 上限 9999999)。
    var wild = new HostSettings { EnemyHpOverride = 10000000, EnemyDamageMultiplier = 99 };
    var restoredWild = new HostSettings();
    restoredWild.FromNative(wild.ToNative());
    Check(restoredWild.EnemyHpOverride == HP.Limit, "enemy HP override is clamped to the UI range");
    Check(restoredWild.EnemyDamageMultiplier == 5, "enemy damage multiplier is clamped to the UI range");

    // 原版上限仍能原样传过去。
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
            "battle.enemy_hp_override = 10000000\nbattle.enemy_damage_multiplier = 0\n");
        var clamped = HostSettings.Load(iniPath);
        Check(clamped.EnemyHpOverride == HP.Limit, "INI enemy HP override is clamped");
        Check(clamped.EnemyDamageMultiplier == 1, "INI enemy damage multiplier falls back to x1");

        // 保存后重新加载必须还在：Save() 写的是固定键表，漏写就会把配置丢掉。
        var saved = new HostSettings { EnemyHpOverride = 640, EnemyDamageMultiplier = 2,
            EnemyHpPct = 150, EnemyAttackPct = 250, EnemyDefensePct = 110, EnemySpeedPct = 5, EnemyStatsHud = true };
        saved.Save(iniPath);
        var reloaded = HostSettings.Load(iniPath);
        Check(reloaded.EnemyHpPct == 150 && reloaded.EnemyAttackPct == 250 && reloaded.EnemyDefensePct == 110 &&
            reloaded.EnemySpeedPct == 5 && reloaded.EnemyStatsHud, "enemy stats INI round trip");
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

    Check(System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.EnemyHpPct)) == 700, "enemy settings offset");
    var originalEntry = F.Patches.FUN_02087920;
    uint enemy = BattleSlots.Entry(16);
    F.Patches.FUN_02087920 = c =>
    {
        uint e = BattleSlots.Entry(c.R0);
        M.Poke<byte>(e + 6) = 1;
        M.Poke<ushort>(e + 2) = 0;
        M.Poke<ushort>(e + 0x48) = 25;
        M.Poke<ushort>(e + 0x4A) = 100;
        M.Poke<ushort>(e + 0x4C) = 10;
        M.Poke<ushort>(e + 0x4E) = 20;
        M.Poke<ushort>(e + 0x54) = 30;
        c.R0 = 0;
    };
    EnemyEntryStats.Install();
    void Spawn() => F.FUN_02087920(new RecompContext(Processor.ARM9) { R0 = 16 });
    debug.EnemyAttackPct = 200;
    BattleDebugOptions.ApplyLiveSettings(debug, multiplayerActive: true);
    Spawn();
    Check(M.Peek<ushort>(enemy + 0x48) == 25 && M.Peek<ushort>(enemy + 0x4C) == 10, "online original stats");
    Check(EnemyDamageMultiplier.Multiplier == 1,
        "multiplayer resets the enemy damage multiplier");
    BattleDebugOptions.ApplyLiveSettings(debug, multiplayerActive: false);
    Spawn();
    Check(M.Peek<ushort>(enemy + 0x48) == 500 && M.Peek<ushort>(enemy + 0x4C) == 20, "fixed HP and ATK");
    debug.EnemyHpOverride = 0;
    debug.EnemyHpPct = 150;
    debug.EnemyDefensePct = 300;
    debug.EnemySpeedPct = 50;
    debug.EnemyStatsHud = true;
    var roundTrip = new HostSettings();
    roundTrip.FromNative(debug.ToNative());
    Check(roundTrip.EnemyStatsHud, "HUD switch");
    BattleDebugOptions.ApplyLiveSettings(roundTrip, false);
    Spawn();
    unsafe
    {
        UiBridge.Mm3DebugTelemetry t = default;
        EnemyEntryStats.ReadHud(t.EnemyStats);
        var last = new ReadOnlySpan<uint>(t.EnemyStats + 54, 6);
        Check(last.SequenceEqual(new uint[] { 1, 38, 150, 20, 60, 15 }), "enemy stats and partial HP");
        M.Poke<ushort>(enemy + 0x48) = 3;
        EnemyEntryStats.ReadHud(t.EnemyStats);
        Check(last[1] == 3 && M.Peek<ushort>(enemy + 0x48) == 3, "HUD reads live HP without healing");
    }
    Check(EnemyEntryStats.Scale(65535, 1000) == 65535 && EnemyEntryStats.Scale(0, 500) == 0 &&
          EnemyEntryStats.Scale(1, 1) == 1, "field boundaries");
    uint address = enemy + 0x48;
    var levels = NgDifficulty.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "data", "difficulty.json")));
    foreach (var (stars, restart, highest) in new[] { (0,false,1), (0,true,2), (1,false,2), (2,true,3),
             (3,false,3), (9,false,3), (9,true,10), (10,false,10) })
        Check(NgDifficulty.Unlocked(levels, stars, restart).Last().Id == highest, "star thresholds");
    SaveExtensions.Part PreviewPart(int id) => new(1, System.Text.Json.JsonSerializer.SerializeToElement(new { Id = id }));
    Check(DifficultyPreview.CardArea(new(0, 0, 1152, 576)) == new MetalMax3.Ui.OverlayRect(192, 0, 960, 576), "wide top screen uses centered save card area");
    Check(DifficultyPreview.CardArea(new(30, 80, 670, 560)) == new MetalMax3.Ui.OverlayRect(30, 80, 670, 560), "native top screen keeps its origin");
    Check(DifficultyPreview.CardArea(new(70, 10, 390, 202)) == new MetalMax3.Ui.OverlayRect(102, 10, 358, 202), "partial side margins");
    Check(NgDifficulty.PreviewName(levels, 0, null) == "", "no label without stars");
    Check(NgDifficulty.PreviewName(levels, 1, null) == "普通", "legacy star slot");
    Check(NgDifficulty.PreviewName(levels, 1, PreviewPart(3)) == "普通", "locked preview fallback");
    Check(NgDifficulty.PreviewName(levels, 10, PreviewPart(2)) == "困难", "preview saved level rather than highest");
    Check(NgDifficulty.PreviewName(levels, 10, PreviewPart(10)) == "上帝", "short label");
    var labels = NgDifficulty.Parse("""
        [{"Id":1,"Name":"普通难度","Stars":0,"Rates":{}},
         {"Id":2,"Name":"末日生存难度","ShortName":" 末日 ","Stars":1,"Rates":{}},
         {"Id":3,"Name":"修罗难度","ShortName":"  ","Stars":3,"Rates":{}}]
        """);
    Check(NgDifficulty.PreviewName(labels, 1, PreviewPart(2)) == "末日" && labels[1].Name == "末日生存难度", "explicit short name keeps menu name");
    Check(NgDifficulty.PreviewName(labels, 3, PreviewPart(3)) == "修罗", "blank short name fallback");
    Check(NgDifficulty.PreviewName(labels, 0, PreviewPart(2)) == "", "hide custom label without stars");
    Check(NgDifficulty.AvailableStars(99, true) == 99, "star ceiling");
    var hard = levels.Single(x => x.Id == 2) with { Rates = new EnemyRates(150,125,110,110) };
    Check(hard.Rates.Override(false, 5000, 100, 100, 100) == new EnemyRates(5000,125,110,110), "per-stat override");
    Check(hard.Rates.Override(true, 100,100,100,100) == new EnemyRates(), "force original");
    var custom = hard with { Classes = new() { [3] = new(200) }, Monsters = new() { [4] = new(300) } };
    Check(custom.ForEnemy(4,3).Hp == 300 && custom.ForEnemy(5,3).Hp == 200 && custom.ForEnemy(5,2).Hp == 150, "monster/class priority");
    Check(EnemyEntryStats.ScaleHp(8000, 50000) == 4000000 && EnemyEntryStats.ScaleHp(65535, 50000) == HP.Limit &&
        EnemyEntryStats.ScaleHp(1, HostSettings.MaxEnemyHpPct) == HP.Limit, "large HP multipliers");
    Check(EnemyEntryStats.ScaleHp(65535, 1000) == 655350, "HP scales past a halfword");
    var high = NgDifficulty.Parse("""
        [{"Id":1,"Name":"普通","Stars":0,"Rates":{}},
         {"Id":2,"Name":"挑战","Stars":1,"Rates":{"Attack":5000,"Defense":50000,"Speed":6553500}}]
        """)[1].Rates;
    Check(EnemyEntryStats.Scale(1000, high.Attack) == 50000 && EnemyEntryStats.Scale(100, high.Defense) == 50000 &&
        EnemyEntryStats.Scale(1, high.Speed) == 65535 && EnemyEntryStats.Scale(65535, high.Speed) == 65535 &&
        EnemyEntryStats.Scale(0, high.Speed) == 0 && !(high with { Attack = 6553501 }).Valid, "high stat rates saturate without overflow");
    HP.Write(address, 65537);
    Check(HP.Read(address) == 1 && !HP.Extended(address), "ordinary halfword writes keep original semantics");
    HP.Transfer(address, 100000);
    HP.Transfer(address + 2, 500000);
    Check(HP.Get(16) == (100000u, 500000u), "copy extended HP into split slot");
    Spawn();
    byte[] legacyState = MachineState.Capture();
    foreach (int amount in new[] { 65535, 65536, 1000000, HP.Limit })
    {
        debug.EnemyHpOverride = amount;
        BattleDebugOptions.ApplyLiveSettings(debug, false);
        Spawn();
        Check(HP.Read(address) == amount && HP.Read(address + 2) == amount, "full entry HP");
        Check(M.Peek<ushort>(enemy + 0x4C) == 20, "HP leaves ATK intact");
        HP.Write(address, HP.Read(address) - 1);
        Check(HP.Get(16).Current == amount - 1, "one point precision");
        HP.Write(address, Math.Min(HP.Read(address) + 100000, HP.Read(address + 2)));
        Check(HP.Get(16).Current == amount, "healing to maximum");
    }
    // 运行真实 ARM9 治疗分支，仅替换外围动画和状态刷新调用。
    var beforeHeal = (F.Patches.FUN_02087824, F.Patches.FUN_02087854, F.Patches.FUN_020874EC);
    try
    {
        F.Patches.FUN_02087824 = F.Patches.FUN_02087854 = F.Patches.FUN_020874EC = _ => { };
        M.Poke<uint>(BattleSlots.BattleState + 0x64) = 16;
        M.Poke<byte>(enemy + 0x44) = 0;
        M.Poke<ushort>(0x02107580) = 1;
        M.Poke<uint>(enemy + 8) = 0;
        M.Poke<byte>(enemy + 0x9C) = 0;
        void Heal(uint amount) => F.FUN_0208B540(new RecompContext(Processor.ARM9) {
            R0 = 0x02230000, R1 = amount, R2 = 1, R3 = 2, R13 = 0x02240000, R14 = 0x0200AFE5 });
        HP.Set(16, 65530, 1000000);
        Heal(100000);
        Check(HP.Get(16).Current == 165530, "native heal across 65535");
        Heal(999999);
        Check(HP.Get(16).Current == 1000000, "native heal cap");
    }
    finally
    {
        (F.Patches.FUN_02087824, F.Patches.FUN_02087854, F.Patches.FUN_020874EC) = beforeHeal;
    }
    HP.Set(16, 1000000, HP.Limit);
    HP.Set(7, 65536, 1000000);
    byte[] extendedState = MachineState.Capture();
    HP.Clear();
    MachineState.Restore(extendedState, false);
    Check(HP.Get(7) == (65536u, 1000000u) && HP.Get(16) == (1000000u, (uint)HP.Limit), "HP snapshot");
    unsafe
    {
        UiBridge.Mm3DebugTelemetry t = default;
        EnemyEntryStats.ReadHud(t.EnemyStats);
        Check(t.EnemyStats[55] == 1000000 && t.EnemyStats[56] == HP.Limit, "32 bit HUD");
    }
    HP.Write(address, 1);
    Check(M.Peek<ushort>(address) == 1 && HP.Get(7).Current == 65536, "alive mirror and slot isolation");
    HP.Write(address, 0);
    Check(HP.Get(16).Current == 0 && M.Peek<ushort>(address) == 0, "lethal hit");
    debug.EnemyHpOverride = 0;
    BattleDebugOptions.ApplyLiveSettings(debug, false);
    Spawn();
    Check(HP.Get(16) == (38u, 150u), "reused slot drops old HP");
    MachineState.Restore(legacyState, false);
    Check(!HP.Extended(BattleSlots.Entry(7) + 0x48), "old snapshot clears HP");
    F.Patches.FUN_02087920 = originalEntry;
    M.Poke<byte>(enemy + 6) = 0;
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

TestV12UiAndInteraction();
TestV13ChipsModsAndPochy();

void TestV12UiAndInteraction()
{
    string? portraitFile = null;
    byte[]? ram = null;
    byte[]? ramBackup = null;
    try
    {
        ram = NTRModern.WanHooks.MainRam;
        if (ram != null && ram.Length > 0) ramBackup = (byte[])ram.Clone();

        // 1) 赏金首 WANTED 通缉海报 + 本地焦点命令属性
        var bossRun = new RoguelikeRunState();
        bossRun.Reset();
        bossRun.CurrentNodes.Clear();
        bossRun.CurrentNodes.Add(new RogueEventNode(
            "v12_boss", RogueEventKind.BountyBoss, "悬赏首·荒漠屠夫", "通缉目标现身荒野",
            [[1, 1]], 0, null, 0, null,
            LeadMonsterId: 7777, BountyRewardGold: 888));
        string portraitPath = Path.Combine(AppContext.BaseDirectory, "data", "roguelike", "monsters", "7777.png");
        string? portraitDir = Path.GetDirectoryName(portraitPath);
        if (!string.IsNullOrEmpty(portraitDir)) Directory.CreateDirectory(portraitDir);
        File.WriteAllBytes(portraitPath, [0x89, 0x50, 0x4E, 0x47]);
        portraitFile = portraitPath;
        var bossSnap = new RogueOriginalSnapshot { Connected = true, Status = "test", Gold = 100, Party = [0, -1, -1, -1] };
        var bossSb = new System.Text.StringBuilder();
        RoguelikeHtml.AppendEventDeck(bossSb, bossRun, bossSnap);
        string bossHtml = bossSb.ToString();
        Check(bossHtml.Contains("gm-wanted-strip") && bossHtml.Contains("WANTED"), "v1.2 bounty boss renders WANTED strip");
        Check(bossHtml.Contains("悬赏 +888 G"), "v1.2 bounty boss strip shows bounty gold");
        Check(bossHtml.Contains("gm-mon-frame gm-mon-frame-boss"), "v1.2 bounty boss portrait uses boss frame");
        Check(bossHtml.Contains("data-focus-cmd=\"orig_event:v12_boss\""), "v1.2 event card carries local focus command");
        Check(RoguelikeHtml.FormatTierBadge(1).Contains("gm-tier-1") && RoguelikeHtml.FormatTierBadge(5).Contains("T5 传说"),
            "v1.2 tier badge maps tier 1..5 to label and class");

        // 2) 商店页：双页签 + 稀有度徽章 + F2 底部提示
        if (ram != null && ram.Length >= 0x400000)
        {
            Array.Clear(ram, 0, ram.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(0x0219F768 - 0x02000000, 4), 50000u);
            int eqOff = 0x0219FF6C - 0x02000000;
            ram[eqOff] = 357 & 0xFF;
            ram[eqOff + 1] = (357 >> 8) & 0xFF;
            ram[eqOff + 2] = 1;
            ram[eqOff + 3] = 0;
        }
        RoguelikeRuntime.Initialize(Path.Combine(Path.GetTempPath(), "mm3_v12_ui_test_" + Guid.NewGuid().ToString("N")));
        var shopSnap = RoguelikeOriginalNative.Snapshot();
        RoguelikeRuntime.RunState.ShopOffers.Clear();
        var gearItem = RoguelikeOriginalData.Items.First(it =>
            it.Id is >= 357 and <= 654 && it.Cat is >= 1 and <= 6 && RoguelikeOriginalData.HasResolvedName(it.Id));
        RoguelikeRuntime.RunState.ShopOffers.Add(new RogueShopOffer { Id = "v12_shop_1", ItemId = gearItem.Id, Qty = 1, Price = 120 });
        string shopHtml = RoguelikeHtml.Build(shopSnap, "shop", null, false, 1, 1);
        Check(shopHtml.Contains("gm-shop-tabs") && shopHtml.Contains("orig_shop_subtab:salvage"), "v1.2 shop renders subtitle tabs and salvage switch");
        Check(shopHtml.Contains("gm-tier-badge"), "v1.2 shop purchase card renders tier badge");
        Check(shopHtml.Contains("F2切换"), "v1.2 bottom nav hint mentions F2 switch");
        Check(shopHtml.Contains("data-focus-cmd=\"orig_buy:v12_shop_1\""), "v1.2 shop card carries local focus command");

        // 3) HandleCommand 切到回收页并切回采购页
        RoguelikeRuntime.HandleCommand("orig_tab:shop", false, false);
        RoguelikeRuntime.HandleCommand("orig_shop_subtab:salvage", false, false);
        Check(RoguelikeRuntime.ShopSubTab == "salvage", "v1.2 orig_shop_subtab:salvage switches ShopSubTab");
        string salvageHtml = RoguelikeHtml.Build(RoguelikeOriginalNative.Snapshot(), "shop", null, false, 1, 1);
        Check(salvageHtml.Contains("gm-salvage-wrap"), "v1.2 salvage view renders wrap container");
        Check(salvageHtml.Contains("gm-salvage-row") && salvageHtml.Contains("gm-salvage-btn"), "v1.2 salvage view renders rows and sell buttons");
        Check(salvageHtml.Contains("orig_sell_bag:equipment:0"), "v1.2 salvage view lists equipment bag slot");
        Check(salvageHtml.Contains("data-focus-cmd=\"orig_sell_bag:equipment:0\""), "v1.2 salvage sell button carries local focus command");
        Check(salvageHtml.Contains("返回采购") && salvageHtml.Contains("orig_shop_subtab:buy"), "v1.2 salvage bottom bar offers return to buy");
        RoguelikeRuntime.HandleCommand("orig_shop_subtab:buy", false, false);
        Check(RoguelikeRuntime.ShopSubTab == "buy", "v1.2 orig_shop_subtab:buy switches ShopSubTab back");
        string buyHtml = RoguelikeHtml.Build(RoguelikeOriginalNative.Snapshot(), "shop", null, false, 1, 1);
        Check(buyHtml.Contains("gm-shop-grid") && !buyHtml.Contains("gm-salvage-wrap"), "v1.2 buy view is restored after switching back");

        // 4) RCSS 非法 solid 边框关键字回归扫描（当前目录或相对项目根查找）
        string? rcss = null;
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null && rcss == null)
            {
                string candidate = Path.Combine(dir.FullName, "src", "ui", "res", "rml", "roguelike.rcss");
                if (File.Exists(candidate)) rcss = File.ReadAllText(candidate);
                dir = dir.Parent;
            }
            if (rcss != null) break;
        }
        Check(rcss != null, "v1.2 roguelike.rcss is discoverable for solid regression scan");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(rcss!, @"\bsolid\b"), "v1.2 roguelike.rcss contains no illegal solid border keyword");
    }
    finally
    {
        try { if (portraitFile != null && File.Exists(portraitFile)) File.Delete(portraitFile); } catch { }
        try { if (ram != null && ramBackup != null && ram.Length == ramBackup.Length) Array.Copy(ramBackup, ram, ram.Length); } catch { }
    }
}

void TestV13ChipsModsAndPochy()
{
    // 1) BS 战术芯片：槽位上限、去重、流派效果汇总
    var run = new RoguelikeRunState();
    run.Reset();
    Check(RoguelikeRunState.MaxChips == 4, "v1.3 chip capacity defaults to 4");
    Check(RogueTacticalChips.All.Count == 18, "v1.3 has 18 tactical chips");
    Check(run.TryAddChip("scrap_arm", out _), "v1.3 can install scrap_arm");
    Check(!run.TryAddChip("scrap_arm", out _), "v1.3 rejects duplicate chip");
    var baseRun = new RoguelikeRunState();
    baseRun.Reset();
    Check(run.EffectiveGoldMultiplier > baseRun.EffectiveGoldMultiplier, "v1.3 scrap_arm boosts gold multiplier");
    run.ActiveChipIds.Clear();
    Check(run.TryAddChip("salvage_master", out _), "v1.3 can install salvage_master");
    Check(Math.Abs(run.EffectiveSalvageMultiplier - 1.35f) < 0.001f, "v1.3 salvage_master gives +35% salvage");
    Check(run.TryAddChip("light_alloy_proto", out _), "v1.3 can install light_alloy_proto");
    Check(Math.Abs(run.EffectiveModCostMultiplier - 0.5f) < 0.001f, "v1.3 light_alloy_proto halves modification cost");
    Check(run.TryAddChip("tactical_visor", out _), "v1.3 can install tactical_visor");
    Check(run.TryAddChip("medic_drone", out _), "v1.3 can install medic_drone");
    var mods = run.ComputeBattleChipModifiers(null);
    Check(Math.Abs(mods.ArmorPenMult - 1.25f) < 0.001f, "v1.3 tactical_visor boosts armor penetration");
    Check(!run.TryAddChip("compound_pouch", out _), "v1.3 rejects fifth chip");
    Check(run.ActiveChipIds.Count == 4, "v1.3 active chip list is capped at 4");

    // 2) 存档导入导出保留芯片
    var exported = run.ExportSaveSnapshot(null, RogueRunPhase.Hub, false, "");
    Check(exported.ActiveChipIds.Count == 4, "v1.3 save snapshot exports active chips");
    var restored = new RoguelikeRunState();
    restored.Reset();
    restored.ImportSaveSnapshot(exported);
    Check(restored.HasChip("salvage_master") && restored.HasChip("medic_drone"), "v1.3 save import restores active chips");

    // 3) 商店三页签与芯片胶囊 UI
    RoguelikeRuntime.RunState.Reset();
    RoguelikeRuntime.RunState.TryAddChip("compound_pouch", out _);
    RoguelikeRuntime.RunState.TryAddChip("medic_drone", out _);
    RoguelikeRuntime.HandleCommand("orig_shop_subtab:buy", false, false);
    RoguelikeRuntime.HandleCommand("orig_shop_subtab:modify", false, false);
    Check(RoguelikeRuntime.ShopSubTab == "modify", "v1.3 orig_shop_subtab:modify opens modify tab");
    var snap13 = new RogueOriginalSnapshot
    {
        Connected = true, Status = "test", Gold = 500,
        Party = [0, -1, -1, -1],
        Humans = [new RogueOriginalHuman { PartySlot = 0, Active = true, Hp = 100, MaxHp = 100, Level = 5 }],
        Vehicles = [new RogueOriginalVehicle { Record = 0, Name = "战车", Sp = 100, MaxSp = 100, Parts = [
            new RogueOriginalVehicleSlot { Index = 4, Id = 1, Name = "主炮", Stars = 2, Atk = 80, Weight = 10 }] }],
    };
    string shop13 = RoguelikeHtml.Build(snap13, "shop", null, false, 1, 1);
    Check(shop13.Contains("gm-chip-bar") && shop13.Contains("2/4"), "v1.3 shop renders chip bar with count");
    Check(shop13.Contains("orig_shop_subtab:buy") && shop13.Contains("orig_shop_subtab:modify") && shop13.Contains("orig_shop_subtab:salvage"),
        "v1.3 shop renders buy/modify/salvage tabs");
    Check(shop13.Contains("orig_mod_atk:0:4") && shop13.Contains("orig_mod_wt:0:4") && !shop13.Contains("JRPG"),
        "v1.3 modify tab renders weapon enhancement commands");
    RoguelikeRuntime.HandleCommand("orig_shop_subtab:buy", false, false);
    RoguelikeRuntime.RunState.Reset();

    // 4) 原生改造与波奇收编成功/失败路径 + 精英奖励芯片流转
    Check(!RoguelikeOriginalNative.TryModifyVehicleWeapon(new byte[0x400000], 0, 4, false, 100, out _),
        "v1.3 vehicle modify safely rejects empty synthetic party");
    Check(RoguelikeOriginalNative.ApplyPostBattleChipRecovery(new byte[0x400000], true, 35, true, false, 0, 0).Length >= 0,
        "v1.3 chip recovery callable on empty synthetic RAM");

    const int RamBase13 = 0x02000000;
    byte[] ram13 = new byte[0x400000];
    Array.Fill(ram13, (byte)0xFF, 0x0219F7F4 - RamBase13, 4);
    Array.Fill(ram13, (byte)0xFF, 0x0219F7FC - RamBase13, 4);
    Array.Fill(ram13, (byte)0xFF, 0x0219F804 - RamBase13, 4);
    Array.Fill(ram13, (byte)0xFF, 0x021A4830 - RamBase13, 4);
    ram13[0x0219F7F4 - RamBase13] = 0;
    int leadAddr13 = 0x021A0BCC - RamBase13;
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(leadAddr13 + 0x10, 2), 18);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(leadAddr13 + 0x18, 2), 400);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(leadAddr13 + 0x1A, 2), 400);
    Check(RoguelikeOriginalNative.TryRecruitPochy(ram13, out string pochyNote), $"v1.3 Pochy recruit succeeds: {pochyNote}");
    int pochyRec = unchecked((sbyte)ram13[0x0219F7F7 - RamBase13]);
    Check(pochyRec >= 0 && ram13[(0x021A0BCC + pochyRec * 0x70 + 0x0C) - RamBase13] == 15, "v1.3 Pochy written to Party[3] with classId 15");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram13.AsSpan((0x021A0BCC + pochyRec * 0x70 + 0x10) - RamBase13, 2)) == 18, "v1.3 Pochy level syncs to lead");
    Check(!RoguelikeOriginalNative.TryRecruitPochy(ram13, out _), "v1.3 duplicate Pochy recruit rejected");

    // 战车武器火力升星与轻量化改造
    ram13[0x0219F7FC - RamBase13] = 3;
    ram13[0x0219F804 - RamBase13] = 3;
    BinaryPrimitives.WriteUInt32LittleEndian(ram13.AsSpan(0x0219F768 - RamBase13, 4), 5000);
    int v13 = (0x021A1B8C + 3 * 0x256) - RamBase13;
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(v13 + 0x14, 2), 1279);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(v13 + 0x20, 2), 6);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(v13 + 0x3C, 2), 730);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(v13 + 0x48, 2), 2000);
    int wp13 = v13 + 0x14 + 4 * 20;
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(wp13, 2), 849);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(wp13 + 0x0C, 2), 255);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(wp13 + 0x0E, 2), 24);
    ram13[wp13 + 0x08] = 24;
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(wp13 + 0x12, 2), 200);
    BinaryPrimitives.WriteUInt16LittleEndian(ram13.AsSpan(v13 + 0x12, 2), 1800);
    Check(RoguelikeOriginalNative.TryModifyVehicleWeapon(ram13, 3, 4, false, 250, out string modAtkNote), $"v1.3 weapon star-up succeeds: {modAtkNote}");
    Check(ram13[wp13 + 0x09] == 1 && BinaryPrimitives.ReadUInt16LittleEndian(ram13.AsSpan(wp13 + 0x0C, 2)) > 255, "v1.3 weapon star-up raises stars & atk");
    Check(RoguelikeOriginalNative.TryModifyVehicleWeapon(ram13, 3, 4, true, 200, out string modWtNote), $"v1.3 weapon lightweight succeeds: {modWtNote}");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram13.AsSpan(wp13 + 0x12, 2)) < 200, "v1.3 weapon lightweight reduces weight");

    // 精英奖励必出 BS 芯片，4 槽满后回退补给箱
    var rewRun = new RoguelikeRunState();
    rewRun.Reset();
    var eliteStub = new RogueEventNode("e1", RogueEventKind.EliteBattle, "精英", "", [[1, 2]], 0, null, 0, null);
    rewRun.GeneratePostBattleRewards(eliteStub, null);
    Check(rewRun.PendingRewards.Any(r => r.Id == "chip" && !string.IsNullOrEmpty(r.ChipId)), "v1.3 elite reward offers tactical chip");
    foreach (var cid in new[] { "exo_frame", "iron_boots", "scrap_arm", "medic_drone" }) rewRun.TryAddChip(cid, out _);
    rewRun.GeneratePostBattleRewards(eliteStub, null);
    Check(rewRun.PendingRewards.All(r => r.Id != "chip") && rewRun.PendingRewards.Any(r => r.Id == "chest"), "v1.3 full chip slots fall back to chest reward");
}

TestV13ChipsModsAndPochy();

void TestV14NarrativeChoicesAndDifficulty()
{
    // 1) 世界观简报、6大战区 + 无尽电台、赏金首情报、动态驿站 NPC
    Check(RoguelikeNarrative.BootBriefingTitle.Contains("红沙"), "v1.4 boot briefing title mentions Red Sand");
    Check(RoguelikeNarrative.BootBriefingBody.Length > 20, "v1.4 boot briefing body is populated");
    for (int s = 1; s <= 6; s++)
    {
        var sec = RoguelikeNarrative.GetSector(s);
        Check(!string.IsNullOrWhiteSpace(sec.Code) && !string.IsNullOrWhiteSpace(sec.Name) && !string.IsNullOrWhiteSpace(sec.RadioBriefing),
            $"v1.4 sector {s} profile is complete");
    }
    var endlessSec = RoguelikeNarrative.GetSector(8);
    Check(endlessSec.Code.Contains("ENDLESS") && endlessSec.Name.Contains("8"), "v1.4 endless sector 8 formats code and name");

    Check(!string.IsNullOrWhiteSpace(RoguelikeNarrative.GetBountyIntel(513, "激钢钻虎")), "v1.4 bounty intel for known boss");
    Check(!string.IsNullOrWhiteSpace(RoguelikeNarrative.GetBountyIntel(9999, "无名巨兽")), "v1.4 bounty intel fallback non-empty");

    var healthySnap = new RogueOriginalSnapshot
    {
        Connected = true, Status = "ok", Gold = 400, Party = [0, -1, -1, -1],
        Humans = [new RogueOriginalHuman { Record = 0, PartySlot = 0, Active = true, Name = "主角", JobName = "猎人", Level = 15, Hp = 200, MaxHp = 200 }],
        Vehicles = [new RogueOriginalVehicle { Record = 0, Name = "初始摩托", Sp = 200, MaxSp = 200 }],
    };
    var overloadSnap = new RogueOriginalSnapshot
    {
        Connected = true, Status = "ok", Gold = 400, Party = [0, -1, -1, -1],
        Humans = healthySnap.Humans,
        Vehicles = [new RogueOriginalVehicle { Record = 0, Name = "初始摩托", Sp = 0, MaxSp = 0 }],
    };
    var injuredSnap = new RogueOriginalSnapshot
    {
        Connected = true, Status = "ok", Gold = 400, Party = [0, -1, -1, -1],
        Humans = [new RogueOriginalHuman { Record = 0, PartySlot = 0, Active = true, Name = "主角", JobName = "猎人", Level = 15, Hp = 30, MaxHp = 200 }],
    };
    var npcNormal = RoguelikeNarrative.GetTownShopNpc(1, healthySnap, RogueStageMutators.All[0]);
    var npcOverload = RoguelikeNarrative.GetTownShopNpc(1, overloadSnap, RogueStageMutators.All[0]);
    var npcInjured = RoguelikeNarrative.GetTownShopNpc(1, injuredSnap, RogueStageMutators.All[0]);
    Check(npcNormal.Line != npcOverload.Line && npcOverload.Line.Contains("超载"), "v1.4 NPC reacts to vehicle overload");
    Check(npcInjured.Line != npcNormal.Line && npcInjured.Line.Contains("伤痕"), "v1.4 NPC reacts to injured party");

    // 2) 16 个废土奇遇目录完整性
    Check(RoguelikeNarrative.Encounters.Count >= 15, $"v1.4 has >=15 encounters (got {RoguelikeNarrative.Encounters.Count})");
    foreach (var enc in RoguelikeNarrative.Encounters)
        Check(enc.Options.Length >= 2 && RoguelikeNarrative.FindEncounter(enc.Id) != null, $"v1.4 encounter {enc.Id} valid");

    // 3) 3 档难度数值缩放、芯片上限（4/5）、赏金倍率与 Reset(preserveDifficulty: true)
    Check(RogueDifficulties.All.Count == 3, "v1.4 provides 3 difficulty tiers");
    var scHunter = RoguelikeRunState.ComputeStageScaling(4, RogueEventKind.BountyBoss, 14, 1, "hunter");
    var scCold = RoguelikeRunState.ComputeStageScaling(4, RogueEventKind.BountyBoss, 14, 1, "coldblood");
    var scCat = RoguelikeRunState.ComputeStageScaling(4, RogueEventKind.BountyBoss, 14, 1, "cataclysm");
    Check(scCat.TargetHp > scCold.TargetHp && scCold.TargetHp > scHunter.TargetHp, "v1.4 difficulty scales enemy HP strictly upward");
    Check(scCat.TargetAtk > scCold.TargetAtk && scCold.TargetAtk > scHunter.TargetAtk, "v1.4 difficulty scales enemy Atk strictly upward");

    var run = new RoguelikeRunState();
    run.Reset();
    float hunterGoldMult = run.EffectiveGoldMultiplier;
    Check(run.EffectiveMaxChips == 4, "v1.4 hunter difficulty has 4 chip slots");
    run.SetDifficulty("coldblood");
    Check(run.EffectiveMaxChips == 5, "v1.4 coldblood difficulty unlocks 5 chip slots");
    Check(run.EffectiveGoldMultiplier > hunterGoldMult, "v1.4 coldblood increases gold multiplier");
    run.Reset(preserveDifficulty: true);
    Check(run.DifficultyId == "coldblood", "v1.4 Reset(preserveDifficulty:true) keeps chosen difficulty");
    foreach (var cid in new[] { "exo_frame", "iron_boots", "scrap_arm", "medic_drone", "tactical_visor" })
        Check(run.TryAddChip(cid, out _), $"v1.4 coldblood allows installing 5th chip {cid}");
    Check(!run.TryAddChip("compound_pouch", out _), "v1.4 coldblood rejects 6th chip");
    run.ActiveChipIds.Clear();

    // 4) 合成 4MB RAM 测试奇遇职业检定与安全扣血结算
    const int RamBase14 = 0x02000000;
    byte[] ram14 = new byte[0x400000];
    Array.Fill(ram14, (byte)0xFF, 0x0219F7F4 - RamBase14, 4);
    Array.Fill(ram14, (byte)0xFF, 0x0219F7FC - RamBase14, 4);
    Array.Fill(ram14, (byte)0xFF, 0x0219F804 - RamBase14, 4);
    ram14[0x0219F7F4 - RamBase14] = 0;
    int leadOff = 0x021A0BCC - RamBase14;
    ram14[leadOff + 0x0C] = 3; // 机械师
    BinaryPrimitives.WriteUInt16LittleEndian(ram14.AsSpan(leadOff + 0x10, 2), 18);
    BinaryPrimitives.WriteUInt16LittleEndian(ram14.AsSpan(leadOff + 0x18, 2), 400);
    BinaryPrimitives.WriteUInt16LittleEndian(ram14.AsSpan(leadOff + 0x1A, 2), 400);
    BinaryPrimitives.WriteUInt32LittleEndian(ram14.AsSpan(0x0219F768 - RamBase14, 4), 100);

    Check(run.OpenChoiceEncounter("broken_caravan"), "v1.4 opens broken_caravan encounter");
    Check(run.ApplyChoiceOption(ram14, "fix_caravan", out string fixNote), $"v1.4 fix_caravan succeeds: {fixNote}");
    Check(fixNote.Contains("机械师检定"), $"v1.4 fix_caravan triggers mechanic job check: {fixNote}");
    Check(run.ClaimedStageSupport && run.ChoicesResolved == 1 && run.ActiveChoiceEncounterId == null, "v1.4 choice resolution updates flags and clears active id");

    // 切换为非机械师职业测 minki_lab 电击反噬（扣血但保底 >= 1 HP 且给芯片）
    ram14[leadOff + 0x0C] = 1; // 猎人
    Check(run.OpenChoiceEncounter("minki_lab"), "v1.4 opens minki_lab encounter");
    Check(run.ApplyChoiceOption(ram14, "shock_upgrade", out string shockNote), $"v1.4 shock_upgrade succeeds: {shockNote}");
    int hpAfterShock = BinaryPrimitives.ReadUInt16LittleEndian(ram14.AsSpan(leadOff + 0x18, 2));
    Check(hpAfterShock >= 1 && hpAfterShock < 400, $"v1.4 shock_upgrade damages safely (hp={hpAfterShock})");
    Check(run.ActiveChipIds.Count == 1 && run.ChoicesResolved == 2, "v1.4 shock_upgrade grants chip and increments ChoicesResolved");

    // 5) 战绩记录与存档导出/导入保留难度、赏金首名录与统计
    run.RecordBattleVictory(new RogueEventNode("b3", RogueEventKind.BountyBoss, "赏金首：激钢巨兽", "", null, 0, null, 0, null), 777);
    var snapOut = run.ExportSaveSnapshot(healthySnap, RogueRunPhase.Hub, true, "hunter_start");
    Check(snapOut.DifficultyId == "coldblood" && snapOut.DefeatedBounties.Count == 1 && snapOut.TotalGoldEarned >= 777 && snapOut.ChoicesResolved == 2,
        "v1.4 save export preserves difficulty, bounties, gold, and choices");
    var restored14 = new RoguelikeRunState();
    restored14.Reset();
    restored14.ImportSaveSnapshot(snapOut);
    Check(restored14.DifficultyId == "coldblood" && restored14.DefeatedBounties.Count == 1 && restored14.TotalGoldEarned >= 777 && restored14.ChoicesResolved == 2,
        "v1.4 save import restores difficulty, bounties, gold, and choices");

    // 6) HTML 视图校验：难度按钮、战区电台与赏金情报、奇遇职业检定、通关远征战报
    var sb14 = new System.Text.StringBuilder();
    RoguelikeHtml.AppendStarterDeck(sb14, run);
    string starterHtml14 = sb14.ToString();
    Check(starterHtml14.Contains("orig_set_difficulty:hunter") && starterHtml14.Contains("orig_set_difficulty:coldblood") && starterHtml14.Contains("orig_set_difficulty:cataclysm"),
        "v1.4 starter deck renders 3 difficulty selector buttons");

    sb14.Clear();
    var bossRun14 = new RoguelikeRunState();
    bossRun14.Reset();
    bossRun14.CurrentNodes.Add(new RogueEventNode("v14_b", RogueEventKind.BountyBoss, "赏金首：激钢钻虎", "通缉", [[513, 1]], 0, null, 0, null, LeadMonsterId: 513, BountyRewardGold: 900));
    RoguelikeHtml.AppendEventDeck(sb14, bossRun14, healthySnap);
    string eventHtml14 = sb14.ToString();
    Check(eventHtml14.Contains("SECTOR 01") && eventHtml14.Contains("锈蚀国道") && eventHtml14.Contains("gm-bounty-intel"),
        "v1.4 event deck renders sector name, radio brief, and bounty intel");

    sb14.Clear();
    var mechSnap14 = new RogueOriginalSnapshot
    {
        Connected = true, Status = "ok", Gold = 500, Party = [0, -1, -1, -1],
        Humans = [new RogueOriginalHuman { Record = 0, PartySlot = 0, Active = true, Name = "技师", JobName = "机械师", Level = 18, Hp = 300, MaxHp = 300 }],
    };
    run.OpenChoiceEncounter("broken_caravan");
    RoguelikeHtml.AppendChoiceEncounterView(sb14, run, mechSnap14);
    string choiceHtml14 = sb14.ToString();
    Check(choiceHtml14.Contains("gm-job-pass") && choiceHtml14.Contains("data-focus-cmd=\"orig_choice:fix_caravan\""),
        "v1.4 choice encounter renders active job check badge and focus command");

    sb14.Clear();
    RoguelikeHtml.AppendVictoryPanel(sb14, run, mechSnap14);
    string victoryHtml14 = sb14.ToString();
    Check(victoryHtml14.Contains("gm-dossier") && victoryHtml14.Contains(run.CurrentDifficulty.ClearTitle) && victoryHtml14.Contains("激钢巨兽"),
        "v1.4 victory dossier renders clear title and defeated bounty list");
}

TestV14NarrativeChoicesAndDifficulty();

void TestV14PlaytestFixes()
{
    const int RamBaseF = 0x02000000;
    byte[] ram = new byte[0x400000];
    Array.Fill(ram, (byte)0xFF, 0x0219F7F4 - RamBaseF, 4);
    Array.Fill(ram, (byte)0xFF, 0x0219F7FC - RamBaseF, 4);
    Array.Fill(ram, (byte)0xFF, 0x0219F804 - RamBaseF, 4);
    Array.Fill(ram, (byte)0xFF, 0x021A4830 - RamBaseF, 4);
    ram[0x0219F808 - RamBaseF] = 0xFF; // DogSeat
    ram[0x0219F7F4 - RamBaseF] = 0;    // lead = rec 0
    ram[0x0219F7F5 - RamBaseF] = 1;    // ally = rec 1
    int h0 = (0x021A0BCC + 0 * 0x70) - RamBaseF;
    int h1 = (0x021A0BCC + 1 * 0x70) - RamBaseF;
    ram[h0 + 0x0C] = 1;
    ram[h1 + 0x0C] = 3; // 机械师
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h0 + 0x10, 2), 15);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h1 + 0x10, 2), 15);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h0 + 0x18, 2), 300);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h0 + 0x1A, 2), 300);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h1 + 0x18, 2), 300);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(h1 + 0x1A, 2), 300);
    BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(0x0219F768 - RamBaseF, 4), 2000u);

    // 预置两台有效战车 (slot 3 主战坦克, slot 10 超大型坦克带高攻武器)
    int v3 = (0x021A1B8C + 3 * 0x256) - RamBaseF;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x14, 2), 1279);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x20, 2), 6);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x3C, 2), 730);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x48, 2), 2000);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x12, 2), 500);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x250, 2), 100); // 参考坐标

    int v10 = (0x021A1B8C + 10 * 0x256) - RamBaseF;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v10 + 0x14, 2), 1560);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v10 + 0x20, 2), 6);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v10 + 0x3C, 2), 779);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v10 + 0x48, 2), 2800);
    int wp10 = v10 + 0x14 + 4 * 0x14;
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(wp10, 2), 849);
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(wp10 + 0x0C, 2), 900); // 超高初始攻击
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(wp10 + 0x0E, 2), 24);
    ram[wp10 + 0x08] = 10;
    ram[wp10 + 0x09] = 2;

    // Item 13: 前期获得强力战车应按战区限幅至 0★
    Check(RoguelikeOriginalNative.TryGrantVehicle(ram, 3, out _, stage: 1), "v1.4fix grant vehicle 3");
    Check(RoguelikeOriginalNative.TryGrantVehicle(ram, 10, out string v10Note, stage: 1), $"v1.4fix grant vehicle 10 with stage cap: {v10Note}");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(wp10 + 0x0C, 2)) == 360 && ram[wp10 + 0x09] == 0,
        "v1.4fix stage 1 vehicle weapon capped to 360 atk and 0 stars");

    // Item 6: 战车装备默认放入战车仓库货架而非自动装备
    Check(RoguelikeOriginalNative.TryGrantVehicleEquipment(ram, 849, out string eqNote), $"v1.4fix default grant to shelf: {eqNote}");
    Check(eqNote.Contains("仓库") && BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(v3 + 0x14 + 4 * 0x14, 2)) == 0,
        "v1.4fix vehicle equipment defaults to cargo shelf, not auto-equipped");

    // Item 15: engine_wreck -> refuel_sp 不再崩溃且拆下「装甲片100」
    var run = new RoguelikeRunState();
    run.Reset();
    Check(run.OpenChoiceEncounter("engine_wreck"), "v1.4fix open engine_wreck");
    Check(run.ApplyChoiceOption(ram, "refuel_sp", out string spNote) && spNote.Contains("装甲片"),
        $"v1.4fix refuel_sp gives armor tiles without crash: {spNote}");

    // Item 3 & 12: 外部 UI 一键乘降支持多人同乘且不丢车
    Check(RoguelikeOriginalNative.TryCycleMemberVehicleSeat(ram, 0, out string seatNote1), $"v1.4fix cycle seat 0: {seatNote1}");
    Check(ram[0x0219F7FC - RamBaseF] == 10, "v1.4fix slot 0 cycles from vehicle 3 to vehicle 10");
    Check(ram[0x0219F7FD - RamBaseF] == 10, "v1.4fix slot 1 shares vehicle 10 (multi-passenger)");
    Check(ram[0x0219F7FF - RamBaseF] == 3 || ram[0x0219F807 - RamBaseF] == 3, "v1.4fix unoccupied vehicle 3 auto-towed instead of lost");
    Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(v10 + 0x250, 2)) == 100, "v1.4fix vehicle 10 synced world coords");

    // Item 7: 付费补 SP 与付费补弹药分离
    BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(v3 + 0x12, 2), 100);
    ram[wp10 + 0x08] = 10;
    var (missSp, spCost, missAmmo, ammoCost) = RoguelikeOriginalNative.ComputeVehicleRefillCosts(ram);
    Check(missSp > 0 && spCost >= 20 && missAmmo > 0 && ammoCost >= 25,
        $"v1.4fix refill costs computed (sp={missSp}/{spCost}G, ammo={missAmmo}/{ammoCost}G)");
    Check(RoguelikeOriginalNative.TryPaidRefillVehicles(ram, refillSp: true, refillAmmo: false, out _), "v1.4fix paid SP refill succeeds");
    Check(ram[wp10 + 0x08] == 10, "v1.4fix SP refill leaves ammo untouched");
    Check(RoguelikeOriginalNative.TryPaidRefillVehicles(ram, refillSp: false, refillAmmo: true, out _), "v1.4fix paid ammo refill succeeds");
    Check(ram[wp10 + 0x08] == 24, "v1.4fix ammo refill restores weapon ammo");

    // Item 8 / 9 / 14: 驿站 HTML 含 L/R 标识、[Y] 前往第 X 战区 与底部一键乘降按钮
    var snap = RoguelikeOriginalNative.BuildSnapshot(ram);
    RoguelikeRuntime.RunState.ShopOffers.Clear();
    string shopHtml = RoguelikeHtml.Build(snap, "shop", null, false, 1, 1);
    Check(shopHtml.Contains("gm-lr-badge") && shopHtml.Contains("orig_shop_tab_step:-1") && shopHtml.Contains("orig_shop_tab_step:1"),
        "v1.4fix town shop renders L/R tab switch badges");
    Check(shopHtml.Contains("orig_cycle_seat:0"), "v1.4fix bottom dock renders seat cycle button");
    var townSb = new System.Text.StringBuilder();
    RoguelikeHtml.AppendTownActions(townSb, RoguelikeRuntime.RunState, isBetweenStage: true, salvage: false);
    Check(townSb.ToString().Contains("[Y] 前往第"), "v1.4fix town shop leave button shows [Y] hint");

    // RCSS 零非法 solid 回归
    string? rcss = null;
    foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir != null && rcss == null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "ui", "res", "rml", "roguelike.rcss");
            if (File.Exists(candidate)) rcss = File.ReadAllText(candidate);
            dir = dir.Parent;
        }
        if (rcss != null) break;
    }
    Check(rcss != null && !System.Text.RegularExpressions.Regex.IsMatch(rcss, @"\bsolid\b"),
        "v1.4fix roguelike.rcss remains free of illegal solid keyword");
}

TestV14PlaytestFixes();

void TestV14PolishRound2()
{
    // 1) Item 5: 起步方案覆盖全部 12 辆原版战车，且 Stage 1 怪物池高多样性（不锁窄等级）
    var starterVehs = RogueStarterKits.All.Where(k => k.StarterVehicleRecord >= 0).Select(k => k.StarterVehicleRecord).Distinct().OrderBy(x => x).ToList();
    Check(starterVehs.Count == 12 && starterVehs.First() == 0 && starterVehs.Last() == 11,
        $"v1.4polish starter kits cover all 12 vehicles (got {starterVehs.Count})");
    var varRun = new RoguelikeRunState();
    varRun.Reset();
    var seenStage1 = new HashSet<int>();
    for (int i = 0; i < 40; i++)
    {
        varRun.GenerateNodesForStage(null);
        foreach (var n in varRun.CurrentNodes)
            if (n.LeadMonsterId > 0) seenStage1.Add(n.LeadMonsterId);
    }
    Check(seenStage1.Count >= 25, $"v1.4polish Stage 1 enemy variety expanded (got {seenStage1.Count} unique monsters in 40 rolls)");

    // 2) Item 1: 回收页每页 6 项分页 + 按钮不混用 gm-cta + 分页按钮带 data-focus-cmd
    const int RamBaseP2 = 0x02000000;
    byte[]? ram = NTRModern.WanHooks.MainRam;
    byte[]? backup = ram != null ? (byte[])ram.Clone() : null;
    try
    {
        byte[] workRam = ram != null && ram.Length >= 0x400000 ? ram : new byte[0x400000];
        Array.Clear(workRam, 0, workRam.Length);
        Array.Fill(workRam, (byte)0xFF, 0x0219F7F4 - RamBaseP2, 4);
        Array.Fill(workRam, (byte)0xFF, 0x0219F7FC - RamBaseP2, 4);
        Array.Fill(workRam, (byte)0xFF, 0x0219F804 - RamBaseP2, 4);
        workRam[0x0219F7F4 - RamBaseP2] = 0;
        workRam[0x0219F7FC - RamBaseP2] = 3;
        workRam[0x0219F804 - RamBaseP2] = 3;
        int h0 = 0x021A0BCC - RamBaseP2;
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(h0 + 0x10, 2), 15);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(h0 + 0x18, 2), 300);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(h0 + 0x1A, 2), 300);
        BinaryPrimitives.WriteUInt32LittleEndian(workRam.AsSpan(0x0219F768 - RamBaseP2, 4), 2000u);
        int v3 = (0x021A1B8C + 3 * 0x256) - RamBaseP2;
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(v3 + 0x14, 2), 1279);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(v3 + 0x20, 2), 6);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(v3 + 0x3C, 2), 730);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(v3 + 0x48, 2), 2000);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(v3 + 0x12, 2), 100); // 缺 SP
        int wp = v3 + 0x14 + 4 * 0x14;
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(wp, 2), 849);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(wp + 0x0C, 2), 255);
        BinaryPrimitives.WriteUInt16LittleEndian(workRam.AsSpan(wp + 0x0E, 2), 24);
        workRam[wp + 0x08] = 8; // 缺弹药

        int eqOff = 0x0219FF6C - RamBaseP2;
        for (int i = 0; i < 8; i++)
        {
            int itemId = 357 + i;
            workRam[eqOff + i * 4] = (byte)(itemId & 0xFF);
            workRam[eqOff + i * 4 + 1] = (byte)((itemId >> 8) & 0xFF);
            workRam[eqOff + i * 4 + 2] = 1;
            workRam[eqOff + i * 4 + 3] = 0;
        }
        var snap = RoguelikeOriginalNative.BuildSnapshot(workRam);
        Check(RoguelikeRuntime.GetSalvagePageCount(snap) == 2, $"v1.4polish 8 items yield 2 salvage pages (got {RoguelikeRuntime.GetSalvagePageCount(snap)})");

        RoguelikeRuntime.HandleCommand("orig_tab:shop", false, false);
        RoguelikeRuntime.HandleCommand("orig_shop_subtab:salvage", false, false);
        string salHtml = RoguelikeHtml.Build(snap, "shop", null, false, 1, 1);
        Check(salHtml.Contains("gm-salvage-pager") && salHtml.Contains("data-focus-cmd=\"orig_salvage_page:1\""),
            "v1.4polish salvage renders pager with focusable next-page button");
        Check(!salHtml.Contains("gm-cta gm-cta-supply gm-salvage-btn") && salHtml.Contains("class=\"gm-salvage-btn\""),
            "v1.4polish salvage sell button does not inherit full-width gm-cta");

        // 3) Item 2 & 3: 驿站 2D 网格导航包含补SP/补弹药且支持上下切行
        RoguelikeRuntime.HandleCommand("orig_shop_subtab:buy", false, false);
        RoguelikeRuntime.RunState.GenerateShopOffers(snap);
        if (ram != null && ram.Length >= 0x400000)
        {
            var rows = RoguelikeRuntime.GetVisibleCommandRows();
            var flat = rows.SelectMany(r => r).ToList();
            Check(flat.Contains("orig_refill_sp") && flat.Contains("orig_refill_ammo"),
                "v1.4polish 2D command grid includes orig_refill_sp and orig_refill_ammo");
            string? beforeDown = RoguelikeRuntime.FocusedCommand;
            RoguelikeRuntime.NavigateGrid(0, 1);
            string? afterDown = RoguelikeRuntime.FocusedCommand;
            Check(beforeDown != afterDown, "v1.4polish NavigateGrid(0, 1) moves focus down a row");
        }
        string buyHtml = RoguelikeHtml.Build(snap, "shop", null, false, 1, 1);
        Check(buyHtml.Contains("gm-town-btn"), "v1.4polish town actions use unified non-overflowing gm-town-btn");
        Check(buyHtml.Contains("仓0/6"), "v1.4polish vehicle card displays cargo slot usage");
        RoguelikeRuntime.HandleCommand("orig_tab:run", false, false);
    }
    finally
    {
        try { if (ram != null && backup != null && ram.Length == backup.Length) Array.Copy(backup, ram, ram.Length); } catch { }
    }
}

TestV14PolishRound2();
TestV14Round3Fixes();
TestV14Round4Fixes();
TestEncounterVarietyAndHistoryPersistence();
TestExternalRoguelikeConfig();

void TestExternalRoguelikeConfig()
{
    static bool ContainsMonster(RoguelikeRunState run, int monsterId) =>
        run.CurrentNodes.Any(n => n.LeadMonsterId == monsterId
            || (n.EnemyGroups != null && n.EnemyGroups.Any(g => g[0] == monsterId)));

    static string ReadEmbeddedDefaultConfig()
    {
        using Stream s = typeof(RoguelikeConfig).Assembly.GetManifestResourceStream("roguelike_config.json")
            ?? throw new InvalidOperationException("missing embedded roguelike_config.json");
        using var reader = new StreamReader(s, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // 1) 默认内嵌配置：猴面包树怪（赏金首 #9 / 怪物 #430）在 Stage 3 / 6 连续 40 次抽取绝不出现，Stage 8+ 允许登场。
    RoguelikeConfig.ConfigurePath(null);
    Check(RoguelikeConfig.GetBountyMinStage(9) == 8 && RoguelikeConfig.GetMonsterMinStage(430) == 8,
        "default embedded config restricts 猴面包树怪 (#9/#430) to stage 8+");
    Check(RoguelikeConfig.IsMonsterExcluded(258) && RoguelikeConfig.RequiresVehicleForMonster(328),
        "default embedded config keeps excluded monsters and vehicle-required monsters");
    foreach (int blockedStage in new[] { 3, 6 })
    {
        var blockedRun = new RoguelikeRunState();
        blockedRun.Reset();
        while (blockedRun.Stage < blockedStage) blockedRun.ContinueEndless();
        for (int i = 0; i < 40; i++)
        {
            blockedRun.GenerateNodesForStage(null);
            Check(!ContainsMonster(blockedRun, 430),
                $"stage {blockedStage} draw {i} must not contain 猴面包树怪 (430) by default");
            Check(!ContainsMonster(blockedRun, 424) && !ContainsMonster(blockedRun, 425),
                $"stage {blockedStage} draw {i} must not contain 气象云 (424/425) by default");
        }
    }

    // 1.5) 校验 DisplayName 优先走配置覆盖修正错名（424=气象云、223=烧烤鼠），且常规/精英战绝不混入 >402 的墙壁/赏金首变体
    Check(RoguelikeOriginalData.Monster(424)?.DisplayName == "气象云"
          && RoguelikeOriginalData.Monster(223)?.DisplayName == "烧烤鼠",
        $"mislabeled catalog monsters 424/223 are corrected via config override (424={RoguelikeOriginalData.Monster(424)?.DisplayName}, 223={RoguelikeOriginalData.Monster(223)?.DisplayName})");
    var normalCapRun = new RoguelikeRunState();
    normalCapRun.Reset();
    for (int i = 0; i < 60; i++)
    {
        normalCapRun.GenerateNodesForStage(null);
        foreach (var n in normalCapRun.CurrentNodes.Where(x => x.Kind is RogueEventKind.Battle or RogueEventKind.EliteBattle))
        {
            Check(n.LeadMonsterId <= RoguelikeConfig.GetNormalMonsterMaxId(),
                $"normal/elite lead #{n.LeadMonsterId} must be <= {RoguelikeConfig.GetNormalMonsterMaxId()}");
            if (n.EnemyGroups != null)
            {
                foreach (var g in n.EnemyGroups)
                    Check(g[0] <= RoguelikeConfig.GetNormalMonsterMaxId(),
                        $"normal/elite group #{g[0]} must be <= {RoguelikeConfig.GetNormalMonsterMaxId()}");
            }
        }
    }

    var allowedRun = new RoguelikeRunState();
    allowedRun.Reset();
    while (allowedRun.Stage < 8) allowedRun.ContinueEndless();
    bool sawBounty9 = false;
    for (int i = 0; i < 120 && !sawBounty9; i++)
    {
        allowedRun.GenerateNodesForStage(null);
        sawBounty9 = allowedRun.CurrentNodes.Any(n =>
            n.Kind == RogueEventKind.BountyBoss && (n.LeadMonsterId == 430
                || (n.EnemyGroups != null && n.EnemyGroups.Any(g => g[0] == 430))));
    }
    Check(sawBounty9, "stage 8+ allows 猴面包树怪 ( bounty #9 / monster #430 ) to appear");

    // 2) 外部 JSON 配置与原地热加载。
    string tmpDir = Path.Combine(Path.GetTempPath(), "mm3_rogue_cfg_" + Guid.NewGuid().ToString("N"));
    string tmp = Path.Combine(tmpDir, "roguelike_config.json");
    string exported = Path.Combine(tmpDir, "nested", "roguelike_config.json");
    try
    {
        Directory.CreateDirectory(tmpDir);
        RoguelikeConfig.ConfigurePath(exported, exportDefaultIfMissing: true);
        Check(File.Exists(exported), "ConfigurePath(exportDefaultIfMissing: true) exports embedded default JSON");
        Check(RoguelikeConfig.GetMonsterMinStage(430) == 8, "exported default config is loaded");

        var root = JsonNode.Parse(ReadEmbeddedDefaultConfig())!.AsObject();
        var monstersNode = root["monsters"]!.AsObject();
        var bountyStageNode = monstersNode["bountyMinStage"]!.AsObject();
        var overrideNode = monstersNode["monsterDisplayNameOverrides"]!.AsObject();
        var economyNode = root["economy"]!.AsObject();
        bountyStageNode["18"] = 99;
        economyNode["shopRerollCost"] = 123;
        overrideNode["430"] = "测试猴面包";
        var writeOptions = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(tmp, root.ToJsonString(writeOptions));

        RoguelikeConfig.ConfigurePath(tmp);
        Check(RoguelikeConfig.GetBountyMinStage(18) == 99, "external config bountyMinStage=99 takes effect immediately");
        Check(RoguelikeConfig.GetBountyMinStage(9) == 8 && RoguelikeConfig.GetMonsterMinStage(430) == 8,
            "external config preserves untouched default restrictions");
        Check(RoguelikeConfig.Current.Economy.ShopRerollCost == 123, "external config shopRerollCost=123 takes effect immediately");
        Check(RoguelikeOriginalData.MonsterFallbackName(430) == "测试猴面包",
            "MonsterFallbackName prefers external config display override for #430");

        byte[] rerollRam = new byte[0x400000];
        BinaryPrimitives.WriteUInt32LittleEndian(rerollRam.AsSpan(0x0219F768 - 0x02000000, 4), 200u);
        var rerollRun = new RoguelikeRunState();
        rerollRun.Reset();
        Check(rerollRun.TryRerollShop(rerollRam, null, out string rerollNote),
            $"configured shop reroll succeeds: {rerollNote}");
        uint goldAfterReroll = BinaryPrimitives.ReadUInt32LittleEndian(rerollRam.AsSpan(0x0219F768 - 0x02000000, 4));
        Check(goldAfterReroll == 77, $"configured shopRerollCost=123 deducts 123 G (left {goldAfterReroll})");

        // 原地改写临时 JSON 并推进 LastWriteTimeUtc：不重启、不重调 ConfigurePath，直接读 Current 即热重载。
        bountyStageNode["18"] = 6;
        economyNode["shopRerollCost"] = 321;
        overrideNode["430"] = "热重载猴面包";
        File.WriteAllText(tmp, root.ToJsonString(writeOptions));
        File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddSeconds(2));
        Check(RoguelikeConfig.Current.Economy.ShopRerollCost == 321,
            "external config hot reloads shopRerollCost on LastWriteTimeUtc change without ConfigurePath");
        Check(RoguelikeConfig.GetBountyMinStage(18) == 6,
            "external config hot reloads bountyMinStage on LastWriteTimeUtc change");
        Check(RoguelikeOriginalData.MonsterFallbackName(430) == "热重载猴面包",
            "external config hot reloads monster display override");

        // 解析失败必须保留上次有效配置且不抛异常。
        File.WriteAllText(tmp, "{ invalid json");
        File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow.AddSeconds(4));
        Check(RoguelikeConfig.Current.Economy.ShopRerollCost == 321
              && RoguelikeOriginalData.MonsterFallbackName(430) == "热重载猴面包",
            "malformed external config keeps last valid config");
    }
    finally
    {
        RoguelikeConfig.ConfigurePath(null);
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        try { if (File.Exists(exported)) File.Delete(exported); } catch { }
        try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
    }
}

void TestEncounterVarietyAndHistoryPersistence()
{
    // 1) 外部 UI 补名表覆盖全部 30 个原版赏金首，无占位名
    foreach (var b in MetalMax3.NativeGame.NativeEncounterCatalog.ListBounties())
    {
        var form = MetalMax3.NativeGame.NativeEncounterCatalog.GetFormation(b.FormationId);
        Check(form != null && form.Enemies.Length > 0, $"bounty #{b.Id} has valid formation");
        int leadId = form!.Enemies[0].MonsterId;
        string display = RoguelikeOriginalData.Monster(leadId)?.DisplayName ?? "";
        Check(!string.IsNullOrWhiteSpace(display) && !display.StartsWith("原版敌人 #", StringComparison.Ordinal),
            $"bounty #{b.Id} lead #{leadId} resolves clean Chinese UI name (got '{display}')");
    }
    Check(RoguelikeOriginalData.Monster(417)?.DisplayName == "多明戈斯"
          && RoguelikeOriginalData.Monster(422)?.DisplayName == "沙门氏车"
          && RoguelikeOriginalData.Monster(452)?.DisplayName == "冥界列车"
          && RoguelikeOriginalData.Monster(509)?.DisplayName == "土星水母",
        "bounty fallback names resolve accurately");

    // 2) 跨局持久化去重（赏金首 + 普通/精英小怪）在模拟重启后依然生效，且无立绘偏置
    string tempHistory = Path.Combine(Path.GetTempPath(), $"mm3_enc_hist_{Guid.NewGuid():N}.json");
    try
    {
        RoguelikeRunState.ClearPersistentHistory(deleteFile: false);
        RoguelikeRunState.ConfigureHistoryPath(tempHistory, loadExisting: false);

        var allBossLeads = new List<int>();
        var allMobLeads = new List<int>();
        // 连续模拟 7 局重启（每局打 S1/S2 小怪 + S3/S6/S8/S10 共 4 个 BOSS => 28 个 BOSS 位）
        for (int runIdx = 0; runIdx < 7; runIdx++)
        {
            if (runIdx > 0)
            {
                // 模拟关闭游戏并重启：清空内存再从磁盘重载
                RoguelikeRunState.ClearPersistentHistory(deleteFile: false);
                RoguelikeRunState.ConfigureHistoryPath(tempHistory, loadExisting: true);
            }
            var run = new RoguelikeRunState();
            run.Reset();
            // S1 常规/精英小怪
            run.GenerateNodesForStage(null);
            foreach (var n in run.CurrentNodes.Where(x => x.Kind is RogueEventKind.Battle or RogueEventKind.EliteBattle))
                allMobLeads.Add(n.LeadMonsterId);

            // S3, S6, S8, S10 BOSS
            foreach (int targetStage in new[] { 3, 6, 8, 10 })
            {
                while (run.Stage < targetStage) run.ContinueEndless();
                run.GenerateNodesForStage(null);
                var boss = run.CurrentNodes.Single(x => x.Kind == RogueEventKind.BountyBoss);
                allBossLeads.Add(boss.LeadMonsterId);
            }
        }

        Check(File.Exists(tempHistory), "encounter_history.json created on disk");
        Check(allBossLeads.Count == 28 && allBossLeads.Distinct().Count() == 28,
            $"7 consecutive restarted runs yield 28 unique bosses without repeats (got {allBossLeads.Distinct().Count()}/28)");
        Check(allMobLeads.Distinct().Count() == allMobLeads.Count,
            $"7 consecutive restarted runs yield zero repeated normal/elite leads (got {allMobLeads.Distinct().Count()}/{allMobLeads.Count})");
    }
    finally
    {
        RoguelikeRunState.ClearPersistentHistory(deleteFile: true);
        RoguelikeRunState.ConfigureHistoryPath(null, loadExisting: false);
    }
}

void TestV14Round4Fixes()
{
    // 1) 生化坦克（槽位 6）获得时自动预装 13mm机枪 (#920) 到 2 号副炮穴 (partIndex=5)，且 CHASSIS.ARR 穴位准确
    var holes6 = RoguelikeOriginalData.VehicleChassisHoles(6);
    Check(holes6.Length == 5 && holes6[0] == 4 && holes6[1] == 2 && holes6[2] == 0,
        $"bio tank #6 chassis holes match [4,2,0,0,0] (got [{string.Join(",", holes6)}])");
    var holes7 = RoguelikeOriginalData.VehicleChassisHoles(7);
    Check(holes7.Length == 5 && holes7[0] == 4 && holes7[1] == 4 && holes7[2] == 0,
        $"aa tank #7 chassis holes match [4,4,0,0,0] (got [{string.Join(",", holes7)}])");

    const int RamBaseR4 = 0x02000000;
    static int R4(int address) => address - RamBaseR4;
    static void W16R4(byte[] r, int addr, int val) =>
        BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(R4(addr), 2), (ushort)val);
    static ushort R16R4(byte[] r, int addr) =>
        BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(R4(addr), 2));

    byte[] bioRam = new byte[0x400000];
    Array.Fill(bioRam, (byte)0xFF, R4(0x0219F7F4), 4);
    Array.Fill(bioRam, (byte)0xFF, R4(0x0219F7FC), 4);
    Array.Fill(bioRam, (byte)0xFF, R4(0x0219F804), 4);
    Array.Fill(bioRam, (byte)0xFF, R4(0x021A4830), 4);
    bioRam[R4(0x0219F7F4)] = 0;
    int v6 = 0x021A1B8C + 6 * 0x256;
    W16R4(bioRam, v6 + 0x14, 1338); // 生化坦克底盘
    W16R4(bioRam, v6 + 0x20, 6);    // capacity = 6
    W16R4(bioRam, v6 + 0x26, 800);  // chassis weight 800
    W16R4(bioRam, v6 + 0x28, 815);  // 生物主脑
    W16R4(bioRam, v6 + 0x3A, 31);   // C-unit weight 31
    W16R4(bioRam, v6 + 0x3C, 758);  // 强力苦力
    W16R4(bioRam, v6 + 0x48, 2800); // engine load 2800
    W16R4(bioRam, v6 + 0x4E, 100);  // engine weight 100

    Check(RoguelikeOriginalNative.TryGrantVehicle(bioRam, 6, out string bioNote, stage: 1),
        $"bio tank grant succeeds: {bioNote}");
    int hole2 = v6 + 0x14 + 5 * 0x14;
    Check(R16R4(bioRam, hole2) == 920 && R16R4(bioRam, hole2 + 0x0C) == 170 && R16R4(bioRam, hole2 + 0x12) == 100,
        $"bio tank equips 13mm机枪 (#920) in hole 2 (id={R16R4(bioRam, hole2)}, atk={R16R4(bioRam, hole2 + 0x0C)})");
    Check(R16R4(bioRam, v6 + 0x12) == 1769,
        $"bio tank SP reflects starter weapon weight (expected 1769, got {R16R4(bioRam, v6 + 0x12)})");
    Check(bioNote.Contains("13mm机枪"), $"bio tank grant note mentions 13mm机枪: {bioNote}");

    // 2) 变形怪 (258..264) 彻底排除出肉鸽怪物池
    for (int id = 258; id <= 264; id++)
        Check(RoguelikeRunState.IsExcludedMonsterId(id), $"monster #{id} (变形怪系列) must be excluded");
    Check(!RoguelikeRunState.IsExcludedMonsterId(21), "monster #21 (杀人变形虫) stays allowed");
    var banRun = new RoguelikeRunState();
    banRun.Reset();
    for (int i = 0; i < 60; i++)
    {
        banRun.GenerateNodesForStage(null);
        foreach (var node in banRun.CurrentNodes)
        {
            Check(!RoguelikeRunState.IsExcludedMonsterId(node.LeadMonsterId),
                $"generated node lead #{node.LeadMonsterId} must not be 变形怪");
            if (node.EnemyGroups != null)
            {
                foreach (var g in node.EnemyGroups)
                    Check(!RoguelikeRunState.IsExcludedMonsterId(g[0]),
                        $"generated enemy group #{g[0]} must not be 变形怪");
            }
        }
    }
}

void TestV14Round3Fixes()
{
    // 1) Item 2: Stage 3 连续 15 次生成多种赏金首，不再固定只刷巨鹿战车
    var varietyRun = new RoguelikeRunState();
    varietyRun.Reset();
    while (varietyRun.Stage < 3) varietyRun.ContinueEndless();
    var bossLeads = new HashSet<int>();
    for (int i = 0; i < 15; i++)
    {
        varietyRun.GenerateNodesForStage(null);
        foreach (var node in varietyRun.CurrentNodes.Where(n => n.Kind == RogueEventKind.BountyBoss))
            if (node.LeadMonsterId > 0) bossLeads.Add(node.LeadMonsterId);
    }
    Check(bossLeads.Count >= 6,
        $"v1.4 round3 Stage 3 bounty bosses diversify across >=6 leads in 15 rolls (got {bossLeads.Count})");

    // 2) Item 3: 第 6 战区最终赏金首击破先弹通关战报，继续无尽后先领奖再进入第 7 层
    const int RamBaseR3 = 0x02000000;
    static int R3(int address) => address - RamBaseR3;
    byte[] r3Ram = new byte[0x400000];
    Array.Fill(r3Ram, (byte)0xFF, R3(0x0219F7F4), 4);
    Array.Fill(r3Ram, (byte)0xFF, R3(0x0219F7FC), 4);
    Array.Fill(r3Ram, (byte)0xFF, R3(0x0219F804), 4);
    Array.Fill(r3Ram, (byte)0xFF, R3(0x021A4830), 4);
    r3Ram[R3(0x0219F7F4)] = 0;
    int h0 = R3(0x021A0BCC);
    BinaryPrimitives.WriteUInt16LittleEndian(r3Ram.AsSpan(h0 + 0x10, 2), 15);
    BinaryPrimitives.WriteUInt16LittleEndian(r3Ram.AsSpan(h0 + 0x18, 2), 300);
    BinaryPrimitives.WriteUInt16LittleEndian(r3Ram.AsSpan(h0 + 0x1A, 2), 300);
    var finalRun = new RoguelikeRunState();
    finalRun.Reset();
    while (finalRun.Stage < RoguelikeRunState.MaxStages) finalRun.ContinueEndless();
    var finalBoss = new RogueEventNode(
        $"s{RoguelikeRunState.MaxStages}_boss", RogueEventKind.BountyBoss, "最终赏金首", "测试最终赏金首",
        [[14, 1]], 0, null, 0, null, LeadMonsterId: 14, TargetEnemyHp: 1000);
    finalRun.GeneratePostBattleRewards(finalBoss, RoguelikeOriginalNative.BuildSnapshot(r3Ram));
    finalRun.MarkFinalVictory();
    Check(finalRun.Victory && finalRun.PendingRewards.Count == 3,
        "v1.4 round3 final victory shows report while retaining 3 pending rewards");
    finalRun.ContinueEndless();
    Check(!finalRun.Victory && finalRun.Stage == RoguelikeRunState.MaxStages && finalRun.PendingRewards.Count == 3,
        "v1.4 round3 continue endless waits for final reward claim before advancing stage");
    Check(finalRun.ApplyReward(r3Ram, "train", out string finalRewardNote),
        $"v1.4 round3 apply final train reward advances into endless stage 7: {finalRewardNote}");
    Check(finalRun.Stage == 7 && !finalRun.Victory,
        $"v1.4 round3 final reward enters endless stage 7 without re-triggering victory (stage={finalRun.Stage}, victory={finalRun.Victory})");

    // 3) Item 4: 赏金首逃跑保存残血只降不升，事件卡展示残血追击按钮
    var fleeRun = new RoguelikeRunState();
    fleeRun.Reset();
    var fleeBoss = new RogueEventNode(
        "v14r3_flee_boss", RogueEventKind.BountyBoss, "残血赏金首", "测试残血追击",
        [[14, 1]], 0, null, 0, null, LeadMonsterId: 14, TargetEnemyHp: 1000);
    fleeRun.CurrentNodes.Clear();
    fleeRun.CurrentNodes.Add(fleeBoss);
    var saved420 = fleeRun.SaveBossRemainingHp(fleeBoss.Id, 420);
    Check(saved420?.SavedRemainingHp == 420
          && fleeRun.CurrentNodes.Single(n => n.Id == fleeBoss.Id).SavedRemainingHp == 420,
        "v1.4 round3 fleeing boss records remaining HP 420");
    var saved310 = fleeRun.SaveBossRemainingHp(fleeBoss.Id, 310);
    Check(saved310?.SavedRemainingHp == 310, "v1.4 round3 second flee lowers saved HP to 310");
    var savedHigher = fleeRun.SaveBossRemainingHp(fleeBoss.Id, 500);
    Check(savedHigher?.SavedRemainingHp == 310
          && fleeRun.CurrentNodes.Single(n => n.Id == fleeBoss.Id).SavedRemainingHp == 310,
        "v1.4 round3 higher flee HP never heals saved boss HP back above 310");
    var fleeHtmlSb = new System.Text.StringBuilder();
    RoguelikeHtml.AppendEventDeck(fleeHtmlSb, fleeRun, new RogueOriginalSnapshot { Connected = false, Status = "test" });
    string fleeHtml = fleeHtmlSb.ToString();
    Check(fleeHtml.Contains("残血追击：剩 310/") && fleeHtml.Contains("追击再战"),
        "v1.4 round3 event deck shows saved boss HP and pursue-again CTA");
}

static void TestBattleTempo()
{
    var enqueue = F.Patches.FUN_020934E4;
    var ready = F.Patches.FUN_02098B7C;
    var action = F.Patches.FUN_020905F0;
    var scene = F.Patches.FUN_02027008;
    var shot = F.Patches.FUN_020C7F98;
    var actor = F.Patches.FUN_0209C100;
    var effect = F.Patches.FUN_020A3EA8;
    var move = F.Patches.FUN_020C7A7C;
    var model = F.Patches.FUN_020C4228;
    var sceneTask = F.Patches.FUN_0206C414;
    const uint battle = 0x021A5C98, obj = 0x02150000, actors = 0x02160000;
    var call = new RecompContext(Processor.ARM9);
    bool active = true;
    uint duration = 0;
    uint sceneCalls = 0;
    uint actorCalls = 0;
    uint Gate(uint link = 0x02090F35)
    {
        call.R14 = link;
        F.Patches.FUN_02098B7C(call);
        return call.R0;
    }
    try
    {
        F.Patches.FUN_020934E4 = c => duration = c.R0;
        F.Patches.FUN_02098B7C = c => c.R0 = 0;
        F.Patches.FUN_02027008 = c => sceneCalls++;
        F.Patches.FUN_0209C100 = c =>
        {
            actorCalls++;
            c.R0 = obj;
        };
        BattleTempo.Install(RomVersions.ChineseMerged, () => active);
        Check(F.Patches.FUN_02027008 != scene && F.Patches.FUN_020C7F98 != shot &&
            F.Patches.FUN_0209C100 != actor && F.Patches.FUN_020A3EA8 != effect,
            "battle animation hooks are installed");
        M.Write32(battle + 0x28, 4);
        M.Write32(battle + 0x40, 0);
        M.Write32(battle + 0x44, 2);
        M.Write32(battle + 0x18, 1);
        M.Write32(battle + 0x74, 0);
        M.Write32(0x021A5D30, 0);
        M.Write32(0x021A5D88, 7);
        M.Write32(0x021A7550, 1);
        M.Write32(0x021A7540, actors);
        for (uint i = 0; i < 19; i++) M.Write32(actors + i * 0x120 + 0x84, 0);
        M.Write32(0x021218B0, 0);
        M.Write32(0x021218C0, 0);
        M.Write32(0x021218D0, obj);
        M.Write32(obj, 0x02150100);
        M.Write32(obj + 12, 0);
        M.Write32(0x02150108, 0x020A3EA9);
        M.Write32(0x02150108, 0x0209C101);
        M.Write32(obj + 4, 1);
        call.R0 = obj;
        call.R14 = 0x02024923;
        BattleTempo.AnimationSpeed = 1;
        F.Patches.FUN_0209C100(call);
        Check(actorCalls == 1, "animation stays original at 1x");
        BattleTempo.AnimationSpeed = 2;
        actorCalls = 0;
        F.Patches.FUN_0209C100(call);
        Check(actorCalls == 2, "battle animation runs twice per update at 2x");
        active = false;
        actorCalls = 0;
        F.Patches.FUN_0209C100(call);
        Check(actorCalls == 1, "animation speed does not apply outside battle");
        active = true;
        M.Write32(battle + 0x28, 3);
        actorCalls = 0;
        F.Patches.FUN_0209C100(call);
        Check(actorCalls == 1, "animation speed does not affect non-action phases");
        M.Write32(battle + 0x28, 4);
        call.R14 = 0x02024B5D;
        BattleTempo.AnimationSpeed = 1;
        sceneCalls = 0;
        F.Patches.FUN_02027008(call);
        Check(sceneCalls == 1, "scene update stays original at 1x");
        BattleTempo.AnimationSpeed = 2;
        sceneCalls = 0;
        F.Patches.FUN_02027008(call);
        Check(sceneCalls == 2, "scene update runs twice at 2x");
        ExperimentalFeatures.ApplyLiveSettings(new HostSettings { BattleAnimationSpeed = 2 }, true);
        Check(BattleTempo.AnimationSpeed == 1, "animation speed is disabled online");
        M.Write32(0x02150108, 0x020A3EA9);
        for (int mode = 1; mode <= 4; mode++)
        {
            var config = new HostSettings { BattleActionGap = mode, BattleMessageSpeed = 4 };
            ExperimentalFeatures.ApplyLiveSettings(config);
            call.R14 = 0x020871DF;
            call.R0 = 30;
            F.Patches.FUN_020934E4(call);
            Check(duration == 8, "independent message speed");
            foreach (ushort life in new ushort[] { 0, 15, 30, 31, 45, 46, 60, 61 })
            {
                M.Write16(obj + 0x5DC, life);
                bool allow = mode > 1 && life > 0 && life <= mode * 15;
                Check(Gate() == (allow ? 1u : 0u) && Gate(0x02090F19) == (allow ? 1u : 0u),
                    "handoff limited to impact tail");
                Check(M.Read16(obj + 0x5DC) == life && Gate(0x02090F3F) == 0,
                    "preserve animation lifetime and end-of-round wait");
            }
            M.Write16(obj + 0x5DC, 12);
            ExperimentalFeatures.ApplyLiveSettings(config, true);
            Check(Gate() == 0 && BattleTempo.MessageSpeed == 1, "online disabled");
        }
        BattleTempo.ActionGap = 4;
        M.Write32(actors + 0x84, 1);
        Check(Gate() == 0, "actor is still executing");
        M.Write32(actors + 0x84, 0);
        M.Write32(0x021A7550, 2);
        Check(Gate() == 0, "unidentified effect is active");
        M.Write32(0x021A7550, 1);
        M.Write32(0x02150108, 0x020C7F99);
        Check(Gate() == 0, "projectile is in flight");
        M.Write32(0x02150108, 0x020A3EA9);
        M.Write32(0x021A5D88, 1);
        Check(Gate() == 0, "no same-actor shortcut");
        M.Write32(0x021A5D88, 7);
        active = false;
        Check(Gate() == 0, "outside battle");

        // 人物连着普攻时，下一位的时间点往往早于第一次命中，此时还没有伤害数字。
        active = true;
        M.Write32(0x021A7550, 0);
        M.Write32(0x021A5D84, 1);
        M.Write32(0x021A5D88, 0);
        M.Write32(0x021A5DD0, 29);
        M.Write32(battle + 0x58, 1);
        M.Write32(actors + 2 * 0x120 + 0x84, obj);
        M.Write8(obj, 0);
        for (int mode = 1; mode <= 4; mode++)
        {
            BattleTempo.ActionGap = mode;
            M.Write32(battle + 0x6C, 19);
            M.Write32(battle + 0x14, 0);
            uint expected = mode switch { 2 => 20, 3 => 22, 4 => 29, _ => 19 };
            Check(Gate() == 0 && M.Read32(battle + 0x6C) == expected, "party readiness advances to next deadline only");
            Check(M.Read32(battle + 0x44) == 2 && M.Read32(battle + 0x18) == 1, "preserve current actor and turn order");
        }
        M.Write32(battle + 0x6C, 19);
        M.Write8(obj, 1);
        Check(Gate() == 0 && M.Read32(battle + 0x6C) == 19, "no advance for vehicle command");
        M.Write8(obj, 0);
        M.Write32(0x021A5D88, 7);
        Check(Gate() == 0 && M.Read32(battle + 0x6C) == 19, "no advance for enemy turn");
    }
    finally
    {
        F.Patches.FUN_020934E4 = enqueue;
        F.Patches.FUN_02098B7C = ready;
        F.Patches.FUN_02027008 = scene;
        F.Patches.FUN_020C7F98 = shot;
        F.Patches.FUN_0209C100 = actor;
        F.Patches.FUN_020A3EA8 = effect;
        F.Patches.FUN_020C7A7C = move;
        F.Patches.FUN_020C4228 = model;
        F.Patches.FUN_0206C414 = sceneTask;
        F.Patches.FUN_020905F0 = action;
        BattleTempo.AnimationSpeed = BattleTempo.MessageSpeed = BattleTempo.ActionGap = 1;
    }
}

TestBattleTempo();
static void TestSkillOwnership()
{
    for (byte j = 0; j < 6; j++)
    {
        Check(SoldierTrial.SameJob((byte)(j + 1), j) && SoldierTrial.SameJob((byte)(j + 9), j), "job variants");
        Check(!SoldierTrial.SameJob((byte)(j + 1), (j + 1) % 6), "different jobs");
    }
    Check(SoldierTrial.SameJob(0, 0), "hero hunter");
    // Synthetic default soldier row with a limited skill and a passive.
    const uint player = 0x021A0BCC, actor = 0x021A5EE8, row = 0x020E67F0 + 38 * 3 + 28;
    const uint skill = 0x020E6D48 + 5 * 14, passive = 0x020E6D48 + 9 * 14;
    int nativeCalls = 0;
    F.Patches.FUN_0208F028 = _ => nativeCalls++;
    SoldierTrial.Multiplayer = false;
    SoldierTrial.Install(true, true);
    M.Poke<uint>(0x021A5CB0) = 0;
    M.Poke<ushort>(actor + 2) = 0;
    M.Poke<byte>(actor + 0xAE) = 0;
    M.Poke<ushort>(actor + 0x2E) = 5;
    M.Poke<byte>(player + 12) = 3;
    M.Poke<byte>(player + 58) = M.Poke<byte>(row) = 5;
    M.Poke<byte>(player + 59) = 7;
    M.Poke<byte>(row + 1) = 9;
    M.Poke<byte>(skill + 4) = M.Poke<byte>(passive + 4) = 0;
    M.Poke<byte>(skill + 5) = M.Poke<byte>(skill + 6) = M.Poke<byte>(skill + 7) = M.Poke<byte>(skill + 8) = 1;
    M.Poke<byte>(passive + 8) = 3;
    M.Poke<byte>(0x02106059) = 2;
    // One charge per slot so a missed debit is visible even if native spending succeeds.
    byte[] extra = [6, 50, 24, 10, 20];
    for (int i = 0; i < extra.Length; i++)
    {
        M.Poke<byte>(row + 2u + (uint)i) = extra[i];
        uint record = 0x020E6D48u + 14u * extra[i];
        M.Poke<byte>(record + 4) = 0;
        for (uint offset = 5; offset <= 8; offset++) M.Poke<byte>(record + offset) = 1;
    }
    bool Open()
    {
        Keypad.Pressed = Buttons.None;
        SoldierTrialHooks.SwitchPage!(0);
        Keypad.Pressed = Buttons.Right;
        return SoldierTrialHooks.SwitchPage(1);
    }
    Check(!Open() && !SoldierTrial.HasPassive(player, 9), "same job suppresses both kinds");
    M.Poke<byte>(player + 12) = 1;
    Check(SoldierTrial.HasPassive(player, 9), "different job grants passive");
    Check(Open(), "open battle page");
    Check(!SoldierTrialHooks.SwitchPage!(1), "holding right does not flip twice");
    Keypad.Pressed = Buttons.None;
    Check(!SoldierTrialHooks.SwitchPage(1), "release does not flip");
    Keypad.Pressed = Buttons.Left;
    Check(SoldierTrialHooks.SwitchPage(1) && SoldierTrialHooks.BuildList!(0) == 0, "left returns to main job");
    Check(Open(), "reopen battle page");
    M.Poke<byte>(passive + 4) = 1;
    Check(!SoldierTrial.HasPassive(player, 9) && !SoldierTrial.HasPassive(player + 1, 9), "locked passive");
    SoldierTrialHooks.BuildList!(0);
    SoldierTrialHooks.Selected!(actor, 0);
    M.Poke<byte>(actor + 0x32) = 6;
    F.Patches.FUN_0208F028(new RecompContext(Processor.ARM9) { R0 = 5, R14 = 0x0209094D });
    Check(nativeCalls == 1, "separate action must not claim pending skill");
    nativeCalls = 0;
    F.Patches.FUN_0208F028(new RecompContext(Processor.ARM9) { R0 = 5, R14 = 0x0208FBF7 });
    Check(nativeCalls == 0 && M.Peek<byte>(player + 59) == 7, "shared ID spends only subjob use");
    // The vehicle menu copies the skill to +32 and can replace +2E with a weapon.
    void Execute(byte id, uint slot, byte action, byte primary, byte remaining, uint lr)
    {
        M.Poke<byte>(player + 58) = primary;
        M.Poke<byte>(player + 59) = remaining;
        M.Poke<ushort>(actor + 0x2E) = id;
        SoldierTrialHooks.Selected!(actor, slot);
        M.Poke<byte>(actor + 0x2B) = action;
        M.Poke<byte>(actor + 0x32) = id;
        if (action == 5) M.Poke<ushort>(actor + 0x2E) = 3;
        var cost = new RecompContext(Processor.ARM9) { R0 = id, R14 = lr };
        F.Patches.FUN_0208F028(cost);
        Check(cost.R0 == 1 && nativeCalls == 0 && M.Peek<byte>(player + 59) == remaining, $"subjob action {id}");
    }
    Execute(6, 2, 5, 6, 7, 0x0209094D);
    Execute(50, 3, 5, 50, 0, 0x0209094D);
    Execute(24, 4, 10, 1, 0, 0x0209094D);
    Execute(10, 5, 8, 1, 0, 0x0209094D);
    Execute(20, 6, 2, 1, 0, 0x02090A85);
    Check(!Open(), "all subjob charges spent");
    M.Poke<byte>(player + 58) = 5;
    M.Poke<ushort>(actor + 0x2E) = 5;
    Keypad.Pressed = Buttons.None;
    SoldierTrialHooks.Selected(actor, 0);
    F.Patches.FUN_0208F028(new RecompContext(Processor.ARM9) { R0 = 5, R14 = 0x0208FBF7 });
    Check(nativeCalls == 1, "main selection returns to native spending");
    M.Poke<byte>(actor + 0x32) = 5;
    SoldierTrialHooks.Selected(actor, 0);
    F.Patches.FUN_0208F028(new RecompContext(Processor.ARM9) { R0 = 5, R14 = 0x0209094D });
    Check(nativeCalls == 2, "main vehicle skill stays native");
}

TestSkillOwnership();

static void TestPvpMultiRideAndDogSeatSafety()
{
    bool prevEnabled = VehiclePassengerHooks.Enabled;
    bool prevAllowDog = VehicleDogRowHooks.AllowDogVehicle;
    bool prevPvpShared = VehiclePassengerHooks.PvpSharedActive;
    var prevResolver = VehiclePassengerHooks.ResolveArmorAddress;
    sbyte prevPvpFlag = M.Peek<sbyte>(0x021A5C9A);
    sbyte prevSeat0 = M.Peek<sbyte>(0x0219F808);
    try
    {
        // 1. PvP 期间 VehicleDogSeat.Update() 绝不能覆盖 0x0219F808（对手 0 号车位）
        VehiclePassengerHooks.Enabled = false;
        VehicleDogRowHooks.AllowDogVehicle = false;
        M.Poke<sbyte>(0x021A5C9A) = 1;
        M.Poke<sbyte>(0x0219F808) = 15;
        VehicleDogSeat.Update();
        Check(M.Peek<sbyte>(0x0219F808) == 15, "PvP flag protects opponent seat byte 0x0219F808");
        VehiclePassengerHooks.Enabled = VehicleDogRowHooks.AllowDogVehicle = true;
        Check(!VehiclePassengerCombat.TrySetDogVehicle(1) && M.Peek<sbyte>(0x0219F808) == 15,
            "battle dog command cannot write opponent seats");
        const uint unit = 0x021A5EE8, dog = unit + 3 * 0xB0, tank = unit + 4 * 0xB0;
        uint[] fields = [0x0219F7F7, 0x021A0BCC + 7 * 0x70 + 12, dog + 6, dog + 0x48, dog + 0x49,
            unit + 6, unit + 12, tank + 6, tank + 2, tank + 3, unit + 0xB0 + 6, unit + 0x160 + 6];
        byte[] saved = fields.Select(addr => M.Peek<byte>(addr)).ToArray();
        try
        {
            M.Poke<sbyte>(0x021A5C9A) = 0;
            byte[] values = [7, 15, 1, 50, 0, 1, 1, 1, 1, 0, 0, 0];
            for (int i = 0; i < fields.Length; i++) M.Poke<byte>(fields[i]) = values[i];
            VehicleDogSeat.Reset();
            Check(!VehiclePassengerCombat.TrySetDogVehicle(3), "cannot board an undriven vehicle");
            Check(VehiclePassengerCombat.TrySetDogVehicle(1) && VehicleDogSeat.Vehicle == 1 &&
                VehiclePassengerCombat.DogVehicle() == 1, "boarding updates both dog seats");
            // 前两人同车，第三人另一车，狗随第一车。选择器按标签 1..4 遍历。
            const uint objects = 0x021B0000;
            var backup = new Dictionary<uint, byte>();
            void PutByte(uint address, byte value)
            {
                backup.TryAdd(address, M.Peek<byte>(address));
                M.Poke<byte>(address) = value;
            }
            try
            {
                for (uint i = 0; i < 4; i++)
                {
                    uint obj = objects + (i + 1) * 0x120;
                    PutByte(obj + 0x68, 0x21);
                    PutByte(obj + 0x6D, (byte)i);
                    if (i == 3) continue;
                    uint person = unit + i * 0xB0;
                    PutByte(person + 6, 1);
                    PutByte(person + 12, 1);
                    PutByte(person + 0x48, 50);
                    PutByte(tank + i * 0xB0 + 2, (byte)(i == 2 ? 3 : 1));
                    PutByte(tank + i * 0xB0 + 3, 0);
                }
                foreach (int source in new[] { 0, 1, 2 })
                {
                    int mask = BattleCommandBar.MaskProtectionObjects(source, objects);
                    Check(mask == (source == 2 ? 0b11100 : 0b10110), "protect lists only the other vehicle once");
                    for (int i = 0; i < 4; i++)
                        Check(BattleCommandBar.CanProtect(source, i) == (i == (source == 2 ? 0 : 2)),
                            "protect confirm and native cursor use the same visible ally");
                    BattleCommandBar.RestoreProtectionObjects(objects, mask);
                    for (uint tag = 1; tag <= 4; tag++)
                        Check(M.Peek<byte>(objects + tag * 0x120 + 0x68) == 0x21, "restore native target flags");
                }
            }
            finally { foreach (var pair in backup) M.Poke<byte>(pair.Key) = pair.Value; }
            bool phaseHidden = VehiclePassengerCombat.HideDogForPhase();
            try
            {
                Check(phaseHidden && VehiclePassengerCombat.TrySetDogVehicle(-1), "second actor dismounts dog");
                Check(M.Peek<byte>(dog + 6) == 0 && VehiclePassengerCombat.CanCommandDog &&
                    VehiclePassengerCombat.TrySetDogVehicle(1), "same actor can immediately reopen Pochi and board");
                M.Poke<byte>(unit + 12) = 0;
                Check(VehiclePassengerCombat.TrySetDogVehicle(-1) && VehicleDogSeat.Vehicle == -1 &&
                    VehiclePassengerCombat.DogVehicle() == -1, "hidden dog can leave after driver dismounts");
            }
            finally { VehiclePassengerCombat.RestoreDogAfterPhase(phaseHidden); }
            M.Poke<byte>(dog + 6) = 0;
            Check(!VehiclePassengerCombat.CanCommandDog, "inactive dog outside temporary mask stays unavailable");
            M.Poke<byte>(dog + 6) = 1;
            Check(BattleCommandBar.CanProtect(0, 3), "on-foot dog is selectable again");
            const uint petObj = objects + 4 * 0x120, carObj = objects + 5 * 0x120;
            uint oldPool = M.Peek<uint>(0x021A7540);
            backup.Clear();
            try
            {
                M.Poke<uint>(0x021A7540) = objects;
                PutByte(dog, 4);
                PutByte(tank, 5);
                PutByte(unit + 12, 1);
                PutByte(petObj + 0x6D, 3);
                PutByte(carObj + 0x6D, 4);
                const uint model = 0x02201000;
                for (int i = 0; i < 4; i++)
                {
                    PutByte(petObj + 0x38 + (uint)i, (byte)(model >> (8*i)));
                    PutByte(carObj + 0x38 + (uint)i, (byte)((model + 0x1000) >> (8*i)));
                }
                var ctx = new RecompContext(Processor.ARM9) { R0 = model };
                int original = M.Peek<int>(model + 0x54);
                for (int cycle = 0; cycle < 3; cycle++)
                foreach (int destination in new[] { 1, -1 })
                {
                    Check(VehiclePassengerCombat.TrySetDogVehicle(destination), "start dog ride transition");
                    bool visible = false, hidden = false, moved = false;
                    for (int tick = 0; tick < 40 && VehiclePassengerCombat.DogMoving; tick++)
                    {
                        if (VehiclePassengerCombat.HideDogModel()) hidden = true;
                        else
                        {
                            visible = true;
                            VehiclePassengerCombat.DrawRideModel(ctx, c => moved |= M.Peek<int>(c.R0 + 0x54) != original);
                            Check(M.Peek<int>(model + 0x54) == original, "render restores model position");
                        }
                        VehiclePassengerCombat.AdvanceDogRide();
                    }
                    Check(visible && hidden && moved && !VehiclePassengerCombat.DogMoving &&
                        VehiclePassengerCombat.HideDogModel() == (destination >= 0),
                        "dog visual transition ends without native action callbacks");
                    if (destination == 1)
                    {
                        const uint car = model + 0x1000;
                        PutByte(car + 0x54, (byte)(original ^ 1));
                        int carX = M.Peek<int>(car + 0x54);
                        PutByte(unit + 12, 0);
                        int draws = 0;
                        Check(VehiclePassengerCombat.DrawDogOnlyTank(ctx, c =>
                        {
                            draws++;
                            Check(c.R0 == car && M.Peek<int>(car + 0x54) == original, "dog-only tank uses dog lane");
                        }) && draws == 1 && ctx.R0 == model && M.Peek<int>(car + 0x54) == carX,
                            "dog-only tank drawn once without moving driver model");
                        PutByte(unit + 12, 1);
                        Check(!VehiclePassengerCombat.DrawDogOnlyTank(ctx, _ => draws++) && draws == 1,
                            "reboarding removes dog-lane duplicate");
                    }
                }
            }
            finally
            {
                M.Poke<uint>(0x021A7540) = oldPool;
                foreach (var pair in backup) M.Poke<byte>(pair.Key) = pair.Value;
            }
        }
        finally
        {
            for (int i = 0; i < fields.Length; i++) M.Poke<byte>(fields[i]) = saved[i];
            M.Poke<sbyte>(0x021A5C9A) = 1;
            M.Poke<sbyte>(0x0219F808) = 15;
        }
        VehiclePassengerHooks.Enabled = VehicleDogRowHooks.AllowDogVehicle = false;

        // 2. DeduplicatePvpOpponentSeats：合并可共乘车、保留单座摩托独立
        Span<sbyte> assigned1 = [15, 16, 17];
        VehiclePassengerCombat.DeduplicatePvpOpponentSeats([5, 5, 5], assigned1);
        Check(assigned1[0] == 15 && assigned1[1] == 15 && assigned1[2] == 15, "shared opponent tank seats deduplicated");

        Span<sbyte> assigned2 = [15, 16, 17];
        VehiclePassengerCombat.DeduplicatePvpOpponentSeats([5, 0, 5], assigned2);
        Check(assigned2[0] == 15 && assigned2[1] == 16 && assigned2[2] == 15, "motorcycle slot 0 not merged with tank");

        Span<sbyte> assigned3 = [15, 16, -1];
        VehiclePassengerCombat.DeduplicatePvpOpponentSeats([0, 0, -1], assigned3);
        Check(assigned3[0] == 15 && assigned3[1] == 16 && assigned3[2] == -1, "two motorcycles remain separate");

        // 3. PvpSharedActive=true 时即使本地 Enabled=false，也重定向对手 11..13 装甲槽
        const uint oppArmor11 = 0x021A5F30 + 11 * 0xB0;
        const uint oppArmor12 = oppArmor11 + 0xB0;
        const uint oppArmor13 = oppArmor11 + 0x160;
        VehiclePassengerHooks.Enabled = false;
        VehiclePassengerHooks.PvpSharedActive = true;
        VehiclePassengerHooks.ResolveArmorAddress = addr => addr is oppArmor12 or oppArmor13 ? oppArmor11 : addr;
        Check(M.Read16(oppArmor12) == M.Read16(oppArmor11), "opponent armor slot 12 redirects to slot 11 when PvpSharedActive");
        M.Poke<ushort>(oppArmor11) = 4321;
        Check(M.Read16(oppArmor13) == 4321, "opponent armor slot 13 reads slot 11 backing armor");

        // 4. 对手槽位 11..13 的 BattleObject tag != slot + 1 时（例如 tag = 8, 9, 10），仍能正确去重隐藏第 2/3 辆同乘坦克
        const uint poolAddr = 0x021A7540;
        const uint poolBase = 0x021B0000;
        const uint combatants = 0x021A5EE8;
        const uint stride = 0xB0;
        const uint model0 = 0x02201000;
        const uint model1 = 0x02202000;
        const uint model2 = 0x02203000;
        uint prevPool = M.Peek<uint>(poolAddr);
        try
        {
            M.Poke<uint>(poolAddr) = poolBase;
            // 对手人类 7..9：存活且在车上 (+6=1, +0xC=1)
            for (int i = 0; i < 3; i++)
            {
                uint h = combatants + (uint)(7 + i) * stride;
                M.Poke<byte>(h + 6) = 1;
                M.Poke<byte>(h + 0xC) = 1;
            }
            // 对手战车 11..13：共享车辆 15，tag 分别为 8, 9, 10
            uint[] oppModels = [model0, model1, model2];
            byte[] oppTags = [8, 9, 10];
            for (int i = 0; i < 3; i++)
            {
                uint v = combatants + (uint)(11 + i) * stride;
                M.Poke<byte>(v) = oppTags[i];
                M.Poke<short>(v + 2) = 15;
                M.Poke<byte>(v + 6) = 1;
                uint bo = poolBase + (uint)oppTags[i] * 0x120u;
                M.Poke<uint>(bo + 0x68) = 1;
                M.Poke<byte>(bo + 0x6D) = (byte)(11 + i);
                M.Poke<uint>(bo + 0x38) = oppModels[i];
            }
            // 传入原座位 [4,4,4] 让 IsShareableBattleVehicle(15) 识别为可共乘战车
            M.Poke<sbyte>(0x021A5C9A) = 1;
            // 只测试座位读取，不在缺少原版栈和通信环境时执行整段收包函数。
            {
                uint fakeR5 = 0x021C0000;
                M.Poke<sbyte>(fakeR5 + 0x10E) = 4;
                M.Poke<sbyte>(fakeR5 + 0x10F) = 4;
                M.Poke<sbyte>(fakeR5 + 0x110) = 4;
                VehiclePassengerCombat.CaptureOpponentSeats(new RecompContext(Processor.ARM9) { R0 = fakeR5, R14 = 0x020542AFu });
            }
            Check(!VehiclePassengerCombat.ShouldSuppressTankDraw(model0, 7, 11), "opponent representative tank (slot 11) is drawn");
            Check(VehiclePassengerCombat.ShouldSuppressTankDraw(model1, 7, 11), "opponent duplicate tank (slot 12) is suppressed");
            Check(VehiclePassengerCombat.ShouldSuppressTankDraw(model2, 7, 11), "opponent duplicate tank (slot 13) is suppressed");
        }
        finally
        {
            M.Poke<uint>(poolAddr) = prevPool;
            VehiclePassengerCombat.ResetPvpOpponentSeats();
        }
    }
    finally
    {
        VehiclePassengerHooks.Enabled = prevEnabled;
        VehicleDogRowHooks.AllowDogVehicle = prevAllowDog;
        VehiclePassengerHooks.PvpSharedActive = prevPvpShared;
        VehiclePassengerHooks.ResolveArmorAddress = prevResolver;
        M.Poke<sbyte>(0x021A5C9A) = prevPvpFlag;
        M.Poke<sbyte>(0x0219F808) = prevSeat0;
    }
}

TestPvpMultiRideAndDogSeatSafety();

static void TestSharedVehiclePose()
{
    const uint start = 0x021A5EE8, stride = 0xB0, tank = start + 4 * stride;
    var saved = Enumerable.Range(0, (int)(7 * stride)).Select(i => M.Peek<byte>(start + (uint)i)).ToArray();
    const uint pool = 0x021B0000, first = 0x02201000, second = first + 0x1000;
    var words = new Dictionary<uint, uint>();
    void Write(uint address, uint value)
    {
        words.TryAdd(address, M.Peek<uint>(address));
        M.Poke<uint>(address) = value;
    }
    bool enabled = VehiclePassengerHooks.Enabled;
    byte mode = M.Peek<byte>(0x021A5C9A);
    try
    {
        VehiclePassengerCombat.ResetTransfers();
        VehiclePassengerHooks.Enabled = true;
        M.Poke<byte>(0x021A5C9A) = 0;
        for (uint i = 0; i < 3; i++)
        {
            M.Poke<byte>(start + i * stride + 6) = 1;
            M.Poke<byte>(start + i * stride + 12) = 1;
            M.Poke<byte>(tank + i * stride + 6) = 1;
            M.Poke<byte>(tank + i * stride + 13) = 1;
            M.Poke<short>(tank + i * stride + 2) = 4;
            M.Poke<ushort>(tank + i * stride + 0x48) = (ushort)(i == 0 ? 120 : 250);
        }
        Write(0x021A7540, pool);
        for (uint i = 0; i < 3; i++)
        {
            uint obj = pool + (5+i)*0x120;
            M.Poke<byte>(tank + i * stride) = (byte)(5+i);
            Write(obj + 0x6C, (4+i) << 8);
            Write(obj + 0x38, first + i*0x1000);
            Write(obj + 0xF0, 0);
            Write(first + i*0x1000 + 0x58, 100 + i);
        }
        var ctx = new RecompContext(Processor.ARM9) { R0 = first };
        VehiclePassengerCombat.DrawSharedEffects(ctx, _ =>
            Check(M.Peek<uint>(second + 0x58) == 100, "shared effects use representative lane"));
        Check(M.Peek<uint>(second + 0x58) == 101, "shared effects restore hidden tank lane");
        for (uint rider = 1; rider <= 2; rider++)
        {
            uint obj = pool + (5 + rider) * 0x120;
            uint matrix = first + rider * 0x1000 + 0x30;
            Check(VehiclePassengerCombat.SharedMuzzleModel(obj, matrix - 0x30) == first,
                "shared tank muzzle lookup uses visible model");
            foreach (uint caller in new uint[] { 0x0209CE33, 0x0209D83F, 0x020A2553, 0x020C5D1D })
                Check(VehiclePassengerCombat.SharedEffectMatrix(obj, caller, matrix) == first + 0x30,
                    "rider weapon effects originate at visible tank");
            Check(VehiclePassengerCombat.SharedEffectMatrix(obj, 0x02098AF5, matrix) == matrix &&
                VehiclePassengerCombat.SharedEffectMatrix(obj, 0x0209CD23, matrix + 8) == matrix + 8,
                "keep action and special model matrices independent");
        }
        M.Poke<byte>(start + 12) = 0;
        Check(VehiclePassengerCombat.SharedEffectMatrix(pool + 7 * 0x120, 0x0209CD23, first + 0x2030) == second + 0x30,
            "effect follows next driver after first rider dismounts");
        M.Poke<short>(tank + 2 * stride + 2) = 3;
        Check(VehiclePassengerCombat.SharedEffectMatrix(pool + 7 * 0x120, 0x0209CD23, first + 0x2030) == first + 0x2030,
            "separate tank keeps its own firing lane");
    }
    finally
    {
        VehiclePassengerCombat.ResetTransfers();
        VehiclePassengerHooks.Enabled = enabled;
        M.Poke<byte>(0x021A5C9A) = mode;
        foreach (var pair in words) M.Poke<uint>(pair.Key) = pair.Value;
        for (int i = 0; i < saved.Length; i++) M.Poke<byte>(start + (uint)i) = saved[i];
    }
}
TestSharedVehiclePose();
TestBattleEffects();
Console.WriteLine("Experimental features: ALL PASS");

static void TestBattleEffects()
{
    const uint visual = 0x02140000, action = visual + 0x100, sprite = visual + 0x200, table = visual + 0x400;
    const uint original = table + 8, replacement = original + 132;
    M.Poke<byte>(visual + 0x6D) = 0;
    M.Poke<uint>(visual + 0x84) = action;
    M.Poke<uint>(visual + 0x38) = sprite;
    M.Poke<uint>(sprite + 0xA8) = table;
    M.Poke<ushort>(table) = 2;
    M.Poke<byte>(original) = 33;
    M.Poke<byte>(original + 1) = M.Poke<byte>(original + 3) = 0;
    M.Poke<uint>(original + 4) = 0x01040003;
    M.Poke<byte>(replacement) = 11;
    M.Poke<byte>(replacement + 1) = 0;
    M.Poke<ushort>(replacement + 4) = 42;
    M.Poke<byte>(action) = 5;
    M.Poke<byte>(action + 6) = 1;
    M.Poke<ushort>(action + 2) = 7;
    M.Poke<ushort>(0x021A5EE8 + 2) = 0;
    M.Poke<byte>(0x021A5EE8 + 0xAE) = 0;
    M.Poke<byte>(0x021A0BCC + 12) = 0;
    SoldierTrial.Multiplayer = false;
    BattleEffects.Clear();
    if (Environment.GetEnvironmentVariable("MMFX_SAMPLE") is string path)
    {
        using var file = File.OpenRead(path);
        BattleEffects.Add(file);
        SoldierTrial.ResolveMotion(visual, 33);
        Check(BattleEffects.NextFrame(true).ContainsAnyExcept((byte)0), "editor sample visible");
        for (int i = 1; i < 48; i++) Check(!BattleEffects.NextFrame(true).IsEmpty, "sample duration");
        Check(BattleEffects.NextFrame(true).IsEmpty, "sample ends");
        BattleEffects.Clear();
    }
    using var zipped = new MemoryStream();
    var pixels = new byte[BattleEffects.FrameBytes];
    pixels[3] = 123;
    using (var gzip = new System.IO.Compression.GZipStream(zipped, System.IO.Compression.CompressionMode.Compress, true))
        gzip.Write(pixels);
    var pack = new BattleEffects.Pack(1, [new(0, 7, 33)], 1, 2, 1, zipped.ToArray(), 11);
    using var json = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pack));
    BattleEffects.Add(json);
    BattleEffects.Trigger(1, 7, 33);
    BattleEffects.Trigger(0, 8, 33);
    SoldierTrial.ResolveMotion(visual, 34);
    Check(BattleEffects.NextFrame(true).IsEmpty && BattleEffects.NextFrame(true).IsEmpty, "actor, skill and motion filters");
    Check(SoldierTrial.ResolveMotion(visual, 33) == 33, "native motion ID preserved");
    Check(BattleEffects.NextFrame(true).IsEmpty, "effect delay");
    Check(BattleEffects.NextFrame(true)[3] == 123 && BattleEffects.NextFrame(true)[3] == 123, "effect playback");
    Check(BattleEffects.NextFrame(true).IsEmpty, "effect ended");
    BattleEffects.Trigger(0, 7, 33);
    BattleEffects.NextFrame(false);
    Check(BattleEffects.NextFrame(true).IsEmpty && BattleEffects.NextFrame(true).IsEmpty, "battle exit");
    BattleEffects.Clear();
}

static void TestCrashReporter()
{
    // 1. SanitizeText redacts Windows & Unix user paths.
    string redacted = CrashReporter.SanitizeText(
        @"err C:\Users\Alice\AppData\mm3.log and /home/bob/.config and /Users/carol/logs");
    Check(!redacted.Contains("Alice", StringComparison.OrdinalIgnoreCase), "windows username redacted");
    Check(!redacted.Contains("bob", StringComparison.OrdinalIgnoreCase), "linux username redacted");
    Check(!redacted.Contains("carol", StringComparison.OrdinalIgnoreCase), "macos username redacted");
    Check(redacted.Contains("<USER>", StringComparison.Ordinal), "placeholder inserted");

    string tempDir = Path.Combine(Path.GetTempPath(), $"mm3_crash_test_{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(tempDir);

        // 2. WriteActiveSentinel -> ConsumePreviousSentinel once -> second call returns null.
        string primaryLog = Path.Combine(tempDir, "mm3_test.log");
        File.WriteAllText(primaryLog, @"started at C:\Users\SecretPlayer\MM3\mm3.exe\nboom");
        string secondaryLog = Path.Combine(tempDir, "flight_recorder.log");
        File.WriteAllText(secondaryLog, "T frame=123");
        string dumpPath = Path.Combine(tempDir, CrashReporter.CrashesDirName, "pending_test_1.dmp");
        Directory.CreateDirectory(Path.GetDirectoryName(dumpPath)!);
        File.WriteAllBytes(dumpPath, [0x4D, 0x44, 0x4D, 0x50, 0x01, 0x02]);

        CrashReporter.WriteActiveSentinel(tempDir, new SessionSentinel
        {
            SessionId = "test_1",
            Pid = 1234,
            Platform = "windows",
            AppVersion = "2.0.0",
            StartedAtUtc = DateTimeOffset.UtcNow,
            LogPath = primaryLog,
            SecondaryLogPath = secondaryLog,
            DumpPath = dumpPath,
        });
        CrashReporter.MarkFatal(tempDir, "TEST: simulated crash");

        SessionSentinel? consumed = CrashReporter.ConsumePreviousSentinel(tempDir);
        Check(consumed is not null && consumed.SessionId == "test_1" && consumed.FatalRecorded, "sentinel consumed with fatal flag");
        Check(CrashReporter.ConsumePreviousSentinel(tempDir) is null, "second consume returns null");

        // 3. PackageCrashBundle produces valid zip with summary, sanitized logs, native trace, and crash.dmp.
        CrashReportBundle bundle = CrashReporter.PackageCrashBundle(
            tempDir,
            consumed!,
            nativeTraceText: "SIGSEGV at /home/alice/libmm3_ui.so");
        Check(File.Exists(bundle.ZipPath), "crash zip created");
        Check(bundle.HasDumpOrTrace, "bundle reports dump/trace");
        Check(!File.Exists(dumpPath), "temp pending dump deleted after packaging");

        using (var zip = System.IO.Compression.ZipFile.OpenRead(bundle.ZipPath))
        {
            Check(zip.GetEntry("crash_summary.json") is not null, "summary json present");
            Check(zip.GetEntry("mm3_test.log") is not null, "primary log present");
            Check(zip.GetEntry("flight_recorder.log") is not null, "secondary log present");
            Check(zip.GetEntry("native_trace.txt") is not null, "native trace present");
            Check(zip.GetEntry("crash.dmp") is not null, "minidump present");

            using var logReader = new StreamReader(zip.GetEntry("mm3_test.log")!.Open());
            string zipLog = logReader.ReadToEnd();
            Check(!zipLog.Contains("SecretPlayer", StringComparison.OrdinalIgnoreCase), "zip log redacted");

            using var traceReader = new StreamReader(zip.GetEntry("native_trace.txt")!.Open());
            string zipTrace = traceReader.ReadToEnd();
            Check(!zipTrace.Contains("alice", StringComparison.OrdinalIgnoreCase), "zip trace redacted");
        }

        // 4. Retention cap keeps at most MaxRetainedCrashBundles zips.
        for (int i = 2; i <= CrashReporter.MaxRetainedCrashBundles + 2; i++)
        {
            var s = new SessionSentinel
            {
                SessionId = $"test_{i}",
                Pid = 1000 + i,
                Platform = "windows",
                AppVersion = "2.0.0",
                StartedAtUtc = DateTimeOffset.UtcNow,
                LogPath = primaryLog,
            };
            CrashReporter.PackageCrashBundle(tempDir, s);
            Thread.Sleep(20);
        }
        int zipCount = Directory.GetFiles(Path.Combine(tempDir, CrashReporter.CrashesDirName), "mm3_crash_*.zip").Length;
        Check(zipCount <= CrashReporter.MaxRetainedCrashBundles, $"retention cap respected ({zipCount})");
    }
    finally
    {
        try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
}

static void TestRoguelikeStarterProfiles()
{
    Check(RogueStarterProfiles.Mm3Jobs.Count == 6, "MM3 job count is 6");
    Check(RogueStarterProfiles.Mm2rPresets.Count == 6, "MM2R preset count is 6");
    Check(RogueStarterProfiles.All.Count == 12, "Total starter profile count is 12");
    Check(RogueStarterProfiles.All.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() == 12, "Profile IDs unique");
    Check(RogueStarterProfiles.Find("non_existent_id").Id == "mm3_hunter", "Find unknown falls back to mm3_hunter");

    // 合成 4 MiB RAM 并验证每个 MM3 职业与 MM2R 预设的直写逻辑
    const int ramBase = 0x02000000;
    const int partyOff = 0x0219F7F4 - ramBase;
    const int humanBaseOff = 0x021A0BCC - ramBase;
    const int statOff = 0x1A;

    foreach (var prof in RogueStarterProfiles.All)
    {
        byte[] ram = new byte[0x400000];
        ram[partyOff] = 0; // lead record = 0
        ram[partyOff + 1] = 0xFF;
        ram[partyOff + 2] = 0xFF;
        ram[partyOff + 3] = 0xFF;
        BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(humanBaseOff + 0x10, 2), 1);

        RoguelikeOriginalNative.InitializeRunStartInRam(ram, 15, prof);
        Check(ram[humanBaseOff + 0x0C] == (byte)prof.ClassId, $"{prof.Id} classId written");
        Check(BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(humanBaseOff + 0x10, 2)) == 15, $"{prof.Id} level written");
        int maxHp = BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(humanBaseOff + statOff, 2));
        int hp = BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan(humanBaseOff + 0x18, 2));
        Check(maxHp > 50 && hp == maxHp, $"{prof.Id} hp filled ({hp}/{maxHp})");

        if (prof.SourceGame == "MM2R" && prof.StatMods != null)
        {
            var baseProf = RogueStarterProfiles.Mm3Jobs.First(j => j.ClassId == prof.ClassId);
            byte[] baseRam = new byte[0x400000];
            baseRam[partyOff] = 0;
            baseRam[partyOff + 1] = 0xFF;
            baseRam[partyOff + 2] = 0xFF;
            baseRam[partyOff + 3] = 0xFF;
            RoguelikeOriginalNative.InitializeRunStartInRam(baseRam, 15, baseProf);
            int baseMaxHp = BinaryPrimitives.ReadUInt16LittleEndian(baseRam.AsSpan(humanBaseOff + statOff, 2));
            Check(maxHp == baseMaxHp + prof.StatMods.Hp, $"{prof.Id} HP StatMod applied ({maxHp} vs {baseMaxHp}+{prof.StatMods.Hp})");
            Check(!RoguelikeOriginalNative.IsCharacterPackInstalled("__missing_mm2r_pack__"), "missing pack returns false safely");
        }
    }

    // 验证存档快照往返保留 StarterProfileId
    var state = new RoguelikeRunState();
    state.SetDifficulty("coldblood");
    state.SetStarterProfile("mm2r_mechanic");
    var snap = state.ExportSaveSnapshot(new RogueOriginalSnapshot(), RogueRunPhase.StarterSelect, false, "");
    Check(snap.StarterProfileId == "mm2r_mechanic", "save snapshot stores StarterProfileId");

    var restored = new RoguelikeRunState();
    restored.ImportSaveSnapshot(snap);
    Check(restored.StarterProfileId == "mm2r_mechanic", "import restores StarterProfileId");
    Check(restored.CurrentStarterProfile.SourceGame == "MM2R", "restored profile is MM2R");

    // 验证开局 HTML 包含全部 12 个 orig_set_job 命令
    var sb = new System.Text.StringBuilder();
    RoguelikeHtml.AppendStarterDeck(sb, restored);
    string html = sb.ToString();
    foreach (var prof in RogueStarterProfiles.All)
        Check(html.Contains($"orig_set_job:{prof.Id}", StringComparison.Ordinal), $"HTML contains {prof.Id}");
    Check(html.Contains("mm2r.nds", StringComparison.Ordinal) || html.Contains("mm2r_mechanic.mmchar", StringComparison.Ordinal), "HTML displays MM2R ROM or pack hint");

    // 验证 Mm2rRomAssetProvider 缺失文件安全降级 + 可选实测真实 mm2r.nds
    var missing = Mm2rRomAssetProvider.ProbePath(Path.Combine(Path.GetTempPath(), "__no_such_mm2r__.nds"));
    Check(!missing.Available, "missing mm2r.nds returns Available=false");
    Check(!Mm2rRomAssetProvider.TryReadCharChunk(1, out _), "TryReadCharChunk returns false when unavailable");

    if (Environment.GetEnvironmentVariable("MM2R_ROM_TEST_PATH") is string realMm2r && File.Exists(realMm2r))
    {
        var live = Mm2rRomAssetProvider.ProbePath(realMm2r);
        Check(live.Available, "live mm2r.nds mounted");
        Check(live.CharMembers == 456, $"live CharMembers ({live.CharMembers})");
        Check(live.TankMembers == 138, $"live TankMembers ({live.TankMembers})");
        Check(live.BattlePcDirs == 31, $"live BattlePcDirs ({live.BattlePcDirs})");
        Check(live.BattleEnemyDirs == 204, $"live BattleEnemyDirs ({live.BattleEnemyDirs})");
        Check(Mm2rRomAssetProvider.TryReadCharChunk(295, out byte[] ch295) && ch295.Length == 5472
              && ch295[0] == (byte)'C' && ch295[1] == (byte)'H' && ch295[2] == (byte)'N' && ch295[3] == (byte)'K',
              "live Char[295] CHNK read verified");
        Console.WriteLine($"LIVE_MM2R_ROM OK: {live.Status}");

        if (Environment.GetEnvironmentVariable("MM3_ROM_TEST_PATH") is string realMm3 && File.Exists(realMm3))
        {
            byte[] mm3Bytes = File.ReadAllBytes(realMm3);
            byte[] patched = Mm2rRomAssetProvider.ApplyCharPatchesFromMm2r(
                mm3Bytes, [(343, 295)], out int applied, out string injNote);
            Check(applied == 1, $"dual-ROM PC00 inject applied={applied} ({injNote})");
            Check(!ReferenceEquals(patched, mm3Bytes), "original mm3Bytes not mutated in place");

            string tmpNds = Path.Combine(Path.GetTempPath(), $"mm3_mm2r_pc00_{Guid.NewGuid():N}.nds");
            try
            {
                File.WriteAllBytes(tmpNds, patched);
                Mm2rRomAssetProvider.ProbePath(tmpNds);
                Check(Mm2rRomAssetProvider.TryReadCharChunk(343, out byte[] readBack343), "read back patched PC00 Char[343]");
                Check(readBack343.AsSpan().SequenceEqual(ch295), "patched PC00 Char[343] matches mm2r Char[295] byte-for-byte");
                Check(Mm2rRomAssetProvider.TryReadCharChunk(2, out byte[] untouched2) && untouched2.Length == 5472,
                    "untouched Char[2] intact");
                Console.WriteLine($"DUAL_ROM_PC00_INJECT OK: {injNote}");

                // 测试战斗内 Battle/PC/BPC00 扩容注入（MM2R 22 项 > MM3 原尺寸）
                Mm2rRomAssetProvider.ProbePath(realMm2r);
                byte[] bpcPatched = Mm2rRomAssetProvider.ApplyBattlePcPatchFromMm2r(
                    patched, "BPC00", "BPC00", 22, out int bpcApplied, out string bpcNote);
                Check(bpcApplied == 22, $"dual-ROM BPC00 inject applied={bpcApplied} ({bpcNote})");
                Check(Mm2rRomAssetProvider.TryReadPakMember("Battle/PC/BPC00/pack_data.pak", 0, out byte[] mm2rBpc0), "read mm2r BPC00[0]");
                File.WriteAllBytes(tmpNds, bpcPatched);
                Mm2rRomAssetProvider.ProbePath(tmpNds);
                Check(Mm2rRomAssetProvider.TryReadPakMember("Battle/PC/BPC00/pack_data.pak", 0, out byte[] patchedBpc0), "read patched BPC00[0]");
                Check(patchedBpc0.AsSpan().SequenceEqual(mm2rBpc0), "patched BPC00[0] matches mm2r BPC00[0] byte-for-byte");
                Console.WriteLine($"DUAL_ROM_BPC00_INJECT OK: {bpcNote}");
            }
            finally
            {
                try { File.Delete(tmpNds); } catch { }
            }
        }
    }
    Mm2rRomAssetProvider.ResetCache();
}
