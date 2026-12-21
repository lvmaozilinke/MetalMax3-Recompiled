using LibRecomp;
using LibRecomp.ARM9;
using F = RecompiledFuncs.ARM9.Funcs;
namespace MetalMax3.NativeGame;
internal static class NativeDialogTools
{
    internal static uint RegisterMessage(ushort key, ReadOnlySpan<ushort> glyphs) => NTRModern.NativeMessage.Register(key, glyphs);
    internal static bool ShowMessage(RecompContext ctx, uint messageId, uint resumePc)
    { ctx.R0 = messageId; F.FUN_02079510(ctx); return !Recomp.IsUnwinding || Recomp.TryResumeAt(resumePc); }
    internal static bool ShowChoice(RecompContext ctx, uint resumePc)
    { ctx.R14 = resumePc | 1u; Recomp.PushActiveCall(resumePc); try { F.FUN_0203C2F8(ctx); } finally { Recomp.PopActiveCall(); } return !Recomp.IsUnwinding || Recomp.TryResumeAt(resumePc); }
    internal static bool ShowMessageAndChoice(RecompContext ctx, uint messageId, uint resumePc)
    { ShowMessage(ctx, messageId, resumePc); return ShowChoice(ctx, resumePc); }
    internal static int ChoiceResult(RecompContext ctx) => ctx.R0 switch { 1 => 1, 2 => 2, _ => 0 };
}
