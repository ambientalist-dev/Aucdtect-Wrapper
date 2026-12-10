@echo off
setlocal
set "SCRIPT=%~dp0scripts\Build-Quick-Release.ps1"
if not exist "%SCRIPT%" (
    echo ERROR: Cannot find scripts\Build-Quick-Release.ps1
    pause
    exit /b 1
)
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%"
set "RC=%ERRORLEVEL%"
echo.
if not "%RC%"=="0" echo QUICK BUILD FAILED.
pause
exit /b %RC%
