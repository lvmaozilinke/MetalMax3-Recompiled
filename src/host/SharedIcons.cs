namespace MetalMax3;

// These keys correspond to the shared res/static/icons/ URL in RmlUi.
internal static class SharedIcons
{
    private static readonly Lazy<HashSet<string>> Overrides = new(FindOverrides);

    internal static string Resolve(string key, string fallback) =>
        Overrides.Value.Contains(key) || UiBridge.mm3_ui_has_icon(key) != 0 ? key : fallback;

    internal static string ItemHeader(string key)
    {
        string header = key + "_header", title = key + "_title";
        if (Overrides.Value.Contains(header)) return header;
        if (Overrides.Value.Contains(title)) return title;
        return Resolve(header, Resolve(title, key));
    }

    private static HashSet<string> FindOverrides()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in new[] { "data/resources/static/icons", "resources/static/icons", "data/battle_menu" })
        {
            string dir = Path.Combine(AppContext.BaseDirectory, relative);
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (string file in Directory.EnumerateFiles(dir, "*.png"))
                    names.Add(Path.GetFileNameWithoutExtension(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[SharedIcons] {e.Message}");
            }
        }
        return names;
    }
}
