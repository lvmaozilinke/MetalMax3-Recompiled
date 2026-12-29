namespace NTRModern;

/// <summary><c>Video</c> is the DS's two screens. Subscribe to <see cref="FrameFinished"/> to get each frame as soon as it's done.</summary>
public static class Video
{
    public const int VisibleLines = 192;
    public const int TotalLines = 263;

    /// <summary>
    /// Diagnostic counter: how many times the two emulated CPUs handed control to each other. On desktop each
    /// handoff is a cheap futex round trip; on Android the scheduler cost is what dominates when the frame rate is
    /// far below 60 Hz while neither CPU nor GPU is saturated.
    /// </summary>
    public static long SyncHandOffs;

    /// <summary>
    /// How many scanlines one emulated CPU may run ahead of the other before a resynchronising thread handoff.
    /// 1 reproduces the desktop behaviour. Mobile hosts raise it: each handoff is a kernel futex round trip, and
    /// with one scanline of lead they dominate the frame time (tens of thousands per second).
    /// Hosts that need bit-tight inter-CPU timing should leave it at 1.
    /// </summary>
    public static long SyncLeadLines = 1;
    private static long s_captureTicks;

    internal static long TakeCaptureTicks() => System.Threading.Interlocked.Exchange(ref s_captureTicks, 0);

    internal const long CyclesPerLine = DotsPerLine * BusCyclesPerDot * SystemClock.BusCycle;

    /// <summary>
    /// 实际调度用的“每行模拟周期数” = 原版 <see cref="CyclesPerLine"/> × <c>SystemClock.BudgetScale</c>。
    /// <para>
    /// 只放大“一行有多长”,不改变行数（<see cref="VisibleLines"/> / <see cref="TotalLines"/>）、不改变 VCOUNT 语义,
    /// 所以按扫描线/按 VCOUNT 写逻辑的游戏代码（视差、窗口、每行中断）行为不变;被放大的是每个 VBlank 间隔里
    /// 能执行的模拟周期总量。默认 <c>1.0</c> 时它精确等于 <see cref="CyclesPerLine"/>,与原版逐周期一致。
    /// </para>
    /// </summary>
    internal static readonly long LineCycles = SystemClock.ScaleCycles(CyclesPerLine);

    /// <summary>一整帧（含 VBlank 行）的模拟周期总数,帧内调度与帧节拍都以它为准。</summary>
    internal static readonly long FrameCycles = (long)TotalLines * LineCycles;


    private const int RenderingStartLine = 214;
    private const long DotsPerLine = 355;
    private const long BusCyclesPerDot = 6;
    private const ushort VBlankFlag = 1 << 0;
    private const ushort HBlankFlag = 1 << 1;
    private const ushort VCountFlag = 1 << 2;
    private const ushort VBlankIRQEnable = 1 << 3;
    private const ushort HBlankIRQEnable = 1 << 4;
    private const ushort VCountIRQEnable = 1 << 5;
    private const ushort VCountSettingBit8 = 1 << 7;
    private const ushort Writable = 0xFFB8;

    private static readonly long[] CyclesUntilHBlank =
    [
        SystemClock.ScaleCycles(1606 * SystemClock.BusCycle),
        SystemClock.ScaleCycles(1613 * SystemClock.BusCycle),
    ];
    private static readonly ushort[] Settings = new ushort[2];
    private static readonly bool[] IsInHBlank = new bool[2];
    private static readonly SystemClock.Event[] HBlankEvents =
    [
        SystemClock.CreateEvent(_ => StartHBlank(Processor.ARM9), "Video.HBlank(A)", arm9Only: true),
        SystemClock.CreateEvent(_ => StartHBlank(Processor.ARM7), "Video.HBlank(B)"),
    ];

    private static readonly SystemClock.Event LineEvent = SystemClock.CreateEvent(StartLine, "Video.StartLine");
    private static readonly SystemClock.Event LineEventArm9 = SystemClock.CreateEvent(StartLine, "Video.StartLine(A)", arm9Only: true);
    private static readonly VideoFrame Frame = new();

    private static FramePacer? _pacer;
    private static int _line;
    private static long _startedAt;
    private static long _lineStartCycle;

    /// <summary>
    /// Gives you each frame once its last visible line is drawn. Please note that this isn't called on your own
    /// thread, and that you get the same <see cref="VideoFrame"/> every time, so copy whatever you need before you
    /// return.
    /// </summary>
    public static event Action<VideoFrame>? FrameFinished;

