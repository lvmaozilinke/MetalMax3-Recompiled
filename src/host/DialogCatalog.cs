using System.IO;
using System.Text.Json;

namespace MetalMax3;

internal static class DialogCatalog
{
    internal sealed record Match(string Npc, string? MessageId, string? Caller, string? Function);
    internal sealed record Option(int NativeResult, string Label);
    internal sealed record Entry(string Title, string Text, Match[] Matches, Option[]? Options, int? CancelResult, bool EndsConversation)
    {
        public string? Word { get; init; }

        internal string DisplayText => string.IsNullOrWhiteSpace(Word) ? Text : Word;
    }
    internal sealed record Document(int Version, Entry[] Dialogues);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string ResourcePrefix = "DialogContent/";
    private static readonly string OverrideRoot = Path.Combine(AppContext.BaseDirectory, "data", "dialogs");
    private static readonly bool UseOverrides = Environment.GetEnvironmentVariable("MM3_DIALOG_OVERRIDES") == "1";
    private static readonly Dictionary<string, string> Resources = typeof(DialogCatalog).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
        .ToDictionary(name => Normalize(name[ResourcePrefix.Length..]), StringComparer.OrdinalIgnoreCase);

    internal static T? Load<T>(string scene, string interaction) where T : class =>
        Load<T>(Path.Combine(scene, interaction + ".json"));

    internal static IEnumerable<string> NpcFiles()
    {
        var paths = new HashSet<string>(Resources.Keys.Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);
        if (UseOverrides && Directory.Exists(OverrideRoot))
        {
            foreach (string path in Directory.EnumerateFiles(OverrideRoot, "*.json", SearchOption.AllDirectories))
                paths.Add(Normalize(Path.GetRelativePath(OverrideRoot, path)));
        }
        return paths.Order(StringComparer.OrdinalIgnoreCase);
    }

    internal static T? Load<T>(string relativePath) where T : class
    {
        string key = Normalize(relativePath);
        string? overridePath = UseOverrides ? Path.Combine(OverrideRoot, key) : null;
        try
        {
            // 调试文件以相对路径覆盖同名内置资源。发布版直接从程序集读取。
            using Stream? stream = overridePath is not null && File.Exists(overridePath)
                ? File.OpenRead(overridePath)
                : Resources.TryGetValue(key, out string? resource)
                    ? typeof(DialogCatalog).Assembly.GetManifestResourceStream(resource)
                    : null;
            return stream is null ? null : JsonSerializer.Deserialize<T>(stream, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            GameLogger.Info("DIALOG-CONFIG", $"{key}: {ex.Message}");
            return null;
        }
    }

    private static string Normalize(string path) => path.Replace((char)92, '/');
}
