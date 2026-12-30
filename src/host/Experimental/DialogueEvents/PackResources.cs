using System.Reflection;
using System.Text;

namespace MetalMax3.Experimental.DialogueEvents;

/// <summary>
/// 统一读取 DialogueEvents 配置：默认来自程序集嵌入资源，data/ 下同名文件优先覆盖。
/// 嵌入资源的 LogicalName 与相对路径一致（正斜杠），如 extensions/npcs/courier/npc.json。
/// </summary>
internal static class PackResources
{
    private static readonly Assembly Assembly = typeof(PackResources).Assembly;
    // %(RecursiveDir) 在 Windows 上带反斜杠，建立「正斜杠相对路径 → 实际资源名」映射，
    // 枚举和查询用归一化名，GetManifestResourceStream 用实际名。
    private static readonly Dictionary<string, string> Embedded =
        Assembly.GetManifestResourceNames().ToDictionary(n => n.Replace('\\', '/'), n => n, StringComparer.OrdinalIgnoreCase);

    internal static string DataRoot => Path.Combine(AppContext.BaseDirectory, "data");
    internal static string ExternalPath(string relative) =>
        Path.Combine(DataRoot, relative.Replace('/', Path.DirectorySeparatorChar));

    internal static string Relative(string externalPath) =>
        Path.GetRelativePath(DataRoot, externalPath).Replace('\\', '/');

    internal static bool HasEmbedded(string relative) => Embedded.ContainsKey(relative.Replace('\\', '/'));

    /// <summary>外部覆盖或嵌入资源任一存在即为 true。</summary>
    internal static bool Exists(string relative) =>
        File.Exists(ExternalPath(relative)) || HasEmbedded(relative);

    /// <summary>优先读 data/ 下的外部覆盖，否则读嵌入资源；都不存在返回 null。</summary>
    internal static string? ReadText(string relative)
    {
        string normalized = relative.Replace('\\', '/');
        string external = ExternalPath(normalized);
        try
        {
            if (File.Exists(external)) return File.ReadAllText(external);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            GameLogger.Info("NPC-EVENT", $"读取外部配置失败 {normalized}：{ex.Message}");
            return null;
        }
        return ReadEmbedded(normalized);
    }

    private static string? ReadEmbedded(string relative)
    {
        if (!Embedded.TryGetValue(relative.Replace('\\', '/'), out string? actual)) return null;
        using var stream = Assembly.GetManifestResourceStream(actual);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>确保外部路径存在（F8 保存写回时调用）：若只有嵌入资源则先导出一份到 data/。</summary>
    internal static void EnsureExternal(string relative)
    {
        string external = ExternalPath(relative);
        if (File.Exists(external)) return;
        string? text = ReadEmbedded(relative.Replace('\\', '/'));
        if (text is null) return;
        string? dir = Path.GetDirectoryName(external);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(external, text, new UTF8Encoding(false));
    }

    /// <summary>合并外部目录与嵌入资源中 prefix 下的直接子目录名。</summary>
    internal static IEnumerable<string> ListSubdirs(string prefix)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string externalDir = ExternalPath(prefix);
        if (Directory.Exists(externalDir))
            foreach (string d in Directory.GetDirectories(externalDir))
                names.Add(Path.GetFileName(d));
        string p = prefix.TrimEnd('/') + "/";
        foreach (string resource in Embedded.Keys)
        {
            if (!resource.StartsWith(p, StringComparison.OrdinalIgnoreCase)) continue;
            int slash = resource.IndexOf('/', p.Length);
            if (slash > p.Length) names.Add(resource[p.Length..slash]);
        }
        return names.Order(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>合并外部目录与嵌入资源中 prefix 下直接匹配 suffix 的文件相对路径。</summary>
    internal static IEnumerable<string> ListFiles(string prefix, string suffix)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string p = prefix.TrimEnd('/') + "/";
        string externalDir = ExternalPath(prefix);
        if (Directory.Exists(externalDir))
            foreach (string f in Directory.GetFiles(externalDir, "*" + suffix))
                paths.Add(p + Path.GetFileName(f));
        foreach (string resource in Embedded.Keys)
            if (resource.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                resource.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                resource.IndexOf('/', p.Length) == -1)
                paths.Add(resource);
        return paths.Order(StringComparer.OrdinalIgnoreCase);
    }
}
