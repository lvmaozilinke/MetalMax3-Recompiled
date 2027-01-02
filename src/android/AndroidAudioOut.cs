using System.Runtime.InteropServices;
using Android.Media;
using NTRModern;

namespace MetalMax3.Android;

/// <summary>
/// Audio output for Android (plan §8.5).
/// <para>
/// The DS produces 32 768 Hz S16 stereo in 512-sample chunks (<c>Sound.OutputRate</c>). Android's
/// <see cref="AudioTrack"/> accepts that rate directly (the framework resamples to the device rate), so no
/// resampler is needed for the first version — that keeps the sample path bit-exact and avoids a class of
/// quality bugs. Samples are handed off through a bounded ring buffer so the emulation thread never blocks
/// on the audio device; when the device falls behind we drop, which is the same policy as the desktop host.
/// </para>
/// </summary>
internal sealed class AndroidAudioOut : IDisposable
{
    private const int PR_SET_TIMERSLACK = 29;
    private const int RingSamples = 49152;          // ~0.75 s of stereo frames (32768 Hz * 2 ch)
    private const int HighWaterSamples = 20480;     // ~312 ms drop threshold: keep latency bounded
    private const int PrimeThreshold = 4096;        // ~62.5 ms initial pre-buffer to absorb scene loads
    private const int ReprimeThreshold = 2048;      // ~31.25 ms re-prime threshold after an underrun
    private const int WriteChunkSamples = 512;      // ~7.8 ms stereo chunk for smoother wakeups
    private const int FadeFrames = 64;              // 64 stereo frames linear fade-out/fade-in

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int prctl(int option, nint arg2, nint arg3, nint arg4, nint arg5);

    private readonly AudioTrack? _track;
    private readonly int _baseSampleRate;
    private int _appliedRate;
    private float _smoothFill = PrimeThreshold;
    private readonly short[] _ring = new short[RingSamples];
    private readonly object _gate = new();
    private readonly Thread? _pump;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly AutoResetEvent _dataReady = new(false);

    private int _head;
    private int _tail;
    private int _count;
    private volatile bool _disposed;
    private volatile bool _running;
    private volatile bool _primed;
    private volatile int _volume = 100;   // 0..100
    private volatile bool _muted;
    private int _lastTrackUnderruns;
    private long _dropCount;
    private short _lastLeft;
    private short _lastRight;
    private bool _needsFadeIn;
    private bool _fadedOut;

    /// <summary>Host-side volume, applied when samples enter the ring buffer (same model as the desktop host).</summary>
    public void SetVolume(int volume, bool muted)
    {
        _volume = Math.Clamp(volume, 0, 100);
        AndroidLog.Info($"audio: volume={_volume} muted={muted}");
        _muted = muted;
    }

    public AndroidAudioOut(int sampleRate)
    {
        _baseSampleRate = sampleRate;
        _appliedRate = sampleRate;
        int channels = 2;
        int minBuffer = AudioTrack.GetMinBufferSize(sampleRate, ChannelOut.Stereo, Encoding.Pcm16bit);
        int bufferBytes = Math.Max(minBuffer, sampleRate * 160 / 1000 * channels * sizeof(short)); // ~160 ms

        var attributes = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.Media)!
            .SetContentType(AudioContentType.Music)!
            .Build()!;
        var format = new AudioFormat.Builder()
            .SetEncoding(Encoding.Pcm16bit)!
            .SetSampleRate(sampleRate)!
            .SetChannelMask(ChannelOut.Stereo)!
            .Build()!;
        _track = new AudioTrack.Builder()
            .SetAudioAttributes(attributes)!
            .SetAudioFormat(format)!
            .SetTransferMode(AudioTrackMode.Stream)!
            .SetBufferSizeInBytes(bufferBytes)!
            .Build();

        if (_track.State != AudioTrackState.Initialized)
        {
            AndroidLog.Warn($"AudioTrack failed to initialise (state={_track.State}); running muted.");
            _track.Dispose();
            _track = null;
            return;
        }

