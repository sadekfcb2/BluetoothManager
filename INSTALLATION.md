# Installation Guide — Bluetooth Manager

## System Requirements

- **Operating System**: Windows 10 (version 2004 / build 19041 or newer) or Windows 11 (x64)
- **Runtime**: [.NET 10.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) (already included if you build with `-SelfContained`)
- **Hardware**: Bluetooth adapter (built-in or USB dongle) supported by the standard Windows Bluetooth stack

> **Note:** Pair your Bluetooth devices once in **Windows Settings → Bluetooth & devices**. Bluetooth Manager intentionally preserves your existing Windows pairing records and never modifies system pairing keys.

---

## Option 1 — One-Click Per-User Windows Installer (Recommended)

No administrator privileges or certificate installation required. Installs cleanly into `%LOCALAPPDATA%\Programs\BluetoothManager`, creates Start Menu and Desktop shortcuts, and registers an entry in Windows **Installed Apps (Add/Remove Programs)**.

1. Ensure the Release build exists (already built in `dist\Release\win-x64\`, or rebuild via `.\Installer\Build-ReleaseAndInstaller.ps1`).
2. Double-click **`Installer\Install-BluetoothManager.cmd`** — or run in PowerShell:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Installer\Install-BluetoothManager.ps1 -LaunchAfterInstall
   ```

### Uninstall
- Open **Windows Settings → Apps → Installed apps → Bluetooth Manager → Uninstall**, **OR**
- Run:
  ```powershell
  powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\BluetoothManager\Uninstall-BluetoothManager.ps1"
  ```
  Pass `-RemoveUserData` to also remove `%LOCALAPPDATA%\BluetoothManager` (SQLite DB, JSON config, logs). Windows Bluetooth pairings are **never** removed.

---

## Option 2 — MSIX Package (`BluetoothManager_1.0.0.0_x64.msix`)

An MSIX package is produced at `dist\BluetoothManager_1.0.0.0_x64.msix` using the Windows SDK `makeappx.exe` and `Installer\Package.appxmanifest` (declaring `bluetooth` and `runFullTrust` capabilities).

Windows requires MSIX packages to be digitally signed by a trusted certificate before installation:

1. **Enterprise / Production**: Sign `dist\BluetoothManager_1.0.0.0_x64.msix` with your code-signing certificate using `signtool.exe`:
   ```powershell
   signtool sign /fd SHA256 /f YourCert.pfx /p YourPassword /tr http://timestamp.digicert.com /td SHA256 dist\BluetoothManager_1.0.0.0_x64.msix
   ```
2. **Local Developer Testing (Self-Signed)**:
   ```powershell
   $cert = New-SelfSignedCertificate -Type Custom -Subject "CN=BluetoothManagerDev" `
       -KeyUsage DigitalSignature -FriendlyName "BluetoothManager Dev Cert" `
       -CertStoreLocation "Cert:\CurrentUser\My" `
       -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3")
   Export-Certificate -Cert $cert -FilePath dist\BluetoothManagerDev.cer
   # Trust the exported .cer in LocalMachine\TrustedPeople (requires Admin), then sign:
   signtool sign /fd SHA256 /sha1 $cert.Thumbprint dist\BluetoothManager_1.0.0.0_x64.msix
   ```
3. Double-click the signed `.msix` file to install via Windows App Installer.

---

## Option 3 — Portable Release Run

Run directly without installation:
```powershell
.\dist\Release\win-x64\BluetoothManager.exe
```
To launch minimized to the Windows system tray:
```powershell
.\dist\Release\win-x64\BluetoothManager.exe --minimized
```

---

## Option 4 — Build a Fully Self-Contained Release (No .NET 10 Runtime Needed)

If deploying to Windows PCs that do not have the `.NET 10 Desktop Runtime` installed:
```powershell
.\Installer\Build-ReleaseAndInstaller.ps1 -SelfContained
```

---

## Data Storage Locations

All local application state is stored per-user under `%LOCALAPPDATA%\BluetoothManager\`:
- `bluetooth_manager.db` — SQLite database (`Devices`, `ConnectionHistory`, `ApplicationSettings`, `SchemaMigrations`)
- `appsettings.json` — Human-readable JSON settings file
- `logs\btmanager-YYYY-MM-DD.log` — Rolling daily diagnostic logs
