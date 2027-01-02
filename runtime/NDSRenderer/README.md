# NDSRenderer 渲染器

战斗人物替换由 FrameRenderer.BattleSprites.cs 从最大身体多边形取脚下位置和首顶点深度。Submit 用标记位 7 指示人物平面，高字节记录 1、2、4 倍像素密度。在正文、角色贴图映射之后依次放 256×192 个 uint 深度、人物 RGBA8 和可选独立特效。Frame.slang 的 BodyPixel 在 BG0 合成时比较 GX 深度，保留更靠前的伤害数字与车辆，再按原版优先级合成 2D 图层。人物按整张精灵单一深度处理，半透明特效与多人重叠边缘仍需更多场景验证。合并中文版存档 4 可下车防御，在敌方群攻时检查数字上浮。修改后同步编译 DrawFrame.spv 并重建渲染器。

FrameRenderer.Submit 的 battleEffect 接受 256 × 192 RGBA8。Frame.slang 用正文标记的位 3 判断是否在正文区后读取特效，按上屏 DS 坐标做透明混合。带特效的帧跳过会重写数据尾部的 GX 重放。需同步构建 DrawFrame.spv。启用、格式及限制见 [MMFX](../../src/host/Experimental/BattleEffects/README.md)。

Submit 的 hideHunterPrompt 仅用于猎人办事处扩展正文。启用时从排序副本剔除匹配的正文框、名牌、箭头，跳过 GX 重放并将正文标记置为 4。Frame.slang 在引擎 A 屏蔽 BG2 正文行和 BG1 名牌矩形。DrawFrame.spv 和宿主需同步构建。普通选项页不启用此标记。

当前 [hd-dialog 皮肤](../../src/ui/res/components/hd-dialog/README.md)通过 DialogOffset、DialogColor、DialogInk 指定位置、乘色与文字颜色。Submit 核对九宫格后移动打包的顶点和包围盒，配合 Frame.slang 对 BG2 与已识别的 BG1 名牌反向采样，保留原版滚动和点阵。移动时跳过 GX 插帧，普通正文插帧要求多边形总长度保持一致。无正文插帧重写尾部零标记，快照恢复也包含该标记。

DialogTint 默认 0，合并中文版由宿主在高清正文启用时选择 1 至 4 的调色预设。FrameRenderer.cs 的 DialogStart 核对连续九块、纹理、属性、调色板、首顶点深度和四角坐标，未匹配保持原样。WritePolygons 仅更改打包后的顶点颜色，普通提交和 FrameRenderer.Gx.cs 的重放共用此路径。验证请参照[窗口几何记录](../../docs/research/dialog-display/WINDOW-GX.md)的猎人办事处样本。动画、不同内部分辨率和其他布局可能不命中。

FrameRenderer.cs 接收 NTRModern.VideoFrame，复制扫描线、VRAM 和多边形至 Vulkan 帧缓冲。FrameRenderer.Gx.cs 处理 GX 插值，Shaders/Frame.slang 的 DrawFrame 完成双屏混合。正常由宿主 Program 的 FrameFinished 调用 Submit，再由窗口 Present 或无窗口 Render 输出。

## 高清正文通道

Submit 最后一个可选参数 dialog 是 768×144 字节的引擎 A 正文图层。多边形区末尾的 uint 第 0 位表示正文有效，第 1 位为名牌，位 8–15 和 16–23 分别为左、上坐标。有效时紧跟 0xRRGGBB 和字形平面。多个显存布局或长度不符时标记为 0。修改 PolygonWords（当前 55）需同步 Frame.slang 和 Rasterize.slang。字节 0 保留原值，1 透明，2–255 为黑到指定字色，仍由后续混合和亮度逻辑处理。对应 [宿主开关与限制](../../src/host/Experimental/HdDialogText/README.md)。

