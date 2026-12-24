using MetalMax3.Ui;

namespace MetalMax3.Features.StampShopSell;

/// <summary>
/// 出售物品功能包入口：标 [UiModule] 后由 <see cref="UiModuleRegistry"/> 启动时自动扫描安装，
/// 以后新增功能照此在新文件夹里建 Module 即可，无需改 Program.cs / ExperimentalFeatures.cs。
/// </summary>
[UiModule]
internal sealed class StampShopSellModule : IUiModule
{
    public void Install(UiModuleContext context) =>
        StampShopSellController.Install(context.RomHash, context.Debug,
            context.Settings.StampShopSellUi, context.Settings.StampShopSellUiDebug);
}
