using System.Text;
using System.Text.Json;
using MetalMax3.Roguelike;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3;

internal readonly record struct WanBatterySaveSlot(
    bool Valid,
    int Slot,
    int Level,
    int Tanks,
    int Wanted,
    string Name,
    string Playtime,
    string Summary,
    string[] CharLabels);

/// <summary>
/// 读取原版《重装机兵3》64 KiB 电池存档（<c>data/saves/mm3.sav</c>）中的 3 个存档槽位摘要。
/// 已实测偏移：
///   - 文件头 0x0010 (u32): 默认选中槽位（0..2）
///   - 槽位基址: 0x0800 + slot * 0x2800
///   - +0x00 (u32): 魔数 0x4D4D3038 ("MM08")
///   - +0x10 (u32): 游戏时长（帧数，/60 得到秒）
///   - +0x1C (UTF-16LE? / 自定义字形): 玩家名（这里安全读取可打印字符，失败回退"猎人"）
///   - +0x28 (u8): 主角等级
///   - +0x2B (u8): 拥有战车数
///   - +0x2C (u8): 已击破赏金首数
/// </summary>
internal static class WanBatterySaveReader
{
    public const int SlotCount = 3;
    private const int HeaderDefaultSlotOffset = 0x0010;
    private const int SlotBaseOffset = 0x0800;
    private const int SlotStride = 0x2800;
    private const uint SlotMagic = 0x4D4D3038u;
    private const string PartyCacheFileName = "wan_party_cache.json";

    public static (WanBatterySaveSlot[] Slots, int DefaultSlot) Read(string dataFolder)
    {
        var slots = new WanBatterySaveSlot[SlotCount];
        for (int i = 0; i < SlotCount; i++)
        {
            slots[i] = new WanBatterySaveSlot(false, i, 0, 0, 0, "", "000:00", $"存档{i + 1}（空）",
                ["1号位", "2号位", "3号位"]);
        }

        var cache = LoadPartyCache(dataFolder);
        int defaultSlot = 0;
        try
        {
            string savPath = Path.Combine(dataFolder, "saves", "mm3.sav");
            if (!File.Exists(savPath))
            {
                return (slots, defaultSlot);
            }

            byte[] bytes = File.ReadAllBytes(savPath);
            if (bytes.Length < SlotBaseOffset + SlotCount * SlotStride)
            {
                return (slots, defaultSlot);
            }

            int rawDefault = BitConverter.ToInt32(bytes, HeaderDefaultSlotOffset);
            if (rawDefault is >= 0 and < SlotCount)
            {
                defaultSlot = rawDefault;
            }

            for (int i = 0; i < SlotCount; i++)
            {
                int off = SlotBaseOffset + i * SlotStride;
                uint magic = BitConverter.ToUInt32(bytes, off);
                if (magic != SlotMagic)
                {
                    continue;
                }

                uint frames = BitConverter.ToUInt32(bytes, off + 0x10);
                uint totalMinutes = frames / 3600u;
                string playtime = $"{totalMinutes / 60u:D3}:{totalMinutes % 60u:D2}";
                int level = bytes[off + 0x28];
                int tanks = bytes[off + 0x2B];
                int wanted = bytes[off + 0x2C];
                string name = TryReadName(bytes, off + 0x1C);
                string summary = $"存档{i + 1} · {name} · LV{level} · {playtime} · 战车{tanks} · 赏金{wanted}";
                string[] charLabels = cache.TryGetValue(i, out var cached) && cached is { Length: 3 }
                    ? cached
                    : [$"{name} · LV{level} (1号位)", "队员 2 (2号位)", "队员 3 (3号位)"];

                slots[i] = new WanBatterySaveSlot(true, i, level, tanks, wanted, name, playtime, summary, charLabels);
            }

            if (!slots[defaultSlot].Valid)
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (slots[i].Valid)
                    {
                        defaultSlot = i;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            GameLogger.Warn("WAN", $"读取电池存档摘要失败: {ex.Message}");
        }

        return (slots, defaultSlot);
    }

    public static void SavePartyCacheFromRam(string? dataFolder, int slot)
    {
        if (string.IsNullOrWhiteSpace(dataFolder) || slot is < 0 or >= SlotCount) return;
        try
        {
            var labels = new string[3];
            int validMembers = 0;
            Span<ushort> glyphs = stackalloc ushort[6];
            for (int i = 0; i < 3; i++)
            {
                sbyte rec = Memory.Peek<sbyte>(0x0219F7F4u + (uint)i);
                if (rec < 0)
                {
                    labels[i] = $"空位 ({i + 1}号位)";
                    continue;
                }
                uint humanAddr = 0x021A0BCCu + (uint)rec * 0x70u;
                for (int g = 0; g < 6; g++)
                    glyphs[g] = Memory.Peek<ushort>(humanAddr + (uint)(g * 2));
                string charName = RoguelikeOriginalData.DecodeNameGlyphs(glyphs);
                if (string.IsNullOrWhiteSpace(charName)) charName = $"队员{i + 1}";
                int jobId = Memory.Peek<byte>(humanAddr + 0x0Cu);
                int lv = Memory.Peek<ushort>(humanAddr + 0x10u);
                if (lv > 0) validMembers++;
                string job = RoguelikeOriginalData.JobName(jobId);
                labels[i] = $"{charName}·{job} LV{lv}";
            }

            if (validMembers == 0) return;

            var cache = LoadPartyCache(dataFolder);
            cache[slot] = labels;
            string path = Path.Combine(dataFolder, PartyCacheFileName);
            Directory.CreateDirectory(dataFolder);
            File.WriteAllText(path, JsonSerializer.Serialize(cache));
        }
        catch (Exception ex)
        {
            GameLogger.Warn("WAN", $"写入联机队伍缓存失败: {ex.Message}");
        }
    }

    private static Dictionary<int, string[]> LoadPartyCache(string dataFolder)
    {
        try
        {
            string path = Path.Combine(dataFolder, PartyCacheFileName);
            if (File.Exists(path))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<int, string[]>>(File.ReadAllText(path));
                if (parsed != null) return parsed;
            }
        }
        catch
        {
            // ignore corrupted cache
        }
        return new Dictionary<int, string[]>();
    }

    private static string TryReadName(byte[] bytes, int offset)
    {
        Span<ushort> glyphs = stackalloc ushort[6];
        for (int i = 0; i < 6; i++)
        {
            glyphs[i] = BitConverter.ToUInt16(bytes, offset + i * 2);
        }
        string decoded = RoguelikeOriginalData.DecodeNameGlyphs(glyphs);
        if (!string.IsNullOrWhiteSpace(decoded))
        {
            return decoded.Trim();
        }

        // 回退兼容 ASCII / 全角 ASCII。
        var sb = new StringBuilder(8);
        for (int i = 0; i < 6; i++)
        {
            ushort code = glyphs[i];
            if (code == 0 || code == 0xFFFF) break;
            if (code is >= 0x0021 and <= 0x007E)
            {
                sb.Append((char)code);
            }
            else if (code is >= 0xFF01 and <= 0xFF5E)
            {
                sb.Append((char)(code - 0xFEE0));
            }
            else
            {
                break;
            }
        }

        string name = sb.ToString().Trim();
        return name.Length > 0 ? name : "猎人";
    }
}
