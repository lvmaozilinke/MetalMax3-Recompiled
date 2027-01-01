using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ARM9Memory = NTRModern.ARM9.Memory;

namespace MetalMax3;

/// <summary>
/// 文件驱动的自定义金手指：默认读取 <c>data/cheats/custom.txt</c>（可用环境变量
/// <c>MM3_CUSTOM_CHEATS</c> 指定其它路径）。
/// <para>支持两种写法，可在同一文件中混用：</para>
/// <list type="number">
///   <item><description>简单写入：<c>地址:值[:宽度]</c>（全部十六进制，宽度 1/2/4）。</description></item>
///   <item><description>Action Replay 码：<c>XXXXXXXX YYYYYYYY</c>，一行一条，按顺序执行。</description></item>
/// </list>
/// <para>
/// 支持 <c>:标题</c> / <c>[标题]</c> 分段，标题及其后多行代码为一组，
/// <c>off </c> 前缀可停用单行或整段。
/// 保存后约半秒自动热重载；设置 → 金手指 页内也可以直接编辑、保存、逐组开关和手动重载。
/// 联机激活时整体跳过，绝不写入联机对局。
/// </para>
/// </summary>
internal static class CustomCheats
{
    private const uint RamBase = 0x02000000u;
    private const uint RamEnd = 0x02400000u;
    private const int RamSize = 0x400000;
    private const uint KeyInputAddress = 0x04000130u;
    private const uint IoBase = 0x04000000u;
    private const uint IoEnd = 0x04001000u;

    /// <summary>每段代码每帧最多执行的指令数，防止用户写错循环次数把游戏卡死。</summary>
    private const int MaxOpsPerBlockPerFrame = 200_000;

    /// <summary>单次循环最多重复次数（C 码的 YYYYYYYY 值，实际执行次数为该值 + 1）。</summary>
    private const uint MaxLoopCount = 0x10000;

    private const int MaxCondDepth = 32;
    private const int MaxLoopDepth = 8;

    private enum OpKind : byte
    {
        Simple,
        Ar,
    }

    private readonly record struct Op(OpKind Kind, uint Code, uint Value, byte SimpleWidth);

    private sealed class Block
    {
        public List<Op> Ops { get; } = [];
    }

    private readonly record struct SectionTitle(int LineIndex, string Name, bool Enabled, bool BracketStyle);

    private readonly record struct LoopFrame(int BodyStart, uint Remaining, bool SavedActive);

    private static readonly object s_gate = new();
    private static List<Block> s_blocks = [];
    private static string s_path = "";
    private static string s_text = "";
    private static string s_status = "尚未加载";
    private static DateTime s_lastWriteUtc;
    private static long s_lastLength = -1;
    private static long s_lastPollTick;
    private static long s_version;
    private static bool s_initialized;
    private static bool s_dryRun;
    private static long s_dryRunWrites;
    private static long s_budgetWarnTick;

    /// <summary>每次文件重新加载后自增，宿主据此决定是否把文本/状态推送给 UI。</summary>
    public static long Version => Interlocked.Read(ref s_version);

    /// <summary>当前自定义金手指文件路径（未初始化时为空串）。</summary>
    public static string FilePath
    {
        get
        {
            lock (s_gate)
            {
                return s_path;
            }
        }
    }

    /// <summary>最近一次加载的文件正文（用于菜单内文本编辑器）。</summary>
    public static string CurrentText
    {
        get
        {
            lock (s_gate)
            {
                return s_text;
            }
        }
    }

    /// <summary>最近一次加载结果的中文摘要，用于菜单状态行与提示。</summary>
    public static string Status
    {
        get
        {
            lock (s_gate)
            {
                return s_status;
            }
        }
    }

