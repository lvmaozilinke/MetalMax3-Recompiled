using ARM9Memory = NTRModern.ARM9.Memory;
using ARM9Recomp = LibRecomp.ARM9.Recomp;
using ARM9Scheduler = NTRModern.ARM9.Scheduler;
using ARM9Timing = LibRecomp.ARM9.CPUTiming;
using RecompContext = LibRecomp.RecompContext;
using RecompFunc = LibRecomp.RecompFunc;

namespace MetalMax3;

/// <summary>
/// ARM9 热路径 Native C# 加速补丁（默认开启；设置 MM3_DISABLE_FAST_PATCHES=1 可一键关闭回退）。
/// </summary>
internal static class NativeFastPatches
{
    private static RecompFunc? s_memcpyOriginal;
    private static RecompFunc? s_cpuSend32Original;
    private static RecompFunc? s_restoreIrqOriginal;
    private static RecompFunc? s_disableIrqOriginal;
    private static RecompFunc? s_rangeTest3Original;
    private static bool s_installed;

    public static void Install()
    {
        if (s_installed) return;
        s_installed = true;

        string? disabled = Environment.GetEnvironmentVariable("MM3_DISABLE_FAST_PATCHES");
        if (disabled is "1" || string.Equals(disabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("[FASTPATCH] disabled by MM3_DISABLE_FAST_PATCHES");
            return;
        }

        s_memcpyOriginal = RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF9A60;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF9A60 = MemcpyVramSafe;
        s_cpuSend32Original = RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF97FC;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF97FC = CpuSend32Fast;
        s_restoreIrqOriginal = RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004998;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02004998 = RestoreInterruptsFast;
        s_disableIrqOriginal = RecompiledFuncs.ARM9.Funcs.Patches.FUN_020049B0;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020049B0 = DisableInterruptsFast;
        s_rangeTest3Original = RecompiledFuncs.ARM9.Funcs.Patches.FUN_020322F4;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020322F4 = RangeTest3Fast;
        Console.Error.WriteLine("[FASTPATCH] installed: FUN_01FF9A60 (VRAM-safe memcpy), FUN_01FF97FC (MI_CpuSend32), FUN_02004998/B0 (OS_Restore/DisableInterrupts), FUN_020322F4 (RangeTest3)");
    }

    // ITCM FUN_01FF9A60 (r0 = src, r1 = dst, r2 = len, NitroSDK 参数顺序).
    // 严格遵守 NDS VRAM 禁止 8-bit 写的硬件语义: 所有写入均为 32-bit 或 16-bit (奇首/奇尾采用 Read16 合并 Write16).
    private static void MemcpyVramSafe(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding)
        {
            s_memcpyOriginal?.Invoke(ctx);
            return;
        }

        uint src = ctx.R0;
        uint dst = ctx.R1;
        uint len = ctx.R2;
        uint srcEnd = src + len;
        uint dstEnd = dst + len;

        if (len == 0u)
        {
            ctx.R0 = srcEnd;
            ctx.R1 = dstEnd;
            ctx.R2 = 0;
            return;
        }

        if (ARM9Memory.TryFastCopyMainRam(src, dst, len))
        {
            ctx.R0 = srcEnd;
            ctx.R1 = dstEnd;
            ctx.R2 = 0;
            return;
        }

        // 1. 奇目标首字节: 用 16-bit RMW 合并 dst-1
        if ((dst & 1u) != 0u)
        {
            uint lo = ARM9Memory.Read16(dst - 1u) & 0xFFu;
            uint hi = ARM9Memory.Read8(src);
            ARM9Memory.Write16(dst - 1u, (ushort)(lo | (hi << 8)));
            src += 1u;
            dst += 1u;
            len -= 1u;
        }

        // 2. 两者都 4 字节对齐时走 32-bit 块拷贝
        if (((src | dst) & 3u) == 0u)
        {
            while (len >= 4u)
            {
                ARM9Memory.Write32(dst, ARM9Memory.Read32(src));
                src += 4u;
                dst += 4u;
                len -= 4u;
            }
        }

        // 3. 剩余部分按 16-bit 拷贝 (dst 此时必为偶数)
        if ((src & 1u) == 0u)
        {
            while (len >= 2u)
            {
                ARM9Memory.Write16(dst, ARM9Memory.Read16(src));
                src += 2u;
                dst += 2u;
                len -= 2u;
            }
        }
        else
        {
            while (len >= 2u)
            {
                uint b0 = ARM9Memory.Read8(src);
                uint b1 = ARM9Memory.Read8(src + 1u);
                ARM9Memory.Write16(dst, (ushort)(b0 | (b1 << 8)));
                src += 2u;
                dst += 2u;
                len -= 2u;
            }
        }

        // 4. 奇尾字节: 用 16-bit RMW 保留高字节
        if (len == 1u)
        {
            uint hi = ARM9Memory.Read16(dst) & 0xFF00u;
            uint lo = ARM9Memory.Read8(src);
            ARM9Memory.Write16(dst, (ushort)(hi | lo));
        }

        ctx.R0 = srcEnd;
        ctx.R1 = dstEnd;
        ctx.R2 = 0;
    }

