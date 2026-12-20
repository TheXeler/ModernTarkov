@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
if errorlevel 1 (
    echo Build or deployment failed. 1>&2
    exit /b 1
)
exit /b 0
