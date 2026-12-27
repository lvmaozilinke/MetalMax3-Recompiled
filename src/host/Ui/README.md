# `src/host/Ui` — 通用 UI 框架

只读会话可请求居中样式，宿主调用同版原生 UI 的 `mm3_ui_open_centered_dialog`。编号菜单可请求保留当前原版正文，并通过原版忙碌状态通知框架关闭选择会话。

剧情逐字显示通过 `GameDialogs.SetPassiveBody` 在同一会话更新正文。SDL 线程只向原生 UI 提交变化后的正文，原生接口缺失时会话报告中止。调用方负责恢复原版底板。

> 这里只放**与具体游戏功能无关**的 UI 基础设施。新功能请放到 `src/host/Features/<功能名>/`，
> 不要往这个目录里塞某家商店/某个菜单的专用逻辑。

## 文件一览

| 文件 | 作用 |
|---|---|
| `UiModule.cs` | `[UiModule]` 标记 + `IUiModule` 接口 + `UiModuleRegistry.InstallAll()` 反射自动扫描 |
| `GameDialogs.cs` | 通用会话容器 `Session`、`RouteButtons` 按键路由、`UpdateUi` 呈现（SDL 线程）、`CancelActive` 清理 |
| `IOverlayController.cs` | 自定义位图页面接口：功能包实现它，由框架驱动 |
| `NativeDialogPresentation.cs` | `TryChoose`（RmlUi 中文对话框）与 `RunOverlay`（位图页面通用驱动循环） |
| `BitmapOverlay.cs` | 3 个 Vulkan overlay 槽的位图提交/签名去重/偏移/清除/`Flush`，以及 `OverlayViewport` 屏幕矩形 |
| `NativeSe.cs` | 播放/停止原版 SE（`FUN_020CCAA0`：0x27 点击 / 0x28 取消 / 0x29 拒绝；`Play` 可返回句柄，`Stop` 走 `FUN_020CCBC0`） |

底层 C++ 通道已打通：`UiBridge.cs` → `mm3_ui_api.cpp/.h` → `host.cpp/.hpp` → `rml_vk_renderer.cpp/.hpp`，
导出函数统一叫 `mm3_ui_overlay_set_bitmap / mm3_ui_overlay_set_offset / mm3_ui_overlay_clear`。
**新增功能不需要改这些文件。**

## 三种界面方式

### 1. 纯数据 NPC 对白 / 选项框
在 `src/host/DialogContent/.../*.json` 加条目，`ConfiguredNpcDialogs` 会自动加载，**不用写 C#**。

### 2. 代码里弹通用中文对话框（RmlUi）
```csharp
if (!NativeDialogPresentation.TryChoose(ctx, "标题", "正文", [new(0, "继续")], out int choice))
    return true; // 被取消/栈展开
```
- 选项 `Id` 会通过 `OptionId` 回调；`choice` 返回选中项 Id。
- 普通对话框的确认与取消统一在模拟线程消费结果时调用 NativeSe.Play（0x27 确认、0x28 取消），键盘和鼠标均适用。自动推进与会话中止不播放音效；位图列表由自身控制器通过 QueueSe 请求音效。
- 长文本请自行按行折页（参见出售功能包里的汇总分页做法）。

### 3. 自定义像素/位图页面（overlay）

1. 在 `src/host/Features/<功能名>/` 写一个控制器实现 `IOverlayController`：

```csharp
internal sealed class MyOverlay : IOverlayController
{
    // SDL 线程：把按键翻成操作，写入 session.Result = new GameDialogs.Result(code, payload)
    public bool HandleButtons(GameDialogs.Session session, Buttons pressed, Buttons held) { ... return true; }

    // 模拟线程：消费 Result；返回 true 继续等待，false 结束会话
    public bool ApplyResult(GameDialogs.Session session, int code, int optionId) { ... }

    // SDL 线程：OverlayDirty 时绘制页面，调用 BitmapOverlay.Show(...)
    public void Paint(GameDialogs.Session session) { ... }

    // SDL 线程：每帧（可选；光标/动画）
    public void Tick(GameDialogs.Session session) { }

    // 会话关闭/读档：清除本功能提交过的槽位
    public void Close() { ... }
}
```

2. 入口里驱动：
```csharp
var end = NativeDialogPresentation.RunOverlay(ctx, "标题", options, controller);
// end.Code 由控制器自己定义；end.OptionId 为附带数据
```

3. 贴图用 `BitmapOverlay`（槽 0/1/2 用途由功能定义，通常 0=主页面、1=顶部面板、2=光标）：
```csharp
OverlayRect rect = OverlayViewport.ListTarget;      // 或自行计算
BitmapOverlay.Show(0, contentSignature, rect, 768, 576, () => RenderRgba());
BitmapOverlay.ShowRgba(1, panelSignature, cachedBytes, panelRect, 768, 216);
BitmapOverlay.SetOffset(2, dx, 0);
BitmapOverlay.Hide(1);
```
- `Show/ShowRgba` 签名与矩形不变时会跳过绘制/上传；
- `Flush()` 由宿主 `Program.cs` 每帧调用，**功能代码不要直接调 UiBridge**。

## 模块自动注册

在功能包写一个类即可被启动时自动发现（无需 DI 容器）：

```csharp
[UiModule]
internal sealed class MyModule : IUiModule
{
    public void Install(UiModuleContext context)
    {
        // context.RomHash / context.Debug / context.Settings（HostSettings，可读取设置界面里的开关）
        // 挂 ARM9 钩子、初始化本功能
    }
}
```
`ExperimentalFeatures.Install` 只调用一次 `UiModuleRegistry.InstallAll(...)`。模块内抛异常会被捕获并打日志，不影响其他模块。

## 线程模型与注意

- **模拟线程**：ARM9 重编译代码与钩子、`ApplyResult`、`RunOverlay` 循环（pump `FUN_020249A8` 与 SE）。
- **SDL 线程**：`Program` 主循环 → `RouteButtons`（`HandleButtons`）→ `UpdateUi`（`Tick`/`Paint`）→ `BitmapOverlay.Flush()`。
- 会话状态在 `GameDialogs.Gate` 锁内；`BitmapOverlay` 自有一把锁。功能代码不要在持有 `BitmapOverlay` 锁时反向等待业务锁。
- 任何调用原版 ARM9 函数后要检查 `Recomp.IsUnwinding`。
- 通用层不要引用 `MetalMax3.Features.*`（依赖方向：Features → Ui → C++）。
- 剧情页可由 `NativeDialogPresentation.RunNativeWait` 在原版确认等待期间显示只读正文。选项会话可传入原版默认位置及 B 取消规则，窗口创建失败时由调用方接续原版流程。

GameDialogs.CanOpenOverlay 供同步面板预检主屏、现有会话及窗口状态。最终会话仍由 OpenOverlay 持锁创建，调用方需处理无法打开的情况。
