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
    internal const int Test = 0x30;  // 探测器音效
    internal const int Test2 = 0x31; // 探测器探测到藏物音效
    internal const int Test3 = 0x32; // 传真音效
    internal const int Treasure_Chest = 0x33; // 宝箱
    internal const int Test4 = 0x34; //
    internal const int Sleep_1 = 0x3A; // 睡觉1
    internal const int Sleep_2 = 0x3B; // 睡觉2
    internal const int Tip = 0x3C; // 提示音（i护镜）
    internal const int Finish = 0x3D; // 任务完成
    internal const int Enter_Combat = 0x3E; // 战斗转场
    internal const int Finish_Boss = 0x3F; // 终结赏金首
    internal const int Get_Vehicle = 0x40; // 获得战车
    internal const int Get_Vehicle2 = 0x41; // 获得战车2?
    internal const int Repair_Vehicle = 0x43; // 维修战车
    internal const int Repair_Vehicle2 = 0x4A; // 维修战车2？
    internal const int Repair_Vehicle3 = 0x65; // 维修战车3？
    internal const int Repair_Vehicle4 = 0x66; // 维修战车5？
    internal const int Testtt = 0x44; // 瀑布？
    internal const int Desert_Wind_Blowing = 0x48; // 沙漠风声
    internal const int Dog1 = 0x52; // 狗叫
    internal const int Dog2 = 0x53; // 狗叫2
    internal const int Shock1 = 0x54; // 枪声1
    internal const int Motorcycle = 0x57; // 摩托声

    internal const int Electric_Shock1 = 0x68; // 电击声
    internal const int Electric_Shock2 = 0x6A; // 电击声2
    internal const int Bbc = 0x6C; // BB声

    /// <summary>播放一次原版 SE。返回 false 表示播放期间发生了重编译栈展开，调用方应立即返回。</summary>
    internal static bool Play(RecompContext ctx, uint returnAddress, int id) =>
        Play(ctx, returnAddress, id, out _);

    /// <summary>
    /// 播放一次原版 SE，并通过 <paramref name="handle"/> 返回原版播放句柄（无效时为 <see cref="uint.MaxValue"/>）。
    /// 返回 false 表示播放期间发生了重编译栈展开，调用方应立即返回。
    /// </summary>
    internal static bool Play(RecompContext ctx, uint returnAddress, int id, out uint handle)
    {
        handle = uint.MaxValue;
        if (id < 0) return true;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = (uint)id;
        ctx.R1 = 0;
        ctx.R2 = 0;
        ctx.R3 = 0x10; // 原版音量参数固定 0x10
        ctx.R14 = returnAddress;
        F.FUN_020CCAA0(ctx);
        if (Recomp.IsUnwinding) return false;
        handle = ctx.R0;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        return true;
    }

    /// <summary>
    /// 立即停止由 <see cref="Play(RecompContext, uint, int, out uint)"/> 返回的句柄对应的音效。
    /// 返回 false 表示停止期间发生了重编译栈展开，调用方应立即返回。
    /// </summary>
    internal static bool Stop(RecompContext ctx, uint returnAddress, uint handle)
    {
        if (handle == uint.MaxValue) return true;
        var saved = (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14);
        ctx.R0 = handle;
        ctx.R1 = 0; // 原版停止参数 0：立即停止
        ctx.R14 = returnAddress;
        F.FUN_020CCBC0(ctx);
        if (Recomp.IsUnwinding) return false;
        (ctx.R0, ctx.R1, ctx.R2, ctx.R3, ctx.R12, ctx.R14) = saved;
        return true;
    }
}
