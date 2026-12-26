using System.Text.Json;

namespace MetalMax3.NativeGame.Service;

/// <summary>合并中文版 ARM9 020E6D48，每条 14 字节，0 为未装备。</summary>
internal static class NativeSkillService
{
    internal sealed record Skill(int Id,string Name,int Text,int Action,int Level,int Flag,int Base,int Step,string Raw);
    internal static readonly IReadOnlyList<Skill> All = Load();
    internal static Skill? Find(int id) => id>0 && id<=All.Count ? All[id-1] : null;
    private static Skill[] Load()
    {
        using var data=typeof(NativeSkillService).Assembly.GetManifestResourceStream("NativeSkillCatalog.json")!;
        return JsonSerializer.Deserialize<Skill[]>(data)!;
    }
}