    /// <summary>启动时调用一次：定位文件、不存在则生成模板并首次加载。</summary>
    public static void Initialize(string dataFolder)
    {
        bool dryRun = Environment.GetEnvironmentVariable("MM3_AR_DRYRUN") == "1";
        string? custom = Environment.GetEnvironmentVariable("MM3_CUSTOM_CHEATS");
        string path;
        try
        {
            path = string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(dataFolder, "cheats", "custom.txt")
                : Path.GetFullPath(custom.Trim());
        }
        catch
        {
            path = Path.Combine(dataFolder, "cheats", "custom.txt");
        }

        lock (s_gate)
        {
            s_dryRun = dryRun;
            s_dryRunWrites = 0;
            s_path = path;
            s_initialized = true;
        }

        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (!File.Exists(path))
            {
                File.WriteAllText(path, Template, new UTF8Encoding(false));
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[CUSTOM] 创建自定义金手指文件失败: " + e.Message);
        }

        ReloadInternal(force: true);
    }

    /// <summary>确保文件存在（菜单「打开文件」前调用），返回文件完整路径。</summary>
    public static string EnsureFile()
    {
        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                return "";
            }

            try
            {
                string? dir = Path.GetDirectoryName(s_path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (!File.Exists(s_path))
                {
                    File.WriteAllText(s_path, Template, new UTF8Encoding(false));
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("[CUSTOM] 创建自定义金手指文件失败: " + e.Message);
            }

            return s_path;
        }
    }

    /// <summary>每帧调用一次：每隔约半秒检查文件修改时间并热重载，然后执行全部已启用的自定义金手指。</summary>
    public static void Apply()
    {
        Poll();
        if (WanMultiplayer.IsActive)
        {
            return;  // 联机模式:自定义金手指整体不执行
        }

        List<Block> blocks;
        lock (s_gate)
        {
            if (!s_initialized)
            {
                return;
            }

            blocks = s_blocks;
        }

        if (blocks.Count == 0)
        {
            return;
        }

        byte[]? ram = NTRModern.WanHooks.MainRam;
        if (ram is null || ram.Length < RamSize)
        {
            return;
        }

        foreach (Block block in blocks)
        {
            ExecuteBlock(ram, block);
        }
    }

    /// <summary>强制从磁盘重新加载（菜单「重新加载」按钮）。</summary>
    public static void ReloadNow(out string status)
    {
        status = ReloadInternal(force: true);
    }

    /// <summary>保存菜单内编辑的文本并立即重新加载。返回结果摘要。</summary>
    public static bool SaveText(string text, out string status)
    {
        text ??= "";
        if (text.IndexOf('\0') >= 0)
        {
            text = text.Replace("\0", "");
        }

        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                status = "自定义金手指尚未初始化";
                return false;
            }

            try
            {
                string? dir = Path.GetDirectoryName(s_path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 先写临时文件再替换，避免编辑器/宿主同时读取到半截内容。
                string tmp = s_path + ".tmp";
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                File.Move(tmp, s_path, overwrite: true);
            }
            catch (Exception e)
            {
                status = "保存失败：" + e.Message;
                s_status = status;
                Console.Error.WriteLine("[CUSTOM] " + status);
                return false;
            }
        }

