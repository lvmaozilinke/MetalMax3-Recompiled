using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MetalMax3.NativeGame.Service;

/// <summary>从 ROM 导出的 NPC 白话目录，按原版消息 ID 查询静态正文。</summary>
internal static class NpcDialogueCatalog
{
    private const string ResourceName = "NpcDialogueCatalog.json";
    private static readonly Regex UnresolvedCode = new(@"<[0-9A-Fa-f]{4}>", RegexOptions.CultureInvariant);
    private static readonly Lazy<Dictionary<uint, string>> Messages = new(Load);

    internal static int Count => Messages.Value.Count;

    internal static string? Find(uint messageId) => Messages.Value.GetValueOrDefault(messageId);

    private static Dictionary<uint, string> Load()
    {
        var messages = new Dictionary<uint, string>();
        var rejected = new HashSet<uint>();
        try
        {
            using var stream = typeof(NpcDialogueCatalog).Assembly.GetManifestResourceStream(ResourceName)
                ?? throw new InvalidDataException($"缺少资源 {ResourceName}");
            using var document = JsonDocument.Parse(stream);
            foreach (var entry in document.RootElement.GetProperty("messages").EnumerateArray())
            {
                string? id = entry.GetProperty("id").GetString();
                if (id is null || !id.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
                    !uint.TryParse(id.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint messageId))
                    continue;

                string? word = entry.GetProperty("word").GetString();
                // 缺字和动态参数尚未解析，交给原版文字系统处理。
                if (string.IsNullOrWhiteSpace(word) || UnresolvedCode.IsMatch(word) ||
                    (messages.TryGetValue(messageId, out string? previous) && previous != word))
                {
                    rejected.Add(messageId);
                    messages.Remove(messageId);
                    continue;
                }
                if (!rejected.Contains(messageId)) messages.TryAdd(messageId, word);
            }
            GameLogger.Info("NPC-DIALOG", $"加载静态对白 {messages.Count} 条，原版处理 {rejected.Count} 个消息 ID");
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            GameLogger.Info("NPC-DIALOG", $"对白目录加载失败：{ex.Message}");
            messages.Clear();
        }
        return messages;
    }
}
