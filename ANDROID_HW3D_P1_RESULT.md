# Android Vulkan 硬件 3D 阶段 1 结果（ANDROID_HW3D_P1_RESULT）

> 真机：小米平板 5（SD860 / Adreno 640 / Android 13），adb `192.168.1.8:43117`
> 本轮未改动 `Rasterize.slang`/`Rasterize_NoInt64.spv`/`Frame.slang`/`DrawFrame_NoInt64.spv`/`DrawObj`/`DrawFrameFast`。

## 1. 提交

| Commit | 内容 |
|---|---|
| `1cda7ba` | 回退 `RasterizeProbe`（删除 .slang/.spv、pipeline 与 `fast3dprobe` 开关） |
| `0a697b1` | 新增 `Hw3D.vert.slang`/`Hw3D.frag.slang`（`Hw3DVert.spv`/`Hw3DFrag.spv`）、`FrameRenderer.Hw3D.cs`、`--ez hw3d`/`--ez hw3dmode`、`hw3d-stats`、perf `hw3d`/`hw3dPackMs` |

## 2. 源码语义核对（供实现使用，已按此实现）

1. 顶点 `screenX`（有符号16）/`screenY`（无符号16）是整数像素坐标（非定点小数）；映射到 `256×192` 视口时 `ndcX = x*2/256-1`、`ndcY = y*2/192-1`，Vulkan 正高度视口下 y 向下与 NDS 行号方向一致；像素中心由 Vulkan 光栅化在 `i+0.5` 采样，与 NDS 的整数像素跨度对应，因此没有额外加 `+0.5` 顶点修正。
2. `vertex.depth` 是 24-bit（0..0xFFFFFF）；`CLEAR_DEPTH` 先 `RearPlaneDepth(depth15)=depth*0x200+((depth+1)/0x8000)*0x1FF`，归一化 `/0xFFFFFF`。原 Rasterize 的 `DepthTest` 为 `z < destination`，`DepthEqual`（bit14）允许 ±0x200；硬件阶段1统一用 `LessOrEqual`，不做 `DepthEqual` 特判。
3. `normalizedW` 是每个顶点的 W；顶点输出 `clip = (ndcX*w, ndcY*w, depth01*w, w)`，让 Vulkan 固定功能完成透视校正插值（为下一轮 UV 贴图复用）。
4. 顶点颜色 10-bit/通道，Compute 用 `>>3` 得 6-bit；多边形 attributes 的 5-bit Alpha（0 视为 31）、`UpdateTranslucentDepth`(bit11) 已在打包时读取；`DISP3DCNT` 的 AlphaBlend 未在片元中实现 NDS 精确公式，硬件阶段1用标准 SrcAlpha/InvSrcAlpha，Alpha 写 max(src,dst)。
5. ClearColor：`CLEAR_COLOR` 低 5-bit 每通道经 `Expand`（0→0，否则 `v*2+1`，0..63）写入 R/G/B，bit16..20 写入 Alpha；硬件 ClearColor 使用 `value/255.0`；ClearDepth 用上述 RearPlane 公式。无 3D 像素时 alpha=0 透出 2D。
6. `Output3D` 每像素 uint32 布局：低字节 R6、次字节 G6、次字节 B6、高字节 A5；`vkCmdCopyImageToBuffer` 输出 `R8G8B8A8_UNORM` 小端字节与之一一对应（R 在最低地址）。

## 3. 硬件管线与体积/创建日志

