# 猎人办事处 · 扩展情报

独立 RmlUi 弹窗，演示从自定义入口打开、翻页和返回。不改变原版选项编号，不发任务或奖励，不依赖 NPC 对话接管或高清文字开关。

## 在游戏里改版面

运行 Windows 试玩版，在游戏进行中关闭其他菜单，按 Ctrl+I。也能从 F1 → 实验性功能 → 高清文字渲染 → 预览扩展情报窗口进入。用鼠标点击或左右选择按钮并确认。「下一条」循环翻页，「返回」或菜单取消关闭窗口。

试玩目录中可直接修改 data/components/hunter-intel/ 下的两个 UTF-8 文件。每次打开重新读盘，编辑后关闭弹窗再打开即可。若希望修改内置默认值，请同步编辑本目录同名源文件并重新构建。外部文件逐个优先，移走外部副本即可使用内置内容。开发中若要直接编辑源码，可把本目录的两个文件复制到运行目录覆盖同名文件，注意先备份自定义样式。

- intel.rml 是正文片段。每一个同级 div.report 是一页。不要把 report 相互嵌套。没有匹配的页时尝试内置正文。
- theme.rcss 控制颜色、间距、边框和字号。保留 .hunter-intel 前缀，dp 跟随界面缩放。RmlUi 只支持部分 HTML 和 CSS，建议为块元素明确设置 display。无需 html、head 或 script 标签。
- hunter_intel.cpp 与 hunter_intel.hpp 负责加载、样式合并、翻页和退出。公共 Modal 提供标题栏、焦点、确认、取消与按钮。修改标题、按钮和游戏行为需改 C++。运行目录只应载入可信的本地标记与样式。

在 intel.rml 最后添加一页可使用下列片段。

~~~html
<div class="report">
    <div class="category">03　/　酒馆传闻</div>
    <div class="headline">沙尘里的车灯</div>
    <div class="summary">有人在旧公路上看见了一对车灯。</div>
    <div class="clue">线索　　去酒馆问问商队。</div>
</div>
~~~

## 接入与测试

CMakeLists.txt 嵌入 RML 和 RCSS 并编译组件。ui.cpp 接收游戏中 Ctrl+I，settings_window.cpp 创建预览按钮。构建及部署见 [UI 说明](../../../README.md)。测试空闲时打开、翻页、取消、返回、重开，检查长文本滚动和下层菜单焦点。当前内置示例正文为简体中文。自定义任务需另行接入宿主事件，不能将新增编号直接传给原版选项数组。
