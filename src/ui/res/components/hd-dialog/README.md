# NPC 高清正文框皮肤

要改正在说话的原版 NPC，改这里的 [theme.rcss](theme.rcss)。hunter-intel 是额外情报弹窗，game-dialog 是另一套 RmlUi 接管窗口，两者都不控制这套高清正文。

## 只改样式

1. 需要自定义时，手动把本目录的 [theme.rcss](theme.rcss) 复制到 **mm3.exe 同目录的 data/components/hd-dialog/theme.rcss** 再编辑。发布包默认不包含该文件；没有它时自动回退到 F1 菜单设置，不影响高清正文功能。游戏读运行目录，保存 UTF-8 后重启游戏，无需编译 DLL。
2. 开启 F1 → 实验性功能 → 高清文字渲染 → 高清对话正文。关闭旧 NPC 对话接管。只适用于已验证的合并中文版。
3. 只保留一个 .hd-dialog 规则。以下是顶部紫框、金色楷体示例。

~~~css
.hd-dialog {
    left: 4px;
    top: 2px;
    background-color: #FF32FC;
    font-family: "KaiTi";
    font-size: 12px;
    color: #FFE18A;
}
~~~

|属性|怎样改|
|---|---|
|left|整数 0 至 8px，默认 4px。原框宽 248，上屏宽 256|
|top|整数 0 至 137px。2px 靠上、69px 居中、137px 靠下|
|background-color|#RRGGBB 与原版贴图乘色。#FFFFFF 保留原色，亮度受纹理影响，auto 用 F1 框色|
|font-family|系统字体族名，例如 Microsoft YaHei、SimSun、SimHei、KaiTi。auto 用 F1，未找到尝试微软雅黑|
|font-size|9px 至 13px，可用 11.5px。auto 用 F1。维持原版逐字位置、13 像素字格和行距，宽字可能贴边|
|color|高清笔画的 #RRGGBB，阴影保留黑色，未解码字使用原点阵|

所有属性均可省略。移走文件恢复底部位置、白字和 F1 设置。样式语法错误会整组回退，查日志 HD-SKIN 和 HD-TEXT。文件采用 RCSS 的小型属性子集，由 DialogSkin.cs 解析，没有加载 RML 文档或浏览器 CSS 引擎。当前不支持百分比、多个选择器、任意 HTML 布局和运行中重载。

## 哪些能移动

这是显示组件。原版仍控制剧情、等待、翻页、选项、道具和窗口开闭。样式只作用于匹配的上屏正文框，移动九宫格、正文、回退点阵和已识别的翻页箭头。支持猎人办事处三片名牌，顶部空间不足时放在框下方。选择框和光标保持原位，检测到已知的办事处菜单与正文重叠时，正文暂时靠上。其他 HUD 可能被覆盖，未验证的窗口、动画和多布局帧可能保留原位置。没有移动触摸热区。移动期间使用真实帧，跳过 3D 插帧。

## 开发入口与复用

- 本目录 DialogSkin.cs 由宿主工程编译。Program.cs 在启动时调用 DialogSkin.Install。只改外观无需改任何 C#、着色器或旧对话组件。
- [HdText](../../../../host/Experimental/HdDialogText/README.md) 读取原字形并将三倍高清文字送入同帧图层。[FrameRenderer](../../../../../runtime/NDSRenderer/README.md) 按几何识别窗口，DrawFrame 在目标位置反查原字格。
- 给原版脚本驱动的新 NPC 使用相同画布和窗口即可尝试沿用，要求仍命中识别条件。纯宿主新增的剧情没有原版画布，不会自动出现。后续可从 DialogSkin.Load 复用同一配置，单独实现自定义会话、分页、输入和结束回调。若采用 RmlUi，需要把像素按上屏实际显示矩形缩放，并自行绘制底板。当前没有对外的 ShowDialogue 或新增 NPC 接口。
