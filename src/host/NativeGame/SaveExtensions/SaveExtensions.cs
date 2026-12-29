using System.Security.Cryptography;
using System.Text.Json;

namespace MetalMax3;

/// <summary>宿主即时槽的配对数据。只在启动模拟线程前恢复，在自由行动快照保存时捕获。</summary>
internal static class SaveExtensions
{
    internal sealed record Part(int Version, JsonElement Data);
    private sealed record Document(int Schema,string Rom,string Snapshot,Dictionary<string,Part> Modules);
    private sealed record Handler(int Version,Func<JsonElement> Capture,Action Reset,Action<int,JsonElement> Restore);
    private static readonly Dictionary<string,Handler> handlers=new();
    private static Dictionary<string,Part> retained=new();
    private static string? rom;
    private static string? failure;
    private const string LegacyKey="dev.skills";
    private static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
    private static string Meta(string path)=>path+".extensions.json";

    internal static void Begin(string? romHash)
    {
        handlers.Clear();
        retained=new();
        rom=romHash;
        failure=null;
    }

    // Restore 接收旧版号，模块自行迁移；未安装的模块由宿主原样带到下一次保存。
    internal static void Register(string id,int version,Func<JsonElement> capture,Action reset,Action<int,JsonElement> restore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfLessThan(version,1);
        handlers.Add(id,new(version,capture,reset,restore));
    }

    private sealed class SnapshotMismatch() : IOException("扩展与快照摘要不匹配");

    private static Document Read(ReadOnlySpan<byte> bytes,string hash)
    {
        var doc=JsonSerializer.Deserialize<Document>(bytes);
        if(doc==null || doc.Schema!=1 || doc.Rom!=rom || string.IsNullOrEmpty(doc.Snapshot) || doc.Modules==null ||
           doc.Modules.Any(p=>string.IsNullOrWhiteSpace(p.Key) || p.Value==null || p.Value.Version<1 || p.Value.Data.ValueKind==JsonValueKind.Undefined))
            throw new InvalidDataException("扩展版本、ROM 或快照不匹配");
        if(doc.Snapshot!=hash) throw new SnapshotMismatch();
        return doc;
    }

    internal static void Restore(string? path,byte[]? state)
    {
        foreach(var h in handlers.Values) h.Reset();
        if(state==null) return;
        try
        {
            var raw=LibRecomp.Savestate.Unpack(state,out var embedded);
            var hash=Hash(raw);
            retained=!embedded.IsEmpty ? Read(embedded,hash).Modules :
                path!=null ? ReadLegacy(path,hash) : new();
            foreach(var (key,part) in retained)
            {
                if(!handlers.TryGetValue(key,out var h)) { GameLogger.Info("SAVE-EXT","保留未启用模块 "+key); continue; }
                if(part.Version>h.Version) throw new InvalidDataException("模块版本过高 "+key);
                h.Restore(part.Version,part.Data);
            }
        }
        catch(Exception ex)
        {
            foreach(var h in handlers.Values) h.Reset();
            failure="扩展读取失败，已阻止覆盖。请检查 "+path+" 或加载备份。";
            GameLogger.Info("SAVE-EXT",failure+ex.Message);
        }
    }

    private static Dictionary<string,Part> Legacy(string path,string hash)
    {
        var parts=new Dictionary<string,Part>();
        string legacy=Path.Combine(Path.GetDirectoryName(path)!,"dev-skills-"+hash+".json");
        if(rom==RomVersions.ChineseMerged && File.Exists(legacy))
        {
            parts[LegacyKey]=new(1,JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(legacy)));
            GameLogger.Info("SAVE-EXT","兼容读取旧扩展 "+legacy);
        }
        return parts;
    }

    internal static string? Warning=>failure;
    private static void Write(string path,byte[] bytes)
    {
        string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var file=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(tmp,path,true);
        }
        finally { File.Delete(tmp); }
    }

    private static Dictionary<string,Part> ReadLegacy(string path,string hash)
    {
        if(!File.Exists(Meta(path))) return Legacy(path,hash);
        try { return Read(File.ReadAllBytes(Meta(path)),hash).Modules; }
        catch(SnapshotMismatch) when(File.Exists(Meta(path+".bak")))
        {
            // 兼容旧版双文件提交中断。
            return Read(File.ReadAllBytes(Meta(path+".bak")),hash).Modules;
        }
    }

    private static byte[] Package(byte[] raw,Dictionary<string,Part> parts)
    {
        if(string.IsNullOrEmpty(rom))
        {
            if(parts.Count!=0) throw new InvalidOperationException("未确认 ROM 版本");
            return raw;
        }
        var json=JsonSerializer.SerializeToUtf8Bytes(new Document(1,rom,Hash(raw),parts));
        return LibRecomp.Savestate.Pack(raw,json);
    }

    internal static byte[] CapturePackage(byte[] state)
    {
        if(failure!=null) throw new InvalidOperationException(failure);
        var parts=new Dictionary<string,Part>(retained);
        foreach(var (key,h) in handlers) parts[key]=new(h.Version,h.Capture());
        return Package(state,parts);
    }

    internal static void Commit(string path,byte[] state)
    {
        var next=CapturePackage(state);
        string backup=path+".bak";
        bool exists=File.Exists(path);
        if(exists)
        {
            var old=File.ReadAllBytes(path);
            var raw=LibRecomp.Savestate.Unpack(old,out var embedded);
            if(embedded.IsEmpty) old=Package(old,ReadLegacy(path,Hash(old)));
            else Read(embedded,Hash(raw));
            Write(backup,old);
        }
        else if(File.Exists(Meta(path))) throw new InvalidDataException("孤立扩展文件，请先备份并移出槽位目录。");
        Write(path,next);
        // 两代均已独立可读。清理失败时内嵌数据仍优先。
        if(exists)
        {
            foreach(string file in new[]{Meta(path),Meta(backup)})
            {
                try { File.Delete(file); }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException)
                { GameLogger.Info("SAVE-EXT","旧扩展清理失败 "+file+" "+e.Message); }
            }
        }
    }
}
