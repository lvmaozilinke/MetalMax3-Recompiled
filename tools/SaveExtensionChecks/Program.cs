using System.Text.Json;
using MetalMax3;

// 独立临时目录。只给宿主提供两组不同的快照字节，无需游戏资源。
string folder=Directory.CreateTempSubdirectory("mm3-extensions-").FullName;
string a=Path.Combine(folder,"a.mm3state"), b=Path.Combine(folder,"b.mm3state");
byte[] state=[1,2], other=[3,4];
int value=0;
void Check(bool ok,string label)
{
    if(!ok) throw new Exception(label);
    Console.WriteLine("OK "+label);
}
void Start(string file,int version=1,bool enabled=true)
{
    SaveExtensions.Begin(RomVersions.ChineseMerged);
    if(enabled) SaveExtensions.Register("demo.quest",version,()=>JsonSerializer.SerializeToElement(value),
        ()=> value=0,(old,data)=>value=data.GetInt32()+(old<version?1:0));
    SaveExtensions.Restore(file,File.ReadAllBytes(file));
}
try
{
    File.WriteAllBytes(a,state);
    Start(a);
    Check(value==0,"旧档初始化");
    value=12;
    SaveExtensions.Commit(a,state);
    value=42;
    SaveExtensions.Commit(b,state);
    Start(a);
    Check(value==12,"相同快照跨槽隔离 A");
    Start(b);
    Check(value==42,"相同快照跨槽隔离 B");
    Start(b,enabled:false);
    SaveExtensions.Commit(b,other);
    Start(b,2);
    Check(value==43,"未知模块保留与升级");
    SaveExtensions.Commit(b,other);
    Start(b);
    Check(SaveExtensions.Warning!=null && value==0,"高版本拒绝降级");
    var before=File.ReadAllBytes(b);
    bool blocked=false;
    try { SaveExtensions.Commit(b,state); } catch(InvalidOperationException) { blocked=true; }
    Check(blocked && File.ReadAllBytes(b).SequenceEqual(before),"拒绝覆盖");
    Start(a);
    value=84;
    SaveExtensions.Commit(a,other);
    Start(a+".bak");
    Check(value==12,"备份可独立加载");
    Check(!File.Exists(a+".extensions.json"),"单文件保存");
    var package=File.ReadAllBytes(a);
    File.WriteAllBytes(b,package);
    Start(b);
    Check(value==84,"只复制主文件恢复");
    package[^33]^=1;
    File.WriteAllBytes(b,package);
    Start(b);
    Check(SaveExtensions.Warning!=null,"损坏内嵌扩展");
    string Side(byte[] bytes,int n)=>JsonSerializer.Serialize(new {
        Schema=1,Rom=RomVersions.ChineseMerged,Snapshot=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
        Modules=new Dictionary<string,object>{{"demo.quest",new { Version=1, Data=n }}} });
    File.WriteAllBytes(a,state);
    File.WriteAllText(a+".extensions.json",Side(other,84));
    File.WriteAllText(a+".bak.extensions.json",Side(state,12));
    Start(a);
    Check(value==12,"模拟扩展已切换而快照未提交");
    value=19;
    SaveExtensions.Commit(a,other);
    Check(!File.Exists(a+".extensions.json") && !File.Exists(a+".bak.extensions.json"),"迁移清理");
    Start(a+".bak");
    Check(value==12,"旧档迁移备份");
    Start(a);
    Check(value==19,"迁移后新档");
    File.WriteAllBytes(a,other);
    File.WriteAllText(a+".extensions.json","{");
    Start(a);
    Check(SaveExtensions.Warning!=null && value==0,"损坏扩展不串档");
}
finally { Directory.Delete(folder,true); }

internal static class GameLogger
{
    internal static void Info(string category,string message) => Console.WriteLine(message);
}
