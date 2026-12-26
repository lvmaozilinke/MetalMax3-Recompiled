using LibRecomp;
using MetalMax3.NativeGame.Service;
using MetalMax3.Ui;
using F=RecompiledFuncs.ARM9.Funcs;
using N=MetalMax3.NativeGame.Service.NativeNpcService;

namespace MetalMax3.Experimental.DialogueEvents;

/// <summary>按现场节点和局部号共同分派，自定义实例以外的查询交给原版。</summary>
internal static partial class CustomNpcRegistry
{
    private static bool installed;
    private static bool talking;

    internal static void Install()
    {
        if(installed)return;
        installed=true;
        try{Load();}catch(Exception ex) when(IsFileError(ex)){Errors.Add("目录或共享事件读取失败　"+ex.Message);}
        foreach(var message in Errors)GameLogger.Info("NPC-EVENT",message);
        if(entries.Count==0)return;
        N.SceneReleased=()=>lastMap=-1;
        NativeFieldService.OnEnterField=EnterMap;
        var lookup=F.Patches.FUN_0206F570;
        F.Patches.FUN_0206F570=c=>
        {
            // 02064AD4 的交谈分支此时 R4 仍为原版选中的节点。不能只按局部号接管。
            if(c.R14!=0x02064B0B || Find((int)c.R1) is not {} entry || talking || WanMultiplayer.IsActive ||
               !NativeGameActions.Ready || !N.IsOwnedInteraction(entry.Local,c.R4))
            {
                lookup(c);
                return;
            }
            var npc=entry.Character;
            var options=npc.Options.Select((choice,i)=>new GameDialogs.Option(i,choice.Text)).ToArray();
            var saved=(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q);
            uint node=c.R4;
            bool shown=false;
            int previous=-1;
            talking=true;
            try
            {
                previous=N.FacePlayerForTalk(c,entry.Local,node);
                if(!NativeGameActions.Ready)return;
                shown=CommonEvents.Choose(c,npc,npc.Greeting,options,out int index);
                if(shown && (uint)index<options.Length && NativeGameActions.Ready && !WanMultiplayer.IsActive && N.IsOwnedInteraction(entry.Local,node))
                    CommonEvents.Run(c,npc,npc.Options[index],entry.Events);
            }
            finally
            {
                talking=false;
                N.RestoreTalkDirection(c,entry.Local,node,previous);
                if(NativeGameActions.Ready)(c.R0,c.R1,c.R2,c.R3,c.R12,c.R14,c.N,c.Z,c.C,c.V,c.Q)=saved;
            }
            if(!NativeGameActions.Ready)return;
            if(!shown){lookup(c);return;}
            // 返回空定义走 02064D62 的已处理分支，避免紧接着播放原版 TEXT。
            c.R0=0;
        };
    }
}
