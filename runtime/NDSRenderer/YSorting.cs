using NTRModern;

namespace NDSRenderer;

internal static class YSorting
{
    private const uint ManualSort = 1 << 0;

    /// <summary>
    /// 排序并写入调用方复用的 destination（零分配；SortedPolygon 现在是 struct）。
    /// 语义与旧 LINQ 版一致：不透明按 SortKey 稳定升序，半透明默认也按 SortKey 稳定升序；
    /// swapParameters 的 manualSort 位为 1 时，半透明保持输入顺序。
    /// </summary>
    public static void SortInto(
        IReadOnlyList<GeometryEngine.Polygon> input,
        IReadOnlyList<GeometryEngine.Vertex> vertices,
        uint? swapParameters,
        List<SortedPolygon> destination)
    {
        destination.Clear();
        bool isManual = ((swapParameters ?? 0) & ManualSort) != 0;
        int opaqueCount = 0;
        for (int i = 0; i < input.Count; i++)
        {
            var polygon = SortedPolygon.From(input[i], vertices);
            if (polygon.HasZeroW || polygon.IsTranslucent)
            {
                continue;
            }

            destination.Add(polygon);
            opaqueCount++;
        }

        StableSortByKey(destination, 0, opaqueCount);
        int translucentStart = destination.Count;
        for (int i = 0; i < input.Count; i++)
        {
            var polygon = SortedPolygon.From(input[i], vertices);
            if (polygon.HasZeroW || !polygon.IsTranslucent)
            {
                continue;
            }

            destination.Add(polygon);
        }

        if (!isManual)
        {
            StableSortByKey(destination, translucentStart, destination.Count - translucentStart);
        }
    }

    private static void StableSortByKey(List<SortedPolygon> list, int start, int count)
    {
        for (int i = start + 1; i < start + count; i++)
        {
            var key = list[i];
            int keySort = key.SortKey;
            int j = i - 1;
            while (j >= start && list[j].SortKey > keySort)
            {
                list[j + 1] = list[j];
                j--;
            }

            list[j + 1] = key;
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
