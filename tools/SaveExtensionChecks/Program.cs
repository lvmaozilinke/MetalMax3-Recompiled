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
    bool blocked=false;
    try { SaveExtensions.Commit(b,state); } catch(InvalidOperationException) { blocked=true; }
    Check(blocked && File.ReadAllBytes(b).SequenceEqual(other),"拒绝覆盖");
    Start(a);
    value=84;
    SaveExtensions.Commit(a,other);
    Start(a+".bak");
    Check(value==12,"备份可独立加载");
    File.WriteAllBytes(a,state);
    Start(a);
    Check(value==12,"模拟扩展已切换而快照未提交");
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
