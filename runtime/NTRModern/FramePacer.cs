using System.Diagnostics;

namespace NTRModern;

internal sealed class FramePacer
{
    private static readonly long TicksPerFrame = Stopwatch.Frequency * Video.TotalLines * Video.CyclesPerLine / SystemClock.CyclesPerSecond;

    public static volatile float SpeedMultiplier = 1.0f;

    private long _nextFrame = Stopwatch.GetTimestamp();
    private long _longestSleep;

    public void WaitForNextFrame()
    {
        float speed = SpeedMultiplier;
        if (speed <= 0.0f)
        {
            _nextFrame = Stopwatch.GetTimestamp();
            return;
        }

        long frameTicks = Math.Max(1L, (long)(TicksPerFrame / speed));
        _nextFrame += frameTicks;

        long now = Stopwatch.GetTimestamp();
        if (now > _nextFrame + frameTicks)
        {
            _nextFrame = now;
            return;
        }

        while (_nextFrame - now > _longestSleep)
        {
            Thread.Sleep(1);
            long woke = Stopwatch.GetTimestamp();
            _longestSleep = Math.Max(_longestSleep, woke - now);
            now = woke;
        }

        while (Stopwatch.GetTimestamp() < _nextFrame)
        {
            Thread.SpinWait(50);
        }
    }
}
