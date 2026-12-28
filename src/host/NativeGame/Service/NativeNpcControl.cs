using LibRecomp;
using F=RecompiledFuncs.ARM9.Funcs;
using M=NTRModern.ARM9.Memory;
using V=MetalMax3.NativeGame.Service.NativeMapService.Vector;

namespace MetalMax3.NativeGame.Service;

internal static partial class NativeNpcService
{
    // NpcSetDir 的动画编号和 NativeMapService.Direction 枚举顺序不同。
    internal enum Facing { South, West, North, East }
    private static readonly V[] axes=[new(0,0,4096),new(-4096,0,0),new(0,0,-4096),new(4096,0,0)];
    internal readonly record struct Target(int Map,int Local,uint Node);
    internal enum Operation { Move, Turn, Hide, Show, Costume, Approach }
    internal static bool HasCostume(int id)=>All.Any(e=>e.Data is {Texture.Length:>0} d && d.Model==id);
    private static bool InRange(int n)=>n is >=-9999999 and <=9999999;
    private static void Vector(uint p,V v)
    {
        M.Poke<int>(p)=v.X; M.Poke<int>(p+4)=v.Y; M.Poke<int>(p+8)=v.Z;
    }
    // 与 02032C70 一致，同时刷新地面高度和移动标记。仅用于已核对虚表的对象。
    private static void Place(uint p,V v)
    {
        Vector(p+0x74,v);
        M.Poke<int>(p+0x90)=v.Y;
        M.Poke<ushort>(p+0x48)&=0xfffd;
    }

    private static void TurnActor(RecompContext c,uint node,int direction)
    {
        Vector(node+0x68,axes[direction]);
        c.R0=node+0x44; c.R1=(uint)direction; F.FUN_02032ADC(c);
    }

    // 交谈钩子在自由行动回调之外，由调用者保护寄存器。只允许操作原版选中的自建节点。
    internal static int FacePlayerForTalk(RecompContext c,int local,uint node)
    {
        var scene=Current();
        if(!NativeGameActions.Ready || !Owns(scene,local) || scene.Objects[local].Node!=node)return -1;
        var actor=scene.Objects[local];
        var player=NativeMapService.Current;
        long dx=(long)player.X-actor.X,dz=(long)player.Z-actor.Z;
        if((uint)actor.Direction>=4 || (dx==0 && dz==0))return -1;
        var facing=Math.Abs(dx)>Math.Abs(dz)
            ? (dx>0?Facing.East:Facing.West)
            : (dz>0?Facing.South:Facing.North);
        if(actor.Direction==(int)facing)return -1;
        TurnActor(c,node,(int)facing);
        return actor.Direction;
    }

    internal static void RestoreTalkDirection(RecompContext c,int local,uint node,int previous)
    {
        if((uint)previous<4 && NativeGameActions.Ready && IsOwnedInteraction(local,node))
            TurnActor(c,node,previous);
    }

    /// <summary>只在地图回调执行。成功返回 null。Turn 和 Approach 的参数为朝向或落点侧，Costume 为 NPC TEX 编号。</summary>
    internal static string? Control(RecompContext c,Target target,Operation op,int value=0,V? point=null)
    {
        if(!NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested || c.R13 is <0x027E1000 or >0x027E4000)
            return "请在地图自由行动时操作";
        var scene=Current();
        uint p=target.Node;
        if(!scene.Valid || scene.Map!=target.Map || !scene.Objects.TryGetValue(target.Local,out var o) || o.Node!=p || !o.Standard)
            return "对象已变化或不支持，请刷新";
        var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q);
        try
        {
            switch(op)
            {
                case Operation.Move:
                    if(point is not V dest || !InRange(dest.X)||!InRange(dest.Y)||!InRange(dest.Z))return "坐标超出实验范围";
                    Place(p,dest);
                    break;
                case Operation.Turn:
                    if((uint)value>=4)return "朝向无效";
                    TurnActor(c,p,value);
                    break;
                case Operation.Hide: case Operation.Show:
                    bool show=op==Operation.Show;
                    if(show==o.Visible)return null;
                    // 只复用 SetNpcVisible 的对象分支，不调用 02060300 更新剧情状态。
                    c.R0=p; c.R1=show?1u:0u; F.FUN_020C368C(c);
                    if(NativeGameActions.Ready)M.Poke<ushort>(p+36)=(ushort)((M.Peek<ushort>(p+36)&~2)|(show?2:0));
                    break;
                case Operation.Costume:
                    if(!HasCostume(value)||!HasCostume(o.Model)||(M.Peek<byte>(p+0x100)&64)!=0)return "仅支持有同号 TEX 的普通 NPC";
                    c.R0=(uint)o.Local; c.R1=0; c.R2=(uint)value; c.R3=0; F.FUN_02037968(c);
                    if(c.R0!=p)return "原版未加载该外观";
                    break;
                case Operation.Approach:
                    if(!o.Visible || (uint)value>=4 || !InRange(o.X)||!InRange(o.Y)||!InRange(o.Z))return "请选择可见 NPC 和有效落点侧";
                    return Approach(c,scene,o,axes[value]);
                default:return "未知操作";
            }
            // 02037968 换装时用 02036F70(...,0,0) 固定首帧，单改方向不会刷新贴图。
            // -1 恢复按方向选帧。仅处理自建角色，避免打断原生剧情指定的动作。
            if(op is Operation.Turn or Operation.Costume && NativeGameActions.Ready &&
               Owns(scene,o.Local) && (M.Peek<ushort>(p+0xD8)&0x10)==0)
            {
                c.R0=p+0x44; c.R1=uint.MaxValue; c.R2=0; F.FUN_02036F70(c);
            }
            return NativeGameActions.Ready?null:"原版调用中断，请重新读取";
        }
        finally
        {
            if(NativeGameActions.Ready)(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
        }
    }

    // 同地图平移队形。跳过同乘等隐藏行，不改停放车和地图入口。
    private static string? Approach(RecompContext c,Scene scene,Instance o,V side)
    {
        const uint leader=0x0219C9AC;
        var old=NativeMapService.Current;
        if(!InRange(old.X)||!InRange(old.Y)||!InRange(old.Z)||M.Peek<byte>(0x0219F807)!=255)return "队长位置无效或正在牵引";
        if(NativeMapService.Party().Any(m=>m.Vehicle!=255))return "请下车后再传送";
        var delta=new V(o.X+side.X-old.X,o.Y-old.Y,o.Z+side.Z-old.Z);
        var moves=new List<(uint,V)>();
        for(uint p=leader;p<leader+4*0x140;p+=0x140)
        {
            if(M.Peek<uint>(p)!=0x0210CCB4)return "队伍对象不支持";
            int x=M.Peek<int>(p+116),y=M.Peek<int>(p+120),z=M.Peek<int>(p+124);
            if(x==int.MaxValue)continue;
            if(!InRange(x)||!InRange(y)||!InRange(z))return "队伍坐标异常";
            if(!NativeLandingService.TryGround(c,scene,new(x+delta.X,y+delta.Y,z+delta.Z),out var dest))
                return "落点缺少平地或被占用，队伍未移动，请换一侧";
            moves.Add((p,dest));
        }
        foreach(var (p,v) in moves)Place(p,v);
        Vector(leader+0x68,new(-side.X,0,-side.Z));
        return null;
    }
}
