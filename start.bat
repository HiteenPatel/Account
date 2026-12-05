@echo off
setlocal
title Accounts LIVE - port 7579
color 0A
set PORT=7579
cd /d "%~dp0AccountsWeb"

echo Stopping anything running on port %PORT%...
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":%PORT% .*LISTENING"') do (
    echo   killing PID %%P
    taskkill /F /PID %%P >nul 2>&1
)
ping -n 2 127.0.0.1 >nul

echo Building...
dotnet build -c Release --nologo -v q
if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
)

echo Starting Accounts site on http://localhost:%PORT% ...
start "" http://localhost:%PORT%
dotnet run -c Release --no-build --no-launch-profile
