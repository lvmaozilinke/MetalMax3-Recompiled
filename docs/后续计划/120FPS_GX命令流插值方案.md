# 120FPS 模式（方案 A：GX 命令流矩阵插值）设计与进度

> 目标：让《重装机兵 3》的 3D 画面（大世界 / 战车 / 人物 / 战斗）在高刷新率显示器上真正丝滑 120FPS，
> 且**不再出现旧版逐顶点插值的重影 / 闪烁**。
> 参考实现：`C:\Users\WETALWAX\Documents\重装机兵3优化\tool\FFCCEOT-Recomp`
> （`runtime/src/gx_stream.cpp`、`gx_match.cpp`、`gl_between.cpp`，文档 `docs/ARCHITECTURE.md` §5.3）。

## 1. 为什么旧实现会闪烁

旧版「路线 1 Phase 3」在相邻两帧之间做**逐多边形 / 逐顶点配对插值**（`FrameInterpolator`，已删除）：

- 两帧之间物体数量、绘制顺序、顶点索引一变（进战斗、物体出现/消失、骨骼动画换 pose），配对就会错位；
- 即使配对成功，两个不同 pose 的顶点直接线性插值，会让物体在中间帧出现「重影 / 收缩 / 穿模」。

方案 A 完全放弃顶点插值：**顶点、纹理坐标、多边形拓扑永远来自同一帧的命令流**，
只在命令流里替换**矩阵参数**（位置 / 旋转 / 缩放 / 骨骼矩阵），因此从原理上不可能产生重影。

## 2. 原理与数据流

```
GeometryEngine（模拟线程，60Hz）
  └─ 录制每帧 GX 命令流 + 帧首完整几何状态快照        → GxSceneSnapshot
                    │  Video.FrameFinished → FrameRenderer.Submit
                    ▼
GxInterpolator（对齐 + 计时）
  ├─ 分块（按矩阵模式/纹理/调色板/多边形属性切块）+ 加权 LCS 对齐
  ├─ 相机切镜检测 / 物体矩阵跳变检测
  └─ 每帧只算一次 GxMatchPlan
                    │  渲染线程（120Hz，每次呈现）
                    ▼
GxCommandMatcher.Blend(prev, curr, plan, α)        α: 0 = 上一帧, 1 = 当前帧
  └─ 输出「当前帧命令流 + 混合后的矩阵参数」
                    ▼
GxReplayer.Replay(startState, blendedEntries)      ← 独立重放器，零副作用
  └─ 顶点表 / 多边形表 / 边距表
                    ▼
FrameRenderer：排序 → 就地写回 _frame 多边形区（动态渲染头）→ 上传 → 执行光栅化 shader
```

关键点：

1. **录制**：`GeometryEngine.Execute()` 里每条命令都会进录制缓冲；帧首第一命令执行前拷贝全部状态
   （矩阵 / 矩阵栈 / 模式 / 灯光 / 顶点颜色 / 纹理坐标 / 视口 / 1-dot 深度 / 矩阵 IsKnown 位等）。
   录制关闭时热路径只有一次静态 bool 判断。
2. **对齐**：两帧 opcode 完全一致时直接整段对齐；否则按「矩阵设置起点」分块，用按 entry 数加权的 LCS
   对齐，只混合 entry 数一致的对齐区间，未对齐区间原样取当前帧。
3. **矩阵混合**：
   - 物体矩阵：3×3 部分做极分解拆成「旋转 × 缩放/剪切」，旋转按四元数**最短弧 SLERP**，缩放/剪切与平移线性插值；
   - 相机、投影、纹理矩阵：逐元素线性插值（与 RT64 一致，相机逐元素视觉更好）；
   - 转角 > 120°、缩放/剪切变化 > 0.5、平移 > 16 单位：视为瞬移 / 切镜，保持当前帧不混合；
   - 相机矩阵跳变 = 整帧切镜，本帧直接显示真实帧。
4. **重放**：`GxReplayer` 是几何引擎的逐位等价独立实现（不读写引擎静态状态、不碰中断/DMA），
   把混合后的命令流重放成多边形表；渲染线程每次呈现只重放一次。
5. **渲染**：混合结果写回 `_frame` 的多边形区（主列表 + 边距列表动态排布），
   同时改写 5 个渲染头字（数量 / 偏移）并上传「渲染头 + 多边形区」；`SortPolygons` 保证 2x/4x 下的
   包围盒与扫描线剔除参数同步刷新。
6. **α 与节奏**：`α = (now - 当前场景提交时刻) / 场景间隔`，主循环按 120Hz 节拍呈现，
   于是每个 60Hz 游戏帧之间会插入 1 帧中间姿态：α ≈ 0、0.5、1.0 交替 → 每帧画面都前进半帧，
   运动速度不变、延迟仅 1 帧（与 60fps 插值模式相同）。
7. **间隔门限**：`4ms < 场景间隔 < 66.7ms` 才插值；更短（同一 VBlank 内追帧）或更长（载入 / 暂停 / 菜单跳变）
   直接显示真实帧并重置间隔平滑，避免跨场景「涂抹」。

## 3. 代码位置

| 文件 | 职责 |
| --- | --- |
| `runtime/NTRModern/GxCommandStream.cs` | `GxEntry` / `GxStartState` / `GxSceneSnapshot` 数据结构 |
| `runtime/NTRModern/GeometryEngine.cs` | GX 命令录制开关、录制缓冲、帧首状态捕获 |
| `runtime/NTRModern/GeometryEngine.Polygons.cs` | Swap 时打包快照并挂到 `RenderingGxScene` |
| `runtime/NTRModern/GxReplayer.cs` | 几何引擎的逐位等价重放器（约 1700 行） |
| `runtime/NDSRenderer/GxCommandMatcher.cs` | 分块 / LCS / 跳变 / 极分解 / SLERP / 混合；`GxInterpolator` 会话状态 |
| `runtime/NDSRenderer/FrameRenderer.Gx.cs` | Submit 钩子、回放校验、混合帧写入与上传、调试探针 |
| `runtime/NDSRenderer/FrameRenderer.cs` | `PrepareInterpolatedFrame` 接入方案 A |
| `src/host/Program.cs` | 120Hz 软限帧主循环、开关落地、调试环境变量 |

