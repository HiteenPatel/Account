@echo off
rem Keeps the LIVE site (port 7579) running. Started at boot by the "Accounts LIVE" scheduled task
rem (install-live-host.bat). If the site stops, it is started again within a few seconds.
rem While live.paused exists (deploy/rollback copying files) it waits instead of restarting.
setlocal
set ROOT=%~dp0
set LIVE=%ROOT%publish-live
set LOG=%ROOT%host-live.log
:loop
if exist "%ROOT%live.paused" ( ping -n 3 127.0.0.1 >nul & goto loop )
netstat -ano | findstr /r /c:":7579 .*LISTENING" >nul
if not errorlevel 1 ( ping -n 6 127.0.0.1 >nul & goto loop )
if not exist "%LIVE%\AccountsWeb.dll" ( ping -n 11 127.0.0.1 >nul & goto loop )
echo %date% %time% starting LIVE>>"%LOG%"
cd /d "%LIVE%"
AccountsWeb.exe --urls http://0.0.0.0:7579 >>"%LOG%" 2>&1
echo %date% %time% LIVE stopped (exit %errorlevel%)>>"%LOG%"
ping -n 4 127.0.0.1 >nul
goto loop
