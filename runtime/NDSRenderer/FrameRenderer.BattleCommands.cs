namespace NDSRenderer;

public sealed unsafe partial class FrameRenderer
{
    // Cursor belongs to the uploaded frame, independent of live display-setting overrides.
    public readonly record struct BattleBar(bool Enabled, int Cursor, int Other, bool Dog, bool OwnsCursor, string? Rows = null, int Selected = -1);
    public BattleBar CurrentBattleBar => _bar;
    private BattleBar _submittedBar, _bar;

    public (int Cursor, int X, int Y, int W, int H, int Other, bool Dog) BattleCommandBounds
    {
        get
        {
            var (left, top, right, bottom) = MainScreenBounds;
            if (!_bar.Enabled || right <= left || bottom <= top) return (-1, 0, 0, 0, 0, -1, false);
            int width = (int)(right - left);
            int inset = (int)((long)width * _margins.Width / (Width + 2 * _margins.Width));
            int height = (int)Math.Ceiling((bottom - top) * 19.0 / 192);
            return (_bar.Cursor, (int)left + inset, (int)bottom - height, width - 2 * inset, height, _bar.Other, _bar.Dog);
        }
    }

    // TEXIMAGE_PARAM bits 0..15 are the VRAM address, reassigned between encounters.
    // Match format/size together with polygon ID, palette and depth.
    private static bool IsCommandPlate(SortedPolygon item) =>
        item.Polygon is { Attributes: 0x361F00C0, PaletteBase: 0xF24 }
        && (item.Polygon.TextureParameters >> 16) == 0x1900
        && item.Polygon.Depths[0] == 2752000;

    private void FilterCommandBar(List<SortedPolygon> items, IReadOnlyList<NTRModern.GeometryEngine.Vertex> vertices, bool hidePanel)
    {
        // A cancelled list can leave the hand at its last row. Hide it wherever it is
        // while the host owns selection, but preserve native target-selection hands.
        for (int i = items.Count - 1; i >= 0; --i)
        {
            var p = items[i].Polygon;
            // Only filter the menu overlay depth bands while a matching replacement is present.
            bool panel = hidePanel &&
                (p.Depths[0] is 2620928 or 2555392 or 2489856 or 2424320 or 2358784 or 2293248 or 2227712) &&
                ((p.Attributes >> 24) is >= 0x38 and <= 0x3D ||
                 (p.Attributes == 0x001F00C0 && p.PaletteBase is 0x1E14 or 0x1E16));
            if (panel || IsCommandPart(items[i]) ||
                (p.Attributes == 0x001F00C0 && p.Depths[0] == 1900032 && p.PaletteBase == 0xF04 &&
                 (p.TextureParameters >> 16) == 0x2D90 &&
                 (_submittedBar.OwnsCursor || hidePanel || vertices[p.Vertices[0]].ScreenY / Scale3D is >= 158 and <= 164)))
                items.RemoveAt(i);
        }
    }

    private static bool IsCommandPart(SortedPolygon item)
    {
        var p = item.Polygon;
        return IsCommandPlate(item) || (p.Attributes, p.Depths[0], p.PaletteBase) switch
        {
            (0x371F00C0, 2686464, 0xF27 or 0xF28 or 0xF29 or 0xF49 or 0xF4B or 0xF4D) => true,
            (0x381F00C0, 2620928, 0xF2B) => (p.TextureParameters >> 16) == 0x1A20,
            _ => false
        };
    }
}
