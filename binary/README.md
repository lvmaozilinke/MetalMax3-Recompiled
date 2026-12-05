# 预编译的 Windows 运行包

这是重编译后的**可执行程序**，方便不想自己构建的人直接试用。

## 里面是什么

| 文件 | 大小 | 说明 |
| --- | --- | --- |
| `mm3.exe` | 162 KB | 启动器 |
| `mm3.dll` | 21 MB | ★ 主程序，含 6 844 个重编译函数 |
| `LibRecomp.dll` | 243 KB | 执行桥 / CPU 状态 / 调度 |
| `NTRModern.dll` | 248 KB | NDS 硬件模拟（内存/IO/DMA/VRAM/2D） |
| `NDSRenderer.dll` | 1.0 MB | Slang 着色器 2D/3D 合成器 |
| `Silk.NET.*` | 4.0 MB | Vulkan 绑定 |
| `*.deps.json` / `*.runtimeconfig.json` | 7 KB | .NET 运行时配置 |

**总计约 28 MB。**

## ⚠️ 不含、也需要你自己准备的东西

| 缺什么 | 放哪里 | 说明 |
| --- | --- | --- |
| **ROM** | `data/mm3.nds` | **不提供**。需你合法持有，哈希见主 README §1 |
| **DS 固件** | `data/saves/mm3.ds.firmware` | 真机固件 dump，**不提供** |
| NDS BIOS | `data/saves/` | 官方 BIOS，**不提供** |

**没有这三样，程序会启动失败。**

## 怎么跑

```
mm3.exe --seconds 60
```

可用的环境变量见主 README §6。

## ⚠️ 跑起来会看到什么

**看不到游戏画面。** 详见主 [`README.md`](../README.md) 顶部的说明。

初始是一屏**纯白**（`MASTER_BRIGHT` 被误设成 `0x4010`）。
加上实验开关 `MM3_E3=1 MM3_E4=1` 并等待约 **15 分钟**，会得到 16 色的初始化数据块——
**那不是游戏画面**。

速度约 **3.24 % 实时**（慢 30 倍）。

## 为什么只有 Windows

原构建输出里还有 73 MB 的 `runtimes/{ios,tvos,osx,maccatalyst,iossimulator,tvossimulator}`
原生库，这些对 Windows 无用，已剔除。

本项目只在 Windows 上验证过。

## 对应源码

| 组件 | 源码位置 |
| --- | --- |
| 宿主 + 主程序 | `src/pc/` |
| 重编译生成的 C# | `src/recompiled/` |
| 运行时 | `src/runtime-tool/` |
| 重编译工具 | `src/recomp-tool/` |

想自己构建：

```bash
cd src/pc
dotnet build -c Release
```

## 许可

主程序包含 `src/runtime-tool` 与 `src/recomp-tool` 的代码，二者为 GPL-3.0，
因此本运行包同样按 **GPL-3.0** 分发。见根目录 [`LICENSE`](../LICENSE)。
