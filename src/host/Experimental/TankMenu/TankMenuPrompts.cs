using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental;

/// <summary>modkit 的下屏 4bpp 提示。上下两行各 25 块，依次是 SELECT、Y、X。</summary>
internal sealed class TankMenuPrompts
{
    private const int Columns = 25, RowStride = 64, TileBytes = 2 * Columns * 32;
    private readonly TankMenuLayout _layout;
    private readonly byte[] _tiles = new byte[TileBytes];

    private TankMenuPrompts(TankMenuLayout layout) => _layout = layout;

    public static TankMenuPrompts? Load(TankMenuLayout layout)
    {
        using var resource = typeof(TankMenuPrompts).Assembly.GetManifestResourceStream(layout.Resource);
        if (resource?.Length != TileBytes) return null;
        var prompts = new TankMenuPrompts(layout);
        resource.ReadExactly(prompts._tiles);
        return prompts;
    }

    public void Draw(uint screen, uint category, bool vehicle)
    {
        // 每次重新取得页视图，读档、重映射和游戏自身重绘都可能使旧内容失效。
        var hints = Memory.PeekVramPage(_layout.Hint);
        var map = Memory.PeekVramPage(_layout.Map);
        if (hints.Length < 14 || map.Length < RowStride + Columns * 2) return;

        bool visible = BinaryPrimitives.ReadUInt16LittleEndian(hints[12..]) is 0x9099 or 0x91F4;
        bool equipment = screen == 0xF9 || (screen == 0x119 && (category & 1) != 0);
        bool sort = !equipment && BinaryPrimitives.ReadUInt16LittleEndian(hints) == 0x9093;
        bool toggle = vehicle && (equipment || (sort && screen is 0x65 or 0xF2));
        if (visible && !EnsureTiles()) return;

        // 提示靠右排列。仅显示整理和说明时，SELECT 图标向右移六格。
        int start = !visible ? Columns : sort ? (toggle ? 0 : 6) : (toggle ? 9 : 15);
        ushort first = _layout.FirstTile;
        for (int row = 0; row < 2; row++)
        {
            var cells = MemoryMarshal.Cast<byte, ushort>(map.Slice(row * RowStride, Columns * 2));
            if (!visible && !cells.ContainsAnyInRange(first, (ushort)(first + 2 * Columns - 1))) continue;
            for (int col = 0; col < Columns; col++)
            {
                uint address = _layout.Map + (uint)(row * RowStride + col * 2);
                int tile;
                if (col >= start)
                {
                    int source = start == 6 && col < 15 ? col - 6 : col;
                    tile = first + row * Columns + source;
                }
                else
                {
                    // 仅恢复本功能占用的格子，不覆盖游戏刚刚重绘的内容。
                    if (cells[col] < first || cells[col] >= first + 2 * Columns) continue;
                    tile = (int)((address & 0x7FF) >> 1);
                }
                if (cells[col] != tile) Memory.Write16(address, (ushort)tile);
            }
        }
    }

    private bool EnsureTiles()
    {
        var data = Memory.PeekVramPage(_layout.TileData);
        if (data.Length < TileBytes) return false;
        if (data[..TileBytes].SequenceEqual(_tiles)) return true;

        // 仍使用模拟器的写接口，以保留视频内存变更追踪。
        for (int i = 0; i < TileBytes; i += 4)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(_tiles.AsSpan(i));
            if (BinaryPrimitives.ReadUInt32LittleEndian(data[i..]) != word)
                Memory.Write32(_layout.TileData + (uint)i, word);
        }
        return true;
    }
}
