using LibRecomp;
using LibRecomp.ARM9;
using NTRModern.ARM9;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.NativeGame;

/// <summary>原版「是／否」选择框，B 取消与选择「否」返回同一结果。</summary>
internal static class NativeConfirmation
{
    private static bool s_readingQuestion;
    private static int s_questionOffset;
    private static readonly ushort[] Question = [0x8981, 0x593E, 0x5CE9, 0x5CEA, 0x4ED8, 0x4ED9, 0x5132, 0x000A, 0x0024, 0x0057, 0x0057, 0];

    private static readonly uint QuestionMessageId = NTRModern.NativeMessage.Register(3, Question.AsSpan(0, Question.Length - 1));

    internal static void Install()
    {
        var resolve = F.Patches.FUN_020624A8;
        F.Patches.FUN_020624A8 = ctx =>
        {
            if (s_readingQuestion && ctx.R14 == 0x0203C169u)
                ctx.R0 = 0x7F100003u;
            else
                resolve(ctx);
        };
        var read = F.Patches.FUN_0206F4FC;
        F.Patches.FUN_0206F4FC = ctx =>
        {
            if (!s_readingQuestion || (ctx.R14 != 0x0206FCC7u && ctx.R14 != 0x0206FE05u))
            {
                read(ctx);
                return;
            }
            int count = Math.Min((int)ctx.R2 - 1, Question.Length - 1 - s_questionOffset);
            for (int index = 0; index < count; index++)
                Memory.Poke<ushort>(ctx.R1 + (uint)index * 2) = Question[s_questionOffset++];
            Memory.Poke<ushort>(ctx.R1 + (uint)count * 2) = 0;
            ctx.R0 = count > 0 ? 1u : 0u;
        };
    }

    internal static bool ShowQuestion(RecompContext ctx, uint resumePc)
    {
        NativeDialogTools.ShowMessage(ctx, QuestionMessageId, resumePc);
        s_readingQuestion = true;
        s_questionOffset = 0;
        ctx.R0 = 0xC3555413u;
        ctx.R14 = resumePc | 1u;
        Recomp.PushActiveCall(resumePc);
        try { F.FUN_0203C160(ctx); }
        finally { Recomp.PopActiveCall(); s_readingQuestion = false; }
        return !Recomp.IsUnwinding || Recomp.TryResumeAt(resumePc);
    }

    private const uint Entry = 0x0203C2F8u;

    /// <summary>
    /// 在已有原版对话绘制上下文的 ARM9 调用点打开选择框。调用方负责显示问题文字，
    /// 并提供当前 guest 函数实际支持的 Thumb 续执行地址。选择框可跨帧等待输入。
    /// </summary>
    /// <remarks>
    /// 返回 false 时，调用方必须退出当前调用链，等重编译驱动恢复到 resumePc 后，
    /// 再用 <see cref="WasConfirmed"/> 读取结果。返回 true 时可立即读取结果。
    /// </remarks>
    internal static bool Call(RecompContext ctx, uint resumePc)
    {
        Scheduler.Cycles += CPUTiming.JumpCycles(Entry, true);
        ctx.R14 = resumePc | 1u;
        Recomp.PushActiveCall(resumePc);
        try
        {
            F.FUN_0203C2F8(ctx);
        }
        finally
        {
            Recomp.PopActiveCall();
        }

        return !Recomp.IsUnwinding || Recomp.TryResumeAt(resumePc);
    }

    /// <summary>仅在原版选择框执行完成后读取 R0。</summary>
    internal static bool WasConfirmed(RecompContext ctx) => ctx.R0 == 1u;
}
