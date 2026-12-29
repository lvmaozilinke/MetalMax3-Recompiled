using System.Globalization;
using System.Runtime.ExceptionServices;

namespace NTRModern;

internal static class SystemClock
{
    public const long CyclesPerSecond = 67027964;
    public const long BusCycle = 2;

    /// <summary>允许的最小 / 最大预算倍数。低于 1 等于给掌机降频（会拉长真实帧时间），仍保持自洽。</summary>
    public const double MinBudgetScale = 0.5;

    public const double MaxBudgetScale = 8.0;

    /// <summary>
    /// 每帧模拟周期预算的放大倍数（环境变量 <c>MM3_CPU_BUDGET_SCALE</c>，默认 <c>1.0</c> = 100% 原版基线）。
    /// <para>
    /// 语义:行数（<see cref="Video.TotalLines"/>）不变,只把每行的模拟周期乘以这个倍数,于是“一个 VBlank 间隔”能
    /// 装下 <c>scale</c> 倍的模拟周期。游戏每帧的工作量（周期数）不变,因此大世界不会再因为超出单帧预算而
    /// 退化成 2 个 VBlank 换一次 <c>SWAP_BUFFERS</c>。
    /// </para>
    /// <para>
    /// 由静态初始化在进程内只读一次并缓存为只读字段:全部使用点都是“每次事件 / 每个采样”级别的冷路径,
    /// 不涉及 <c>ARM9.Scheduler.Cycles</c> 之类的逐指令热路径,因此 <b>零热路径开销</b>。
    /// </para>
    /// <para>
    /// 必须声明在 <see cref="MaxLead"/> 之前（字段初始化按文本顺序执行),并且 <see cref="MaxLead"/> 保持
    /// <c>const</c>——否则会触发 <c>SystemClock ⇄ Video</c> 的静态初始化环（Video 的静态构造函数会回调
    /// <see cref="CreateEvent"/>,此时 <c>Events</c> 还没初始化）。
    /// </para>
    /// </summary>
    public static readonly double BudgetScale = ReadBudgetScale();

    /// <summary>
    /// 放大后“模拟时钟每真实秒推进的周期数” = <see cref="CyclesPerSecond"/> × <see cref="BudgetScale"/>。
    /// 凡是需要“按真实时间”而不是“按模拟周期”表达的量（帧节拍、音频采样时钟）都以它为分母。
    /// </summary>
    public static readonly long ScaledCyclesPerSecond = (long)Math.Round(CyclesPerSecond * BudgetScale);

    /// <summary>把一段“原版硬件周期”换算成当前预算下的模拟周期。仅用于静态初始化，不进热路径。</summary>
    public static long ScaleCycles(long cycles) => BudgetScale == 1.0 ? cycles : (long)Math.Round(cycles * BudgetScale);

    public const long MaxLead = Video.CyclesPerLine;

    private static double ReadBudgetScale()
    {
        string? raw = Environment.GetEnvironmentVariable("MM3_CPU_BUDGET_SCALE");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 1.0;
        }

