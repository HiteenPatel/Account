@echo off
rem LIVE site (port 7579). Runs the approved copy in publish-live; it does NOT build from the code.
rem New versions reach live only through the "Deploy to LIVE" button on the UAT site (deploy-live.bat).
setlocal
title Accounts LIVE - port 7579
color 0A
set PORT=7579
set LIVE=%~dp0publish-live

echo Stopping anything running on port %PORT%...
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":%PORT% .*LISTENING"') do (
    echo   killing PID %%P
    taskkill /F /PID %%P >nul 2>&1
)
ping -n 2 127.0.0.1 >nul

if not exist "%LIVE%\AccountsWeb.dll" (
    echo No approved live copy yet: making the first one from the current code...
    cd /d "%~dp0AccountsWeb"
    dotnet publish -c Release -o "%LIVE%" --artifacts-path "%~dp0live-build" --nologo -v q
    if errorlevel 1 (
        echo Build failed.
        pause
        exit /b 1
    )
)

echo Starting Accounts LIVE on http://localhost:%PORT% ...
cd /d "%LIVE%"
start "" http://localhost:%PORT%
dotnet AccountsWeb.dll --urls http://0.0.0.0:%PORT%
