# Android 硬件 3D 阶段 2 结果（ANDROID_HW3D_P2_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 基线：`ANDROID_HW3D_P1_RESULT.md`（阶段 1 硬件 3D 已通过性能验证：纯 3D 45.2→2.3ms、全渲染 43.3→6.9ms）。
> 本轮约束：未改动原 Compute 3D / 2D 着色器；全程未使用 `--ez freeze true`。

## 1. 结论（未完成阶段 2 主目标）

**本轮没有达到“带 NDS 纹理 Atlas 缓存 + 全量程 Alpha 混合 + 真实 RGB 对齐”的阶段 2 目标。** 关键阻塞是 Adreno 640 拒绝 `Hw3DPack` 计算管线：

| 尝试 | `Hw3DPack.spv` | 结果 |
|---|---|---|
| 采样图像 `Texture2D.Load`，`-O2` | 2,088B | `vkCreateComputePipelines failed for Hw3DPack: ErrorUnknown` |
| 采样图像，`-O0` | 2,176B | 同样 `ErrorUnknown` |
| 存储图像 `RWTexture2D`，`-O2` | 2,096B | 同样 `ErrorUnknown` |

因此全量程 (`r6/63, a5/31`) + `Hw3DPack` 两步闭环无法上机，原 `Hw3D` 一度因此整体初始化失败。为避免破坏阶段 1 硬件 3D，已回退到阶段 1 的 `CmdCopyImageToBuffer` 与 `a5/255` 字节输出；`Hw3D` 恢复可创建（日志：graphics pipelines create 1.2ms，resources ready 2.9ms）。

未实现：NDS 纹理全格式解码、Atlas 缓存/上传、`Hw3D` 贴图采样与调制、Fog、AlphaTest 的完整语义、`translucent write` 按 bit11 分发、以及真实贴图下的 RGB 对齐。

## 2. 提交与代码改动

| Commit | 改动 |
|---|---|
| `eecdc13` | 实现升级版 `hw3dcheck`（非清屏轮廓 IoU、bbox、`rgbMAE`、`nonClearRgbMAE`、`matchRate`、top5 差异像素）与 `hw3d-stats` 校准（flags 用 header3 bit5/6/7、wire=alpha0、按 TextureParameters 真实宽高累加 RGBA）；尝试的 `Hw3DPack`（.slang/.spv）因 Adreno 拒绝已删除并回退 |

- `Hw3DVert.spv` 1,004B；`Hw3DFrag.spv` 1,636B；`Hw3DPack.spv` 未保留（尝试版本 2,088/2,176/2,096B）。
- 当前部署的是**阶段 1 硬件 3D**（顶点色、无贴图、`a5/255`）+ 新的自检/统计代码；`hw3d` 默认 `false`。

## 3. 本轮重场景实测：未取得有效完整数据

- 已自主通过 `am start` + `input tap/keyevent` 进入 `polys=219~324` 重场景。
- 4 组 A/B 仅第 1 组（`skip128, fast2d false, hw3d false`）采到有效数据：`gameFps` 中位 22.8、`gpuAvg 41.7ms`、`gpuP95 52.9ms`、`gpuFrames 26`、`polys 219`。
- 切到 `hw3d true` 的组 2 期间 App **进程退出**（随后 `pidof` 为空、无 `perf` 日志），组 3/4 与后续 `hw3dcheck`/截图/1 分钟稳定性均无法执行。退出原因本轮未定位；阶段 1 同场景 `hw3d true` 曾稳定运行并得到 2.3ms / 6.9ms，因此不能排除本轮实验代码/场景切换或 CoreCLR 偶发退出的影响。
- 因此本报告**不提供**阶段 2 的 4 组 A/B、升级版 `hw3dcheck` 实测值、真实 RGB 误差、截图 diff 或 1 分钟稳定性数据；这些必须等 `Hw3DPack` 替代方案/崩溃定位完成后重跑。
- 阶段 1 的旧数据仍有效（见 `ANDROID_HW3D_P1_RESULT.md`）：4 组 A/B、`hw3d-stats`、截图 mode0/mode1 均来自 commit `0a697b1`/`6e9dc2f` 的版本。

## 4. 后续建议

1. **绕开 `Hw3DPack` 管线**：可先用已验证的 `CmdCopyImageToBuffer` 把 RGBA8 拷到 192KB staging/device buffer，再用一个**纯存储缓冲**的轻量计算着色器（不采样图像）打包 `Output3D`，或直接在 CPU 端把 RGBA8 打包后上传；这样可避开 Adreno 对图像采样 compute 的 `ErrorUnknown`。
2. 若坚持采样图像方案，需要进一步隔离是 `Texture2D/RWTexture2D`、入口点还是 descriptor layout 导致；可先用最简 “读图像写常量” shader 单独验证管线创建。
3. 在 `Hw3DPack` 可用后再切全量程 `r6/63`、`a5/31`；在贴图 Atlas 实现前，`hw3d` 仍应保持默认关闭。
4. 下一轮先复现并修复 `hw3d true` 在重场景的进程退出（检查本轮 stats/check 代码是否引入越界或与 `_renderingBuffer` 生命周期有关），再重跑 4 组 A/B 与 1 分钟稳定性。
