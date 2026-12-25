@echo off
setlocal
powershell.exe -NoProfile -File "%~dp0recover-launch.ps1" -Action VerifyProfile
set "result=%errorlevel%"
echo Area profile diagnostics only. Overlay was not started. Exit code %result%.
if not defined CI pause
exit /b %result%
