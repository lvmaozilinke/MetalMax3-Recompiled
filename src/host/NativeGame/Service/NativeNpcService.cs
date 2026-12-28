using System.Text.Json;
using M=MetalMax3.NativeGame.Service.NativeGameMemory;

namespace MetalMax3.NativeGame.Service;

/// <summary>合并中文版。配置、运行时对象和脚本静态引用分开查询。</summary>
internal static partial class NativeNpcService
{
    internal sealed record Definition(string Group,int Local,string Name,uint Flags,string Binding,
        string Texture,string Default,string[] Keys,string[] Events,uint Offset)
    {
        public int Model => (int)(Flags & 65535);
    }
    internal sealed record Entry(int Map,string Source,int[] Point,Definition? Data,int Local)
    {
        public string MapName => Map<0 ? "未定位" : NativeMapService.Find(Map)?.Name ?? "未知地图";
        public string Code => NativeMapService.Find(Map)?.Code ?? Source;
        public string Name => Data?.Name is {Length:>0} name ? name : "未署名";
    }
    internal sealed record Instance(int Local,int X,int Y,int Z,string Binding,int Model,uint Node,bool Visible,int Direction,bool Standard);
    internal sealed record Scene(int Map,IReadOnlyDictionary<int,Instance> Objects,bool Valid);
    private static readonly Lazy<Entry[]> entries=new(()=>
    {
        using var file=typeof(NativeNpcService).Assembly.GetManifestResourceStream("NativeNpcCatalog.json")
            ?? throw new InvalidDataException("缺少 NPC 目录");
        return JsonSerializer.Deserialize<Entry[]>(file)!;
    });
    internal static IReadOnlyList<Entry> All=>entries.Value;
    internal static IEnumerable<(int Index,Entry Row)> Search(string query,int? map=null)
    {
        string q=query.Trim();
        bool Has(string? s)=>s?.Contains(q,StringComparison.OrdinalIgnoreCase)==true;
        for(int i=0;i<All.Count;i++)
        {
            var e=All[i];
            if(map!=null && map!=e.Map)continue;
            var d=e.Data;
            if(q.Length==0 || q==$"{e.Map}:{e.Local}" || q==e.Map.ToString() || q==e.Local.ToString() ||
               Has(e.MapName) || Has(e.Code) || Has(e.Name) || Has(d?.Binding) || Has(d?.Texture) ||
               Has(d?.Group) || (d!=null && (d.Offset!=0 || d.Binding.Length==0) && Has(d.Default)) || d?.Keys.Any(Has)==true || d?.Events.Any(Has)==true)
                yield return (i,e);
        }
    }

    // 02061DE8 和 02064B06 使用 COP 编号查 NPCT。对象存在不代表可以交谈。
    internal static Scene Current()=>ReadScene(M.ReadLiveRam(),NativeMapService.Current.Map);
    internal static Scene ReadScene(byte[] ram,int map)
    {
        var objects=new Dictionary<int,Instance>();
        Scene Invalid()=>new(map,new Dictionary<int,Instance>(),false);
        static bool Valid(uint p,uint length)=>p>=0x02000000 && p<=0x02400000-length;
        if(ram.Length<0x400000)return Invalid();
        uint Read(uint p)=>M.ReadU32(ram,p);
        uint manager=Read(0x0219C0D0),msg=Read(0x0219C0B8);
        if(!Valid(manager,32) || !Valid(msg,188))return Invalid();
        uint count=Read(manager+28),node=Read(manager+20),table=Read(msg+180),size=Read(msg+184);
        if(count>4096 || size>65536 || !Valid(table,size*32))return Invalid();
        var seen=new HashSet<uint>();
        for(int i=0;i<count;i++,node=Read(node+12))
        {
            if(!Valid(node,128) || !seen.Add(node))return Invalid();
            if(M.ReadU16(ram,node+32)!=0x1004)continue;
            ushort id=M.ReadU16(ram,node+34);
            bool extra=id>=size && ranges.Value.TryGetValue(map,out var range) && size==range.Count && IsExtra(map,id);
            if(id>=size && !extra)continue;
            uint record=table+32u*id;
            string binding=extra?"":System.Text.Encoding.ASCII.GetString(M.ReadBytes(ram,record+8,16)).Split('\0')[0];
            if(objects.ContainsKey(id))return Invalid();
            bool standard=Valid(node,0x104) && Read(node)==0x0210CC18 && Read(node+40)==node && Valid(Read(node+0xAC),124);
            objects[id]=new(id,(int)Read(node+116),(int)Read(node+120),(int)Read(node+124),binding,extra?10:M.ReadU16(ram,record+4),
                node,(Read(node+36)&2)!=0,standard?(int)Read(node+0xC8):-1,standard);
        }
        return new(map,objects,true);
    }
}
