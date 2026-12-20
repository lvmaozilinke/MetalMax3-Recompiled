# Android P2-B2 结果：独立前置 OBJ Pass（DrawObj）+ 快路径闭环（ANDROID_P2B2_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 时间：2026-12-15 16:28~16:45。基线：`ANDROID_P2B_RESULT.md`（`dfa6a6b`）。
> 约束：未修改 `Frame.slang`、`DrawFrame_NoInt64.spv`、`CpuScanline.cs`、`Rasterize`。

## 1. Commit 列表与改动文件

| Commit | 内容 | 文件 |
|---|---|---|
| `bfbe32d` | 新增 `DrawObj.slang`/`DrawObj.spv`（30,840B），独立前置 OBJ pass 写 384KB `objPlane`；`DrawFrameFast` 改为解包 `objPlane`（不再 stub OBJ），`DrawFrameFast.spv` 41,536B；`RunShader` 先 Dispatch DrawObj → Compute barrier → Dispatch DrawFrameFast；任一管线失败自动回退原 `DrawFrame`；打印两者创建耗时 | `runtime/NDSRenderer/Shaders/DrawObj.slang`、`DrawObj.spv`、`DrawFrameFast.slang`、`DrawFrameFast.spv`、`NDSRenderer.csproj`、`FrameRenderer.cs` |

- `objPlane` 复用 binding 5（原 `diagRecords`），384KB 设备本地 `RWStructuredBuffer<uint>`，每像素 1 个 uint32：`bit0-14 BGR555、bit15-17 priority、bit18 semiTransparent、bit19-23 bitmapAlpha、bit24 inObjectWindow、bit31 valid`。
- DrawObj 快速空行跳过：`DISPCNT bit12 == 0` 或该行 4 个 objectLines 位图全 0（并检查 isBelowJoin 对端第 191 行）时直接写 0 返回，不执行 `PrepareVram`；有对象时才 `PrepareVram(line)` 与 `ObjectPixelAt`（普通/仿射/半透明/OBJ Window 均沿用原实现）。
- 路由条件新增 `_hasObjPipeline && _hasObjPlaneBuffer && parameters.Scale == 1 && (DebugFlags & 2u) == 0`；DrawObj 或 DrawFrameFast 缺失即回退原 `DrawFrame`。

## 2. `.spv` 体积矩阵与创建耗时

| Shader | 参数 | -O0 | -O1 | -O2 |
|---|---|---|---|---|
| `DrawFrameFast`（含 OBJ 解包） | `-DMM3_NO_INT64=1 -DMM3_OPT_WITH_NOINLINE -DMM3_INLINE_LEVEL=2` | 44,832 | 58,700 | **41,536（采用）** |
| `DrawObj` | 同上 L2 | 32,008 | 60,256 | 52,952（>45KB） |
| `DrawObj` | L1 | 30,840（L0 31,452） | 60,048 | 52,952/52,940（>45KB） |
| **DrawObj 最终采用** | L1 | **30,840** | 60,048 | — |

- 选择：`DrawFrameFast` 用 **-O2 L2（41,536B）**；`DrawObj` 用 **-O0 L1（30,840B）**（-O1/-O2 均超 45KB 门控）。
- 真机管线创建日志（CoreCLR）：
```
pipeline ok: DrawFrameFast
DrawFrameFast pipeline create: 189.3 ms
pipeline ok: DrawObj
DrawObj pipeline create: 1.3 ms
```
均创建成功、无 Vulkan 错误。

## 3. 7 文字层 `polys>=200` 冻结同轮 A/B

**未完成**：本轮未能捕获到 `kindsB=1/1/1/1` 且 `polys>=200` 的冻结窗口（16:36~16:41 采样均为 `polys=0~1` 的地图/菜单）。因此没有 B2 版本在目标重场景的 `skip 32` / 总 GPU 中位数；P2-B 的无 OBJ 数据（28.2→4.6ms）不能用于 B2 结论。该表缺测。

## 4. 含可见 OBJ 的截图正确性

- 16:39 当前构建冻结截图 `fast2d false` vs `true`（8 像素网格，RGB 差 >12）：
  - **diff = 0.12%**（64000 采样点），≤0.2%。
- 但采样场景 `polys=0~1`，**未确认屏幕上有明显可见精灵/角色/图标**；因此“精灵轮廓、半透明、优先级遮挡、窗口裁剪与原版一致”的专项核查**尚未完成**。当前只能证明新 OBJ pass 在测试画面中未造成可见差异且路由 100% 命中。

## 5. 默认全开动态数据（CoreCLR，polys=0~1 地图/菜单）

目前构建 `fast2d=true` 时 `perf:` 观测：
```
16:40:15 gameFps=54.8 gpuAvg=14.7 gpuP95=20.7 gpuFrames=8 fast2d=100%
16:40:16 gameFps=55.0 gpuAvg=15.6 gpuP95=18.2 gpuFrames=17 fast2d=100%
16:40:17 gameFps=52.0 gpuAvg=16.6 gpuP95=17.9 gpuFrames=9 fast2d=100%
```
- `gameFps 45~60`、`gpuAvg 11~19`、`gpuP95 15~33`、`gpuFrames 3~17`、`fast2d=100%`（偶有 0% 是切换瞬间/旧帧）。
- 未做同场景 `fast2d false` 的完整 A/B（本轮窗口已结束）；P2-B 在 26-poly 场景的数据：fast2d off `gameFps 19~23.3/gpuAvg 37.7~58.7`，on `21.2~24.6/40.8~49.1`，仅供参考。

