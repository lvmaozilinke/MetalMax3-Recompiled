using System.Runtime.InteropServices;
using NTRModern;

namespace NDSRenderer;

internal static class YSorting
{
    private const uint ManualSort = 1 << 0;

    [ThreadStatic]
    private static List<SortedPolygon>? t_opaque;

    [ThreadStatic]
    private static List<SortedPolygon>? t_translucent;

    [ThreadStatic]
    private static long[]? t_sortKeys;

    /// <summary>
    /// 排序并写入调用方复用的 destination（零分配；SortedPolygon 现在是 struct）。
    /// 语义与旧版一致：不透明按 SortKey 稳定升序，半透明默认也按 SortKey 稳定升序；
    /// swapParameters 的 manualSort 位为 1 时，半透明保持输入顺序。
    /// </summary>
    public static void SortInto(
        IReadOnlyList<GeometryEngine.Polygon> input,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        uint? swapParameters,
        List<SortedPolygon> destination)
    {
        destination.Clear();
        int count = input.Count;
        if (count == 0)
        {
            return;
        }

        bool isManual = ((swapParameters ?? 0) & ManualSort) != 0;
        var opaque = t_opaque ??= new List<SortedPolygon>(1024);
        var translucent = t_translucent ??= new List<SortedPolygon>(512);
        opaque.Clear();
        translucent.Clear();

        if (input is List<GeometryEngine.Polygon> polyList && vertices is List<GeometryEngine.Vertex> vertList)
        {
            var polySpan = CollectionsMarshal.AsSpan(polyList);
            var vertSpan = CollectionsMarshal.AsSpan(vertList);
            for (int i = 0; i < polySpan.Length; i++)
            {
                var polygon = SortedPolygon.From(in polySpan[i], vertSpan);
                if (polygon.HasZeroW)
                {
                    continue;
                }

                if (polygon.IsTranslucent)
                {
                    translucent.Add(polygon);
                }
                else
                {
                    opaque.Add(polygon);
                }
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                var polygon = SortedPolygon.From(input[i], vertices);
                if (polygon.HasZeroW)
                {
                    continue;
                }

                if (polygon.IsTranslucent)
                {
                    translucent.Add(polygon);
                }
                else
                {
                    opaque.Add(polygon);
                }
            }
        }

        int total = opaque.Count + translucent.Count;
        if (destination.Capacity < total)
        {
            destination.Capacity = total;
        }

        SortByKeyInto(opaque, destination);
        if (isManual)
        {
            var transSpan = CollectionsMarshal.AsSpan(translucent);
            for (int i = 0; i < transSpan.Length; i++)
            {
                destination.Add(transSpan[i]);
            }
        }
        else
        {
            SortByKeyInto(translucent, destination);
        }
    }

    private static void SortByKeyInto(List<SortedPolygon> source, List<SortedPolygon> destination)
    {
        int count = source.Count;
        if (count == 0)
        {
            return;
        }

        var srcSpan = CollectionsMarshal.AsSpan(source);
        if (count == 1)
        {
            destination.Add(srcSpan[0]);
            return;
        }

        var keys = t_sortKeys;
        if (keys is null || keys.Length < count)
        {
            keys = new long[Math.Max(count, 2048)];
            t_sortKeys = keys;
        }

        for (int i = 0; i < count; i++)
        {
            keys[i] = ((long)(uint)srcSpan[i].SortKey << 32) | (uint)i;
        }

        Array.Sort(keys, 0, count);
        for (int i = 0; i < count; i++)
        {
            destination.Add(srcSpan[(int)(uint)keys[i]]);
        }
    }
}

internal readonly record struct SortedPolygon(GeometryEngine.Polygon Polygon, int Top, int Bottom, int TopVertex, int BottomVertex, bool IsTranslucent, bool IsDot, bool HasZeroW)
{
    private const int TextureFormatShift = 26;
    private const int A3I5 = 1;
    private const int A5I3 = 6;
    private const int AlphaShift = 16;
    private const int Solid = 31;

    public int SortKey => (Bottom << 8) | Top;

    public static SortedPolygon From(in GeometryEngine.Polygon polygon, ReadOnlySpan<GeometryEngine.Vertex> vertices)
    {
        var polyVerts = polygon.Vertices;
        var first = vertices[polyVerts[0]];
        int top = Video.VisibleLines, bottom = 0, bottomX = 0;
        int topVertex = 0, bottomVertex = 0;
        bool isDot = true, hasZeroW = false;
        for (int i = 0; i < polyVerts.Length; i++)
        {
            var vertex = vertices[polyVerts[i]];
            if (vertex.ScreenY < top)
            {
                (top, topVertex) = (vertex.ScreenY, i);
            }

            if (vertex.ScreenY > bottom || (vertex.ScreenY == bottom && vertex.ScreenX > bottomX))
            {
                (bottom, bottomX, bottomVertex) = (vertex.ScreenY, vertex.ScreenX, i);
            }

            isDot &= (vertex.ScreenX, vertex.ScreenY) == (first.ScreenX, first.ScreenY);
            hasZeroW |= vertex.W == 0;
        }

        int format = (int)(polygon.TextureParameters >> TextureFormatShift) & 7;
        int alpha = (int)(polygon.Attributes >> AlphaShift) & 0x1F;
        bool isTranslucent = format is A3I5 or A5I3 || alpha is > 0 and < Solid;
        return new SortedPolygon(polygon, top, bottom, topVertex, bottomVertex, isTranslucent, isDot, hasZeroW);
    }

    public static SortedPolygon From(GeometryEngine.Polygon polygon, IReadOnlyList<GeometryEngine.Vertex> vertices)
    {
        var first = vertices[polygon.Vertices[0]];
        int top = Video.VisibleLines, bottom = 0, bottomX = 0;
        int topVertex = 0, bottomVertex = 0;
        bool isDot = true, hasZeroW = false;
        for (int i = 0; i < polygon.Vertices.Length; i++)
        {
            var vertex = vertices[polygon.Vertices[i]];
            if (vertex.ScreenY < top)
            {
                (top, topVertex) = (vertex.ScreenY, i);
            }

            if (vertex.ScreenY > bottom || (vertex.ScreenY == bottom && vertex.ScreenX > bottomX))
            {
                (bottom, bottomX, bottomVertex) = (vertex.ScreenY, vertex.ScreenX, i);
            }

            isDot &= (vertex.ScreenX, vertex.ScreenY) == (first.ScreenX, first.ScreenY);
            hasZeroW |= vertex.W == 0;
        }

        int format = (int)(polygon.TextureParameters >> TextureFormatShift) & 7;
        int alpha = (int)(polygon.Attributes >> AlphaShift) & 0x1F;
        bool isTranslucent = format is A3I5 or A5I3 || alpha is > 0 and < Solid;
        return new SortedPolygon(polygon, top, bottom, topVertex, bottomVertex, isTranslucent, isDot, hasZeroW);
    }
}
