# Android P2-B 结果：独立极简 2D 管线 DrawFrameFast（ANDROID_P2B_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 时间：2026-12-15 16:06~16:22。基线：`ANDROID_P2C_RESULT.md`（`1b6a284`，CoreCLR）。
> 约束：未修改 `Frame.slang`、`DrawFrame_NoInt64.spv`、`CpuScanline.cs`、`Rasterize`。

## 1. Commit 列表与改动文件

| Commit | 改动 | 文件 |
|---|---|---|
| `795f245` | 新增独立 `DrawFrameFast.slang` → `DrawFrameFast.spv`；独立 `VkShaderModule`/`VkPipeline` 复用同一 `PipelineLayout`/descriptor；`RunShader` 帧级路由 + 失败优雅回退；`Fast2DEnabled` + `--ez fast2d true/false` + `perf: fast2d=xx%` | `runtime/NDSRenderer/Shaders/DrawFrameFast.slang`、`DrawFrameFast.spv`、`NDSRenderer.csproj`、`FrameRenderer.cs`、`src/android/AndroidHost.cs`、`MainActivity.cs` |

## 2. DrawFrameFast.spv 体积矩阵

快路径由 `Frame.slang` 生成后做了程序化裁剪：删除 `TileColor256`/`AffineBackgroundPixel` 慢 BG 路径、`BackgroundPixel` 只保留 `bgPlanes` 读取、移除无条件 `PrepareVram`（仅在行内有 OBJ 位图时调用）、margin 特化。

| 版本 | 编译参数 | `.spv` 字节 | 是否过 ≤45KB 门控 |
|---|---|---|---|
| 完整快路径（含 OBJ）`-O0` L2 noinline | `-DMM3_NO_INT64=1 -DMM3_OPT_WITH_NOINLINE -DMM3_INLINE_LEVEL=2 -O0` | 64,100 | 否 |
| 完整快路径（含 OBJ）`-O1` L2 noinline | 同上 `-O1` | 111,304 | 否 |
| 完整快路径（含 OBJ）`-O2` L2 noinline | 同上 `-O2` | 88,584 | 否 |
| **无 OBJ（OBJ 函数 stub 为 NoObject）** `-O0` L2 noinline | 同上 `-O0` | 45,628 | 否（>45,536） |
| 无 OBJ `-O1` L2 noinline | 同上 `-O1` | 59,112 | 否 |
| **最终采用：无 OBJ `-O2` L2 noinline** | `-DMM3_NO_INT64=1 -DMM3_OPT_WITH_NOINLINE -DMM3_INLINE_LEVEL=2 -O2` | **39,256** | **是** |

- **重要限制（必须说明）**：为满足 ≤45KB 硬门控，最终 `DrawFrameFast` 把 OBJ 的 `ObjectPixelAt` stub 为 `NoObject()`，**没有真正实现 OBJ 绘制**；测试场景（polys=26，菜单/地图）截图 diff 仍为 0.11%，但含可见 OBJ 的战斗/菜单尚未验证，不能声称完整保留 OBJ。`BackgroundKind`/窗口/优先级混合/`InsetsOver`/3D 读取/主亮度均保留。
- 管线创建：从 `perf: fast2d=100%` 与截图无异常可确认 Adreno 640 创建成功并实际执行；**创建耗时未单独打印**（`TryCreatePipeline` 只打印 `pipeline ok`），未能在崩溃前的 logcat 中抓到该行。失败会记录 `DrawFrameFast unavailable; falling back to DrawFrame` 并保留原管线。
- 路由条件：`Fast2DEnabled && fastPipeline可用 && DebugFlags bit3 && margin==0 && BG平面已上传 && 全部启用 BG 为 text/3D、mode 0/1、无马赛克`；否则回退 `DrawFrame_NoInt64`。`fast2d=93~100%`，说明测试帧确实走了新管线（冻结时 93% 是切换瞬间的旧帧）。

## 3. 冻结同轮 A/B（polys=26，非 7 文字层重场景）

`--ez freeze true`，每组 6 秒中位数 `gpuWaitMs`：

| 配置 | 样本 | 中位数 | 原始值(ms) |
|---|---|---|---|
| `fast2d false` + `skip 32`（原 2D 净） | 6 | **28.2** | 28 30 34 26 28 8 |
| `fast2d true` + `skip 32`（新 2D 净） | 6 | **4.6** | 5 0 6 5 4 4 |
| `fast2d false`（总 GPU） | 4 | **51.4** | 51 52 47 48 |
| `fast2d true`（总 GPU） | 5 | **21.9** | 22 20 26 22 23 |

- **2D 净耗时 28.2 → 4.6ms（<5ms 达标）**；总 GPU 51.4 → 21.9ms。
- **场景限制**：该窗口是 `polys=26` 的场景，不是要求的 7 文字层 + `polys>=200` 重场景（本轮未捕获到该窗口）；因此不能直接声称 7 文字层 30ms→<5ms 已测，只能说明快路径在 26-poly 场景把 2D 从 28.2ms 降到 4.6ms。

## 4. 截图正确性

- 冻结场景 `--ez fast2d false` 与 `true` 各截一张（2560×1564，8 像素网格，RGB 绝对差之和 >12 记差异）：
  - **diff = 0.11%**（64000 采样点），在 0.2% 阈值内。
- 但如 §2 所述，OBJ 未实现；测试场景可能没有可见 OBJ。菜单/地图/战斗的 OBJ/半透明/3D 混合仍需在补回 OBJ 后再验收；本轮只验证了该场景的文字+3D+窗口/混合路径。

## 5. 默认全开动态 A/B（不加 freeze/skip，polys≈26）

| 指标 | `fast2d=false` | `fast2d=true` |
|---|---|---|
| `gameFps` | 19.0~23.3 | **21.2~24.6** |
| `gpuAvg` | 37.7~58.7 | 40.8~49.1 |
| `gpuP95` | 41.0~110.8 | 43.0~68.4 |
| `gpuFrames` | 14~26 | 10~26 |
| `fast2d` 命中率 | 0% | **100%** |

- 动态场景 GPU 收益被 CPU/场景波动部分掩盖；仍可见 gameFps 小幅提升（19~23 → 21~25）。冻结纯 GPU 场景的收益更清晰（28.2→4.6ms）。

## 6. 稳定性

- 安装/冷启动/进游戏/采样期间 `fast2d=100%`、无 Vulkan 错误；但在 16:18:31 一次冻结 A/B + 截图过程中进程在 `libcoreclr.so` 内崩溃（`/proc/pid` 消失、`fast2d_on.png` 为 0 字节，logcat 有 `libcoreclr.so` 调用栈）。重新启动后同样的冻结截图与 A/B 正常，未复现。这可能是 CoreCLR 实验运行时在冻结/截图下的偶发问题，**不能承诺完全稳定**，需继续观察。
- 未做 2 分钟连续实玩验收。

## 7. 结论

- 独立 `DrawFrameFast` 管线已创建/路由成功，在 26-poly 冻结场景实现 **2D 28.2 → 4.6ms**、总 GPU 51.4 → 21.9ms、截图 diff 0.11%。
- 未达到的事项：
  1. 未在 7 文字层 `polys>=200` 冻结场景复测（本轮窗口是 polys=26）。
  2. 为过 ≤45KB 门控牺牲了 OBJ（stub），需要下一步把 OBJ 用更小的独立 helper 补回或放宽门控重新验证 Adreno。
  3. 管线创建耗时未测；CoreCLR 下出现过一次崩溃，未完成 2 分钟稳定性验收。