    /// <summary>
    /// VBlank 时刻回调(在 CPU 线程上、每帧一次)。即时存档用它作为「统一冻结」的同步点:
    /// 两个 CPU 刚收到 VBlank 中断,此时请求冻结不容易卡在等 IPC 的循环里。
    /// </summary>
    public static event Action? VBlank;

    /// <summary>Sets presentation speed multiplier (1.0 = normal 60 Hz, 2.0/4.0 = fast-forward, &lt;= 0 = uncapped).</summary>
    public static void SetSpeedMultiplier(float multiplier) => FramePacer.SpeedMultiplier = multiplier;

    /// <summary>
    /// 当前生效的每帧周期预算倍数（环境变量 <c>MM3_CPU_BUDGET_SCALE</c>,默认 <c>1.0</c> = 100% 原版基线）。
    /// 仅供启动时汇报/诊断使用;内部热路径一律直接读 <c>SystemClock.BudgetScale</c> 静态字段,不经过这个属性。
    /// </summary>
    public static double CpuBudgetScale => SystemClock.BudgetScale;

    /// <summary>一整帧（<see cref="TotalLines"/> 行）在放大后时钟下的模拟周期总数,等于原版 <c>1120380 × scale</c>。</summary>
    public static long FrameCycleBudget => FrameCycles;

    /// <summary>R8 pace diagnostics: is the VBlank pacer actually installed, and what does it target?</summary>
    public static bool PacerActive => _pacer is not null;

    public static float PacerSpeedMultiplier => FramePacer.SpeedMultiplier;

    public static long ScaledCyclesPerSecond => SystemClock.ScaledCyclesPerSecond;

    public static long HardwareCyclesPerSecond => SystemClock.CyclesPerSecond;

    public static double PacerTargetMs =>
        1000.0 * FrameCycles / Math.Max(1L, SystemClock.CyclesPerSecond) / Math.Max(0.01f, FramePacer.SpeedMultiplier);

    internal static ushort VCOUNT => (ushort)_line;

    internal static ushort ReadDISPSTAT(Processor processor)
    {
        int flags = Settings[(int)processor];
        if (_line is >= VisibleLines and < TotalLines - 1)
        {
            flags |= VBlankFlag;
        }

        if (IsInHBlank[(int)processor] || (SystemClock.CyclesOf(processor) - _lineStartCycle >= CyclesUntilHBlank[(int)processor]))
        {
            flags |= HBlankFlag;
        }

        if (_line == VCountSetting(processor))
        {
            flags |= VCountFlag;
        }

        return (ushort)flags;
    }

    internal static void WriteDISPSTAT(Processor processor, ushort value)
    {
        ushort prev = Settings[(int)processor];
        ushort next = (ushort)(value & Writable);
        Settings[(int)processor] = next;
        if ((prev & HBlankIRQEnable) == 0 && (next & HBlankIRQEnable) != 0)
        {
            long hblankAt = _lineStartCycle + CyclesUntilHBlank[(int)processor];
            if (SystemClock.CyclesOf(processor) < hblankAt)
            {
                HBlankEvents[(int)processor].ScheduleAt(hblankAt);
            }
        }

        if (processor == Processor.ARM7 && (next & VCountIRQEnable) != 0)
        {
            int nextLine = (_line + 1) % TotalLines;
            long arm9LineWhen = LineEventArm9.When;
            if (nextLine == VCountSetting(Processor.ARM7) && arm9LineWhen != long.MaxValue)
            {
                LineEvent.ScheduleAt(arm9LineWhen);
                LineEventArm9.Cancel();
            }
        }
    }

    internal static long NextVBlankAfter(long time)
    {
        long frame = FrameCycles;
        long firstVBlank = _startedAt + (VisibleLines * LineCycles);
        long frames = time < firstVBlank ? 0 : ((time - firstVBlank) / frame) + 1;
        return firstVBlank + (frames * frame);
    }

    internal static void Start(bool paced)
    {
        _pacer = paced ? new FramePacer() : null;
        _line = 0;
        Array.Clear(IsInHBlank);
        _startedAt = SystemClock.CyclesOf(Processor.ARM9);
        _lineStartCycle = _startedAt;
        BeginLine();
        ScheduleLine(_startedAt);
    }

    internal static void Reset()
    {
        (_line, _startedAt, _lineStartCycle) = (0, 0, 0);
        Array.Clear(Settings);
        Array.Clear(IsInHBlank);
    }

