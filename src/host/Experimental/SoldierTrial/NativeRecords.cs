using System.Security.Cryptography;
using System.Text.Json;
using LibRecomp;
using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private sealed record NativeRecord(int Version, uint Slot, string Fingerprint, JsonElement Data,
        Dictionary<string, SaveExtensions.Part>? Modules = null);
    private static string RecordPath(uint slot) => Game.GetSavePath("mm3") + $".subjobs-{slot + 1}.json";

    private static string? Fingerprint(uint state)
    {
        uint buffer = M.Peek<uint>(state + 4);
        if (buffer < 0x02000000 || buffer > 0x023FD800 || M.Peek<uint>(state + 12) != 0x2800 ||
            M.Peek<uint>(buffer) != 0x4D4D3038 || M.Peek<uint>(state + 20) != 0) return null;
        var bytes = new byte[0x2800];
        for (uint i = 0; i < bytes.Length; i++) bytes[i] = M.Peek<byte>(buffer + i);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void SaveRecord(uint state, uint slot)
    {
        if (slot >= 3 || Fingerprint(state) is not string fingerprint) return;
        CommitRecord(slot, fingerprint, Game.FlushSave);
    }

    internal static void CommitRecord(uint slot, string fingerprint, Func<bool> flush)
    {
        lock (PackageLock)
        try
        {
            if (protectPackage) throw new InvalidDataException("现有完整包无法解析，已保护原文件。请先备份或导入兼容存档。");
            Directory.CreateDirectory(Path.GetDirectoryName(Raw)!);
            File.WriteAllText(Bundle + ".pending", fingerprint);
            if (!flush()) throw new IOException("未载入电池存档");
            var next = (NativeRecord?[])records.Clone();
            if (installed && Growth) next[slot] = new(1, slot, fingerprint, CaptureProgress());
            else if (next[slot] is { } previous) next[slot] = previous with { Fingerprint = fingerprint };
            var modules = RecordExtensions.Capture(records[slot]?.Modules);
            if (modules is { Count: > 0 })
            {
                var record = next[slot] ?? new NativeRecord(1, slot, fingerprint, EmptyProgress());
                next[slot] = record with { Modules = modules };
            }
            records = next;
            BackedUpFile.Write(Bundle, Encode(File.ReadAllBytes(Raw), next));
            File.Delete(Bundle + ".pending");
        }
        catch (Exception ex) { notices.Enqueue(("完整存档保存失败", ex.Message)); }
    }

    // 标题摘要只读，不能调用 Restore 改变当前角色的扩展状态。
    internal static SaveExtensions.Part? PreviewModule(uint slot, string key)
    {
        if (slot >= 3) return null;
        NativeRecord? record;
        lock (PackageLock) record = records[slot];
        if (record?.Modules?.GetValueOrDefault(key) is not { } part) return null;
        var save = Game.CurrentSave;
        int offset = 0x800 + (int)slot * 0x2800;
        if (save.Length < offset + 0x2800) return null;
        var fingerprint = Convert.ToHexString(SHA256.HashData(save.Slice(offset, 0x2800)));
        return record.Fingerprint == fingerprint ? part : null;
    }

    private static void LoadRecord(uint state, uint slot)
    {
        if (slot >= 3 || M.Peek<uint>(state + 20) != 0) return;
        NativeRecord? record;
        lock (PackageLock) record = records[slot];
        if (record?.Fingerprint != Fingerprint(state)) record = null;
        RecordExtensions.Restore(record?.Modules);
        if (!installed || !Growth) return;
        Array.Clear(pending);
        Array.Clear(playing);
        CloseManager();
        fieldPage = battleSubPage = false;
        fieldUse = null;
        ResetGrowth();
        staged = null;
        if (record == null) return;
        ReadProgress(record.Version, record.Data);
        ApplySnapshot();
    }

    private static bool recordsInstalled;
    internal static void InstallNativeRecords()
    {
        if (recordsInstalled) return;
        recordsInstalled = true;
        // Only the final successful write, after both EEPROM copies and the merged-ROM extension.
        var write = Funcs.Patches.FUN_020D8C5C;
        Funcs.Patches.FUN_020D8C5C = ctx =>
        {
            uint state = ctx.R0, slot = ctx.R1;
            bool saving = Fresh && !Multiplayer && ctx.R14 == 0x020D9A81;
            write(ctx);
            if (saving && Fresh) SaveRecord(state, slot);
        };
        // 02054992 and 02054EAE also unpack records for administrative operations.
        // Ignore those and slot previews. Only resume a played record.
        var read = Funcs.Patches.FUN_020D8B2C;
        Funcs.Patches.FUN_020D8B2C = ctx =>
        {
            uint state = ctx.R0, slot = ctx.R1;
            bool loading = Fresh && !Multiplayer && ctx.R14 is 0x02053245 or 0x020D9779;
            read(ctx);
            if (loading && Fresh) LoadRecord(state, slot);
        };
    }
}
