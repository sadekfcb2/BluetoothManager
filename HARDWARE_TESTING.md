# Hardware & Verification Test Matrix

In accordance with engineering verification standards, this document strictly separates functionality verified by automated tests from hardware-dependent functionality that **must be verified on physical Windows Bluetooth hardware**.

---

## 1. Automated Verification (Executed via `dotnet test`)

All tests in `BluetoothManager.Tests` use deterministic mocked Bluetooth/Core Audio/Power providers plus real SQLite database files and JSON configuration files:

- **Retry Policy & Exponential Backoff (`RetryPolicyTests`)**: Exact backoff intervals, max-delay capping, parameter clamping/sanitization.
- **Automatic Reconnection Engine (`AutoReconnectEngineTests`)**:
  - Automatic verified connection on device availability when enabled.
  - Suppression when per-device or global Auto-Reconnect is disabled.
  - Exponential backoff retries and strict termination at `MaxRetryCount` (no infinite loops).
  - Immediate cancellation when device becomes unavailable or disabled mid-backoff.
  - Zero duplicate simultaneous connection attempts under parallel bursts.
  - Strict device priority ordering (`Priority 1` primary device dispatched ahead of lower priorities).
  - Honest termination without retry when a strategy returns `UnsupportedMechanism`.
  - Manual disconnect suppression until the device leaves and returns.
  - Windows suspend/resume and radio off/on cancellation & recovery.
  - Strict refusal to treat unverified outcomes (`IsVerifiedConnected == false`) as success.
- **Monitoring Service & Radio Service (`DeviceMonitoringServiceTests`)**:
  - Merging saved SQLite preferences (`LocalDisplayName`, `Priority`, `AutoReconnectEnabled`) with live discovered devices.
  - Battery-conscious BLE passive advertisement target management (off when idle/connected/radio off).
  - Local profile removal preserving Windows pairing.
  - External Bluetooth radio state change propagation and permission-denied handling.
- **SQLite & JSON Persistence (`SqlitePersistenceTests`)**:
  - Idempotent SQLite schema migrations (v1 + v2), WAL mode, device CRUD, connection history, failure counts.
  - JSON settings save/reload, SQLite `ApplicationSettings` mirror synchronization, and automatic recovery from corrupted JSON.

---

## 2. Physical Bluetooth Hardware Tests (Requires Real Hardware on Target Machine)

The build environment inspected during development had no active powered Bluetooth headphones or BLE peripherals connected (`Get-PnpDevice` reported an offline previously-paired `Wireless Controller` Classic HID device). Therefore, **no claim is made that live wireless RF reconnection was tested on physical headphones/BLE devices**.

Execute the following checklist on a Windows 10/11 PC with a working Bluetooth adapter and physical paired peripherals:

### A. Bluetooth Classic Audio Headphones / Speaker (e.g., Sony WH-1000XM5, AirPods, JBL Speaker)
1. Pair the device once via **Windows Settings → Bluetooth & devices**.
2. Launch **Bluetooth Manager** → confirm device appears under **Devices** with `Full Auto-Connect` (`CoreAudioBtKsProperty`).
3. Enable **Auto** toggle and set **Priority = 1**.
4. Power the headphones off, wait for status to show `Disconnected`, then power them back on.
5. **Expected**: Application detects availability, sends `KSPROPERTY_ONESHOT_RECONNECT`, waits for Core Audio endpoint `DEVICE_STATE_ACTIVE` / `BluetoothConnectionStatus.Connected`, logs verified `Connected`, and audio plays cleanly without re-pairing.
6. Click **Disconnect** → verify device disconnects via `KSPROPERTY_ONESHOT_DISCONNECT` and does not immediately reconnect until powered off/on or manually connected.

### B. Bluetooth Low Energy (BLE) Peripheral (e.g., BLE Mouse, Sensor, Wearable)
1. Pair the BLE device once in Windows Settings.
2. Enable **Auto** toggle in Bluetooth Manager.
3. Put the BLE device to sleep or move out of range until `Disconnected`, then wake it up.
4. **Expected**: Passive `BluetoothLEAdvertisementWatcher` detects the wakeup advertisement, `BleGattConnectionStrategy` establishes `GattSession` (`MaintainConnection = true`), and status updates to `Connected`.

### C. Bluetooth Classic HID Controller / Keyboard (e.g., Wireless Controller)
1. Verify device displays `Monitor Only (OS HID)` with honest explanation of Windows Classic HID API limitation.
2. Click **Connect** → verify UI clearly reports unsupported host-initiated connect (never fakes `Connected`).
3. Wake the controller via its physical power button → verify Bluetooth Manager automatically detects and logs `Connected`.

### D. Bluetooth Radio & Adapter Resilience
1. Toggle Bluetooth **Off** and **On** inside **Windows Settings** → verify Dashboard and System Tray reflect the change immediately without restarting the app.
2. Unplug and re-plug a USB Bluetooth adapter (if applicable) → verify graceful `No Adapter` handling and automatic recovery on re-insertion.

### E. Windows Sleep / Resume & Startup Persistence
1. Put Windows to Sleep (`Win + X → Shut down or sign out → Sleep`) with a paired audio device enabled for Auto-Reconnect.
2. Wake Windows → verify `SystemPowerEvent (Suspend / Resume)` entries appear in Connection Activity and eligible devices reconnect automatically after adapter re-initialization.
3. Enable **Start with Windows** in Settings, sign out/in → verify app starts minimized in the Windows System Tray with all SQLite device profiles and priorities intact.
