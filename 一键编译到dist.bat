@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
echo ============================================================
echo  Metal Max 3 - 一键编译更新到 dist
echo  保留 data\settings.ini / saves / cheats / texturepack(高清包) / ROM
echo ============================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build_update_dist.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" (
    echo [失败] 构建未完成，退出码 %RC%。请查看上面的错误信息。
) else (
    echo [完成] dist 已更新，可运行 dist\mm3.exe 测试。
)
echo.
pause
exit /b %RC%
