@echo off
rem Puts the previous live version (publish-live-prev, saved by the last deploy) back on LIVE.
setlocal
set ROOT=%~dp0
if not exist "%ROOT%publish-live-prev\AccountsWeb.dll" ( echo No previous live version saved. & pause & exit /b 1 )
echo paused>"%ROOT%live.paused"
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":7579 .*LISTENING"') do taskkill /F /PID %%P >nul 2>&1
ping -n 3 127.0.0.1 >nul
robocopy "%ROOT%publish-live-prev" "%ROOT%publish-live" /MIR /R:5 /W:1 /NFL /NDL /NJH /NJS
del "%ROOT%live.paused" 2>nul
rem If the "Accounts LIVE" boot task hosts live, its watchdog restarts it (the task is started if it has stopped);
rem otherwise open a window.
schtasks /Query /TN "Accounts LIVE" >nul 2>&1
if errorlevel 1 (
    start "Accounts LIVE - port 7579" cmd /k ""%ROOT%start.bat""
) else (
    schtasks /Query /TN "Accounts LIVE" /FO LIST | findstr /c:"Running" >nul || schtasks /Run /TN "Accounts LIVE" >nul
)
