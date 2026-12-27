using LibRecomp;
using MetalMax3.NativeGame.Service;
using Se = MetalMax3.Ui.NativeSe;

namespace MetalMax3.Experimental;

internal static partial class DeveloperTools
{
    // 合并中文版：FUN_020CCAA0 读取 0x020F922C 处的 s16 映射表，范围 0–580（共 581 项），-1 表示无音效。
    private const uint SeMapAddress = 0x020F922C;
    private const int SeCodeCount = 581;

    private static uint seHandle = uint.MaxValue;
    private static int seCode = -1;

    private static int SeMappedValue(byte[] ram, int code) =>
        (short)NativeGameMemory.ReadU16(ram, SeMapAddress + (uint)(code * 2));

    private static int SeValidCount(byte[] ram)
    {
        int valid = 0;
        for (int i = 0; i < SeCodeCount; i++)
            if (SeMappedValue(ram, i) >= 0) valid++;
        return valid;
    }

    /// <summary>只读：显示映射表有效数量与当前试听状态，进入页面时自动调用，不会播放音效。</summary>
    private static string SoundInfo()
    {
        try
        {
            var ram = NativeGameMemory.ReadLiveRam();
            int valid = SeValidCount(ram);
            string current = seCode < 0 || seHandle == uint.MaxValue
                ? "当前没有试听音效。"
                : $"当前试听：代码 {seCode}（0x{seCode:X}），句柄 {seHandle}。";
            return $"有效代码 {valid}/{SeCodeCount} 个（0–{SeCodeCount - 1}，-1 表示无音效）。\n{current}\n输入代码后点「播放音效」试听，切换会自动停止上一个音效。";
        }
        catch (Exception ex)
        {
            GameLogger.Info("DEV", $"音效表读取异常：{ex.GetType().Name}: {ex.Message}");
            return $"读取音效表异常：{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string SoundStop(RecompContext ctx)
    {
        if (seHandle == uint.MaxValue) return "当前没有正在试听的音效。";
        int stopped = seCode;
        uint handle = seHandle;
        seHandle = uint.MaxValue;
        seCode = -1;
        try
        {
            if (!Se.Stop(ctx, ctx.R14, handle))
                return $"停止音效 {stopped} 时发生重编译栈展开，已中止。";
            return $"已停止音效 {stopped}（句柄 {handle}）。";
        }
        catch (Exception ex)
        {
            GameLogger.Info("DEV", $"停止音效 {stopped} 异常：{ex.GetType().Name}: {ex.Message}");
            return $"停止音效 {stopped} 异常（游戏继续运行）：{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>
    /// 播放指定代码的原版音效。仅用于试听：先核对映射表并停止上一个试听音效，再调用 FUN_020CCAA0。
    /// 任何异常都只回报给面板，不向游戏主循环抛出。
    /// </summary>
    private static string SoundTest(RecompContext ctx, string text)
    {
        int code;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out code))
                return "音效代码格式错误，请填写十进制或 0x 十六进制整数。";
        }
        else if (!int.TryParse(text, out code))
        {
            return "音效代码格式错误，请填写十进制或 0x 十六进制整数。";
        }
        if (code < 0 || code >= SeCodeCount)
            return $"音效代码需为 0–{SeCodeCount - 1}。";

        try
        {
            var ram = NativeGameMemory.ReadLiveRam();
            int mapped = SeMappedValue(ram, code);
            int valid = SeValidCount(ram);

            if (mapped < 0)
                return $"音效代码 {code}（0x{code:X}）无映射，未播放。有效代码 {valid}/{SeCodeCount} 个。";

            // 切换前先停掉上一次试听的音效，避免多个长音效叠加。
            if (seHandle != uint.MaxValue)
            {
                uint previous = seHandle;
                seHandle = uint.MaxValue;
                seCode = -1;
                if (!Se.Stop(ctx, ctx.R14, previous))
                    return "停止上一个音效时发生重编译栈展开，已中止。";
            }

            if (!Se.Play(ctx, ctx.R14, code, out uint handle))
                return $"音效代码 {code}（0x{code:X}）→ 映射值 {mapped}，播放时发生重编译栈展开，已中止。";
            if (handle == uint.MaxValue)
                return $"音效代码 {code}（0x{code:X}）→ 映射值 {mapped}，原版未返回播放句柄。";
            seHandle = handle;
            seCode = code;
            return $"音效代码 {code}（0x{code:X}）→ 映射值 {mapped}，已播放（句柄 {handle}）。有效代码 {valid}/{SeCodeCount} 个。";
        }
        catch (Exception ex)
        {
            GameLogger.Info("DEV", $"音效 {code} 异常：{ex.GetType().Name}: {ex.Message}");
            return $"播放音效 {code} 异常（游戏继续运行）：{ex.GetType().Name}: {ex.Message}";
        }
    }
}
