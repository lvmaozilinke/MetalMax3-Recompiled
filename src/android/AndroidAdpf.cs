using System.Diagnostics;
using System.Threading;

namespace MetalMax3.Android;

/// <summary>
/// R11: Android Dynamic Performance Framework (ADPF) PerformanceHintManager integration.
/// Replaces the old dummy spin cpu-boost threads (which never raised the frequency) with real
/// hint sessions for the two emulation-critical threads:
///   - ARM9  (reports actual frame interval / work duration each submitted frame)
///   - mm3-cpu2d (reports actual 2D compose+copy work each completed job)
/// Target work duration is the R9/R10 hardware-clock frame budget: 33.43ms (33,430,000ns at
/// 67,027,964 cycles/s with BudgetScale=2.0's 2,240,760 cycles per VBlank).
/// Disable for A/B with env MM3_ADPF=0. Failures are non-fatal and logged once.
/// </summary>
internal static class AndroidAdpf
{
    // Tighter than 16.67ms so Android 16/17 ADPF (e.g. OnePlus 13 SD8 Elite) keeps big cores above ~2.2GHz
    // across brief black-screen room loads instead of dropping c6/c7 to 1.0–1.2GHz and causing slow movement.
    public const long TargetWorkDurationNanos = 11_500_000L;

    public static bool IsArm9SessionActive => Volatile.Read(ref s_arm9Session) is not null;

    private static readonly object s_lock = new();
    private static bool s_initTried;
    private static bool s_disabledByEnv;
    private static global::Android.OS.PerformanceHintManager? s_manager;
    private static global::Android.OS.PerformanceHintManager.Session? s_arm9Session;
    private static global::Android.OS.PerformanceHintManager.Session? s_cpu2dSession;
    private static readonly List<int> s_arm9Tids = [];
    private static int s_cpu2dTid;
    private static long s_lastArm9ReportTs;
    private static double s_lastArm9Ms;
    private static double s_lastCpu2dMs;
    private static long s_arm9Reports;
    private static long s_cpu2dReports;
    private static long s_arm9Failures;
    private static long s_cpu2dFailures;
    private static long s_arm9RetryAfterTs;
    private static long s_cpu2dRetryAfterTs;
    private static bool s_arm9UnavailableLogged;
    private static bool s_cpu2dUnavailableLogged;

    public static string Stats()
    {
        return $"adpf(armR={Interlocked.Read(ref s_arm9Reports)},armMs={Volatile.Read(ref s_lastArm9Ms):F1}," +
               $"c2dR={Interlocked.Read(ref s_cpu2dReports)},c2dMs={Volatile.Read(ref s_lastCpu2dMs):F1})";
    }

    private static global::Android.OS.PerformanceHintManager? Manager()
    {
        if (s_initTried)
        {
            return s_manager;
        }

        lock (s_lock)
        {
            if (s_initTried)
            {
                return s_manager;
            }

            s_initTried = true;
            if (System.Environment.GetEnvironmentVariable("MM3_ADPF") == "0")
            {
                s_disabledByEnv = true;
                AndroidLog.Info("adpf: disabled by MM3_ADPF=0");
                return null;
            }

            try
            {
                int sdkInt = (int)global::Android.OS.Build.VERSION.SdkInt;
                var ctx = global::Android.App.Application.Context;
                s_manager = ctx.GetSystemService(global::Android.Content.Context.PerformanceHintService)
                    as global::Android.OS.PerformanceHintManager;
                if (s_manager is null)
                {
                    AndroidLog.Warn($"adpf: PerformanceHintManager unavailable (sdk={sdkInt})");
                }
                else
                {
                    AndroidLog.Info($"adpf: manager=ok targetNs={TargetWorkDurationNanos} sdk={sdkInt}");
                }
            }
            catch (Exception e)
            {
                s_manager = null;
                AndroidLog.Warn("adpf: manager init failed: " + e.Message);
            }

            return s_manager;
        }
    }

