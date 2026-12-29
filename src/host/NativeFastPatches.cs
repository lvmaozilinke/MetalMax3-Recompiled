using ARM9Memory = NTRModern.ARM9.Memory;
using ARM9Recomp = LibRecomp.ARM9.Recomp;
using RecompContext = LibRecomp.RecompContext;
using RecompFunc = LibRecomp.RecompFunc;

namespace MetalMax3;

/// <summary>
/// ARM9 热路径 Native C# 加速补丁（默认开启；设置 MM3_DISABLE_FAST_PATCHES=1 可一键关闭回退）。
/// </summary>
internal static class NativeFastPatches
{
    private static RecompFunc? s_memcpyOriginal;
    private static RecompFunc? s_send32Original;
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
        s_send32Original = RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF97FC;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF97FC = CpuSend32;
        Console.Error.WriteLine("[FASTPATCH] installed: FUN_01FF9A60 (VRAM-safe memcpy), FUN_01FF97FC (GXFIFO send32)");
    }

    // ITCM FUN_01FF97FC (r0 = src, r1 = dst, r2 = len): fast path for GXFIFO (0x04000400).
    private static void CpuSend32(RecompContext ctx)
    {
        if (ARM9Recomp.IsUnwinding || ctx.R1 != 0x04000400u || !ARM9Memory.TryFastSendGxFifo(ctx.R0, ctx.R2))
        {
            s_send32Original?.Invoke(ctx);
            return;
        }

        uint end = ctx.R0 + ctx.R2;
        ctx.R12 = end;
        ctx.R0 = end;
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
}
