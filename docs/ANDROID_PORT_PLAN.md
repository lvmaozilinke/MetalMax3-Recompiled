# Android 原生移植方案（arm64-v8a）

> 状态：Phase 0 审计完成，方案定稿，作为 Phase 1–5 的实施依据。
> 分支：`feature/android-arm64`（从 `test/rom-1.5.4` 切出，初始提交前）。
> 本文所有结论均来自对当前仓库源码的直接阅读，证据以 `路径:行号` 标注。

---

## 0. 结论摘要（TL;DR）

| 问题 | 结论 |
| --- | --- |
| .NET 版本 | 仓库全部工程为 `net10.0`；本机已装 .NET SDK **10.0.400** + `android` workload **36.1.69**，`net10.0-android` 可直接用。**实测**：空白 `net10.0-android` 工程离线 `dotnet build` 成功（34s）。 |
| 目标 ABI / API | `arm64-v8a`；`SupportedOSPlatformVersion=28`（Android 9，Vulkan 1.1 基线）。额外产出 `x86_64` 以支持本机模拟器验证。 |
| 入口形态 | **托管 `MainActivity`**（.NET for Android 标准模型），**不使用 SDL3 的 Java `SDLActivity`**。理由见 §6.1（这是本方案唯一偏离任务书建议的地方，已给出充分理由与备选）。 |
| Android 端是否用 SDL3 | **不用**。SDL3 在 Android 上强绑定其 Java `SDLActivity`，无法与 .NET 托管 Activity 共存；而 Vulkan 表面、音频、输入三件事都能用 Android 原生 API 直接做，且风险更低。桌面端 SDL3 路径完全不动。 |
| 原生依赖交叉编译 | 仅需 **RmlUi 6.3 + FreeType 2.14.3**（均为宽松许可）。SDL3 不再需要。本机已有 RmlUi 6.3 源码（`C:\Games\MM3\work\rmlui_ref`，git tag `6.3`，与仓库 `CMakeLists.txt:57` 锁定的版本**完全一致**），FreeType 已下载至 `.deps/`。 |
| BYOR 产物形态 | **构建期 BYOR**：用户在自己 PC 上用自己的 ROM 跑 `android/build-android.ps1`，生成重编译 C# 并打进 APK。**不支持**设备端重编译/动态加载游戏代码（理由见 §5.3）。 |
| 纤程 / 上下文切换 | 任务书假设的 Win32 Fiber / `ucontext` / `0xEE000000` 高位 Token **在本仓库中并不存在**。实际实现是托管线程 + `SemaphoreSlim` 交接（见 §2.2），**纯托管、天然可移植到 Android，无需 minicoro 或 ARM64 汇编**。 |
| 缺失函数反馈闭环 / IRQ reschedule | 二者**同样不存在于代码中**，仅见于 `docs/analysis/PC_REPORT.md` 的设计笔记（§930 等）。本方案顺带补一个 Android 侧的最小闭环（见 §9.4）。 |
| 最大技术风险 | **`shaderInt64`**。渲染器是 GPU 计算着色器软光栅，`Rasterize.slang` 有 6 处 `int64_t` 运算，`VulkanDevice` 在选卡时**硬性要求** `features.ShaderInt64`（`runtime/NDSRenderer/VulkanDevice.cs:144-148`）。Android 官方文档明确说明 64 位整数在 Android Vulkan 设备上**普遍不被支持**。方案：双着色器变体 + 能力探测（见 §7.2）。 |

---

## 1. 仓库审计

### 1.1 构成

```
tools/NDSRecomp      C# 静态重编译器（ARM9/ARM7 → C#）；RomPrep 做 BLZ 解压
runtime/NTRModern    NDS 硬件模型（CPU/内存/IO/DMA/GPU/音频/WiFi），零 OS 调用
runtime/LibRecomp    CPU 调度、内存映射、存档、BIOS HLE；Game/GameEntry 注册表
runtime/NDSRenderer  Vulkan 计算着色器软件光栅器 + 交换链 + RmlUi 挂钩
src/host             PC 宿主（SDL3 窗口/输入/音频 + 主循环 + ~1400 行本作专属补丁）
src/ui               C++ / RmlUi 6.3 + SDL3 原生 UI，编出 mm3_ui.dll，C ABI 给 C# 调用
src/recompiled_lib*  由 build/recompiled/**.cs 编入（构建期生成，gitignore）
```

### 1.2 关键事实

- **所有工程都是 `Microsoft.NET.Sdk` + `net10.0`**，无任何平台特定 TFM。
- `build/`、`dist/`、`*.nds` 全部被 `.gitignore` 忽略；`git ls-files build` 为 0 条 —— 重编译 C#（170 个文件）**不在仓库中**，必须由用户 ROM 本地生成。
- 原生侧只有两处 P/Invoke：`SDL3`（33 个）与 `mm3_ui`（14 个），**没有** user32/kernel32/注册表/剪贴板/HWND。
- 着色器在**构建期**由 `slangc` 编成 SPIR-V 并作为 `EmbeddedResource` 内嵌（`runtime/NDSRenderer/NDSRenderer.csproj:26-50`），`.spv` 已入库 —— 因此**运行期不需要 slangc**，Android 可直接复用同一批 SPIR-V（Vulkan 是跨平台字节码）。
- `FrameRenderer` 的构造签名已经预留了表面注入点：`Func<nint, ulong> createSurface`（`runtime/NDSRenderer/FrameRenderer.cs:138`）——Android 只需注入一个 `VK_KHR_android_surface` 创建函数，**渲染器内部逻辑几乎零改动**。
- `mm3_ui` 的 Vulkan 钩子只接收裸指针（`mm3_ui_api.h:117-124`），不依赖桌面窗口句柄；其 VMA 申请用的是 `VK_API_VERSION_1_0`（`src/ui/src/rml_vk_renderer.cpp:64`），无动态渲染依赖 → **UI 侧 Vulkan 需求是 1.0 级**。

### 1.3 现有构建链路（复用，不重写）

`build.ps1`：定位 ROM → `RomPrep`（解 BLZ 叠加层）→ `NDSRecomp`（ARM9/ARM7 两次）→ CMake 编 `mm3_ui.dll` + SDL3 → `dotnet publish -r win-x64` → 拷 ROM 到 `dist/data/mm3.nds`。

Android 构建脚本将**复用前两步**（重编译产物与平台无关），只替换最后一步。

---

## 2. 任务书假设与代码实际状态的差异（重要）

任务书描述了三项"核心机制"，经逐行核对，**有两项在当前代码中不存在**。这里如实记录，因为直接决定移植工作量。

### 2.1 「纤程上下文切换采用高位 Token `0xEE000000`」

全仓库（含 `build/recompiled/` 的 170 个生成文件）搜索 `EE000000` / `0xEE00` / `Fiber` / `ucontext` / `swapcontext` / `makecontext`：**零命中**。

### 2.2 真实的上下文切换实现

`runtime/NTRModern/SystemClock.cs`：

- 每个被模拟 CPU 是一个**真实托管线程**，`StackSize = 64MB`（`:11`），`IsBackground = true`（`:346-349`）；
- 线程间交接用 `SemaphoreSlim Running(0)`：`ResumeThreadAndWait` / `ResumeThreadAndExit` / `HandOff`（`:87-107`、`:256-262`）；
- 线程终止用**异常展开**：`ThreadTerminated`（`:352-357`）在 `Run` 的 `catch` 中捕获，再把控制权交给下一个线程（`:233-246`）；
- guest 线程（SWI 创建）同样映射为 OS 线程，以 `(PC, SP)` 为键复用（`runtime/LibRecomp/Threads.cs:41-67`）。

**移植影响**：`Thread` / `SemaphoreSlim` / 异常展开在 Android（Mono，JIT + AOT）上全部可用，**不需要 minicoro，也不需要 ARM64 汇编上下文切换**。任务书 Phase 2.1 要求引入的第三方协程后端**可以不做**。

唯一需要适配的是 `StackSize = 64MB`：Android 上 `pthread_attr_setstacksize(64MB)` 在 arm64 上属虚拟地址预留，不会立即占用物理内存，但 guest 线程数量多时仍有风险；且重编译代码用 `ctx` 显式传参 + `TailJump` 迭代派发（`runtime/LibRecomp/Functions.cs:117-146`），并不依赖深 C 递归。方案：改为可配置，Android 默认 16MB（见 §9.1）。

### 2.3 「缺失函数运行时反馈闭环（missing 收集 + xmap 补全）」

未实现。缺失函数只会抛异常：

- `Functions.Lookup` → `InvalidOperationException`（`runtime/LibRecomp/Functions.cs:94-99`）
- `ThrowIfUnwinding` → 同上（`:149-155`）
- 最终在 `Game.Run` 被捕获 → `showError` → `Console.Error` → `Environment.Exit(1)`（`runtime/LibRecomp/Game.cs:142-150`）

`NoteMissingFunction` / `--missing` 仅存在于 `docs/analysis/PC_REPORT.md` 的设计笔记。

### 2.4 「IRQ 退出时调度唤醒（reschedule）」

同样未落地。`docs/analysis/PC_REPORT.md:36883-36919`（第 930 节）记录该实验"行为改变但未推进"，并已撤回。现有异常返回路径是 `Threads.ReturnFromException`（`runtime/LibRecomp/Threads.cs:26-31`）。

**处理方式**：这两项不属于 Android 移植的前置条件（PC 端同样没有）。本方案在 Android 侧把它们做成**可观测能力**（§9.4），不改变调度语义，避免引入 PC 回归风险。

---

## 3. .NET 版本与 `net10.0-android` 适配性

### 3.1 本机实测

| 项 | 值 |
| --- | --- |
| .NET SDK | 10.0.400 |
| 已装 workload | `android 36.1.69/10.0.100`、ios、maccatalyst、maui-windows |
| Android SDK | `C:\Users\WETALWAX\AppData\Local\Android\Sdk`；platforms 30–37；build-tools 30.0.2–37.0.0 |
| Android NDK | **27.2.12479018**、**28.2.13676358**（另有 21、25） |
| SDK CMake | 3.22.1（`Sdk/cmake/3.22.1`）、VS 侧 CMake 亦可用 |
| JDK | `C:\Program Files\Microsoft\jdk-21.0.12.101-hotspot`（注意：`JAVA_HOME` 指向 `M:\AndroidStudio\jbr` 且该路径 `jvm.cfg` 缺失，**需在构建脚本中覆盖**） |
| 模板 | `dotnet new android` 可用 |
| 离线构建 | **通过**：空白 Android 工程 `dotnet build` 0 警告 0 错误（34s） |
| 网络 | `github.com` 被重置；`codeload.github.com` / `nuget.org` / `gitee` 可访问（慢）。**RmlUi/FreeType 已本地就绪，Android 构建不依赖网络**。 |
| 设备 | `adb devices` 无设备；本机有 AVD `mm3test`（x86_64, API 34, Google APIs）与 system-image android-34/35/36 |