    /// <summary>
    /// 读档后调用:按恢复出来的扫描线位置与当前周期重新排程行/HBlank 事件。
    /// 事件表不跨进程按索引恢复,否则 VBlank 可能再也不会触发。
    /// </summary>
    public static void RescheduleAfterLoad()
    {
        long now = SystemClock.CyclesOf(Processor.ARM9);
        _startedAt = now - ((long)_line * LineCycles);
        _lineStartCycle = now;
        ScheduleLine(now);
    }

    internal static void BeforeVideoMemoryWrite(int kilobyte) => Frame.CopyBeforeWrite(kilobyte);

    private static int VCountSetting(Processor processor)
    {
        ushort settings = Settings[(int)processor];
        return (settings >> 8) | ((settings & VCountSettingBit8) << 1);
    }

    private static void ScheduleLine(long start)
    {
        if (_line < VisibleLines || (Settings[(int)Processor.ARM9] & HBlankIRQEnable) != 0)
        {
            HBlankEvents[(int)Processor.ARM9].ScheduleAt(start + CyclesUntilHBlank[(int)Processor.ARM9]);
        }
        else
        {
            HBlankEvents[(int)Processor.ARM9].Cancel();
        }

        if ((Settings[(int)Processor.ARM7] & HBlankIRQEnable) != 0)
        {
            HBlankEvents[(int)Processor.ARM7].ScheduleAt(start + CyclesUntilHBlank[(int)Processor.ARM7]);
        }
        else
        {
            HBlankEvents[(int)Processor.ARM7].Cancel();
        }

        int nextLine = (_line + 1) % TotalLines;
        bool needArm7Sync = nextLine == VisibleLines
            || ((Settings[(int)Processor.ARM7] & VCountIRQEnable) != 0 && nextLine == VCountSetting(Processor.ARM7));
        if (needArm7Sync)
        {
            LineEvent.ScheduleAt(start + LineCycles);
            LineEventArm9.Cancel();
        }
        else
        {
            LineEventArm9.ScheduleAt(start + LineCycles);
            LineEvent.Cancel();
        }
    }

    private static void BeginLine()
    {
        if (_line == 0)
        {
            Engine2D.A.ReloadReferencePoints();
            Engine2D.B.ReloadReferencePoints();
        }

        Engine2D.A.UpdateWindows(_line);
        Engine2D.B.UpdateWindows(_line);
    }

    private static void StartHBlank(Processor processor)
    {
        IsInHBlank[(int)processor] = true;
        if ((Settings[(int)processor] & HBlankIRQEnable) != 0)
        {
            Hardware.InterruptsOf(processor).Raise(Interrupt.HBlank);
        }

        if (processor == Processor.ARM9 && _line < VisibleLines)
        {
            Frame.CaptureLine(_line);
            Engine2D.A.AdvanceReferencePoints();
            Engine2D.B.AdvanceReferencePoints();
            ARM9.IO.DMA.OnHBlank();
        }
    }

    private static void StartLine(long dueAt)
    {
        _line = (_line + 1) % TotalLines;
        _lineStartCycle = dueAt;
        Array.Clear(IsInHBlank);
        Keypad.CheckInterrupts();
        for (var processor = Processor.ARM9; processor <= Processor.ARM7; processor++)
        {
            ushort settings = Settings[(int)processor];
            if (_line == VCountSetting(processor) && (settings & VCountIRQEnable) != 0)
            {
                Hardware.InterruptsOf(processor).Raise(Interrupt.VCount);
            }

            if (_line == VisibleLines && (settings & VBlankIRQEnable) != 0)
            {
                Hardware.InterruptsOf(processor).Raise(Interrupt.VBlank);
            }
        }

        BeginLine();
        if (_line == VisibleLines)
        {
            GeometryEngine.FlushTo(dueAt);
            long captureStart = System.Diagnostics.Stopwatch.GetTimestamp();
            Frame.CaptureMemory();
            System.Threading.Interlocked.Add(ref s_captureTicks, System.Diagnostics.Stopwatch.GetTimestamp() - captureStart);
            SystemClock.TracePauseActive();
            FrameFinished?.Invoke(Frame);
            VBlank?.Invoke();
            _pacer?.WaitForNextFrame();
            SystemClock.TraceResumeActive();
            ARM9.IO.DMA.OnVBlank();
            ARM7.IO.DMA.OnVBlank();
        }
        else if (_line == RenderingStartLine)
        {
            Frame.CaptureRendering();
        }

        ScheduleLine(dueAt);
    }
}
