using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using NTRModern;

namespace MetalMax3.Experimental;

/// <summary>
/// 一次性下屏/双屏图块导出工具（Ctrl+F9 触发）。
/// 零常驻开销：未触发时仅检查一个原子标志。
/// 触发后保存 vram.bin / palettes.bin / oam.bin / regs.txt，并将所有可见 OAM 精灵解码为 PNG + index.html 预览页，
/// 同时计算每个精灵的 64 位 FNV-1a 哈希，便于定位下屏按键提示贴图。
/// </summary>
internal static class SubscreenPromptDump
{
    private static int s_pending;

    internal static void Request()
    {
        Interlocked.Exchange(ref s_pending, 1);
    }

    internal static bool TryCapture(VideoFrame frame, int engineBWordOffset, out string? outputDir)
    {
        outputDir = null;
        if (Interlocked.Exchange(ref s_pending, 0) == 0)
            return false;

        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string root = Path.Combine(AppContext.BaseDirectory, "log", "subscreen_dump", stamp);
            Directory.CreateDirectory(root);

            byte[] vram = frame.VRAM.ToArray();
            byte[] palettes = frame.Palettes.ToArray();
            byte[] oam = frame.OAM.ToArray();

            File.WriteAllBytes(Path.Combine(root, "vram.bin"), vram);
            File.WriteAllBytes(Path.Combine(root, "palettes.bin"), palettes);
            File.WriteAllBytes(Path.Combine(root, "oam.bin"), oam);

            int midLine = 96 * VideoFrame.WordsPerLine;
            uint dispA = frame.Lines[midLine];
            uint dispB = frame.Lines[midLine + engineBWordOffset];
            uint powcnt = frame.Lines[midLine + VideoFrame.WordsPerLine - 1];
            bool displaySwap = (powcnt & (1u << 15)) != 0;
            // NDS: DisplaySwap=1 时 Engine A 在上屏、Engine B 在下屏；DisplaySwap=0 时相反。
            string aPos = displaySwap ? "上屏(Main)" : "下屏(Sub)";
            string bPos = displaySwap ? "下屏(Sub)" : "上屏(Main)";

            // VRAMCNT 字节位于每行末尾（紧随两个引擎寄存器之后）
            var regs = new StringBuilder();
            regs.AppendLine($"timestamp={stamp}");
            regs.AppendLine($"DISPCNT_A=0x{dispA:X8} ({aPos})");
            regs.AppendLine($"DISPCNT_B=0x{dispB:X8} ({bPos})");
            regs.AppendLine($"POWCNT1=0x{powcnt:X8} DisplaySwap={(displaySwap ? 1 : 0)}");
            regs.AppendLine($"VRAM_size={vram.Length} Palettes_size={palettes.Length} OAM_size={oam.Length}");
            regs.AppendLine($"VRAMCNT={GetVramCntString()}");
            File.WriteAllText(Path.Combine(root, "regs.txt"), regs.ToString(), Encoding.UTF8);

            // 解析 VRAM 各 Bank 映射以精确导出 Engine A/B 的 OBJ 精灵与 BG0..BG3 完整 256×192 图层。
            var cards = new StringBuilder();
            var bgHtml = new StringBuilder();
            int dumped = 0;
            dumped += DumpEngineOam(root, "A", aPos, dispA, vram, 0x06400000u, palettes, 0x200, oam, 0, cards);
            dumped += DumpEngineOam(root, "B", bPos, dispB, vram, 0x06600000u, palettes, 0x600, oam, 0x400, cards);
            DumpEngineBgs(root, "B", bPos, frame, midLine + engineBWordOffset, dispB, vram, 0x06200000u, palettes, 0x400, bgHtml);

            string html = $$"""
                <!doctype html>
                <html lang="zh-CN">
                <head>
                <meta charset="utf-8" />
                <title>MM3 下屏/OAM/BG 导出 ({{stamp}})</title>
                <style>
                  body { background:#111613; color:#e6ebd8; font-family:Consolas,"Microsoft YaHei",monospace; margin:16px; }
                  h1, h2 { font-size:18px; margin:0 0 8px 0; color:#f2c96b; }
                  h2 { font-size:15px; margin-top:20px; }
                  .meta { color:#9fb08d; font-size:13px; margin-bottom:16px; }
                  .grid { display:flex; flex-wrap:wrap; gap:10px; }
                  .card { background:#1b241e; border:1px solid #354738; border-radius:6px; padding:8px; width:210px; font-size:12px; }
                  .card.sub { border-color:#d49f46; }
                  .bg-card { background:#1b241e; border:1px solid #d49f46; border-radius:6px; padding:8px; font-size:12px; }
                  .bg-card img { image-rendering:pixelated; background:repeating-conic-gradient(#263029 0% 25%, #1c241f 0% 50%) 50% / 12px 12px; display:block; margin-top:6px; }
                  .thumb { background:repeating-conic-gradient(#263029 0% 25%, #1c241f 0% 50%) 50% / 12px 12px; display:flex; align-items:center; justify-content:center; min-height:76px; margin-bottom:6px; border-radius:4px; }
                  .thumb img { image-rendering:pixelated; max-width:190px; max-height:128px; transform-origin:center; }
                  .hash { color:#9be564; word-break:break-all; }
                  .pos { color:#f2c96b; }
                </style>
                </head>
                <body>
                  <h1>MM3 下屏 BG + OAM 导出（{{dumped}} 个可见精灵）</h1>
                  <div class="meta">Engine A: DISPCNT=0x{{dispA:X8}} ({{aPos}}) | Engine B: DISPCNT=0x{{dispB:X8}} ({{bPos}}) | 原始数据: vram.bin / palettes.bin / oam.bin</div>
                  <h2>下屏 BG 图层（256×192，按真实 tilemap 渲染）</h2>
                  <div class="grid">
                {{bgHtml}}
                  </div>
                  <h2>OAM 精灵列表</h2>
                  <div class="grid">
                {{cards}}
                  </div>
                </body>
                </html>
                """;
            File.WriteAllText(Path.Combine(root, "index.html"), html, Encoding.UTF8);

            outputDir = root;
            GameLogger.Info("DUMP", $"已导出 {dumped} 个可见 OAM 精灵至 {root}");
            return true;
        }
        catch (Exception ex)
        {
            GameLogger.Error("DUMP", "导出下屏图块失败: " + ex.Message, ex);
            return false;
        }
    }

    private static void DumpEngineBgs(
        string root, string engine, string screenPos,
        VideoFrame frame, int engineLineWordOffset, uint dispCnt,
        byte[] vram, uint bgVramBaseAddr,
        byte[] palettes, int palOffset,
        StringBuilder bgHtml)
    {
        var tryLocate = GetTryLocateMethod();
        var bgRegs = new StringBuilder();
        for (int bg = 0; bg < 4; bg++)
        {
            bool enabled = (dispCnt & (1u << (8 + bg))) != 0;
            uint cntWord = frame.Lines[engineLineWordOffset + 2 + (bg >> 1)];
            ushort bgCnt = (ushort)((bg & 1) == 0 ? (cntWord & 0xFFFF) : (cntWord >> 16));
            uint ofsWord = frame.Lines[engineLineWordOffset + 4 + bg];
            int hOfs = (int)(ofsWord & 0x1FF);
            int vOfs = (int)((ofsWord >> 16) & 0x1FF);

            int charBase = ((bgCnt >> 2) & 0xF) * 0x4000;
            int screenBase = ((bgCnt >> 8) & 0x1F) * 0x800;
            bool is8bpp = (bgCnt & (1 << 7)) != 0;
            int screenSize = (bgCnt >> 14) & 3;
            int mapW = (screenSize & 1) != 0 ? 512 : 256;
            int mapH = (screenSize & 2) != 0 ? 512 : 256;

            bgRegs.AppendLine($"BG{bg}: enabled={(enabled ? 1 : 0)} CNT=0x{bgCnt:X4} charBase=0x{charBase:X5} screenBase=0x{screenBase:X5} {(is8bpp ? "8bpp" : "4bpp")} size={mapW}x{mapH} ofs=({hOfs},{vOfs})");
            if (!enabled) continue;

            using var bmp = new Bitmap(256, 192, PixelFormat.Format32bppArgb);
            bool anyOpaque = false;
            var tileInfo = new StringBuilder();
            for (int y = 0; y < 192; y++)
            {
                int my = (y + vOfs) % mapH;
                int tileY = my >> 3;
                int py = my & 7;
                for (int x = 0; x < 256; x++)
                {
                    int mx = (x + hOfs) % mapW;
                    int tileX = mx >> 3;
                    int px = mx & 7;
                    int block = 0;
                    if (mapW == 512 && tileX >= 32) { block += 1; tileX -= 32; }
                    if (mapH == 512 && tileY >= 32) { block += (mapW == 512 ? 2 : 1); tileY -= 32; }
                    uint entryAddr = bgVramBaseAddr + (uint)(screenBase + block * 0x800 + (tileY * 32 + tileX) * 2);
                    if (!TryMapVram(tryLocate, entryAddr, out int entryOff) || entryOff + 2 > vram.Length) continue;
                    ushort entry = BitConverter.ToUInt16(vram, entryOff);
                    int tileIdx = entry & 0x3FF;
                    bool hFlip = (entry & (1 << 10)) != 0;
                    bool vFlip = (entry & (1 << 11)) != 0;
                    int palBank = (entry >> 12) & 0xF;
                    int spx = hFlip ? (7 - px) : px;
                    int spy = vFlip ? (7 - py) : py;
                    uint tileAddr = bgVramBaseAddr + (uint)(charBase + tileIdx * (is8bpp ? 64 : 32));
                    if (!TryMapVram(tryLocate, tileAddr, out int tOff) || tOff < 0 || tOff >= vram.Length) continue;

                    int colorIdx = 0;
                    if (is8bpp)
                    {
                        int p = tOff + spy * 8 + spx;
                        if (p >= 0 && p < vram.Length) colorIdx = vram[p];
                    }
                    else
                    {
                        int p = tOff + spy * 4 + (spx >> 1);
                        if (p >= 0 && p < vram.Length)
                        {
                            byte b = vram[p];
                            colorIdx = (spx & 1) == 0 ? (b & 0xF) : (b >> 4);
                        }
                    }
                    if (colorIdx == 0) continue;
                    int pAddr = palOffset + (is8bpp ? colorIdx * 2 : (palBank * 16 + colorIdx) * 2);
                    if (pAddr + 2 > palettes.Length) continue;
                    ushort bgr = BitConverter.ToUInt16(palettes, pAddr);
                    int r = ((bgr & 0x1F) * 255) / 31;
                    int g = (((bgr >> 5) & 0x1F) * 255) / 31;
                    int bl = (((bgr >> 10) & 0x1F) * 255) / 31;
                    bmp.SetPixel(x, y, Color.FromArgb(255, r, g, bl));
                    anyOpaque = true;
                }
            }
            string file = $"bg_{engine}_{bg}.png";
            if (anyOpaque)
            {
                bmp.Save(Path.Combine(root, file), ImageFormat.Png);
                bgHtml.AppendLine(
                    $"    <div class=\"bg-card\"><div><b class=\"pos\">{engine} BG{bg} ({screenPos})</b> " +
                    $"{(is8bpp ? "8bpp" : "4bpp")} {mapW}x{mapH} char=0x{charBase:X5} map=0x{screenBase:X5} ofs=({hOfs},{vOfs})</div>" +
                    $"<img src=\"{file}\" width=\"512\" height=\"384\" /></div>");
            }
        }
        File.WriteAllText(Path.Combine(root, $"bg_{engine}_regs.txt"), bgRegs.ToString(), Encoding.UTF8);
    }

    private static int DumpEngineOam(
        string root, string engine, string screenPos, uint dispCnt,
        byte[] vram, uint objVramBaseAddr,
        byte[] palettes, int palOffset,
        byte[] oam, int oamOffset,
        StringBuilder cards)
    {
        bool objEnabled = (dispCnt & (1u << 12)) != 0;
        if (!objEnabled) return 0;

        bool is1D = (dispCnt & (1u << 4)) != 0;
        int boundaryShift = is1D ? (int)((dispCnt >> 20) & 3u) : 0;
        int tileStepBytes = is1D ? (32 << boundaryShift) : 32;
        bool isSub = screenPos.Contains("下屏");

        // 使用 NTRModern.VRAM.TryLocateARM9 逐地址精确映射（完全跟随实际 VRAMCNT 银行配置）。
        var tryLocate = GetTryLocateMethod();

        int count = 0;
        for (int i = 0; i < 128; i++)
        {
            int entry = oamOffset + i * 8;
            if (entry + 6 > oam.Length) break;

            ushort attr0 = BitConverter.ToUInt16(oam, entry);
            ushort attr1 = BitConverter.ToUInt16(oam, entry + 2);
            ushort attr2 = BitConverter.ToUInt16(oam, entry + 4);

            bool isAffine = (attr0 & (1 << 8)) != 0;
            bool disabled = !isAffine && (attr0 & (1 << 9)) != 0;
            if (disabled) continue;

            int y = attr0 & 0xFF;
            int x = attr1 & 0x1FF;
            if (x >= 256) x -= 512;
            if (y >= 192) y -= 256;

            int shape = (attr0 >> 14) & 3;
            int size = (attr1 >> 14) & 3;
            (int w, int h) = GetSpriteSize(shape, size);
            if (w <= 0 || h <= 0) continue;

            bool is8bpp = (attr0 & (1 << 13)) != 0;
            int tileIndex = attr2 & 0x3FF;
            int palBank = (attr2 >> 12) & 0xF;
            bool hFlip = !isAffine && (attr1 & (1 << 12)) != 0;
            bool vFlip = !isAffine && (attr1 & (1 << 13)) != 0;

            int tilesX = w / 8;
            int tilesY = h / 8;
            uint baseTileAddr = objVramBaseAddr + (uint)(tileIndex * tileStepBytes);

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            ulong hash = 14695981039346656037UL;
            bool anyOpaque = false;

            for (int ty = 0; ty < tilesY; ty++)
            {
                for (int tx = 0; tx < tilesX; tx++)
                {
                    int srcTileX = hFlip ? (tilesX - 1 - tx) : tx;
                    int srcTileY = vFlip ? (tilesY - 1 - ty) : ty;
                    int tileStride = is1D
                        ? (srcTileY * tilesX + srcTileX) * (is8bpp ? 64 : 32)
                        : (srcTileY * (is8bpp ? 16 : 32) + srcTileX) * (is8bpp ? 64 : 32);
                    uint tileAddr = baseTileAddr + (uint)tileStride;
                    if (!TryMapVram(tryLocate, tileAddr, out int tOff) || tOff < 0 || tOff >= vram.Length)
                        continue;

                    for (int py = 0; py < 8; py++)
                    {
                        int spy = vFlip ? (7 - py) : py;
                        for (int px = 0; px < 8; px++)
                        {
                            int spx = hFlip ? (7 - px) : px;
                            int colorIdx = 0;
                            if (is8bpp)
                            {
                                int idx = tOff + spy * 8 + spx;
                                if (idx >= 0 && idx < vram.Length) colorIdx = vram[idx];
                            }
                            else
                            {
                                int idx = tOff + spy * 4 + (spx >> 1);
                                if (idx >= 0 && idx < vram.Length)
                                {
                                    byte b = vram[idx];
                                    colorIdx = (spx & 1) == 0 ? (b & 0xF) : (b >> 4);
                                }
                            }
                            hash ^= (byte)colorIdx;
                            hash *= 1099511628211UL;
                            if (colorIdx == 0) continue;

                            int pAddr = palOffset + (is8bpp ? colorIdx * 2 : (palBank * 16 + colorIdx) * 2);
                            if (pAddr + 2 > palettes.Length) continue;
                            ushort bgr = BitConverter.ToUInt16(palettes, pAddr);
                            int r = ((bgr & 0x1F) * 255) / 31;
                            int g = (((bgr >> 5) & 0x1F) * 255) / 31;
                            int bl = (((bgr >> 10) & 0x1F) * 255) / 31;
                            bmp.SetPixel(tx * 8 + px, ty * 8 + py, Color.FromArgb(255, r, g, bl));
                            anyOpaque = true;
                        }
                    }
                }
            }

            if (!anyOpaque) continue;
            string file = $"oam_{engine}_{i:D3}.png";
            bmp.Save(Path.Combine(root, file), ImageFormat.Png);
            int scale = Math.Max(2, Math.Min(4, 128 / Math.Max(w, h)));
            cards.AppendLine(
                $"    <div class=\"card{(isSub ? " sub" : "")}\">" +
                $"<div class=\"thumb\"><img src=\"{file}\" width=\"{w * scale}\" height=\"{h * scale}\" /></div>" +
                $"<div><b class=\"pos\">{engine} ({screenPos})</b> #{i}</div>" +
                $"<div>pos=({x},{y}) size={w}x{h} {(is8bpp ? "8bpp" : "4bpp")}</div>" +
                $"<div>tile=0x{tileIndex:X3} pal={palBank}</div>" +
                $"<div class=\"hash\">hash=0x{hash:X16}</div></div>");
            count++;
        }
        return count;
    }

    private static System.Reflection.MethodInfo? GetTryLocateMethod()
    {
        var vramType = typeof(VideoFrame).Assembly.GetType("NTRModern.VRAM");
        return vramType?.GetMethod("TryLocateARM9",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
    }

    private static bool TryMapVram(System.Reflection.MethodInfo? method, uint address, out int offset)
    {
        offset = 0;
        if (method is null) return false;
        object?[] args = [address, 0];
        if (method.Invoke(null, args) is true && args[1] is int mapped)
        {
            offset = mapped;
            return true;
        }
        return false;
    }

    private static string GetVramCntString()
    {
        try
        {
            var vramType = typeof(VideoFrame).Assembly.GetType("NTRModern.VRAM");
            var field = vramType?.GetField("Control",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (field?.GetValue(null) is byte[] ctrl)
                return string.Join(",", ctrl.Select(b => $"{b:X2}"));
        }
        catch { }
        return "?";
    }

    private static (int w, int h) GetSpriteSize(int shape, int size) => (shape, size) switch
    {
        (0, 0) => (8, 8),
        (0, 1) => (16, 16),
        (0, 2) => (32, 32),
        (0, 3) => (64, 64),
        (1, 0) => (16, 8),
        (1, 1) => (32, 8),
        (1, 2) => (32, 16),
        (1, 3) => (64, 32),
        (2, 0) => (8, 16),
        (2, 1) => (8, 32),
        (2, 2) => (16, 32),
        (2, 3) => (32, 64),
        _ => (0, 0),
    };
}