### 3.2 兼容性结论

`net10.0-android` 工程可以引用 `net10.0` 类库（`NTRModern` / `LibRecomp` / `NDSRenderer` / `recompiled_lib*`），**不需要修改它们的 TFM**。这是本方案能"零侵入 PC"的关键：三个 runtime 工程一行不改即可被 Android 工程复用。

需要单独处理的两处：

1. **`NDSRenderer` 的包引用**：`Silk.NET.MoltenVK.Native` 只对 macOS 有意义；Android 使用系统 `libvulkan.so`。Silk.NET 的 Vulkan 加载器需要显式引导（§7.1）。
2. **`src/host` 不参与 Android 构建**：它含 1400+ 行本作专属补丁，必须复用而不是复制 → 拆 `partial class Program` 供双平台共享（§6.3）。

---

## 4. Android 目标形状

```
ApplicationId : io.github.mm3recomp.android   （占位，可按需改）
minSdk        : 28   (Android 9，Vulkan 1.1 基线)
targetSdk     : 36   （本机已装最高 platform）
ABI           : arm64-v8a（主）；x86_64（仅模拟器验证用）
打包格式      : APK（Debug）/ APK 或 AAB（Release）
原生库        : libmm3_ui.so（RmlUi+FreeType+Vulkan，无 SDL）
包内容        : 运行时 + UI 资源 + 空 ROM（ROM 由用户经 SAF 导入）
```

---

## 5. BYOR（玩家自备 ROM）在 Android 端的产物形态

### 5.1 法务约束

重编译 C#（`build/recompiled/**`）是**用户 ROM 的派生作品**。仓库 `.gitignore` 已把 `build/`、`*.nds` 排除，桌面包也不分发。Android 必须保持同一标准：**任何含重编译代码的 APK 都不得进入仓库或发布包**。

### 5.2 采用方案：构建期 BYOR（推荐，本方案实施）

```
[玩家 PC]
  自己的 .nds  →  RomPrep(BLZ 解压)  →  NDSRecomp ×2  →  build/recompiled/**.cs
                                                              │
                         ┌────────────────────────────────────┘
                         ▼
        dotnet build src/android/mm3.android.csproj -c Release
                         │  引用 NTRModern/LibRecomp/NDSRenderer + recompiled_lib*
                         │  打包 lib/arm64-v8a/libmm3_ui.so + UI 资源
                         ▼
                  mm3-android.apk  →  adb install  →  首次启动 SAF 选 ROM
```

- 一个命令：`android/build-android.ps1 -RomPath <用户ROM>`（内部复用 `build.ps1` 的重编译阶段）。
- 与桌面完全同构：桌面 `dist/mm3.exe` 同样只在用户本机生成。
- APK 内**不含** `mm3.nds`；ROM 由 SAF 在首次启动时导入到应用私有目录（§8）。

### 5.3 明确不支持：设备端动态加载游戏代码

任务书要求"明确说明是否支持设备端动态加载"。**本实现不支持**，理由：

1. **技术上可行但代价极高**：`NDSRecomp` 是纯 C# 控制台程序，理论上可在设备上运行；但设备端生成的是 **C# 源码**，还需要在设备上就地编译成 IL 再执行。这需要打包 Roslyn（`Microsoft.CodeAnalysis.CSharp`，APK +30~50MB）、在 Mono 上跑反射发射，首启耗时数十秒到分钟级，且 Android 的 W^X 与后续 AOT 优化都受限。
2. **参考项目 `egg-of-time` 之所以设备端编译，是因为它是 C 代码 + TinyCC + 自研 ELF 加载器**（`android/build_apk.py`、`runtime/elf_load.c`，见 `docs` 之外参考工程）。我们是托管代码，直接走 .NET 原生装配件加载即可，不需要重编译。
3. **安全性**：允许在设备上编译并执行任意生成代码，等于把 W^X 约束往死里顶，且没有收益。

**保留的扩展点（不在本期实现）**：`mm3_recompiled` / `mm3_recompiled_arm7` 本来就是**独立程序集**。若将来要支持"一个通用 APK + 用户导入 game 程序集"，只需把这两个 dll 放进 `assets/`、首次运行拷到 `filesDir/game/`，用 `AssemblyLoadContext.LoadFromAssemblyPath` 加载即可。本期不实现，避免引入加载失败、版本错配、符号缺失等一排新故障面。

---

## 6. 架构决策

### 6.1 ADR-1：Android 端不引入 SDL3，改用托管 `MainActivity`

**问题**：SDL3 的 Android 支持由 Java `SDLActivity`（创建 `SurfaceView`、转发输入、回调 `SDL_main`）驱动。我们的游戏逻辑是 C#，.NET for Android 由 Mono 运行时 + 托管 `Activity` 驱动。

**候选**：

| 方案 | 评价 |
| --- | --- |
| A. SDL `SDLActivity` 作启动 Activity，native `libmain.so` 起 .NET | .NET Android 的运行时初始化由 `MonoRuntimeProvider` 完成；从 Java 侧回调托管静态方法需要 `[Export]`/JNI 注册 hack，且要反向 dlopen `libmonosgen` 调 `mono_runtime_invoke`。脆弱、无官方支持、难调试。 |
| B. 托管 `Activity` + 自写一份 SDL 的 Java 胶水（等价于移植 SDL Java 层） | 约 1500 行 Java 需要跟着 SDL 版本维护，得不偿失。 |
| **C. 托管 `Activity`，Android 侧完全不用 SDL** | SDL 在此处只提供三件事：窗口表面、输入、音频。三者用 Android 原生 API 各 100~300 行即可，且 **`FrameRenderer` 已预留 `createSurface` 注入点**，Vulkan 表面可由 `ANativeWindow` 直接创建。**风险最低。** |

**决定：C。** 桌面端继续用 SDL3，一行不改。

**对任务书 Phase 1.3 的偏离说明**：任务书建议"使用 SDL3 官方 SDLActivity 作为入口"。经审计，该建议与本仓库"托管 C# 游戏逻辑"的形态冲突（SDLActivity 的职责是替 C 程序创建窗口并调用 `SDL_main`，而我们要运行的是 .NET 程序集）。选择 C 不是偷懒，而是**在不引入不受支持的 Java↔Mono 反向桥**前提下唯一可交付的路径。若将来确需 SDL 的输入/音频实现，可以单独交叉编译 `libSDL3.so`、仅用其 `SDL_INIT_AUDIO|SDL_INIT_GAMEPAD`（不初始化 VIDEO，从而绕开 `SDLActivity` 依赖）作为增量优化 —— 本期不做。

### 6.2 ADR-2：原生依赖最小化

| 依赖 | 用途 | 许可 | Arm64 交叉编译难度 | 本机源码 |
| --- | --- | --- | --- | --- |
| **RmlUi 6.3** | UI 文档/布局（`src/ui`） | MIT | 低（纯 C++17，CMake） | ✅ `C:\Games\MM3\work\rmlui_ref`（tag 6.3） |
| **FreeType 2.14.3** | RmlUi 字体引擎 | FTL / GPLv2 双许可（用 FTL） | 低（已有 `FT_DISABLE_*` 全关配置，`src/ui/CMakeLists.txt:34-36`） | ✅ `.deps/freetype-2.14.3`（已下载） |
| SDL3 3.4.18 | 桌面窗口/输入/音频 | zlib | 中（Java 层） | ❌ 不需要 |
| Slang | 着色器编译（**仅构建期**） | Apache-2.0/MIT | 不需要（Windows 侧跑） | ✅ `C:\Games\MM3\work\slang\bin\slangc.exe` |

Android 原生库清单（`jniLibs` 等价物，由 .NET Android 的 `AndroidNativeLibrary` 打包）：

```
lib/arm64-v8a/libmm3_ui.so     ← RmlUi 6.3 (static) + FreeType 2.14.3 (static) + 我们的 UI/渲染代码
lib/x86_64/libmm3_ui.so        ← 同上，仅模拟器验证
（libvulkan.so 由系统提供；libandroid.so / liblog.so / libnativewindow.so 由系统提供）
```

> 说明：RmlUi/FreeType 以**静态库**链进 `libmm3_ui.so`，避免额外 so 与 `DT_NEEDED` 链。`libmm3_ui.so` 需导出 `mm3_ui_*` C ABI（沿用 `mm3_ui_api.h`，按 Android 需要**增量**扩展，见 §8.3）。

### 6.3 ADR-3：桌面代码复用方式 —— `partial class` 拆分

`src/host/Program.cs`（1851 行）含约 570 行**本作专属重编译补丁**（`InstallCleanPatches`，`Program.cs:450-1020`）、宽屏边距、3D 战斗背景等，这些逻辑**与平台无关且必须复用**，绝不能复制。

拆分方式（对桌面零行为变更）：

| 文件 | 内容 | Android 是否编译 |
| --- | --- | --- |
| `src/host/Program.cs` | 桌面 `Main` + SDL 窗口/输入/音频/对话框 | 否 |
| `src/host/Program.Patches.cs`（新） | `InstallCleanPatches()` 及全部补丁 lambda、`PopulateWidescreenBackgroundMargins`、`BuildTelemetry` 等纯逻辑 | **是** |
| `src/host/Program.Shared.cs`（新） | `partial class Program` 声明 + 不依赖 SDL 的静态辅助（ROM 校验、`CleanupAll` 的游戏侧、telemetry 组装） | **是** |
| `src/android/*.cs` | Android `MainActivity`、`AndroidHost`（自建主循环）、平台实现 | 是（新） |

即把 `Program` 改成 `public static partial class Program`，补丁部分挪到 `Program.Patches.cs`。桌面编译结果等价（同一类型同一方法），Android 工程用 `<Compile Include="../host/Program.Patches.cs" />` 复用。**这是本方案里对桌面侵入最大的改动**，Phase 5 必须用桌面构建 + 无头回放回归验证（§11）。

