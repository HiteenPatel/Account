@echo off
rem Puts a built version onto LIVE (publish-live) and restarts live.
rem   deploy-live.bat                    - the version running on UAT (publish-uat)
rem   deploy-live.bat publish-live-next  - the chosen changes, built by the UAT "Deploy to LIVE" screen
rem The previous live version is kept in publish-live-prev (run rollback-live.bat to go back).
setlocal
title Deploy to LIVE
set ROOT=%~dp0
set SRC=%~1
if "%SRC%"=="" set SRC=publish-uat
set LOG=%ROOT%deploy-live.log
if not exist "%ROOT%%SRC%\AccountsWeb.dll" (
    echo %date% %time% No build found in %SRC%.>>"%LOG%"
    exit /b 1
)
echo ==== %date% %time% deploy %SRC% to LIVE>>"%LOG%"

echo Stopping LIVE (port 7579)...
echo paused>"%ROOT%live.paused"
for /f "tokens=5" %%P in ('netstat -ano ^| findstr /r /c:":7579 .*LISTENING"') do taskkill /F /PID %%P >nul 2>&1
ping -n 3 127.0.0.1 >nul

if exist "%ROOT%publish-live\AccountsWeb.dll" robocopy "%ROOT%publish-live" "%ROOT%publish-live-prev" /MIR /R:3 /W:1 /NFL /NDL /NJH /NJS >>"%LOG%"
robocopy "%ROOT%%SRC%" "%ROOT%publish-live" /MIR /R:5 /W:1 /NFL /NDL /NJH /NJS >>"%LOG%"
if errorlevel 8 echo Copy FAILED - previous files may remain>>"%LOG%"

echo Starting LIVE...
del "%ROOT%live.paused" 2>nul
rem If the "Accounts LIVE" boot task hosts live, its watchdog restarts it (the task is started if it has stopped);
rem otherwise open a window.
schtasks /Query /TN "Accounts LIVE" >nul 2>&1
if errorlevel 1 (
    start "Accounts LIVE - port 7579" cmd /k ""%ROOT%start.bat""
) else (
    schtasks /Query /TN "Accounts LIVE" /FO LIST | findstr /c:"Running" >nul || schtasks /Run /TN "Accounts LIVE" >nul
)
echo done>>"%LOG%"
