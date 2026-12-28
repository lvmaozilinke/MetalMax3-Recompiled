using System.Runtime.InteropServices;
using NTRModern;

namespace MetalMax3.Experimental;

/// <summary>
/// 动态替换下屏 Engine B 25×2 4bpp 按键提示栏（[SELECT] 整理 / [Y] 切换 / [X] 说明ON/OFF）。
/// 仅修改每帧传给渲染器的 VideoFrame.VRAM 快照副本，绝不污染模拟器显存与即时存档。
/// 实时跟随当前活跃输入设备（键盘 / Xbox / PlayStation / Switch）与用户按键绑定。
/// </summary>
internal static class SubscreenPromptPatcher
{
    private const int BarStart = 0x4F9C0;
    private const int BarCols = 25;
    private const int BarBytes = BarCols * 2 * 32; // 1600 bytes

    // BG Pal #9: 1=白色字形, 3=灰色键帽底色
    private const byte ColorFg = 1;
    private const byte ColorBg = 3;

    // 原始 25×2 按键栏关键图块哈希（来自 20261228_131808 实测 dump，SHA-256 前 4 字节小端）
    // col 1 top (0x4F9E0): AD23FC57
    // col 10 top (0x4FB00): 462B84A8
    // col 16 top (0x4FBC0): B9C178D7
    private static readonly byte[] SigCol1 = [0xAD, 0x23, 0xFC, 0x57];
    private static readonly byte[] SigCol10 = [0x46, 0x2B, 0x84, 0xA8];
    private static readonly byte[] SigCol16 = [0xB9, 0xC1, 0x78, 0xD7];

    // 直接使用像素签名（零分配、纳秒级比对），防止偶发误判。
    private static uint HashTileFnv(ReadOnlySpan<byte> vram, int offset)
    {
        uint h = 2166136261u;
        for (int i = 0; i < 32; i++)
        {
            h ^= vram[offset + i];
            h *= 16777619u;
        }
        return h;
    }

    private static uint s_expectedCol0;
    private static uint s_expectedCol1;
    private static uint s_expectedCol10;
    private static uint s_expectedCol16;
    private static bool s_signaturesReady;

    // 首次命中时使用已知特征（SELECT 顶行 0x4F9E0 白字 'S','E' 与 Y/X 圆形键帽特征）直接校验，
    // 确保即便在不同场景下也能零误判识别。
    private static bool MatchesPromptBar(ReadOnlySpan<byte> vram)
    {
        if (vram.Length < BarStart + BarBytes) return false;
        if (s_signaturesReady)
        {
            return HashTileFnv(vram, BarStart) == s_expectedCol0
                && HashTileFnv(vram, BarStart + 1 * 32) == s_expectedCol1
                && HashTileFnv(vram, BarStart + 10 * 32) == s_expectedCol10
                && HashTileFnv(vram, BarStart + 16 * 32) == s_expectedCol16;
        }

        // 检查 [SELECT] 顶行边框 (y=3, x=4..42 全是 c3) 且 [Y] (x=76..84) / [X] (x=124..132) 为灰色键帽
        for (int x = 4; x <= 42; x++)
            if (GetPx(vram, x, 3) != ColorBg) return false;
        // 检查 'S' (x=7..9, y=4) 为白色
        if (GetPx(vram, 7, 4) != ColorFg || GetPx(vram, 8, 4) != ColorFg || GetPx(vram, 9, 4) != ColorFg)
            return false;
        // 检查 Y 顶行左右角 (x=77,83, y=3) 与 X 顶行左右角 (x=125,131, y=3) 为白色
        if (GetPx(vram, 77, 3) != ColorFg || GetPx(vram, 83, 3) != ColorFg) return false;
        if (GetPx(vram, 125, 3) != ColorFg || GetPx(vram, 131, 3) != ColorFg) return false;

        s_expectedCol0 = HashTileFnv(vram, BarStart);
        s_expectedCol1 = HashTileFnv(vram, BarStart + 1 * 32);
        s_expectedCol10 = HashTileFnv(vram, BarStart + 10 * 32);
        s_expectedCol16 = HashTileFnv(vram, BarStart + 16 * 32);
        s_signaturesReady = true;
        return true;
    }

    internal static void Apply(VideoFrame frame, HostSettings settings)
    {
        if (frame is null || settings is null) return;
        // 0=Keyboard, 1=Xbox, 2=PlayStation, 3=Switch
        int device;
        try { device = UiBridge.mm3_ui_get_active_prompt_device(); }
        catch { return; }

        var roVram = frame.VRAM;
        // VideoFrame.Copies 是每帧独立的快照副本，修改不影响模拟器 VRAM 与存档。
        var vram = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(roVram), roVram.Length);