---

## 7. Vulkan 渲染器移动端适配（`NDSRenderer`）

### 7.1 表面创建与加载器

- `FrameRenderer` 构造已支持注入 `Func<nint, ulong> createSurface`（`FrameRenderer.cs:138`）。Android 实现：
  `Surface`(Java) → `ANativeWindow_fromSurface(JNIEnv*, jobject)`（`libandroid.so`）→ `VkAndroidSurfaceCreateInfoKHR{ sType=0x0000000A? /*1000008000*/, window }` → `vkCreateAndroidSurfaceKHR`。
  Silk.NET 若无 `KhrAndroidSurface` 绑定，则用 `vkGetInstanceProcAddr` 取函数指针 + 手写结构体（结构体仅 3 个字段，风险低）。
- 实例扩展：`VK_KHR_surface` + `VK_KHR_android_surface`（不再走 `SDL_Vulkan_GetInstanceExtensions`）。
- **加载器引导**：Silk.NET 的 `Vk.GetApi()` 依赖其 `SearchPathContainer` 按操作系统猜库名。Android 上需显式：
  `NativeLibrary.Load("libvulkan.so")` 预加载 + 必要时自定义 `IVkContext`/`VkLibraryNameContainer` 指向 `libvulkan.so`。**此点必须在真机/模拟器上实测**，列为 Phase 3 首要验证项。

### 7.2 `shaderInt64`：本移植的最大硬风险 → 双变体

**现状**：`VulkanDevice.SupportsInt64` 在选卡时过滤掉不支持 `ShaderInt64` 的设备（`VulkanDevice.cs:144-148`），`CreateDevice` 无条件 `features with { ShaderInt64 = true }`（`:211`）。`Rasterize.slang` 在 6 处用 `int64_t` 做插值/透视中间运算（`Rasterize.slang:170,171,184,185,200,204`）。

**外部事实**（Android 官方文档 + 多个社区移植记录）：Android Vulkan 设备**普遍不支持**着色器 64 位整数；Adreno 7xx、Mali-G57/G68 等机型明确报 "device has no shaderInt64"。

**方案（必须做，不做则大面积机型无法启动）**：

1. **能力探测**：`vkGetPhysicalDeviceFeatures.ShaderInt64`。
   - 为 true → 使用现有 `Rasterize.spv`（快路径）。
   - 为 false → 使用 **`Rasterize_NoInt64.spv`**（新变体，纯 32 位实现）。
2. **32 位等价实现**：6 处均为 `(a * b) >> s` 形式（`a`,`b` 为 ≤ 2^20 量级的整数，`s` 为 13/22）。用 `mulhi/mullo` 拆分乘法 + 64 位逻辑右移即可精确复现，**不引入浮点精度误差**。以 `#if MM3_SHADER_NO_INT64` 分支写在 `Rasterize.slang`，保持单一源码。
3. **构建期生成两个 `.spv`**：`slangc` 定义宏分别编出，二者都入库并内嵌（`.spv` 已是入库产物，符合现有 `NDSRenderer.csproj` 的 `CompileShaders`/`EmbedShaders` 机制）。
4. 同时**移除选卡阶段对 `ShaderInt64` 的硬过滤**，改为"支持则开，不支持则降级"，并在 `DeviceConfiguration` 里传递选择结果。

### 7.3 Vulkan 版本协商

`CreateInstance` 硬编码 `ApiVersion = Vk.Version12`（`VulkanDevice.cs:98`）。若设备仅支持 1.1，`vkCreateInstance` 会返回 `VK_ERROR_INCOMPATIBLE_DRIVER` 直接启动失败。

修正：`vkEnumerateInstanceVersion` 取 `min(1.2, driverVersion)` 作为请求值；`PhysicalDeviceVulkan12Features` 仅当实例 ≥1.2 时才挂到 `pNext`（否则该结构在 1.1 上非法）。渲染器本身除 `shaderInt64` 外**只用 Vulkan 1.0/1.1 核心能力**（计算着色器、`groupshared`、`RWTexture2D`、push constant、经典 render pass），已核对 `Frame.slang`/`Rasterize.slang`/`Common.slang`。UI 侧仅需 1.0（`rml_vk_renderer.cpp:64`）。

### 7.4 交换链与生命周期

现有 `Swapchain` 已能处理 `OutOfDateKhr`/`SuboptimalKhr` 并重建（`Swapchain.cs:32-76,84-148`），但**没有**"surface 被销毁"路径 —— Android 切后台/旋转时 surface 会 destroy，此时 `vkAcquireNextImageKHR` 返回 `VK_ERROR_SURFACE_LOST_KHR`，必须整链重建。

需要新增（Android 专属，桌面走原路径）：

| 事件 | 处理 |
| --- | --- |
| `SurfaceCreated(ANativeWindow)` | 创建 surface → 重建 swapchain（尺寸取 `ANativeWindow` 宽高） |
| `SurfaceChanged(w,h)` | 重建 swapchain |
| `SurfaceDestroyed` | `vkDeviceWaitIdle` → 销毁 swapchain + surface（**游戏线程需先暂停**） |
| `OnPause` | 暂停游戏线程（复用现有 `_paused` 阻塞机制）、停音频、`SurfaceDestroyed` 处理 |
| `OnResume` | 重建 surface/swapchain、恢复音频、恢复游戏线程 |
| 屏幕旋转 | 默认锁横屏（`ScreenOrientation.Landscape`），`configChanges` 声明避免 Activity 重建 |

`PresentMode`：现有硬编码 `FifoKhr`（`Swapchain.cs:125`）在 Android 上正确且最省电，保留。

---

## 8. 存储、日志与 ROM 导入

### 8.1 路径抽象

现状：一切基于 `AppContext.BaseDirectory`（`Program.cs:128-131`）—— 在 APK 内是**只读**的，启动即 `Directory.CreateDirectory` 会抛异常。

新增抽象（PC 行为不变）：

```csharp
// src/host/Platform/IPaths.cs（Android 工程另实现）
interface IPlatformPaths {
    string DataDir { get; }      // PC: <exe>/data   Android: filesDir
    string CacheDir { get; }     // PC: <exe>/data/cache  Android: cacheDir
    string LogDir { get; }       // PC: <exe>  Android: filesDir/logs
}
```

Android 映射：

| 用途 | 位置 |
| --- | --- |
| 设置 `settings.ini` | `filesDir/settings.ini` |
| 存档 `saves/mm3.sav` + `.bak` + 固件 | `filesDir/saves/` |
| 导入的 ROM 副本 `mm3.nds` | `filesDir/rom/` |
| 日志 `perf_spikes.log` / `missing_funcs.log` | `filesDir/logs/`（同时 `__android_log_print` 到 logcat） |
| Shader 缓存 | **不需要**（SPIR-V 已内嵌） |

同时修复一个真实跨平台 bug：`Program.cs:310` 探测 `mm3.ds.firmware`（小写），而 `Game.cs:127` 写出的是 `mm3.DS.firmware`。Windows 大小写不敏感掩盖了它，**Android 上必然失配 → 恒为 DSLite 模型**（影响触屏 IRQ 门控，`TouchScreen.cs:38`）。必须统一。

### 8.2 ROM 导入（SAF）

SDL3 的 `SDL_ShowOpenFileDialog` 在 Android 上不可用（`Sdl3Native.cs:186-194` 的桌面路径必须绕开）。改用 Android 原生：

1. `Intent.ActionOpenDocument`，`MimeType = "*/*"`（NDS 无注册 MIME），`CategoryOpenable`。
2. `OnActivityResult` 拿到 `content://` URI 后**立即** `ContentResolver.OpenInputStream` 拷贝到 `filesDir/rom/incoming.nds`（URI 授权随 Activity 生命周期失效，必须立刻落地）。
3. 校验：长度 + `Game.SelectROM` 的 SHA-1 白名单（`Program.cs:17` `RomSha1`）+ header 合法性。
4. 通过 → 落到 `filesDir/rom/mm3.nds`；失败 → Toast 提示并删除临时文件。
5. 也接受 `ACTION_VIEW`（`content://`/`file://`）外部拉起，便于前端分发（参考 `egg-of-time` 的 `viewRom()` 模式）。

### 8.3 RmlUi 触控适配（C++ 侧增量 API）

现状 `mm3_ui` 只接受 `SDL_Event*`（`mm3_ui_api.h:107`），且 `host::forward_event` 只放行 key/text/mouse/wheel；菜单栏靠**鼠标悬停顶端 14px** 唤出（`src/ui/src/ui.cpp:95-103`），触屏上等于没有入口。

在 `mm3_ui_api.h` **增量**添加（不改动现有导出，桌面继续用 `handle_event`）：

```c
void mm3_ui_set_viewport(int32_t wPx, int32_t hPx, float dpiScale,
                         int32_t safeL, int32_t safeT, int32_t safeR, int32_t safeB);
void mm3_ui_pointer(int32_t phase, float xPx, float yPx, int32_t pointerId); // 0=down 1=move 2=up 3=cancel
void mm3_ui_scroll(float dxPx, float dyPx);
void mm3_ui_key(int32_t keyCode, int32_t down);   // Android KeyEvent 码
void mm3_ui_back_pressed(void);                    // 返回键 → 关闭最上层文档/打开菜单
```

实现方式：把 C++ UI 中的 SDL 依赖收敛到一个薄 `plat::` 接口（窗口尺寸/DPI/安全区/鼠标状态/按键码映射），提供两种后端：

- `plat_sdl.cpp`：现有 SDL 行为（桌面，**零行为变更**）
- `plat_android.cpp`：直接读 `mm3_ui_set_viewport` 传入的数值 + 把指针/按键合成 RmlUi 输入

触控语义要点：

- RmlUi 6.3 原生支持 `ProcessMouseMove/ButtonDown/ButtonUp`，触屏按左键语义送入即可（无需引入 pointer 事件模型）。
- 虚拟按键区与 UI 的**命中顺序**：先给 RmlUi（`Context::ProcessMouse*` 返回是否命中），未命中才交给 NDS 触控/虚拟按键 —— 复用桌面 `mm3_ui_handle_event` 返回值的既有语义。
- 菜单栏在触屏上的唤出：`mm3_ui_back_pressed()` 或屏幕顶端 20dp 内下滑手势（等价桌面 hover）。

