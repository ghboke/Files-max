@echo off
chcp 65001 >nul
setlocal
set "SCRIPT_DIR=%~dp0scripts"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%\Uninstall-Portable.ps1"
echo.
pause
