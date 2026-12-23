using LibRecomp;
using LibRecomp.ARM9;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Ui;

/// <summary>
/// 播放原版 SE：<c>FUN_020CCAA0(key, 0, 0, 0x10)</c>（原版菜单按键处均为此调用方式）。
/// key 取自原版菜单代码的实读值：
/// <list type="bullet">
/// <item><c>0x27</c>：确认 / 点击；</item>
/// <item><c>0x28</c>：取消 / 返回；</item>
/// <item><c>0x29</c>：不可用 / 拒绝。</item>
/// </list>
/// </summary>
internal static class NativeSe
{
    internal const int Click = 0x27;
    internal const int Cancel = 0x28;
    internal const int Deny = 0x29;

    /// <summary>播放一次原版 SE。返回 false 表示播放期间发生了重编译栈展开，调用方应立即返回。</summary>
    internal static bool Play(RecompContext ctx, uint returnAddress, int id)
    {
        if (id < 0) return true;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = (uint)id;
        ctx.R1 = 0;
        ctx.R2 = 0;
        ctx.R3 = 0x10; // 原版音量参数固定 0x10
        ctx.R14 = returnAddress;
        F.FUN_020CCAA0(ctx);
        if (Recomp.IsUnwinding) return false;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        return true;
    }
}
