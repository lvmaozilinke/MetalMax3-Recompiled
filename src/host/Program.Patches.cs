#if MM3_ANDROID
using System.Runtime.InteropServices;
using LibRecomp;
using NTRModern;
using MetalMax3.Experimental;
using MetalMax3.Experimental.BattleDebug;

namespace MetalMax3;

/// <summary>
/// Platform-neutral half of the host: the game-specific recompiled-code hooks.
/// <para>
/// This lives in its own partial-class file so the Android host can compile it as well
/// (see docs/ANDROID_PORT_PLAN.md §6.3). It must never reference SDL or any desktop-only API.
/// </para>
/// </summary>
internal static unsafe partial class Program
{
    private static bool s_inBattle;
    private static bool s_suppressBattleHud;

    /// <summary>战斗场景开场函数 <c>FUN_02095720</c> 的代码范围(0x02095720..0x02097110,长度 0x19F0)。</summary>
    private const uint BattleSceneStart = 0x02095720u;
    private const uint BattleSceneEnd = 0x02097110u;

    private static bool IsInBattle() => Volatile.Read(ref s_inBattle) && !Volatile.Read(ref s_suppressBattleHud);

    /// <summary>Public-to-assembly view of <see cref="IsInBattle"/> for the Android host (same assembly on desktop).</summary>
    internal static bool IsInBattleNow => IsInBattle();

