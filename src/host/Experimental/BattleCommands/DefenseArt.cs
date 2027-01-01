#if !ANDROID
using System.Drawing;
#endif
using NTRModern;
using RecompiledFuncs.ARM9;

namespace MetalMax3.Experimental;

internal static partial class BattleCommandBar
{
    private static readonly BattleSprite[]?[] defenders = new BattleSprite[4][];
    private const int DefenseFrameTicks = 6;
    private static long defenseStartFrame;
    private static readonly Dictionary<string, byte[][]?> defensePixels = new();

    private static byte[][]? DefensePixels(string key)
    {
        if (defensePixels.TryGetValue(key, out var pixels)) return pixels;
        foreach (bool external in new[] { true, false })
        foreach (string extension in new[] { ".mmfx", ".png" })
        {
            string file = key + extension;
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, "data", "resources", "static", "sprites", file);
                using var stream = external ? (File.Exists(path) ? File.OpenRead(path) : null) :
                    typeof(BattleCommandBar).Assembly.GetManifestResourceStream($"sprites/{file}");
                if (stream == null) continue;
                pixels = extension == ".mmfx" ? BattleEffects.ReadGuardFrames(stream) : ReadGuardPng(stream);
                GameLogger.Info("DefenseArt", $"{file}: {pixels.Length} frames");
                return defensePixels[key] = pixels;
            }
            catch (Exception e) { GameLogger.Warn("DefenseArt", $"{file}: {e.Message}"); }
        }
        return defensePixels[key] = null;
    }

    private static byte[][] ReadGuardPng(Stream stream)
    {
#if ANDROID
        throw new PlatformNotSupportedException();
#else
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1)) throw new PlatformNotSupportedException();
        using var image = new Bitmap(stream);
        int size = image.Height;
        if (image.Width % size != 0 || size is not (64 or 128 or 256))
            throw new InvalidDataException("防御图需横向排列，每帧为 64、128 或 256 像素的正方形");
        var frames = new byte[image.Width / size][];
        for (int frame = 0; frame < frames.Length; frame++)
        {
            var rgba = frames[frame] = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var c = image.GetPixel(frame * size + x, y);
                int offset = (y * size + x) * 4;
                rgba[offset] = c.R;
                rgba[offset + 1] = c.G;
                rgba[offset + 2] = c.B;
                rgba[offset + 3] = c.A;
            }
        }
        return frames;
#endif
    }

    private static void UpdateDefense(int actor)
    {
        defenders[actor] = null;
        // A mounted character shares the vehicle model. Never replace it with a human pose.
        if (orders[actor] is not { Unit: < 4 } order || Vehicle(actor) >= 0 || Id(actor) > 8) return;
        if (BattleActorAppearance.Read(Id(actor)) is not { } look) return;
        var pixels = order.Target >= 0 ? DefensePixels($"{look}-protect") : null;
        pixels ??= DefensePixels($"{look}-defend");
        if (pixels == null) return;
        defenders[actor] = pixels.Select(frame => new BattleSprite(frame)).ToArray();
        BattleSprite.Enabled = true;
    }

    private static BattleSprite? DefenseFor(uint model)
    {
        if (!acting || model == 0 || !Active) return null;
        for (int i = 0; i < defenders.Length; i++)
            if (defenders[i] is { } frames && Vehicle(i) < 0 && Alive(i) &&
                VehiclePassengerCombat.ReadModel(i) == model)
            {
                long elapsed = Math.Max(0, Program.GameFrame - defenseStartFrame);
                return frames[elapsed / DefenseFrameTicks % frames.Length];
            }
        return null;
    }

    private static void InstallDefenseArt()
    {
        var person = Funcs.Patches.FUN_0206E464;
        Funcs.Patches.FUN_0206E464 = ctx =>
        {
            if (ctx.R14 != 0x0206EDA7 || ctx.R4 is 0 or >= 6 || DefenseFor(ctx.R5) is not { } sprite)
            {
                person(ctx);
                return;
            }
            var previous = BattleSprite.Drawing;
            BattleSprite.Drawing = sprite;
            try { person(ctx); }
            finally { BattleSprite.Drawing = previous; }
        };
    }
}
