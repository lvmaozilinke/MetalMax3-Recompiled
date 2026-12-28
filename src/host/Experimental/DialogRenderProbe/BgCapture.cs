#if DEBUG
using System.Reflection;
using System.Runtime.InteropServices;
using NTRModern;
using Memory = NTRModern.ARM9.Memory;

namespace MetalMax3.Experimental.DialogRenderProbe;

// 仅导出诊断副本。每个半字节只标记实测被字形写入改变的像素。
internal static partial class BgCapture
{
    private const int Length = 0x6000;
    private static readonly byte[] BeforeDraw = new byte[Length], Mask = new byte[Length],
        Expected = new byte[Length], Base = new byte[Length];
    private static readonly byte[] Sent = new byte[Length], SentMask = new byte[Length], SentBase = new byte[Length];
    private static byte[]? control;
    private static Array? pages;
    private static uint target;
    private static int result = -3;
    internal static bool Active { get; private set; }
    internal static string Banks => control == null ? "-" : Convert.ToHexString(control);
    internal static string PageState => !Active || pages == null ? "-" : $"{pages.GetValue(0)} {pages.GetValue(1)}";
    private static ReadOnlySpan<byte> Source => MemoryMarshal.CreateReadOnlySpan(in Memory.Peek<byte>(0x02196040), Length);

    internal static void Install(Func<long> frame)
    {
        string? spec = Environment.GetEnvironmentVariable("MM3_DIALOG_BG_FRAMES");
        if (string.IsNullOrEmpty(spec)) return;
        var selected = spec.Split(',').Select(s => long.TryParse(s, out long n) ? n : -1)
            .Where(n => n >= 0).Take(40).ToHashSet();
        if (selected.Count == 0) return;
        control = typeof(VideoFrame).Assembly.GetType("NTRModern.VRAM")?
            .GetField("Control", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as byte[];
        pages = typeof(VideoFrame).Assembly.GetType("NTRModern.VRAM")?
            .GetField("Pages", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as Array;
        Active = true;
        Video.FrameFinished += video =>
        {
            long n = frame(); // Program 的帧回调先递增计数
            if (!Active || !selected.Remove(n)) return;
            try
            {
                Save(video, n);
                if (Preview) CompareRendering(video, n);
            }
            catch (Exception e) { Active = false; GameLogger.Info("DRAW-PROBE", $"snapshot failed {e.Message}"); }
            if (selected.Count == 0) Active = false;
        };
    }

    internal static void Before() => Source.CopyTo(BeforeDraw);
    internal static void After(bool glyph)
    {
        var now = Source;
        for (int i = 0; i < Length; i++)
        {
            int old = BeforeDraw[i], value = now[i];
            if (old == value && Expected[i] == old) continue;
            for (int bits = 15; bits <= 240; bits <<= 4)
            {
                if (((Expected[i] ^ old) & bits) != 0) Mask[i] &= (byte)~bits;
                if (((old ^ value) & bits) == 0) continue;
                if (!glyph) Mask[i] &= (byte)~bits;
                else
                {
                    if ((Mask[i] & bits) == 0) Base[i] = (byte)((Base[i] & ~bits) | (old & bits));
                    Mask[i] |= (byte)bits;
                }
            }
            Expected[i] = (byte)value;
        }
    }

    internal static void Transfer(uint destination, int diff)
    {
        if (!Active) return;
        target = destination;
        result = diff;
        if (Preview) submitted = new(pending);
        Source.CopyTo(Sent);
        for (int i = 0; i < Length; i++)
        {
            if (Sent[i] != Expected[i]) Mask[i] = 0;
            SentMask[i] = Mask[i];
            SentBase[i] = Base[i];
        }
    }

    // 读取与 FrameRenderer.Submit 相同的逐扫描线副本，避免将帧末 VRAM 套到所有行。
    private static void Save(VideoFrame v, long n)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        T Get<T>(string name) => (T)typeof(VideoFrame).GetProperty(name, flags)!.GetValue(v)!;
        var lines = (byte[])typeof(VideoFrame).GetField("LayoutOfLine", flags)!.GetValue(v)!;
        int kb = (v.VRAM.Length + v.Palettes.Length + v.OAM.Length) / 1024;
        int layouts = Get<int>("LayoutCount");
        string dir = Path.Combine(AppContext.BaseDirectory, "bg-probe", Environment.ProcessId.ToString());
        Directory.CreateDirectory(dir);
        using var writer = new BinaryWriter(File.Create(Path.Combine(dir, $"{n:D5}.bin")));
        writer.Write(0x33474244);
        writer.Write(VideoFrame.WordsPerLine);
        writer.Write(kb);
        writer.Write(layouts);
        writer.Write(target);
        writer.Write(result);
        writer.Write(Sent);
        writer.Write(SentMask);
        writer.Write(SentBase);
        writer.Write(MemoryMarshal.AsBytes(v.Lines.AsSpan()));
        writer.Write(lines);
        writer.Write(MemoryMarshal.AsBytes(Get<ushort[]>("Layouts").AsSpan(0, layouts * kb)));
        writer.Write(Get<byte[]>("Copies"), 0, Get<int>("CopyCount") * 1024);
        GameLogger.Info("DRAW-PROBE", $"snapshot f={n} layouts={layouts} dir={dir}");
    }
}
#endif
