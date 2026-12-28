# MM3-StaticRecomp 项目开发与构建规范

## 1. 外部编译依赖（`C:\Games\MM3\work\` 切勿随意删除）
- 本项目编译着色器（`.slang` → `.spv`）与原生 UI（`mm3_ui.dll`）依赖 `C:\Games\MM3\work\` 下的两个外部工具目录：
  1. `C:\Games\MM3\work\slang\bin\slangc.exe`（Slang 编译器）
  2. `C:\Games\MM3\work\rmlui_ref\`（RmlUi 6.3 源码，被 `src/ui/build` 引用）
- **若 `C:\Games\MM3\work\` 误删，按以下方式快速恢复**：
  - RmlUi 6.3：`git clone --depth 1 --branch 6.3 https://github.com/mikke89/RmlUi.git C:\Games\MM3\work\rmlui_ref`
  - Slang：从 GitHub `shader-slang/slang` 最新 Release 下载 `windows-x86_64.zip`，用 `curl.exe -sSL` + `tar.exe -xf` 解压至 `C:\Games\MM3\work\slang`
- **着色器编译 ACL 注意事项**：`runtime/NDSRenderer/Shaders/` 存在低权限写限制，调用 `slangc.exe` 时需先 `-o C:\Games\MM3\work\<Name>.spv` 输出到中转目录，再拷贝覆盖回 `Shaders/` 目录。
- **UI 编译注意事项**：使用 VS CMake 构建 `src/ui/build` 前必须先加载 `vcvars64.bat` 环境。
  - 本机 VS 18 Insiders 路径：`C:\Program Files\Microsoft Visual Studio\18\Insiders\VC\Auxiliary\Build\vcvars64.bat`（`vswhere` 需加 `-prerelease`）；构建输出位于 `src/ui/build/out/mm3_ui.dll`。
  - **中文 MSVC + Ninja 头文件依赖陷阱**：中文 MSVC 输出 `注意: 包含文件:`，Ninja 不会追踪 `.hpp` 变更，修改头文件后**必须先删除** `src/ui/build/CMakeFiles/mm3_ui.dir/src/*.obj` 再执行 `cmake --build`，防止类大小不一致导致 `0xc0000374` 堆越界崩溃。

## 2. 现有补丁与功能资料库优先检索
- `C:\Games\MM3\mm3-modkit` 包含 MM3 补丁工具箱的成熟功能实现与地址偏移（如 `features/low_encounter.json` 遇敌率曲线、`8dir_axis_collision` 等）。
- 凡涉及游戏本体玩法改造、内存偏移定位或功能补丁，**优先检索 `C:\Games\MM3\mm3-modkit`**，避免重复逆向。

## 3. Git 提交规范
- 所有 `git commit` 日志必须使用**清晰详细的中文**，逐项写明本次修复的 Bug 与新增的功能，禁止省略 Bug 修复明细。
- 本地发布目录（`dist/`、`dist_r2r/`、`dist_r2r_bg_map/`）与 ROM 文件严禁提交至 Git 仓库。

## 4. 运行时与渲染关键约束
- **RmlUi Vulkan 裁切**：圆角/动画窗口走 `EnableClipMask` + `RenderToClipMask`，滚动溢出问题需检查 `src/ui/src/rml_vk_renderer.cpp` 的硬件 Scissor AABB 交集实现，而非仅改 CSS。
- **自重启环境变量清理**：`MM3_ACT_RESTART_APP` 拉起新进程前，必须在 `ProcessStartInfo.Environment` 中移除宿主注入的 `MM3_IR_SCALE` / `MM3_HD_BATTLE_BG` / `MM3_CPU_BUDGET_SCALE` / `MM3_UNLOCK_GE_CYCLES`，避免子进程继承旧值覆盖 `settings.ini`。
- **战斗状态检测**：纯事件锁存、禁用帧号超时。进战斗由 `FUN_02092A80` / `FUN_02095720` / `FUN_02027280` 置位；出战斗由 `FUN_020955B4`（终态清理，免推摇杆）与 `FUN_02027280`（大世界相机）清位。禁止将 `FUN_02095720` 返回或 `FUN_02039C94`/`FUN_02039E74`/`FUN_020272A4` 用作清位。
- **性能监控与 Windows 打包**：叠加层 FPS 取 `min(VBlank FPS, GPU Present FPS)` 并展示 `GPU waitGpuMs`；`src/host/mm3.csproj` 保持 `<OutputType>WinExe</OutputType>`（缺 .NET 10 时自动弹窗引导下载，对外分发建议 `--self-contained true`）。

## 5. 功能包 README 维护规范
- 新建或修改功能包、通用模块、UI 组件时，必须在对应包目录创建或同步更新中文 `README.md`，已有 README 则直接维护。
- README 应说明包的用途、目录及文件职责、运行入口与主要流程、启用和调试方法、依赖关系，以及常见修改位置。涉及原版函数、内存地址或选项返回值时，说明其用途和适用版本。
- 文档应与实际代码一致，明确当前支持范围和待验证事项。功能扩展、入口变更或行为修复时同步更新对应包的文档。
