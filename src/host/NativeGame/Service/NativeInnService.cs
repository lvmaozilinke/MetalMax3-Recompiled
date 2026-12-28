using LibRecomp;
using F = RecompiledFuncs.ARM9.Funcs;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.NativeGame.Service;

internal static class NativeInnService
{
    /// <summary>合并中文版睡眠演出。按 0203C5FC 普通分支顺序调用，跳过随机梦境与剧情回调。</summary>
    internal static bool Sleep(RecompContext c)
    {
        if(!NativeFieldService.InFieldCallback || c.R13 is <0x027E0400 or >0x027E4000 || NativePlayerService.Address(0)==0) return false;
        var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14,c.N,c.Z,c.C,c.V,c.Q);
        NativeFieldService.Invalidate();
        try
        {
            c.R13-=8;
            M.Poke<uint>(c.R13)=0;
            bool Invoke(Action<RecompContext> fn,uint x=0,uint y=0,uint z=0,uint w=0)
            {
                c.R0=x; c.R1=y; c.R2=z; c.R3=w;
                fn(c);
                return NativeGameActions.Ready;
            }
            if(!Invoke(F.FUN_020CCD14)) return false;
            uint track=c.R0;
            if(track!=uint.MaxValue && !Invoke(F.FUN_020CCD44,120)) return false;
            if(!Invoke(F.FUN_02024700,30,3) || !Invoke(F.FUN_02076AF8)) return false;
            M.Poke<uint>(c.R13)=0;
            if(!Invoke(F.FUN_020CCAA0,0x3A,0,0,16)) return false;
            uint sound=c.R0;
            do
            {
                if(!Invoke(F.FUN_020249A8) || !Invoke(F.FUN_020CCC2C,sound)) return false;
            } while(c.R0!=0);
            if(track!=uint.MaxValue && !Invoke(F.FUN_020CCCA0,track,0,1,16)) return false;
            return Invoke(F.FUN_02024758,30,3);
        }
        finally
        {
            if(NativeGameActions.Ready) (c.R0,c.R1,c.R2,c.R3,c.R12,c.R13,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
        }
    }
}
