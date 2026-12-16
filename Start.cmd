@echo off
setlocal
cd /d "%~dp0"
if exist "release\OperationsLab.exe" (
    cd release
    echo Local - the browser opens automatically. Press Ctrl+C to stop.
    OperationsLab.exe
) else (
    dotnet run --project src
)
if errorlevel 1 pause
