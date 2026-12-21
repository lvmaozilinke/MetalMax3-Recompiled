# Android P3-A 结果：3D Rasterize 双 Pass 拆解（ANDROID_P3A_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 基线：`ANDROID_P2B2_RESULT.md`（`b21096d`）。
> 约束：未修改 `Rasterize.slang`、`Rasterize_NoInt64.spv`、`Frame.slang`、`DrawFrame_NoInt64.spv`。

## 1. 结论

**本次未完成 `RasterizeSetup.spv` / `RasterizeShade.spv` 的双 Pass 实现，也没有可上机的拆分版本、`fast3d` 开关或 A/B 数据。**

尝试后确认：按“Setup 写全局 spanBuffer、Shade 读回”的拆分在当前代码结构下不是简单的文件切开，且 **45KB 硬门控在 Shade 侧很难满足**。为避免把错误/超限 shader 部署上机，本轮停在可编译性/体积可行性分析，未提交代码，设备上保持原 `Rasterize_NoInt64.spv`（91,024B `-O0`）兜底。

## 2. 拆分障碍与实测/估算数据

### 2.1 结构耦合

`Rasterize.slang` 的 `Rasterize`（约 1055–1426 行）把两阶段放在同一个 workgroup 调用内：

- Stage A（tid<64）：Y 剔除 + `SetupSpan` → 写 groupshared `batchSpans[64]` + `batchActiveMask`；
- Stage B（256 线程/行）：按 batch 递增消费 `batchSpans`，在该 invocation 的 `Layers` 中**跨所有 batch 累积**，最后统一写回 `rendering`；
- 因为 `Layers` 在 batch 之间累积，不能把每个 batch 单独派发到独立 group（会产生跨 group 写竞争）；Shade 必须仍是“一行一个 256 线程组 + 循环所有 batch”，并在循环里从全局 `spanBuffer` 把本批 span 重新装回 groupshared 才能复用现有 Stage B 代码。

### 2.2 `spanBuffer` 估算

`CachedSpan`（`Rasterize.slang:59-85`）共有 **24 个 int/uint 字段 = 96 字节**（polygon/attributes/flags、xstart/xend/wl/wr/zl/zr、colorL0-2/R0-2、texCoordL0-1/R0-1、left/rightLength、left/rightCoverage、edgeFillFlags）。

按“每窗口 × 每行 × 每多边形一个 span”布局：

| 最大多边形数 | 布局（3 窗口 × 192 行 × MaxPolygons × 96B） | 大小 |
|---|---|---|
| 384 | 3×192×384×96 | **21,233,664 B ≈ 20.25 MB** |
| 512 | 3×192×512×96 | **28,311,552 B ≈ 27.0 MB** |

如果要支持 `margin>0` 的 3 窗口与 `scale3D>1`，还需乘以对应窗口/行数，进一步膨胀。若改为每行用原子计数只存有效 span，可以缩小，但需要改 Stage A/B 的同步与顺序保证（画家/半透明顺序），风险高得多。

### 2.3 Shade 侧体积可行性（关键阻塞）

在 `-DMM3_NO_INT64=1 -DMM3_OPT_WITH_NOINLINE -DMM3_INLINE_LEVEL=2` 下，对 `Rasterize.slang` 本体（未拆分的同源编译）实测：

| 编译选项 | 字节数 |
|---|---|
| `-O0` | 89,512 B |
| `-O1` | 332,172 B |
| `-O2` | 156,284 B |

即使去掉 Stage A 的约 60 行代码，Shade 仍包含 `Interpolator`、纹理/调色板采样、光照/Toon/雾/阴影/Alpha/双层合成等主体；从 89.5KB（O0）/156KB（O2）降到 ≤45KB 无法靠简单删 Stage A 或少量 `[noinline]` 实现（前几轮 `-O1/-O2` 内联膨胀已被 Adreno 反复拒绝）。要继续只能再拆成 3~4 个更小 pass（例如 Setup / Texture+Interpolate / Blend+Shadow），或放宽 45KB 门控，这超出本轮“只拆两个小 .spv”的方案。

## 3. 本轮实际执行

- 用脚本从 `Rasterize.slang` 生成了 Setup/Shade 雏形并尝试编译；因 Rasterize entry 的替换/Stage B 加载改写未完成、且 Shade 体积远超门控，生成的 `RasterizeSetup.slang`/`RasterizeShade.slang` 已删除（`git status` 干净），未提交。
- 未修改 `FrameRenderer.cs`（无新 pipeline、无 `spanBuffer` 绑定、无 `fast3d` 开关）。
- 未做清缓存重建、未安装新 APK；设备上仍为 B2 版本（原 Rasterize 兜底）。
- 按要求本轮未使用 `--ez freeze true`。

## 4. 后续建议（按优先级）

1. 先做**只拆 2 个 pass 的体积验证**（不改主机路由）：`RasterizeSetup` 应能远低于 45KB；`RasterizeShade` 需先删掉 shadow/wireframe/HDTexture/RearPlane 等冷路径并全部 `[noinline]`，实测如果仍 >45KB，说明必须走多 pass 路线。
2. 若确认 Shade 可 ≤45KB，再实现 `spanBuffer`（先按 MaxPolygons=384、20.25MB 设备本地缓冲，路由限制为 `Scale3D==1 && margin==0 && polygonCount<=384`，其余回退原 Rasterize）。
3. 主机侧新增 binding 6（与已用的 binding 5 `objPlane` 分离），一次 dispatch Setup（256/64 线程）+ Compute barrier + dispatch Shade；任一失败或超限回退原 `Rasterize_NoInt64`。
4. 所有验证使用非冻结动态 A/B（`gpuAvg/gpuP95/gpuFrames`）及 `--ei skip 128` 纯 3D 测量。
