using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MetalMax3;

/// <summary>
/// MM3 后台文件日志系统:每次启动在 <c>&lt;程序目录&gt;/log/</c> 下创建一份独立日志文件,
/// 由后台线程异步落盘,方便玩家遇到问题时直接把日志文件发给开发者 / AI 排查。
/// <para>
/// 设计要点:
/// <list type="bullet">
/// <item>有界队列(<see cref="BlockingCollection{T}"/> 容量 8192)+ 独立后台线程,
/// 入队一律 <c>TryAdd</c> 非阻塞,队列满时丢弃并计数,绝不阻塞模拟线程 / UI 线程。</item>
/// <item>后台线程每消费完一批积压或每 250ms 主动 <c>Flush</c>,意外强退时日志尽量完整。</item>
/// <item>托管标准输出 / 错误通过 <see cref="TeeTextWriter"/> 按行分流进日志(同时原样转发给原 writer),
/// 因此项目里既有的 <c>Console.Error.WriteLine</c> 无需逐处改动。</item>
/// <item><see cref="Fatal"/> 同步落盘并 <c>Flush</c>,用于进程即将崩溃的最后时刻。</item>
/// <item>初始化 / 清理的任何异常都被吞掉:日志系统本身绝不影响游戏启动。</item>
/// </list>
/// </para>
/// </summary>
internal static class GameLogger
{
    /// <summary>入队日志行的有界容量:超出后丢弃并计数,避免拖慢模拟线程。</summary>
    private const int QueueCapacity = 8192;

    /// <summary>
    /// 目录内最多保留的日志份数(<b>含本次新建的这一份</b>)。按最后写入时间清理更旧的,
    /// 因此 <see cref="CleanupOldLogs"/> 在新建文件之前只能保留 <c>MaxRetainedLogFiles - 1</c> 份旧文件。
    /// </summary>
    private const int MaxRetainedLogFiles = 5;

    /// <summary>后台线程最长静默刷新间隔(毫秒)。</summary>
    private const int FlushIntervalMs = 250;

    /// <summary>单次批量写盘的上限(字符),超过就先刷一次,避免占用写锁太久。</summary>
    private const int MaxBatchChars = 64 * 1024;

    /// <summary>异常 InnerException 链最多展开的层数(防止异常链死循环)。</summary>
    private const int MaxExceptionDepth = 8;

    /// <summary>启动头里检查的关键原生 DLL(缺任何一个都会导致启动或联机异常)。</summary>
    private static readonly string[] NativeDlls = ["mm3_ui.dll", "SDL3.dll", "dswan.dll"];

    private static readonly object s_sync = new();
    private static readonly object s_writeLock = new();

    private static BlockingCollection<string>? s_queue;
    private static Thread? s_worker;
    private static StreamWriter? s_writer;
    private static TextWriter? s_originalOut;
    private static TextWriter? s_originalError;
    private static TeeTextWriter? s_teeOut;
    private static TeeTextWriter? s_teeError;
    private static int s_pendingDrops;
    private static bool s_initialized;
    private static bool s_shutdown;
    private static volatile bool s_fatalOccurred;
    private static string s_logDir = "";

    /// <summary>本次运行的日志文件绝对路径;未初始化时为空串。</summary>
    public static string LogFilePath { get; private set; } = "";

    /// <summary>上次会话异常退出后打包好的崩溃报告(仅在检测到残留哨兵时非空)。</summary>
    public static CrashReportBundle? PendingPreviousCrash { get; private set; }

    /// <summary>日志系统是否已成功初始化(供其它模块决定是否需要自行回退输出)。</summary>
    public static bool IsInitialized { get; private set; }

    // ------------------------------------------------------------------ Init / Shutdown

