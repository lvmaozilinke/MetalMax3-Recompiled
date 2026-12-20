namespace MetalMax3;

/// <summary>
/// A2-FIELD:大世界(非战斗)3D 远景背景的高清贴图替换。
/// <para>
/// 与战斗 <see cref="BattleBackdropPack"/> 共用同一个开关 <c>MM3_HD_BATTLE_BG</c> 与同一套
/// 按内容哈希匹配的机制;贴图包目录为 <c>data/texturepack/world_3d/</c>,清单为
/// <c>world_3d/manifest.json</c>(格式与 battle_3d 完全一致:<c>{"entries":[{hash,file,tex,origW,origH}]}</c>)。
/// </para>
/// <para>
/// 大世界的地面/远景贴图同样走远景背景多边形(z &gt;= 16,000,000),着色器里的
/// <c>HdTextureLookup</c> 只要求 HD 表非空且当前多边形是远景背景,因此宿主只需在非战斗时
/// 按当前帧实际用到的远景贴图内容哈希绑定高清图;非远景多边形、未匹配的贴图仍走原 VRAM。
/// 地图切换后旧绑定会被撤掉并重新匹配,避免同一 (vramOfs,w,h) 串用到上一张地图的高清图。
/// </para>
/// </summary>
internal static class FieldBackdropPack
{
    /// <summary>开关与战斗高清共用 <c>MM3_HD_BATTLE_BG</c>(settings.ini 的 video.hd_battle_bg)。</summary>
    public static bool Enabled => BattleBackdropPack.Enabled;

    public static string World3DRoot => Path.Combine(BattleBackdropPack.Root, "world_3d");

    public static string ManifestPath => Path.Combine(World3DRoot, "manifest.json");

    public static bool HasHashManifest => File.Exists(ManifestPath);

    /// <summary>manifest 文件版本(修改时间 ticks);进程运行期间重新生成贴图包时以此触发重新绑定。</summary>
    public static long ManifestVersion
    {
        get
        {
            try
            {
                return File.GetLastWriteTimeUtc(ManifestPath).Ticks;
            }
            catch
            {
                return 0;
            }
        }
    }

    private static DateTime s_manifestStamp;
    private static Dictionary<string, BattleBackdropPack.HashTextureEntry>? s_manifest;

    /// <summary>读取 world_3d/manifest.json(按文件修改时间缓存),返回 hash -&gt; 条目。</summary>
    public static Dictionary<string, BattleBackdropPack.HashTextureEntry> LoadHashManifest()
        => BattleBackdropPack.LoadManifestCore(ManifestPath, World3DRoot,
            ref s_manifestStamp, ref s_manifest, "[WORLD-HASH]");
}