        status = ReloadInternal(force: true);
        return true;
    }

    /// <summary>
    /// 切换指定分组的启用状态：只改写该组标题行的 off 标记，其余内容保持不变，
    /// 写回文件后立即重新加载。index 与界面上按文件顺序显示的分组一一对应。
    /// </summary>
    public static bool SetSectionEnabled(int index, string expectedTitle, bool enabled, out string status)
    {
        string path;
        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                status = "自定义金手指尚未初始化";
                return false;
            }

            path = s_path;
        }

        try
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            string normalized = NormalizeNewlines(text);
            string[] lines = normalized.Split('\n');
            List<SectionTitle> sections = ParseSectionTitles(normalized);
            if (index < 0 || index >= sections.Count)
            {
                status = "自定义金手指分组不存在，文件可能已被修改。";
                return false;
            }

            SectionTitle section = sections[index];
            expectedTitle ??= "";
            if (!string.Equals(section.Name, expectedTitle, StringComparison.Ordinal))
            {
                status = "自定义金手指分组已变化，请回到列表刷新后重试。";
                return false;
            }

            string raw = lines[section.LineIndex];
            int indentEnd = 0;
            while (indentEnd < raw.Length && char.IsWhiteSpace(raw[indentEnd]))
            {
                indentEnd++;
            }

            if (indentEnd < raw.Length && raw[indentEnd] == '\uFEFF')
            {
                indentEnd++;
            }

            string indent = raw[..indentEnd];
            string marker = enabled ? "" : "off ";
            lines[section.LineIndex] = section.BracketStyle
                ? indent + "[" + marker + section.Name + "]"
                : indent + ":" + marker + section.Name;

            string newText = string.Join("\n", lines);
            if (text.Contains("\r\n", StringComparison.Ordinal))
            {
                newText = newText.Replace("\n", "\r\n", StringComparison.Ordinal);
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // 与 SaveText 一样先写临时文件再替换，避免外部编辑器读到半截文件。
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, newText, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e)
        {
            status = "切换自定义金手指失败：" + e.Message;
            s_status = status;
            Console.Error.WriteLine("[CUSTOM] " + status);
            return false;
        }

        status = ReloadInternal(force: true);
        return true;
    }

    /// <summary>
    /// 一键关闭所有自定义金手指分组：把每个分组标题行都写成 off 标记，其余内容保持不变，
    /// 写回文件后立即重新加载。没有分组时视为成功。
    /// </summary>
    public static bool DisableAllSections(out string status)
    {
        string path;
        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                status = "自定义金手指尚未初始化";
                return false;
            }

            path = s_path;
        }

        try
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            string normalized = NormalizeNewlines(text);
            string[] lines = normalized.Split('\n');
            List<SectionTitle> sections = ParseSectionTitles(normalized);
            if (sections.Count == 0)
            {
                status = "没有可关闭的自定义金手指分组。";
                return true;
            }

            int enabledCount = 0;
            foreach (SectionTitle section in sections)
            {
                string raw = lines[section.LineIndex];
                int indentEnd = 0;
                while (indentEnd < raw.Length && char.IsWhiteSpace(raw[indentEnd]))
                {
                    indentEnd++;
                }

                if (indentEnd < raw.Length && raw[indentEnd] == '\uFEFF')
                {
                    indentEnd++;
                }

                string indent = raw[..indentEnd];
                lines[section.LineIndex] = section.BracketStyle
                    ? indent + "[off " + section.Name + "]"
                    : indent + ":off " + section.Name;
                if (section.Enabled)
                {
                    enabledCount++;
                }
            }

            string newText = string.Join("\n", lines);
            if (text.Contains("\r\n", StringComparison.Ordinal))
            {
                newText = newText.Replace("\n", "\r\n", StringComparison.Ordinal);
            }

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // 与 SaveText / SetSectionEnabled 一样先写临时文件再替换。
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, newText, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);

            ReloadInternal(force: true);
            status = enabledCount > 0
                ? $"已关闭 {enabledCount} 组自定义金手指（共 {sections.Count} 组）。"
                : "自定义金手指已经全部处于关闭状态。";
            return true;
        }
        catch (Exception e)
        {
            status = "关闭自定义金手指失败：" + e.Message;
            s_status = status;
            Console.Error.WriteLine("[CUSTOM] " + status);
            return false;
        }
    }

    private static string NormalizeNewlines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>
    /// 与执行解析器相同的分段边界规则，仅收集带标题的分组；用于界面分组索引与写回定位。
    /// </summary>
    private static List<SectionTitle> ParseSectionTitles(string text)
    {
        List<SectionTitle> sections = [];
        string[] lines = NormalizeNewlines(text).Split('\n');
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string line = lines[lineIndex].Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//") || line.StartsWith(';'))
            {
                continue;
            }

            if (TryParseSectionTitle(line, out string name, out bool enabled, out bool bracketStyle)
                && name.Length > 0)
            {
                sections.Add(new SectionTitle(lineIndex, name, enabled, bracketStyle));
            }
        }

        return sections;
    }

    private static bool TryParseSectionTitle(string line, out string name, out bool enabled, out bool bracketStyle)
    {
        name = "";
        enabled = true;
        bracketStyle = false;
        if (line.StartsWith(':'))
        {
            // 与原执行解析器一致：: 开头的标题允许历史写法 ::标题，开头的冒号全部忽略。
            name = line.TrimStart(':').Trim();
        }
        else if (line.StartsWith('[') && line.EndsWith(']'))
        {
            name = line[1..^1].Trim();
            bracketStyle = true;
        }
        else
        {
            return false;
        }

        if (name.StartsWith("off ", StringComparison.OrdinalIgnoreCase))
        {
            enabled = false;
            name = name[4..].Trim();
        }

        return true;
    }

    /// <summary>每秒检查一次文件修改时间/长度，变化则自动重新加载。</summary>
    private static void Poll()
    {
        string path;
        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                return;
            }

            path = s_path;
        }

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref s_lastPollTick) < 500)
        {
            return;
        }

        Interlocked.Exchange(ref s_lastPollTick, now);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return;
            }

            bool changed;
            lock (s_gate)
            {
                changed = info.LastWriteTimeUtc != s_lastWriteUtc || info.Length != s_lastLength;
            }

            if (changed)
            {
                ReloadInternal(force: false);
            }
        }
        catch
        {
            // 文件被编辑器占用/暂不可读时忽略，下次再试。
        }
    }

    private static string ReloadInternal(bool force)
    {
        string path;
        lock (s_gate)
        {
            if (!s_initialized || string.IsNullOrEmpty(s_path))
            {
                return "自定义金手指尚未初始化";
            }

            path = s_path;
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception e)
        {
            string error = "读取自定义金手指失败：" + e.Message;
            lock (s_gate)
            {
                s_status = error;
            }

            Console.Error.WriteLine("[CUSTOM] " + error);
            return error;
        }

        List<Block> blocks = [];
        int simpleCount = 0;
        int arCount = 0;
        int ignored = 0;
        int asmPatchCount = 0;
        bool sectionEnabled = true;
        Block? current = null;

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int skipDataWords = 0;
        foreach (string raw in lines)
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//") || line.StartsWith(';'))
            {
                continue;
            }

            // E 码（补丁/ASM 注入）本身不支持；它后面 YYYYYYYY 字节是注入数据，
            // 不是 AR 指令。这里按 4 字节一个字跳过，避免把数据行误当成 AR 码执行。
            if (skipDataWords > 0)
            {
                skipDataWords--;
                continue;
            }

            // 以 : 开头的是金手指标题（中文数据库常见格式），同时作为分段边界：
            // 下一个标题开始新的一段（默认开启），因此可以用 :off 标题 / [off 标题] 关闭单段。
            if (line.StartsWith(':'))
            {
                string name = line.TrimStart(':').Trim();
                sectionEnabled = true;
                if (name.StartsWith("off ", StringComparison.OrdinalIgnoreCase))
                {
                    sectionEnabled = false;
                    name = name[4..].Trim();
                }

                current = null;
                continue;
            }

            // [名称] 开启一段；[off 名称] 关闭整段。
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string name = line[1..^1].Trim();
                sectionEnabled = true;
                if (name.StartsWith("off ", StringComparison.OrdinalIgnoreCase))
                {
                    sectionEnabled = false;
                }

                current = null;
                continue;
            }

            bool lineEnabled = sectionEnabled;
            if (lineEnabled && line.StartsWith("off ", StringComparison.OrdinalIgnoreCase))
            {
                lineEnabled = false;
                line = line[4..].Trim();
            }

            if (!lineEnabled)
            {
                continue;
            }

            Op op;
            if (TryParseAr(line, out Op ar))
            {
                op = ar;
                arCount++;
                if (((op.Code >> 28) & 0x0Fu) == 0xEu)
                {
                    asmPatchCount++;
                    skipDataWords = (int)((op.Value + 3u) / 4u);
                }
            }
            else
            {
                string[] parts = line.Split([':', ' ', '\t', '=', ','], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2
                    || !TryParseHex(parts[0], out uint address)
                    || !TryParseHex(parts[1], out uint value))
                {
                    ignored++;
                    continue;
                }

                int width = value switch
                {
                    <= 0xFF => 1,
                    <= 0xFFFF => 2,
                    _ => 4,
                };
                if (parts.Length >= 3
                    && (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int explicitWidth)
                        || TryParseHex(parts[2], out uint hexWidth) && (explicitWidth = (int)hexWidth) > 0)
                    && explicitWidth is 1 or 2 or 4)
                {
                    width = explicitWidth;
                }

                if (!IsMainRam(address, width))
                {
                    ignored++;
                    continue;
                }

                op = new Op(OpKind.Simple, address, value, (byte)width);
                simpleCount++;
            }

            current ??= new Block();
            if (blocks.Count == 0 || !ReferenceEquals(blocks[^1], current))
            {
                blocks.Add(current);
            }

            current.Ops.Add(op);
        }

        // 丢弃没有任何有效指令的段，避免空段每帧参与遍历。
        blocks.RemoveAll(b => b.Ops.Count == 0);

        string displayPath = DisplayPath(path);
        string summary = ignored > 0
            ? $"已加载 {simpleCount} 条写入 + {arCount} 条 AR 码，忽略 {ignored} 行 · {displayPath}"
            : $"已加载 {simpleCount} 条写入 + {arCount} 条 AR 码 · {displayPath}";
        if (asmPatchCount > 0)
        {
            summary += $"（检测到 {asmPatchCount} 条 E 码/ASM 注入，静态重编译版不支持改指令型金手指）";
        }

        lock (s_gate)
        {
            s_blocks = blocks;
            s_text = text;
            s_status = summary;
            try
            {
                var info = new FileInfo(path);
                s_lastWriteUtc = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
                s_lastLength = info.Exists ? info.Length : -1;
            }
            catch
            {
                s_lastWriteUtc = DateTime.MinValue;
                s_lastLength = -1;
            }

            Interlocked.Increment(ref s_version);
        }

        Interlocked.Exchange(ref s_lastPollTick, Environment.TickCount64);
        Console.Error.WriteLine(
            $"[CUSTOM] {summary}" + (force ? "" : " (热重载)"));
        return summary;
    }

    private static string DisplayPath(string path)
    {
        try
        {
            string rel = Path.GetRelativePath(AppContext.BaseDirectory, path);
            return rel.StartsWith("..", StringComparison.Ordinal) ? path : rel;
        }
        catch
        {
            return path;
        }
    }

    private static void ExecuteBlock(byte[] ram, Block block)
    {
        uint offset = 0;
        uint data = 0;
        bool active = true;
        Span<bool> condStack = stackalloc bool[MaxCondDepth];
        int condDepth = 0;
        Span<LoopFrame> loopStack = stackalloc LoopFrame[MaxLoopDepth];
        int loopDepth = 0;
        int executed = 0;

        for (int i = 0; i < block.Ops.Count; i++)
        {
            if (++executed > MaxOpsPerBlockPerFrame)
            {
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref s_budgetWarnTick) > 5000)
                {
                    Interlocked.Exchange(ref s_budgetWarnTick, now);
                    Console.Error.WriteLine("[CUSTOM] 自定义金手指执行指令数超过单帧上限，已暂停本帧剩余代码。请检查循环次数。");
                }

                break;
            }

            Op op = block.Ops[i];
            if (op.Kind == OpKind.Simple)
            {
                if (active)
                {
                    WriteValue(ram, op.Code, op.SimpleWidth, op.Value);
                }

                continue;
            }

            uint type = op.Code >> 28;
            uint address = op.Code & 0x0FFFFFFFu;

            switch (type)
            {
                case 0x0:
                case 0x1:
                case 0x2:
                    if (active)
                    {
                        WriteValue(ram, address + offset, type switch { 0x0 => 4, 0x1 => 2, _ => 1 }, op.Value);
                    }

                    break;

                // ---- 条件码: 3/4 为 32 位比较，5/6 为 32 位相等/不等，7/A 为 16 位带掩码比较 ----
                case 0x3:
                case 0x4:
                case 0x5:
                case 0x6:
                {
                    PushCondition(condStack, ref condDepth, ref active);
                    if (active && TryRead32(ram, address + offset, out uint current))
                    {
                        bool condition = type switch
                        {
                            0x3 => op.Value > current,
                            0x4 => op.Value < current,
                            0x5 => current == op.Value,
                            _ => current != op.Value,
                        };
                        if (!condition)
                        {
                            active = false;
                        }
                    }
                    else if (active)
                    {
                        active = false;  // 地址不在主存:按条件不成立处理
                    }

                    break;
                }

                case 0x7:
                case 0x8:
                case 0x9:
                case 0xA:
                {
                    PushCondition(condStack, ref condDepth, ref active);
                    if (active && TryRead16(ram, address + offset, out ushort current))
                    {
                        ushort mask = (ushort)~(op.Value >> 16);
                        ushort full = (ushort)(current & mask);
                        ushort target = (ushort)op.Value;
                        bool condition = type switch
                        {
                            0x7 => target > full,
                            0x8 => target < full,
                            0x9 => target == full,
                            _ => target != full,
                        };
                        if (!condition)
                        {
                            active = false;
                        }
                    }
                    else if (active)
                    {
                        active = false;
                    }

                    break;
                }

                case 0xB:
                    offset = TryRead32(ram, address + offset, out uint loadedOffset) ? loadedOffset : 0;
                    break;

                case 0xC:
                {
                    if (loopDepth < MaxLoopDepth)
                    {
                        uint repeats = op.Value > MaxLoopCount ? MaxLoopCount : op.Value;
                        loopStack[loopDepth++] = new LoopFrame(i + 1, repeats, active);
                    }

                    break;
                }

                case 0xD:
                {
                    // 类型 0xD 的子类型在地址的最高 4 位（code 的低 28 位中最高 4 位）。
                    uint subType = (op.Code >> 24) & 0x0Fu;
                    switch (subType)
                    {
                        case 0x0:  // D0 terminator: 恢复上一层执行状态
                            RestoreCondition(condStack, ref condDepth, ref active);
                            break;

                        case 0x1:  // D1 loop end (不清空临时数据)
                            HandleLoopEnd(ram, block, ref i, ref active, ref offset, ref data,
                                loopStack, ref loopDepth, ref condDepth, clearAll: false);
                            break;

                        case 0x2:  // D2 loop end + 清空临时数据（也用作普通结束符）
                            HandleLoopEnd(ram, block, ref i, ref active, ref offset, ref data,
                                loopStack, ref loopDepth, ref condDepth, clearAll: true);
                            break;

                        case 0x3:  // D3 set offset
                            offset = op.Value;
                            break;

                        case 0x4:  // D4 data += value
                            data += op.Value;
                            break;

                        case 0x5:  // D5 data = value
                            data = op.Value;
                            break;

                        case 0x6:  // D6 write32 at [address+offset], offset += 4
                            if (active)
                            {
                                // D6/D7/D8 的目标地址在操作数里（D6000000 XXXXXXXX）。
                                WriteValue(ram, op.Value + offset, 4, data);
                                offset += 4;
                            }

                            break;

                        case 0x7:  // D7 write16 at [address+offset], offset += 2
                            if (active)
                            {
                                WriteValue(ram, op.Value + offset, 2, data);
                                offset += 2;
                            }

                            break;

                        case 0x8:  // D8 write8 at [address+offset], offset += 1
                            if (active)
                            {
                                WriteValue(ram, op.Value + offset, 1, data);
                                offset += 1;
                            }

                            break;

                        case 0x9:  // D9 data = read32([address+offset])
                            if (active)
                            {
                                data = TryRead32(ram, op.Value + offset, out uint d32) ? d32 : 0;
                            }

                            break;

                        case 0xA:  // DA data = read16([address+offset])
                            if (active)
                            {
                                data = TryRead16(ram, op.Value + offset, out ushort d16) ? d16 : 0u;
                            }

                            break;

                        case 0xB:  // DB data = read8([address+offset])
                            if (active)
                            {
                                data = TryRead8(ram, op.Value + offset, out byte d8) ? d8 : 0u;
                            }

                            break;

                        case 0xC:  // DC offset += value
                            offset += op.Value;
                            break;
                    }

                    break;
                }

                case 0xE:
                    // E 码（从代码段内复制补丁字节）不支持:需要把后续代码行当数据处理，这里忽略。
                    break;

                case 0xF:
                {
                    // F 码: 从 offset 指向的源地址复制 op.Value 个字节到 address。
                    if (active && op.Value > 0)
                    {
                        CopyMemory(ram, offset, address, op.Value);
                    }

                    break;
                }
            }
        }
    }

    private static void PushCondition(Span<bool> stack, ref int depth, ref bool active)
    {
        if (depth < stack.Length)
        {
            stack[depth++] = active;
        }

        // 注意: 条件是否成立由调用方在读取内存后设置 active=false。
    }

    private static void RestoreCondition(Span<bool> stack, ref int depth, ref bool active)
    {
        active = depth > 0 ? stack[--depth] : true;
    }

    private static void HandleLoopEnd(
        byte[] ram, Block block, ref int i, ref bool active, ref uint offset, ref uint data,
        Span<LoopFrame> loopStack, ref int loopDepth, ref int condDepth, bool clearAll)
    {
        if (loopDepth > 0)
        {
            LoopFrame frame = loopStack[loopDepth - 1];
            if (frame.Remaining > 0)
            {
                frame = frame with { Remaining = frame.Remaining - 1 };
                loopStack[loopDepth - 1] = frame;
                active = frame.SavedActive;
                i = frame.BodyStart - 1;  // for 循环末尾 ++i 后正好回到循环体首条
                return;
            }

            loopDepth--;
        }

        if (clearAll)
        {
            offset = 0;
            data = 0;
            condDepth = 0;
            active = true;
        }
        else
        {
            active = true;
        }
    }

    private static void CopyMemory(byte[] ram, uint source, uint destination, uint count)
    {
        if (!IsMainRam(source, 1) || !IsMainRam(destination, 1))
        {
            return;
        }

        int srcOffset = (int)(source - RamBase);
        int dstOffset = (int)(destination - RamBase);
        int max = Math.Min(ram.Length - srcOffset, ram.Length - dstOffset);
        if (max <= 0)
        {
            return;
        }

        int len = (int)Math.Min(count, (uint)max);
        if (s_dryRun)
        {
            if (s_dryRunWrites++ < 64)
            {
                Console.Error.WriteLine($"[AR] copy 0x{count:X} bytes 0x{source:X8} -> 0x{destination:X8}");
            }

            return;
        }

        ram.AsSpan(srcOffset, len).CopyTo(ram.AsSpan(dstOffset, len));
    }

    private static bool IsMainRam(uint address, int width)
    {
        if (width is < 1 or > 4 || address < RamBase || address >= RamEnd)
        {
            return false;
        }

        return address - RamBase + (uint)width <= RamSize;
    }

    private static bool TryParseAr(string line, out Op op)
    {
        op = default;
        string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        string first = StripHexPrefix(parts[0]);
        string second = StripHexPrefix(parts[1]);
        if (first.Length != 8 || second.Length != 8)
        {
            return false;
        }

        if (!TryParseHex(first, out uint code) || !TryParseHex(second, out uint value))
        {
            return false;
        }

        op = new Op(OpKind.Ar, code, value, 0);
        return true;
    }

    private static string StripHexPrefix(string text)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
    }

    private static bool TryParseHex(string text, out uint value)
    {
        text = StripHexPrefix(text);
        return uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryRead8(byte[] ram, uint address, out byte value)
    {
        value = 0;
        if (IsMainRam(address, 1))
        {
            value = ram[(int)(address - RamBase)];
            return true;
        }

        if (IsIo(address, 1))
        {
            value = ARM9Memory.Read8(address);
            return true;
        }

        return false;
    }

    private static bool TryRead16(byte[] ram, uint address, out ushort value)
    {
        value = 0;
        if (IsMainRam(address, 2))
        {
            value = BinaryPrimitives.ReadUInt16LittleEndian(ram.AsSpan((int)(address - RamBase), 2));
            return true;
        }

        // 常见 AR 条件码会读取 KEYINPUT（0x04000130）判断是否按住 SELECT/方向键等。
        // 这里直接按键位计算，既支持按键条件，也不会像总线读取那样消耗模拟周期。
        if (address == KeyInputAddress)
        {
            value = (ushort)((~(ushort)NTRModern.Keypad.Pressed) & 0x03FF);
            return true;
        }

        if (IsIo(address, 2))
        {
            value = ARM9Memory.Read16(address);
            return true;
        }

        return false;
    }

    private static bool TryRead32(byte[] ram, uint address, out uint value)
    {
        value = 0;
        if (IsMainRam(address, 4))
        {
            value = BinaryPrimitives.ReadUInt32LittleEndian(ram.AsSpan((int)(address - RamBase), 4));
            return true;
        }

        if (IsIo(address, 4))
        {
            value = ARM9Memory.Read32(address);
            return true;
        }

        return false;
    }

    private static bool IsIo(uint address, int width)
    {
        if (width is < 1 or > 4 || address < IoBase || address >= IoEnd)
        {
            return false;
        }

        return address + (uint)width <= IoEnd;
    }

    private static void WriteValue(byte[] ram, uint address, int width, uint value)
    {
        if (!IsMainRam(address, width))
        {
            return;
        }

        if (s_dryRun)
        {
            if (s_dryRunWrites++ < 64)
            {
                Console.Error.WriteLine($"[AR] write{width * 8} 0x{address:X8} = 0x{value:X}");
            }

            return;
        }

        int offset = (int)(address - RamBase);
        switch (width)
        {
            case 1:
                ram[offset] = (byte)value;
                break;
            case 2:
                BinaryPrimitives.WriteUInt16LittleEndian(ram.AsSpan(offset, 2), (ushort)value);
                break;
            default:
                BinaryPrimitives.WriteUInt32LittleEndian(ram.AsSpan(offset, 4), value);
                break;
        }
    }

    private const string Template =
        """
        # Metal Max 3 自定义金手指
        #
        # 写法一（地址写入）：地址:值[:宽度]，全部十六进制，宽度 1/2/4，省略时按值推断
        #   021A5CA8:2710:2
        #   行首加 off 可临时停用
        #
        # 写法二（Action Replay 码）：XXXXXXXX YYYYYYYY，一行一条，按顺序执行
        #   02000030 19860F76
        #   920C9A76 00001086
        #   020C9A78 FADAF736
        #   D2000000 00000000
        #
        # 支持 AR 类型：0x0/0x1/0x2 写入；0x3..0xA 条件；0xB 读指针偏移；
        #   C 循环；D0..D8 结束/偏移/数据寄存器/写入；D9..DB 读取；DC 偏移；F 内存复制。
        # 条件码可读取主存与 IO（例如 94000130 FFFB0000 = 按住 SELECT 时才继续）。
        # 注意：本作为静态重编译，写入代码区（如 520442F0/120442F0 代码补丁）不会改变已翻译的
        #   指令；这类效果请使用内置金手指开关，或只写数据地址（如 0219F768 金钱）。
        # 分组：一组用 [标题] 开头，后面的多行代码都属于这一组，直到下一个标题。
        #   例：[测试分组]
        #   021A5CA8:2710:2
        # 也支持 :标题 写法；用 [off 标题] / :off 标题 单独关闭某组。
        # 保存后金手指页会按组列出，并可以逐组开启/关闭。
        # 只读写主存 0x02000000..0x023FFFFF；保存后约半秒热重载，联机时自动跳过。
        """;
}