更新 Frame.slang 后用 C:/Games/MM3/work/slang/bin/slangc.exe runtime/NDSRenderer/Shaders/Frame.slang -target spirv -entry DrawFrame -o C:/Games/MM3/work/DrawFrame.spv，复制覆盖 Shaders/DrawFrame.spv，再重建 NDSRenderer 和宿主。项目会优先嵌入已有 SPV。验证时用同一帧开关对照，检查下屏和 BG1，避免混用旧 DLL。

## 合并版副职业菜单

实验性功能开启副职业后由 Manager.cs 注册 ReadSkillMenu。FrameRenderer.Submit 在提交显存副本中处理 FrameRenderer.SkillMenu.cs。上屏匹配 3220BEAC 纹理，复用装备与特技栏的边框，选中时重绘 2bpp 标题，WritePolygons 调整手形位置。战斗分页使用 A 引擎 BG3，地图分页使用 B 引擎 BG1。仅修改提交副本，避免改动游戏存档和菜单索引。改纹理或内部分辨率后需对照强度、地图和战斗截图检查标题、光标、分页与退出清理。

SkillMenu.Total 由副职模块与切页条件共用。战斗和地图无可用技能时绘制 1/1，隐藏箭头。强度在未触发职业排重时保留双页，技能内容由宿主构表。

职业排重生效时强度也只显示一页。合并版即时档可能重分配手形纹理和调色板，WritePolygons 在选中副职且存在 3220BEAC 图标栏时，按 2D90 高位、左侧 16×16 四边形和原始 y=44 定位手形，下移 20 逻辑像素。用即时槽 1 的副本进入强度后依次按下两次和确认，在 1×、3× 核对星标和标题。
FrameRenderer.BattleSprites.cs 仅在战斗且已加载自定义精灵时，从带标记的主屏多边形确定身体下沿，移除同一标记的本帧副本，在特效层下方混合逻辑 64×64 的精灵。按本帧最高精度生成 1、2 或 4 倍平面，低精度层按整数倍重复像素。DrawFrame 从 flags 第 4–5 位读取倍率减一，按输出坐标采样，显示细节仍受输出分辨率限制。找不到锚点时保留原画面。当前是屏幕空间合成，深度遮挡与宽屏边缘待实战验证。

## 角色高清外观

FrameRenderer.CharacterArt.cs 在 Submit 时按 8 字节对齐查找索引纹理和 110 个连续头像图块，整段比对后写入帧尾映射表。位 6 表示有映射，排列顺序为正文、映射、战斗特效。Vulkan binding 5 存放当前外观的 RGBA 和尺寸表，换包时更新。Shaders/CharacterArt.slang 通过原 VRAM 银行映射获取高清纹素。Rasterize 使用原多边形和纹理坐标，DrawFrame 处理文本背景模式的 8 位 8×8 图块。变更后重新编译两个 spv。合成颜色沿用 DS 混色精度，2D 透明度按 128 切分。

诊断请运行 tools/CharacterPacks/RenderTest。实机遇到不同 VRAM 排列、跨非连续银行或内存内容被改写时可能仅显示原尺寸回退图。3D 内部倍率和窗口输出倍率决定可见细节。尚未逐一验证所有角色和场景。

## 战斗指令框坐标

开启战斗当前角色高亮后，宿主通过 ViewOptions.NameTint 传入槽号、混合强度和 RGB。Common.slang 与 FrameRenderer.DrawParameters 的末字段需同步。Frame.slang 的 DrawFrame 在下屏原生坐标内只混合当前姓名的近白色像素，随后才缩放或拆分 HUD。调整姓名范围时核对左右两列及上下两行，按上文重编 DrawFrame.spv。

## 战斗主指令栏

