@echo off
setlocal
chcp 65001 >nul

set "SCRIPT_DIR=%~dp0"
set "PS_SCRIPT=%SCRIPT_DIR%DownloadSDKs.ps1"

if not exist "%PS_SCRIPT%" (
    echo [ERROR] DownloadSDKs.ps1 not found next to this script.
    pause
    exit /b 1
)

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PS_SCRIPT%" %*
set "EXIT_CODE=%ERRORLEVEL%"

echo.
if %EXIT_CODE% neq 0 (
    echo [FAILED] Some SDKs could not be downloaded. Check the log above.
) else (
    echo [DONE] Runtime DLLs are in Assets\GRRP\Plugins\x86_64
)

pause
exit /b %EXIT_CODE%
