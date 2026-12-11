@echo off
rem Fully stops LIVE: ends the "Accounts LIVE" background task and the AccountsWeb.exe site (port 7579).
schtasks /End /TN "Accounts LIVE"
taskkill /F /IM AccountsWeb.exe
echo LIVE stopped. Run live-restart.bat to start it again.
pause