## 4. 开关与调试环境变量

| 开关 | 说明 |
| --- | --- |
| 设置界面「120 FPS 模式（实验性）」 | 即时生效，持久化在 `settings.ini` 的 `video.fps_120_experimental` |
| `MM3_INTERP=1` | 命令行强制开启 120FPS 模式（等价于设置开关） |
| `MM3_GX_VERIFY=1` | **回放校验**：每帧把当前命令流原样重放，与真实几何引擎产物逐字段比对并输出统计 |
| `MM3_GX_PROBE=<dir>,<frame>` | 指定帧采集 α=0/0.25/0.5/0.75/1 的一组截图（需 `MM3_INTERP=1`） |
| `MM3_GX_PROBE_MOTION=<dir>,<startFrame>` | 自动等待「真正有运动」的场景（相机/多物体矩阵变化 ≥12 条）再采集 α 序列 |
| `MM3_GX_DUMP_PRESENTS=<dir>,f<frame>,<count>` | 从指定模拟帧开始，按实际呈现顺序连续保存 `count` 张已呈现画面（验证 120Hz 输出节奏） |
| `MM3_GX_INTERP_MIN_MS` / `MM3_GX_INTERP_MAX_MS` | 覆盖可插值间隔门限（调试用） |
| `MM3_AUTOPRESS=<start>:<period>:<tokens>` | 无人守测试按键脚本，token 支持 `a/start/up/down/left/right/wait`、`x*重复`、`+x`（长按） |
| `MM3_CAPTURE_EVERY=<n>` | 无人守模式每 n 帧连续截图 |

## 5. 验证方法与结果

### 5.1 回放校验（正确性，逐字段）

`MM3_GX_VERIFY=1` 把每帧录制的命令流交给 `GxReplayer` 原样重放，与真实引擎写入
`VideoFrame.RenderingInput` 的顶点 / 多边形 / 边距列表逐字段比较（顶点所有字段、多边形属性、
顶点索引、深度、归一化 W）。

实测（无人守自动跑片头 → 3D 场景，共 2005 个场景）：

- 累计 **2005 个 3D 场景、796,210 个顶点、250,000 个多边形**逐字段 100% 一致（0 失败）；
- 单场景规模最高 **23,648 条 GX 命令 / 692 个多边形**；
- 单次重放耗时：Debug 构建小场景 ~0.1ms、大场景 ~2ms；**Release/R2R 实测 0.14 ~ 0.55ms/次**。

### 5.2 插值画面连续性（运动场景）

`MM3_GX_PROBE_MOTION` 找到相机/物体真实运动的一帧后，固定同一对 prev/curr 场景，
分别按 α=0/0.25/0.5/0.75/1 重放并截图：

- 顶点指纹 `vhash` 随 α 单调变化（0 → 0.25 → 0.5 → 0.75 各不同），说明混合矩阵确实在产生中间姿态；
- 画面序列逐帧平滑过渡，无「隔帧跳变 / 重影」。

### 5.3 120Hz 输出节奏与性能（Release R2R，4x 3D 内部倍率）

- 主循环实测 **模拟 60.0 FPS / 呈现 120.0 FPS**（`MM3_GX_STATS=1` 的 `[GXSTATS]` 日志）：
  游戏逻辑速度不变，3D 画面每个游戏帧被拆成两次呈现（α ≈ 0 与 α ≈ 0.5 交替）。
- `MM3_GX_DUMP_PRESENTS` 连续抓取实际呈现帧：真实 3D 运动场景相邻呈现帧差异约 3~4（灰度平均绝对差），
  且各步均匀，无重复帧、无隔帧大跳。
- 插值路径开销：每次呈现的重放平均 **0.14 ~ 0.55ms**，主线程仍稳定在 120Hz。

### 5.4 交叉场景保护（防闪烁）

对齐后如果两帧其实是「不同场景」（例如切到菜单、载入、UI 界面），直接混合会闪。已加三重保护：

1. 相机切镜检测（相机矩阵跳变 → 整帧不混合）；
2. 命令流结构相似度：对齐覆盖率 < 80% 不混合（慢帧场景额外要求两帧命令数比例 0.8~1.25）；
3. **多边形数量合理性**：混合重放出的主/边距多边形数与实帧相差超过 `max(8, 20%)` 时，
   放弃本帧混合、精确恢复实帧 —— 宁可少一帧插值也绝不闪烁。

## 6. 已知限制 / 后续

- 2D 层（HUD、文字、下屏、亮度渐变）仍按游戏 60Hz 更新，这是与参考实现一致的行为。
- 场景切换、载入、暂停恢复的瞬间显示真实帧（不做跨场景混合）。
- 120FPS 依赖交换链 Mailbox/Immediate 呈现模式；驱动不支持时回退 FifoKhr（锁 60Hz）。
- 120FPS 会使 3D 光栅化 GPU 负载翻倍；4x IR + 大场景若 GPU 吃紧，可降低 3D 内部倍率。
- 可继续优化：录制缓冲复用减少 GC、2D 亮度渐变混合、按显示器实际刷新率自适应目标帧率、
  对象 ID 标记（RT64 风格）替代矩阵启发式配对。