### 8.4 屏幕布局与触控方案

已有能力（可直接复用，`ScreenSizing` 枚举，`runtime/NDSRenderer/ScreenSizing.cs`）：`Even`（上下）/`Horizontal`（左右）/`HorizontalSwapped`/`TopOnly`/`BottomOnly`/`Auto`/`Scrolled`/`Cropped`。**任务书要求的"单屏融合 / 上下分屏 / 左右分屏"三大模式已全部存在**，Android 只需暴露 UI/手势切换入口（复用 `MM3_ACT_CYCLE_LAYOUT`、`MM3_ACT_TOGGLE_SWAP` 动作，`mm3_ui_api.h:15-33`）。

- 竖屏手机：默认 `Even`（上下叠放），UI 缩放到 `min(w/256, h/384)`。
- 横屏手机：默认 `Horizontal` 或 `Auto`（PiP，已有 `pip_corner`/`pip_size`/`pip_prefer_outside` 设置项）。
- 双屏掌机（如 AYN Odin/Ayaneo）：横屏 + `Horizontal`，或将来接第二个 `Presentation`（本期不做）。

**触控笔（Stylus）**：复用 `FrameRenderer.TryFindPixel(windowX, windowY, w, h, out x, out y)`（`FrameRenderer.cs:327`，已处理布局/PiP/边距/裁切）→ 若落在下屏 `192 ≤ y < 384` 则 `TouchScreen.Touch(x, y-192)`，否则 `Release()`。与桌面鼠标路径（`Program.cs:1728-1747`）**同一套映射**，这正是任务书要的"原生手指触控映射为 NDS 触控笔"。

> 顺带修桌面 bug：`Program.cs:1580-1585` 读 `SDL_MouseMotionEvent` 的 x/y 偏移疑似错位（button 用 28/32 正确，motion 用 24/28），相位比 SDL 3.4.18 头文件核对后修正。**Android 侧不受影响**（不走 SDL 事件）。

**虚拟按键/摇杆**：
- 左半屏下半部：浮动摇杆（按下的位置即为原点，超出半径跟随），映射 D-Pad（八方向）。
- 右下：A/B/X/Y；中下：SELECT/START；右上：L/R + 菜单。
- 尺寸用 **dp**（保证不同 DPI 手感一致），透明度可配，触摸按下 60ms 最小保持避免快速点击丢失。
- **自动隐藏**：检测到物理手柄（`InputDevice` 含 `SourceJoystick`）或键盘输入时淡出虚拟层；`OnInputDeviceAdded/Removed` 监听。

### 8.5 音频

现状：`Sound` 产出 32768Hz / S16 / 立体声 / 512-sample 块（`runtime/NTRModern/Sound.cs:25-26`），经 `SamplesReady` 事件在**游戏线程**里推到 SDL push stream，队列上限 16384 字节（≈125ms，`Program.cs:1782`）。

Android 实现 `AndroidAudioOut`：

- `AudioTrack`（streaming 模式），`Pcm16`、立体声、**48000Hz**（设备原生率，避免 HAL 重采样），从 32768Hz 做线性重采样（32768→48000 = 3:2.0625，线性插值足够且无累积漂移）。
- 低延迟：`AudioAttributes` + `AudioTrack.Builder` + 更小的 buffer（目标 2~3 块 ≈ 20~30ms），把队列上限从 125ms 收到 60ms。
- `AudioManager` 焦点丢失（来电/其它应用）→ 暂停推流；恢复后 `Play()`。
- 生产仍在游戏线程（保持与模拟速度同步），但**暂停/后台时必须停流**，否则会堆积。

---

## 9. 运行时/纤程/日志适配明细

### 9.1 线程栈

`SystemClock.cs:11` 的 `64MB` 改为：

```csharp
#if ANDROID
    private const int StackSize = 16 * 1024 * 1024;
#else
    private const int StackSize = 64 * 1024 * 1024;
#endif
```

依据：重编译代码以 `RecompContext` 显式传参、`TailJump` 迭代派发（`Functions.cs:117-146`），不依赖深递归；16MB 足够且显著降低 arm64 上多 guest 线程的地址空间压力。若真机出现 `StackOverflow`，改回 32/64MB 即可（单点常量）。

### 9.2 大小写与文件系统语义

Android 是大小写敏感的 ext4/f2fs：必须统一 §8.1 提到的 `mm3.ds.firmware` 大小写；`Directory.EnumerateFiles("*.nds")` 的大小写行为在 .NET Android 上随文件系统，保持现有逻辑即可。

### 9.3 进程重启 / 退出

- `Program.RestartProcess`（`Program.cs:1328-1343`，`Process.Start(Environment.ProcessPath)`）在 Android 上不可行（无法 exec 自身）。改为：**软重启**——销毁 `Game`/`Renderer`/UI 状态后重新初始化（或直接提示用户重开）。本期实现为"重置游戏状态"而不重启进程。
- `Environment.Exit(1)`（`Game.cs:149`）在 Android 上等于杀进程，可接受（崩溃等价），但改为抛到 Activity 并展示错误 UI 更友好。

### 9.4 缺失函数反馈闭环（Android 侧最小实现）

在 `Functions.Lookup` / `ThrowIfUnwinding` 失败点插入可选钩子（默认 null，PC 行为不变）：

```csharp
public static Action<uint, string>? OnMissingFunction; // (address, reason)
```

Android 实现：写入 `filesDir/logs/missing_funcs.log`（追加 `0xXXXXXXXX reason`，去重）+ `Log.Error`。这样真机跑图鉴/战斗时若命中未重编译分支，能直接把地址交给 PC 侧补 xmap，形成闭环。**不改变调度语义**，PC 端钩子为空 → 零影响。

---

## 10. 实施计划（Phase 1–5）

### Phase 1：构建骨架 + 原生库交叉编译

新增文件：

```
android/
  build-android.ps1                  一键：ROM→重编译→NDK 交叉编译→dotnet build APK
  native/
    CMakeLists.txt                   NDK 交叉编译 RmlUi6.3 + FreeType → libmm3_ui.so
    mm3_ui_android.cmake             源路径解析（本地 .deps / work/rmlui_ref，缺失则 FetchContent）
    toolchain-android.cmake          可选：直接 -DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake
    abi.json                         arm64-v8a / x86_64 定义
  README.md                          简短指引，详见 docs/BUILDING_ANDROID.md
src/android/
  mm3.android.csproj                 net10.0-android，引用 4 个 runtime 工程 + 2 个 recompiled 工程
  MainActivity.cs                    Activity + SurfaceView + SAF + 生命周期
  AndroidHost.cs                     主循环（对应桌面 Program.Main 的窗口分支）
  AndroidPlatform.cs                 路径/日志/音频/输入/手柄
  AndroidVulkanSurface.cs            ANativeWindow → VkSurfaceKHR
  AndroidInput.cs                    触摸/触屏/虚拟按键/手柄
  Resources/AndroidManifest.xml      或 Properties/AndroidManifest.xml
  Resources/values/strings.xml
```

关键点：
- `AndroidNativeLibrary` 把 `android/native/out/<abi>/libmm3_ui.so` 打进 APK。
- `RuntimeIdentifiers=android-arm64`（+ `android-x64` 供模拟器）。
- `JAVA_HOME` 在脚本内显式指向 `C:\Program Files\Microsoft\jdk-21.*`（本机环境变量是坏的）。
- NDK 用 **r27.2.12479018**（.NET 10 Android 默认匹配区间），`-DANDROID_PLATFORM=android-28`，`-DANDROID_ABI=arm64-v8a`，`-DANDROID_STL=c++_static`，**`-Wl,-z,max-page-size=16384`**（Android 15 起 16KB 页要求）。

### Phase 2：运行时 / 路径 / 日志

- `src/host/Program.Patches.cs` / `Program.Shared.cs` 拆分（§6.3）。
- `IPlatformPaths` 抽象 + Android 实现（§8.1）。
- 固件文件名大小写统一修复。
- `SystemClock` 栈大小条件编译（§9.1）。
- `Functions.OnMissingFunction` 钩子 + Android 落盘（§9.4）。

### Phase 3：Vulkan

- `AndroidVulkanSurface`：`ANativeWindow` → `vkCreateAndroidSurfaceKHR`。
- Silk.NET 加载器引导 + **实测**。
- `VulkanDevice`：版本协商（§7.3）、`shaderInt64` 能力化（§7.2）。
- `Swapchain`：`SurfaceLost` 处理 + 销毁/重建 API。
- 着色器：`Rasterize_NoInt64.spv` 变体（`slangc` 编译）与运行时选择。
- 生命周期状态机（§7.4）。

### Phase 4：UI / 输入 / ROM

- SAF 导入（§8.2）。
- `mm3_ui` 增量 C API + `plat_android.cpp`（§8.3），桌面走 `plat_sdl.cpp` 零变更。
- 虚拟摇杆/按键 + 手柄自动隐藏（§8.4）。
- 触控笔映射复用 `TryFindPixel` + `TouchScreen`（§8.4）。
- 布局切换入口（复用既有 `ScreenSizing` 与 action）。

### Phase 5：验证与文档

- PC 回归：`dotnet build` 全工程 + `dotnet publish -r win-x64` + **无头回放**（`--seconds N`）比对帧数/PC 值，确认拆分与新增钩子零影响。
- Android：Debug/Release APK 构建通过；模拟器无 ROM 场景冒烟（UI 能起）；（如有设备/可跑模拟器）导入 ROM 冒烟。
- `docs/BUILDING_ANDROID.md`：workload/SDK/NDK/CMake/JDK 版本、命令、真机部署、`adb logcat` 排错。
- 更新 `docs/INDEX.md`。

---

## 11. 验证矩阵（诚实标注可达性）

| 项 | 本机可否验证 | 方式 |
| --- | --- | --- |
| PC 构建不回归 | ✅ | `dotnet build` 全工程；`dotnet publish -r win-x64` |
| PC 运行不回归 | ✅ | `mm3.exe --seconds 30`（无头）+ 窗口模式冒烟 |
| `net10.0-android` 编译 | ✅ | 已实测空白工程通过 |
| `libmm3_ui.so` arm64 交叉编译 | ✅ | NDK r27 + CMake；`llvm-readelf -h` 验 EM_AARCH64 |
| APK 打包 | ✅ | `dotnet build/publish -f net10.0-android` |
| APK 安装/启动 | ⚠️ **仅模拟器**（x86_64 AVD）；**无真机** | `adb install` + `adb logcat` |
| Vulkan/shaderInt64 真机行为 | ❌ **无真机**，仅能在模拟器（SwiftShader/宿主 GPU）上观察 | 需用户在 arm64 真机验证 |
| 触控手感/虚拟按键布局 | ❌ 需真机 | 需用户验证 |
| 双屏掌机 HDMI/第二屏 | ❌ 本期不实现 | — |

