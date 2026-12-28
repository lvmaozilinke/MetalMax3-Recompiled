using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private sealed record Motion(byte First, byte Second, int Loop, ushort[] Frames, ushort[]? Female);
    private sealed record Playback(uint Sprite, uint Clip, int Loop, ushort[] Frames, ushort[] Pictures);
    private static readonly Playback?[] playing = new Playback?[4];

    private static void InstallMotions()
    {
        var animate = Funcs.Patches.FUN_020C499C;
        Funcs.Patches.FUN_020C499C = ctx =>
        {
            if (Fresh && !Multiplayer && ctx.R14 == 0x020A3BC7)
                ctx.R1 = ResolveMotion(ctx.R0, ctx.R1);
            animate(ctx);
        };
        // Any native clip change (including idle and damage) ends the old binding.
        var start = Funcs.Patches.FUN_0206BBC8;
        Funcs.Patches.FUN_0206BBC8 = ctx =>
        {
            if (Fresh)
                for (int i = 0; i < playing.Length; i++)
                    if (playing[i] is { } p && p.Sprite == ctx.R0 &&
                        (ctx.R14 != 0x020C49C9 || ctx.R1 != M.Peek<byte>(p.Clip)))
                        playing[i] = null;
            start(ctx);
        };
        var step = Funcs.Patches.FUN_0206E914;
        Funcs.Patches.FUN_0206E914 = ctx =>
        {
            if (Fresh && !Multiplayer && ctx.R14 == 0x0206EE87)
            {
                foreach (var p in playing)
                {
                    if (p == null || ctx.R3 != p.Sprite + 0xB4 || ctx.R0 != p.Clip) continue;
                    int frame = M.Peek<ushort>(ctx.R3);
                    if (frame >= p.Frames.Length)
                        // FUN_0206EF28 can end a looping pose during the action.
                        frame = M.Peek<byte>(p.Clip + 3) != 0 ? p.Loop : -1;
                    if (frame < 0)
                    {
                        M.Poke<ushort>(ctx.R3) = (ushort)(M.Peek<byte>(p.Clip + 1) + 1);
                        byte loop = M.Peek<byte>(p.Clip + 3);
                        M.Poke<byte>(p.Clip + 3) = 0;
                        try { step(ctx); }
                        finally { M.Poke<byte>(p.Clip + 3) = loop; }
                        return;
                    }
                    // The native step reads exactly one four-byte frame. Supply its
                    // original event and duration with a picture from this sprite.
                    // Restore the shared resource immediately, before the next sprite.
                    uint address = p.Clip + 4 + (uint)frame * 4;
                    uint saved = M.Peek<uint>(address);
                    byte last = M.Peek<byte>(p.Clip + 1);
                    M.Poke<ushort>(ctx.R3) = (ushort)frame;
                    M.Poke<byte>(p.Clip + 1) = (byte)(p.Frames.Length - 1);
                    M.Poke<uint>(address) = p.Pictures[frame] | ((uint)p.Frames[frame] << 16);
                    try { step(ctx); }
                    finally
                    {
                        M.Poke<uint>(address) = saved;
                        M.Poke<byte>(p.Clip + 1) = last;
                    }
                    return;
                }
            }
            step(ctx);
        };
    }

    private static uint ResolveMotion(uint visual, uint requested)
    {
        uint actor = M.Peek<byte>(visual + 0x6D);
        if (actor >= 4) return requested;
        playing[actor] = null;
        if (!Motions.TryGetValue(requested, out var motion) || !Eligible(actor)) return requested;
        uint action = M.Peek<uint>(visual + 0x84);
        uint sprite = M.Peek<uint>(visual + 0x38);
        if (action == 0 || sprite == 0 || M.Peek<byte>(action) != 5 ||
            M.Peek<byte>(action + 6) != actor + 1 || M.Peek<ushort>(action + 2) is < 4 or (> 52 and < 58) or > 61)
            return requested;
        uint table = M.Peek<uint>(sprite + 0xA8);
        if (table == 0) return requested;
        uint count = M.Peek<ushort>(table);
        if (count > 256) return requested;
        uint clip = 0;
        for (uint i = 0; i < count; i++)
        {
            uint entry = table + 8 + 0x84 * i;
            byte id = M.Peek<byte>(entry);
            if (id == requested) return requested;
            if (id == motion.First || (clip == 0 && id == motion.Second)) clip = entry;
        }
        if (clip == 0) return requested;
        var frames = M.Peek<byte>(Player(ActorId(actor)) + 12) >= 9 && motion.Female != null
            ? motion.Female : motion.Frames;
        int last = M.Peek<byte>(clip + 1);
        if (last is < 1 or > 31) return requested;
        var pictures = new ushort[frames.Length];
        int strikes = frames.Count(x => (x & 0x300) == 0x100);

        for (int i = 0; i < pictures.Length; i++)
        {
            int part = strikes > 1 ? i * strikes % frames.Length : i;
            int index = part * (last + 1) / frames.Length;
            if ((frames[i] & 0x300) == 0x100)
            {
                for (int k = 0; k <= last; k++)
                    if ((M.Peek<byte>(clip + 7 + (uint)k * 4) & 3) == 1) { index = k; break; }
            }
            pictures[i] = M.Peek<ushort>(clip + 4 + (uint)index * 4);
        }
        playing[actor] = new(sprite, clip, motion.Loop, frames, pictures);
        return M.Peek<byte>(clip);
    }
}
