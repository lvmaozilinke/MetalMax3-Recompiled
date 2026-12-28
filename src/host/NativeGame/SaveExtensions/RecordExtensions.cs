using System.Text.Json;

namespace MetalMax3;

/// <summary>记忆中心扩展。与即时槽共用模块协议，生命周期独立。</summary>
internal static class RecordExtensions
{
    private sealed record Handler(int Version, Func<JsonElement> Capture, Action Reset, Action<int, JsonElement> Restore);
    private static readonly Dictionary<string, Handler> handlers = new();
    private static readonly HashSet<string> blocked = new();

    internal static void Begin()
    {
        handlers.Clear();
        blocked.Clear();
    }

    internal static void Register(string id, int version, Func<JsonElement> capture, Action reset, Action<int, JsonElement> restore)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (id == "mm3.subjobs") throw new ArgumentException("副职业使用独立记录");
        handlers.Add(id, new(version, capture, reset, restore));
        reset();
    }

    internal static Dictionary<string, SaveExtensions.Part>? Capture(Dictionary<string, SaveExtensions.Part>? old)
    {
        if (handlers.Count == 0) return old;
        var result = old == null ? new Dictionary<string, SaveExtensions.Part>() : new(old);
        foreach (var (id, h) in handlers)
        {
            if (blocked.Contains(id) || (result.TryGetValue(id, out var part) && part.Version > h.Version)) continue;
            result[id] = new(h.Version, h.Capture().Clone());
        }
        return result;
    }

    internal static void Restore(Dictionary<string, SaveExtensions.Part>? parts)
    {
        blocked.Clear();
        foreach (var (id, h) in handlers)
        {
            h.Reset();
            if (parts == null || !parts.TryGetValue(id, out var part)) continue;
            try
            {
                if (part.Version > h.Version) throw new InvalidDataException("数据版本过高");
                h.Restore(part.Version, part.Data);
            }
            catch (Exception ex)
            {
                blocked.Add(id);
                h.Reset();
                Console.Error.WriteLine($"[RECORD] {id} 载入失败，保留原数据。{ex.Message}");
            }
        }
    }
}
