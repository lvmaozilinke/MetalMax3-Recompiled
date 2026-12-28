# 游戏对白窗口

逐帧更新的正文跟随滚动区底端，优先显示正在输出的行。

只读对白使用不透明底色覆盖底图的透明区域，避免原版字形从底图中透出。

只读对话底图使用不透明着色，覆盖保留用于剧情续段与回退的原版文字表面。

居中正文通过 `mm3_ui_open_centered_dialog_layout` 选择居中或左对齐，两者均使用中部正文框。实验性功能中的「NPC 对话接管」详情页承载各类开关、RMI 总开关、Debug 和字形码。

原生接口 `mm3_ui_open_centered_dialog` 复用对白会话与只读更新，应用居中对齐和屏幕中部定位。只包含选项的窗口隐藏正文底图，让现有游戏正文可见。

只读对白支持逐帧更新正文。宿主通过 `mm3_ui_set_dialog_body` 提交 UTF-8 正文，组件检查当前文档的会话 ID，再执行文本转义和换行转换。此入口由剧情逐字显示使用，调试时须使用同版宿主和 DLL。

这个组件用 RmlUi 显示 NPC 白话和选项，也可用于结算提示等需要玩家确认的场景。

| 文件 | 职责 |
| --- | --- |
| [dialog.rml](dialog.rml) | 窗口内部结构，包含名牌、正文和选项容器。 |
| [theme.rcss](theme.rcss) | 对白窗口专用样式，以 `.game-dialog` 限定作用范围。 |
| [game_dialog.cpp](game_dialog.cpp) | 加载模板和主题、定位屏幕、打开和关闭窗口、处理选项结果。 |
| [game_dialog.hpp](game_dialog.hpp) | 供原生 UI 入口调用的组件接口。 |

## 名牌显隐

宿主传入非空标题时显示名牌。标题为空时，GameDialog 构造函数隐藏整个 modal-header，正文继续使用底部固定布局。每次打开窗口独立判断，不沿用上一个窗口的姓名。修改这项行为需重新构建 mm3_ui.dll。原版姓名来源和回归说明见 [NPC 通用对话](../../../../host/Features/NpcDialog/README.md)。

## 游戏内调整样式

首次使用需启动含热更新代码的新版 UI。此后对白打开时，保存主题约半秒后会刷新，可以继续当前会话。

双击 [debug-dialog.cmd](debug-dialog.cmd) 启动。打开自绘对白后，编辑同目录的 theme.rcss 并保存，当前对白会重新加载样式。

也可以从仓库根目录用 PowerShell 启动并指定主题。

```powershell
$env:MM3_DIALOG_THEME = (Resolve-Path 'src/ui/res/components/game-dialog/theme.rcss').Path
& './dist/mm3.exe'
```

也可将环境变量设为其他 RCSS 文件的绝对路径。未设置变量时，程序会检查可执行文件旁的 `data/dialog-theme.rcss`。磁盘主题作为覆盖层叠加到内嵌主题上，删除覆盖文件后会恢复内嵌主题。修改 `dialog.rml` 或 C++ 交互代码需要重新构建 UI 并重启游戏。

## 调用和触发

宿主功能使用 `NativeDialogPresentation.TryChoose`，传入标题、正文和选项。选项 ID 由调用方解释，取消时 `choice` 为 `-1`。返回值表示会话是否由框架处理，ARM9 栈展开时应按现有调用方式立即返回。

```csharp
if (NativeDialogPresentation.TryChoose(ctx, "底盘改造店", "要继续改造吗？",
        [new(0, "是"), new(1, "否")], out int choice))
{
    if (Recomp.IsUnwinding) return;
    // 使用 choice 继续当前功能的流程。
}
```

调用由 `GameDialogs` 在 SDL 线程打开窗口，原生接口 `mm3_ui_open_dialog` 再交给 `ui::game_dialog::open`。选项或取消结果回到宿主会话，再由调用方继续游戏流程。

启用 RMI 对话框后，普通 NPC 白话可在 `src/host/DialogContent` 登记 `messageId` 和调用地址 `caller`，正文写在 `word`。原版调用 `FUN_0203C0D8` 时，`ConfiguredNpcDialogs` 匹配配置并打开组件。例如底盘改造店的 `0xE668F3E4` 和 `0x020483D1`。[底盘改造店配置](../../../../host/DialogContent/底盘改造店/chassis-shop.json)

## 新增同类组件

普通 NPC 对白统一由 [NativeNpcDialogue](../../../../host/Features/NpcDialog/NativeNpcDialogue.cs) 接管，正文通过 [NpcDialogueCatalog](../../../../host/NativeGame/Service/NpcDialogueCatalog.cs) 按消息 ID 查询 ROM 导出的文本。启用 RMI 对话框后自动生效。已有专用功能与手工配置优先；缺字、未解析控制码、冲突 ID 和窗口创建失败时走原版。通用对白入口为 FUN_0203C0D8。可关联的提问与选项由 NativeNpcChoices 接管，剧情脚本继续走原版。原版提供名字时显示名牌。

1. 在 `src/ui/res/components/<组件名>` 下放模板、主题和交互代码。用组件类名限定样式选择器，共用窗口和按钮样式放在框架层。
2. 在 `src/ui/CMakeLists.txt` 把 RML、RCSS 加入嵌入资源列表，把 C++ 实现加入 `mm3_ui` 的源文件列表。
3. 组件公开所需的打开、关闭和结果接口。宿主功能保存自己的流程和选项 ID。新增 NPC 白话时，直接复用本组件并登记对应的对白配置。
4. 构建后走真实入口检查显示、确认、取消和焦点恢复。组件支持主题覆盖时，也检查运行中保存 RCSS 后能否更新。

原版列表旁的只读提示会隐藏整个选项区域，避免空选项区域仍绘制边框和背景。底部正文和可选名牌继续显示。


默认正文行高为 1.18em，配合宿主普通对白的三行分页。调整主题字号、行高或内边距后需重新检查三行正文是否完整。

自定义邮差使用现有 dialog.rml 和 theme.rcss，问候与事件选项来自[对话配置](../../../../host/Experimental/DialogueEvents/README.md)。合并中文版 --dev-tools，存档 8 当前地图创建后按 A 测试。