开启扩展战斗指令后，Submit 接收 BattleBar 快照。FrameRenderer.BattleCommands.cs 匹配中文版底板的纹理、属性、调色板和深度，窗口渲染时只要底板仍在，就从排序副本剔除五格、主栏手形和文字，不依赖主菜单状态。底板、文字与手形的纹理参数仅匹配高 16 位，低 16 位为不同战斗可能重新分配的显存地址。宿主接管光标时过滤所有位置的原版菜单手形，交给原版选敌后保留目标光标。有预览或列表时，FilterCommandBar 按菜单深度、属性和调色板过滤原版窗口、手形与图标，页码由托管菜单提供。出现原生提示时让出绘制区域。跳过该帧 GX 重放，防止原版多边形被重新写入。BattleCommandBounds 从上屏扣除宽屏边距，将底部 19 行换算为交换链像素交给 UiBridge。调试先核对 IsCommandPlate，再检查 IsCommandPart 和画面边距。
FrameRenderer.Submit 在 battleBar.Enabled 且 SkillMenu.Battle 时跳过 DrawSkillMenu，包含列表为空和切换中的帧，页码由扩展战斗指令显示。地图、强度和未开启扩展指令时保留副职分页。

## Android 直通 Hw3D 与纯图形双阶段合成（HwComposite）

为消除 Adreno 640 等瓦片 GPU 上 `Hw3DPack`、`CmdCopyImageToBuffer` 搬运以及 `DrawFrameFast` Compute `RWTexture2D` 离散写入瓶颈，`FrameRenderer.HwComposite.cs` 实现了面向硬件 3D 的纯图形合成路径（默认 `HwCompositeEnabled = false`，PC 端保持不变；Android 端默认与 `Hw3DEnabled = true` 同步开启，可用 `--ez hwcomp true/false` 诊断切换）：

- **直通 Hw3D（`FrameRenderer.Hw3D.cs`）**：启用 `directComposite` 且非 `hw3dcheck` 时，跳过 `Hw3DPack` 全屏打包通道与 `_renderingBuffer` 回拷，由后续片元着色器直接按 `ShaderReadOnlyOptimal` 采样 `_hw3dColor[0..2]`；当引擎 A 所有扫描行 `BG0HOFS == 0` 时，左右宽屏边距窗口（`wi=1/2`）同步缩小 `RenderArea`、`Scissor` 与顶点 X 剔除范围至 32px 对齐的可见边距条带，保持 `Viewport` 全幅不变以维持 NDC 映射一致。
- **Pass A（`Shaders/HwResolve2D.frag.slang` → `HwResolve2DFrag.spv`）**：复用 `Hw3DPackVert.spv`，在 1× 原生分辨率上将 CPU 预打包的行信息缓冲（`HwCompLineInfo`，384×48B）、`_bgPlaneBuffer`、`_objPlaneBuffer` 与按需在 CPU 解码的宽屏边距 BG 缓冲（`SuppliedColumns != 0` 时才解码）合成为两张 `R8G8B8A8Unorm` MRT（`rt0`: `flat2D/63` 与混合模式编码 `0..6`；`rt1`: `top2D/255` 与附加参数）。
- **Pass B（`Shaders/HwComposite.frag.slang` → `HwCompositeFrag.spv`）**：在完整输出分辨率下直接写入 `_output` GMEM 颜色附件（`FinalLayout = TransferSrcOptimal`）。纯 2D 像素（`mode == 0`）直接返回 `rt0.rgb`；含 3D 像素按 `mode 1..6` 读取 `_hw3dColor[0..2]` 并执行完整 DS 混合与 `MasterBright`。
- **回退条件**：涉及 `hw3dcheck`、`doCapture`、`CoveredLayers != 0`、`displayMode == 2`（VRAM 显示模式）、`Scrolled`/`Cropped` 布局、`margin > 96` 或 Compute 3D 时自动回退到既有 `Hw3DPack + DrawFrameFast/DrawFrame` 路径。修改两个 `.frag.slang` 后需用 `C:/Games/MM3/work/slang/bin/slangc.exe ... -target spirv -entry main -O2 -g0 -o C:/Games/MM3/work/<Name>.spv` 编译并覆盖回 `Shaders/`（规避 ACL 写入限制）。
- **待验证事项**：已在小米平板 5（Adreno 640）接入真机对照测试，后续需继续覆盖更多场景（战斗半透明特效、VRAM 显示模式、宽屏边距滚动、`BG0HOFS != 0` 地图）验证画面一致性。
