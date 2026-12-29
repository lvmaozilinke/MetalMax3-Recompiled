@echo off
chcp 65001 >nul
if not exist "%~dp0dist\MMCHAR.html" (
    echo 未找到角色外观工作台，请先用合并中文版运行根目录的「一键编译到dist.bat」。
    echo 使用说明见 tools\CharacterPacks\README.md
    pause
    exit /b 1
)
start "" "%~dp0dist\MMCHAR.html"
