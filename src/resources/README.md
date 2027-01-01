# 项目资源

以 src/resources 为根目录。团队单独同步 original、custom、ui/images 和 ui/fonts，避免同步工具覆盖 Git 管理的文件。首次迁移请同步完整图片包，git pull 不会移动被忽略的旧图片。

| 目录 | 用途 | 默认允许 Git 添加 |
| --- | --- | --- |
| original/ | 从 ROM 提取的素材和原始数据，包括提取出的 JSON | 无 |
| custom/ | sprites、animations、effects、audio 分别存自制精灵、动画、特效、音频 | 无 |
| ui/images/、ui/fonts/ | 图片、字体 | 无 |
| data/ | items、skills、monsters、characters 下的可共享数据 | .json |
| localization/ | zh-CN、ja-JP、en-US 下的可共享文本 | .json、.csv |

根目录的 README.md 可提交。其他文件默认忽略。仓库根目录 .gitignore 按路径和扩展名筛选，无法判断内容来源。只将确认可以共享的文件放入允许提交的路径。用 git status --short --untracked-files=all src/resources 检查待提交范围。Git 不保存空目录，按需创建即可。

## 已接入构建的图片

目前只有下表中的图片使用新路径。其他目录预留，放入文件不会自动加载。已有布局、样式、字体、数据、许可证和工具仍使用原路径。

| 原目录 | src/resources 下的新位置 | 引用与输出 |
| --- | --- | --- |
| src/ui/res/static/icons | ui/images/icons/shared | battle_command.cpp、SharedIcons.cs 使用公共图标 |
| src/ui/res/images | ui/images | game-dialog/theme.rcss 使用对话框图片 |
| src/ui/res/prompts | ui/images/prompts | prompts.cpp、overlay.cpp、prelaunch.cpp 使用按键提示 |
| src/host/Resources | ui/images/icons/app/mm3_icon.ico | mm3.csproj 设置应用图标 |
| src/host/NativeGame/Resources | ui/images/cursors/sell_cursor.png | StampShopSellRenderer.cs 读取外置光标或嵌入的 SellCursor.png |
| src/host/Features/StampShopSell/icons | ui/images/icons/stamp-shop | mm3.csproj 将 PNG 复制到输出目录的 icons/，供出售界面使用 |

同步后先构建 mm3_ui，再在项目根目录运行 `./build.ps1`。src/ui/CMakeLists.txt 和 cmake/EmbedFiles.cmake 把三组 UI 图片嵌入 DLL，资源名仍为 res/ 开头。build.ps1 还将这些 PNG 复制到 dist/data/resources/ 下的 static/icons、images、prompts，光标放在 static/icons/。新增 UI 图片放在表中对应目录的第一层。

调试时可直接替换输出目录中的图片并重启。src/ui/src/host.cpp 优先读取外置文件，若仍显示旧图，检查输出目录有无旧副本。没有素材包时，部分图片可能缺失。检查忽略规则可运行 `git check-ignore -v src/resources/test.txt`。编译产物和发布目录可能包含素材，请单独管理。
