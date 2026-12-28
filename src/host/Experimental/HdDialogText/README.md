# 高清文字渲染（实验性）

独立于 NpcDialog 的 Windows 功能。设置 → 实验性功能 → 高清文字渲染 → 高清对话正文。默认关，写入 data/settings.ini 的 gameplay.hd_dialog_text，重启生效。若 gameplay.rmi_windowed 为 true 则保留旧接管，本模块不安装。仅验证 RomVersions.ChineseMerged，SHA-1 为 BAC7455BFDB8F350E3F36E6CC7DAAB0E035847E0。

## 外观设置

**直接改正文框请看 [hd-dialog 皮肤组件](../../../ui/res/components/hd-dialog/README.md)**。发布包默认不含 data/components/hd-dialog/theme.rcss，需要时手动放置该文件；其中明确值优先于下面的 F1 选项，auto 使用菜单值，文件缺失则完全使用 F1 设置。DialogSkin.Install 统一读取样式，再交给 HdText 和 FrameRenderer。改后重启游戏。

F1 → 实验性功能 → 高清文字渲染。启用高清对话正文后在右栏选择样式，向下滚动查看全部，重启应用。Program.cs 在启动时锁定样式，旧接管开启时整组不生效。以下键写入 data/settings.ini，按显示顺序从 0 编号，缺省取第一项。

|键|可选值|
|---|---|
|gameplay.hd_dialog_font|0 微软雅黑、1 宋体、2 黑体、3 楷体|
|gameplay.hd_dialog_size|0 为 11.5、1 为 10、2 为 11、3 为 12、4 为 13，单位为原屏像素|
|gameplay.hd_dialog_tint|0 原色、1 紫罗兰、2 海蓝、3 暖棕、4 墨绿|

Install 选择系统字体并清空缓存，找不到指定字体时尝试微软雅黑。看 HD-TEXT 的 font 和 size 核对实际值。Rasterize 仍以三倍分辨率绘制，保持原行距、字格和翻页，最大字号的宽字可能贴边。调色交给 FrameRenderer.DialogTint，只乘色已识别的正文框，保留原贴图、箭头、菜单与名牌。用户界面和运行时需成套部署。当前没有改动选项返回值或事件路由。

## 入口与数据

Program.cs 在启动时锁定设置，在原有实验安装后调用 HdText.Install，每帧 Submit 前调用 Prepare。HdText.cs 串接 ARM9 函数，保留原委托、输入、返回值和剧情。0205BAA8 的 R2 为普通文字游戏码，0201BAF4 的 LR 0205BAF1 / 0205BB0F、0205D40F / 0205D42B 分别为普通和剧情的阴影与主绘制。剧情字码取自 [SP+4C] 指针。仅识别画布 02195A60、缓冲 0219A840 和 4bpp。绘前确认 13×13 格透明，主绘制后记录原版像素。只替换有对应阴影、颜色参数 1、格内仅 0/1/15 且能解码的单字。未知码、方框、问号、复数字符和特殊布局均保留点阵。

0201BD5C（画布）和 020251DC（窗口 02195A5C）全清工作页。0201BDF0 从 R2、R3、[SP]、[SP+4] 取矩形，只删除完全覆盖的格，部分覆盖按原像素累计裁掉对应的 3×3 高清区域。02025414 滚动期间 Prepare 按第 144 至 190 行统一的 BG2 VOFS（0 至 47）向上偏移并裁顶。仅在 LR 020254A1 填满 256 宽的底部时按高度移动工作页，保留跨顶边的残行。

02004DA4 完成 02196040 到 06001600 的 0x6000 字节传输后才发布有变化的工作页快照。重载重置两页。Prepare 只读已发布页，逐格核验可见且未清除的 VRAM 像素。Bank、BG、WIN0、tile map 或多布局检查失败时保留原画。BG1 菜单、名牌、战斗专用界面不在范围内。字体由 NativeGlyphMap、Windows 微软雅黑和 System.Drawing 提供，Rasterize 缓存三倍灰度字形，字号与阴影在此修改。仅首见字符栅格化；无逐帧 GPU 回读。Prepare 复用单帧数组，必须由 FrameRenderer.Submit 同步复制。

调试时设置 MM3_HD_TEXT_TRACE=1，查看 HD-PAGE 的 clear、rect、move 和 scroll。ram 为工作页字数，sent 为发布字数，drawn 为通过像素检查的字数，尚未经过渲染器布局检查。空页和寄存器检查失败的帧没有 drawn 记录。

## 窄字与读档

StartGlyph 确认新字格透明后，将同一行前一窄字与新格重叠的空白区域从跟踪范围裁掉。否则 4 像素步长的圆点和 7 像素步长的拉丁字母会因后续写入而误判。FinishGlyph 对原版墨迹宽度不超过 7 的字调用 FitNarrow，按原墨迹水平居中并在必要时压缩，不改共享字库。调整时检查连续圆点和 DOOM 截图，仅看 drawn 计数无法发现图形被裁掉。

冷读档前几帧缺字还需检查 [NTRModern 的页表恢复](../../../../runtime/NTRModern/README.md)，不要放松像素核验。

## 已校对字码

合并中文版 4EDD 的原字形为小写 i。道具 99 名称为 4EDD 4EDE 4EE3，保留 i 护镜的原拼写。537F 的共享映射为方框，FinishGlyph 仅在本模块将其解作「博」。后续校对需同时检查原始点阵和剧情上下文，其他未知字继续保留原画。

## 验证

查 log 中 HD-TEXT 的启用、首帧匹配或异常恢复记录。关掉旧接管后使用独立试玩目录，设置 MM3_CAPTURE_SCALE=3、MM3_CAPTURE_EVERY=10、MM3_AUTOPRESS=10:18:up,a,a,a,a,wait*20，运行 mm3.exe --seconds 8 --auto-newgame --load-state data/saves/slots/slot3.mm3state --capture-dir captures。叠放布局可得到 768×1152。正常体验不要设置这些变量。窗口直读存档需 --autostart --load-state，避免启动器拦截按键。相关证据见 [交接文档](../../../../docs/research/dialog-display/HANDOFF.md)。