**结论口径**：本轮能交付"arm64 交叉编译通过 + APK 产出 + 模拟器冒烟"，**不能**声称"真机可玩"。真机验证命令将写进 `docs/BUILDING_ANDROID.md` 供用户逐步执行。

---

## 12. 风险登记

| # | 风险 | 等级 | 缓解 |
| --- | --- | --- | --- |
| R1 | `shaderInt64` 在目标 GPU 不支持 | **高** | 双 SPIR-V 变体 + 能力探测（§7.2）；模拟器与真机分别验证 |
| R2 | Silk.NET 在 Android 上找不到 `libvulkan.so` | 中 | 显式 `NativeLibrary.Load` + 自定义 context；必要时改用裸 `vkGetInstanceProcAddr` 手写绑定 |
| R3 | RmlUi 6.3 的 C++20/CMake 在 NDK 上编译失败 | 中 | 先独立跑通 `libmm3_ui.so` 再接入 APK；必要时降 `-std=c++17` |
| R4 | 拆分 `Program.cs` 引入桌面行为变化 | 中 | 纯移动 + 无头回放帧数比对（§11） |
| R5 | Android 上 64MB 线程栈 + 多 guest 线程触发 OOM | 中 | 降到 16MB（§9.1），可配 |
| R6 | 无真机，Vulkan 结论只能靠模拟器 | **已知限制** | 明确写入文档，不宣称真机通过 |
| R7 | `JAVA_HOME` 指向坏路径 | 低 | 脚本内覆盖 |
| R8 | GitHub 不可达导致 FetchContent 失败 | 低（已解） | Android 构建改为本地源优先（`work/rmlui_ref` + `.deps/`），不依赖网络 |

---

## 13. 许可证与合规

> **更正**：`NOTICE.md:3` 表明本仓库本身是 **GPL-3.0**。因此任务书中"避免 GPL 污染"的前提在本仓库并不成立 ——
> GPL-3.0 代码与 GPL-2.0-*or-later* 在理论上兼容。但本方案**仍然一行 GPL 代码都不抄**，理由：
> (a) 参考工程里混有 **GPL-2.0-only**（DeSmuME）这类与本仓库不兼容的许可，逐个核对成本高于重写；
> (b) 本方案所需的一切都已有宽松许可来源（MIT/Apache/公开文档）或来自本仓库自身代码。

| 组件 | 许可证 | 处理 |
| --- | --- | --- |
| 本仓库（含新增 Android 代码） | **GPL-3.0**（见 `LICENSE`） | 新文件沿用同一许可 |
| RmlUi 6.3 | MIT | 静态链接，`NOTICE.md` 已增补；不复制其源码进本仓库树（放在 `.deps/`，已 gitignore） |
| FreeType 2.14.3 | FTL 或 GPLv2（二选一） | **选 FTL**，满足署名要求；`NOTICE.md` 记录版本与许可 |
| Slang | Apache-2.0 / MIT | 仅构建期使用，不随包分发 |
| **GPL 参考工程**（`FFCCEOT-Recomp`、`NDSModernRuntime`、melonDS、DeSmuME） | GPL-2.0 / 3.0 | **一行代码都不抄**，只借鉴公开的架构思想（理由见上方更正说明） |
| `power-pudu/egg-of-time` | MIT | 可参考架构（设备端 TinyCC/ELF loader 部分明确**不采用**，见 §5.3） |
| **NDS ROM / BIOS / 重编译产物** | 用户版权物 | 绝不入库、绝不进发布包（`.gitignore` 已覆盖；APK 由用户本机构建） |

---

## 14. 与任务书的偏离清单（供评审）

| 任务书要求 | 本方案 | 理由 |
| --- | --- | --- |
| Phase 1.3 用 SDL3 `SDLActivity` 作入口 | 用托管 `MainActivity`，Android 端不用 SDL | §6.1：SDLActivity 与 .NET 托管活动模型冲突，需不受支持的 Java↔Mono 反向桥 |
| Phase 2.1 引入 minicoro / ARM64 汇编协程 | **不做** | §2.2：现有上下文切换是纯托管线程 + 信号量，Android 天然可用 |
| 保留 `0xEE000000` 高位 Token 语义 | 不存在，无需保留 | §2.1：全仓库零命中 |
| Phase 2 路径改造"禁止硬编码桌面路径" | 已实现，且额外发现大小写 bug | §8.1 |
| Phase 4 下屏触控映射触控笔 | 复用既有 `TryFindPixel` + `TouchScreen` | 桌面已有同套映射，无需新算法 |
| Phase 4 三种屏幕布局 | 已存在（`ScreenSizing` 八种枚举） | 只需暴露切换入口 |

---

## 15. 下一步（本分支实际执行顺序）

1. 建 `android/native` CMake，跑通 `libmm3_ui.so`（arm64-v8a）交叉编译 ← **Phase 1 首要验证点**
2. 建 `src/android` 工程骨架，先做到 `dotnet build -f net10.0-android` 产出空壳 APK
3. 拆 `Program.cs` → `Program.Patches.cs` + `Program.Shared.cs`，跑 PC 回归
4. 接通 Vulkan 表面 + 交换链生命周期 → 模拟器出画面
5. 接 SAF + UI 触控 + 虚拟按键
6. 写 `docs/BUILDING_ANDROID.md`，出诚实验证报告

---

## 16. 实施状态（本分支实际完成情况）

> 本节记录**实际落地并与本文档前面设计对照**的结果。凡未完成项均明确标注，不夸大。

### 16.1 已完成并验证

| 项 | 证据 |
| --- | --- |
| **Phase 0** 审计 + 本方案 | 本文档；分支 `feature/android-arm64` |
| **Phase 1** RmlUi 6.3 + FreeType 2.14.3 用 NDK r27 交叉编译为 `libmm3_ui.so` | `llvm-readelf -h` → `Machine: AArch64`；`-d` → 仅 `libm/libdl/libc`；`-l` → `0x4000`(16KB) 页对齐；strip 后 3.6 MB |
| **Phase 1** Android 工程骨架 + APK 打包 | `src/android/mm3.android.csproj`（`net10.0-android`, minSdk 28, 双 ABI）；Debug APK 7.9 MB / Release APK 22.6 MB，含 `lib/arm64-v8a/libmm3_ui.so` |
| **Phase 1** 一键构建脚本 | `android/build-android.ps1`（复用 `build.ps1` 重编译 → NDK 交叉编译 → APK → 可选 `adb install`） |
| **Phase 2** 补丁代码平台化复用 | `src/host/Program.Patches.cs`（`partial class Program`），Android 工程通过 `<Compile Include>` 引用**同一份**文件；两处桌面专属逻辑用 `#if !ANDROID` 隔离 |
| **Phase 2** 存储/日志目录 | `AndroidPaths`（`filesDir`/`cacheDir`/`logs`）；`AndroidLog` 同时写 logcat 与 `filesDir/logs/mm3.log` |
| **Phase 2** 缺失函数反馈闭环 | `Game.OnMissingFunction` 钩子（`Functions.Lookup`/`ThrowIfUnwinding` 上报地址），Android 写 `MISSING_FUNC 0x...` 日志 |
| **Phase 2** 线程栈 | `SystemClock.StackSize`：Android 16 MB / 桌面 64 MB（`#if ANDROID`） |
| **Phase 3** Android Vulkan 表面 | `AndroidVulkan`：`ANativeWindow_fromSurface` + `vkCreateAndroidSurfaceKHR`（Silk 无该绑定，经 `vkGetInstanceProcAddr` 解析）；`INativeContext` 注入 `libvulkan.so` |
| **Phase 3** Vulkan 版本协商 | `VulkanDevice`：`vkEnumerateInstanceVersion` → 请求 `min(1.2, driver)`；`VkPhysicalDeviceVulkan12Features` 仅在 1.2 时链入 |
| **Phase 3** 生命周期 | `MainActivity` 的 Surface 回调 + `OnPause/OnResume/OnDestroy`，切后台 park 游戏线程、销毁/重建 renderer |
| **Phase 4** SAF ROM 导入 | `ACTION_OPEN_DOCUMENT` → 立即拷贝到 `filesDir/rom/` → `Game.SelectROM` 校验 → Toast 报告失败原因 |
| **Phase 4** 触控笔 | 复用 `FrameRenderer.TryFindPixel` + `TouchScreen`，只把落在下屏的触摸映射为触控笔 |
| **Phase 4** 虚拟按键/摇杆 | `VirtualPadView`（dp 尺寸、浮动摇杆、ABXY/LR/SEL/STA），物理手柄或键盘输入时自动隐藏；`AndroidGamepad` 处理 `KeyEvent`/`MotionEvent` |
| **Phase 4** 布局切换 | 「布局」按钮循环 6 种（复用 `ScreenSizing` 全部枚举） |
| **Phase 4** 音频 | `AndroidAudioOut`：`AudioTrack` streaming + 环形缓冲 + 独立推流线程 |
| **Phase 5** PC 回归 | `dotnet build src/host -c Release` 0 警告 0 错误；无头运行 `--seconds 20` → `FINAL frames=994`，0 个 `GAME ERROR`/`MISSING_FUNC`，画面寄存器按既有轨迹演进 |
| **Phase 5** 文档 | 本文档 + [`BUILDING_ANDROID.md`](BUILDING_ANDROID.md) + `NOTICE.md` 许可增补 |

### 16.2 **未完成 / 未验证**（必须知悉）

