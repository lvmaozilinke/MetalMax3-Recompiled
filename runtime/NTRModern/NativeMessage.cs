using Memory = NTRModern.ARM9.Memory;

namespace NTRModern;

/// <summary>Adds messages to the native dialog path using the game's font codes.</summary>
public static class NativeMessage
{
    private const uint CustomPrefix = 0x7F100000u;
    // FUN_0205CEA8 allocates 0x800 bytes, including the trailing zero.
    private const int MaxGlyphs = 1023;
    private static readonly Dictionary<uint, ushort[]> Messages = new();

    /// <summary>Registers font code units. Use 0x000A for a line break.</summary>
    public static uint Register(ushort key, ReadOnlySpan<ushort> glyphs)
    {
        if (glyphs.IsEmpty || glyphs.Length > MaxGlyphs || glyphs.Contains((ushort)0))
            throw new ArgumentException("Invalid native message length or terminator.", nameof(glyphs));

        uint id = CustomPrefix | key;
        lock (Messages)
            Messages.Add(id, glyphs.ToArray());
        return id;
    }

    /// <summary>Copies a registered message into the game's own dialog buffer.</summary>
    public static bool TryWrite(uint id, uint buffer)
    {
        if ((id & 0xFFFF0000u) != CustomPrefix) return false;

        ushort[]? glyphs;
        lock (Messages)
            Messages.TryGetValue(id, out glyphs);
        if (glyphs == null) return false;

        foreach (ushort glyph in glyphs)
        {
            Memory.Poke<ushort>(buffer) = glyph;
            buffer += 2;
        }
        Memory.Poke<ushort>(buffer) = 0;
        return true;
    }
}
