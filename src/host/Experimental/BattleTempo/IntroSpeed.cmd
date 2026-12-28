@echo off
setlocal
pushd "%~dp0..\..\bin\Release\net10.0" || exit /b 1
if not exist "data\mm3.nds" (
  echo Missing data\mm3.nds
  pause
  popd
  exit /b 1
)
choice /c 124 /m "Battle intro wait speed: 1=original, 2=2x, 4=4x"
if errorlevel 255 exit /b 1
if errorlevel 3 (set "MM3_BATTLE_INTRO_SPEED=4") else if errorlevel 2 (set "MM3_BATTLE_INTRO_SPEED=2") else (set "MM3_BATTLE_INTRO_SPEED=1")
start "" mm3.exe
popd
endlocal
