# Bluetooth Manager for Windows

A production-quality **Windows 10 / Windows 11** desktop application built with **C#**, **.NET 10 LTS**, **WPF (MVVM)**, **WinRT Bluetooth APIs**, **Windows Core Audio**, and **SQLite** that automatically reconnects to previously paired Bluetooth devices whenever they become available — without ever asking you to pair them again or modifying Windows pairing records.

---

## Key Capabilities

- **Real-Time Device Discovery (`Windows.Devices.Enumeration`)**:
  - Event-driven `DeviceWatcher` monitoring for paired **Bluetooth Classic** and **Bluetooth Low Energy (BLE)** devices.
  - Battery-conscious **passive** `BluetoothLEAdvertisementWatcher` that activates *only* when disconnected BLE devices with Auto-Reconnect enabled need wakeup detection, and stops automatically when idle or when the radio is off.
- **Priority-Driven `AutoReconnectEngine`**:
  - Connects highest-priority devices first (e.g., `Priority 1` primary headphones ahead of secondary speakers).
  - Strict per-device locking (`SemaphoreSlim`) prevents duplicate simultaneous connection attempts.
  - Configurable **exponential backoff** (`InitialDelay * Multiplier^(n-1)`, capped at `MaxDelay`) and maximum retry count — zero infinite retry loops.
  - Immediately cancels retries when a device becomes unavailable, is disabled, connects, the Bluetooth radio turns off, or Windows enters sleep.
  - Respects manual user disconnects (temporarily pauses auto-reconnect until the device leaves and returns or the user clicks Connect).
  - **Independent State Verification**: Never reports a connection successful until Windows confirms the actual live connection state (`Connected` / active Core Audio endpoint).
- **Documented Windows API Mechanisms (Zero Undocumented Hacks)**:
  - **Bluetooth Audio (Headphones, Speakers, Headsets — A2DP/HFP)**: Uses Windows Core Audio (`IMMDeviceEnumerator`, `IDeviceTopology`, `IKsControl`) with the officially documented `KSPROPSETID_BtAudio` (`7FA06C40-B8F6-4C7E-8556-E8C33A12E54D`) properties `KSPROPERTY_ONESHOT_RECONNECT` and `KSPROPERTY_ONESHOT_DISCONNECT` (defined in Windows SDK `ksmedia.h`), matched deterministically via `System.Devices.ContainerId`.
  - **Bluetooth A2DP Audio Sink (Phone/Tablet -> PC)**: Uses `Windows.Media.Audio.AudioPlaybackConnection`.
  - **Bluetooth Low Energy (BLE)**: Uses `BluetoothLEDevice` + `GattSession.MaintainConnection = true` + uncached GATT discovery with proper handle disposal.
  - **Bluetooth Classic RFCOMM / SPP**: Uses `BluetoothDevice.GetRfcommServicesAsync` + `StreamSocket`.
  - **Honest Capability Reporting**: Bluetooth Classic HID-only devices (e.g., Classic keyboards, mice, DualShock/Xbox controllers) do not expose a public host-initiated connect API in Windows; they reconnect from the peripheral side when awakened. The application classifies them honestly as `Monitor Only (OS HID)`, tracks their real-time status and history, and never simulates fake connections.
- **Bluetooth Radio Management (`Windows.Devices.Radios`)**:
  - Live adapter detection (including hot-plug/removal of USB dongles), external Windows Settings change detection, and radio enable/disable toggle when permitted by Windows.
- **Live Multi-Source Battery Telemetry**:
  - Displays verified battery percentages and charging state on device cards, Details drawer, and Dashboard via three documented Windows sources: Windows PnP `DEVPKEY_Bluetooth_Battery` (HFP headsets/speakers/native BT), WinRT BLE GATT Battery Service (`0x180F` / `0x2A19`), and shared read-only HID gamepad reports (DualShock 4, DualSense, Switch Pro / Joy-Con). Never fabricates battery values for unsupported or offline devices.
- **On-Demand New Device Discovery & Interactive Pairing (`Pair New Device`)**:
  - User-initiated bounded scan (auto-stops after 45 seconds or when navigating away to save battery) for nearby unpaired **Bluetooth Classic** and **BLE** devices with signal strength (RSSI), protocol filters, and unnamed BLE beacon filtering.
  - Explicit user-initiated pairing via `DeviceInformationCustomPairing` supporting `ConfirmOnly` ("Just Works"), `ConfirmPinMatch` (6-digit numeric comparison), `DisplayPin` (keyboard PIN entry), and `ProvidePin` (legacy PIN entry), plus one-click **Enable Auto-Reconnect** immediately after pairing.
