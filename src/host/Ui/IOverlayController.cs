using LibRecomp;
using NTRModern;

namespace MetalMax3.Ui;

/// <summary>
/// 自定义位图 overlay 页面控制器（类似 MVC 的 Controller，每个功能包自己实现一份）。
/// 通用框架只负责：会话生命周期、把 SDL 按键交给 <see cref="HandleButtons"/>、
/// 把结果交给 <see cref="ApplyResult"/>、画面脏时调用 <see cref="Paint"/>、每帧 <see cref="Tick"/>。
/// 功能自己的状态（选中项、数量选择、确认面板、翻页等）全部放在实现类的字段里，
/// 不再塞进 GameDialogs.Session。
/// </summary>
internal interface IOverlayController
{
    /// <summary>SDL 线程：处理按下沿 pressed 与当前按住状态 held，产生的操作写入 session.Result。</summary>
    bool HandleButtons(GameDialogs.Session session, Buttons pressed, Buttons held);

    /// <summary>
    /// 模拟线程：消费 SDL 线程提交的 Result。返回 true = 已处理并继续等待下一操作；
    /// 返回 false = 本次会话结束（RunOverlay 返回该 Result 给功能入口做收尾）。
    /// </summary>
    bool ApplyResult(GameDialogs.Session session, int code, int optionId);

    /// <summary>SDL 线程：会话 OverlayDirty 时绘制页面（通过 BitmapOverlay 提交位图）。</summary>
    void Paint(GameDialogs.Session session);

    /// <summary>SDL 线程：每帧调用（用于光标/动画等；不需要可留空）。</summary>
    void Tick(GameDialogs.Session session) { }

    /// <summary>ARM9 线程：在原版帧更新前同步需要客体渲染的内容。</summary>
    void UpdateNative(RecompContext ctx, GameDialogs.Session session) { }

    /// <summary>ARM9 线程：会话退出时清理本功能打开的原版面板。</summary>
    void CloseNative(RecompContext ctx) { }

    /// <summary>会话关闭/读档清理：清除本功能提交过的全部 overlay。</summary>
    void Close();
}