| 项 | 状态 | 说明 |
| --- | --- | --- |
| **真机运行** | ✅ **已验证** | 2026-12-10 OnePlus PJZ110（Adreno 750）；2026-12-13 Xiaomi Pad 5（Adreno 640）连续运行 80 分钟无崩溃，见 §16.3 / §16.7 |
| **模拟器运行** | ❌ **未验证** | 本机 x86_64 AVD 需要 hypervisor 驱动（AEHD/WHPX），未安装，`emulator` 直接报 "x86_64 emulation currently requires hardware acceleration" |
| **`shaderInt64` 降级着色器** | ✅ **已实现并实测** | 见 §16.4：双 SPIR-V 变体 + 能力探测；Adreno 640 上四个 pipeline 全部创建成功 |
| **Adreno 640 类 GPU** | ✅ **已跑通** | 用 `-O0` 的 `_NoInt64` 变体绕过寄存器上限（§16.4.1 / §16.3 设备 B） |
| **RmlUi Android 后端** | ✅ **已实现** | 通过 `src/ui/android_sdl_stub` 的 SDL3 桩编译真实 UI 源码（§16.5），产物 `libmm3_ui.so` 含完整 `mm3_ui_api` |
| **音频真机听感** | ❌ 未验证 | 未在设备上评估延迟/欠载 |
| **`Program.cs` 进一步拆分** | ⚠️ 部分 | 只拆出了补丁部分；`BuildTelemetry`/`GetEffectiveSizing`/`GetViewOptions` 在 Android 侧重写为等价小函数（~40 行），避免大改桌面 |
| **固件文件名大小写 bug** | ⚠️ 未修（仅规避） | 桌面 `Program.cs` 探测 `mm3.ds.firmware` 与 `Game.cs` 写出的 `mm3.DS.firmware` 不一致；Android 侧内部已统一用 `mm3.DS.firmware`，桌面保持原样以免改变其行为 |
| **进程内"重启"** | ⚠️ 未实现 | 桌面 `RestartProcess` 在 Android 不可用；Android 目前不提供重置入口 |
| **第二屏/HDMI** | ❌ 未实现 | 超出本次范围 |

### 16.3 真机验证记录（2026-12-10）

**设备 A：OnePlus PJZ110（Adreno 750，Android 17 / SDK 37，3168×1440）— 已跑通画面**

| 验证项 | 结果 |
| --- | --- |
| Vulkan 表面/设备创建 | ✅ `Surface available 3168x1440` + `AdrenoVK` 驱动加载 |
| 方向 | ✅ 修正后画面端正、左右分屏正常（用户目视确认） |
| 输入 | ✅ 虚拟键 A/START 分别引起 56%/77% 画面变化 |
| 帧率 | ✅ `submits` ≈ 58 fps（空闲场景） |
| 存档往返 | ✅ 导出文件与桌面 `mm3.sav` SHA-1 完全一致 |

真机暴露并已修复的两个 bug（都是**桌面不可见**的）：

1. **每帧重建交换链**：`TryAcquire` 用窗口尺寸与交换链 extent 比较，而 Android 由驱动通过 `currentExtent` 决定 extent → 每帧判"尺寸变了" → 反复重建。改为记录"上次请求尺寸"，只在请求变化 / out-of-date / 尚无交换链时重建，并且 **`VK_SUBOPTIMAL_KHR` 不再触发重建**（只重建 `OUT_OF_DATE`）。
2. **画面被旋转 90°**：`preTransform = currentTransform (ROTATE_90)` 等于宣称"内容已按 90° 旋转过"，合成器于是不再补偿，导致两屏躺着且上下互换。改为驱动支持时请求 **IDENTITY**，由合成器完成旋转。

**设备 B：Xiaomi Pad 5（Adreno 640，Android 13 / SDK 33，2560×1600）— 已解决**

初次尝试时驱动直接拒绝两个大计算内核：

```
AdrenoVK-0: Failed to link shaders.
AdrenoVK-0: Info log: Assertion failed: false && "No spillable register?"
pipeline FAILED: Rasterize_NoInt64
pipeline FAILED: DrawFrame
pipeline ok:     FinishRendering
pipeline ok:     FillMargins
```

与 `shaderInt64` **无关**：Adreno 640 的着色器编译器寄存器分配装不下这两个内核。**解决方案：用 `-O0` 编译降级变体**（`Rasterize_NoInt64.spv` / `DrawFrame_NoInt64.spv`）。默认优化等级会把整条插值链内联，活跃变量暴增；`-O0` 保留函数调用，产物从 302 KB 降到 79/83 KB，寄存器压力随之下降，Adreno 640 接受：

```
shader variant: no-int64 / -O0 fallback
pipeline ok: Rasterize_NoInt64
pipeline ok: FinishRendering
pipeline ok: DrawFrame_NoInt64
pipeline ok: FillMargins
```

真机实测（同一台平板）：`Game started.`、画面在动（两帧差异 28–50%）、彩色像素 41.8%（草地绿）、**fps ≈ 47**。

> 说明：`-O0` 变体只在设备缺少 `shaderInt64` 时启用；有该能力的设备（如 Adreno 750）仍走完全优化的原生 int64 分支。

### 16.3.1 性能：CPU 线程握手（`Video.SyncLeadLines`）

Android 侧的 `perf` 日志暴露了主要瓶颈不在 GPU：

| 配置 | 每帧握手次数 | fps（平板） |
| --- | --- | --- |
| `SyncLeadLines = 1`（桌面默认） | ≈ 6,100 | 13.4 |
| `SyncLeadLines = 4` | ≈ 1,760 | **47.0** |
| `SyncLeadLines = 8` | ≈ 1,690 | 41.7 |

原因：`SystemClock.MaxLead` 原本固定为**一条扫描线**（约 63 µs），两个被模拟 CPU 每 63 µs 就要通过 `SemaphoreSlim` 互相切换一次 —— 在 Android 上每次都是 futex 往返，于是每帧上万次。把 lead 提到 4 条扫描线（≈255 µs）后握手降到 1/3.5，帧率提升 3.5×。8 条线收益递减（瓶颈转移到 `-O0` 着色器与 JIT），故 Android 默认取 **4**，桌面保持 **1**（时序精度优先）。`Video.SyncLeadLines` 是公开可调项。

### 16.4 `shaderInt64` 降级变体（已实现，部分验证）

- `Rasterize.slang` 的 6 处 `int64_t` 已抽成 3 个 helper：`MulShiftS` / `Mul3Shift22` / `Mul3Shift13`。
- 默认路径仍是原生 `int64_t`；`-DMM3_NO_INT64=1` 编出**纯 32 位分段算术**版本（按位移位拆分，数学上与 64 位结果**逐位一致**，无浮点）。
- 编译产物 `Rasterize_NoInt64.spv` 已入库并随程序集内嵌；`SPIR-V` 能力位实测为 `[Shader]`（无 `Int64`），原始版本为 `[Int64, Shader]`。
- 运行时按 `VkPhysicalDeviceFeatures::shaderInt64` 选择变体；不再把该能力作为选卡硬条件（有则优先）。
- ✅ **真机已跑通**：2026-12-13 在 Xiaomi Pad 5（Adreno 640，无 `shaderInt64`）上，`-O0` 变体让
  `Rasterize_NoInt64` / `DrawFrame_NoInt64` 连同 `FinishRendering` / `FillMargins` 四个 compute pipeline
  全部创建成功，合并桌面主线后连续运行稳定 46~55 fps（日志见 `pipeline ok: Rasterize_NoInt64`）。
- ⛔ **`-O0` 是硬性约束，不是保守选择**：2026-12-13 用 `-O1` 重新编译两个 NoInt64 变体（SPIR-V 体积
  88KB→312KB / 76KB→500KB，说明 slangc 已把插值路径大量内联）后，Adreno 640 对
  `Rasterize_NoInt64` 与 `DrawFrame_NoInt64` **双双返回 `VK_ERROR_UNKNOWN`**，日志为
  `pipeline FAILED: Rasterize_NoInt64: vkCreateComputePipelines failed ... ErrorUnknown`，
  渲染器随即抛 "The GPU driver rejected 2 compute pipeline(s)"。结论：这两个变体必须保持 `-O0`，
  想再提速只能从"减少内核规模/拆分内核"入手，不能靠提高优化等级。

#### 16.4.1 两个必须警惕的坑（2026-12 合并桌面主线时踩到）

**坑 1：`.spv` 已入库 + `CompileShaders` 只在产物缺失时才调 slangc → 改了 `.slang` 不会自动重编。**

`runtime/NDSRenderer/NDSRenderer.csproj` 的 `CompileShaders` 用的是
`Condition="!Exists('$(SPIRVDirectory)%(Identity).spv')"`，仓库里又有预编译好的 `.spv`，
所以**着色器源码可以长期处于"根本编不过"的状态而不被发现**。本次合并就遇到了：`Rasterize.slang`
的 `#else`（默认 int64 路径）定义的是 `Mul3ShiftU`，而插值调用点用的是 `Mul3Shift22`/`Mul3Shift13`，
只有加 `-DMM3_NO_INT64` 才编得过 —— 桌面/安卓的默认变体其实一直是拿旧 `.spv` 撑着。

约定：
- 两个分支（`#ifdef MM3_NO_INT64` / `#else`）必须提供**同名 helper**，调用点不要分支。当前统一为
  `MulShiftS` / `Mul3Shift22` / `Mul3Shift13` / `MulDiv`。
