using System.Globalization;
using System.Text.Json;

namespace MetalMax3;

/// <summary>
/// A2:战斗 L 型 3D 背景增强包(横向拓宽 + 外部 3D 贴图替换)。
/// <para>
/// 开关:环境变量 <c>MM3_HD_BATTLE_BG=1</c>(缺省 <c>0</c> = 完全原版基线行为:
/// 不拓宽模型、不隐藏任何多边形、不替换纹理)。
/// </para>
/// <para>
/// 贴图目录(相对 exe):<c>data/texturepack/battle_3d/</c>,
/// 命名 <c>tex_{vramOfs:X}_{origW}x{origH}.png</c>。
/// <c>vramOfs</c> 是 **字节地址**,与 <c>battle_polys.txt</c> 的 vramOfs 列同单位
/// (即 <c>(TEXIMAGE_PARAM &amp; 0xFFFF) &lt;&lt; 3</c>)。
/// 文件名里的 <c>origW x origH</c> 是**原版**贴图尺寸,用于匹配;PNG 自身可以是任意分辨率
/// (如 1920x1080 / 2720x1530),采样时按比例放大。
/// 例如 <c>tex_800_256x256.png</c> 可以是一张 1920x1080 的图。
/// </para>
/// </summary>
internal static class BattleBackdropPack
{
    /// <summary>进入战斗后等待多少帧再加载贴图(此时背景资源已就绪)。</summary>
    public const int SettleFrames = 20;

    /// <summary>没检测到远景背景时的兜底导出帧数(约 15 秒),便于排查异常场景。</summary>
    private const int DumpFallbackFrames = 900;

    /// <summary>环境变量开关是否打开。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>Optional root override (used by Android to point at writable filesDir/texturepack).</summary>
    public static string? RootOverride { get; set; }

    public static string Root => RootOverride ?? Path.Combine(AppContext.BaseDirectory, "data", "texturepack");

    public static string Battle3DRoot => Path.Combine(Root, "battle_3d");

    /// <summary>是否启用了按内容哈希匹配的 manifest 模式（battle_3d/manifest.json）。</summary>
    public static bool HasHashManifest => File.Exists(Path.Combine(Battle3DRoot, "manifest.json"));

    /// <summary>
    /// 读取 battle_3d/manifest.json（按文件修改时间缓存），返回 hash -> 条目。
    /// 文件路径限制在 battle_3d 目录内，避免 manifest 指向任意路径。
    /// </summary>
    public static Dictionary<string, HashTextureEntry> LoadHashManifest()
        => LoadManifestCore(Path.Combine(Battle3DRoot, "manifest.json"), Battle3DRoot,
            ref s_manifestStamp, ref s_manifest, "[A2-HASH]");

    private static Dictionary<string, HashTextureEntry> LoadManifestCore(
        string manifestPath, string baseDir, ref DateTime stampCache,
        ref Dictionary<string, HashTextureEntry>? dictCache, string logTag)
    {
        var result = new Dictionary<string, HashTextureEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(manifestPath))
            {
                dictCache = result;
                return result;
            }

            DateTime stamp = File.GetLastWriteTimeUtc(manifestPath);
            if (dictCache is not null && stamp == stampCache)
            {
                return dictCache;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (!doc.RootElement.TryGetProperty("entries", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array)
            {
                Console.Error.WriteLine($"{logTag} manifest.json 缺少 entries 数组");
                dictCache = result;
                stampCache = stamp;
                return result;
            }

            string rootFull = Path.GetFullPath(baseDir) + Path.DirectorySeparatorChar;
            foreach (JsonElement item in entries.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                string hash = item.TryGetProperty("hash", out JsonElement h) && h.ValueKind == JsonValueKind.String ? (h.GetString() ?? "") : "";
                string file = item.TryGetProperty("file", out JsonElement f) && f.ValueKind == JsonValueKind.String ? (f.GetString() ?? "") : "";
                string tex = item.TryGetProperty("tex", out JsonElement t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "") : "";
                int origW = item.TryGetProperty("origW", out JsonElement w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : 0;
                int origH = item.TryGetProperty("origH", out JsonElement hh) && hh.ValueKind == JsonValueKind.Number ? hh.GetInt32() : 0;
                hash = hash.Trim().ToLowerInvariant();
                if (hash.Length != 64 || file.Length == 0 || origW <= 0 || origH <= 0)
                {
                    continue;
                }
                string full = Path.GetFullPath(Path.Combine(baseDir, file));
                if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    continue;
                }
                result[hash] = new HashTextureEntry(hash, tex, origW, origH, full);
            }

            dictCache = result;
            stampCache = stamp;
            Console.Error.WriteLine($"{logTag} 已加载 manifest: {result.Count} 条 ({manifestPath})");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{logTag} 读取 manifest 失败: {ex.Message}");
            dictCache = result;
        }
        return result;
    }