        _track.Play();
        _running = true;
        _pump = new Thread(Pump) { IsBackground = true, Name = "mm3-audio" };
        _pump.Start();
    }

    /// <summary>Called on the emulation thread from <c>Sound.SamplesReady</c>. Never blocks.</summary>
    public void Write(ReadOnlySpan<short> samples)
    {
        if (_track is null || _disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_count > HighWaterSamples)
            {
                System.Threading.Interlocked.Increment(ref _dropCount);
                return; // device is behind: drop this chunk rather than grow latency
            }

            int volume = _volume;
            bool muted = _muted;
            for (int i = 0; i < samples.Length; i++)
            {
                short value = samples[i];
                if (muted || volume == 0)
                {
                    value = 0;
                }
                else if (volume < 100)
                {
                    value = (short)(value * volume / 100);
                }

                _ring[_tail] = value;
                _tail = (_tail + 1) % RingSamples;
                if (_count < RingSamples)
                {
                    _count++;
                }
                else
                {
                    _head = (_head + 1) % RingSamples; // overwrite oldest
                }
            }
        }

        _dataReady.Set();
    }

    public void Pause()
    {
        if (_track is null) return;
        AndroidLog.Info("audio: pause (background)");
        _running = false;
        _primed = false;
        try { _track.Pause(); } catch (Java.Lang.IllegalStateException) { }
    }

    public void Resume()
    {
        if (_track is null) return;
        AndroidLog.Info("audio: resume (foreground)");
        try
        {
            _smoothFill = PrimeThreshold;
            if (_appliedRate != _baseSampleRate)
            {
                _track.SetPlaybackRate(_baseSampleRate);
                _appliedRate = _baseSampleRate;
            }
            _track.Play();
            _running = true;
        }
        catch (Java.Lang.IllegalStateException) { }
    }

    private void Pump()
    {
        try
        {
            global::Android.OS.Process.SetThreadPriority(global::Android.OS.ThreadPriority.Audio);
        }
        catch
        {
        }

        try
        {
            _ = prctl(PR_SET_TIMERSLACK, 1, 0, 0, 0);
        }
        catch
        {
        }

        try
        {
            typeof(AndroidHost).GetMethod("SetNativeThreadName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.Invoke(null, new object[] { "mm3-audio" });
        }
        catch
        {
        }

        var chunk = new short[WriteChunkSamples];
        var silence = new short[FadeFrames * 2];
        int primeTarget = PrimeThreshold;
        while (!_stop.IsSet && !_disposed)
        {
            if (!_primed)
            {
                if (!_running)
                {
                    _stop.Wait(15);
                    continue;
                }

                int buffered;
                lock (_gate)
                {
                    buffered = _count;
                }

                if (buffered < primeTarget)
                {
                    _dataReady.WaitOne(10);
                    continue;
                }

                _primed = true;
                _fadedOut = false;
                _smoothFill = buffered;
                if (_appliedRate != _baseSampleRate)
                {
                    try
                    {
                        _track!.SetPlaybackRate(_baseSampleRate);
                        _appliedRate = _baseSampleRate;
                    }
                    catch (Java.Lang.IllegalStateException)
                    {
                    }
                }
            }

            int take;
            int remaining;
            lock (_gate)
            {
                take = Math.Min(_count, chunk.Length);
                for (int i = 0; i < take; i++)
                {
                    chunk[i] = _ring[_head];
                    _head = (_head + 1) % RingSamples;
                }
                _count -= take;
                remaining = _count;
            }

            if (take == 0)
            {
                if (_running && !_fadedOut)
                {
                    // Soft underrun concealment: smoothly ramp last stereo sample to silence to avoid pops/clicks.
                    short l0 = _lastLeft;
                    short r0 = _lastRight;
                    for (int f = 0; f < FadeFrames; f++)
                    {
                        float gain = 1.0f - (f + 1) / (float)FadeFrames;
                        silence[f * 2] = (short)(l0 * gain);
                        silence[f * 2 + 1] = (short)(r0 * gain);
                    }

                    _lastLeft = 0;
                    _lastRight = 0;
                    _fadedOut = true;
                    _needsFadeIn = true;
                    _primed = false;
                    primeTarget = ReprimeThreshold;

                    try
                    {
                        _track!.Write(silence, 0, silence.Length);
                    }
                    catch (Java.Lang.IllegalStateException)
                    {
                    }
                }
                else
                {
                    _dataReady.WaitOne(10);
                }
                continue;
            }

            if (_needsFadeIn && take >= 2)
            {
                int frames = Math.Min(FadeFrames, take / 2);
                for (int f = 0; f < frames; f++)
                {
                    float gain = (f + 1) / (float)frames;
                    chunk[f * 2] = (short)(chunk[f * 2] * gain);
                    chunk[f * 2 + 1] = (short)(chunk[f * 2 + 1] * gain);
                }
                _needsFadeIn = false;
            }

            if (take >= 2)
            {
                _lastLeft = chunk[take - 2];
                _lastRight = chunk[take - 1];
            }

            try
            {
                // Gentle Dynamic Rate Control (±3% max) ONLY at 1.0x speed to absorb tiny clock drift.
                // When game speedup/slowdown is active (speedMul != 1.0x), lock playback rate at _baseSampleRate
                // so pitch never shifts or wobbles as the ring buffer fills and drops excess chunks.
                int desiredRate = _baseSampleRate;
                bool normalSpeed = MathF.Abs(Video.PacerSpeedMultiplier - 1.0f) < 0.01f;
                if (normalSpeed)
                {
                    _smoothFill = _smoothFill * 0.96f + remaining * 0.04f;
                    float ratio = 1.0f;
                    if (_smoothFill < 2048f)
                    {
                        ratio = Math.Clamp(0.97f + 0.03f * (_smoothFill / 2048f), 0.97f, 1.0f);
                    }
                    else if (_smoothFill > 8192f)
                    {
                        ratio = Math.Clamp(1.0f + 0.03f * ((_smoothFill - 8192f) / 8192f), 1.0f, 1.03f);
                    }
                    desiredRate = Math.Clamp((int)(_baseSampleRate * ratio), _baseSampleRate * 97 / 100, _baseSampleRate * 103 / 100);
                }
                else
                {
                    _smoothFill = PrimeThreshold;
                }
                if (desiredRate == _baseSampleRate ? _appliedRate != _baseSampleRate : Math.Abs(desiredRate - _appliedRate) >= 128)
                {
                    _track!.SetPlaybackRate(desiredRate);
                    _appliedRate = desiredRate;
                }

                // Blocking write provides natural pacing; the ring absorbs emulation jitter.
                _track!.Write(chunk, 0, take);
            }
            catch (Java.Lang.IllegalStateException)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>R8 audio diagnostics: reset and return per-interval underrun/drop counts + buffered samples.</summary>
    public void TakeStats(out long underruns, out long drops, out int bufferedSamples)
    {
        if (_track is not null && OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            int cur = _track.UnderrunCount;
            underruns = Math.Max(0, cur - _lastTrackUnderruns);
            _lastTrackUnderruns = cur;
        }
        else
        {
            underruns = 0;
        }

        drops = System.Threading.Interlocked.Exchange(ref _dropCount, 0);
        lock (_gate)
        {
            bufferedSamples = _count;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();
        _dataReady.Set();
        _pump?.Join(250);
        try { _track?.Stop(); } catch (Java.Lang.IllegalStateException) { }
        _track?.Release();
        _track?.Dispose();
        _stop.Dispose();
        _dataReady.Dispose();

        lock (_gate)
        {
            _count = 0;
            (_head, _tail) = (0, 0);
        }

        _ = Sound.SampleRate;
    }
}
