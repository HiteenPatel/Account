@echo off
rem UAT / test site: same code as live, runs on its own port with its own database (Accounts_UAT).
rem First start copies the live database into Accounts_UAT. Live (start.bat, port 7579) is not touched.
setlocal
title Accounts UAT - port 7580
color 0E
set PORT=7580
set OUT=%~dp0publish-uat
cd /d "%~dp0AccountsWeb"

echo Stopping anything running on port %PORT%...
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":%PORT% .*LISTENING"') do (
    echo   killing PID %%P
    taskkill /F /PID %%P >nul 2>&1
)
ping -n 2 127.0.0.1 >nul

echo Building UAT copy into %OUT% ...
dotnet publish -c Release -o "%OUT%" --artifacts-path "%~dp0uat-build" --nologo -v q
if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
)

echo Starting UAT site on http://localhost:%PORT% ...
cd /d "%OUT%"
start "" http://localhost:%PORT%
dotnet AccountsWeb.dll --environment UAT --urls http://0.0.0.0:%PORT%
