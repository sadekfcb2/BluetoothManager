@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-BluetoothManager.ps1" -LaunchAfterInstall
pause
