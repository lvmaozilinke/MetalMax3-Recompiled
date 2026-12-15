using LibRecomp;
using NTRModern;

namespace LibRecomp.Tests;

/// <summary>
/// 针对「从函数中间恢复」机制的最小自测:不依赖 ROM,用合成函数模拟生成器产出的入口分发代码。
/// 这套机制是即时存档恢复 guest 线程的前提(线程保存的 PC 通常是函数中间,而不是函数入口)。
/// </summary>
internal static class Program
{
    private sealed class Sentinel : Exception;

    private static int _failures;

    private static int Main()
    {
        TestMidEntryDispatch();
        TestUnregisteredMidAddressRejected();
        TestPendingResumeClearedAfterUnwind();
        TestFunctionEntryStillWorks();
        TestMachineStateRoundTrip();
        TestContextRoundTrip();
        TestDriverResumeChain();

        Console.WriteLine(_failures == 0 ? "ALL PASS" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>模拟一个函数入口带 ResumeTargets 分发(与 CSharpGenerator.WriteResumeDispatch 产出一致)。</summary>
    private static Functions CreateTable(out uint[] enteredAt)
    {
        var entered = new uint[1];
        var functions = new Functions();

        void Fn1000(RecompContext ctx)
        {
            if (functions.HasPendingResume)
            {
                if (functions.TakePendingResume(0x1004u))
                {
                    entered[0] = 0x1004u;
                    throw new Sentinel();
                }

                if (functions.TakePendingResume(0x1008u))
                {
                    entered[0] = 0x1008u;
                    throw new Sentinel();
                }
            }

            entered[0] = 0x1000u;
            throw new Sentinel();
        }

        functions.Register(
            [(0x1000u, 0x1000u, 0x100u, [(0u, (RecompFunc)Fn1000)])],
            []);
        functions.RegisterResumeTargets([(0x1000u, [0x1004u, 0x1008u])]);

        enteredAt = entered;
        return functions;
    }

    private static void TestMidEntryDispatch()
    {
        var functions = CreateTable(out uint[] enteredAt);
        var ctx = new RecompContext(Processor.ARM9);
        try
        {
            functions.RunFrom(ctx, 0x1008u);
            Fail("RunFrom(0x1008) 没有抛 Sentinel");
        }
        catch (Sentinel)
        {
        }

        Check(enteredAt[0] == 0x1008u, $"期望从 0x1008 续跑,实际 0x{enteredAt[0]:X8}");
    }

    private static void TestUnregisteredMidAddressRejected()
    {
        var functions = CreateTable(out _);
        var ctx = new RecompContext(Processor.ARM9);
        try
        {
            functions.RunFrom(ctx, 0x100Cu);
            Fail("未登记的 0x100C 不应被接受");
        }
        catch (InvalidOperationException)
        {
            Pass();
        }
    }

    private static void TestPendingResumeClearedAfterUnwind()
    {
        var functions = CreateTable(out _);
        var ctx = new RecompContext(Processor.ARM9);
        try
        {
            functions.RunFrom(ctx, 0x1004u);
        }
        catch (Sentinel)
        {
        }

        Check(!functions.HasPendingResume, "续点未被清理,会污染同线程后续调用");
    }

    private static void TestFunctionEntryStillWorks()
    {
        var functions = CreateTable(out uint[] enteredAt);
        var ctx = new RecompContext(Processor.ARM9);
        try
        {
            functions.RunFrom(ctx, 0x1000u);
            Fail("RunFrom(0x1000) 没有抛 Sentinel");
        }
        catch (Sentinel)
        {
        }

        Check(enteredAt[0] == 0x1000u, $"函数入口调用应从头执行,实际 0x{enteredAt[0]:X8}");
    }

    /// <summary>机器状态快照的往返自测:抓取 → 篡改主存 → 还原 → 再抓取,要求逐字节一致。</summary>
    private static void TestMachineStateRoundTrip()
    {
        byte[] baseline = NTRModern.MachineState.Capture();
        Check(baseline.Length > 4 * 1024 * 1024, $"快照太小({baseline.Length} 字节),主存可能没被捕获");

        byte[] mainRam = NTRModern.WanHooks.MainRam;
        const int offset = 0x1000;
        byte original = mainRam[offset];
        mainRam[offset] = (byte)(original ^ 0xA5);

        NTRModern.MachineState.Restore(baseline);
        Check(mainRam[offset] == original, "还原后主存没有回到快照值");

        byte[] again = NTRModern.MachineState.Capture();
        if (!baseline.AsSpan().SequenceEqual(again))
        {
            foreach (string line in DiffChunks(baseline, again).Take(12))
            {
                Console.WriteLine("    " + line);
            }
        }

        Check(baseline.AsSpan().SequenceEqual(again), "还原后再抓取的快照与原快照不一致");
    }

    private static IEnumerable<string> DiffChunks(byte[] a, byte[] b)
    {
        Dictionary<string, byte[]> left = ParseChunks(a);
        Dictionary<string, byte[]> right = ParseChunks(b);
        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out byte[]? other))
            {
                yield return key + ": missing on right";
            }
            else if (!value.AsSpan().SequenceEqual(other))
            {
                yield return $"{key}: {value.Length} vs {other.Length} bytes";
            }
        }

