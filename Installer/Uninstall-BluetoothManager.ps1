[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\BluetoothManager"),
    [switch]$RemoveUserData = $false
)

$ErrorActionPreference = "SilentlyContinue"

Write-Host "Uninstalling Bluetooth Manager..." -ForegroundColor Cyan

# Stop running app
Get-Process -Name "BluetoothManager" -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

# Remove startup entry if enabled
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
if (Get-ItemProperty -Path $runKey -Name "BluetoothManager" -ErrorAction SilentlyContinue) {
    Remove-ItemProperty -Path $runKey -Name "BluetoothManager" -Force
}

# Remove shortcuts
Remove-Item -Path (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Bluetooth Manager") -Recurse -Force
Remove-Item -Path (Join-Path ([Environment]::GetFolderPath("Desktop")) "Bluetooth Manager.lnk") -Force

# Remove Add/Remove Programs registration
Remove-Item -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\BluetoothManager" -Recurse -Force

# Remove application binaries
if (Test-Path $InstallDir) {
    Remove-Item -Path $InstallDir -Recurse -Force
}

if ($RemoveUserData) {
    $dataDir = Join-Path $env:LOCALAPPDATA "BluetoothManager"
    if (Test-Path $dataDir) {
        Remove-Item -Path $dataDir -Recurse -Force
    }
}

Write-Host "Bluetooth Manager uninstalled cleanly. Windows Bluetooth pairings were NOT modified." -ForegroundColor Green
