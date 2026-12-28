using System.Buffers.Binary;

namespace NDSRenderer;

public readonly record struct SkillMenu(bool Strength, bool Selected, bool Battle, int Page, int Total = 2);

public sealed unsafe partial class FrameRenderer
{
    public static Func<SkillMenu>? ReadSkillMenu { get; set; }
    private SkillMenu _skillMenu;

    // Only touch the submitted copy. The DS still owns the original textures and tile maps.
    private void DrawSkillMenu(Span<byte> memory, List<SortedPolygon> polygons)
    {
        if (_skillMenu.Strength && polygons.Exists(p => p.Polygon.TextureParameters == 0x3220BEAC))
        {
            // Bank D, the native 32 x 85 equipment/skill strip. Repeat its recessed
            // button and move its bottom corners down one row, including the bevel.
            var strip = memory.Slice(0x7F560, 32 * 85);
            strip.Slice(42 * 32, 23 * 32).CopyTo(strip[(62 * 32)..]);
            for (int y = 65; y <= 79; y++) strip.Slice(y * 32 + 5, 22).Fill(30);
            string[] star = [".......#.......","......#g#......","......#g#......",".....#gwg#.....","#####gwwgg#####","#ggggwwwgggggg#",".#ggwwwwggggg#.","..#ggwwggggg#..","...#ggggggg#...","...#ggggggg#...","..#ggggggggg#..","..#ggg###ggg#..","..#gg#...#gg#..","..###.....###.."];
            for (int y = 0; y < star.Length; y++)
                for (int x = 0; x < star[y].Length; x++)
                    strip[(65 + y) * 32 + 9 + x] = star[y][x] switch { '#' => 1, 'g' => 4, 'w' => 5, _ => 30 };
            if (_skillMenu.Selected) DrawJobLabel(memory.Slice(0x7F320 + 96, 96));
        }
        if (_skillMenu.Page > 0) DrawPage(memory, _skillMenu.Battle, _skillMenu.Page, _skillMenu.Total);
    }

    // 2 bpp, same palette and UV row as the original 特技 title.
    private static void DrawJobLabel(Span<byte> label)
    {
        ReadOnlySpan<ushort> first = [0x7F1,0x001,0x3E5,0x225,0x3E5,0x005,0x7F5,0x495,0x7F5,0x491,0x7F1,0x003];
        ReadOnlySpan<ushort> second = [0x7C0,0x29F,0x291,0x391,0x291,0x391,0x291,0x29F,0x380,0x692,0x2A9,0x280];
        label.Clear();
        for (int pass = 0; pass < 2; pass++)
            for (int y = 0; y < 12; y++)
                for (int x = 0; x < 23; x++)
                {
                    int bits = x < 12 ? first[y] : second[y];
                    if ((bits & (0x400 >> (x % 12))) == 0) continue;
                    int p = y * 32 + x + 5;
                    if (pass == 0)
                    {
                        SetLabel(label, p - 1, 1); SetLabel(label, p + 1, 1);
                        if (y > 0) SetLabel(label, p - 32, 1);
                        if (y < 11) SetLabel(label, p + 32, 1);
                    }
                    else SetLabel(label, p, 3);
                }
    }
    private static void SetLabel(Span<byte> label, int p, int color) => label[p / 4] |= (byte)(color << (2 * (p % 4)));

    private static void DrawPage(Span<byte> memory, bool battle, int page, int total)
    {
        // Engine A BG3 in battle, engine B BG1 on the field. Use the existing
        // 4bpp palette. The physical skill list always remains on native page 0.
        int column = battle ? 0 : 13, row = battle ? 19 : 22;
        int map = battle ? 0x91000 : 0x40800;
        int bank = battle ? 0x90000 : 0x40000;
        for (int r = 0; r < 2; r++)
            for (int c = 0; c < 7; c++)
            {
                int cell = (row + r) * 32 + column + c;
                int tile = battle ? 0x3E0 + r * 7 + c : 0x100 + cell;
                var entry = memory.Slice(map + cell * 2, 2);
                if (!battle && (BinaryPrimitives.ReadUInt16LittleEndian(entry) & 1023) != tile) continue;
                BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)(tile | (battle ? 0 : 0x1000)));
                var pixels = memory.Slice(bank + tile * 32, 32);
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int px = x + c * 8, py = y + r * 8 - 4;
                        if (py < 0) continue;
                        int d = Math.Min(px, 55 - px);
                        int color = py is 0 or 11 || d == 0 ? (battle ? 2 : 3) : (battle ? 15 : 1);
                        if (total > 1 && d >= 4 + Math.Abs(py - 5) && d <= 8 && py is >= 2 and <= 9) color = battle ? 6 : 12;
                        if (py is >= 2 and <= 8)
                        {
                            int line = py - 2;
                            int dx = px < 25 ? px - 17 : px - 34;
                            ReadOnlySpan<byte> digits = [4,12,4,4,4,4,14,14,17,1,2,4,8,31];
                            if (px == 30 - line || (dx is >= 0 and < 5 && (digits[((px < 25 ? page : total) == 1 ? 0 : 7) + line] & (16 >> dx)) != 0))
                                color = battle ? 10 : 6;
                        }
                        int index = y * 4 + x / 2;
                        pixels[index] = (byte)((pixels[index] & (x % 2 == 0 ? 240 : 15)) | color << (4 * (x % 2)));
                    }
            }
    }
}
