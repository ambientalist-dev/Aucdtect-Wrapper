@echo off
setlocal
cd /d "%~dp0"
echo ============================================================
echo Aucdtect Wrapper 0.7.5 - ONE-CLICK BUILD
echo ============================================================
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Build-Release.ps1"
set "BUILD_EXIT=%ERRORLEVEL%"
echo.
if not "%BUILD_EXIT%"=="0" (
    echo BUILD FAILED. See build-logs for the detailed log.
) else (
    echo BUILD SUCCEEDED. Open release\Aucdtect-Wrapper-0.7.5 to run the application.
)
echo.
pause
exit /b %BUILD_EXIT%
