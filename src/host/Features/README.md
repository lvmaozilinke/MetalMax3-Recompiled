# `src/host/Features` — 游戏功能包

每个功能一个独立文件夹，包内自包含 Controller/页面/渲染/素材；共享业务服务放
`src/host/NativeGame/Service/`，数据读写走 `src/host/NativeGame/`。

## 现有功能包
- `StampShopSell/` — 印章店/普通店/战车店的「卖东西」多选窗口（完整示例，新增功能可照抄结构）。
- `StorageDeposit/` — 仓库管理员的「存东西 → 战车道具」批量寄存窗口：接管原版 `FUN_0203FC2C` 在 `0x0204C52A` 的调用，复用 `StampShopSell` 的列表页/渲染/位图槽，数据读写见 `NativeGame/Service/NativeStorageService.cs`。

## 新增一个功能包的最小步骤
1. 新建 `src/host/Features/MyFeature/`。
2. 写入口类并标 `[UiModule]`：
   ```csharp
   [UiModule]
   internal sealed class MyFeatureModule : IUiModule
   {
       public void Install(UiModuleContext context) { /* 挂钩/初始化 */ }
   }
   ```
   启动时 `UiModuleRegistry` 自动扫描安装，不用改 `Program.cs`/`ExperimentalFeatures.cs`。
3. 按需要添加：
   - `XxxController.cs`：原版函数钩子、流程编排、结算/发奖；
   - `XxxOverlay.cs`（可选）：实现 `MetalMax3.Ui.IOverlayController` 的页面交互状态机；
   - `XxxPage.cs`（可选）：页面数据组装（纯函数，不画图）；
   - `XxxRenderer.cs`（可选）：GDI+ 绘制 RGBA 位图（`System.Drawing`）；
   - `XxxIcons.cs`（可选）：SVG 图标素材；
   - `theme.css`（可选）：可调配色（作为 Content 复制到输出目录，由主题类读取）。
4. 业务规则/计算放 Controller 或 `NativeGame/Service`，不要把规则写进渲染代码。

> 只加 NPC 对白/选项框的话，通常**不需要新建包**，直接在 `src/host/DialogContent/**` 加 JSON 即可。

## 边界约定
- 功能包可以引用 `MetalMax3.Ui` 与 `MetalMax3.NativeGame.*`；**`Ui` 不引用任何 Features**。
- 位图界面统一用 `Ui.BitmapOverlay` 的 3 个槽（0/1/2），不要新增 C++ 导出函数，除非确实需要更多槽或新能力。
- 需要通用对话框直接调 `NativeDialogPresentation.TryChoose(...)`。
- 每个包写自己的 `README.md`：说明文件角色、流程、数据地址、怎么调试、怎么改。
