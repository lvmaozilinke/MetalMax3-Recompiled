using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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

// 在独立进程内使用合成菜单和显存，避免接触玩家的 ROM 和存档。
static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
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

TestRomCache();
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
        SaveExtensions.Restore(snapshot, [1, 2, 3]);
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
    Check(Unsafe.SizeOf<UiBridge.Mm3UiSettings>() == 716 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleActionGap)) == 656 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleMessageSpeed)) == 660 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleAnimationSpeed)) == 664 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.BattleSettlement)) == 668 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.Subjobs)) == 672 &&
        System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.SubjobDedup)) == 676,
        "UI settings struct size matches the native layout");

    // 默认值：HP 覆盖关闭、伤害倍率 ×1。
    var defaults = new HostSettings();
    Check(defaults.EnemyHpOverride == 0, "enemy HP override defaults to off");
    Check(defaults.EnemyDamageMultiplier == 1, "enemy damage multiplier defaults to x1");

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

    Check(System.Runtime.InteropServices.Marshal.OffsetOf<UiBridge.Mm3UiSettings>(nameof(UiBridge.Mm3UiSettings.EnemyHpPct)) == 688, "enemy settings offset");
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
Console.WriteLine("Experimental features: ALL PASS");
