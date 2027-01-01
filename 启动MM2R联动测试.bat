@echo off
setlocal
set "ROOT=%~dp0"
set "MM3_MM2R_ROM=%ROOT%dist\data\mm2r.nds"
set "MM3_ENABLE_MM2R_CHAR_INJECT=1"
echo [MM2R] MM3_MM2R_ROM=%MM3_MM2R_ROM%
echo [MM2R] MM3_ENABLE_MM2R_CHAR_INJECT=%MM3_ENABLE_MM2R_CHAR_INJECT%
if not exist "%MM3_MM2R_ROM%" (
    echo [ERROR] Not found: "%MM3_MM2R_ROM%"
    pause
    exit /b 1
)
if not exist "%ROOT%dist\data\mm3.nds" (
    echo [ERROR] Not found: "%ROOT%dist\data\mm3.nds"
    pause
    exit /b 1
)
if not exist "%ROOT%dist\mm3.exe" (
    echo [ERROR] Not found: "%ROOT%dist\mm3.exe"
    pause
    exit /b 1
)
start "" /D "%ROOT%dist" "%ROOT%dist\mm3.exe" --rom "%ROOT%dist\data\mm3.nds"
endlocal
