@echo off
setlocal
cd /d "%~dp0phase4-test"
if errorlevel 1 exit /b 1
echo PHASE 4 TEST ONLY - synthetic data - no SQL Server
Phase4Test.exe %*
if errorlevel 1 pause