        if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || !double.IsFinite(value)
            || value <= 0.0)
        {
            return 1.0;
        }

        return Math.Clamp(value, MinBudgetScale, MaxBudgetScale);
    }

    private const int StackSize = 64 * 1024 * 1024;

    private static readonly List<Event> Events = [];
    private static readonly List<HostThread> Threads = [];
    private static readonly HostThread?[] Current = new HostThread?[2];
    private static readonly Func<bool>?[] WakeConditions = new Func<bool>?[2];
    private static readonly bool[] IsStopped = new bool[2];

    private static Exception? _failure;
    private static bool _isFinished;
    private static CountdownEvent? _runningCPUs;
    private static int _untimedDepth;
    private static long s_traceRunStartTs;
    private static Processor s_traceActiveCpu;

    internal static void TracePauseActive()
    {
        if (!GeometryDebug.TraceEnabled)
        {
            return;
        }

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        long prev = s_traceRunStartTs;
        if (prev > 0 && now > prev)
        {
            if (s_traceActiveCpu == Processor.ARM9)
            {
                Interlocked.Add(ref GeometryDebug.TraceArm9ActiveTicks, now - prev);
            }
            else
            {
                Interlocked.Add(ref GeometryDebug.TraceArm7ActiveTicks, now - prev);
            }
        }

        s_traceRunStartTs = 0;
    }

    internal static void TraceResumeActive()
    {
        if (GeometryDebug.TraceEnabled)
        {
            s_traceRunStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    public static ref long CyclesOf(Processor processor)
    {
        if (processor == Processor.ARM9)
        {
            return ref ARM9.Scheduler.Cycles;
        }

        return ref ARM7.Scheduler.Cycles;
    }

    public static ref long NextEventOf(Processor processor)
    {
        if (processor == Processor.ARM9)
        {
            return ref ARM9.Scheduler.NextEvent;
        }

        return ref ARM7.Scheduler.NextEvent;
    }

    public static Event CreateEvent(Action<long> callback)
    {
        var scheduledEvent = new Event(callback);
        Events.Add(scheduledEvent);
        return scheduledEvent;
    }

    public static void Run(Action arm9, Action arm7)
    {
        (_failure, _isFinished) = (null, false);
        Array.Clear(WakeConditions);
        Array.Clear(IsStopped);
        Threads.Clear();
        using var runningCPUs = new CountdownEvent(2);
        _runningCPUs = runningCPUs;
        Current[(int)Processor.ARM9] = CreateThread(Processor.ARM9, arm9);
        Current[(int)Processor.ARM7] = CreateThread(Processor.ARM7, arm7);
        Current[(int)Processor.ARM9]!.Running.Release();
        runningCPUs.Wait();

        _isFinished = true;
        foreach (var thread in Threads)
        {
            thread.Running.Release();
            thread.Thread.Join();
        }

        if (_failure is not null)
        {
            ExceptionDispatchInfo.Capture(_failure).Throw();
        }
    }

    public static HostThread CurrentThread(Processor processor) => Current[(int)processor]!;

    /// <summary>
    /// 即时存档:把已经抓到上下文的 CPU 停在当前块入口,并把执行权交给另一个 CPU。
    /// 另一个 CPU 不会因为 HandOff 等待这个已停机的 CPU,仍能运行到自己的安全块。
    /// </summary>
    internal static void ParkForSnapshot(Processor processor)
    {
        IsStopped[(int)processor] = true;
        Current[(int)Other(processor)]!.Running.Release();
    }

    /// <summary>即时存档完成后恢复被 ParkForSnapshot 停下的 CPU,重新参与调度。</summary>
    internal static void ResumeFromSnapshot(Processor processor)
    {
        IsStopped[(int)processor] = false;
        Current[(int)processor]!.Running.Wait();
    }

    public static HostThread CreateThread(Processor processor, Action code)
    {
        if (!GeometryDebug.TraceEnabled)
        {
            var fastThread = new HostThread(processor, self => Run(processor, code, self));
            Threads.Add(fastThread);
            fastThread.Thread.Start();
            return fastThread;
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var thread = new HostThread(processor, self => Run(processor, code, self));
        Threads.Add(thread);
        thread.Thread.Start();
        Interlocked.Increment(ref GeometryDebug.TraceThreadCreateCount);
        Interlocked.Add(ref GeometryDebug.TraceThreadCreateTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        return thread;
    }

    public static void ResumeThreadAndWait(Processor processor, HostThread thread)
    {
        var current = Current[(int)processor]!;
        Current[(int)processor] = thread;
        if (!GeometryDebug.TraceEnabled)
        {
            thread.Running.Release();
            current.Running.Wait();
            ThrowIfStopping(current);
            return;
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        TracePauseActive();
        thread.Running.Release();
        current.Running.Wait();
        s_traceActiveCpu = processor;
        s_traceRunStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref GeometryDebug.TraceThreadSwitchCount);
        Interlocked.Add(ref GeometryDebug.TraceThreadSwitchTicks, s_traceRunStartTs - t0);
        ThrowIfStopping(current);
    }

    public static void ResumeThreadAndExit(Processor processor, HostThread thread)
    {
        if (GeometryDebug.TraceEnabled)
        {
            Interlocked.Increment(ref GeometryDebug.TraceThreadSwitchCount);
        }

        Current[(int)processor] = thread;
        throw new ThreadTerminated(thread);
    }

    public static void DestroyThread(HostThread thread)
    {
        thread.IsDestroyed = true;
        thread.Running.Release();
        thread.Thread.Join();
    }

    public static void RunUntimed(Processor self, Action work)
    {
        long cycles = CyclesOf(self);
        NextEventOf(self) = long.MaxValue;
        _untimedDepth++;
        try
        {
            work();
        }
        finally
        {
            CyclesOf(self) = cycles;
            _untimedDepth--;
            if (_untimedDepth == 0)
            {
                NextEventOf(self) = Limit(self);
            }
        }
    }

    // Halt 对端快速路径默认启用;MM3_FAST_HALT=0 可回退为 1.8.0 的双核同步行为。
    private static readonly bool FastHalt = Environment.GetEnvironmentVariable("MM3_FAST_HALT") != "0";

    public static void Synchronize(Processor self)
    {
        if (_untimedDepth > 0)
        {
            return;
        }

        var other = Other(self);
        while (true)
        {
            RunDueEvents();
            if (CyclesOf(self) < Limit(self))
            {
                break;
            }

            if (!IsStopped[(int)other])
            {
                var otherWake = WakeConditions[(int)other];
                if (FastHalt && otherWake is not null && !otherWake())
                {
                    long target = Math.Min(EarliestEvent(), CyclesOf(self));
                    if (target > CyclesOf(other))
                    {
                        CyclesOf(other) = target;
                        RunDueEvents();
                        if (otherWake())
                        {
                            HandOff(self);
                        }
                        continue;
                    }
                }

                HandOff(self);
            }
        }

        NextEventOf(self) = Limit(self);
    }

    public static void CatchUp(Processor self)
    {
        if (_untimedDepth > 0)
        {
            return;
        }

        long t0 = GeometryDebug.TraceEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var other = Other(self);
        while (!IsStopped[(int)other] && CyclesOf(other) < CyclesOf(self))
        {
            var otherWake = WakeConditions[(int)other];
            if (FastHalt && otherWake is not null && !otherWake())
            {
                long target = Math.Min(EarliestEvent(), CyclesOf(self));
                if (target > CyclesOf(other))
                {
                    CyclesOf(other) = target;
                    RunDueEvents();
                    if (otherWake())
                    {
                        HandOff(self);
                    }
                    continue;
                }
            }

            HandOff(self);
        }

        if (GeometryDebug.TraceEnabled)
        {
            Interlocked.Increment(ref GeometryDebug.TraceCatchUpCount);
            Interlocked.Add(ref GeometryDebug.TraceCatchUpTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }
    }

    public static void Halt(Processor self, Func<bool> isInterrupted)
    {
        var other = Other(self);
        WakeConditions[(int)self] = isInterrupted;
        try
        {
            while (!isInterrupted())
            {
                long next = EarliestEvent();
                var otherWakeCondition = WakeConditions[(int)other];
                bool otherWaits = IsStopped[(int)other] || (otherWakeCondition is not null && !otherWakeCondition());
                if (otherWaits && next == long.MaxValue)
                {
                    throw new InvalidOperationException($"The {self} is waiting for an interrupt that will never come.");
                }

                ref long mine = ref CyclesOf(self);
                mine = Math.Max(mine, otherWaits ? next : Math.Min(next, CyclesOf(other)));
                if (otherWakeCondition is not null)
                {
                    CyclesOf(other) = Math.Max(CyclesOf(other), mine);
                }

                RunDueEvents();
                if (!isInterrupted() && !IsStopped[(int)other] && (!FastHalt || otherWakeCondition is null || otherWakeCondition()))
                {
                    HandOff(self);
                }
            }
        }
        finally
        {
            WakeConditions[(int)self] = null;
        }

        NextEventOf(self) = Limit(self);
    }

    public static Processor Other(Processor processor) => processor == Processor.ARM9 ? Processor.ARM7 : Processor.ARM9;

    public static void Reset()
    {
        foreach (var scheduledEvent in Events)
        {
            scheduledEvent.Cancel();
        }

        Array.Clear(WakeConditions);
        Array.Clear(IsStopped);
        _untimedDepth = 0;
        (ARM9.Scheduler.Cycles, ARM7.Scheduler.Cycles) = (0, 0);
        (ARM9.Scheduler.NextEvent, ARM7.Scheduler.NextEvent) = (long.MaxValue, long.MaxValue);
    }

    /// <summary>即时存档:按创建顺序导出每个事件的触发时间。</summary>
    internal static long[] CaptureEventTimes() => Events.Select(scheduledEvent => scheduledEvent.When).ToArray();

    /// <summary>
    /// 读档后事件被重新排程,必须同步重算两个 CPU 的 NextEvent;
    /// 否则调度器还停留在旧值,跑一段时间后事件不再触发(音乐卡住、加载页死等)。
    /// </summary>
    internal static void RefreshNextEvent()
    {
        long earliest = long.MaxValue;
        foreach (var scheduledEvent in Events)
        {
            earliest = Math.Min(earliest, scheduledEvent.When);
        }

        ARM9.Scheduler.NextEvent = earliest;
        ARM7.Scheduler.NextEvent = earliest;
    }

    /// <summary>即时存档:按创建顺序恢复事件触发时间,并重算两个 CPU 的 NextEvent。</summary>
    internal static void RestoreEventTimes(ReadOnlySpan<long> times)
    {
        int count = Math.Min(times.Length, Events.Count);
        long earliest = long.MaxValue;
        for (int i = 0; i < Events.Count; i++)
        {
            Events[i].When = i < count ? times[i] : long.MaxValue;
            earliest = Math.Min(earliest, Events[i].When);
        }

        ARM9.Scheduler.NextEvent = earliest;
        ARM7.Scheduler.NextEvent = earliest;
    }

    private static void Run(Processor processor, Action code, HostThread thread)
    {
        HostThread? next = null;
        try
        {
            thread.Running.Wait();
            ThrowIfStopping(thread);
            NextEventOf(processor) = Limit(processor);
            code();
        }
        catch (Stopping)
        {
        }
        catch (ThreadTerminated terminated)
        {
            next = terminated.Next;
        }
        catch (Exception e)
        {
            _failure ??= e;
        }
        finally
        {
            if (next is not null)
            {
                next.Running.Release();
            }
            else if (Current[(int)processor] == thread && !IsStopped[(int)processor])
            {
                IsStopped[(int)processor] = true;
                Current[(int)Other(processor)]!.Running.Release();
                _runningCPUs!.Signal();
            }
        }
    }

    private static void HandOff(Processor self)
    {
        var current = Current[(int)self]!;
        if (!GeometryDebug.TraceEnabled)
        {
            Current[(int)Other(self)]!.Running.Release();
            current.Running.Wait();
            ThrowIfStopping(current);
            return;
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        TracePauseActive();
        Current[(int)Other(self)]!.Running.Release();
        current.Running.Wait();
        s_traceActiveCpu = self;
        s_traceRunStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Increment(ref GeometryDebug.TraceHandOffCount);
        Interlocked.Add(ref GeometryDebug.TraceHandOffTicks, s_traceRunStartTs - t0);
        ThrowIfStopping(current);
    }

    private static void ThrowIfStopping(HostThread thread)
    {
        if (_failure is not null || _isFinished)
        {
            throw new Stopping();
        }

        if (thread.IsDestroyed)
        {
            throw new ThreadTerminated(null);
        }
    }

    private static long Limit(Processor self)
    {
        var other = Other(self);
        return IsStopped[(int)other] ? EarliestEvent() : Math.Min(EarliestEvent(), CyclesOf(other) + MaxLead);
    }

    private static void RunDueEvents()
    {
        long now = Math.Min(
            IsStopped[(int)Processor.ARM9] ? long.MaxValue : CyclesOf(Processor.ARM9),
            IsStopped[(int)Processor.ARM7] ? long.MaxValue : CyclesOf(Processor.ARM7));
        while (true)
        {
            Event? earliest = null;
            for (int i = 0, count = Events.Count; i < count; i++)
            {
                var candidate = Events[i];
                if (candidate.When <= now && (earliest is null || candidate.When < earliest.When))
                {
                    earliest = candidate;
                }
            }

            if (earliest is null)
            {
                return;
            }

            long dueAt = earliest.When;
            earliest.When = long.MaxValue;
            earliest.Callback(dueAt);
        }
    }

    private static long EarliestEvent()
    {
        long earliest = long.MaxValue;
        for (int i = 0, count = Events.Count; i < count; i++)
        {
            earliest = Math.Min(earliest, Events[i].When);
        }

        return earliest;
    }

    public sealed class Event(Action<long> callback)
    {
        internal readonly Action<long> Callback = callback;

        public long When { get; internal set; } = long.MaxValue;

        public void ScheduleAt(long when)
        {
            When = when;
            if (_untimedDepth == 0)
            {
                ARM9.Scheduler.NextEvent = Math.Min(ARM9.Scheduler.NextEvent, when);
                ARM7.Scheduler.NextEvent = Math.Min(ARM7.Scheduler.NextEvent, when);
            }
        }

        public void Cancel() => When = long.MaxValue;
    }

    internal sealed class FastBaton
    {
        private static readonly bool Enabled = Environment.GetEnvironmentVariable("MM3_FAST_BATON") != "0";

        private readonly SemaphoreSlim _sem = new(0);
        private int _permits;
        private int _sleeping;
        private long _releaseTs;

        public void Release()
        {
            if (GeometryDebug.TraceEnabled)
            {
                Volatile.Write(ref _releaseTs, System.Diagnostics.Stopwatch.GetTimestamp());
            }

            if (!Enabled)
            {
                _sem.Release();
                return;
            }

            Interlocked.Increment(ref _permits);
            if (Volatile.Read(ref _sleeping) != 0 && Interlocked.Exchange(ref _sleeping, 0) != 0)
            {
                _sem.Release();
            }
        }

        public void Wait()
        {
            if (!Enabled)
            {
                _sem.Wait();
                RecordWakeLatency();
                return;
            }

            if (TryConsume())
            {
                RecordWakeLatency();
                return;
            }

            for (int i = 0; i < 400; i++)
            {
                Thread.SpinWait(20);
                if (Volatile.Read(ref _permits) > 0 && TryConsume())
                {
                    RecordWakeLatency();
                    return;
                }
            }

            for (int i = 0; i < 4; i++)
            {
                Thread.Yield();
                if (Volatile.Read(ref _permits) > 0 && TryConsume())
                {
                    RecordWakeLatency();
                    return;
                }
            }

            while (true)
            {
                Volatile.Write(ref _sleeping, 1);
                Thread.MemoryBarrier();
                if (TryConsume())
                {
                    if (Interlocked.Exchange(ref _sleeping, 0) == 0)
                    {
                        _sem.Wait();
                    }
                    RecordWakeLatency();
                    return;
                }

                if (GeometryDebug.TraceEnabled)
                {
                    Interlocked.Increment(ref GeometryDebug.TraceBatonFallbackCount);
                }

                _sem.Wait();
                if (TryConsume())
                {
                    RecordWakeLatency();
                    return;
                }
            }
        }

        private void RecordWakeLatency()
        {
            if (!GeometryDebug.TraceEnabled)
            {
                return;
            }

            long rel = Volatile.Read(ref _releaseTs);
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (rel > 0 && now >= rel)
            {
                Interlocked.Add(ref GeometryDebug.TraceBatonWakeTicks, now - rel);
            }
        }

        private bool TryConsume()
        {
            while (true)
            {
                int cur = Volatile.Read(ref _permits);
                if (cur <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _permits, cur - 1, cur) == cur)
                {
                    return true;
                }
            }
        }
    }

    public sealed class HostThread
    {
        internal readonly Thread Thread;
        internal readonly FastBaton Running = new();
        internal bool IsDestroyed;

        internal HostThread(Processor processor, Action<HostThread> run)
        {
            Thread = new Thread(() => run(this), StackSize) { Name = processor.ToString(), IsBackground = true };
        }
    }

    private sealed class Stopping : Exception;

    private sealed class ThreadTerminated(HostThread? next) : Exception
    {
        public HostThread? Next { get; } = next;
    }
}
