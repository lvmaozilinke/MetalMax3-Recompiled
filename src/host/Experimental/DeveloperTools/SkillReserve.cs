using MetalMax3.NativeGame.Service;
using System.Text.Json;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    private const int TotalSlots=20;
    private const int ActiveSlots=BattleSkillSlots.Count;
    private static readonly BattleSkill[,] reserve=new BattleSkill[9,TotalSlots-ActiveSlots];
    private static BattleSkill GetSkill(uint actor,int slot) => slot<ActiveSlots ? BattleSkillSlots.Get(actor,slot) : reserve[actor,slot-ActiveSlots];
    private static void PutSkill(uint actor,int slot,BattleSkill skill)
    {
        if(slot<ActiveSlots) BattleSkillSlots.Set(actor,slot,skill);
        else reserve[actor,slot-ActiveSlots]=skill.Id==0?default:skill;
    }

    // 与快照内容绑定，不向 ROM 角色结构或即时存档尾部追加数据。
    private sealed record Slot(int Actor,int Index,BattleSkill Skill,BattleSkill Limit);
    internal static void RegisterSaveData() => SaveExtensions.Register("dev.skills",1,CaptureSlots,
        () => { Array.Clear(reserve); Array.Clear(limits); },RestoreSlots);

    private static JsonElement CaptureSlots()
    {
        var slots=new List<Slot>();
        for(int actor=0;actor<9;actor++)
            for(int i=0;i<TotalSlots;i++)
            {
                var skill=i<ActiveSlots?default:GetSkill((uint)actor,i);
                if(skill.Id!=0 || limits[actor,i].Uses!=0) slots.Add(new(actor,i,skill,limits[actor,i]));
            }
        return JsonSerializer.SerializeToElement(slots);
    }

    private static void RestoreSlots(int version,JsonElement data)
    {
        var slots=data.Deserialize<Slot[]>();
        if(slots==null || slots.Length>180 || slots.Any(s=>s==null || (uint)s.Actor>=9 || (uint)s.Index>=TotalSlots ||
            s.Skill.Id>76 || s.Skill.Uses>99 || s.Limit.Id>76 || s.Limit.Uses>99)) throw new InvalidDataException();
        foreach(var s in slots)
        {
            if(s.Index>=ActiveSlots) reserve[s.Actor,s.Index-ActiveSlots]=s.Skill;
            limits[s.Actor,s.Index]=s.Limit;
        }
        GameLogger.Info("DEV",$"已读取特技扩展 {slots.Length} 格");
    }
}
