using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NTRModern;

internal sealed class FramePacer
{
    /// <summary>
    /// 一个 VBlank 间隔对应的真实时长。
    /// <para>
    /// 分子是本帧在“放大后时钟”下消耗的模拟周期（<see cref="Video.FrameCycles"/>），分母是同一个放大后时钟每真实秒
    /// 推进的周期数（<see cref="SystemClock.ScaledCyclesPerSecond"/>）——两者同为 <c>scale</c> 倍，比值与原版完全一致，
    /// 所以真实帧率永远是 <c>60 × CyclesPerSecond / (TotalLines × CyclesPerLine)</c> ≈ 59.83 Hz，与预算倍数无关。
    /// 若这里误用 <see cref="SystemClock.CyclesPerSecond"/> 作分母，真实帧率会掉到 <c>59.83 / scale</c>，
    /// 看起来就像“放大预算后游戏变慢了一半”。默认 <c>scale = 1.0</c> 时该表达式逐位等于原式。
    /// </para>
    /// </summary>
    private static readonly long TicksPerFrame = Stopwatch.Frequency * Video.FrameCycles / SystemClock.ScaledCyclesPerSecond;

    /// <summary>
    /// 单次 <c>Sleep(1)</c> 最多被信任到多久。超过这个值就不再睡、改为自旋等待,避免睡过头掉帧。
    /// 封顶是为了避免原实现的棘轮效应:一旦观测到一次超长睡眠(例如系统繁忙或定时器粒度 15.6ms),
    /// <c>_longestSleep</c> 就被永久抬高,之后再也不调用 Sleep,退化成纯自旋占满一个 CPU 核心。
    /// </summary>
    private static readonly long MaxLongestSleepTicks = Math.Max(1L, Stopwatch.Frequency * 4L / 1000L);

    public static volatile float SpeedMultiplier = 1.0f;

    private long _nextFrame = Stopwatch.GetTimestamp();
    private long _longestSleep;

    private static bool _timerRaised;
    [ThreadStatic]
    private static bool t_timerSlackSet;
    private readonly nint _waitTimer;

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int Prctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);

    private static void EnsureLowTimerSlack()
    {
        if (t_timerSlackSet || !OperatingSystem.IsAndroid())
        {
            return;
        }

        t_timerSlackSet = true;
        try
        {
            // PR_SET_TIMERSLACK = 29：把 Android/MIUI 内核定时器松弛度压到 1ns，
            // 避免 Thread.Sleep(1) 被合并成 10~25ms 造成 gDt 0.5ms / 33ms 剧烈抖动。
            _ = Prctl(29, 1, 0, 0, 0);
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWaitableTimerExW(nint lpTimerAttributes, nint lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(nint hTimer, ref long lpDueTime, int lPeriod, nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    public FramePacer()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                _waitTimer = CreateWaitableTimerExW(0, 0, CreateWaitableTimerHighResolution, TimerAllAccess);
            }
            catch
            {
                _waitTimer = 0;
            }
        }
    }

    ~FramePacer()
    {
        if (_waitTimer != 0)
        {
            CloseHandle(_waitTimer);
        }
    }

    static FramePacer()
    {
        RaiseTimerResolution();
        // timeBeginPeriod 是进程级设置,进程退出时成对释放,避免影响系统里其他程序。
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => ReleaseTimerResolution();
    }

    /// <summary>
    /// 把 Windows 定时器粒度从默认 ~15.6ms 提到 1ms,否则 <c>Thread.Sleep(1)</c> 实际会睡 15ms 量级,
    /// 直接表现为帧间隔抖动。
    /// </summary>
    private static void RaiseTimerResolution()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _timerRaised = TimeBeginPeriod(1) == 0;
        }
        catch (DllNotFoundException)
        {
            _timerRaised = false;
        }
        catch (EntryPointNotFoundException)
        {
            _timerRaised = false;
        }
    }

    private static void ReleaseTimerResolution()
    {
        if (!_timerRaised)
        {
            return;
        }

        _timerRaised = false;
        try
        {
            TimeEndPeriod(1);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public void WaitForNextFrame()
    {
        EnsureLowTimerSlack();
        long start = Stopwatch.GetTimestamp();
        float speed = SpeedMultiplier;
        if (speed <= 0.0f)
        {
            _nextFrame = start;
            GeometryDebug.LastPacerWaitMs = 0.0;
            return;
        }

        long frameTicks = Math.Max(1L, (long)(TicksPerFrame / speed));
        _nextFrame += frameTicks;

        long now = Stopwatch.GetTimestamp();
        if (now > _nextFrame + frameTicks)
        {
            _nextFrame = now;
            GeometryDebug.LastPacerWaitMs = 0.0;
            return;
        }

        long spinMarginTicks = Math.Max(1L, Stopwatch.Frequency * 3L / 5000L);
        if (_waitTimer != 0)
        {
            while (true)
            {
                long remaining = _nextFrame - now;
                if (remaining <= spinMarginTicks)
                {
                    break;
                }

                long wait100ns = ((remaining - spinMarginTicks) * 10_000_000L) / Stopwatch.Frequency;
                wait100ns = Math.Clamp(wait100ns, 10_000L, 100_000L);
                long dueTime = -wait100ns;
                if (SetWaitableTimer(_waitTimer, ref dueTime, 0, 0, 0, false))
                {
                    WaitForSingleObject(_waitTimer, 16);
                }
                else
                {
                    Thread.Sleep(1);
                }

                now = Stopwatch.GetTimestamp();
            }
        }
        else
        {
            while (_nextFrame - now > _longestSleep)
            {
                Thread.Sleep(1);
                long woke = Stopwatch.GetTimestamp();
                long slept = woke - now;
                if (slept > _longestSleep)
                {
                    _longestSleep = Math.Min(slept, MaxLongestSleepTicks);
                }

                now = woke;
            }

            // 缓慢衰减,让 Sleep 重新参与等待,而不是被一次性观测永久锁死。
            if (_longestSleep > 0)
            {
                _longestSleep -= Math.Max(1L, _longestSleep / 64L);
            }
        }

        long yieldThresholdTicks = Math.Max(1L, Stopwatch.Frequency / 4000L);
        while (true)
        {
            long remaining = _nextFrame - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                break;
            }

            if (remaining > yieldThresholdTicks)
            {
                Thread.Yield();
            }
            else
            {
                Thread.SpinWait(50);
            }
        }

        GeometryDebug.LastPacerWaitMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
    }
}
