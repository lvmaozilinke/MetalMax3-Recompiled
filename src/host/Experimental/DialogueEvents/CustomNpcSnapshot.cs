using System.Text.Json;
using MetalMax3.NativeGame.Service;
using N=MetalMax3.NativeGame.Service.NativeNpcService;

namespace MetalMax3.Experimental.DialogueEvents;

internal static partial class CustomNpcRegistry
{
    // 只认配对快照中明确记录的节点。配置顺序改变、槽号变动或旧快照缺少记录均不推测身份。
    private sealed record SavedNpc(string Id,int Map,int Local,uint Node,int Model);
    private static SavedNpc[] pendingOwners=[];

    internal static void RegisterSaveData()=>SaveExtensions.Register("dev.npcs",1,CaptureOwners,
        ()=>pendingOwners=[],(version,data)=>
        {
            if(version!=1 || data.ValueKind!=JsonValueKind.Array || data.GetArrayLength()>N.ExtraCount)
                throw new InvalidDataException("不支持的 NPC 快照数据");
            var saved=data.Deserialize<SavedNpc[]>()!;
            if(saved.Any(x=>x==null || string.IsNullOrEmpty(x.Id)) || saved.Select(x=>x.Local).Distinct().Count()!=saved.Length)
                throw new InvalidDataException("NPC 快照记录无效");
            pendingOwners=saved;
        });

    private static JsonElement CaptureOwners()
    {
        var scene=N.Current();
        var saved=entries.Where(e=>e.Config.Map==scene.Map && N.Owns(scene,e.Local))
            .Select(e=>new SavedNpc(e.Config.Id,scene.Map,e.Local,scene.Objects[e.Local].Node,e.Model));
        return JsonSerializer.SerializeToElement(saved.ToArray());
    }

    // Restore 在模拟线程启动前运行，必须等第一次地图安全回调才能访问现场对象。
    private static void RestoreOwners(int map)
    {
        var saved=pendingOwners;
        pendingOwners=[];
        if(saved.Length==0)return;
        var scene=N.Current();
        foreach(var item in saved)
        {
            var entry=Find(map,item.Local);
            bool ok=item.Map==map && entry!=null && entry.Config.Id==item.Id && N.HasCostume(item.Model) &&
                    N.RestoreOwner(scene,item.Local,item.Node);
            if(ok)entry!.Model=item.Model;
            GameLogger.Info("NPC-EVENT",$"map={map} local={item.Local} restore={ok}");
        }
    }
}
