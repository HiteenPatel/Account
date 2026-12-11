@echo off
rem Stops only the UAT site (port 7580). The other site keeps running.
set PORT=7580
set FOUND=
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":%PORT% .*LISTENING"') do (
    echo Stopping UAT site, PID %%P
    taskkill /F /PID %%P >nul 2>&1
    set FOUND=1
)
if not defined FOUND echo UAT site is not running on port %PORT%.
ping -n 3 127.0.0.1 >nul
