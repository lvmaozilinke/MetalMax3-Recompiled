@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
if exist "D:\dotnet\sdk\10.*" if exist "D:\dotnet\dotnet.exe" (
    set "DOTNET_ROOT=D:\dotnet"
    set "PATH=D:\dotnet;%PATH%"
)
echo ============================================================
echo  Metal Max 3 - Build and update dist (one click)
echo  Preserve: data\settings.ini, saves, cheats, texturepack, ROM
echo ============================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build_update_dist.ps1" %*
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" (
    echo [ERROR] Build failed, exit code %RC%. See messages above.
) else (
    echo [OK] dist updated. Run dist\mm3.exe to test.
)
echo.
pause
exit /b %RC%
