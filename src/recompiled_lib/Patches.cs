using NTRModern.ARM9;
using LibRecomp;
using LibRecomp.ARM9;

namespace RecompiledFuncs.ARM9;

public static partial class Funcs
{
        public static void FUN_020C2DFC_Impl(RecompContext ctx)
        {
            Recomp.NoteEntry(0x020C2DFCu);
            uint returnAddress = ctx.R14 & ~1u;
            if (Recomp.HasPendingResume)
            {
                if (Recomp.TakePendingResume(0x020C2E26u)) goto L_020C2E26;
                if (Recomp.TakePendingResume(0x020C2E2Eu)) goto L_020C2E2E;
                if (Recomp.TakePendingResume(0x020C2E30u)) goto L_020C2E30;
                if (Recomp.TakePendingResume(0x020C2E4Cu)) goto L_020C2E4C;
                if (Recomp.TakePendingResume(0x020C2E56u)) goto L_020C2E56;
            }
            Scheduler.Cycles += CPUTiming.FetchCycles(0x020C2DE0u, 2, true) + CPUTiming.FetchCycles(0x020C2E00u, 16, true) + CPUTiming.FetchCycles(0x020C2E20u, 3, true);
            Recomp.NoteBlock(ctx, 0x020C2DFCu); if (Scheduler.Cycles >= Scheduler.NextEvent) Recomp.HandleEvents(ctx, 0x020C2DFCu);
            // 020C2DFC: stmdb sp!, {r4, lr}
            {
                uint baseAddress = ctx.R13;
                uint address = baseAddress - 8;
                Memory.Write32(address, ctx.R4);
                Memory.Write32(address + 4, ctx.R14);
                Scheduler.Cycles -= CPUTiming.SequentialSaving(address, 2, true);
                ctx.R13 = baseAddress - 8;
            }
            // 020C2DFE: sub sp, sp, #0x28
            ctx.R13 = ctx.R13 - 0x28u;
            // 020C2E00: movs r1, #0x13
            ctx.R1 = 0x13u;
            // 020C2E02: adds r4, r0, #0x0
            ctx.R4 = ctx.R0;
            // 020C2E04: movs r1, r1, lsl #4
            ctx.R1 = (ctx.R1 << 4);
            // 020C2E06: ldrh r2, [r4, r1]
            ctx.R2 = Loads.Halfword(ctx.R4 + ctx.R1);
            // 020C2E08: subs r0, r1, #0x2
            ctx.R0 = ctx.R1 - 0x2u;
            // 020C2E0A: subs r1, r1, #0x2
            {
                uint rn = ctx.R1;
                uint operand = 0x2u;
                uint result = rn - operand;
                ctx.N = (int)result < 0;
                ctx.Z = result == 0;
                ctx.C = rn >= operand;
                ctx.V = (int)((rn ^ operand) & (rn ^ result)) < 0;
                ctx.R1 = result;
            }
            // 020C2E0C: strh r2, [r4, r0]
            Memory.Write16(ctx.R4 + ctx.R0, (ushort)ctx.R2);
            // 020C2E0E: add r0, sp, #0x14
            ctx.R0 = ctx.R13 + 0x14u;
            // 020C2E10: str r0, [sp]
            Memory.Write32(ctx.R13, ctx.R0);
            // 020C2E12: add r0, sp, #0x10
            ctx.R0 = ctx.R13 + 0x10u;
            // 020C2E14: str r0, [sp, #0x4]
            Memory.Write32(ctx.R13 + 0x4u, ctx.R0);
            // 020C2E16: add r0, sp, #0xc
            ctx.R0 = ctx.R13 + 0xCu;
            // 020C2E18: str r0, [sp, #0x8]
            Memory.Write32(ctx.R13 + 0x8u, ctx.R0);
            // 020C2E1A: ldrh r1, [r4, r1]
            ctx.R1 = Loads.Halfword(ctx.R4 + ctx.R1);
            // 020C2E1C: ldr r0, [pc, #0x3c]
            {
                Scheduler.Cycles += CPUTiming.ReadWordCycles(0x020C2E5Cu);
                ctx.R0 = 0x021A9C84u;
            }
            // 020C2E1E: add r2, sp, #0x1c
            ctx.R2 = ctx.R13 + 0x1Cu;
            // 020C2E20: add r3, sp, #0x18
            ctx.R3 = ctx.R13 + 0x18u;
            // 020C2E22: bl 0x020c2390
            {
                Scheduler.Cycles += CPUTiming.JumpCycles(0x020C2390u, true);
                ctx.R14 = 0x020C2E27u;
                Recomp.PushActiveCall(0x020C2E26u);
                Funcs.FUN_020C2390(ctx);
                Recomp.PopActiveCall();
                if (Recomp.IsUnwinding && !Recomp.TryResumeAt(0x020C2E26u)) return;
            }
        L_020C2E26:
            Scheduler.Cycles += CPUTiming.FetchCycles(0x020C2E20u, 4, true);
            // 020C2E26: ldr r0, [sp, #0x10]
            ctx.R0 = Loads.Word(ctx.R13 + 0x10u);
            // 020C2E28: movs r3, #0x1
            ctx.R3 = 0x1u;
            // 020C2E2A: cmp r0, #0x1
            {
                uint result = ctx.R0 - 0x1u;
                ctx.Z = result == 0;
            }
            // 020C2E2C: beq 0x020c2e30
            if (ctx.Z)
            {
                Scheduler.Cycles += CPUTiming.JumpCycles(0x020C2E30u, true);
                goto L_020C2E30;
            }
        L_020C2E2E:
            Scheduler.Cycles += CPUTiming.FetchCycles(0x020C2E20u, 1, true);
            // 020C2E2E: movs r3, #0x0
            ctx.R3 = 0x0u;
        L_020C2E30:
            Scheduler.Cycles += CPUTiming.FetchCycles(0x020C2E20u, 8, true) + CPUTiming.FetchCycles(0x020C2E40u, 6, true);
            // 020C2E30: movs r1, #0x1
            ctx.R1 = 0x1u;
            // 020C2E32: movs r1, r1, lsl #8
            ctx.R1 = (ctx.R1 << 8);
            // 020C2E34: ldr r2, [r4, r1]
            ctx.R2 = Loads.Word(ctx.R4 + ctx.R1);
            // 020C2E36: ldr r0, [pc, #0x28]
            {
                Scheduler.Cycles += CPUTiming.ReadWordCycles(0x020C2E60u);
                ctx.R0 = 0xFFFFFDFFu;
            }
            // 020C2E38: ands r2, r2, r0
            ctx.R2 = ctx.R2 & ctx.R0;
            // 020C2E3A: movs r0, r3, lsl #31
            ctx.R0 = (ctx.R3 << 31);
            // 020C2E3C: movs r0, r0, lsr #22
            ctx.R0 = (ctx.R0 >> 22);
            // 020C2E3E: orrs r0, r0, r2
            ctx.R0 = ctx.R0 | ctx.R2;
            // 020C2E40: str r0, [r4, r1]
            Memory.Write32(ctx.R4 + ctx.R1, ctx.R0);
            // 020C2E42: adds r0, r4, #0x0
            {
                uint rn = ctx.R4;
                uint operand = 0x0u;
                uint result = rn + operand;
                ctx.N = (int)result < 0;
                ctx.Z = result == 0;
                ctx.C = result < rn;
                ctx.V = (int)((rn ^ result) & (operand ^ result)) < 0;
                ctx.R0 = result;
            }
            // 020C2E44: ldr r2, [r0]
            ctx.R2 = Loads.Word(ctx.R0);
            // 020C2E46: add r1, sp, #0x1c
            ctx.R1 = ctx.R13 + 0x1Cu;
            // 020C2E48: ldr r2, [r2, #0x18]
            ctx.R2 = Loads.Word(ctx.R2 + 0x18u);
            // 020C2E4A: blx r2
            {
                uint target = ctx.R2;
                ctx.R14 = 0x020C2E4Du;
                Scheduler.Cycles += CPUTiming.JumpCycles(target, (target & 1) != 0);
                ctx.R14 = 0x020C2E4Du;
                Recomp.LookupFunc(target)(ctx);
                if (Recomp.IsUnwinding && !Recomp.TryResumeAt(0x020C2E4Cu)) return;
                goto L_020C2E4C;
            }
        L_020C2E4C:
            Scheduler.Cycles += CPUTiming.FetchCycles(0x020C2E40u, 5, true);
            // 020C2E4C: adds r4, r4, #0x44
            ctx.R4 = ctx.R4 + 0x44u;
            // 020C2E4E: ldr r1, [sp, #0xc]
            ctx.R1 = Loads.Word(ctx.R13 + 0xCu);
            // 020C2E50: adds r0, r4, #0x0
            {
                uint rn = ctx.R4;
                uint operand = 0x0u;
                uint result = rn + operand;
                ctx.N = (int)result < 0;
                ctx.Z = result == 0;
                ctx.C = result < rn;
                ctx.V = (int)((rn ^ result) & (operand ^ result)) < 0;
                ctx.R0 = result;
            }
            // 020C2E52: bl 0x02032adc
            {
                Scheduler.Cycles += CPUTiming.JumpCycles(0x02032ADCu, true);
                ctx.R14 = 0x020C2E57u;
                Recomp.PushActiveCall(0x020C2E56u);
                Funcs.FUN_02032ADC(ctx);
                Recomp.PopActiveCall();
                if (Recomp.IsUnwinding && !Recomp.TryResumeAt(0x020C2E56u)) return;
            }
        L_020C2E56:
            Scheduler.Cycles += 1 + CPUTiming.FetchCycles(0x020C2E40u, 2, true);
            // 020C2E56: add sp, sp, #0x28
            ctx.R13 = ctx.R13 + 0x28u;
            // 020C2E58: ldmia sp!, {r4, pc}
            {
                uint baseAddress = ctx.R13;
                uint address = baseAddress;
                ctx.R4 = Memory.Read32(address);
                uint target = Memory.Read32(address + 4);
                Scheduler.Cycles -= CPUTiming.SequentialSaving(address, 2, false);
                ctx.R13 = baseAddress + 8;
                Scheduler.Cycles += CPUTiming.JumpCycles(target, (target & 1) != 0);
                if (Recomp.DriverMode && Recomp.DriverDepth == 0) { Recomp.DriverNextPc = target; ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((target & 1u) << 5), 0xFF); return; }
                if ((target & ~1u) != returnAddress)
                {
                    switch (target & ~1u)
                    {
                        case 0x020C2E30u: goto L_020C2E30;
                        case 0x020C2E4Cu: goto L_020C2E4C;
                    }
                    if ((target & ~1u) - 0x020C2DFEu < 0x66u) throw Recomp.JumpError("FUN_020C2DFC", 0x020C2E58u, target);
                    uint link = ctx.R14;
                    Recomp.IndirectJump(ctx, target);
                    Recomp.TailJump(ctx, link, returnAddress);
                }
                ctx.WriteCPSR((ctx.CPSR & ~0x20u) | ((ctx.R14 & 1u) << 5), 0xFF);
                return;
            }
        }

    public static void static_0_0200AC54_Impl(RecompContext ctx) { }
    public static void static_0_0200AFF4_Impl(RecompContext ctx) { }
    public static void static_0_02080E0C_Impl(RecompContext ctx) { }
    public static void static_0_02102B7C_Impl(RecompContext ctx) { }
}
