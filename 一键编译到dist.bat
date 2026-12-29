@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"

rem 广域网联机原生库 dswan.dll 已随仓库提交，构建固定使用这一份
if not exist "%~dp0src\host\native\dswan.dll" (
    echo [错误] 缺少 src\host\native\dswan.dll（广域网联机原生库，已随仓库提交）。
    echo         请重新拉取仓库，或恢复该文件后再编译。
    pause
    exit /b 1
)

if exist "D:\dotnet\sdk\10.*" if exist "D:\dotnet\dotnet.exe" (
    set "DOTNET_ROOT=D:\dotnet"
    set "PATH=D:\dotnet;%PATH%"
)
echo ============================================================
echo  Metal Max 3 - Build and update dist (one click)
echo  Preserve: data\settings.ini, saves, cheats, texturepack, battle_effects, ROM
echo ============================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build_update_dist.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" (
    echo [ERROR] Build failed, exit code %RC%. See messages above.
) else (
    echo [OK] dist updated. Run dist\mm3.exe to test.
    if exist "%~dp0dist\tools\MMFX.html" echo [OK] Battle effects editor: dist\tools\MMFX.html
    if exist "%~dp0dist\tools\MMCHAR.html" echo [OK] Character appearance editor: dist\tools\MMCHAR.html
)
echo.
if /I not "%~1"=="-NoPause" pause
exit /b %RC%
