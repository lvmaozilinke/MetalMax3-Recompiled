using System.Text.Json;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private sealed record JobData(uint Exp, byte[]? Uses, int? Level = null);
    private sealed record MemberData(int Job, JobData[] Jobs);
    private static Member[]? staged;

    internal static void RegisterSaveData()
    {
        staged = null;
        if (!installed || !Growth)
            return;
        SaveExtensions.Register("mm3.subjobs", 1, CaptureProgress, () =>
        {
            staged = null;
            ResetGrowth();
        }, ReadProgress);
    }

    // Host slots can only be captured during free movement. No combat or menu state.
    private static JsonElement EmptyProgress() => SerializeMembers(Members.Select(_ => new Member()));
    private static JsonElement CaptureProgress() => SerializeMembers(Members);
    private static JsonElement SerializeMembers(IEnumerable<Member> members) =>
        JsonSerializer.SerializeToElement(members.Select(m => new MemberData(m.Job,
            m.Jobs.Select(j => new JobData(j.Exp, j.Initialized ? j.Remaining : null, LevelAt(j.Exp))).ToArray())).ToArray());

    private static void ReadProgress(int version, JsonElement data) => staged = DecodeProgress(version, data);

    private static Member[] DecodeProgress(int version, JsonElement data)
    {
        var saved = data.Deserialize<MemberData[]>();
        if (version != 1 || saved == null || saved.Length != Members.Length)
            throw new InvalidDataException("副职业存档版本或角色数量不符");
        var next = new Member[Members.Length];
        for (int i = 0; i < next.Length; ++i)
        {
            var source = saved[i];
            if (source == null || (uint)source.Job >= Names.Length || source.Jobs?.Length != Names.Length)
                throw new InvalidDataException("副职业编号或职业数量不符");
            var member = next[i] = new Member { Job = source.Job };
            for (int j = 0; j < Names.Length; ++j)
            {
                var entry = source.Jobs[j];
                if (entry == null || (entry.Level.HasValue && entry.Level != LevelAt(entry.Exp)) || entry.Exp > 9_999_999 ||
                    entry.Uses is { } counts && (counts.Length != 9 || counts.Any(n => n > 99)))
                    throw new InvalidDataException("副职业经验或技能次数无效");
                var target = member.Jobs[j];
                target.Exp = entry.Exp;
                if (entry.Uses == null) continue;
                entry.Uses.CopyTo(target.Remaining, 0);
                target.Initialized = true;
            }
        }
        return next;
    }

    // SaveExtensions.Restore runs before MachineState.Restore resets the loadout.
    private static void ApplySnapshot()
    {
        if (staged == null) return;
        staged.CopyTo(Members, 0);
        staged = null;
    }
}
