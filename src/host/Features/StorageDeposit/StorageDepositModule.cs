using MetalMax3.Ui;

namespace MetalMax3.Features.StorageDeposit;

/// <summary>
/// 仓库寄存功能包入口：标 [UiModule] 后由 <see cref="UiModuleRegistry"/> 启动时自动扫描安装。
/// 开关复用设置里的「优化售出界面 / Debug 日志」（与批量出售同属 1:1 下屏像素窗口家族）。
/// </summary>
[UiModule]
internal sealed class StorageDepositModule : IUiModule
{
    public void Install(UiModuleContext context) =>
        StorageDepositController.Install(context.RomHash, context.Debug,
            context.Settings.StampShopSellUi, context.Settings.StampShopSellUiDebug);
}