- **Modern Windows 11 Fluent Desktop UI & System Tray**:
  - Dark theme by default with instant Light theme switching and immersive Windows title bar sync (`DwmSetWindowAttribute`).
  - Dashboard, searchable/filterable/sortable Devices page with slide-over Details & Priority inspector, Connection Activity audit log, Settings page, and full Windows System Tray integration.
- **SQLite Persistence & JSON Configuration**:
  - Versioned SQLite migrations (`Devices`, `ConnectionHistory`, `ApplicationSettings`, `SchemaMigrations`) in WAL mode, synchronized with `%LOCALAPPDATA%\BluetoothManager\appsettings.json`.
  - **Security & Pairing Preservation**: Never stores pairing link keys, never modifies Bluetooth registry keys, never pairs unknown devices automatically, and preserves Windows pairing records unless the user explicitly confirms **Unpair & Delete from Windows** (using documented WinRT `DeviceInformation.Pairing.UnpairAsync()` / Win32 `BluetoothRemoveDevice`). Removing a local profile only deletes the local SQLite record.

---

## Solution Architecture

```text
BluetoothManager/
|-- BluetoothManager.sln
|-- BluetoothManager.Core/            # Domain models, enums, events, interfaces (net10.0)
|-- BluetoothManager.Infrastructure/  # WinRT Bluetooth, Core Audio KS interop, SQLite, JSON config, file logging
|-- BluetoothManager.Services/        # AutoReconnectEngine, DeviceMonitoringService, BluetoothRadioService, NotificationService
|-- BluetoothManager.App/             # WPF Fluent UI, MVVM ViewModels, ThemeService, System Tray
|-- BluetoothManager.Tests/           # xUnit automated tests with full mock Bluetooth providers & real SQLite tests
|-- Installer/                        # MSIX manifest, MakeAppx build script, and per-user Windows installer
```

---

## Windows Bluetooth API Support Matrix & Limitations

| Device Category | Protocol | Documented Windows API Used | Connect | Disconnect | Notes / OS Limitations |
| :--- | :--- | :--- | :---: | :---: | :--- |
| Headphones / Speakers / Headsets | Classic / Dual | Core Audio `IKsControl` + `KSPROPSETID_BtAudio` (`ksmedia.h`) | Yes | Yes | Driver returning `S_OK` only signals paging started; app independently verifies `Connected` / `DEVICE_STATE_ACTIVE`. Disabled endpoints in Windows Sound settings cannot be paged. |
| Phone / Tablet Audio Sink | Classic | `Windows.Media.Audio.AudioPlaybackConnection` | Yes | Yes | Requires Windows 10 2004+ and paired A2DP source. |
| BLE Peripherals / Sensors / Smart Devices | BLE | `BluetoothLEDevice` + `GattSession.MaintainConnection` | Yes | Partial | Releasing `GattSession` drops this app's handle; if Windows HID or another app holds the link, Windows keeps it connected. |
| Serial / SPP Devices | Classic | `BluetoothDevice` + `RfcommDeviceService` + `StreamSocket` | Yes | Partial | Requires connectable RFCOMM/SPP service record. |
| Classic HID Gamepads / Keyboards / Mice | Classic HID | `DeviceWatcher` / `IOCTL_BTH_DISCONNECT_DEVICE` (`bthioctl.h`) | Monitor Only | Yes | Windows provides no public host-initiated connect API for Classic HID (peripheral wakes and reconnects when a button/key is pressed). Clean disconnect is supported via `IOCTL_BTH_DISCONNECT_DEVICE`. |

---

## Building and Testing from Source

### Prerequisites
- Windows 10 (build 19041+) or Windows 11 (64-bit)
- [.NET 10.0 LTS SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build & Run Tests
```powershell
cd BluetoothManager
dotnet build BluetoothManager.sln -c Release
dotnet test BluetoothManager.Tests/BluetoothManager.Tests.csproj -c Release
```

### Build Release & Installers
```powershell
.\Installer\Build-ReleaseAndInstaller.ps1
```
Outputs are written to `BluetoothManager\dist\`:
- `dist\Release\win-x64\` — Ready-to-run Windows x64 Release build
- `dist\BluetoothManager_1.0.0.0_x64.msix` — Packaged MSIX installer

See [INSTALLATION.md](INSTALLATION.md), [TROUBLESHOOTING.md](TROUBLESHOOTING.md), and [HARDWARE_TESTING.md](HARDWARE_TESTING.md) for detailed deployment, diagnostics, and hardware test verification guides.

---

## Copyright / حقوق الملكية

- **All Rights Reserved © SaBou**
- **جميع الحقوق محفوظة © SaBou**

See [LICENSE](LICENSE) for full details.

