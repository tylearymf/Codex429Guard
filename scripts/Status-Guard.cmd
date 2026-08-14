@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Codex429Guard.ps1" -Action Status
exit /b %errorlevel%
