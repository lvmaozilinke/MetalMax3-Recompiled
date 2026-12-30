@echo off
setlocal
for %%I in ("%~dp0..\..\..\..\..") do set "MM3_REPO=%%~fI"
set "MM3_BATTLE_COMMAND_THEME=%~dp0theme.rcss"
if not exist "%MM3_REPO%\dist\mm3.exe" (
    echo Game executable missing. Build the dist directory first.
    pause
    exit /b 1
)
pushd "%MM3_REPO%\dist" || exit /b 1
start "" "mm3.exe" %*
popd
