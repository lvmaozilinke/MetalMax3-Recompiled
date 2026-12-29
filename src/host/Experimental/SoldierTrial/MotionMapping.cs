using RecompiledFuncs.ARM9;
using M = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private sealed record Motion(byte First, byte Second, int Loop, ushort[] Frames, ushort[]? Female);
    private sealed record Playback(uint Sprite, uint Clip, int Loop, ushort[] Frames, ushort[] Pictures,
        NTRModern.BattleSprite?[]? Imports = null)
    {
        public NTRModern.BattleSprite? Visible;
    }
    private static readonly Playback?[] playing = new Playback?[4];

    private static void InstallMotions()
    {
        var draw = Funcs.Patches.FUN_0206E464;
        Funcs.Patches.FUN_0206E464 = ctx =>
        {
            // ED18 iterates six parts. Keep the shadow (part zero) and tag only this actor's body.
            if (NTRModern.BattleSprite.Enabled && !Multiplayer && ctx.R14 == 0x0206EDA7 && ctx.R4 is > 0 and < 6)
            {
                foreach (var p in playing)
                {
                    if (p?.Visible is not { } image || p.Sprite != ctx.R5) continue;
                    var previous = NTRModern.BattleSprite.Drawing;
                    NTRModern.BattleSprite.Drawing = image;
                    try { draw(ctx); }
                    finally { NTRModern.BattleSprite.Drawing = previous; }
                    return;
                }
            }
            draw(ctx);
        };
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
                    p.Visible = frame < 0 ? null : p.Imports?[frame];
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

    internal static uint ResolveMotion(uint visual, uint requested)
    {
        uint actor = M.Peek<byte>(visual + 0x6D);
        if (actor >= 4) return requested;
        playing[actor] = null;
        if (!Eligible(actor)) return requested;
        uint action = M.Peek<uint>(visual + 0x84);
        uint sprite = M.Peek<uint>(visual + 0x38);
        if (action == 0 || M.Peek<byte>(action) != 5 ||
            M.Peek<byte>(action + 6) != actor + 1 || M.Peek<ushort>(action + 2) is < 4 or (> 52 and < 58) or > 61)
            return requested;
        var art = BattleEffects.Trigger((int)ActorId(actor), M.Peek<ushort>(action + 2), (int)requested);
        int? pose = art?.Pose;
        Motions.TryGetValue(requested, out var motion);
        if (sprite == 0 || (pose == null && art?.Sequence is not { Length: > 0 } && (!installed || motion == null))) return requested;
        uint table = M.Peek<uint>(sprite + 0xA8);
        if (table == 0) return requested;
        uint count = M.Peek<ushort>(table);
        if (count > 256) return requested;
        uint clip = 0, original = 0, custom = 0;
        for (uint i = 0; i < count; i++)
        {
            uint entry = table + 8 + 0x84 * i;
            byte id = M.Peek<byte>(entry);
            if (id == requested) original = entry;
            if (id == pose) custom = entry;
            if (motion != null && (id == motion.First || (clip == 0 && id == motion.Second))) clip = entry;
        }
        // Resolve every source frame against this sprite, never against another actor's picture IDs.
        ushort[]? sequence = null;
        NTRModern.BattleSprite?[]? imports = null;
        if (art?.Sequence is { Length: > 0 } keys)
        {
            sequence = new ushort[keys.Length];
            for (int k = 0; k < keys.Length; k++)
            {
                var key = keys[k];
                if (key.Motion == -1)
                {
                    imports ??= new NTRModern.BattleSprite?[keys.Length];
                    imports[k] = art.Sprites[key.Frame];
                    continue;
                }
                uint image = 0;
                for (uint j = 0; j < count; j++)
                {
                    uint entry = table + 8 + 0x84 * j;
                    if (M.Peek<byte>(entry) == key.Motion && key.Frame <= M.Peek<byte>(entry + 1))
                    {
                        image = entry + 4 + (uint)key.Frame * 4;
                        break;
                    }
                }
                if (image == 0) { sequence = null; imports = null; break; }
                sequence[k] = M.Peek<ushort>(image);
            }
        }
        // Keep the native clip and all its timing/event words. Only substitute picture indices.
        if (original != 0)
        {
            if (sequence == null && (custom == 0 || custom == original)) return requested;
            int n = M.Peek<byte>(original + 1) + 1, m = sequence?.Length ?? (M.Peek<byte>(custom + 1) + 1);
            if (n > 32 || m > 32) return requested;
            var timing = new ushort[n];
            var images = new ushort[n];
            var overlays = imports == null ? null : new NTRModern.BattleSprite?[n];
            for (int i = 0; i < n; i++)
            {
                timing[i] = M.Peek<ushort>(original + 6 + (uint)i * 4);
                int index = i * m / n;
                if (overlays != null) overlays[i] = imports![index];
                images[i] = overlays?[i] != null ? M.Peek<ushort>(original + 4 + (uint)i * 4) :
                    sequence?[index] ?? M.Peek<ushort>(custom + 4 + (uint)index * 4);
            }
            int loop = M.Peek<byte>(original + 3) == 0 ? -1 : M.Peek<byte>(original + 2);
            if (loop < n) playing[actor] = new(sprite, original, loop, timing, images, overlays);
            return requested;
        }
        // A packaged sequence can use the native fallback clip as a timing carrier
        // even when the subjob feature is disabled. Never replace an unbound action.
        if (motion == null || (!installed && sequence == null && custom == 0)) return requested;
        if (custom != 0 && M.Peek<byte>(custom + 1) is >= 1 and <= 31) clip = custom;
        if (clip == 0) return requested;
        var frames = M.Peek<byte>(Player(ActorId(actor)) + 12) >= 9 && motion.Female != null
            ? motion.Female : motion.Frames;
        int last = M.Peek<byte>(clip + 1);
        if (last is < 1 or > 31) return requested;
        var pictures = new ushort[frames.Length];
        var skins = imports == null ? null : new NTRModern.BattleSprite?[frames.Length];
        int strikes = frames.Count(x => (x & 0x300) == 0x100);

        for (int i = 0; i < pictures.Length; i++)
        {
            if (skins != null) skins[i] = imports![i * imports.Length / pictures.Length];
            if (sequence != null && skins?[i] == null)
            {
                pictures[i] = sequence[i * sequence.Length / pictures.Length];
                continue;
            }
            int part = strikes > 1 ? i * strikes % frames.Length : i;
            int index = part * (last + 1) / frames.Length;
            if ((frames[i] & 0x300) == 0x100)
            {
                for (int k = 0; k <= last; k++)
                    if ((M.Peek<byte>(clip + 7 + (uint)k * 4) & 3) == 1) { index = k; break; }
            }
            pictures[i] = M.Peek<ushort>(clip + 4 + (uint)index * 4);
        }
        playing[actor] = new(sprite, clip, motion.Loop, frames, pictures, skins);
        return M.Peek<byte>(clip);
    }
}
