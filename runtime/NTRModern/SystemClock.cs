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
    /// 仍然声明在 <see cref="MaxLead"/> 之前（字段初始化按文本顺序执行)。注意 Android 分支把 <see cref="MaxLead"/>
    /// 改成了计算属性（按 <see cref="Video.SyncLeadLines"/> 缩放),它不再参与静态字段初始化,因此同样不会触发
    /// <c>SystemClock ⇄ Video</c> 的静态初始化环（Video 的静态构造函数会回调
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

    /// <summary>
    /// How far one CPU may run ahead of the other before they resynchronise. Each resync is a real thread handoff
    /// (semaphore release + wait), which is cheap on desktop but expensive on mobile: at one scanline of lead the
    /// two CPUs hand control to each other roughly 16 thousand times per emulated second, and that dominates the
    /// frame time on Android. <see cref="Video.SyncLeadLines"/> scales it; raise it to trade inter-CPU timing
    /// precision for speed.
    /// </summary>
    public static long MaxLead => Video.CyclesPerLine * Math.Max(1L, Video.SyncLeadLines);

    // Each emulated CPU (and each guest thread) is a real host thread with an explicit stack. The recompiled
    // code passes its state through RecompContext and dispatches iteratively (Functions.RunFrom/TailJump), so it
    // does not need deep host recursion; Android gets a smaller reservation because phones can accumulate many
    // guest threads and address space is tighter (docs/ANDROID_PORT_PLAN.md §9.1).
    // NTRModern 目标框架为 net10.0（不会定义 #if ANDROID），必须用运行时 OperatingSystem.IsAndroid() 判断；
    // 否则安卓端会按桌面 64MB 分配每个 guest 线程栈，导致 bionic pthread_create 偶发 OOM。
    private static readonly int StackSize = OperatingSystem.IsAndroid() ? 4 * 1024 * 1024 : 64 * 1024 * 1024;

    private static readonly List<Event> Events = [];
    // EarliestEvent 缓存：事件 When 每次改动都会递增版本；无变化时 O(1) 返回。
    private static long s_earliestVersion;
    private static long s_cachedEarliestVersion = -1;
    private static long s_cachedShared = long.MaxValue;
    private static int s_cachedSharedIndex = -1;
    private static long s_cachedArm9Only = long.MaxValue;
    private static int s_cachedArm9OnlyIndex = -1;

    // ---- 交接原因分类计数（低开销，每帧约千百次自增；由 HostTuning 每秒取走打印） ----
    private const int HandoffMaxLead = 0;
    private const int HandoffHalt = 1;
    private const int HandoffCatchUp = 2;
    private const int HandoffThreadSwitch = 3;
    private const int HandoffEventBase = 4;
    private const int HandoffSlots = 64;
    private const int HandoffHaltArm9 = 60;
    private const int HandoffHaltArm7 = 61;
    private static readonly long[] HandoffReasons = new long[HandoffSlots];
    private static long s_handoffTicks;
    private static long s_eventTicks;
    private static readonly long[] s_execTicks = new long[2];
    private static readonly long[] s_turnStart = new long[2];
    private static readonly long[] s_syncs = new long[2];
    private static readonly long[] s_haltCycles = new long[2];
    private static readonly List<HostThread> Threads = [];
    private static readonly HostThread?[] Current = new HostThread?[2];
    private static readonly Func<bool>?[] WakeConditions = new Func<bool>?[2];
    private static readonly bool[] IsStopped = new bool[2];

    private static Exception? _failure;
    private static bool _isFinished;
    private static CountdownEvent? _runningCPUs;
    private static int _untimedDepth;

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

    public static Event CreateEvent(Action<long> callback, string? name = null, bool arm9Only = false)
    {
        var scheduledEvent = new Event(
            callback,
            name ?? $"{callback.Method.DeclaringType?.Name}.{callback.Method.Name}",
            Events.Count,
            arm9Only);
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
            if ((thread.Thread.ThreadState & System.Threading.ThreadState.Unstarted) == 0)
            {
                thread.Thread.Join();
            }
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
        var thread = new HostThread(processor, self => Run(processor, code, self));
        Threads.Add(thread);
        thread.Thread.Start();
        return thread;
    }

    public static void ResumeThreadAndWait(Processor processor, HostThread thread)
    {
        var current = Current[(int)processor]!;
        Interlocked.Increment(ref Video.SyncHandOffs);
        Interlocked.Increment(ref HandoffReasons[HandoffThreadSwitch]);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (s_turnStart[(int)processor] != 0)
        {
            Interlocked.Add(ref s_execTicks[(int)processor], now - s_turnStart[(int)processor]);
        }

        Current[(int)processor] = thread;
        thread.Running.Release();
        // 同一 CPU 上的 guest 线程切换：current 在被切回前不可能恢复运行，
        // 若走 WaitForTurn() 空转 HandoffSpin(1500*30) 会白烧数十微秒并阻塞新线程抢占本核。
        current.Running.Wait();
        s_turnStart[(int)processor] = System.Diagnostics.Stopwatch.GetTimestamp();
        ThrowIfStopping(current);
    }

    public static void ResumeThreadAndExit(Processor processor, HostThread thread)
    {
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

    public static void Synchronize(Processor self)
    {
        Interlocked.Increment(ref s_syncs[(int)self]);
        if (_untimedDepth > 0)
        {
            return;
        }

        var other = Other(self);
        while (true)
        {
            if (self == Processor.ARM9)
            {
                RunDueArm9OnlyEvents();
            }

            RunDueEvents();
            long limit = Limit(self);
            if (CyclesOf(self) < limit)
            {
                break;
            }

            // 对端处于 Halt 时，若事件已到期则本核直接代推对端时钟并就地跑事件，
            // 避免每个扫描线/GE/卡带事件都触发 ARM9 <-> ARM7 信号量乒乓切换。
            var otherWake = WakeConditions[(int)other];
            if (!IsStopped[(int)other] && otherWake is not null && !otherWake())
            {
                long next = self == Processor.ARM9 ? EarliestSharedEvent() : EarliestEvent();
                if (next <= CyclesOf(self))
                {
                    ref long otherCycles = ref CyclesOf(other);
                    if (next > otherCycles)
                    {
                        Interlocked.Add(ref s_haltCycles[(int)other], next - otherCycles);
                        otherCycles = next;
                    }

                    if (self == Processor.ARM7 && EarliestArm9OnlyEvent() <= CyclesOf(other))
                    {
                        HandOff(self, ClassifyHandoff(self));
                    }

                    continue;
                }
            }

            if (!IsStopped[(int)other])
            {
                HandOff(self, ClassifyHandoff(self));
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

        var other = Other(self);
        while (!IsStopped[(int)other] && CyclesOf(other) < CyclesOf(self))
        {
            var otherWake = WakeConditions[(int)other];
            if (otherWake is not null && !otherWake())
            {
                long target = Math.Min(EarliestEvent(), CyclesOf(self));
                ref long otherCycles = ref CyclesOf(other);
                bool advanced = target > otherCycles;
                if (advanced)
                {
                    Interlocked.Add(ref s_haltCycles[(int)other], target - otherCycles);
                    otherCycles = target;
                }

                RunDueEvents();
                if (CyclesOf(other) >= CyclesOf(self))
                {
                    break;
                }

                var stillWake = WakeConditions[(int)other];
                if (advanced && stillWake is not null && !stillWake())
                {
                    continue;
                }
            }

            HandOff(self, HandoffCatchUp);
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
                long next = self == Processor.ARM9 ? EarliestEvent() : EarliestSharedEvent();
                var otherWakeCondition = WakeConditions[(int)other];
                bool otherWaits = IsStopped[(int)other] || (otherWakeCondition is not null && !otherWakeCondition());
                if (otherWaits && next == long.MaxValue)
                {
                    throw new InvalidOperationException($"The {self} is waiting for an interrupt that will never come.");
                }

                ref long mine = ref CyclesOf(self);
                long beforeHalt = mine;
                mine = Math.Max(mine, otherWaits ? next : Math.Min(next, CyclesOf(other)));
                if (mine > beforeHalt)
                {
                    Interlocked.Add(ref s_haltCycles[(int)self], mine - beforeHalt);
                }
                if (otherWakeCondition is not null)
                {
                    CyclesOf(other) = Math.Max(CyclesOf(other), mine);
                }

                if (self == Processor.ARM9)
                {
                    RunDueArm9OnlyEvents();
                }

                RunDueEvents();
                var otherNowWakeCondition = WakeConditions[(int)other];
                bool otherNowWaits = IsStopped[(int)other] ||
                                     (otherNowWakeCondition is not null && !otherNowWakeCondition());
                // 对端本身也处于 Halt（或已停止）时不要为每个事件做一次信号量乒乓；
                // 本核继续在 Halt 循环里推进事件，等对端真正可唤醒再交还控制权。
                if (!isInterrupted() && !IsStopped[(int)other] && !otherNowWaits)
                {
                    HandOff(self, self == Processor.ARM9 ? HandoffHaltArm9 : HandoffHaltArm7);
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
        long earliestAll = long.MaxValue;
        long earliestShared = long.MaxValue;
        foreach (var scheduledEvent in Events)
        {
            long when = scheduledEvent.When;
            earliestAll = Math.Min(earliestAll, when);
            if (!scheduledEvent.Arm9Only)
            {
                earliestShared = Math.Min(earliestShared, when);
            }
        }

        ARM9.Scheduler.NextEvent = earliestAll;
        ARM7.Scheduler.NextEvent = earliestShared;
    }

    /// <summary>即时存档:按创建顺序恢复事件触发时间,并重算两个 CPU 的 NextEvent。</summary>
    internal static void RestoreEventTimes(ReadOnlySpan<long> times)
    {
        int count = Math.Min(times.Length, Events.Count);
        long earliestAll = long.MaxValue;
        long earliestShared = long.MaxValue;
        for (int i = 0; i < Events.Count; i++)
        {
            long when = i < count ? times[i] : long.MaxValue;
            Events[i].When = when;
            earliestAll = Math.Min(earliestAll, when);
            if (!Events[i].Arm9Only)
            {
                earliestShared = Math.Min(earliestShared, when);
            }
        }

        ARM9.Scheduler.NextEvent = earliestAll;
        ARM7.Scheduler.NextEvent = earliestShared;
    }

    private static void Run(Processor processor, Action code, HostThread thread)
    {
        HostThread? next = null;
        try
        {
            HostTuning.NotifyEmulationThreadStarted();
            thread.WaitForTurn();
            s_turnStart[(int)processor] = System.Diagnostics.Stopwatch.GetTimestamp();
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

    private static void HandOff(Processor self, int reason)
    {
        var current = Current[(int)self]!;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        if (s_turnStart[(int)self] != 0)
        {
            Interlocked.Add(ref s_execTicks[(int)self], start - s_turnStart[(int)self]);
        }

        Interlocked.Increment(ref Video.SyncHandOffs);
        Interlocked.Increment(ref HandoffReasons[reason]);
        Current[(int)Other(self)]!.Running.Release();
        current.WaitForTurn();
        s_turnStart[(int)self] = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Add(ref s_handoffTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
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
        var otherWakeCondition = WakeConditions[(int)other];
        bool otherHalted = otherWakeCondition is not null && !otherWakeCondition();
        long earliest = self == Processor.ARM9
            ? Math.Min(EarliestSharedEvent(), EarliestArm9OnlyEvent())
            : EarliestSharedEvent();
        // 对端 Halt 时不需要为 MaxLead 交还控制权；只有事件窗口或对端仍活跃时才用 MaxLead 截断。
        return IsStopped[(int)other] || otherHalted
            ? earliest
            : Math.Min(earliest, CyclesOf(other) + MaxLead);
    }

    private static void RunDueArm9OnlyEvents()
    {
        long now = ARM9.Scheduler.Cycles;
        if (EarliestArm9OnlyEvent(out int earliestIndex) > now || earliestIndex < 0)
        {
            return;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                long dueAt = EarliestArm9OnlyEvent(out earliestIndex);
                if (dueAt > now || earliestIndex < 0)
                {
                    return;
                }

                Event earliest = Events[earliestIndex];
                earliest.When = long.MaxValue;
                earliest.Callback(dueAt);
            }
        }
        finally
        {
            Interlocked.Add(ref s_eventTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    private static void RunDueEvents()
    {
        long now = Math.Min(
            IsStopped[(int)Processor.ARM9] ? long.MaxValue : CyclesOf(Processor.ARM9),
            IsStopped[(int)Processor.ARM7] ? long.MaxValue : CyclesOf(Processor.ARM7));
        if (EarliestSharedEvent(out int earliestIndex) > now || earliestIndex < 0)
        {
            return;
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                long dueAt = EarliestSharedEvent(out earliestIndex);
                if (dueAt > now || earliestIndex < 0)
                {
                    return;
                }

                Event earliest = Events[earliestIndex];
                earliest.When = long.MaxValue;
                earliest.Callback(dueAt);
            }
        }
        finally
        {
            Interlocked.Add(ref s_eventTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    internal static void TakeSchedulerTicks(out long handoffTicks, out long eventTicks)
    {
        handoffTicks = Interlocked.Exchange(ref s_handoffTicks, 0);
        eventTicks = Interlocked.Exchange(ref s_eventTicks, 0);
    }

    internal static void TakeExecTicks(out long arm9Ticks, out long arm7Ticks)
    {
        arm9Ticks = Interlocked.Exchange(ref s_execTicks[0], 0);
        arm7Ticks = Interlocked.Exchange(ref s_execTicks[1], 0);
    }

    internal static void TakeSyncStats(out long arm9Syncs, out long arm7Syncs, out long arm9HaltCycles, out long arm7HaltCycles)
    {
        arm9Syncs = Interlocked.Exchange(ref s_syncs[0], 0);
        arm7Syncs = Interlocked.Exchange(ref s_syncs[1], 0);
        arm9HaltCycles = Interlocked.Exchange(ref s_haltCycles[0], 0);
        arm7HaltCycles = Interlocked.Exchange(ref s_haltCycles[1], 0);
    }

    internal static void ReadCycles(out long arm9Cycles, out long arm7Cycles)
    {
        arm9Cycles = CyclesOf(Processor.ARM9);
        arm7Cycles = CyclesOf(Processor.ARM7);
    }

    private static void EnsureEarliestCache()
    {
        long version = Volatile.Read(ref s_earliestVersion);
        if (version == s_cachedEarliestVersion)
        {
            return;
        }

        long shared = long.MaxValue;
        int sharedIdx = -1;
        long arm9Only = long.MaxValue;
        int arm9OnlyIdx = -1;
        foreach (var scheduledEvent in Events)
        {
            long when = scheduledEvent.When;
            if (scheduledEvent.Arm9Only)
            {
                if (when < arm9Only)
                {
                    arm9Only = when;
                    arm9OnlyIdx = scheduledEvent.Index;
                }
            }
            else if (when < shared)
            {
                shared = when;
                sharedIdx = scheduledEvent.Index;
            }
        }

        s_cachedShared = shared;
        s_cachedSharedIndex = sharedIdx;
        s_cachedArm9Only = arm9Only;
        s_cachedArm9OnlyIndex = arm9OnlyIdx;
        Volatile.Write(ref s_cachedEarliestVersion, version);
    }

    private static long EarliestSharedEvent() => EarliestSharedEvent(out _);

    private static long EarliestSharedEvent(out int index)
    {
        EnsureEarliestCache();
        index = s_cachedSharedIndex;
        return s_cachedShared;
    }

    private static long EarliestArm9OnlyEvent() => EarliestArm9OnlyEvent(out _);

    private static long EarliestArm9OnlyEvent(out int index)
    {
        EnsureEarliestCache();
        index = s_cachedArm9OnlyIndex;
        return s_cachedArm9Only;
    }

    private static long EarliestEvent() => Math.Min(EarliestSharedEvent(), EarliestArm9OnlyEvent());

    /// <summary>
    /// 判断本次 HandOff 的触发原因：如果 Limit(self) 被某个尚未到期的共享事件决定，就算该事件；
    /// 否则是领先上限（MaxLead）。Halt/CatchUp/线程切换在各自调用点直接计数。
    /// </summary>
    private static int ClassifyHandoff(Processor self)
    {
        long earliest = EarliestSharedEvent(out int index);
        long otherLead = IsStopped[(int)Other(self)] ? long.MaxValue : CyclesOf(Other(self)) + MaxLead;
        return index >= 0 && earliest <= otherLead && HandoffEventBase + index < HandoffSlots
            ? HandoffEventBase + index
            : HandoffMaxLead;
    }

    /// <summary>取走并清零自上次调用以来的交接原因计数，返回 "Name=count …" (非零项)。</summary>
    public static string TakeHandoffReport()
    {
        var items = new List<(string Name, long Count)>();

        void Add(string name, int slot)
        {
            long count = Interlocked.Exchange(ref HandoffReasons[slot], 0);
            if (count > 0)
            {
                items.Add((name, count));
            }
        }

        Add("MaxLead", HandoffMaxLead);
        Add("Halt", HandoffHalt);
        Add("Halt(A)", HandoffHaltArm9);
        Add("Halt(B)", HandoffHaltArm7);
        Add("CatchUp", HandoffCatchUp);
        Add("ThreadSwitch", HandoffThreadSwitch);
        foreach (var scheduledEvent in Events)
        {
            int slot = HandoffEventBase + scheduledEvent.Index;
            if (slot >= HandoffSlots)
            {
                continue;
            }

            long count = Interlocked.Exchange(ref HandoffReasons[slot], 0);
            if (count > 0)
            {
                items.Add(($"event:{scheduledEvent.Name}", count));
            }
        }

        if (items.Count == 0)
        {
            return "";
        }

        items.Sort((a, b) => b.Count.CompareTo(a.Count));
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < items.Count && i < 5; i++)
        {
            if (i > 0)
            {
                text.Append(' ');
            }

            text.Append(items[i].Name).Append('=').Append(items[i].Count);
        }

        return text.ToString();
    }

    public sealed class Event(Action<long> callback, string name, int index, bool arm9Only = false)
    {
        internal readonly Action<long> Callback = callback;

        public string Name { get; } = name;

        internal int Index { get; } = index;

        internal bool Arm9Only { get; } = arm9Only;

        private long _when = long.MaxValue;

        public long When
        {
            get => Volatile.Read(ref _when);
            internal set
            {
                Volatile.Write(ref _when, value);
                Interlocked.Increment(ref s_earliestVersion);
            }
        }

        public void ScheduleAt(long when)
        {
            When = when;
            if (_untimedDepth == 0)
            {
                ARM9.Scheduler.NextEvent = Math.Min(ARM9.Scheduler.NextEvent, when);
                if (!Arm9Only)
                {
                    ARM7.Scheduler.NextEvent = Math.Min(ARM7.Scheduler.NextEvent, when);
                }
            }
        }

        public void Cancel() => When = long.MaxValue;
    }

    /// <summary>
    /// 交接自旋预算（次）。命中时完全不进内核：<see cref="SemaphoreSlim.Wait(int)"/> 传 0 是无系统调用的快速路径，
    /// 只有自旋耗尽才真阻塞。可用环境变量 <c>MM3_HANDOFF_SPIN</c> 覆盖（0 = 退回纯阻塞行为）。
    /// </summary>
    private static int s_handoffSpin = ReadHandoffSpin();

    /// <summary>交接自旋预算（运行时可变，诊断用 <c>--ei handoffspin N</c>）。0 = 纯阻塞。</summary>
    public static int HandoffSpin
    {
        get => Volatile.Read(ref s_handoffSpin);
        set => Volatile.Write(ref s_handoffSpin, Math.Clamp(value, 0, 100000));
    }

    private static int ReadHandoffSpin()
    {
        string? raw = Environment.GetEnvironmentVariable("MM3_HANDOFF_SPIN");
        if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out int value) && value >= 0)
        {
            return value;
        }

        // 默认 0（纯阻塞）:同轮 A/B 显示 0/300/1500 三档吞吐无可分辨差异（见 docs/ANDROID_PERF.md §8），
        // 而忙等会从渲染线程手里抢核，因此默认不用忙等。
        return 0;
    }

    public sealed class HostThread
    {
        internal readonly Thread Thread;
        internal readonly SemaphoreSlim Running = new(0);
        internal bool IsDestroyed;

        internal HostThread(Processor processor, Action<HostThread> run)
        {
            Thread = new Thread(() => run(this), StackSize) { Name = processor.ToString(), IsBackground = true };
        }

        /// <summary>
        /// 等一次运行许可。先自旋若干次（<c>Wait(0)</c> 不阻塞、不进内核），命中就返回；耗尽后才真阻塞。
        /// <para>
        /// 正确性:信号量始终是唯一真值来源——自旋期间若对端已 <c>Release</c>，<c>Wait(0)</c> 必成功；
        /// 否则最后的阻塞 <c>Wait()</c> 会接住它。两条路径都不会丢失许可，不需要额外握手。
        /// </para>
        /// </summary>
        internal void WaitForTurn()
        {
            if (HandoffSpin > 0)
            {
                for (int i = 0; i < HandoffSpin; i++)
                {
                    if (Running.Wait(0))
                    {
                        return;
                    }

                    // 纯忙等:不进内核也不退让。不能用 SpinWait.SpinOnce——
                    // 它十几次之后会升级成 Thread.Yield/Sleep(1)，一次交接就变成毫秒级（实测慢 18 倍）。
                    Thread.SpinWait(30);
                }
            }

            Running.Wait();
        }
    }

    private sealed class Stopping : Exception;

    private sealed class ThreadTerminated(HostThread? next) : Exception
    {
        public HostThread? Next { get; } = next;
    }
}
