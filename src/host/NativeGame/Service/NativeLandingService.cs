using LibRecomp;
using F=RecompiledFuncs.ARM9.Funcs;
using M=NTRModern.ARM9.Memory;
using V=MetalMax3.NativeGame.Service.NativeMapService.Vector;

namespace MetalMax3.NativeGame.Service;

/// <summary>合并中文版地图落点探测。只在自由行动回调使用，不移动对象。</summary>
internal static class NativeLandingService
{
    private static bool Valid(uint p,uint bytes)=>p>=0x02000000 && p<=0x02400000-bytes;
    private static readonly (int X,int Z)[] samples=[(0,0),(800,0),(-800,0),(0,800),(0,-800),(600,600),(-600,600),(600,-600),(-600,-600)];

    // 只接受同层近似平地。原版 02031160 返回给定上界下方最高支撑面，无地面为 int.MinValue。
    internal static bool TryGround(RecompContext c,NativeNpcService.Scene scene,V candidate,out V ground,uint movingNode=0)
        =>TryGround(c,scene,candidate,out ground,out _,movingNode);

    internal static bool TryGround(RecompContext c,NativeNpcService.Scene scene,V candidate,out V ground,out string reason,uint movingNode=0)
    {
        reason="场景、坐标或碰撞数据不可用";
        ground=default;
        if(!NativeFieldService.InFieldCallback || NativeMapService.TransitionRequested || !scene.Valid || scene.Map!=NativeMapService.Current.Map ||
           c.R13 is <0x027E1000 or >0x027E4000 || Math.Abs((long)candidate.X)>9999999 || Math.Abs((long)candidate.Y)>9999999 || Math.Abs((long)candidate.Z)>9999999)return false;
        uint map=M.Peek<uint>(0x0219C9BC);
        if(!Valid(map,0x1d40))return false;
        uint shapes=M.Peek<uint>(map+0x1d38),count=M.Peek<uint>(map+0x1d3c);
        if(count>4096 || (count!=0 && !Valid(shapes,count*20)))return false;
        foreach(var npc in scene.Objects.Values)
            if(npc.Node!=movingNode && npc.Visible && Math.Abs((long)npc.Y-candidate.Y)<3072 && Math.Abs((long)npc.X-candidate.X)<2200 && Math.Abs((long)npc.Z-candidate.Z)<2200)
            {
                reason=$"落点被 NPC #{npc.Local} 占用";
                return false;
            }
        var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14,c.N,c.Z,c.C,c.V,c.Q);
        try
        {
            c.R13-=16;
            uint pos=c.R13;
            int center=candidate.Y;
            foreach(var (dx,dz) in samples)
            {
                M.Poke<int>(pos)=candidate.X+dx; M.Poke<int>(pos+4)=candidate.Y; M.Poke<int>(pos+8)=candidate.Z+dz;
                c.R0=map; c.R1=pos; c.R2=2048; F.FUN_02031160(c);
                if(!NativeGameActions.Ready)return false;
                if(Math.Abs((long)(int)c.R0-center)>512)
                {
                    reason=(int)c.R0==int.MinValue?"落点没有支撑面":"地面不平或配置高度偏差超过 512";
                    return false;
                }
                if(dx==0 && dz==0)center=(int)c.R0;
                M.Poke<int>(pos+4)=center;
                // 02030D38 的 2/3/5 类体积，保守排除触发区和阻挡物。6 类支撑面由上方查询处理。
                for(uint i=0;i<count;i++)
                {
                    uint shape=M.Peek<uint>(shapes+i*20+16);
                    if(!Valid(shape,32))return false;
                    uint flags=M.Peek<uint>(shape+16),type=(flags>>28)&7;
                    if(type is not (2 or 3 or 5))continue;
                    if(type==3 && !Valid(shape,20+20*(flags&0xfffff)))return false;
                    M.Poke<int>(pos+12)=2304;
                    c.R0=shape; c.R1=pos; c.R2=pos+12; F.FUN_02030D38(c);
                    if(!NativeGameActions.Ready)return false;
                    if(c.R0!=0){reason="落点与地图障碍物相交";return false;}
                }
            }
            reason="";
            ground=candidate with {Y=center};
            return true;
        }
        finally
        {
            if(NativeGameActions.Ready)(c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
        }
    }
}
