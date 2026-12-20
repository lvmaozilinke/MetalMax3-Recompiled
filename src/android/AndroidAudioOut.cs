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
    private const int RingSamples = 32768;          // ~0.5 s of stereo frames
    private const int HighWaterSamples = 24576;     // drop threshold: keep latency bounded

    private readonly AudioTrack? _track;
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

    /// <summary>Host-side volume, applied when samples enter the ring buffer (same model as the desktop host).</summary>
    public void SetVolume(int volume, bool muted)
    {
        _volume = Math.Clamp(volume, 0, 100);
        AndroidLog.Info($"audio: volume={_volume} muted={muted}");
        _muted = muted;
    }

    public AndroidAudioOut(int sampleRate)
    {
        int channels = 2;
        int minBuffer = AudioTrack.GetMinBufferSize(sampleRate, ChannelOut.Stereo, Encoding.Pcm16bit);
        int bufferBytes = Math.Max(minBuffer, sampleRate / 10 * channels * sizeof(short)); // ~100 ms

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
            _track.Play();
            _running = true;
        }
        catch (Java.Lang.IllegalStateException) { }
    }

    private void Pump()
    {
        try
        {
            // AndroidHost.SetNativeThreadName 为 private（本任务不允许修改 AndroidHost.cs），通过反射调用。
            typeof(AndroidHost).GetMethod("SetNativeThreadName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.Invoke(null, new object[] { "mm3-audio" });
        }
        catch
        {
        }

        var chunk = new short[1024];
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

                if (buffered < 2048)
                {
                    _dataReady.WaitOne(15);
                    continue;
                }

                _primed = true;
            }

            int take;
            lock (_gate)
            {
                take = Math.Min(_count, chunk.Length);
                for (int i = 0; i < take; i++)
                {
                    chunk[i] = _ring[_head];
                    _head = (_head + 1) % RingSamples;
                }
                _count -= take;
            }

            if (take == 0)
            {
                _dataReady.WaitOne(20);
                continue;
            }

            try
            {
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