    /// <summary>
    /// 初始化日志系统:创建 <c>log/</c> 目录、清理旧日志、新建本次运行的文件、启动后台写线程、
    /// 接管标准输出 / 错误并注册全局异常与退出钩子,最后输出结构化启动头。
    /// <para>重复调用安全;任何异常都被吞掉(降级为「无文件日志」,游戏照常启动)。</para>
    /// </summary>
    public static void Init(string[] args)
    {
        lock (s_sync)
        {
            if (s_initialized || s_shutdown)
            {
                return;
            }

            try
            {
                string logDir = Path.Combine(AppContext.BaseDirectory, "log");
                Directory.CreateDirectory(logDir);
                s_logDir = logDir;

                // 必须在 CleanupOldLogs 之前消费哨兵并打包旧日志,否则崩溃现场可能被轮转删掉。
                SessionSentinel? previous = CrashReporter.ConsumePreviousSentinel(logDir);
                if (previous is not null)
                {
                    try
                    {
                        PendingPreviousCrash = CrashReporter.PackageCrashBundle(logDir, previous);
                    }
                    catch
                    {
                        // 打包失败不应阻止游戏启动。
                    }
                }

                CleanupOldLogs(logDir);

                string sessionId = $"{DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}_{Environment.ProcessId}";
                string fileName = $"mm3_{sessionId}.log";
                LogFilePath = Path.Combine(logDir, fileName);

                string? plannedDumpPath = null;
                if (OperatingSystem.IsWindows())
                {
                    plannedDumpPath = Path.Combine(logDir, CrashReporter.CrashesDirName, $"pending_{sessionId}.dmp");
                    WindowsCrashDump.Install(plannedDumpPath);
                }

                CrashReporter.WriteActiveSentinel(logDir, new SessionSentinel
                {
                    SessionId = sessionId,
                    Pid = Environment.ProcessId,
                    Platform = OperatingSystem.IsWindows() ? "windows" : "desktop",
                    AppVersion = CrashReporter.GetAppVersion(),
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    LogPath = LogFilePath,
                    DumpPath = plannedDumpPath,
                });

                // FileShare.ReadWrite:运行中允许其它进程 / 资源管理器只读打开或复制日志。
                var stream = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                // UTF-8 且不带 BOM,避免某些文本工具把 BOM 当正文。
                s_writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = false,
                };

                s_queue = new BlockingCollection<string>(QueueCapacity);
                s_worker = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "MM3-Logger",
                };
                s_worker.Start();

                s_initialized = true;
                IsInitialized = true;

                InstallConsoleTee();
                RegisterExitHooks();
                WriteSessionHeader(args);
            }
            catch
            {
                // 日志系统初始化失败不允许影响游戏本体:丢弃已创建的资源,降级运行。
                s_initialized = false;
                IsInitialized = false;
                try
                {
                    s_writer?.Dispose();
                }
                catch
                {
                    // 忽略清理期异常。
                }

                s_writer = null;
                try
                {
                    s_queue?.Dispose();
                }
                catch
                {
                    // 忽略清理期异常。
                }

                s_queue = null;
                s_worker = null;
            }
        }
    }

    /// <summary>
    /// 关闭日志系统:还原标准输出 / 错误、写入会话结束分隔线、等待后台线程排空(有超时)、
    /// 刷新并关闭文件流。幂等且线程安全(重复调用直接返回)。
    /// </summary>
    public static void Shutdown()
    {
        lock (s_sync)
        {
            if (s_shutdown)
            {
                return;
            }

            s_shutdown = true;
            if (!s_initialized)
            {
                return;
            }

            // 先还原 Console:后续动作(包括 Tee 缓冲的收尾)不会再被记进日志,也杜绝递归。
            RestoreConsole();

            BlockingCollection<string>? queue = s_queue;
            if (queue is not null)
            {
                try
                {
                    queue.TryAdd("================ MM3 Session End ================");
                }
                catch
                {
                    // 队列已关闭时忽略。
                }

                try
                {
                    queue.CompleteAdding();
                }
                catch
                {
                    // 已完成时忽略。
                }

                Thread? worker = s_worker;
                if (worker is not null && worker != Thread.CurrentThread)
                {
                    try
                    {
                        worker.Join(1500);
                    }
                    catch
                    {
                        // 等待超时不阻塞退出。
                    }
                }
            }

            lock (s_writeLock)
            {
                try
                {
                    s_writer?.Flush();
                }
                catch
                {
                    // 刷新失败不影响退出。
                }

                try
                {
                    s_writer?.Dispose();
                }
                catch
                {
                    // 关闭失败不影响退出。
                }

                s_writer = null;
            }

            try
            {
                queue?.Dispose();
            }
            catch
            {
                // 释放失败不影响退出。
            }

            s_queue = null;
            s_worker = null;
            s_initialized = false;
            IsInitialized = false;

            // 若本轮已记录致命崩溃,保留哨兵以便下次启动提示玩家分享日志。
            if (!s_fatalOccurred)
            {
                CrashReporter.ClearActiveSentinel(s_logDir);
            }
        }
    }

    /// <summary>把队列里已入队的内容尽快落盘(最多等待 <paramref name="timeoutMs"/> 毫秒)。</summary>
    public static void Flush(int timeoutMs = 1000)
    {
        BlockingCollection<string>? queue = s_queue;
        if (queue is null)
        {
            return;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            while (queue.Count > 0 && sw.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(5);
            }
        }
        catch
        {
            // 队列已释放时忽略。
        }

        lock (s_writeLock)
        {
            try
            {
                s_writer?.Flush();
            }
            catch
            {
                // 刷新失败忽略。
            }
        }
    }

    // ------------------------------------------------------------------ 启动头 / 配置快照

    /// <summary>
    /// 写结构化启动头(分隔线 + 启动时间 / PID / 路径 / 参数 + 系统环境 + 关键原生 DLL 检查),
    /// 目标是让 AI 直接读日志就能掌握运行环境,无需额外追问玩家。
    /// </summary>
    public static void WriteSessionHeader(string[] args)
    {
        if (!s_initialized)
        {
            return;
        }

        EnqueueRaw("================ MM3 Session Start ================");

        DateTime now = DateTime.Now;
        Info("SESSION", $"started={now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} " +
                       $"tz={TimeZoneInfo.Local.Id} utc_offset={TimeZoneInfo.Local.GetUtcOffset(now)}");

        string processPath;
        try
        {
            processPath = Environment.ProcessPath ?? "-";
        }
        catch
        {
            processPath = "-";
        }

        Info("SESSION", $"pid={Environment.ProcessId} process={processPath}");
        Info("SESSION", $"app_version={CrashReporter.GetAppVersion()}");
        Info("SESSION", $"base_dir={AppContext.BaseDirectory}");
        Info("SESSION", $"cwd={SafeCurrentDirectory()}");
        string[] effectiveArgs = args ?? [];
        Info("SESSION", $"argc={effectiveArgs.Length} args=[{string.Join(' ', effectiveArgs)}]");

        // 系统环境:排查渲染 / 原生库问题时最常用的几项。
        Info("ENV", $"os={RuntimeInformation.OSDescription}");
        Info("ENV", $"os_arch={RuntimeInformation.OSArchitecture} proc_arch={RuntimeInformation.ProcessArchitecture} " +
                   $"framework={RuntimeInformation.FrameworkDescription} cpus={Environment.ProcessorCount}");

        // 关键原生 DLL:缺失或版本错配是启动失败 / 联机不可用的最常见原因。
        foreach (string dll in NativeDlls)
        {
            string libPath = Path.Combine(AppContext.BaseDirectory, "lib", dll);
            string path = File.Exists(libPath) ? libPath : Path.Combine(AppContext.BaseDirectory, dll);
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    Info("NATIVE", $"{dll} size={info.Length}");
                }
                else
                {
                    Warn("NATIVE", $"{dll} MISSING (path={path})");
                }
            }
            catch (Exception ex)
            {
                Warn("NATIVE", $"{dll} 检查失败: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 写一份紧凑的配置摘要(不含任何敏感信息),用于复现玩家环境:
    /// 设置文件 / ROM 路径与存在性、画质与布局相关项、金手指位掩码、联机参数。
    /// </summary>
    public static void WriteSettingsSnapshot(HostSettings s, string settingsPath, string? romPath)
    {
        if (!s_initialized || s is null)
        {
            return;
        }

        Info("SETTINGS", $"path={settingsPath} exists={(SafeFileExists(settingsPath) ? 1 : 0)}");

        string rom = string.IsNullOrWhiteSpace(romPath) ? "<none>" : romPath!;
        long romSize = SafeFileSize(romPath);
        Info("SETTINGS", $"rom={rom} exists={(SafeFileExists(romPath) ? 1 : 0)} size={romSize}");

        Info("SETTINGS",
            $"language={s.Language} layout={s.Layout} swapScreens={(s.SwapScreens ? 1 : 0)} scale={s.Scale} " +
            $"fullscreen={(s.Fullscreen ? 1 : 0)} margin={s.MarginWidth} renderScale3D={s.RenderScale3D} " +
            $"filter={s.Filter} hdBattleBg={(s.HdBattleBg ? 1 : 0)} encounterOpt={(s.EncounterRateOpt ? 1 : 0)} " +
            $"perfOverlay={(s.ShowPerfOverlay ? 1 : 0)} overlayFlags=0x{s.OverlayFlags:X} fps120={(s.Fps120Experimental ? 1 : 0)}");

        Info("SETTINGS",
            $"cheatFlags=0x{s.CheatFlags:X} cheatEnabledBits={BitOperations.PopCount(s.CheatFlags)}");

        Info("SETTINGS",
            $"wanServerUrl={s.WanServerUrl} wanUdpPort={s.WanUdpPort} wanNickname={s.WanNickname}");
    }

    // ------------------------------------------------------------------ 分级写入 API

    /// <summary>普通信息(流程节点、状态变化)。</summary>
    public static void Info(string category, string message) => EnqueueLine(FormatLine("INFO", category, message));

    /// <summary>警告(可疑但可继续运行)。</summary>
    public static void Warn(string category, string message) => EnqueueLine(FormatLine("WARN", category, message));

    /// <summary>错误(功能失败,但进程仍可继续)。</summary>
    public static void Error(string category, string message, Exception? ex = null) =>
        EnqueueLine(FormatLine("ERROR", category, message) + FormatExceptionChain(ex));

    /// <summary>
    /// 致命错误(进程即将退出 / 崩溃):<b>同步立即落盘并 Flush</b>,绕过队列等待,
    /// 保证崩溃现场一定留在日志文件里。
    /// </summary>
    public static void Fatal(string category, string message, Exception? ex = null)
    {
        s_fatalOccurred = true;
        CrashReporter.MarkFatal(s_logDir, $"{category}: {message}");
        string line = FormatLine("FATAL", category, message) + FormatExceptionChain(ex);
        BlockingCollection<string>? queue = s_queue;

        // 先把队列里已有的内容按序刷进文件,再写这一行:Fatal 之前发生的上下文不会丢。
        lock (s_writeLock)
        {
            if (s_writer is not null && queue is not null)
            {
                try
                {
                    while (queue.TryTake(out string? pending) && pending is not null)
                    {
                        s_writer.WriteLine(pending);
                    }

                    s_writer.WriteLine(line);
                    s_writer.Flush();
                    return;
                }
                catch
                {
                    // 直接落盘失败时退回普通入队路径。
                }
            }
        }

        EnqueueLine(line);
    }

    /// <summary>Tee 用入口:把被接管的 <c>Console.Out</c> / <c>Console.Error</c> 的整行文本记进日志。</summary>
    internal static void CaptureExternalLine(string category, string line)
    {
        if (line.Length == 0)
        {
            return;
        }

        EnqueueLine(FormatLine("INFO", category, line));
    }

    // ------------------------------------------------------------------ 内部:格式化 / 入队

    private static string FormatLine(string level, string category, string message)
    {
        string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        int threadId = Environment.CurrentManagedThreadId;
        return $"[{ts}] [{level}] [T{threadId:D2}] [{category}] {message}";
    }

    /// <summary>把异常类型 / Message / StackTrace 及所有 InnerException 缩进展开成多行文本。</summary>
    private static string FormatExceptionChain(Exception? ex)
    {
        if (ex is null)
        {
            return "";
        }

        var sb = new StringBuilder(512);
        int depth = 0;
        for (Exception? cur = ex; cur is not null && depth < MaxExceptionDepth; cur = cur.InnerException, depth++)
        {
            string indent = new string(' ', depth * 2);
            sb.AppendLine();
            sb.Append(indent).Append("-> Exception[").Append(depth).Append("] ").Append(cur.GetType().FullName);
            sb.AppendLine();
            sb.Append(indent).Append("   Message: ").Append(cur.Message);

            string? stack = cur.StackTrace;
            if (!string.IsNullOrWhiteSpace(stack))
            {
                sb.AppendLine();
                sb.Append(indent).Append("   StackTrace:");
                sb.AppendLine();
                sb.Append(indent).Append("   ").Append(stack!.Replace("\r\n", "\n").Replace("\n", "\n" + indent + "   "));
            }
        }

        if (ex.InnerException is not null && depth >= MaxExceptionDepth)
        {
            sb.AppendLine().Append("   (InnerException 链超出 ").Append(MaxExceptionDepth).Append(" 层,已截断)");
        }

        return sb.ToString();
    }

    /// <summary>追加一条已格式化的日志行;队列满时丢弃并累计丢弃计数(绝不阻塞调用线程)。</summary>
    private static void EnqueueLine(string line)
    {
        BlockingCollection<string>? queue = s_queue;
        if (queue is null)
        {
            return;
        }

        try
        {
            if (queue.IsAddingCompleted)
            {
                return;
            }

            if (!queue.TryAdd(line))
            {
                Interlocked.Increment(ref s_pendingDrops);
                return;
            }

            // 恢复写入后补打一行丢弃统计,便于判断日志是否因爆量而缺失。
            int drops = Interlocked.Exchange(ref s_pendingDrops, 0);
            if (drops > 0 && !queue.TryAdd(FormatLine("WARN", "LOGGER", $"dropped {drops} log lines")))
            {
                Interlocked.Add(ref s_pendingDrops, drops);
            }
        }
        catch
        {
            // 队列已关闭 / 已释放:静默丢弃。
        }
    }

    /// <summary>写入不做统一格式化的整行(分隔线等)。</summary>
    private static void EnqueueRaw(string line)
    {
        BlockingCollection<string>? queue = s_queue;
        if (queue is null)
        {
            return;
        }

        try
        {
            if (!queue.IsAddingCompleted && !queue.TryAdd(line))
            {
                Interlocked.Increment(ref s_pendingDrops);
            }
        }
        catch
        {
            // 队列已关闭 / 已释放:静默丢弃。
        }
    }

    // ------------------------------------------------------------------ 后台写线程

    /// <summary>
    /// 后台写线程主体:尽量一整批地取出积压并写盘,每轮结束都 Flush,
    /// 因此即使进程被强制结束,最多只丢最后 250ms 的日志。
    /// </summary>
    private static void WorkerLoop()
    {
        BlockingCollection<string>? queue = s_queue;
        if (queue is null)
        {
            return;
        }

        var batch = new StringBuilder(MaxBatchChars);
        while (true)
        {
            try
            {
                if (queue.TryTake(out string? first, FlushIntervalMs, CancellationToken.None) && first is not null)
                {
                    batch.Clear();
                    batch.Append(first).Append('\n');
                    while (batch.Length < MaxBatchChars && queue.TryTake(out string? more) && more is not null)
                    {
                        batch.Append(more).Append('\n');
                    }

                    WriteBatch(batch);
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                // 集合已关闭:交给下面的完成判定收尾。
            }
            catch
            {
                // 任何写盘异常都继续跑,日志线程不允许崩溃。
            }

            FlushWriter();

            bool completed;
            int remaining;
            try
            {
                completed = queue.IsAddingCompleted;
                remaining = queue.Count;
            }
            catch
            {
                break;
            }

            if (completed && remaining == 0)
            {
                break;
            }
        }

        FlushWriter();
    }

    private static void WriteBatch(StringBuilder batch)
    {
        if (batch.Length == 0)
        {
            return;
        }

        lock (s_writeLock)
        {
            try
            {
                s_writer?.Write(batch);
            }
            catch
            {
                // 磁盘满 / 流已关闭:丢弃本批,不抛出。
            }
        }
    }

    private static void FlushWriter()
    {
        lock (s_writeLock)
        {
            try
            {
                s_writer?.Flush();
            }
            catch
            {
                // 刷新失败忽略。
            }
        }
    }

    // ------------------------------------------------------------------ 旧日志清理

    /// <summary>
    /// 按最后写入时间清理旧日志,使目录内(含本次即将新建的这一份)严格最多
    /// <see cref="MaxRetainedLogFiles"/> 份 <c>mm3_*.log</c>。
    /// <para>
    /// 本方法在 <see cref="Init"/> 里创建本次日志文件<b>之前</b>调用,所以这里只能保留
    /// <c>MaxRetainedLogFiles - 1</c> 份旧文件,剩下的名额留给即将新建的日志。
    /// </para>
    /// </summary>
    private static void CleanupOldLogs(string logDir)
    {
        try
        {
            int keepBeforeNew = Math.Max(0, MaxRetainedLogFiles - 1);
            var files = new DirectoryInfo(logDir).GetFiles("mm3_*.log");
            if (files.Length <= keepBeforeNew)
            {
                return;
            }

            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = keepBeforeNew; i < files.Length; i++)
            {
                try
                {
                    files[i].Delete();
                }
                catch
                {
                    // 单个文件被占用 / 无权限:跳过,绝不影响启动。
                }
            }
        }
        catch
        {
            // 目录枚举失败同样忽略。
        }
    }

    // ------------------------------------------------------------------ 标准输出 / 错误分流

    private static void InstallConsoleTee()
    {
        s_originalOut = Console.Out;
        s_originalError = Console.Error;
        s_teeOut = new TeeTextWriter(s_originalOut, "STDOUT");
        s_teeError = new TeeTextWriter(s_originalError, "STDERR");
        Console.SetOut(s_teeOut);
        Console.SetError(s_teeError);
    }

    private static void RestoreConsole()
    {
        try
        {
            s_teeOut?.FlushPendingLine();
            s_teeError?.FlushPendingLine();
        }
        catch
        {
            // 收尾失败忽略。
        }

        try
        {
            if (s_originalOut is not null && ReferenceEquals(Console.Out, s_teeOut))
            {
                Console.SetOut(s_originalOut);
            }

            if (s_originalError is not null && ReferenceEquals(Console.Error, s_teeError))
            {
                Console.SetError(s_originalError);
            }
        }
        catch
        {
            // 还原失败不影响退出。
        }

        s_teeOut = null;
        s_teeError = null;
    }

    /// <summary>
    /// 注册全局异常 / 退出钩子。
    /// <para>注意:<see cref="Fatal"/> 之后必须主动 <see cref="Flush"/>,进程可能立刻就没了。</para>
    /// </summary>
    private static void RegisterExitHooks()
    {
        try
        {
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
        catch
        {
            // 钩子注册失败不影响游戏运行。
        }
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            string head = $"UnhandledException (IsTerminating={e.IsTerminating})";
            if (e.ExceptionObject is Exception ex)
            {
                Fatal("CRASH", head, ex);
            }
            else
            {
                Fatal("CRASH", head + " object=" + (e.ExceptionObject?.ToString() ?? "<null>"));
            }
        }
        catch
        {
            // 崩溃处理路径不允许再抛异常。
        }

        Flush(1000);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            Error("TASK", "UnobservedTaskException", e.Exception);
            // 观察掉异常,避免宿主把无害的后台任务异常升级为进程崩溃。
            e.SetObserved();
        }
        catch
        {
            // 忽略。
        }
    }

    private static void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            Info("SESSION", "ProcessExit");
            Shutdown();
        }
        catch
        {
            // 退出路径不允许再抛异常。
        }
    }

    // ------------------------------------------------------------------ 小工具

    private static string SafeCurrentDirectory()
    {
        try
        {
            return Environment.CurrentDirectory;
        }
        catch
        {
            return "-";
        }
    }

    private static bool SafeFileExists(string? path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static long SafeFileSize(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return -1;
            }

            var info = new FileInfo(path!);
            return info.Exists ? info.Length : -1;
        }
        catch
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------ Tee 文本写入器

    /// <summary>
    /// 包装原始 <see cref="TextWriter"/>:原样转发所有输出,同时按行缓冲把整行文本
    /// 送进 <see cref="GameLogger"/> 入队(自动处理 <c>\r\n</c> / <c>\n</c>,以及
    /// <c>Write</c> 拼行后再 <c>WriteLine</c> 的情况)。
    /// <para>本类只负责「外部输出 → 日志」单向转发,<see cref="GameLogger"/> 自身绝不写 Console,故无递归。</para>
    /// </summary>
    private sealed class TeeTextWriter : TextWriter
    {
        private readonly TextWriter _inner;
        private readonly string _category;
        private readonly StringBuilder _line = new(256);
        private readonly object _lineLock = new();
        private bool _lastWasCr;

        public TeeTextWriter(TextWriter inner, string category)
        {
            _inner = inner;
            _category = category;
        }

        public override Encoding Encoding => _inner.Encoding;

        public override void Write(char value)
        {
            try
            {
                _inner.Write(value);
            }
            catch
            {
                // 原 writer 失败也继续记日志。
            }

            BufferChar(value);
        }

        public override void Write(string? value)
        {
            try
            {
                _inner.Write(value);
            }
            catch
            {
                // 同上。
            }

            if (!string.IsNullOrEmpty(value))
            {
                BufferText(value!);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            try
            {
                _inner.Write(buffer, index, count);
            }
            catch
            {
                // 同上。
            }

            if (buffer is not null && count > 0)
            {
                BufferText(new string(buffer, index, count));
            }
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            try
            {
                _inner.Write(buffer);
            }
            catch
            {
                // 同上。
            }

            if (!buffer.IsEmpty)
            {
                BufferText(buffer.ToString());
            }
        }

        public override void WriteLine()
        {
            try
            {
                _inner.WriteLine();
            }
            catch
            {
                // 同上。
            }

            EmitPendingLine();
        }

        public override void WriteLine(string? value)
        {
            try
            {
                _inner.WriteLine(value);
            }
            catch
            {
                // 同上。
            }

            if (!string.IsNullOrEmpty(value))
            {
                BufferText(value!);
            }

            EmitPendingLine();
        }

        public override void WriteLine(ReadOnlySpan<char> buffer)
        {
            try
            {
                _inner.WriteLine(buffer);
            }
            catch
            {
                // 同上。
            }

            if (!buffer.IsEmpty)
            {
                BufferText(buffer.ToString());
            }

            EmitPendingLine();
        }

        public override void Flush()
        {
            try
            {
                _inner.Flush();
            }
            catch
            {
                // 同上。
            }
        }

        /// <summary>把尚未换行的残行也提交出去(关闭 / 还原时调用)。</summary>
        public void FlushPendingLine() => EmitPendingLine();

        private void BufferText(string text)
        {
            lock (_lineLock)
            {
                foreach (char c in text)
                {
                    BufferCharLocked(c);
                }
            }
        }

        private void BufferChar(char c)
        {
            lock (_lineLock)
            {
                BufferCharLocked(c);
            }
        }

        private void BufferCharLocked(char c)
        {
            if (c == '\r')
            {
                // \r 视为行结束;紧跟的 \n 不再重复提交(兼容 \r\n 与单独的 \r)。
                EmitLineLocked();
                _lastWasCr = true;
            }
            else if (c == '\n')
            {
                if (!_lastWasCr)
                {
                    EmitLineLocked();
                }

                _lastWasCr = false;
            }
            else
            {
                _lastWasCr = false;
                // 极端情况下单行过长(无换行输出):硬截断,避免无限增长。
                if (_line.Length < 8192)
                {
                    _line.Append(c);
                }
            }
        }

        private void EmitPendingLine()
        {
            lock (_lineLock)
            {
                EmitLineLocked();
            }
        }

        private void EmitLineLocked()
        {
            _lastWasCr = false;
            if (_line.Length == 0)
            {
                return;
            }

            string text = _line.ToString();
            _line.Clear();
            GameLogger.CaptureExternalLine(_category, text);
        }
    }
}
