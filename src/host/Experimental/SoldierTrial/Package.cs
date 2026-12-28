using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LibRecomp;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private sealed record Manifest(int Version, string Rom, string[] Hashes);
    private sealed record Package(byte[] Save, NativeRecord?[] Slots);
    private static readonly string[] Files = ["original.sav", "subjobs-1.json", "subjobs-2.json", "subjobs-3.json"];
    private static string Raw => Game.GetSavePath("mm3");
    private static string Bundle => Path.ChangeExtension(Raw, ".mm3save");
    private static readonly object PackageLock = new();
    private static bool protectPackage;
    private static NativeRecord?[] records = new NativeRecord?[3];
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static Package Decode(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        byte[] Read(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"缺少 {name}");
            if (entry.Length > 65536) throw new InvalidDataException($"{name} 过大");
            using var input = entry.Open();
            var result = new byte[entry.Length];
            input.ReadExactly(result);
            if (input.ReadByte() >= 0) throw new InvalidDataException(name);
            return result;
        }
        if (zip.Entries.Count != 5 || JsonSerializer.Deserialize<Manifest>(Read("manifest.json")) is not
            { Version: 1, Rom: RomVersions.ChineseMerged, Hashes.Length: 4 } manifest)
            throw new InvalidDataException("不支持的存档包版本或 ROM");
        var parts = Files.Select(Read).ToArray();
        if (parts[0].Length != 65536 || !parts.Select(Digest).SequenceEqual(manifest.Hashes))
            throw new InvalidDataException("存档包校验失败");
        var slots = new NativeRecord?[3];
        for (int i = 0; i < 3; i++)
        {
            var slot = slots[i] = JsonSerializer.Deserialize<NativeRecord>(parts[i+1]);
            if (slot == null) continue;
            if (slot.Slot != i || slot.Fingerprint?.Length != 64) throw new InvalidDataException("槽位无效");
            if (slot.Modules?.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value == null || p.Value.Version < 1 ||
                p.Value.Data.ValueKind == JsonValueKind.Undefined) == true) throw new InvalidDataException("模块数据无效");
            DecodeProgress(slot.Version, slot.Data);
        }
        return new(parts[0], slots);
    }

    private static byte[] Encode(byte[] save, NativeRecord?[] slots)
    {
        byte[][] parts = [save, .. slots.Select(s => JsonSerializer.SerializeToUtf8Bytes(s))];
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Add(string name, byte[] bytes)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(bytes);
            }
            Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, RomVersions.ChineseMerged, parts.Select(Digest).ToArray())));
            for (int i = 0; i < Files.Length; i++) Add(Files[i], parts[i]);
        }
        var result = output.ToArray();
        Decode(result);
        return result;
    }

    private static byte[] ReadPackage(string path)
    {
        if (new FileInfo(path).Length > 524288) throw new InvalidDataException("存档包过大");
        return File.ReadAllBytes(path);
    }

    internal static void PreparePackage()
    {
        lock (PackageLock)
        {
            protectPackage = false;
            records = new NativeRecord?[3];
            try
            {
                if (File.Exists(Bundle))
                {
                    var package = Decode(ReadPackage(Bundle));
                    records = package.Slots;
                    if (File.Exists(Bundle + ".pending") && File.Exists(Raw))
                    {
                        notices.Enqueue(("存档未同步", "上次封包中断，优先读取原版进度。请在记忆中心重新保存。"));
                        return;
                    }
                    if (!File.Exists(Raw) || !File.ReadAllBytes(Raw).SequenceEqual(package.Save))
                        BackedUpFile.Write(Raw, package.Save);
                    return;
                }
                for (uint i = 0; i < 3; i++)
                    if (BackedUpFile.TryRead(RecordPath(i), b => JsonSerializer.Deserialize<NativeRecord>(b), out var old)
                        && old?.Slot == i)
                    {
                        DecodeProgress(old.Version, old.Data);
                        records[i] = old;
                    }
            }
            catch (Exception ex)
            {
                protectPackage = File.Exists(Bundle);
                notices.Enqueue(("完整存档读取失败，使用原版存档", ex.Message));
            }
        }
    }

    private static Package FromOriginal(string path)
    {
        if (new FileInfo(path).Length is <= 0 or > 131072) throw new InvalidDataException("原版存档大小无效");
        var original = File.ReadAllBytes(path);
        var save = new byte[65536];
        Array.Fill(save, (byte)0xFF);
        original.AsSpan(0, Math.Min(save.Length, original.Length)).CopyTo(save);
        return new(save, new NativeRecord?[3]);
    }

    internal static bool ImportSave(string path, out string message)
    {
        lock (PackageLock)
        try
        {
            bool packed = path.EndsWith(".mm3save", StringComparison.OrdinalIgnoreCase);
            if (!packed && !path.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("请选择 .sav 或 .mm3save");
            if (Game.GetValidatedRomHash("mm3") == RomVersions.ChineseBase)
            {
                if (packed) throw new InvalidDataException("完整存档仅支持合并中文版");
                return Game.ImportSave(path, "mm3", out message);
            }
            var package = packed ? Decode(ReadPackage(path)) : FromOriginal(path);
            var bytes = Encode(package.Save, package.Slots);
            // Validate the entire input before updating either live file.
            var previous = File.Exists(Bundle) ? File.ReadAllBytes(Bundle) : null;
            BackedUpFile.Write(Bundle, bytes);
            try { Game.ApplySave(package.Save, "mm3"); }
            catch
            {
                if (previous == null) File.Delete(Bundle);
                else BackedUpFile.Write(Bundle, previous);
                throw;
            }
            records = package.Slots;
            File.Delete(Bundle + ".pending");
            protectPackage = false;
            message = Bundle;
            return true;
        }
        catch (Exception ex) { message = ex.Message; return false; }
    }

    internal static bool ExportSave(string path, out string message)
    {
        if (path.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)) return Game.ExportSave(path, "mm3", out message);
        if (!path.EndsWith(".mm3save", StringComparison.OrdinalIgnoreCase))
        {
            message = "请使用 .mm3save 或 .sav 扩展名";
            return false;
        }
        lock (PackageLock)
        try
        {
            if (Game.GetValidatedRomHash("mm3") == RomVersions.ChineseBase) throw new InvalidDataException("完整存档仅支持合并中文版");
            if (File.Exists(Bundle + ".pending")) throw new InvalidDataException("完整存档尚未同步，请在记忆中心重新保存");
            if (!File.Exists(Bundle)) PreparePackage();
            var bytes = File.Exists(Bundle) ? ReadPackage(Bundle) : Encode(FromOriginal(Raw).Save, records);
            Decode(bytes);
            BackedUpFile.Write(path, bytes);
            message = path;
            return true;
        }
        catch (Exception ex) { message = ex.Message; return false; }
    }
}
