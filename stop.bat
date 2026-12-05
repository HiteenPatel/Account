@echo off
rem Stops only the LIVE site (port 7579). The other site keeps running.
set PORT=7579
set FOUND=
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":%PORT% .*LISTENING"') do (
    echo Stopping LIVE site, PID %%P
    taskkill /F /PID %%P >nul 2>&1
    set FOUND=1
)
if not defined FOUND echo LIVE site is not running on port %PORT%.
ping -n 3 127.0.0.1 >nul