    private static int CurrentTid()
    {
        try
        {
            return global::Android.OS.Process.MyTid();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// ARM9 emulation thread: create/replace its hint session for the current tid.
    /// Caller must hold <see cref="s_lock"/>.
    /// </summary>
    private static bool EnsureArm9SessionLocked(global::Android.OS.PerformanceHintManager mgr, int tid)
    {
        if (Stopwatch.GetTimestamp() < s_arm9RetryAfterTs)
        {
            return false;
        }

        if (s_arm9Session is not null && s_arm9Tids.Contains(tid))
        {
            return true;
        }

        if (!s_arm9Tids.Contains(tid))
        {
            if (s_arm9Tids.Count >= 8)
            {
                s_arm9Tids.RemoveAt(0);
            }
            s_arm9Tids.Add(tid);
        }

        // Always drop the old handle *before* trying to create a new one, and never leave a
        // closed session installed. On devices without ADPF HAL support CreateHintSession
        // returns null; keeping the closed handle around made the next report call
        // ReportActualWorkDuration on a dead JNI session, which aborts the process inside
        // libandroid ("APerformanceHint_reportActualWorkDuration: session is nullptr").
        CloseArm9SessionLocked();

        try
        {
            var session = mgr.CreateHintSession(s_arm9Tids.ToArray(), TargetWorkDurationNanos);
            if (session is null)
            {
                s_arm9RetryAfterTs = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                ResetArm9TidsAfterFailure(tid);
                if (!s_arm9UnavailableLogged)
                {
                    s_arm9UnavailableLogged = true;
                    AndroidLog.Warn($"adpf: arm9 CreateHintSession null tid={tid} — drop stale tids, retry in 5s");
                }

                return false;
            }

            s_arm9Session = session;
            s_lastArm9ReportTs = Stopwatch.GetTimestamp();
            try
            {
                session.UpdateTargetWorkDuration(TargetWorkDurationNanos);
            }
            catch
            {
            }

            AndroidLog.Info($"adpf: session arm9 tids=[{string.Join(",", s_arm9Tids)}] targetNs={TargetWorkDurationNanos}");
            return true;
        }
        catch (Exception e)
        {
            s_arm9Session = null;
            s_arm9RetryAfterTs = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
            ResetArm9TidsAfterFailure(tid);
            if (!s_arm9UnavailableLogged)
            {
                s_arm9UnavailableLogged = true;
                AndroidLog.Warn($"adpf: arm9 CreateHintSession failed tid={tid}: {e.Message}");
            }

            return false;
        }
    }

    /// <summary>Close and forget the ARM9 session. Caller must hold <see cref="s_lock"/>.</summary>
    private static void CloseArm9SessionLocked()
    {
        var old = s_arm9Session;
        s_arm9Session = null;
        if (old is null)
        {
            return;
        }

        try
        {
            old.Close();
        }
        catch
        {
        }
    }

    /// <summary>Close and forget the cpu2d session. Caller must hold <see cref="s_lock"/>.</summary>
    private static void CloseCpu2dSessionLocked()
    {
        var old = s_cpu2dSession;
        s_cpu2dSession = null;
        s_cpu2dTid = 0;
        if (old is null)
        {
            return;
        }

        try
        {
            old.Close();
        }
        catch
        {
        }
    }

    /// <summary>
    /// After a failed session creation drop every tid collected for the failed attempt; the next
    /// retry (5s later) starts from the thread that is reporting now instead of reusing tids of
    /// guest threads that may already have exited.
    /// </summary>
    private static void ResetArm9TidsAfterFailure(int tid)
    {
        s_arm9Tids.Clear();
        s_arm9Tids.Add(tid);
    }

    /// <summary>
    /// ARM9 emulation thread: report the actual frame interval since the previous report.
    /// When the host falls behind the 33.43ms hardware budget this exceeds the target, which is
    /// the signal ADPF uses to boost the big-core frequency.
    /// </summary>
    public static void ReportArm9Frame()
    {
        try
        {
            var mgr = Manager();
            if (mgr is null)
            {
                return;
            }

            int tid = CurrentTid();
            if (tid <= 0)
            {
                return;
            }

            double ms;
            lock (s_lock)
            {
                if (!EnsureArm9SessionLocked(mgr, tid))
                {
                    return;
                }

                var session = s_arm9Session;
                if (session is null)
                {
                    return;
                }

                long now = Stopwatch.GetTimestamp();
                long last = s_lastArm9ReportTs;
                ms = last == 0
                    ? TargetWorkDurationNanos / 1_000_000.0
                    : (now - last) * 1000.0 / Stopwatch.Frequency;
                s_lastArm9ReportTs = now;
                if (ms < 1.0) ms = 1.0;
                if (ms > 200.0) ms = 200.0;
                long ns = (long)(ms * 1_000_000.0);

                // Report while still holding s_lock: another guest ARM9 thread must not be able
                // to replace and close this session between the null check and the report call.
                try
                {
                    session.ReportActualWorkDuration(ns);
                }
                catch
                {
                    // Never reuse a handle whose report failed.
                    CloseArm9SessionLocked();
                    throw;
                }
            }

            Volatile.Write(ref s_lastArm9Ms, ms);
            Interlocked.Increment(ref s_arm9Reports);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref s_arm9Failures) <= 3)
            {
                AndroidLog.Warn("adpf: arm9 report failed: " + e.Message);
            }
        }
    }