- `Hw3DVert.spv` **1,004 B**；`Hw3DFrag.spv` **1,636 B**（均 `-O2`）。
- 离屏：`256×192` Color `R8G8B8A8_UNORM`（ColorAttachment|TransferSrc）+ Depth `D32_SFLOAT`（DepthStencilAttachment），RenderPass + Framebuffer；顶点缓冲预分配 `16384×40B = 640KB`（HostVisible|HostCoherent 映射）。
- 真机日志：
```
pipeline ok: Hw3D
Hw3D graphics pipelines create: 11.8 ms (color=R8G8B8A8_UNORM depth=D32_SFLOAT)
Hw3D resources ready: 16384 vertices, output 256x192, create 13.9 ms
```
（三条 graphics pipeline：opaque、translucent no-write、translucent write 共享 RenderPass/PipelineLayout；vertex/fragment 模块均无错误。）
- 失败回退：`CreateHw3DResources` 全部 try/catch，失败只置 `_hw3dAvailable=false` 并回退原 Compute 3D；`TryRunHw3D` 顶点数超 16384 或资源不足时返回 false 先于录制，安全回退。

## 4. 轻场景验证（当前场景 `polys=1~3`，未达重场景）

- 执行 `--ez hw3d true --ez fast2d true --ei skip 0`，`perf` 输出 `hw3d=100%`、`hw3dPackMs=0.03`，`gpuAvg=5.7~6.3ms`、`gpuP95=10.1~13.4`、`gpuFrames=13~18`；进程未崩溃、无 Vulkan 报错。
- 切换回 `--ez hw3d false` 后恢复正常；当前已恢复 `hw3d=false, fast2d=true, skip=0`。
- `hw3d-stats` 样例（每秒一行）：
```
hw3d-stats: polys=3 opaque=3 translucent=0 tri=0 quad=0 >4=3 wire=3 dot=0 shadowMask=0 shadow=3 fmt=1/0/0/0/2/0/0/0 uniqueTex=2 estRgbaKB=32 disp3dcnt=0x0A99
```
（`fmt` 0..7 计数、`uniqueTex` 去重组合数、`estRgbaKB` 按每个唯一纹理 16KB 的粗估；wire/shadow 计数基于 attributes 位，轻场景帧可能把 clear/投影属性计入，需重场景再校准。）

## 5. 未完成/已知缺口（必须说明）

1. **`hw3dcheck` 轮廓自检未实现**：本轮没有实现 Compute 与 Hw3D 同一帧 Output3D 的同步回读比、IoU/bbox 统计。
2. **未做重场景 A/B**：当前手动场景 `polys=1~3`（<100），没有 `skip 128` 纯 3D 与全渲染 A/B；需要用户把 App 切到 `polys>=200` 场景后再测。
3. **D24_UNORM_S8 回退未实现**：只用 D32_SFLOAT；如目标设备不支持需补充。
4. **Translucent depth-write 变体已创建但未按多边形 bit11 分组使用**：目前所有半透明用一个 no-write batch；NDS 的 AlphaBlend/AlphaTest/Fog/Edge/Toon 精确公式未在片元中实现。
5. 顶点色/Alpha 的硬件插值与 Compute 的 10-bit 整数插值不保证逐像素 bit 相同；Alpha 按 `/255` 输出满足 Output3D 字节语义，但硬件 SrcAlpha 混合因子因此偏弱（NDS 5-bit alpha 的硬件正确混合尚未解决）。
6. 本轮按要求未使用 `--ez freeze true`，未做 2 分钟连续运行验收。

## 6. 结论

- 硬件 3D 子系统已可创建、切换、渲染并回读输出（轻场景 `hw3d=100%`、无崩溃、`gpuAvg≈5.8ms`）。
- APK 已安装就绪；当前停在轻场景。用户切到 `polys>=200` 重场景后，下一步可直接测 `--ei skip 128 --ez fast2d false` 与 `--ei skip 0 --ez fast2d true` 的 `hw3d false/true` A/B，并补 `hw3dcheck`/截图验证。

## 7. 重场景闭环结果（18:04~18:07，commit `6e9dc2f`）

自主通过 `am start` + `input tap/keyevent` 进入 `polys=219~323` 重场景（全程未使用 `--ez freeze true`），App pid 19124 稳定。

### 7.1 重场景 4 组动态 A/B（每组 10 秒，中位数）