    /// <summary>一个待加载的外部贴图文件。OrigWidth/OrigHeight 来自文件名,是原版贴图尺寸(匹配键)。</summary>
    public readonly record struct TextureFile(uint VramOfs, int OrigWidth, int OrigHeight, string Path);

    /// <summary>
    /// 哈希键控的高清贴图条目。Hash 是原版解码后 RGBA8 字节的 SHA-256（小写十六进制），
    /// 与运行时 VramTextureDumper 的输出一致；因此不依赖易复用的 VRAM 地址。
    /// </summary>
    public sealed record HashTextureEntry(string Hash, string Tex, int OrigWidth, int OrigHeight, string FullPath);

    private static bool s_envChecked;
    private static bool s_inBattlePrev;
    private static int s_framesInBattle;
    private static bool s_reloadRequested;
    private static bool s_dumped;
    private static bool s_textureDumpRequested;
    private static DateTime s_directoryStamp;
    private static DateTime s_manifestStamp;
    private static Dictionary<string, HashTextureEntry>? s_manifest;

    public static void Init()
    {
        if (s_envChecked)
        {
            return;
        }

        s_envChecked = true;
        string? value = Environment.GetEnvironmentVariable("MM3_HD_BATTLE_BG");
        value = value?.Trim();
        Enabled = value is "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        Console.Error.WriteLine($"[A2] MM3_HD_BATTLE_BG={(Enabled ? 1 : 0)}");
    }

