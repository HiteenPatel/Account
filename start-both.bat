@echo off
rem Starts LIVE (port 7579) and UAT (port 7580) together, each in its own window.
start "Accounts LIVE" cmd /k ""%~dp0start.bat""
start "Accounts UAT" cmd /k ""%~dp0start-uat.bat""