## 6. 崩溃排查与稳定性

- P2-B 曾在 16:18 冻结 A/B + 截图过程中出现一次 `libcoreclr.so` 内崩溃（`fast2d_on.png` 0 字节）。本轮检查 `FrameRenderer.cs`/`AndroidHost.cs`：
  - 未发现托管数组未固定就直接传原生 Vulkan 的路径：`_frame/_staging` 均通过 `fixed`/`Span` 在 CopyTo/映射范围内使用；
  - `freeze` 只让模拟线程在 `OnFrameFinished` 里 `Thread.Sleep(4)` 自旋等待，广播由主线程改静态 bool，无显式悬空指针。
  - 未找到明确可复现 bug；该崩溃更像 CoreCLR 实验运行时在冻结/截图下的偶发问题，记录但未修复。
- 当前（B2）构建在 16:39~16:41 的启动、菜单采样与两次冻结截图期间**未崩溃**（约 2 分钟），但**未完成含战斗/地图切换/音频的连续 2 分钟实玩验收**。

## 7. 结论与缺口

- 架构目标已落地：OBJ 从 `DrawFrameFast` 拆成独立 `DrawObj` pass（30,840B）+ `DrawFrameFast` 解包（41,536B），两者均 ≤45KB、创建成功、`fast2d=100%`；静态截图 diff 0.12%。
- **未闭环的部分**：
  1. 未在 7 文字层 `polys>=200` 重场景做冻结 A/B；
  2. 未在确认有可见 OBJ 的场景做截图 diff 与精灵/半透明/遮挡专项核查；
  3. 未做默认全开同场景 `fast2d false/true` 完整动态 A/B；
  4. 未完成 2 分钟连续实玩；CoreCLR 偶发崩溃根因未明。
- 下一步：进入有大量 OBJ 的大地图/战斗场景补测 2D 净耗时与截图；若发现 OBJ 错色/缺失，按打包位定义（尤其 bitmapAlpha/半透明/OBJ Window）逐字段核对。

## 8. 追加：用户手动重场景核验（16:47~16:53，未重建/未改代码）

### 8.1 动态 A/B（不加 freeze/skip，10 秒稳态，含 `polys 219~323` 的 3D+7 文字层场景）

`fast2d=true` 采了两轮（穿插在 false 前后），`fast2d=false` 一轮；每轮 10 秒，取 `perf:` 中位数：

| 指标 | `fast2d=false` | `fast2d=true` 第1轮 | `fast2d=true` 第2轮 |
|---|---|---|---|
| `gameFps` | 21.4 | 23.8 | 23.2 |
| `gpuAvg` | 75.3ms | 43.1ms | 49.0ms |
| `gpuP95` | 87.3ms | 51.2ms | 56.1ms |
| `gpuFrames` | 15 | 20 | 26 |
| `polys` 中位数 | 219 | 219 | 219 |
| `fast2d` 命中 | 0% | 100% | 100% |

原始动态日志中 `polys` 在 219/228/314/323 间波动，`gameFps` 单秒范围：`true` 为 18.1~27.7，`false` 为 18.7~25.8；`gpuAvg` 单秒范围：`true` 为 42.0~62.3，`false` 为 72.2~76.9。结论：在该重场景，`fast2d=true` 将 `gpuAvg` 中位数从约 75ms 降到约 43~49ms，`gpuFrames` 从 15 提到 20~26，`gameFps` 中位数从 21.4 提到 23.2~23.8；但此时模拟/切换侧仍主导整体帧率，GPU 收益未完全转化成 gameFps 翻倍（与 P2-C 的 CoreCLR 活跃时间拆账一致）。

### 8.2 冻结 A/B 与截图：本次采集无效（如实记录）

- 动态 A/B 完成后执行冻结 A/B 时，设备焦点已离开游戏（`mCurrentFocus=com.miui.home/.launcher.Launcher`），App 随后进程不存在（`pidof` 为空）；采集到的 `gpuWaitMs` 全为 0~1ms、`fast2d=0%`，说明当时没有实际渲染帧，**这批冻结数据与截图不可用于核验**。
- 因此本轮没有取得重场景的冻结 `skip 32` 2D 净耗时、总 GPU 中位数，也没有取得重场景下 `fast2d false/true` 的截图 diff 或 OBJ 精灵专项核查（之前 0.12% 的截图来自 `polys=0~1` 场景，不能代表可见 OBJ 重场景）。
- 发现进程已不在后，只能重新 `am start` 拉起 App；已按要求发送 `--ez freeze false --ei skip 0 --ez resetdebug true` 恢复正常状态。**没有重新构建，也没有修改代码。**
- 结论：用户手动重场景的**动态 A/B 已闭环**（上表），**冻结 A/B 与可见 OBJ 截图核验仍未完成**，需要在 App 保持前台、场景不切换的情况下重测（先发送 `--ez freeze true --ei skip 0 --ez fast2d true` 并确认仍有 `perf:` 更新后再采）。