        if (MatchesPromptBar(roVram))
        {
            // 1) [SELECT] 键帽 (x=4..42, y=4..10)
            FillRect(vram, 4, 4, 42, 10, ColorBg);
            if (device == 1) // Xbox: 双层重叠方块 View 图标（对应 xbox_button_back_icon.png）
            {
                DrawXboxViewIcon(vram, 19, 4, ColorFg);
            }
            else if (device == 3) // Switch: 居中的「-」减号图标
            {
                FillRect(vram, 19, 7, 27, 7, ColorFg);
            }
            else
            {
                string selectLabel = GetSelectLabel(device, settings);
                DrawCenteredText(vram, 4, 42, 4, selectLabel, ColorFg);
            }

            // 2) [Y] 键帽（对齐「切换」），严格遵循玩家配置的 Action::Y
            string yGlyph = GetFaceGlyph(device, settings, ControlSlot.Y, "Y");
            FillRect(vram, 76, 3, 84, 9, ColorBg);
            DrawGlyph7x7(vram, 77, 3, yGlyph, ColorFg);

            // 3) [X] 键帽（对齐「说明ON/OFF」），严格遵循玩家配置的 Action::X
            string xGlyph = GetFaceGlyph(device, settings, ControlSlot.X, "X");
            FillRect(vram, 124, 3, 132, 9, ColorBg);
            DrawGlyph7x7(vram, 125, 3, xGlyph, ColorFg);
        }

