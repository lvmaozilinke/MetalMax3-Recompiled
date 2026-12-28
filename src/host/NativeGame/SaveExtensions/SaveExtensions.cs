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
    private static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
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

    private static Document Read(string file,string hash)
    {
        var doc=JsonSerializer.Deserialize<Document>(File.ReadAllBytes(file));
        if(doc==null || doc.Schema!=1 || doc.Rom!=rom || string.IsNullOrEmpty(doc.Snapshot) || doc.Modules==null ||
           doc.Modules.Any(p=>string.IsNullOrWhiteSpace(p.Key) || p.Value==null || p.Value.Version<1 || p.Value.Data.ValueKind==JsonValueKind.Undefined))
            throw new InvalidDataException("扩展版本、ROM 或快照不匹配");
        if(doc.Snapshot!=hash) throw new SnapshotMismatch();
        return doc;
    }

    internal static void Restore(string? path,byte[]? state)
    {
        foreach(var h in handlers.Values) h.Reset();
        if(path==null || state==null) return;
        try
        {
            var hash=Hash(state);
            string file=Meta(path);
            if(File.Exists(file))
            {
                try { retained=Read(file,hash).Modules; }
                catch(SnapshotMismatch)
                {
                    // 新配对文件已提交、主快照尚未切换时，旧配对仍能按摘要恢复。
                    string backup=Meta(path+".bak");
                    if(!File.Exists(backup)) throw;
                    retained=Read(backup,hash).Modules;
                    GameLogger.Info("SAVE-EXT","使用匹配当前快照的备份扩展 "+backup);
                }
            }
            else retained=Legacy(path,hash);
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
            failure="扩展读取失败，已阻止覆盖。请检查 "+Meta(path)+" 或加载备份。";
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

    /// <summary>先保留旧代次，再提交扩展，最后替换主快照。旧快照仍可独立读取。</summary>
    internal static void Commit(string path,byte[] state)
    {
        if(failure!=null) throw new InvalidOperationException(failure);
        var parts=new Dictionary<string,Part>(retained);
        foreach(var (key,h) in handlers) parts[key]=new(h.Version,h.Capture());
        bool paired=parts.Count!=0 || File.Exists(Meta(path));
        if(paired && string.IsNullOrEmpty(rom)) throw new InvalidOperationException("未确认 ROM 版本");
        byte[]? next=paired?JsonSerializer.SerializeToUtf8Bytes(new Document(1,rom!,Hash(state),parts)):null;
        if(File.Exists(path))
        {
            var old=File.ReadAllBytes(path);
            string backup=path+".bak";
            if(File.Exists(Meta(path)))
            {
                var hash=Hash(old);
                try { Read(Meta(path),hash); Write(Meta(backup),File.ReadAllBytes(Meta(path))); }
                catch(SnapshotMismatch)
                {
                    // 仅允许上次提交中断且已有正确备份的情况。
                    Read(Meta(backup),hash);
                }
            }
            else if(paired)
            {
                // 首次从无配对文件的旧槽升级时也要能回退到空扩展或旧格式数据。
                var hash=Hash(old);
                Write(Meta(backup),JsonSerializer.SerializeToUtf8Bytes(new Document(1,rom!,hash,Legacy(path,hash))));
            }
            else File.Delete(Meta(backup));
            Write(backup,old);
        }
        else if(File.Exists(Meta(path))) throw new InvalidDataException("孤立扩展文件，请先备份并移出槽位目录。");
        if(next!=null) Write(Meta(path),next);
        Write(path,state);
    }
}