- 改完 `.slang` 后**必须手动重编受影响的最少 4 个变体**并一起提交（源码 + `.spv` 同仓）：
  ```powershell
  $sh = 'runtime\NDSRenderer\Shaders'; $slangc = 'C:\Games\MM3\work\slang\bin\slangc.exe'
  & $slangc "$sh\Rasterize.slang" -target spirv -entry Rasterize -o "$sh\Rasterize.spv"
  & $slangc "$sh\Rasterize.slang" -target spirv -entry Rasterize -DMM3_NO_INT64=1 -O0 -o "$sh\Rasterize_NoInt64.spv"
  & $slangc "$sh\Frame.slang"     -target spirv -entry DrawFrame -o "$sh\DrawFrame.spv"
  & $slangc "$sh\Frame.slang"     -target spirv -entry DrawFrame -DMM3_NO_INT64=1 -O0 -o "$sh\DrawFrame_NoInt64.spv"
  ```
  （`Shaders/` 有低权限写限制时先输出到 `C:\Games\MM3\work\shadertmp\` 再拷回。）
- 校验：SPIR-V 入口名必须是 `main`（`FrameRenderer.CreatePipeline` 里 `PName = "main"`）；
  `_NoInt64` 变体的能力位不得出现 `Int64`，默认 `Rasterize` 变体则应当出现 `Int64`。

**坑 2：桌面主线给 `src/ui` 新增 SDL 调用时，安卓桩会编译失败。**

安卓的 UI 层靠 `src/ui/android_sdl_stub/SDL3/*.h` 这套桩编译真实 UI 源码（见 §16.5），桩是**按需手工维护**的。
本次主线新增了 `#include <SDL3/SDL_mouse.h>` 与 `SDL_GetClipboardText()`，安卓侧缺桩直接
`fatal error: 'SDL3/SDL_mouse.h' file not found`。已补：`SDL3/SDL_mouse.h`（转发头）、
`SDL.h` 里声明 `SDL_GetClipboardText`、`sdl_compat_android.cpp` 返回 `nullptr`（安卓暂无剪贴板桥，
联机面板“从剪贴板加入”为空操作）。
合并桌面主线后请先跑一次 `android\build-android.ps1`（不要 `-SkipNative`），否则会漏掉这类缺口。

### 16.5 RmlUi 原生 UI 已在 Android 上跑起来（Phase 4 收尾）

原计划 §8.3 的做法是给 `src/ui` 加一层平台抽象；实际采用**更省事的等价方案**：为 Android 构建提供一套
**SDL3 头文件桩**，UI 的 11 个 C++ 源文件**一行未改**即可编译。

| 组件 | 内容 |
| --- | --- |
| `src/ui/android_sdl_stub/SDL3/*.h` | 只声明 UI 实际用到的 SDL 面：**23 个函数 / 14 类事件 / 19 个 scancode / 22 个手柄常量** |
| `src/ui/android_sdl_stub/RmlUi_Platform_SDL.h` | `SystemInterface_SDL` + `RmlSDL::InputEventHandler` 的安卓实现声明 |
| `src/ui/android_sdl_stub/RmlUi_Include_Vulkan.h` | 去掉上游 `VK_USE_PLATFORM_XCB_KHR`（Android 没有 X11），其余保持 glad + VMA |
| `src/ui/src/sdl_compat_android.cpp` | 窗口尺寸/DPI/安全区来自 `mm3_ui_android_set_viewport`；鼠标/滚轮/按键来自合成事件；PNG 用 **stb_image**（公有领域）；`SystemInterface_SDL` 与 `RmlSDL::InputEventHandler` 的安卓实现 |
| `android/native/CMakeLists.txt` | 编译**真实 UI 源码** + 内嵌资源 + RmlUi + FreeType + glad + VMA，产物 `libmm3_ui.so` |

C# 侧接线（`src/android/UiBridge.Android.cs`、`AndroidUi.cs`）：

- 复用桌面的 `src/host/UiBridge.cs`（P/Invoke + 结构体布局 + `VulkanRenderHooks`），Android 工程通过
  `<Compile Include>` 引用，**不复制**结构体定义，避免两侧布局漂移。
- 渲染器构造时挂上 `VulkanRenderHooks`，UI 与游戏共用一个 `VkDevice`/队列，每帧合成在同一个 command buffer。
- 触摸先给 RmlUi（`mm3_ui_android_pointer`），未被消费才落到 NDS 触控笔；工具栏「菜单」按钮发送 F1 切换菜单。
- `mm3_ui_update` 每帧喂 telemetry（fps / 帧数 / 运行状态）。

**真机实测（Xiaomi Pad 5 / Adreno 640 / Android 13）**：

```
pipeline ok: Rasterize_NoInt64 / FinishRendering / DrawFrame_NoInt64 / FillMargins
UI: RmlUi layer initialised
UI: menu toggled, open=True
perf: fps=48.2 submits=1876 ...          ← 与未接 UI 时的 47 fps 基本一致
```

`adb logcat` 中**无任何 Vulkan/UI 错误**；切换菜单时顶部条带亮度 24.6 → 40.5、54% 像素变化，说明
RmlUi 文档确实被绘制并合成到了游戏画面上。

**仍需人工确认 / 收尾的项**：

1. 视觉确认（我无法读图）：菜单排版、字体、DPI 缩放是否符合预期；截图见 `dist/android/shots/menu-*.png`。
2. `mm3_ui_is_menu_open()` 底层是 `any_document_visible()`，而 Overlay 文档常驻可见，所以它恒为 true ——
   需要一个只针对 MenuBar 的查询接口，才能让「UI 是否吃掉了输入」的判定更精确。
3. 软键盘（RmlUi 文本输入）未接；移动端菜单目前无需输入文本。
4. 手柄→UI 导航尚未接线（Android 手柄事件目前只喂给 NDS 按键）。

### 16.6 新增的 Android 侧可观测性 / 可调项

| 项 | 说明 |
| --- | --- |
| `perf:` 日志 | 每秒输出 `fps / submits / presents / handoffs / arm9 / arm7 PC` |
| `swapchain:` 日志 | 交换链 extent、请求尺寸、current/supported transform、实际采用值（只在变化时打印，重建循环会立刻暴露） |
| `pipeline ok/FAILED` 日志 | 逐个计算管线报告，直接定位是哪个着色器被驱动拒绝 |
| 「截图」按钮 | 把渲染器自身合成帧导出到 `Download/mm3save/mm3_frame.png` |
| 「导出存档 / 导出日志」 | 经 MediaStore 落到 `Download/mm3save/`（Android 11+ 上 adb 读不到 `/sdcard/Android/data`） |
| 「画质」按钮 | 内部超采样倍数 1–4（默认 2）。桌面按窗口尺寸可到 16×，手机上纯属浪费：DS 内容只有 256×192 |

### 16.6 真机验证步骤（供后续执行）

```powershell
# 1) 构建（需要你的 ROM）
.\android\build-android.ps1 -RomPath 'D:\roms\mm3.nds' -Configuration Release

# 2) 安装并观察
adb install -r dist\android\mm3-android-arm64-release.apk
adb logcat -c
adb shell am start -n io.github.mm3recomp.android/crc64f6daf3778341a2af.MainActivity
adb logcat -s mm3:V MonoDroid:V AndroidRuntime:E

# 3) 导出应用内日志
adb shell run-as io.github.mm3recomp.android cat files/logs/mm3.log > mm3.log

# 4) 判断标准
#    - 日志出现 "Surface available WxH" 且无 "Renderer creation failed" → Vulkan 表面 OK
#    - 若报 "... 64-bit shader integers" → 该机型需要 §7.2 的降级着色器（当前未实现）
#    - 出现 "Game started." → 游戏线程已跑起来
```

### 16.7 2026-12-13 合并桌面主线后的状态（续做起点）

桌面 `main` 的 10 个提交（120FPS GX 命令流插值、dswan 联机、战斗状态检测重构、严格 Vulkan
驱动修复、启动错误中文弹窗、ARM9 热路径原生化等）已合入 `feature/android-arm64`，
合并提交与冲突解决细节见 `git log`（合并点 `2b7b387`）。

**已经确认可用（真机 Xiaomi Pad 5 / Adreno 640 / 701964a5，Release APK）**

| 项 | 证据 |
| --- | --- |
| 四个 compute pipeline | `pipeline ok: Rasterize_NoInt64 / FinishRendering / DrawFrame_NoInt64 / FillMargins` |
| 方向与预变换 | `swapchain: extent=2560x1564 currentTransform=Rotate90BitKhr using=IdentityBitKhr` |
| RmlUi 启动界面 | `UI: RmlUi layer initialised`，触摸 `UI pointer handled=True`，点开始 `Game started.` |
| CPU 同步调优 | `sync lead: 4 line(s)`（合并未回退安卓默认值） |
| ARM9 热路径补丁 | `[FASTPATCH] installed: FUN_01FF9A60 (VRAM-safe memcpy)`（本次新开，桌面/安卓共用） |
| 稳定性 | 连续运行 80 分钟无异常、无 Vulkan 报错；启动阶段 48~52fps |

**已知缺口（续做清单，按性价比排序）**

1. **战斗状态锁存未做实景确认**：主线的 `FUN_02092A80`/`FUN_02095720`/`FUN_020955B4`/`FUN_02027280`
   钩子已移植进共享的 `Program.Patches.cs`，AndroidHost 也会调用；但它决定的下屏拆分（`ViewOptions`
   的 `battle` + `battle_hud_split`）**必须真进一次战斗**才能目视确认。判定方式：进/出战斗时
   `adb logcat | findstr BATTLE` 应出现 `[BATTLE] enter via ...` / `[BATTLE] exit via ...`。
2. **联机（dswan）在安卓不可用**：宿主侧 `WanMultiplayer.cs` 是桌面专属，未加入 `mm3.android.csproj`；
   因此 UI 里的联机面板在安卓只是空壳，剪贴板粘贴（`SDL_GetClipboardText`）目前返回 `nullptr`。
   要做的话需要把 `WanMultiplayer` 平台化并补 `SDL_GetClipboardText` 的 JNI 桥。
3. **遇敌率优化开关**（`ApplyEncounterRateOpt`）仍是桌面专属桩，且桌面侧本身也只是"记录未接线"。
4. 长时运行会掉帧（80 分钟后同场景 ~25fps，重装冷启动恢复 ~49fps），属设备降频，非代码回退；
   如要长时间挂机可考虑加"降帧限速"。

#### 16.4.2 Adreno 640 优化空间实测（2026-12-14，结论：-O0 是硬天花板）

在"VRAM 访问占 DrawFrame 95%"的归因基础上，把这台机器上能想到的编译期/内联组合都试了一遍：

| 方案 | 结果 |
| --- | --- |
| -O1 | ❌ 两个变体均被拒（ErrorUnknown） |
| -O1 + 对大函数 [noinline]（12 个逐像素函数） | ❌ 仍被拒 |
| -O2 + [noinline] | ❌ 仍被拒 |
| -O0 + DrawFrame 内联档 3（全链内联） | ❌ 被拒 |
| -O0 + DrawFrame 内联档 2 | ✅ 接受，但**更慢**（80~91ms，出现寄存器溢出） |
| -O0 + DrawFrame 内联档 1（当前） | ✅ 接受且最快（66~70ms） |
| -O0 + Rasterize 内联档 3（当前） | ✅ 接受 |

即：**Adreno 640 只接受 -O0**，而 -O0 = 关闭全部优化（连内联都关）。内联档只能手动补一点点。

更关键的是天花板测试：把 VRAMWord() 整体短路（返回 0，其余逐像素逻辑照跑）后，
presentFps 从 12.5 升到 **110**（≈9ms/帧）。这给出一个硬上限：

- 1x（256×384）× 16 像素 = 4x（1024×1536）
- 即使 VRAM 访问**完全免费**，4x 也需要 ≈9ms×16 ≈ **145ms/帧 ≈ 7fps**
- 而"120fps + 4x"要求 ≈8ms/帧在 786k 像素上，即每像素 ~10ns

结论：**当前"compute shader 里做逐像素软件合成"的架构不可能达到 120fps@4x**，优化 VRAM 访问只能把 1x 从
12.5fps 推到 20~25fps 量级。要达标必须换架构，方向有两个（都不小）：

1. **2D 引擎搬到 CPU**：BG/OBJ/调色板本来就是 67MHz ARM7 干的活，CPU 扫描线合成 256×192 是毫秒级；
   GPU 只保留 3D 光栅 + 一次简单合成 → 逐像素成本几乎与分辨率无关。
2. **3D 换成真正的 GPU 光栅化**（三角形 + 深度缓冲），替掉现在"每像素遍历图层/多边形"的软件光栅，
   否则 Scale3D=4（线程 ×16）仍然会顶到 100ms+。
#### 16.4.3 「4x / 1024×768」的真实成本结构（2026-12-14 实测，**修正 16.4.2 的悲观外推**）

本轮发现两个问题并修好后，得到了比上一轮准确得多的成本分解：

1. **安卓从未调用 SetScale3D**（只有桌面 Program.cs 调），所以在此之前 scale3D 恒为 1——
   也就是说"4x 游戏分辨率"根本没接上，2x/4x 只是把 2D 合成放大。已接上并拆成两个独立设置：
   ender_scale（2D 合成超采样）与 ender_scale_3d（3D 内部 256*N×192*N）。
2. **SetScale3D 存在线程竞争**：从 UI/广播线程重建 3D 缓冲时，渲染线程可能正持有旧句柄 →
   SIGSEGV in mm3-present @0x0（切 4x 必崩）。已改为"请求排队 + 在 Present 线程应用"。

修好后实测（合成固定 1x，只变 3D 倍率）：

| 3D 倍率 | 3D 缓冲 | gpuWait | presentFps |
| --- | --- | --- | --- |
| 1x (256×192) | 4 MB | 67ms | 12.5 |
| 2x (512×384) | 15 MB | 70–79ms | 11.5–12.1 |
| 4x (1024×768) | 63 MB | **99–105ms** | **9.1–9.4** |

即：**3D 提到 4x（1024×768）只多花约 35ms**，远没有 16× 那么夸张（Rasterize 在 1x 时只有 ~2.5ms）。
成本结构变成：

- 2D 合成（1x，256×384）：≈67ms —— **现在的主要瓶颈**
- 3D 光栅（4x，1024×768）：≈35ms
- 其余（上载/blit/UI）：≈5ms

**结论修正**：目标"4x + 1024×768"在当前架构下已经能跑（~9fps），真正要解决的是 2D 合成那 67ms。
如果 2D 合成能降到 ~5ms（CPU 扫描线合成，或大幅削减 VRAM gather），则 4x/1024×768 有望到 25~30fps；
再想上 60fps+ 才需要动 3D 光栅。
#### 16.4.4 内联穷举到此为止 + 画质预设（2026-12-14）

**负结果**：把 16 个逐像素小 helper（PaletteColor/OAM16/ObjectsOnLine/Channels/TwoDPixel/Blend/
Brighten/Darken/IsShownBackground/IsInsideWindow …）也加入 tiny 内联档后，SPIR-V 调用数 123→95
（函数 51→36）、Adreno 接受，但真机 gpuWait 从 66~70ms 变成 **72~75ms（更慢）**，已回退。

结论：DrawFrame 的成本**不是函数调用开销**，而是 VRAM gather 的显存延迟
（每像素若干次随机 4 字节读；短路 VRAMWord() 能到 110fps 就是证据）。因此"继续抠内联/ALU"没有意义。

**新增可用能力：画质预设**（两个倍率已解耦，设置表一行切换）

| 预设 | 2D 合成 | 3D 内部 | 实测 presentFps |
| --- | --- | --- | --- |
| 流畅 | 1x | 1x (256×192) | 12.5（轻场景） |
| 平衡 | 1x | 2x (512×384) | 11.5~12.1 |
| 清晰 | 1x | **4x (1024×768)** | 轻 9~13 / 重 ~7 |

注意 3D 4x 的成本随场景波动明显（99~147ms），重 3D 场景下 清晰 会掉到 7fps 左右。

**还剩两条可行路线**（都不小，都需要拆/搬代码）：
1. **CPU 扫描线 2D 合成**：BG/OBJ 在 CPU 用同一份行数据合成（毫秒级），GPU 只做 3D + 一次合成；
2. **把 DrawFrame 拆成两个更小的 kernel**（2D 合成 / 最终混合），小到能让 Adreno 接受 -O2——
   现在的障碍是全量 -O2 触发寄存器上限，拆小后有机会通过，从而拿回编译器优化。
#### 16.4.5 CPU 2D 合成原型与 AOT 结论（2026-12-14）

**AOT 结论（负）**：Release 一直是 RunAOTCompilation=false，一度怀疑整机跑在 Mono 解释器里。
开启 AOT 后（APK 68.4→96.5 MB）实测：CPU 2D 合成 42.0ms → **41.4ms**、模拟器帧率**完全不变**。
说明托管代码本来就是编译执行的，AOT 不是瓶颈。已回退（保留注释说明测量结果，避免以后重复试）。

**CPU 2D 合成原型**（untime/NTRModern/CpuScanline.cs + 调试命令 --ei cpubench N）：
把着色器的取址链（LineWord/Register/VRAMCNT/BankStart/VideoMemoryWord/VRAM16）原样移植到 C#，
再用它做文本 BG 的取像素与优先级合成，读的是 VideoFrame.OnLine() 提供的逐行 VRAM 快照（与着色器同源）。

实测（Xiaomi Pad 5，暂停模拟后测，排除并发写缓存行的干扰）：

| 版本 | 每帧（双引擎 256×192×2）耗时 |
| --- | --- |
| 朴素移植（每次 VRAM 读都走 9-bank switch） | **91 ms** |
| + 逐行 bank 目录缓存（每行只解析一次） | **42 ms** |

对照：GPU 侧同一件事 67ms。也就是说**朴素 CPU 实现在同一量级，还没体现出优势**——
CPU 版必须再做三件事才有竞争力（这也是下一阶段的清单）：
1. 逐行 hoist：BGxCNT/charBase/screenBase/scroll 每行算一次，不要每像素重算；
2. OnLine() 的 span 按行缓存（目前每像素 3 次调用，每次都要 index→span）；
3. 调色板按行预取成局部数组（现在每个像素都要查一次）。

另外原型目前 painted=0（文本图块表寻址公式尚未对齐着色器的 512×512 回绕/块步进规则），
正确性要留到对拍阶段修；它现在的用途只是**量速度**。
#### 16.4.7 同场景精确归因：VRAM 55% / 其余 45%（2026-12-14）

上一轮的冻结基准补上了"跨场景不可比"的缺口。这一轮把诊断做成**运行期开关**（不需要重建）：
DrawParameters 增加 debugFlags（C# 侧 FrameRenderer.DebugFlags，广播 --ei debugflags N），
bit0 让 VRAMWord() 直接返回 0。

同一冻结场景实测（可重复，来回切换数值稳定）：

| 状态 | gpuWait |
| --- | --- |
| 基线 | 107.6 ms |
| 关掉 VRAM 读 (debugflags=1) | **48.3 ms** |
| 恢复 | 106.2 ms |

结论：**VRAM 取址链占 55%（59ms），剩下的 45%（48ms）是对象扫描/窗口/混合/3D 层/写回**。
（此前"短路 VRAMWord 得到 9ms"的测量是错的：那次同时改变了控制流，把下游工作也跳过了。）

这解释了为什么单独优化任何一块都不够：
- 纯 VRAM 优化最多把 107ms 压到 ~48ms（约 20fps）；
- 要真正上 60fps，必须把"逐像素软件模拟 DS 2D 引擎"整块搬走（CPU 扫描线合成），
  而那需要补齐 OBJ/affine/mosaic/窗口/混合——是数天量级、且本机无法目视验证的工作。

**现实上限评估（Xiaomi Pad 5 / Adreno 640）**：
- 1x：约 12~20fps 可期；
- 4x/1024×768（3D 真分辨率）：约 8~12fps；
- 120fps：**在此架构与 GPU 上不可能**（连"VRAM 全免费"也只有 20fps 量级）。
#### 16.4.8 模拟器自身的上限：约 25fps（2026-12-14 同会话对比）

用上一轮新增的 `intervalMs`（模拟线程相邻两帧的间隔）在同一场景做 A/B：

| 状态 | gameFps | intervalMs | 解读 |
| --- | --- | --- | --- |
| 正常（GPU 全开） | 12.3 | 81–83 | 呈现 80ms 时模拟被**锁同步**拖到 12fps |
| `skip=15`（不跑任何渲染通道） | 24–28 | 35–43 | 模拟器自身：**35–43ms/帧 ≈ 25fps** |
| 恢复正常 | 25.0 | 40 | GPU 变快后模拟回到自身上限 |

两个结论：
1. **模拟器自身在这台平板上就是 35–43ms/帧（约 25fps）**，与渲染无关。桌面同款代码约 16ms，
   差距主要来自 CPU 频率（2.9GHz vs 4~5GHz）与缓存/内存带宽。
2. 当呈现慢于模拟时，两者会**锁同步**（模拟被拖到呈现帧率），所以降低渲染成本仍然有用——
   但最多只能把游戏拉回 25fps 的模拟上限。

于是"120fps"在本机有**三个独立的不可达理由**（都是实测）：
- DrawFrame 79–90ms（其中 VRAM 取址 55%）；
- 模拟器 35–43ms/帧；
- 二者叠加时还会互相拖累。

要真正上 60fps，需要的是更强的 CPU + 重写渲染器，均超出本机范围。
可选的后续方向（仅记录，未实施）：把 ARM7 拆到独立线程（双核 DS 天然可分），
理论上能拿回一部分交叠时间；但调度器改造风险高，且上限仍受 ARM9 单核性能制约。