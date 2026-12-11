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

## 2. 现有补丁与功能资料库优先检索
- `C:\Games\MM3\mm3-modkit` 包含 MM3 补丁工具箱的成熟功能实现与地址偏移（如 `features/low_encounter.json` 遇敌率曲线、`8dir_axis_collision` 等）。
- 凡涉及游戏本体玩法改造、内存偏移定位或功能补丁，**优先检索 `C:\Games\MM3\mm3-modkit`**，避免重复逆向。

## 3. Git 提交规范
- 所有 `git commit` 日志必须使用**清晰详细的中文**，逐项写明本次修复的 Bug 与新增的功能，禁止省略 Bug 修复明细。
- 本地发布目录（`dist/`、`dist_r2r/`、`dist_r2r_bg_map/`）与 ROM 文件严禁提交至 Git 仓库。
