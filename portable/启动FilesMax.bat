@echo off
chcp 65001 >nul
setlocal
set "SCRIPT_DIR=%~dp0scripts"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%\Launch-Portable.ps1" %*
if not %errorlevel%==0 (
    echo.
    echo Launch failed. Press any key to exit...
    pause >nul
)
