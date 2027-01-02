namespace MetalMax3.Experimental;

/// <summary>
/// 内存级替换 SubMenu/pack_data.pak（FAT 145）与 SubMenu/Town/pack_data.pak（FAT 147）：
/// - 从 data/texturepack/submenu_zh_opt20/ 读取汉化包，在 Game.Start 的 prepareRom 回调内追加到内存 ROM 副本并更新 FAT 表。
/// - 绝不修改磁盘上的 dist\data\mm3.nds，保留原始 SHA-256 校验与存档兼容性。
/// - 零帧延迟、零色差、零模糊，原生适配叠加视口优化（CornerOverlay）。
/// </summary>
internal static class SubmenuZhPackPatcher
{
    private const int SubMenuFatId = 145;
    private const int SubMenuTownFatId = 147;

    internal static byte[] Apply(byte[] rom, string dataFolder)
    {
        try
        {
            string dir = Path.Combine(dataFolder, "texturepack", "submenu_zh_opt20");
            if (!Directory.Exists(dir)) return rom;

            var replacements = new List<(int FatId, string Name, byte[] Data)>();
            TryAdd(replacements, SubMenuFatId, "SubMenu/pack_data.pak", Path.Combine(dir, "submenu_pack_data.pak"), 138, rom);
            TryAdd(replacements, SubMenuTownFatId, "SubMenu/Town/pack_data.pak", Path.Combine(dir, "submenu_town_pack_data.pak"), 33, rom);
            if (replacements.Count == 0) return rom;

            int fatTableOffset = BitConverter.ToInt32(rom, 64 + 8);
            int total = rom.Length;
            var staged = new List<(int FatAddr, int Start, byte[] Data, string Name)>(replacements.Count);
            foreach (var (fid, name, bytes) in replacements)
            {
                int fatAddr = fatTableOffset + 8 * fid;
                if (fatAddr + 8 > rom.Length) continue;
                total = (total + 511) & ~511;
                staged.Add((fatAddr, total, bytes, name));
                total += bytes.Length;
            }
            if (staged.Count == 0) return rom;

            byte[] copy = new byte[(total + 511) & ~511];
            rom.CopyTo(copy, 0);
            foreach (var (fatAddr, start, bytes, name) in staged)
            {
                bytes.CopyTo(copy, start);
                BitConverter.TryWriteBytes(copy.AsSpan(fatAddr), start);
                BitConverter.TryWriteBytes(copy.AsSpan(fatAddr + 4), start + bytes.Length);
                GameLogger.Info("SUBMENU-ZH", $"已注入 {name} ({bytes.Length} 字节 -> 内存 ROM 0x{start:X})");
            }
            return copy;
        }
        catch (Exception ex)
        {
            GameLogger.Warn("SUBMENU-ZH", $"跳过内存汉化包注入: {ex.Message}");
            return rom;
        }
    }

    private static void TryAdd(List<(int, string, byte[])> list, int fatId, string label, string path, int expectedCount, byte[] rom)
    {
        if (!File.Exists(path)) return;
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length < 8) return;
        ushort count = BitConverter.ToUInt16(bytes, 0);
        if (count != expectedCount)
        {
            GameLogger.Warn("SUBMENU-ZH", $"跳过 {label}: 条目数不匹配 ({count} != {expectedCount})");
            return;
        }
        // Double-check existing ROM entry count too
        int fatTableOffset = BitConverter.ToInt32(rom, 64 + 8);
        int fatAddr = fatTableOffset + 8 * fatId;
        if (fatAddr + 8 > rom.Length) return;
        int origStart = BitConverter.ToInt32(rom, fatAddr);
        int origEnd = BitConverter.ToInt32(rom, fatAddr + 4);
        if (origStart < 0 || origEnd <= origStart + 2 || origEnd > rom.Length) return;
        ushort origCount = BitConverter.ToUInt16(rom, origStart);
        if (origCount != expectedCount)
        {
            GameLogger.Warn("SUBMENU-ZH", $"跳过 {label}: 原 ROM 条目数不匹配 ({origCount} != {expectedCount})");
            return;
        }
        list.Add((fatId, label, bytes));
    }
}