    /// <summary>
    /// Registers the recompiled function tables. The desktop host does this inline in <c>Main</c>; keeping it here
    /// lets both hosts share one definition (plan §6.3).
    /// </summary>
    internal static void RegisterRecompiledSections()
    {
        LibRecomp.ARM9.Recomp.RegisterSections(
            RecompiledFuncs.ARM9.Funcs.Sections, RecompiledFuncs.ARM9.Funcs.OverlaySections);
        LibRecomp.ARM7.Recomp.RegisterSections(
            RecompiledFuncs.ARM7.Funcs.Sections, RecompiledFuncs.ARM7.Funcs.OverlaySections);
        // 即时存档:恢复 guest 线程时保存的是函数中间 PC,需要登记到可恢复点(幂等;
        // 与桌面端 Program.Start 中的登记一致,否则 Android 读档时找不到续点)。
        LibRecomp.ARM9.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM9.Funcs.ResumeTargets);
        LibRecomp.ARM7.Recomp.RegisterResumeTargets(RecompiledFuncs.ARM7.Funcs.ResumeTargets);
    }

    internal static void InstallCleanPatches()
    {

        // 8dir / 菜单补丁在语言 ROM 上依赖 PC 相对字面量池，安卓端同样需要补写。
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_0200ABE2 = ctx =>
        {
            NTRModern.ARM9.Memory.Write32(0x0200AF60u, 0x020C2A58u);
            NTRModern.ARM9.Memory.Write32(0x0200AF64u, 0x00001D40u);
            RecompiledFuncs.ARM9.Funcs.Original.FUN_0200ABE2(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02080DE0 = ctx =>
        {
            NTRModern.ARM9.Memory.Write32(0x020F9218u, 0x020FA7E8u);
            NTRModern.ARM9.Memory.Write32(0x020F921Cu, 0x021A1B8Cu);
            RecompiledFuncs.ARM9.Funcs.FUN_02080DE0_Impl(ctx);
        };

        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020036F8 =
            ctx => LibRecomp.ARM9.Recomp.SaveContext(ctx, RecompiledFuncs.ARM9.Funcs.Original.FUN_020036F8);
        RecompiledFuncs.ARM7.Funcs.Patches.FUN_037FCC18 =
            ctx => LibRecomp.ARM7.Recomp.SaveContext(ctx, RecompiledFuncs.ARM7.Funcs.Original.FUN_037FCC18);

        // ARM7 0x037F819A..0x037F81AC 原为简单的半字填充循环，但 xmap 将其拆成 static_1_037F819A 与
        // FUN_037F81A4 互递归且后接 TailJump（非合法尾调用），在 Android 4MB 栈下易触发 OOM/栈溢出。
        // 原地改写为迭代循环并保持周期、事件与标志位语义完全一致。
        RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F81A4 = ctx =>
        {
            if (LibRecomp.ARM7.Recomp.HasPendingResume)
            {
                RecompiledFuncs.ARM7.Funcs.Original.FUN_037F81A4(ctx);
                return;
            }

            while (true)
            {
                NTRModern.ARM7.Scheduler.Cycles += 12;
                if (NTRModern.ARM7.Scheduler.Cycles >= NTRModern.ARM7.Scheduler.NextEvent)
                {
                    LibRecomp.ARM7.Recomp.HandleEvents(ctx, 0x037F81A4u);
                }

                ctx.R4 = NTRModern.ARM7.Memory.Read8(ctx.R2 - 0xB0u);
                {
                    uint rn = ctx.R3;
                    uint operand = ctx.R4;
                    uint result = rn - operand;
                    ctx.N = (int)result < 0;
                    ctx.Z = result == 0;
                    ctx.C = rn >= operand;
                    ctx.V = (int)((rn ^ operand) & (rn ^ result)) < 0;
                }

                if (ctx.Z || ctx.N != ctx.V)
                {
                    break;
                }

                NTRModern.ARM7.Scheduler.Cycles += 14; // bgt(4) + static_1_037F819A(10)
                if (NTRModern.ARM7.Scheduler.Cycles >= NTRModern.ARM7.Scheduler.NextEvent)
                {
                    LibRecomp.ARM7.Recomp.HandleEvents(ctx, 0x037F819Au);
                }

                ctx.R4 = (ctx.R2 + (ctx.R3 << 1)) - 0xE6u;
                NTRModern.ARM7.Memory.Write16(ctx.R4, (ushort)ctx.R0);
                {
                    uint rn = ctx.R3;
                    uint result = rn - 1u;
                    ctx.N = (int)result < 0;
                    ctx.Z = result == 0;
                    ctx.C = rn >= 1u;
                    ctx.V = (int)((rn ^ 1u) & (rn ^ result)) < 0;
                    ctx.R3 = result;
                }
            }

            RecompiledFuncs.ARM7.Funcs.Original.static_1_037F81AE(ctx);
        };

        RecompiledFuncs.ARM7.Funcs.Patches.static_1_037F819A = ctx =>
        {
            NTRModern.ARM7.Scheduler.Cycles += 10;
            if (NTRModern.ARM7.Scheduler.Cycles >= NTRModern.ARM7.Scheduler.NextEvent)
            {
                LibRecomp.ARM7.Recomp.HandleEvents(ctx, 0x037F819Au);
            }

            ctx.R4 = (ctx.R2 + (ctx.R3 << 1)) - 0xE6u;
            NTRModern.ARM7.Memory.Write16(ctx.R4, (ushort)ctx.R0);
            {
                uint rn = ctx.R3;
                uint result = rn - 1u;
                ctx.N = (int)result < 0;
                ctx.Z = result == 0;
                ctx.C = rn >= 1u;
                ctx.V = (int)((rn ^ 1u) & (rn ^ result)) < 0;
                ctx.R3 = result;
            }

            RecompiledFuncs.ARM7.Funcs.Patches.FUN_037F81A4(ctx);
        };

        // ITCM __fill_mem (r0 = dst, r1 = byteVal, r2 = len)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF997C = ctx =>
        {
            uint dst = ctx.R0;
            byte val = (byte)(ctx.R1 & 0xFFu);
            uint len = ctx.R2;
            uint end = dst + len;
            while (len > 0 && (dst & 3u) != 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, val);
                len--;
            }
            if (len >= 4)
            {
                uint word = val * 0x01010101u;
                while (len >= 4)
                {
                    NTRModern.ARM9.Memory.Write32(dst, word);
                    dst += 4;
                    len -= 4;
                }
            }
            while (len > 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, val);
                len--;
            }
            ctx.R0 = end;
            ctx.R2 = 0;
        };

        // ITCM __copy_mem (r0 = src, r1 = dst, r2 = len) - NitroSDK argument order
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF9B90 = ctx =>
        {
            uint src = ctx.R0;
            uint dst = ctx.R1;
            uint len = ctx.R2;
            uint srcEnd = src + len;
            uint dstEnd = dst + len;
            if (((src | dst) & 3u) == 0)
            {
                while (len >= 4)
                {
                    NTRModern.ARM9.Memory.Write32(dst, NTRModern.ARM9.Memory.Read32(src));
                    src += 4;
                    dst += 4;
                    len -= 4;
                }
            }
            while (len > 0)
            {
                NTRModern.ARM9.Memory.Write8(dst++, NTRModern.ARM9.Memory.Read8(src++));
                len--;
            }
            ctx.R0 = srcEnd;
            ctx.R1 = dstEnd;
            ctx.R2 = 0;
        };

        // ITCM MI_SendGXCommand (r0 = src, r1 = dst, r2 = byteLen): batch MainMemory -> GXFIFO transfers
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_01FF97FC = ctx =>
        {
            if (LibRecomp.ARM9.Recomp.HasPendingResume)
            {
                RecompiledFuncs.ARM9.Funcs.Original.FUN_01FF97FC(ctx);
                return;
            }

            uint src = ctx.R0;
            uint dst = ctx.R1;
            uint end = src + ctx.R2;
            if (dst >= 0x04000400u && dst < 0x04000440u
                && (dst & 3u) == 0 && (src & 3u) == 0 && (end & 3u) == 0
                && (int)src < (int)end
                && src >= 0x02000000u && end <= 0x02400000u)
            {
                int words = (int)((end - src) >> 2);
                uint lastWord = GeometryEngine.WriteGXFIFOFromMainMemory(src, words);
                ctx.R0 = end;
                ctx.R12 = end;
                ctx.R2 = lastWord;
                ctx.N = false;
                ctx.Z = true;
                ctx.C = true;
                ctx.V = false;
                NTRModern.ARM9.Scheduler.Cycles += 1L + ((long)words * 11L) + 5L;
                if (NTRModern.ARM9.Scheduler.Cycles >= NTRModern.ARM9.Scheduler.NextEvent)
                {
                    LibRecomp.ARM9.Recomp.HandleEvents(ctx, 0x01FF9800u);
                }
                return;
            }

            RecompiledFuncs.ARM9.Funcs.Original.FUN_01FF97FC(ctx);
        };

        // Dynamic ARM9 overlay loading on FS_StartOverlay (FUN_02007110)
        static void DsProtectPass(RecompContext ctx)
        {
            uint callback = ctx.R0;
            uint passArg = ctx.R2;
            if (callback != 0)
            {
                uint savedLr = ctx.R14;
                ctx.R0 = passArg;
                LibRecomp.ARM9.Recomp.LookupFunc(callback)(ctx);
                if (LibRecomp.ARM9.Recomp.IsUnwinding) return;
                ctx.R14 = savedLr;
            }
            else
            {
                ctx.R0 = 0;
            }
        }

        var origStartOverlay = RecompiledFuncs.ARM9.Funcs.Original.FUN_02007110;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02007110 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                uint ovId = NTRModern.ARM9.Memory.Read32(ctx.R0);
                uint ram = NTRModern.ARM9.Memory.Read32(ctx.R0 + 4u);
                uint size = NTRModern.ARM9.Memory.Read32(ctx.R0 + 8u);
#if !MM3_ANDROID
                // Desktop keeps its frame counter on the host; the Android host has its own telemetry path.
                Console.Error.WriteLine($"OVLOAD frame={Interlocked.Read(ref s_frames)} id={ovId} ram=0x{ram:X8} size=0x{size:X}");
                Volatile.Write(ref s_lastOvLoadInFrame, (int)ovId);
#endif
                LibRecomp.ARM9.Recomp.LoadOverlayById(ovId);
                if (ovId == 0)
                {
                    foreach (uint addr in (uint[])[0x02280828u, 0x02280864u, 0x022808A0u, 0x022808DCu, 0x02280918u, 0x02280954u])
                    {
                        LibRecomp.ARM9.Recomp.RegisterOverlayFunc(addr, DsProtectPass);
                    }
                }
            }
            origStartOverlay(ctx);
        };

        // ov0 C++ static initializer wrappers (12B stubs: r0 = table, tail-jump to OV0_FUN_02280FD0)
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02280990 = ctx =>
        {
            ctx.R0 = 0x0228099Cu;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02280F38 = ctx =>
        {
            ctx.R0 = 0x02280F44u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281238 = ctx =>
        {
            ctx.R0 = 0x02281244u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281A48 = ctx =>
        {
            ctx.R0 = 0x02281A54u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };
        RecompiledFuncs.ARM9.Funcs.Patches.OV0_FUN_02281F08 = ctx =>
        {
            ctx.R0 = 0x02281F14u;
            RecompiledFuncs.ARM9.Funcs.OV0_FUN_02280FD0(ctx);
        };

        // Script/event record size calculator (halfword jump table at 0x02030C98..0x02030CE4)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02030C80 = ctx =>
        {
            uint r2 = NTRModern.ARM9.Memory.Read32(ctx.R0 + 0x10u);
            uint r0 = 0x14u;
            uint tag = (r2 << 1) >> 29;
            if (tag <= 6u)
            {
                uint low20 = (r2 << 12) >> 12;
                r0 = tag switch
                {
                    0u or 1u or 2u => r0,
                    3u => low20 * r0 + r0,
                    4u => low20 * 0xCu + r0,
                    5u => r0 + 0xCu,
                    6u => r0 + 0x20u,
                    _ => r0,
                };
            }
            ctx.R0 = r0;
        };

        // 2D AABB bounding-box calculator (halfword jump table at 0x020313EC..0x020315C0)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020313C8 = ctx =>
        {
            uint shape = ctx.R0;
            uint outRect = ctx.R1;
            uint r3 = NTRModern.ARM9.Memory.Read32(shape + 0x10u);
            uint tag = (r3 << 1) >> 29;
            switch (tag)
            {
                case 2u:
                {
                    uint x = NTRModern.ARM9.Memory.Read32(shape + 4u);
                    uint ext = (r3 << 12) >> 12;
                    uint z = NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    NTRModern.ARM9.Memory.Write32(outRect, x - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, x + ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, z - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, z + ext);
                    ctx.R0 = 1u;
                    return;
                }
                case 3u:
                {
                    uint p = shape + 0x14u;
                    uint cx = NTRModern.ARM9.Memory.Read32(p);
                    uint dx = NTRModern.ARM9.Memory.Read32(p + 0xCu);
                    uint cz = NTRModern.ARM9.Memory.Read32(p + 8u);
                    uint dz = NTRModern.ARM9.Memory.Read32(p + 0x10u);
                    NTRModern.ARM9.Memory.Write32(outRect, cx - dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, cx + dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, cz - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, cz + dz);
                    uint count = (NTRModern.ARM9.Memory.Read32(shape + 0x10u) << 12) >> 12;
                    for (uint idx = 1u; idx < count; idx++)
                    {
                        p += 0x14u;
                        cx = NTRModern.ARM9.Memory.Read32(p);
                        dx = NTRModern.ARM9.Memory.Read32(p + 0xCu);
                        cz = NTRModern.ARM9.Memory.Read32(p + 8u);
                        dz = NTRModern.ARM9.Memory.Read32(p + 0x10u);
                        int minX = (int)NTRModern.ARM9.Memory.Read32(outRect);
                        int candMinX = (int)(cx - dx);
                        if (minX >= candMinX) minX = candMinX;
                        NTRModern.ARM9.Memory.Write32(outRect, (uint)minX);

                        int maxX = (int)NTRModern.ARM9.Memory.Read32(outRect + 4u);
                        int candMaxX = (int)(cx + dx);
                        if (maxX <= candMaxX) maxX = candMaxX;
                        NTRModern.ARM9.Memory.Write32(outRect + 4u, (uint)maxX);

                        int minZ = (int)NTRModern.ARM9.Memory.Read32(outRect + 8u);
                        int candMinZ = (int)(cz - dz);
                        if (minZ >= candMinZ) minZ = candMinZ;
                        NTRModern.ARM9.Memory.Write32(outRect + 8u, (uint)minZ);

                        int maxZ = (int)NTRModern.ARM9.Memory.Read32(outRect + 0xCu);
                        int candMaxZ = (int)(cz + dz);
                        if (maxZ <= candMaxZ) maxZ = candMaxZ;
                        NTRModern.ARM9.Memory.Write32(outRect + 0xCu, (uint)maxZ);
                    }
                    ctx.R0 = 1u;
                    return;
                }
                case 5u:
                {
                    int ip = (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u);
                    uint x = NTRModern.ARM9.Memory.Read32(shape + 4u);
                    uint ext = NTRModern.ARM9.Memory.Read32(shape + 0x14u);
                    uint z = NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    uint dz = ext;
                    if (ip != 0)
                    {
                        int g = (int)NTRModern.ARM9.Memory.Read32(0x020FB0A0u);
                        dz = g <= ip ? (uint)ip : (uint)g;
                    }
                    NTRModern.ARM9.Memory.Write32(outRect, x - ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, x + ext);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, z - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, z + dz);
                    ctx.R0 = 1u;
                    return;
                }
                case 6u:
                {
                    uint cx = NTRModern.ARM9.Memory.Read32(shape + 4u) + NTRModern.ARM9.Memory.Read32(shape + 0x14u);
                    uint cz = NTRModern.ARM9.Memory.Read32(shape + 0xCu) + NTRModern.ARM9.Memory.Read32(shape + 0x1Cu);
                    uint dx = NTRModern.ARM9.Memory.Read32(shape + 0x20u);
                    uint dz = NTRModern.ARM9.Memory.Read32(shape + 0x28u);
                    NTRModern.ARM9.Memory.Write32(outRect, cx - dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 4u, cx + dx);
                    NTRModern.ARM9.Memory.Write32(outRect + 8u, cz - dz);
                    NTRModern.ARM9.Memory.Write32(outRect + 0xCu, cz + dz);
                    ctx.R0 = 1u;
                    return;
                }
                default:
                    ctx.R0 = 0u;
                    return;
            }
        };

        // 3D point-in-shape collision test (halfword jump table at 0x02030D64..0x0203105C)
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02030D38 = ctx =>
        {
            uint shape = ctx.R0;
            uint pos = ctx.R1;
            uint heightPtr = ctx.R2;
            uint r4 = NTRModern.ARM9.Memory.Read32(shape + 0x10u);
            uint tag = (r4 << 1) >> 29;
            switch (tag)
            {
                case 2u:
                {
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int sy = (int)NTRModern.ARM9.Memory.Read32(shape + 8u);
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int dy = py - sy;
                    if (dy < 0) dy = -dy;
                    if (dy >= h) { ctx.R0 = 0u; return; }

                    int rad = (int)((r4 << 12) >> 12);
                    long dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) - (int)NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    long dx = (int)NTRModern.ARM9.Memory.Read32(pos) - (int)NTRModern.ARM9.Memory.Read32(shape + 4u);
                    int distSq = (int)(((dx * dx + 0x800L) >> 12) + ((dz * dz + 0x800L) >> 12));
                    int radSq = (int)(((long)rad * rad + 0x800L) >> 12);
                    ctx.R0 = distSq < radSq ? 1u : 0u;
                    return;
                }
                case 3u:
                {
                    uint count = (r4 << 12) >> 12;
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int px = (int)NTRModern.ARM9.Memory.Read32(pos);
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int pz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u);
                    uint p = shape + 0x14u;
                    for (uint i = 0; i < count; i++, p += 0x14u)
                    {
                        int dy = py - (int)NTRModern.ARM9.Memory.Read32(p + 4u);
                        if (dy < 0) dy = -dy;
                        if (dy >= h) continue;
                        int dx = px - (int)NTRModern.ARM9.Memory.Read32(p);
                        if (dx < 0) dx = -dx;
                        if (dx >= (int)NTRModern.ARM9.Memory.Read32(p + 0xCu)) continue;
                        int dz = pz - (int)NTRModern.ARM9.Memory.Read32(p + 8u);
                        if (dz < 0) dz = -dz;
                        if (dz < (int)NTRModern.ARM9.Memory.Read32(p + 0x10u)) { ctx.R0 = 1u; return; }
                    }
                    ctx.R0 = 0u;
                    return;
                }
                case 5u:
                {
                    int r3 = (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u);
                    int h = (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    int sy = (int)NTRModern.ARM9.Memory.Read32(shape + 8u);
                    int py = (int)NTRModern.ARM9.Memory.Read32(pos + 4u);
                    int top = (int)NTRModern.ARM9.Memory.Read32(shape + 0x1Cu);
                    if (sy - h >= py || sy + top + h <= py) { ctx.R0 = 0u; return; }

                    int dx = (int)NTRModern.ARM9.Memory.Read32(pos) - (int)NTRModern.ARM9.Memory.Read32(shape + 4u);
                    if (dx < 0) dx = -dx;
                    if (dx >= (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u)) { ctx.R0 = 0u; return; }

                    int dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) - (int)NTRModern.ARM9.Memory.Read32(shape + 0xCu);
                    if (dz < 0) dz = -dz;
                    int lim = r3 == 0 ? (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u) : (r3 < 0x4CD ? 0x4CD : r3);
                    ctx.R0 = (dz >= 0 && dz < lim) ? 1u : 0u;
                    return;
                }
                case 6u:
                {
                    int dx = (int)NTRModern.ARM9.Memory.Read32(pos) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 4u) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x14u));
                    if (dx < 0) dx = -dx;
                    if (dx >= (int)NTRModern.ARM9.Memory.Read32(shape + 0x20u)) { ctx.R0 = 0u; return; }

                    int dy = (int)NTRModern.ARM9.Memory.Read32(pos + 4u) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 8u) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x18u));
                    if (dy < 0) dy = -dy;
                    int ey = (int)NTRModern.ARM9.Memory.Read32(shape + 0x24u) + (int)NTRModern.ARM9.Memory.Read32(heightPtr);
                    if (dy >= ey) { ctx.R0 = 0u; return; }

                    int dz = (int)NTRModern.ARM9.Memory.Read32(pos + 8u) -
                             ((int)NTRModern.ARM9.Memory.Read32(shape + 0xCu) + (int)NTRModern.ARM9.Memory.Read32(shape + 0x1Cu));
                    if (dz < 0) dz = -dz;
                    ctx.R0 = dz < (int)NTRModern.ARM9.Memory.Read32(shape + 0x28u) ? 1u : 0u;
                    return;
                }
                default:
                    ctx.R0 = 0u;
                    return;
            }
        };

        // ★ 已删除 FUN_020272A4(大世界/城镇相机透视)上的"清位"hook:
        // 战斗背景的相机在战斗中也会走这条路径,同样会在战斗期间把战斗标记清掉。

        // Camera perspective setup (FUN_02027280): battle detection + optional 16:9 battle zoom
        var origCameraPersp = RecompiledFuncs.ARM9.Funcs.Original.FUN_02027280;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02027280 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding)
            {
                // ★ 战斗镜头置位:战斗场景主函数 FUN_02095720 内部会调用本相机透视函数
                // (已知的战斗镜头调用点返回地址 0x020958C1,位于 FUN_02095720 体内)。
                // 这里同时保留"返回地址落在战斗场景函数区间内"的判定,覆盖换镜头/切目标/演出等其它调用点。
                uint caller = ctx.R14 & ~1u;
                bool fromBattleScene = ctx.R14 == 0x020958C1u ||
                                       (caller >= BattleSceneStart && caller < BattleSceneEnd);
                if (fromBattleScene)
                {
                    Volatile.Write(ref s_inBattle, true);
#if !MM3_ANDROID
                    // Camera-distance tweak is a desktop settings feature (HostSettings); Android has no
                    // equivalent yet, so the vanilla values are used there.
                    if (ctx.R14 == 0x020958C1u && _settings.MarginWidth > 0 && _settings.BattleCameraZoom > 0)
                    {
                        double zoom = _settings.GetBattleCameraZoom();
                        double sinVal = (int)ctx.R1 / 4096.0;
                        if (sinVal > 0.05 && sinVal < 0.99)
                        {
                            double newSin = Math.Clamp(sinVal / zoom, 0.04, 0.98);
                            double newCos = Math.Sqrt(1.0 - newSin * newSin);
                            ctx.R1 = (uint)Math.Round(newSin * 4096.0);
                            ctx.R2 = (uint)Math.Round(newCos * 4096.0);
                        }
                    }
#endif
                }
                else if (ctx.R14 is 0x02039E43u or 0x02039F0Bu or 0x020455B9u)
                {
                    Volatile.Write(ref s_inBattle, false);
                }
            }
            origCameraPersp(ctx);
        };

        var origDropShelfUi = RecompiledFuncs.ARM9.Funcs.Original.FUN_020856F8;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020856F8 = ctx =>
        {
            Volatile.Write(ref s_suppressBattleHud, true);
            try { origDropShelfUi(ctx); }
            finally { Volatile.Write(ref s_suppressBattleHud, false); }
        };

        // 战斗状态机调度器 (FUN_02092A80): 进入战斗时置位锁存(无超时)。
        var origBattleMachine = RecompiledFuncs.ARM9.Funcs.Original.FUN_02092A80;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02092A80 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && !Volatile.Read(ref s_inBattle))
            {
                Volatile.Write(ref s_inBattle, true);
                Console.Error.WriteLine("[BATTLE] enter via FUN_02092A80");
            }
            // 战斗调试诊断:定期转储战斗对象表,核对槽位布局与敌人 HP。
            BattleDebugOptions.TickBattleDump();
            origBattleMachine(ctx);
        };

        // 战斗开场/场景建立 (FUN_02095720): 仅在入口置位,绝不在返回时清位。
        var origBattleScene = RecompiledFuncs.ARM9.Funcs.Original.FUN_02095720;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_02095720 = ctx =>
        {
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && !Volatile.Read(ref s_inBattle))
            {
                Volatile.Write(ref s_inBattle, true);
                Console.Error.WriteLine("[BATTLE] enter via FUN_02095720");
            }
            origBattleScene(ctx);
        };

        // 战斗退场清理 (FUN_020955B4, 由 FUN_02092A80 退场态调用): 战斗彻底结束时立刻清位,无需推摇杆。
        var origBattleCleanup = RecompiledFuncs.ARM9.Funcs.Original.FUN_020955B4;
        RecompiledFuncs.ARM9.Funcs.Patches.FUN_020955B4 = ctx =>
        {
            origBattleCleanup(ctx);
            if (!LibRecomp.ARM9.Recomp.IsUnwinding && Volatile.Read(ref s_inBattle))
            {
                Volatile.Write(ref s_inBattle, false);
                VehiclePassengerCombat.ResetTransfers();
                Console.Error.WriteLine("[BATTLE] exit via FUN_020955B4");
            }
        };

        // 大世界 ARM9 热路径原生化(纯性能补丁,语义等价)。桌面与 Android 共用同一实现;
        // MM3_DISABLE_FAST_PATCHES=1 可一键回退到原版重编译函数做 A/B 对比。
        NativeFastPatches.Install();

#if !MM3_ANDROID
        // 功能3:遇敌率优化开关(默认关闭)。具体 ARM9 遇敌曲线补丁见 ApplyEncounterRateOpt 注释;
        // 该开关依赖桌面 HostSettings(Settings.cs),Android 侧尚未接入。
        ApplyEncounterRateOpt(_settings.EncounterRateOpt);
#endif
    }
}

#endif
