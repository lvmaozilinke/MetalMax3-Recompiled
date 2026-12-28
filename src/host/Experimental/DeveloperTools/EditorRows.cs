using LibRecomp;
using MetalMax3.NativeGame.Entity.Item;
using MetalMax3.NativeGame.Service;
using F = RecompiledFuncs.ARM9.Funcs;
using Actions = MetalMax3.NativeGame.Service.NativeGameActions;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    // 只覆盖同一角色、槽位与技能组合。不向第九格之后写入。
    private static readonly BattleSkill[,] limits = new BattleSkill[9,TotalSlots];
    internal static void InstallLimits()
    {
        Array.Clear(limits);
        var original = F.Patches.FUN_02076AA4;
        F.Patches.FUN_02076AA4 = ctx =>
        {
            uint id = ctx.R0, slot = ctx.R1;
            original(ctx);
            if (!Actions.Ready || id >= 9 || slot >= BattleSkillSlots.Count || WanMultiplayer.IsActive) return;
            var limit = limits[id,slot];
            if (limit.Uses > 0 && limit.Id == BattleSkillSlots.Get(id,(int)slot).Id) ctx.R0 = limit.Uses;
        };
    }

    // 每行依次传命令、显示名、按钮、输入值。命令快照用于保存前复核。
    private static string Table(string title,string columns,IEnumerable<string> rows) =>
        "@rows\nhead\t"+title+"\t操作\t"+columns+"\n"+string.Join("\n",rows);

    private static string Bag(int category,string notice="")
    {
        var bag=NativeInventoryService.FromLiveRam();
        var list=category switch {0=>bag.Recovery,1=>bag.Battle,2=>bag.Special,_=>bag.Equipment};
        var rows=list.Where(i=>!i.IsEmpty).Select(i=>
            $"savebag|{category}|{i.Slot}|{i.ItemId}|{i.Quantity}\t{i.Slot:D2}　#{i.ItemId} {NativeItemCatalog.GetName(i.ItemId)}\t保存\t{i.Quantity}");
        return Table(notice+"　快捷栏 "+string.Join(" / ",NativeItemShortcutService.GetRegisteredItemIds()),"数量",rows);
    }

    private static string Skills(RecompContext ctx,int position,string note="")
    {
        var player=NativePlayerService.Read(position);
        if(player==null) return "队员不存在";
        var rows=new List<string>();
        for(int slot=0;slot<TotalSlots;slot++)
        {
            var s=GetSkill(player.Id,slot);
            var limit=limits[player.Id,slot];
            int maximum=slot<ActiveSlots && s.Id is >0 and <=76 ? Actions.Call(ctx,F.FUN_02076AA4,player.Id,slot) : 0;
            if(!Actions.Ready) return "读取中断";
            string label=s.Id==0?"空位":$"#{s.Id} {NativeSkillService.Find(s.Id)?.Name}"+(slot<ActiveSlots?$"　上限 {maximum}":"　后备");
            rows.Add($"saveskill|{position}|{player.Id}|{slot}|{s.Id}|{s.Uses}\t第 {slot+1} 格　{label}\t保存\t{s.Id}\t{s.Uses}\t{(limit.Id==s.Id?limit.Uses:0)}");
        }
        return Table(note+$"角色 #{player.Id}","技能 ID\t剩余\t上限",rows);
    }
}
