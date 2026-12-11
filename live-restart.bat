@echo off
rem Restarts LIVE in the background (no window). Also use this to start it after live-stop.bat.
schtasks /End /TN "Accounts LIVE" >nul 2>&1
taskkill /F /IM AccountsWeb.exe >nul 2>&1
ping -n 3 127.0.0.1 >nul
schtasks /Run /TN "Accounts LIVE"
echo LIVE restarting - open http://192.168.119.191:7579 in a few seconds.
pause
