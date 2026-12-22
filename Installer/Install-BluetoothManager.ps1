[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\BluetoothManager"),
    [switch]$CreateDesktopShortcut = $true,
    [switch]$LaunchAfterInstall = $false
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourceDir = Join-Path $scriptDir "..\dist\Release\win-x64"
if (-not (Test-Path (Join-Path $sourceDir "BluetoothManager.exe"))) {
    # Fallback when running from packaged portable/installer folder
    $sourceDir = Join-Path $scriptDir "app"
}

if (-not (Test-Path (Join-Path $sourceDir "BluetoothManager.exe"))) {
    throw "Cannot locate BluetoothManager.exe release build. Run Build-ReleaseAndInstaller.ps1 first."
}

Write-Host "Installing Bluetooth Manager to $InstallDir ..." -ForegroundColor Cyan

# Stop any running instance gracefully
Get-Process -Name "BluetoothManager" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $sourceDir "*") -Destination $InstallDir -Recurse -Force
Copy-Item -Path (Join-Path $scriptDir "Uninstall-BluetoothManager.ps1") -Destination (Join-Path $InstallDir "Uninstall-BluetoothManager.ps1") -Force

$exePath = Join-Path $InstallDir "BluetoothManager.exe"
$iconPath = Join-Path $InstallDir "Assets\app-icon.ico"
if (-not (Test-Path $iconPath)) { $iconPath = $exePath }

$shell = New-Object -ComObject WScript.Shell

# Start Menu shortcut
$startMenuDir = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\Bluetooth Manager"
New-Item -ItemType Directory -Force -Path $startMenuDir | Out-Null
$startShortcut = $shell.CreateShortcut((Join-Path $startMenuDir "Bluetooth Manager.lnk"))
$startShortcut.TargetPath = $exePath
$startShortcut.WorkingDirectory = $InstallDir
$startShortcut.IconLocation = $iconPath
$startShortcut.Description = "Windows Bluetooth Manager & Auto-Reconnect Engine"
$startShortcut.Save()

# Optional Desktop shortcut
if ($CreateDesktopShortcut) {
    $desktopShortcut = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath("Desktop")) "Bluetooth Manager.lnk"))
    $desktopShortcut.TargetPath = $exePath
    $desktopShortcut.WorkingDirectory = $InstallDir
    $desktopShortcut.IconLocation = $iconPath
    $desktopShortcut.Description = "Windows Bluetooth Manager & Auto-Reconnect Engine"
    $desktopShortcut.Save()
}

# Register standard per-user entry in Windows Installed Apps (Add/Remove Programs)
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\BluetoothManager"
New-Item -Path $uninstallKey -Force | Out-Null
Set-ItemProperty -Path $uninstallKey -Name "DisplayName" -Value "Bluetooth Manager"
Set-ItemProperty -Path $uninstallKey -Name "DisplayVersion" -Value "1.0.0"
Set-ItemProperty -Path $uninstallKey -Name "Publisher" -Value "BluetoothManager Engineering"
Set-ItemProperty -Path $uninstallKey -Name "DisplayIcon" -Value $exePath
Set-ItemProperty -Path $uninstallKey -Name "InstallLocation" -Value $InstallDir
Set-ItemProperty -Path $uninstallKey -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name "NoRepair" -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$InstallDir\Uninstall-BluetoothManager.ps1`""

Write-Host "Installation complete!" -ForegroundColor Green
Write-Host "Executable: $exePath"

if ($LaunchAfterInstall) {
    Start-Process -FilePath $exePath -WorkingDirectory $InstallDir
}