| 组 | 条件 | polys | gpuAvg | gpuP95 | gpuFrames | gameFps | hw3dPackMs | hw3d命中 |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | `skip 128`, `fast2d false`, `hw3d false` | 219 | **45.2** | 52.1 | 21 | 24.3 | 0 | 0% |
| 2 | `skip 128`, `fast2d false`, `hw3d true` | 219 | **2.3** | 3.5 | 20 | 22.0 | 1.310 | 0%（skip128 下无 DrawFrame 分母；实际硬件3D已执行，gpuAvg 证明） |
| 3 | `skip 0`, `fast2d true`, `hw3d false` | 219 | **43.3** | 48.0 | 26 | 23.8 | 0 | 0% |
| 4 | `skip 0`, `fast2d true`, `hw3d true` | 219 | **6.9** | 8.6 | 16 | 21.2 | 0.910 | 100% |

- 纯 3D `gpuAvg` **45.2 → 2.3ms**（降低约 95%），全渲染 **43.3 → 6.9ms**，`hw3dPackMs` 约 0.9~1.3ms。
- 注意：硬件 3D 下 `gameFps` 中位数反而略低（24.3→22.0、23.8→21.2），因为当前 CPU/调度侧（arm9/arm7/handoff）仍是帧率上限；GPU 已不再构成瓶颈。

### 7.2 `hw3dcheck` 结果

```
hw3dcheck: computePixels=49152 hw3dPixels=49152 inter=49152 union=49152 IoU=100.00%
computeBBox=(0,255,0,191) hw3dBBox=(0,255,0,191)
```

- 有效像素数两者都是满屏 49152（256×192），边界框一致，**没有做坐标映射修正**。
- **局限**：本场景 `CLEAR_COLOR` 的 Alpha 非 0，因此 Compute 与 Hw3D 的 `Output3D` 整屏 `alpha>0`，IoU=100% 是“满屏 alpha”下的平凡结果，不能证明几何轮廓对齐（需要改成“排除 clear 色/背景色后的非空像素”或 RGB 差异比对才能作为轮廓自检）。本轮未再改该定义，如实记录。

### 7.3 校准后的 `hw3d-stats`（重场景原始行）

```
hw3d-stats: polys=219 opaque=219 translucent=0 tri=0 quad=0 >4=219 wire=0 dot=0 shadowMask=0 shadow=0 fmt=125/0/0/61/31/1/1/0 uniqueTex=7 estRgbaKB=344 disp3dcnt=0x0A99
```

- 实际使用贴图格式：`fmt` 0..7 = **125 / 0 / 0 / 61 / 31 / 1 / 1 / 0**（即格式 0/3/4/5/6；2/1/7 未用）。
- 每帧唯一 `(TextureParameters, PaletteBase)` 组合数 **7**；按 TextureParameters 中真实宽高（`8 << ((param>>20)&7)` × `8 << ((param>>23)&7)`）×4B 精确累加的去重 RGBA 体积 **344KB/帧**。
- 该场景全部为 `>4` 顶点的裁剪多边形（219），无 wire/dot/shadow，无半透明（translucent=0）；`DISP3DCNT=0x0A99`。

### 7.4 截图

- 已抓取并拉回：`C:\Games\MM3\work\shots\hw3d_mode0.png`（869,908B）、`C:\Games\MM3\work\shots\hw3d_mode1.png`（878,665B）。
- 程序化对比：mode0 vs mode1 整屏 8px 网格差异 **7.99%**（约对应 3D 区域，其余 ~92% 2D/UI 画面一致），说明 debugMode=1（深度）确实生效且 2D/UI 未被改动。
- 无法由当前模型直接目视图像，因此“方向/倒置/裁剪错位”只能依赖边界框与后续人工看图确认；本轮没有完成人工目视核查。

### 7.5 恢复状态

- 已发送 `--ei skip 0 --ez fast2d true --ez hw3d false --ei hw3dmode 0`；最新 perf `hw3d=0%`、`fast2d=100%`、`gpuAvg≈42.5ms`，App 正常运行、未崩溃。
