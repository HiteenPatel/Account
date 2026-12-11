@echo off
rem Run once as Administrator: hosts LIVE on this server so it starts at boot, without anyone logged in,
rem and restarts itself if it stops. Remove with:  schtasks /Delete /TN "Accounts LIVE" /F
schtasks /Create /TN "Accounts LIVE" /TR "\"%~dp0host-live.bat\"" /SC ONSTART /RU SYSTEM /RL HIGHEST /F
netsh advfirewall firewall show rule name="Accounts Web 7579" >nul 2>&1 || netsh advfirewall firewall add rule name="Accounts Web 7579" dir=in action=allow protocol=TCP localport=7579
schtasks /Run /TN "Accounts LIVE"
