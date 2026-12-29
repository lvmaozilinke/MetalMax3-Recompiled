using System.Text.Json;
using System.Text.Json.Serialization;
using LibRecomp;
using MetalMax3.NativeGame.Service;
using N=MetalMax3.NativeGame.Service.NativeNpcService;
using V=MetalMax3.NativeGame.Service.NativeMapService.Vector;

namespace MetalMax3.Experimental.DialogueEvents;

/// <summary>按目录读取独立身份、场景放置和台词。只在场景入口尝试一次，手动回收后不立即重建。</summary>
internal static partial class CustomNpcRegistry
{
    internal sealed record Placement(string Id,int Map,int Model,int X,int Y,int Z,int Direction,bool AutoSpawn,int? Local=null);
    internal sealed class Entry(string file,Placement config,int slot,Npc character,IReadOnlyDictionary<int,CommonEvent> events)
    {
        internal Placement Config=config;
        internal readonly int Local=slot;
        internal readonly Npc Character=character;
        internal readonly IReadOnlyDictionary<int,CommonEvent> Events=events;
        internal string Status="";
        internal int Model=config.Model;
        internal string Save(N.Instance obj)
        {
            if(file.Length==0)return "旧版配置没有放置文件";
            if((uint)obj.Direction>3)return "请先选择朝向";
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                PackResources.EnsureExternal(PackResources.Relative(file));
                string source=File.ReadAllText(file);
                var (items,array)=ParsePlacements(source);
                int i=Array.FindIndex(items,x=>x.Id==Config.Id);
                if(i<0 || items[i]!=Config || items.Count(x=>x.Id==Config.Id)!=1)return "文件已被修改，请重启后再保存";
                var updated=Config with {Local=Local,X=obj.X,Y=obj.Y,Z=obj.Z,Direction=obj.Direction,Model=Model,AutoSpawn=true};
                // 按 ID 仅替换当前元素，保留同文件其他角色省略的字段和顺序。
                string output;
                if(array)
                {
                    var list=System.Text.Json.Nodes.JsonNode.Parse(source)!.AsArray();
                    list[i]=JsonSerializer.SerializeToNode(updated,Json);
                    output=list.ToJsonString(Json);
                }
                else output=JsonSerializer.Serialize(updated,Json);
                File.WriteAllText(temp,output+Environment.NewLine);
                File.Move(temp,file,true);
                Config=updated;
                return "已保存位置、方向、外观，进图自动生成";
            }
            catch(Exception ex) when(IsFileError(ex)){return "未保存，检查文件权限和配置";}
            finally {try{File.Delete(temp);}catch(Exception ex) when(IsFileError(ex)){} }
        }
    }
    private static readonly JsonSerializerOptions Json=new()
    {
        PropertyNamingPolicy=JsonNamingPolicy.CamelCase, WriteIndented=true, RespectNullableAnnotations=true, RespectRequiredConstructorParameters=true,
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };
    private static T Read<T>(string relative) where T:class=>JsonSerializer.Deserialize<T>(PackResources.ReadText(relative)??throw new InvalidDataException("找不到配置"),Json)??throw new InvalidDataException("内容为空");
    private static bool IsFileError(Exception e)=>e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private static readonly List<Entry> entries=new();
    internal static IReadOnlyList<Entry> All=>entries;
    internal static readonly List<string> Errors=new();
    internal static Entry? Find(int local)=>Find(NativeMapService.Current.Map,local);
    private static Entry? Find(int map,int local)=>entries.FirstOrDefault(x=>x.Config.Map==map && x.Local==local);
    // 对象格式兼容旧包，数组按 ID 与 dialogue.json 匹配。禁止部分写回非法数组。
    private static (Placement[] Items,bool Array) ParsePlacements(string source)
    {
        using var doc=JsonDocument.Parse(source);
        var root=doc.RootElement;
        bool array=root.ValueKind==JsonValueKind.Array;
        Placement[]? items=array?root.Deserialize<Placement[]>(Json):[root.Deserialize<Placement>(Json)!];
        if(items==null || items.Length==0 || items.Any(p=>p==null || string.IsNullOrWhiteSpace(p.Id)))
            throw new InvalidDataException("人物配置为空或缺少 ID");
        return (items,array);
    }
    private static void Load()
    {
        const string npcsPrefix="extensions/npcs",commonPrefix="extensions/common-events";
        var folders=PackResources.ListSubdirs(npcsPrefix).ToArray();
        if(folders.Length==0)
        {
            var old=DialogueCatalog.Load("dialogue-events/courier.json");
            if(old?.Npcs.SingleOrDefault(n=>n.Binding=="DEMO_H01_24") is {Greeting:not null} courier)
                entries.Add(new("",new(courier.Id,164,10,0,0,0,0,false,24),24,courier,old.Events.ToDictionary(x=>x.Id)));
            return;
        }
        var common=PackResources.ListFiles(commonPrefix,".json").SelectMany(f=>Read<CommonEvent[]>(f)).ToArray();
        var pending=new List<(string File,Placement Config,Npc Character,Dictionary<int,CommonEvent> Events)>();
        foreach(string folder in folders)
        {
            try
            {
                string rel=npcsPrefix+"/"+folder;
                string file=PackResources.ExternalPath(rel+"/npc.json");
                var catalog=Read<DialogueCatalog>(rel+"/dialogue.json");
                if(!catalog.Enabled)continue;
                var (items,_)=ParsePlacements(PackResources.ReadText(rel+"/npc.json")??throw new InvalidDataException("找不到放置文件"));
                catalog=catalog with {Events=[..common,..catalog.Events]};
                catalog.Validate();
                var characters=catalog.Npcs.ToDictionary(n=>n.Id);
                if(items.Length!=characters.Count || items.Select(x=>x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=items.Length ||
                   items.Any(p=>!characters.ContainsKey(p.Id)))throw new InvalidDataException("两份配置的 ID 需一一对应且不重复");
                var events=catalog.Events.ToDictionary(x=>x.Id);
                foreach(var p in items)pending.Add((file,p,characters[p.Id],events));
            }
            catch(Exception ex) when(IsFileError(ex)){Errors.Add(folder+"　"+ex.Message);}
        }
        // 显式编号优先。未填编号时按 ID 稳定分配，不猜测未验证的原版槽位。
        foreach(var (file,p,character,events) in pending.OrderBy(x=>x.Config.Local==null).ThenBy(x=>x.Config.Id,StringComparer.Ordinal))
        {
            try
            {
                if(character.Greeting==null || p.Id.Any(char.IsControl) || character.Name.Any(char.IsControl))throw new InvalidDataException("名字或问候无效");
                if(entries.Any(e=>string.Equals(p.Id,e.Config.Id,StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("重复 ID");
                int first=N.FirstExtra(p.Map);
                if(first==0)throw new InvalidDataException($"地图 #{p.Map} 缺少可用的 NPC 表或 COP");
                if(entries.Count(e=>e.Config.Map==p.Map)>=N.ExtraCount)throw new InvalidDataException($"地图 #{p.Map} 最多注册 {N.ExtraCount} 人，含旧版载体");
                int local=p.Local??Enumerable.Range(first,N.ExtraCount).First(n=>Find(p.Map,n)==null);
                if(!N.SupportsSlot(p.Map,local))throw new InvalidDataException($"地图 #{p.Map} 不支持编号 #{local}，请省略 local 自动分配");
                if(Find(p.Map,local) is { } conflict)throw new InvalidDataException($"编号 #{local} 已由 {conflict.Config.Id} 使用");
                if(Math.Abs((long)p.X)>9999999 || Math.Abs((long)p.Y)>9999999 || Math.Abs((long)p.Z)>9999999)throw new InvalidDataException("坐标超出范围");
                if(!N.HasCostume(p.Model) || (uint)p.Direction>3)throw new InvalidDataException("外观或方向无效");
                entries.Add(new(file,p,local,character,events));
            }
            catch(InvalidDataException ex){Errors.Add(p.Id+"　"+ex.Message);}
        }
    }

    internal static string? Create(RecompContext c,Entry entry,int? side=null)
    {
        var p=entry.Config;
        if(p.Map!=NativeMapService.Current.Map)return "请先进入角色所属地图";
        if(side is <0 or >3)return "创建方向应为 0 至 3";
        var error=N.SpawnOrRemove(c,entry.Local,false,(N.Facing)(side??p.Direction),fixedPoint:side==null?new V(p.X,p.Y,p.Z):null,costume:p.Model);
        entry.Status=error??"";
        if(error==null)entry.Model=p.Model;
        return error;
    }
    // 即时档跳过原版切图，前几帧仍是存档中的旧画面。仅在目标图等待对象就绪和渲染队列更新。
    private static int restoreBudget,settle;
    internal static void BeginRestore(bool loading)
    {
        restoreBudget=loading && entries.Any(e=>e.Config.AutoSpawn)?12:0;
        settle=-1;
    }
    internal static bool HoldRestoredFrame()
    {
        if(restoreBudget==0)return false;
        if(WanMultiplayer.IsActive || !entries.Any(e=>e.Config.Map==NativeMapService.Current.Map && e.Config.AutoSpawn) || settle==0)
        {
            restoreBudget=0;
            return false;
        }
        restoreBudget--;
        if(settle>0)settle--;
        return true;
    }
    private static int lastMap=-1;
    private static void EnterMap(RecompContext c)
    {
        if(WanMultiplayer.IsActive)return;
        int map=NativeMapService.Current.Map;
        if(map==lastMap)return;
        lastMap=map;
        RestoreOwners(map);
        bool placed=false;
        if(!entries.Any(e=>e.Config.Map==map))return;
        var initial=N.Current();
        foreach(var entry in entries)
        {
            entry.Status="";
            if(entry.Config.Map!=map)continue;
            if(N.Owns(initial,entry.Local)){placed=true;continue;}
            if(initial.Objects.ContainsKey(entry.Local))
            {
                entry.Status=$"#{entry.Local} 已存在且未认领，不接管。请切图后返回";
                GameLogger.Info("NPC-EVENT",$"map={map} npc={entry.Config.Id} local={entry.Local} spawn={entry.Status}");
                continue;
            }
            if(!entry.Config.AutoSpawn)continue;
            if(!NativeGameActions.Ready || NativeMapService.TransitionRequested)break;
            var error=Create(c,entry);
            placed|=error==null;
            GameLogger.Info("NPC-EVENT",$"map={map} npc={entry.Config.Id} local={entry.Local} spawn={error??"ok"}");
        }
        if(restoreBudget>0)settle=placed?3:0;
    }
}