    /// <summary>
    /// 每帧调用一次。维护战斗状态与 <see cref="NTRModern.GeometryDebug.BattleBgWidenScale"/>。
    /// 返回 true 表示本帧需要(重新)加载外部 3D 贴图。
    /// </summary>
    /// <param name="inBattle">当前是否处于战斗。</param>
    /// <param name="marginWidth">当前生效的横向边距(像素)。</param>
    /// <param name="farBackgroundSeen">上一帧是否已出现远景背景多边形(深度 &gt;= 16000000)。</param>
    public static bool OnFrame(bool inBattle, int marginWidth, bool farBackgroundSeen)
    {
        Init();

        if (!Enabled)
        {
            NTRModern.GeometryDebug.BattleBgWidenScale = 1.0f;
            s_inBattlePrev = inBattle;
            s_framesInBattle = 0;
            return false;
        }

        if (inBattle != s_inBattlePrev)
        {
            s_inBattlePrev = inBattle;
            s_framesInBattle = 0;
            s_dumped = false;
            s_textureDumpRequested = false;
            if (!inBattle)
            {
                s_reloadRequested = false;
            }
        }

        // 只在战斗中且真的开了横向边距时拓宽;MarginWidth=0 时保持 1.0(基线)。
        NTRModern.GeometryDebug.BattleBgWidenScale =
            inBattle && marginWidth > 0 ? (256f + (2f * marginWidth)) / 256f : 1.0f;

        if (!inBattle)
        {
            return false;
        }

        ++s_framesInBattle;

        if (s_framesInBattle == SettleFrames)
        {
            s_reloadRequested = true;
        }
        else if (s_framesInBattle > SettleFrames && s_framesInBattle % 20 == 0)
        {
            LivePoll();
        }

        // 快照时机:首次真正看到远景背景多边形时导一次;久等不到则兜底导一次。
        if (!s_dumped && s_framesInBattle > 2 && (farBackgroundSeen || s_framesInBattle >= DumpFallbackFrames))
        {
            try
            {
                NTRModern.GeometryDebug.Dump(Path.Combine(Root, "battle_polys.txt"));
                s_dumped = true;

                // 与 battle_polys.txt 同一时机请求导出背景贴图;仅在真正看到远景背景时。
                if (farBackgroundSeen)
                {
                    s_textureDumpRequested = true;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[A2] 导出 battle_polys.txt 失败: {ex.Message}");
            }
        }

        if (s_reloadRequested)
        {
            s_reloadRequested = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 取出并清除"导出背景 3D 贴图"请求。每次战斗最多置位一次,由宿主在帧回调里消费,
    /// 因此不会在帧循环中产生持续的导出开销。
    /// </summary>
    public static bool TakeTextureDumpRequest()
    {
        if (!s_textureDumpRequested)
        {
            return false;
        }

        s_textureDumpRequested = false;
        return true;
    }

    /// <summary>低频轮询(战斗中每 20 帧):dump.flag 强制导出;battle_3d 目录变化触发贴图重载。</summary>
    private static void LivePoll()
    {
        try
        {
            string flag = Path.Combine(Root, "dump.flag");
            if (File.Exists(flag))
            {
                File.Delete(flag);
                NTRModern.GeometryDebug.Dump(Path.Combine(Root, "battle_polys.txt"));
            }

            if (Directory.Exists(Battle3DRoot))
            {
                DateTime stamp = Directory.GetLastWriteTimeUtc(Battle3DRoot);
                string manifest = Path.Combine(Battle3DRoot, "manifest.json");
                if (File.Exists(manifest))
                {
                    DateTime manifestStamp = File.GetLastWriteTimeUtc(manifest);
                    if (manifestStamp > stamp)
                    {
                        stamp = manifestStamp;
                    }
                }
                if (stamp != s_directoryStamp)
                {
                    s_directoryStamp = stamp;
                    s_reloadRequested = true;
                }
            }
        }
        catch
        {
            // 轮询失败不影响渲染。
        }
    }

    /// <summary>扫描 battle_3d 目录中的 tex_{vramOfs:X}_{origW}x{origH}.png。</summary>
    public static List<TextureFile> ScanTextureFiles()
    {
        var files = new List<TextureFile>();
        try
        {
            if (!Directory.Exists(Battle3DRoot))
            {
                return files;
            }

            foreach (string path in Directory.EnumerateFiles(Battle3DRoot, "tex_*.png"))
            {
                if (TryParseTextureName(Path.GetFileNameWithoutExtension(path), out uint vramOfs, out int origWidth, out int origHeight))
                {
                    files.Add(new TextureFile(vramOfs, origWidth, origHeight, path));
                }
                else
                {
                    Console.Error.WriteLine($"[A2] 文件名不符合 tex_{{vramOfs:X}}_{{origW}}x{{origH}}.png: {Path.GetFileName(path)}");
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[A2] 扫描 battle_3d 失败: {ex.Message}");
        }

        return files;
    }

    private static bool TryParseTextureName(string name, out uint vramOfs, out int origWidth, out int origHeight)
    {
        vramOfs = 0;
        origWidth = 0;
        origHeight = 0;
        if (!name.StartsWith("tex_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] parts = name[4..].Split('_');
        if (parts.Length != 2)
        {
            return false;
        }

        if (!uint.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vramOfs))
        {
            return false;
        }

        int separator = parts[1].IndexOf('x');
        if (separator <= 0)
        {
            return false;
        }

        return int.TryParse(parts[1][..separator], NumberStyles.Integer, CultureInfo.InvariantCulture, out origWidth)
            && int.TryParse(parts[1][(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out origHeight)
            && origWidth > 0
            && origHeight > 0;
    }

    /// <summary>
    /// 生成用于验证 UV 方向与 16:9 接缝的测试贴图:
    /// 洋红边框(U/V 极值)、蓝色原点块(UV 原点)、黄色 32px 主网格、灰色 8px 细刻度,
    /// 以及底色渐变 —— 红色随 U 增大、绿色随 V 增大,方向一眼可辨。
    /// </summary>
    public static byte[] BuildTestTexture(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        int spanX = Math.Max(width - 1, 1);
        int spanY = Math.Max(height - 1, 1);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool isBorder = x == 0 || y == 0 || x == width - 1 || y == height - 1;
                bool isOrigin = x < 16 && y < 16;
                bool isGrid = x % 32 == 0 || y % 32 == 0;
                bool isTick = x % 8 == 0 || y % 8 == 0;
                byte r, g, b;
                if (isBorder)
                {
                    (r, g, b) = ((byte)255, (byte)0, (byte)255);
                }
                else if (isOrigin)
                {
                    (r, g, b) = ((byte)0, (byte)96, (byte)255);
                }
                else if (isGrid)
                {
                    (r, g, b) = ((byte)255, (byte)255, (byte)0);
                }
                else if (isTick)
                {
                    (r, g, b) = ((byte)80, (byte)80, (byte)100);
                }
                else
                {
                    (r, g, b) = ((byte)(x * 255 / spanX), (byte)(y * 255 / spanY), (byte)48);
                }

                int offset = ((y * width) + x) * 4;
                rgba[offset] = r;
                rgba[offset + 1] = g;
                rgba[offset + 2] = b;
                rgba[offset + 3] = 255;
            }
        }

        return rgba;
    }
}
