using System.Text;

namespace NTRModern;

/// <summary>
/// 无线 FIFO 取证钩子（跨平台）。
/// <para>
/// 桌面版联机依赖外部原生库 <c>dswan</c>（仓库里没有源码也没有二进制，Android 更没有 arm64 产物），
/// 所以跨平台 PVP 只能自己实现传输层。而 dswan 与模拟器之间唯一的接缝就是 IPC FIFO 的 32-bit word 流：
/// 出站 ARM9→ARM7、入站 ARM7→ARM9。要把这套协议重做一遍，先得把真实流量抓下来。
/// </para>
/// <para>
/// 本类只做"记录"，不改任何行为：记录期间 interceptor 保持原状（不消费 word），
/// 因此对游戏完全透明，可以在桌面或 Android 上对着实际联机界面录制。
/// </para>
/// </summary>
public static class FifoWireTap
{
    private static readonly object s_lock = new();
    private static StreamWriter? s_writer;
    private static StringBuilder s_pending = new(4096);
    private static long s_startTicks;
    private static int s_lines;
    private static int s_upstream;   // ARM9→ARM7（游戏下的命令：只有进到联机界面才会有）
    private static int s_downstream; // ARM7→ARM9（固件上报：待机时就有）
    private static long s_lastFlushMs;

    public static bool IsRecording { get; private set; }

    /// <summary>Words the game (ARM9) sent to the wireless firmware. Stays 0 until the game enters its link menu.</summary>
    public static int UpstreamWords => s_upstream;

    /// <summary>Words the wireless firmware reported to the game (idle keep-alive traffic).</summary>
    public static int DownstreamWords => s_downstream;

    /// <summary>Begins recording every FIFO word to <paramref name="path"/> (CSV: t_ms,direction,word).</summary>
    public static bool Start(string path)
    {
        lock (s_lock)
        {
            if (IsRecording)
            {
                return true;
            }

            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                s_writer = new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = false };
                s_writer.WriteLine("# mm3 FIFO wire tap: t_ms,direction(1=ARM9->ARM7 2=ARM7->ARM9),word_hex");
                s_pending.Clear();
                s_lines = 0;
                s_upstream = 0;
                s_downstream = 0;
                s_startTicks = Environment.TickCount64;
                s_lastFlushMs = s_startTicks;
                IsRecording = true;
                return true;
            }
            catch
            {
                s_writer?.Dispose();
                s_writer = null;
                IsRecording = false;
                return false;
            }
        }
    }

    /// <summary>Stops recording and flushes the remaining lines.</summary>
    public static string? Stop()
    {
        lock (s_lock)
        {
            if (!IsRecording)
            {
                return null;
            }

            IsRecording = false;
            try
            {
                s_writer?.Write(s_pending);
                s_writer?.Flush();
                return s_writer?.BaseStream is { } stream ? $"captured {s_lines} words" : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                s_pending.Clear();
                s_writer?.Dispose();
                s_writer = null;
            }
        }
    }

    /// <summary>
    /// Hot path: called for every IPC FIFO word while recording. Keeps everything in a buffer and flushes at most
    /// every 250 ms, so an active wireless handshake does not turn into per-word disk writes.
    /// </summary>
    internal static void OnWord(Processor self, uint word)
    {
        if (!IsRecording)
        {
            return;
        }

        lock (s_lock)
        {
            if (!IsRecording || s_writer is null)
            {
                return;
            }

            long now = Environment.TickCount64;
            s_pending.Append(now - s_startTicks)
                .Append(',')
                .Append(self == Processor.ARM9 ? '1' : '2')
                .Append(',')
                .Append(word.ToString("X8"))
                .Append('\n');
            if (self == Processor.ARM9)
            {
                s_upstream++;
            }
            else
            {
                s_downstream++;
            }

            s_lines++;

            if (s_pending.Length >= 32768 || now - s_lastFlushMs >= 250)
            {
                try
                {
                    s_writer.Write(s_pending);
                    s_writer.Flush();
                    s_pending.Clear();
                    s_lastFlushMs = now;
                }
                catch
                {
                    IsRecording = false;
                }
            }
        }
    }
}
