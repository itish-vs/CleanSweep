@echo off
setlocal
cd /d "%~dp0"
where dotnet >nul 2>&1
if errorlevel 1 (
    echo .NET 10 SDK required: https://dotnet.microsoft.com/download/dotnet/10.0
    pause
    exit /b 1
)
powershell.exe -NoProfile -File "%~dp0Build-Windows.ps1"
set "result=%ERRORLEVEL%"
if not "%result%"=="0" (
    echo Build failed. Review errors above.
) else (
    echo Build complete. Open publish\win-x64\CleanSweep.exe
)
pause
exit /b %result%
