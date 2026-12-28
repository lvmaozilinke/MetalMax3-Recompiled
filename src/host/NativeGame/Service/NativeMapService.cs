using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

internal static class NativeMapService
{
    internal sealed record Entrance(int Id,int X,int Y,int Z,uint Flags);
    internal sealed record MapInfo(int Id,string Code,string Name,bool HasCop,Entrance[] Entrances);
    private static readonly Lazy<MapInfo[]> maps = new(() =>
    {
        using var input = typeof(NativeMapService).Assembly.GetManifestResourceStream("NativeMapCatalog.json")
            ?? throw new InvalidDataException("缺少地图表");
        return System.Text.Json.JsonSerializer.Deserialize<MapInfo[]>(input)!;
    });
    /// <summary>中文合并版 MAP_INFO 索引。入口为 COP 0x1002 对象，坐标是原始定点数。</summary>
    internal static IReadOnlyList<MapInfo> Maps => maps.Value;
    internal static MapInfo? Find(int id) => (uint)id < Maps.Count ? Maps[id] : null;
    internal readonly record struct Vector(int X,int Y,int Z);
    internal readonly record struct Member(byte Position,byte Actor,byte Vehicle,Vector? Point,Vector Facing);
    internal sealed record Formation(Location Location, Member[] Members, byte Tow);
    /// <summary>捕获当前原版队形。拖车槽独立于三个驾驶位和狗座。</summary>
    internal static Formation Snapshot() => new(Current,Party(),M.Peek<byte>(0x0219F807));
    private static Vector ReadVector(uint p) => new(M.Peek<int>(p),M.Peek<int>(p+4),M.Peek<int>(p+8));
    /// <summary>读取地图对象行。位置与队伍顺序通过 0219C12C 关联，车辆 FF 为空。</summary>
    internal static Member[] Party()
    {
        var result = new List<Member>();
        for(uint row=0;row<4;row++)
        {
            byte position = M.Peek<byte>(0x0219C12C+row);
            if(position>=4) continue;
            byte actor = M.Peek<byte>(0x0219F7F4u+position);
            if(actor==255) continue;
            uint entity = 0x0219C9AC+row*0x140;
            var point = ReadVector(entity+0x74);
            // 角色尚未跟上或同乘时，原版以 int.MaxValue 隐藏对象，不能当成实际落点。
            byte vehicle = M.Peek<byte>(position == 3 ? 0x0219F808u : 0x0219F804u+position);
            result.Add(new(position,actor,vehicle,point.X==int.MaxValue ? null : point,ReadVector(entity+0x68)));
        }
        return result.ToArray();
    }
    [ThreadStatic] internal static bool TransitionRequested;
    internal readonly record struct Location(ushort Map,ushort Entrance,int X,int Y,int Z);
    internal static Location Current => new(M.Peek<ushort>(0x0219C096), M.Peek<ushort>(0x0219C08A),
        M.Peek<int>(0x0219CA20),M.Peek<int>(0x0219CA24),M.Peek<int>(0x0219CA28));

    internal enum Direction { North, South, West, East }

    /// <summary>按地图坐标轴转身。只改队长朝向向量，跟随者由原版路径更新。</summary>
    internal static bool Face(Direction direction)
    {
        if (!NativeFieldService.InFieldCallback || TransitionRequested || !Enum.IsDefined(direction)) return false;
        var v = direction switch
        {
            Direction.North => new Vector(0,0,-4096), Direction.South => new Vector(0,0,4096),
            Direction.West => new Vector(-4096,0,0), _ => new Vector(4096,0,0)
        };
        M.Poke<int>(0x0219CA14)=v.X;
        M.Poke<int>(0x0219CA18)=0;
        M.Poke<int>(0x0219CA1C)=v.Z;
        return ReadVector(0x0219CA14)==v;
    }

    /// <summary>找最近的入口对象，距离仅比较水平面；不代表可直接走到该处。</summary>
    internal static Entrance? Nearest(Location here) => Find(here.Map)?.Entrances.MinBy(e =>
        Math.Pow((double)e.X-here.X,2)+Math.Pow((double)e.Z-here.Z,2));

    /// <summary>原版入口对象存在仅表示资源可寻址。其余入口要由测试调用方明确允许。</summary>
    internal static bool Verified(int map,int entrance) => (map,entrance) is
        (164,2 or 3) or (163,1) or (1,8) or (2,2) or (202,0 or 1);

    /// <summary>排队切图。回调在切图后的下一次自由行动时机读回队伍，切图拒绝时 after 为空。</summary>
    internal static bool Request(int map,int entrance,Action<Formation,Formation?> completed,
        bool allowParking=false,bool experimental=false)
    {
        ArgumentNullException.ThrowIfNull(completed);
        return NativeFieldService.TrySchedule(c =>
        {
            var before = Snapshot();
            if (!Travel(c,map,entrance,allowParking,experimental))
            {
                if (NativeGameActions.Ready) completed(before,null);
                return;
            }
            // 等原版重建地图、乘车关系和跟随路径后再读取坐标。
            if (!NativeFieldService.TrySchedule(_ => completed(before,Snapshot()))) completed(before,null);
        });
    }

    /// <summary>原版切图会在室内自动下车。默认拒绝携车切图，确认允许原版停车后传 true。</summary>
    // 020633DC 使用地图资源的出生点。默认仅开放已验证的入口，错误编号可能造成空指针。
    internal static bool Travel(RecompContext c,int map,int entrance,bool allowParking=false,bool experimental=false)
    {
        if (TransitionRequested || !NativeFieldService.InFieldCallback || (!experimental && !Verified(map,entrance)) ||
            (!(map==202 && entrance==0) && Find(map)?.Entrances.Any(e=>e.Id==entrance)!=true) ||
            (!allowParking && (Party().Any(m => m.Vehicle!=255) || M.Peek<byte>(0x0219F807)!=255)) ||
            Current.Map == map || c.R13 is < 0x027E0008 or > 0x027E4000) return false;
        NativeFieldService.Invalidate();
        TransitionRequested = true;
        var saved = (c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14);
        try
        {
            c.R13 -= 8;
            M.Poke<uint>(c.R13) = 0;
            c.R0 = (uint)map;
            c.R1 = (uint)entrance;
            c.R2 = c.R3 = 0;
            F.FUN_020633DC(c);
            return NativeGameActions.Ready && Current.Map == map && Current.Entrance == entrance;
        }
        finally
        {
            if (NativeGameActions.Ready) (c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14) = saved;
        }
    }
}