using System.Text.Json;
using System.Text.Json.Serialization;

namespace MetalMax3.Experimental.DialogueEvents;

internal sealed record Choice(string Id, string Text, int EventId);
internal sealed record Npc(string Id, string Binding, string Name, Choice[] Options, string? Greeting = null);
internal sealed record CommonEvent(int Id, string Text, Choice[] Options, string? Action = null, int? ItemId = null, int Amount = 1, int Position = 0);
// 兼容旧配置中的 inspect，诊断只允许通过 --inspect-npc 开启。
internal sealed record DialogueCatalog(bool Enabled, Npc[] Npcs, CommonEvent[] Events, bool Inspect = false)
{
    /// <summary>按相对路径读取配置：data/ 下同名文件优先，否则读嵌入资源。</summary>
    public static DialogueCatalog? Load(string relative)
    {
        var text = PackResources.ReadText(relative);
        if (text == null) return null;
        try
        {
            var data = JsonSerializer.Deserialize<DialogueCatalog>(text, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true
            });
            if (data is not { Enabled: true }) return null;
            data.Validate();
            return data;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            GameLogger.Info("NPC-EVENT", $"配置无效，保留原版 {relative} {e.Message}");
            return null;
        }
    }

    internal void Validate()
    {
        static bool Valid(string s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Contains((char)0);
        var ids = new HashSet<int>();
        foreach (var ev in Events)
            if (ev == null || ev.Id <= 0 || !ids.Add(ev.Id) || !Valid(ev.Text, 256))
                throw new InvalidDataException("通用事件 ID 重复、无效或正文不合法");
        void Check(Choice[] options, int max, bool root)
        {
            var keys = new HashSet<string>();
            if (options.Length > max || (root && options.Length == 0)) throw new InvalidDataException("选项数量越界");
            foreach (var o in options)
                if (o == null || !Valid(o.Id,64) || !keys.Add(o.Id) || !Valid(o.Text,16) ||
                    (o.EventId != 0 && !ids.Contains(o.EventId)))
                    throw new InvalidDataException("选项无效、重复或引用了不存在的事件");
        }
        var names = new HashSet<string>();
        var bindings = new HashSet<string>();
        foreach (var npc in Npcs)
        {
            if (npc == null || !Valid(npc.Id,64) || !names.Add(npc.Id) || !Valid(npc.Name,16) ||
                !Valid(npc.Binding,16) || !bindings.Add(npc.Binding)) throw new InvalidDataException("NPC 或绑定重复、无效");
            Check(npc.Options, 3, true);
            if (npc.Greeting != null && !Valid(npc.Greeting, 48)) throw new InvalidDataException("菜单台词为空或超过 48 字");
        }
        foreach (var ev in Events)
        {
            Check(ev.Options, 5, false);
            if (ev.Action == null && ev.ItemId == null) continue;
            if (!ItemGift.Valid(ev) || ev.Options.Length != 0)
                throw new InvalidDataException($"事件 {ev.Id} 的动作、道具或选项不受支持");
        }
    }
}