    // ITCM FUN_01FF97FC (MI_CpuSend32: r0 = src, r1 = dst, r2 = byteCount).
    // 语义与 build/recompiled/ARM9/funcs_124.cs 完全一致（含周期累加、事件检查与 CPSR 标志），但消除每字一次的 NoteBlock/CPSR/跳转开销。
    private static void CpuSend32Fast(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding || ARM9Recomp.HasPendingResume)
        {
            s_cpuSend32Original?.Invoke(ctx);
            return;
        }

        ARM9Scheduler.Cycles += 1;
        if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
        {
            ARM9Recomp.HandleEvents(ctx, 0x01FF97FCu);
            if (ARM9Recomp.IsUnwinding)
            {
                return;
            }
        }

        uint src = ctx.R0;
        uint dst = ctx.R1;
        uint end = src + ctx.R2;
        uint lastVal = ctx.R2;
        ctx.R12 = end;
        bool isGxfifo = dst == 0x04000400u;

        while ((int)src < (int)end)
        {
            if (isGxfifo && ARM9Memory.FastTiming && (src & 3u) == 0u)
            {
                uint remBytes = end - src;
                int remWords = (int)(remBytes >> 2);
                long availCycles = ARM9Scheduler.NextEvent - ARM9Scheduler.Cycles - 4;
                int budgetWords = availCycles > 0 ? (int)Math.Min(remWords, availCycles / 8) : 0;
                if (budgetWords >= 2 && ARM9Memory.TryGetMainRamReadOnlySpan(src, budgetWords, out var span))
                {
                    NTRModern.GeometryEngine.WriteGXFIFOBatch(span);
                    lastVal = span[^1];
                    src += (uint)(budgetWords * 4);
                    ARM9Scheduler.Cycles += budgetWords * 8L;
                    continue;
                }
            }

            ARM9Scheduler.Cycles += 4;
            if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
            {
                ctx.R0 = src;
                ctx.R2 = lastVal;
                ctx.R12 = end;
                ARM9Recomp.HandleEvents(ctx, 0x01FF9800u);
                if (ARM9Recomp.IsUnwinding)
                {
                    return;
                }

                src = ctx.R0;
                dst = ctx.R1;
                end = ctx.R12;
                isGxfifo = dst == 0x04000400u;
                if ((int)src >= (int)end)
                {
                    break;
                }
            }

            lastVal = ARM9Memory.Read32(src);
            src += 4u;
            if (isGxfifo)
            {
                NTRModern.GeometryEngine.WriteGXFIFO(lastVal);
            }
            else
            {
                ARM9Memory.Write32(dst, lastVal);
            }
            ARM9Scheduler.Cycles += 3;
        }

