using NTRModern;

namespace NDSRenderer;

public sealed unsafe partial class FrameRenderer
{
    private readonly byte[]?[] _spritePlanes = new byte[5][];
    private static int Density(BattleSprite sprite) => sprite.Pixels.Length switch
    {
        256 * 256 * 4 => 4,
        128 * 128 * 4 => 2,
        _ => 1
    };
    private readonly Dictionary<BattleSprite, (int X, int Y, int Area, uint Depth)> _spriteAnchors = new();

    private readonly uint[] _spriteDepth = new uint[256 * 192];

    private ReadOnlySpan<byte> CompositeBattleSprites(List<SortedPolygon> polygons,
        List<SortedPolygon> margins, IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        _spriteAnchors.Clear();
        foreach (var p in polygons)
        {
            if (p.Polygon.Sprite is not { } sprite) continue;
            int left = int.MaxValue, right = int.MinValue, top = int.MaxValue, bottom = int.MinValue;
            foreach (int index in p.Polygon.Vertices)
            {
                var v = vertices[index];
                left = Math.Min(left, v.ScreenX);
                right = Math.Max(right, v.ScreenX);
                top = Math.Min(top, v.ScreenY);
                bottom = Math.Max(bottom, v.ScreenY);
            }
            int area = (right - left) * (bottom - top);
            if (area > 0 && (!_spriteAnchors.TryGetValue(sprite, out var old) || old.Area < area))
                _spriteAnchors[sprite] = ((left + right) / (2 * Scale3D), bottom / Scale3D, area, (uint)p.Polygon.Depths[0]);
        }
        if (_spriteAnchors.Count == 0) return default;
        polygons.RemoveAll(p => p.Polygon.Sprite is { } s && _spriteAnchors.ContainsKey(s));
        margins.RemoveAll(p => p.Polygon.Sprite is { } s && _spriteAnchors.ContainsKey(s));
        int scale = 1;
        foreach (var sprite in _spriteAnchors.Keys) scale = Math.Max(scale, Density(sprite));
        var plane = _spritePlanes[scale] ??= new byte[256 * 192 * 4 * scale * scale];
        Array.Clear(plane);
        Array.Fill(_spriteDepth, uint.MaxValue);
        foreach (var (sprite, anchor) in _spriteAnchors)
            BlendSprite(plane, sprite.Pixels, anchor.X - 32, anchor.Y - 54, 64, 64, scale, Density(sprite), anchor.Depth);
        return plane;
    }

    private void BlendSprite(Span<byte> target, ReadOnlySpan<byte> source, int x, int y, int width, int height, int scale, int density, uint depth)
    {
        int repeat = scale / density;
        x *= scale;
        y *= scale;
        width *= scale;
        height *= scale;
        for (int v = Math.Max(0, -y); v < Math.Min(height, 192 * scale - y); v++)
        for (int u = Math.Max(0, -x); u < Math.Min(width, 256 * scale - x); u++)
        {
            int s = ((v / repeat) * (width / repeat) + u / repeat) * 4;
            int a = source[s + 3];
            if (a == 0) continue;
            int cell = (v + y) / scale * 256 + (x + u) / scale;
            if (_spriteDepth[cell] < depth) continue;
            _spriteDepth[cell] = depth;
            int t = ((v + y) * 256 * scale + x + u) * 4;
            int b = (target[t + 3] * (255 - a) + 127) / 255;
            for (int k = 0; k < 3; k++)
                target[t + k] = (byte)((source[s + k] * a + target[t + k] * b) / (a + b));
            target[t + 3] = (byte)(a + b);
        }
    }
}