        // 第二套 UI：BG0 右下角独立 [X] 说明开关（20261228_142600 实测: tid 0x1FD/0x1FE = 0x5BFA0/0x5BFC0）
        ApplySecondaryXButton(vram, device, settings);
    }

    private const int SecXLeft = 0x5BFA0;
    private const int SecXRight = 0x5BFC0;
    private static uint s_secXSigLeft;
    private static uint s_secXSigRight;
    private static bool s_secXReady;

    private static void ApplySecondaryXButton(Span<byte> vram, int device, HostSettings settings)
    {
        if (vram.Length < SecXRight + 32) return;
        if (s_secXReady)
        {
            if (HashTileFnv(vram, SecXLeft) != s_secXSigLeft || HashTileFnv(vram, SecXRight) != s_secXSigRight)
                return;
        }
        else
        {
            // 检查 0x5BFA0 的 (x=4..7, y=2) 与 0x5BFC0 的 (x=0..1, y=2) 为灰色键帽顶边 c3，
            // 且 (x=5, y=3) / (x=1, y=3) 为白色 X 顶角 c1。
            if (GetTilePx(vram, SecXLeft, 5, 2) != ColorBg || GetTilePx(vram, SecXLeft, 7, 2) != ColorBg) return;
            if (GetTilePx(vram, SecXRight, 0, 2) != ColorBg || GetTilePx(vram, SecXRight, 1, 2) != ColorBg) return;
            if (GetTilePx(vram, SecXLeft, 5, 3) != ColorFg || GetTilePx(vram, SecXRight, 1, 3) != ColorFg) return;
            s_secXSigLeft = HashTileFnv(vram, SecXLeft);
            s_secXSigRight = HashTileFnv(vram, SecXRight);
            s_secXReady = true;
        }

        // 清空 5x5 内部区域 (global x=5..9, y=3..7) -> left x=5..7, right x=0..1
        for (int y = 3; y <= 7; y++)
        {
            for (int x = 4; x <= 7; x++) SetTilePx(vram, SecXLeft, x, y, ColorBg);
            for (int x = 0; x <= 2; x++) SetTilePx(vram, SecXRight, x, y, ColorBg);
        }
        string xGlyph = GetFaceGlyph(device, settings, ControlSlot.X, "X");
        DrawGlyph5x5TwoTiles(vram, SecXLeft, SecXRight, 5, 3, xGlyph, ColorFg);
    }

    private static byte GetTilePx(ReadOnlySpan<byte> vram, int tileOff, int px, int py)
    {
        byte b = vram[tileOff + py * 4 + (px >> 1)];
        return (px & 1) == 0 ? (byte)(b & 0xF) : (byte)(b >> 4);
    }

    private static void SetTilePx(Span<byte> vram, int tileOff, int px, int py, byte color)
    {
        int off = tileOff + py * 4 + (px >> 1);
        byte b = vram[off];
        vram[off] = (px & 1) == 0
            ? (byte)((b & 0xF0) | (color & 0xF))
            : (byte)((b & 0x0F) | ((color & 0xF) << 4));
    }

    private static void DrawGlyph5x5TwoTiles(Span<byte> vram, int leftTile, int rightTile, int gx0, int gy0, string glyph, byte color)
    {
        string[] rows = glyph switch
        {
            "PS_TR" => ["..#..", ".#.#.", ".#.#.", "#...#", "#####"],
            "PS_SQ" => ["#####", "#...#", "#...#", "#...#", "#####"],
            "PS_O"  => [".###.", "#...#", "#...#", "#...#", ".###."],
            "PS_X"  => ["#...#", ".#.#.", "..#..", ".#.#.", "#...#"],
            "A"     => [".###.", "#...#", "#####", "#...#", "#...#"],
            "B"     => ["####.", "#...#", "####.", "#...#", "####."],
            "X"     => ["#...#", ".#.#.", "..#..", ".#.#.", "#...#"],
            "Y"     => ["#...#", ".#.#.", "..#..", "..#..", "..#.."],
            "U"     => ["#...#", "#...#", "#...#", "#...#", ".###."],
            "I"     => [".###.", "..#..", "..#..", "..#..", ".###."],
            _       => ["#...#", ".#.#.", "..#..", ".#.#.", "#...#"],
        };
        for (int y = 0; y < 5; y++)
        {
            for (int x = 0; x < 5; x++)
            {
                if (rows[y][x] != '#') continue;
                int gx = gx0 + x;
                if (gx < 8) SetTilePx(vram, leftTile, gx, gy0 + y, color);
                else SetTilePx(vram, rightTile, gx - 8, gy0 + y, color);
            }
        }
    }

    private static string GetSelectLabel(int device, HostSettings settings)
    {
        if (device == 0)
        {
            return ScancodeLabel(settings.KeyScancodes[(int)ControlSlot.Select], "1");
        }
        return device switch
        {
            2 => "SHARE",
            3 => "MINUS",
            _ => "VIEW",
        };
    }

    private static string GetFaceGlyph(int device, HostSettings settings, ControlSlot slot, string fallback)
    {
        if (device == 0)
        {
            return ScancodeLabel(settings.KeyScancodes[(int)slot], fallback);
        }
        int encoded = settings.PadBindings[(int)slot];
        int kind = (encoded >> 16) & 0xFF;
        int btn = encoded & 0xFF;
        if (kind == 1) // SDL_GamepadButton
        {
            return device switch
            {
                // PlayStation: South=Cross, East=Circle, West=Square, North=Triangle
                2 => btn switch
                {
                    0 => "PS_X",
                    1 => "PS_O",
                    2 => "PS_SQ",
                    3 => "PS_TR",
                    _ => fallback,
                },
                // Switch: South=B, East=A, West=Y, North=X
                3 => btn switch
                {
                    0 => "B",
                    1 => "A",
                    2 => "Y",
                    3 => "X",
                    _ => fallback,
                },
                // Xbox: South=A, East=B, West=X, North=Y
                _ => btn switch
                {
                    0 => "A",
                    1 => "B",
                    2 => "X",
                    3 => "Y",
                    _ => fallback,
                },
            };
        }
        return fallback;
    }

    private static string ScancodeLabel(int sc, string fallback) => sc switch
    {
        >= 4 and <= 29 => ((char)('A' + (sc - 4))).ToString(),
        >= 30 and <= 38 => ((char)('1' + (sc - 30))).ToString(),
        39 => "0",
        40 => "ENT",
        41 => "ESC",
        42 => "BS",
        43 => "TAB",
        44 => "SPC",
        _ => fallback,
    };

    private static byte GetPx(ReadOnlySpan<byte> vram, int x, int y)
    {
        int c = x >> 3;
        int px = x & 7;
        int r = y >> 3;
        int py = y & 7;
        int off = BarStart + (r * BarCols + c) * 32 + py * 4 + (px >> 1);
        byte b = vram[off];
        return (px & 1) == 0 ? (byte)(b & 0xF) : (byte)(b >> 4);
    }

    private static void SetPx(Span<byte> vram, int x, int y, byte color)
    {
        if (x < 0 || x >= BarCols * 8 || y < 0 || y >= 16) return;
        int c = x >> 3;
        int px = x & 7;
        int r = y >> 3;
        int py = y & 7;
        int off = BarStart + (r * BarCols + c) * 32 + py * 4 + (px >> 1);
        byte b = vram[off];
        vram[off] = (px & 1) == 0
            ? (byte)((b & 0xF0) | (color & 0xF))
            : (byte)((b & 0x0F) | ((color & 0xF) << 4));
    }

    private static void FillRect(Span<byte> vram, int x0, int y0, int x1, int y1, byte color)
    {
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                SetPx(vram, x, y, color);
    }

    private static void DrawXboxViewIcon(Span<byte> vram, int x0, int y0, byte color)
    {
        // 9x7 双层重叠矩形（Xbox View / 视图键）
        string[] rows =
        [
            "#####....",
            "#...#....",
            "#..######",
            "#..#....#",
            "####....#",
            "...#....#",
            "...######",
        ];
        for (int y = 0; y < 7; y++)
            for (int x = 0; x < 9; x++)
                if (rows[y][x] == '#') SetPx(vram, x0 + x, y0 + y, color);
    }

    private static void DrawGlyph7x7(Span<byte> vram, int x0, int y0, string glyph, byte color)
    {
        string[]? rows = glyph switch
        {
            "PS_TR" =>
            [
                "...#...",
                "..#.#..",
                "..#.#..",
                ".#...#.",
                ".#...#.",
                "#.....#",
                "#######",
            ],
            "PS_SQ" =>
            [
                "#######",
                "#.....#",
                "#.....#",
                "#.....#",
                "#.....#",
                "#.....#",
                "#######",
            ],
            "PS_O" =>
            [
                "..###..",
                ".#...#.",
                "#.....#",
                "#.....#",
                "#.....#",
                ".#...#.",
                "..###..",
            ],
            "PS_X" =>
            [
                "#.....#",
                ".#...#.",
                "..#.#..",
                "...#...",
                "..#.#..",
                ".#...#.",
                "#.....#",
            ],
            _ => null,
        };
        if (rows is not null)
        {
            for (int y = 0; y < 7; y++)
                for (int x = 0; x < 7; x++)
                    if (rows[y][x] == '#') SetPx(vram, x0 + x, y0 + y, color);
            return;
        }
        // 单字符/短字符（如 A, B, X, Y, I, U）居中绘制
        DrawCenteredText(vram, x0 - 1, x0 + 7, y0, glyph.Length > 1 ? glyph[..1] : glyph, color);
    }

    private static void DrawCenteredText(Span<byte> vram, int x0, int x1, int y0, string text, byte color)
    {
        if (string.IsNullOrEmpty(text)) return;
        const int glyphW = 5;
        const int gap = 1;
        int totalW = text.Length * glyphW + (text.Length - 1) * gap;
        int startX = x0 + ((x1 - x0 + 1) - totalW) / 2;
        for (int i = 0; i < text.Length; i++)
        {
            DrawChar5x7(vram, startX + i * (glyphW + gap), y0, char.ToUpperInvariant(text[i]), color);
        }
    }

    private static void DrawChar5x7(Span<byte> vram, int x0, int y0, char ch, byte color)
    {
        string[]? rows = ch switch
        {
            'A' => [".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"],
            'B' => ["####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."],
            'C' => [".####", "#....", "#....", "#....", "#....", "#....", ".####"],
            'D' => ["####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."],
            'E' => ["#####", "#....", "#....", "####.", "#....", "#....", "#####"],
            'F' => ["#####", "#....", "#....", "####.", "#....", "#....", "#...."],
            'G' => [".####", "#....", "#....", "#..##", "#...#", "#...#", ".####"],
            'H' => ["#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"],
            'I' => [".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."],
            'J' => ["..###", "...#.", "...#.", "...#.", "#..#.", "#..#.", ".##.."],
            'K' => ["#...#", "#..#.", "#.#..", "##...", "#.#..", "#..#.", "#...#"],
            'L' => ["#....", "#....", "#....", "#....", "#....", "#....", "#####"],
            'M' => ["#...#", "##.##", "#.#.#", "#.#.#", "#...#", "#...#", "#...#"],
            'N' => ["#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"],
            'O' => [".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."],
            'P' => ["####.", "#...#", "#...#", "####.", "#....", "#....", "#...."],
            'Q' => [".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#"],
            'R' => ["####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"],
            'S' => [".####", "#....", "#....", ".###.", "....#", "....#", "####."],
            'T' => ["#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."],
            'U' => ["#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."],
            'V' => ["#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#.."],
            'W' => ["#...#", "#...#", "#...#", "#.#.#", "#.#.#", "##.##", "#...#"],
            'X' => ["#...#", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", "#...#"],
            'Y' => ["#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#.."],
            'Z' => ["#####", "....#", "...#.", "..#..", ".#...", "#....", "#####"],
            '0' => [".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."],
            '1' => ["..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."],
            '2' => [".###.", "#...#", "....#", "..##.", ".#...", "#....", "#####"],
            '3' => ["####.", "....#", "....#", ".###.", "....#", "....#", "####."],
            '4' => ["#...#", "#...#", "#...#", "#####", "....#", "....#", "....#"],
            '5' => ["#####", "#....", "####.", "....#", "....#", "#...#", ".###."],
            '6' => [".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."],
            '7' => ["#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."],
            '8' => [".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."],
            '9' => [".###.", "#...#", "#...#", ".####", "....#", "...#.", ".##.."],
            '-' => [".....", ".....", ".....", "#####", ".....", ".....", "....."],
            _ => null,
        };
        if (rows is null) return;
        for (int y = 0; y < 7; y++)
            for (int x = 0; x < 5; x++)
                if (rows[y][x] == '#') SetPx(vram, x0 + x, y0 + y, color);
    }
}
