using LibRecomp;
using F=RecompiledFuncs.ARM9.Funcs;
using M=NTRModern.ARM9.Memory;
using V=MetalMax3.NativeGame.Service.NativeMapService.Vector;

namespace MetalMax3.NativeGame.Service;

internal static partial class NativeNpcService
{
    // 旧包仅在明奇室内允许复用原生编号 24 和 2，其他地图只使用扩展编号。
    internal const int LegacyMap=164, CourierSlot=24;
    private static readonly Dictionary<int,(int Map,uint Node)> owners=new();
    internal static Action? SceneReleased;
    internal static void ForgetInstances(){owners.Clear();SceneReleased?.Invoke();}
    internal static void WatchRemoval()
    {
        var destroy=F.Patches.FUN_020BFF40;
        F.Patches.FUN_020BFF40=c=>
        {
            if(owners.Count!=0 && owners.Values.Any(v=>v.Node==c.R0))
            {
                owners.Remove(owners.First(x=>x.Value.Node==c.R0).Key);
                SceneReleased?.Invoke();
            }
            destroy(c);
        };
    }
    internal static bool Owns(Scene scene,int local)=>owners.TryGetValue(local,out var owner) && owner.Map==scene.Map &&
        scene.Objects.TryGetValue(local,out var obj) && obj.Standard && obj.Node==owner.Node;
    // 不解引用存档提供的地址，只使用已遍历并核对过的场景节点。
    internal static bool RestoreOwner(Scene scene,int local,uint expected)
    {
        if(!NativeFieldService.InFieldCallback || !scene.Valid || scene.Map!=NativeMapService.Current.Map ||
           !scene.Objects.TryGetValue(local,out var obj) || !obj.Standard || obj.Node!=expected ||
           obj.Node<0x02000018 || M.Peek<uint>(obj.Node-24)!=488 || M.Peek<uint>(obj.Node-20)!=1 ||
           !DefinitionMatches(scene.Map,local) || owners.Count>=ExtraCount)return false;
        return owners.TryAdd(local,(scene.Map,obj.Node));
    }
    internal static bool IsOwnedInteraction(int local,uint node)=>node!=0 && owners.GetValueOrDefault(local).Node==node && Owns(Current(),local) && DefinitionMatches(NativeMapService.Current.Map,local);
    // COP 可能占用表外编号，候选段从 NPCT 长度及 COP 最大号之后开始。
    internal const int ExtraCount=10;
    private sealed record RangeInfo(int Map,int Count,int First,string Digest);
    private static readonly Lazy<Dictionary<int,RangeInfo>> ranges=new(()=>
    {
        using var file=typeof(NativeNpcService).Assembly.GetManifestResourceStream("NativeNpcRanges.json")
            ?? throw new InvalidDataException("缺少 NPC 编号表");
        return System.Text.Json.JsonSerializer.Deserialize<RangeInfo[]>(file)!.ToDictionary(r=>r.Map);
    });
    internal static int FirstExtra(int map)=>ranges.Value.GetValueOrDefault(map)?.First??0;
    internal static bool IsExtra(int map,int local)
    {
        int first=FirstExtra(map);
        return first>0 && local>=first && local<first+ExtraCount;
    }
    internal static bool SupportsSlot(int map,int local)=>(map==LegacyMap && local is 24 or 2) || IsExtra(map,local);
    private static bool DefinitionMatches(int map,int local)
    {
        if(!SupportsSlot(map,local) || !ranges.Value.TryGetValue(map,out var r))return false;
        uint msg=M.Peek<uint>(0x0219C0B8);
        if(msg is <0x02000000 or >0x023fff40 || M.Peek<uint>(msg+184)!=r.Count)return false;
        uint table=M.Peek<uint>(msg+180);
        if(table<0x02000000 || table>0x02400000-r.Count*32)return false;
        if(IsExtra(map,local))
        {
            var bytes=NativeGameMemory.ReadBytes(NativeGameMemory.ReadLiveRam(),table,r.Count*32);
            // 加载时每条记录首个字被重定位，只归零副本中的该字段。
            for(int i=0;i<bytes.Length;i+=32)Array.Clear(bytes,i,4);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))==r.Digest;
        }
        uint entry=table+(uint)local*32;
        return M.Peek<uint>(entry+4)==(local==24?10u:19u) && M.Peek<byte>(entry+8)==0 && M.Peek<uint>(entry+24)==(local==24?0x3a4cu:0u);
    }

    /// <summary>仅在地图回调中创建已验证模板或回收本次实例。成功返回 null。</summary>
    internal static string? SpawnOrRemove(RecompContext c,int local,bool remove,Facing side=Facing.North,uint expected=0,
        V? fixedPoint=null,int costume=0)
    {
        if(!NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested || c.R13 is <0x027E1000 or >0x027E4000)return "请在自由行动时操作";
        var scene=Current();
        if(!scene.Valid || !DefinitionMatches(scene.Map,local))return "地图对象或 NPCT 定义与编号表不符";
        var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q);
        try
        {
            uint owned=owners.GetValueOrDefault(local).Node;
            if(remove)
            {
                if(!Owns(scene,local) || expected!=owned)return "拒绝删除非本次创建的对象";
                return RemoveOwned(c,owned,local);
            }
            if(scene.Objects.ContainsKey(local)||owned!=0)return "编号已占用，不能重复创建";
            if(owners.Count>=ExtraCount)return $"本地图最多同时创建 {ExtraCount} 名自定义 NPC";
            if((uint)side>=4 || NativeMapService.Party().Any(m=>m.Vehicle!=255) || M.Peek<byte>(0x0219F807)!=255)return "请步行并选择有效方向";
            var player=NativeMapService.Current;
            var axis=axes[(int)side];
            if(costume!=0 && !HasCostume(costume))return "贴图编号不可用";
            V point=fixedPoint??new V(player.X+axis.X*3000/4096,player.Y,player.Z+axis.Z*3000/4096);
            if(!NativeLandingService.TryGround(c,scene,point,out var dest,out var reason))return reason;
            if(NativeMapService.Party().Any(m=>m.Point is V v && Math.Abs((long)v.X-dest.X)<2200 && Math.Abs((long)v.Z-dest.Z)<2200))return "队友占用落点";
            // 020369D4 的查重与创建分支。02060440 的返回值并非对象指针。
            c.R0=M.Peek<uint>(0x0219C0D0)+16; c.R1=0x1004; c.R2=(uint)local; F.FUN_020BDC98(c);
            if(!NativeGameActions.Ready || c.R0!=0)return "原版管理器中编号已占用";
            if(IsExtra(scene.Map,local))
            {
                // 02060440 未校验空 NPCT 指针。使用它调用的 manager 虚表 +0x0C，固定普通人模板，随后换装。
                uint manager=M.Peek<uint>(0x0219C0D0);
                if(manager is <0x02000000 or >0x023fffe0 || M.Peek<uint>(manager)!=0x021021EC || M.Peek<uint>(0x021021F8)!=0x020716DD)return "不支持的对象管理器";
                c.R0=manager; c.R1=10; c.R2=0x1004; c.R3=(uint)local;
                F.FUN_020716DC(c);
            }
            else { c.R0=0x1004; c.R1=(uint)local; F.FUN_02060440(c); }
            if(!NativeGameActions.Ready || !Current().Objects.TryGetValue(local,out var npc) || !npc.Standard || npc.Model!=(scene.Map==LegacyMap && local==2?19:10))return "原版未返回标准对象，请重新读档";
            owned=npc.Node;
            owners[local]=(scene.Map,owned);
            var target=new Target(scene.Map,local,owned);
            Place(owned,dest);
            // 动态初始化后可能仅有可见标记，实际渲染链仍为空。注销再注册。
            var error=Control(c,target,Operation.Hide) ?? Control(c,target,Operation.Show) ??
                      Control(c,target,Operation.Costume,costume==0?npc.Model:costume) ?? Control(c,target,Operation.Turn,fixedPoint.HasValue?(int)side:((int)side+2)%4);
            if(error!=null)
            {
                if(NativeGameActions.Ready && Owns(Current(),local))return RemoveOwned(c,owned,local)??error;
                return error;
            }
            if(!fixedPoint.HasValue)Vector(0x0219CA14,axis);
            return null;
        }
        finally
        {
            if(NativeGameActions.Ready)(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
        }
    }

    // NpcRemove 的单对象路径。校验本版堆头、大小、数量与析构入口。
    private static string? RemoveOwned(RecompContext c,uint p,int local)
    {
        c.R0=p; F.FUN_02026E04(c);
        if(!NativeGameActions.Ready || c.R0!=p-24 || M.Peek<uint>(c.R0)!=488 || M.Peek<uint>(c.R0+4)!=1 ||
           M.Peek<uint>(0x0210CC18)!=0x020BFF41)return "对象分配信息不符，拒绝释放";
        owners.Remove(local);
        c.R0=p; F.FUN_020BFF40(c);
        if(!NativeGameActions.Ready)return "析构中断，请重读存档";
        c.R0=p; F.FUN_02026CE8(c);
        if(!NativeGameActions.Ready)return "释放中断，请重读存档";
        var scene=Current();
        return scene.Valid && !scene.Objects.ContainsKey(local)?null:"对象链校验失败，请重读存档";
    }
}