        ARM9Scheduler.Cycles += 4;
        if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
        {
            ctx.R0 = src;
            ctx.R2 = lastVal;
            ctx.R12 = end;
            ARM9Recomp.HandleEvents(ctx, 0x01FF9800u);
            if (ARM9Recomp.IsUnwinding)
            {
                return;
            }

            src = ctx.R0;
            end = ctx.R12;
        }

        ctx.R0 = src;
        ctx.R2 = lastVal;
        ctx.R12 = end;
        uint result = src - end;
        ctx.N = (int)result < 0;
        ctx.Z = result == 0;
        ctx.C = src >= end;
        ctx.V = (int)((src ^ end) & (src ^ result)) < 0;

        ARM9Scheduler.Cycles += 1 + ARM9Timing.JumpCycles(ctx.R14, (ctx.R14 & 1u) != 0);
        ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R14 & 1u) << 5), 0xFF);
    }

    private static void RestoreInterruptsFast(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding || ARM9Recomp.HasPendingResume)
        {
            s_restoreIrqOriginal?.Invoke(ctx);
            return;
        }

        uint cpsr = ctx.CPSR;
        ctx.R1 = cpsr;
        uint nextCpsr = (cpsr & ~0x80u) | ctx.R0;
        ctx.R2 = nextCpsr;
        ctx.WriteCPSR(nextCpsr, 0b0001);
        ctx.R0 = cpsr & 0x80u;
        ARM9Scheduler.Cycles += 10 + ARM9Timing.JumpCycles(ctx.R14, (ctx.R14 & 1u) != 0);
        ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R14 & 1u) << 5), 0xFF);
        if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
        {
            ARM9Recomp.HandleEvents(ctx, 0x020049ACu);
        }
    }

    private static void DisableInterruptsFast(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding || ARM9Recomp.HasPendingResume)
        {
            s_disableIrqOriginal?.Invoke(ctx);
            return;
        }

        uint cpsr = ctx.CPSR;
        uint nextCpsr = cpsr | 0xC0u;
        ctx.R1 = nextCpsr;
        ctx.WriteCPSR(nextCpsr, 0b0001);
        ctx.R0 = cpsr & 0xC0u;
        ARM9Scheduler.Cycles += 9 + ARM9Timing.JumpCycles(ctx.R14, (ctx.R14 & 1u) != 0);
        ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R14 & 1u) << 5), 0xFF);
        if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
        {
            ARM9Recomp.HandleEvents(ctx, 0x020049C0u);
        }
    }

    // FUN_020322F4: signed 3-value range test (sorts r1, r2, r3 ascending; returns 1 if r0 < min || r0 > max, else 0).
    // Dominant ARM9 hotspot in 3D town/room culling (accounted for 6–10 of the top 20 slowest frames in F9 reports).
    private static void RangeTest3Fast(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding || ARM9Recomp.HasPendingResume)
        {
            s_rangeTest3Original?.Invoke(ctx);
            return;
        }

        int x = (int)ctx.R0;
        int a = (int)ctx.R1;
        int b = (int)ctx.R2;
        int c = (int)ctx.R3;
        if (b < a) (a, b) = (b, a);
        if (c < a) (a, c) = (c, a);
        if (c < b) (b, c) = (c, b);

        ctx.R12 = (uint)x;
        ctx.R1 = (uint)a;
        ctx.R2 = (uint)b;
        ctx.R3 = (uint)c;
        ctx.R0 = (x < a || x > c) ? 1u : 0u;
        ARM9Scheduler.Cycles += 20;
        ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R14 & 1u) << 5), 0xFF);
        if (ARM9Scheduler.Cycles >= ARM9Scheduler.NextEvent)
        {
            ARM9Recomp.HandleEvents(ctx, 0x020322F4u);
        }
    }
}