        foreach (string key in right.Keys.Except(left.Keys))
        {
            yield return key + ": missing on left";
        }
    }

    private static Dictionary<string, byte[]> ParseChunks(byte[] data)
    {
        var result = new Dictionary<string, byte[]>();
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream);
        _ = reader.ReadUInt32();
        _ = reader.ReadInt32();
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString();
            int length = reader.ReadInt32();
            result[key] = reader.ReadBytes(length);
        }

        return result;
    }

    /// <summary>CPU 上下文快照往返:寄存器、标志、CPSR 模式、banked R13/R14 都要一致。</summary>
    private static void TestContextRoundTrip()
    {
        var ctx = new RecompContext(Processor.ARM9)
        {
            R0 = 0x11111111u,
            R1 = 0x22222222u,
            R12 = 0x33333333u,
            R13 = 0x02100000u,
            R14 = 0x02000123u,
            N = true,
            Z = true,
            C = true,
            V = true,
            Q = true,
        };
        ctx.WriteCPSR(0x13u | 0x80u, 0b1001); // 切到 Supervisor、关中断
        byte[] snapshot = ctx.Export();

        var restored = new RecompContext(Processor.ARM9);
        restored.Import(snapshot);

        Check(restored.CPSR == ctx.CPSR, $"CPSR 不一致: 0x{restored.CPSR:X8} != 0x{ctx.CPSR:X8}");
        Check(restored.R0 == ctx.R0 && restored.R1 == ctx.R1 && restored.R12 == ctx.R12
              && restored.R13 == ctx.R13 && restored.R14 == ctx.R14, "通用寄存器不一致");
        Check(restored.N == ctx.N && restored.Z == ctx.Z && restored.C == ctx.C
              && restored.V == ctx.V && restored.Q == ctx.Q, "标志位不一致");
    }

    /// <summary>
    /// 驱动模式链式恢复:从 F2 中间进入 → F2 返回(把 R14 指到 F1 中间)→ F1 中间进入 →
    /// F1 返回(指到 F3 入口)→ F3 把 R14 清零结束。验证「无宿主栈」的续跑循环。
    /// </summary>
    private static void TestDriverResumeChain()
    {
        var functions = new Functions();
        var visited = new List<string>();

        void F1(RecompContext ctx)
        {
            if (functions.HasPendingResume && functions.TakePendingResume(0x1004u))
            {
                visited.Add("F1@1004");
                functions.DriverNextPc = 0x3000u;
                return;
            }

            throw new InvalidOperationException("F1 不应从入口执行");
        }

        void F2(RecompContext ctx)
        {
            if (functions.HasPendingResume && functions.TakePendingResume(0x2004u))
            {
                visited.Add("F2@2004");
                functions.DriverNextPc = 0x1004u;
                return;
            }

            throw new InvalidOperationException("F2 不应从入口执行");
        }

        void F3(RecompContext ctx)
        {
            visited.Add("F3");
            functions.DriverNextPc = 0u;
        }

        functions.Register(
            [
                (0x1000u, 0x1000u, 0x100u, [(0u, (RecompFunc)F1)]),
                (0x2000u, 0x2000u, 0x100u, [(0u, (RecompFunc)F2)]),
                (0x3000u, 0x3000u, 0x100u, [(0u, (RecompFunc)F3)]),
            ],
            []);
        functions.RegisterResumeTargets(
        [
            (0x1000u, [0x1004u]),
            (0x2000u, [0x2004u]),
        ]);

        functions.RunDriver(new RecompContext(Processor.ARM9), 0x2004u);
        Check(visited.SequenceEqual(["F2@2004", "F1@1004", "F3"]), "驱动链顺序不对: " + string.Join(" -> ", visited));
    }

    private static void Check(bool condition, string message)
    {
        if (condition)
        {
            Pass();
        }
        else
        {
            Fail(message);
        }
    }

    private static void Pass() => Console.WriteLine("  ok");

    private static void Fail(string message)
    {
        _failures++;
        Console.WriteLine($"  FAIL: {message}");
    }
}
