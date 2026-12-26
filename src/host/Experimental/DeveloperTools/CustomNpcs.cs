using LibRecomp;
using MetalMax3.NativeGame.Service;
using N=MetalMax3.NativeGame.Service.NativeNpcService;
using R=MetalMax3.Experimental.DialogueEvents.CustomNpcRegistry;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    // UI 只传局部号与打开页面时看到的节点，实际写入前重新核验所有权。
    private static string CustomNpcs(RecompContext c,string[] args)
    {
        var scene=N.Current();
        var rows=new List<string>();
        string Clean(string s)=>s.Replace('\t',' ').Replace('\r',' ').Replace('\n',' ');
        void Note(string s)=>rows.Add($"head\t{Clean(s)}\t—");
        Note(PlayerPosition(NativeMapService.Current));
        string op=args[0];
        if(op=="actors")
        {
            foreach(var error in R.Errors)Note(error);
            foreach(int i in Enumerable.Range(0,R.All.Count).OrderBy(i=>R.All[i].Config.Map!=scene.Map))
            {
                var item=R.All[i];
                var cfg=item.Config;
                var state=scene.Map==cfg.Map && N.Owns(scene,item.Local)?"● 在场":scene.Map!=cfg.Map?"其他地图":"未生成";
                rows.Add($"actor|{i}\t{state}　#{item.Local}　{item.Character.Name}　{cfg.Id}　地图 #{cfg.Map}\t编辑");
                if(scene.Map==cfg.Map && item.Status.Length>0)Note(item.Status);
            }
            if(R.All.Count==0)Note("没有已注册的角色，请检查 data/extensions/npcs");
            return Table($"当前地图 #{scene.Map}　本图 {R.All.Count(e=>e.Config.Map==scene.Map)}/{N.ExtraCount} 人","",rows);
        }
        int Num(int i)=>int.Parse(args[i]);
        // 配置启动后只读排列。地图之间可复用 local，动作携带的是注册表索引。
        int index=Num(1);
        if((uint)index>=R.All.Count)return "配置已变化，请刷新";
        var entry=R.All[index];
        int local=entry.Local;
        var p=entry.Config;
        var npc=entry.Character;
        var obj=scene.Objects.GetValueOrDefault(local);
        bool owned=scene.Map==p.Map && N.Owns(scene,local);
        if(op=="actorpreview")
        {
            // 只演示主菜单。忽略返回选项，绝不分派事件。
            bool shown=DialogueEvents.CommonEvents.Choose(c,npc,npc.Greeting,npc.Options.Select((o,i)=>new Ui.GameDialogs.Option(i,o.Text)).ToArray(),out _);
            return shown?"预览结束":"预览窗口不可用";
        }
        if(op!="actor")
        {
            if(scene.Map!=p.Map)return "请先切换到角色所属地图";
            string? result;
            if(op=="actornew")result=R.Create(c,entry,Num(2));
            else if(op=="actorplace")result=R.Create(c,entry);
            else if(!owned || obj==null || obj.Node!=(uint)Num(2))result="对象已变化，请刷新";
            else
            {
                var target=new N.Target(p.Map,local,obj.Node);
                switch(op)
                {
                    case "actordrop":result=N.SpawnOrRemove(c,local,true,expected:obj.Node);break;
                    case "actorsave":result=entry.Save(obj);break;
                    case "actorturn":result=N.Control(c,target,N.Operation.Turn,Num(3));break;
                    case "actorlook":
                        result=N.Control(c,target,N.Operation.Costume,Num(3));
                        if(result==null)entry.Model=Num(3);
                        break;
                    case "actormove":
                        if(!NativeLandingService.TryGround(c,scene,new(Num(3),Num(4),Num(5)),out var dest,out var reason,obj.Node))result=reason;
                        else if(NativeMapService.Party().Any(m=>m.Point is {} v && Math.Abs((long)v.X-dest.X)<2200 && Math.Abs((long)v.Z-dest.Z)<2200))
                            result="队伍占用落点";
                        else result=N.Control(c,target,N.Operation.Move,point:dest);
                        break;
                    default:return "未知操作";
                }
            }
            if(!NativeGameActions.Ready)return "调用中断";
            Note(result??"已执行");
            scene=N.Current(); owned=N.Owns(scene,local); obj=scene.Objects.GetValueOrDefault(local); p=entry.Config;
        }
        rows.Add($"actors\t{npc.Id}　地图 #{p.Map}　{(N.IsExtra(p.Map,local)?"扩展":"旧载体")} #{local}\t返回");
        Note($"配置 XYZ　{p.X} / {p.Y} / {p.Z}　外观 #{p.Model}　自动生成 {(p.AutoSpawn?"开":"关")}");
        if(scene.Map==p.Map && scene.Valid)
        {
            if(owned && obj!=null)
            {
                string key=$"{index}|{obj.Node}";
                rows.Add($"actormove|{key}\tX / Y / Z\t移动\t{obj.X}\t{obj.Y}\t{obj.Z}");
                rows.Add($"actorturn|{key}\t朝向　0 南 1 西 2 北 3 东\t转身\t{obj.Direction}");
                rows.Add($"actorlook|{key}\t外观 TEX 编号\t换装\t{entry.Model}");
                rows.Add($"actorsave|{key}\t将现场位置、方向和外观写入 npc.json，启用自动生成\t保存");
                rows.Add($"actordrop|{key}\t本次离场，下次进图按配置生成\t回收");
                foreach(var alt in N.All.Where(x=>x.Map==p.Map && x.Data is {Texture.Length:>0} && x.Data.Model!=entry.Model).DistinctBy(x=>x.Data!.Model).Take(6))
                    rows.Add($"actorlook|{key}|{alt.Data!.Model}\t{Clean(alt.Name)}　#{alt.Data.Model}\t试穿");
            }
            else if(obj==null)
            {
                rows.Add($"actornew|{index}\t在玩家身边　0 南 1 西 2 北 3 东\t创建\t2");
                rows.Add($"actorplace|{index}\t按配置位置生成\t创建");
            }
            else Note("编号被原版或未认领对象占用，禁止编辑");
        }
        rows.Add($"actorpreview|{index}\t{Clean(npc.Greeting!)}　预览将关闭工具，不执行奖励\t预览");
        foreach(var option in npc.Options)
        {
            if(option.EventId==0){Note(option.Text+" → 结束");continue;}
            var ev=entry.Events[option.EventId];
            Note($"{option.Text} → #{ev.Id}　{ev.Action??"对话"}　{ev.Text}");
            if(ev.ItemId!=null)Note($"物品 #{ev.ItemId} × {ev.Amount}");
        }
        return Table(npc.Name,"",rows);
    }
}