    /// <summary>mm3-cpu2d worker thread: create its hint session and report actual 2D work.</summary>
    public static void ReportCpu2dWork(double workMs)
    {
        try
        {
            var mgr = Manager();
            if (mgr is null)
            {
                return;
            }

            int tid = CurrentTid();
            if (tid <= 0)
            {
                return;
            }

            if (Stopwatch.GetTimestamp() < s_cpu2dRetryAfterTs)
            {
                return;
            }

            double ms = workMs;
            if (ms < 0.5) ms = 0.5;
            if (ms > 200.0) ms = 200.0;

            lock (s_lock)
            {
                if (s_cpu2dSession is null || s_cpu2dTid != tid)
                {
                    // Same rule as the ARM9 path: a closed session must never stay installed.
                    CloseCpu2dSessionLocked();

                    try
                    {
                        var session = mgr.CreateHintSession([tid], TargetWorkDurationNanos);
                        if (session is not null)
                        {
                            s_cpu2dSession = session;
                            s_cpu2dTid = tid;
                            try
                            {
                                session.UpdateTargetWorkDuration(TargetWorkDurationNanos);
                            }
                            catch
                            {
                            }

                            AndroidLog.Info($"adpf: session cpu2d tid={tid} targetNs={TargetWorkDurationNanos}");
                        }
                        else
                        {
                            s_cpu2dRetryAfterTs = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                            if (!s_cpu2dUnavailableLogged)
                            {
                                s_cpu2dUnavailableLogged = true;
                                AndroidLog.Warn($"adpf: cpu2d CreateHintSession null tid={tid} — retry in 5s");
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        s_cpu2dSession = null;
                        s_cpu2dTid = 0;
                        s_cpu2dRetryAfterTs = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                        if (!s_cpu2dUnavailableLogged)
                        {
                            s_cpu2dUnavailableLogged = true;
                            AndroidLog.Warn($"adpf: cpu2d CreateHintSession failed tid={tid}: {e.Message}");
                        }
                    }
                }

                var s = s_cpu2dSession;
                if (s is null)
                {
                    return;
                }

                try
                {
                    s.ReportActualWorkDuration((long)(ms * 1_000_000.0));
                }
                catch
                {
                    CloseCpu2dSessionLocked();
                    throw;
                }
            }

            Volatile.Write(ref s_lastCpu2dMs, ms);
            Interlocked.Increment(ref s_cpu2dReports);
        }
        catch (Exception e)
        {
            if (Interlocked.Increment(ref s_cpu2dFailures) <= 3)
            {
                AndroidLog.Warn("adpf: cpu2d report failed: " + e.Message);
            }
        }
    }

    public static void Shutdown()
    {
        lock (s_lock)
        {
            CloseArm9SessionLocked();
            CloseCpu2dSessionLocked();
            s_arm9Tids.Clear();
        }
    }
}
