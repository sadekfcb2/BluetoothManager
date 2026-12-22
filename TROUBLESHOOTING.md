# Troubleshooting Guide — Bluetooth Manager

## 1. "No Bluetooth Adapter Detected" on Dashboard

**Possible causes:**
- The PC does not have Bluetooth hardware or a USB Bluetooth dongle is unplugged.
- The Bluetooth adapter is disabled in **Device Manager** or BIOS/UEFI.
- The Windows **Bluetooth Support Service (`bthserv`)** is stopped.

**Resolution:**
1. Open **Device Manager → Bluetooth** and verify your adapter is enabled without an error icon.
2. Press `Win + R`, run `services.msc`, verify **Bluetooth Support Service** is **Running** (Startup Type: Automatic or Manual Trigger Start).
3. Click **Refresh & Check** on the Dashboard.

---

## 2. Unable to Toggle Bluetooth Radio From Inside the App

**Symptom:** The **Turn Bluetooth On / Off** button is disabled or shows *"Windows denied radio control permission"*.

**Cause:** Windows Radio Management privacy permissions or Group Policy restrict non-packaged desktop apps from toggling radio power.

**Resolution:**
- Toggle Bluetooth in **Windows Settings → Bluetooth & devices** or Windows Quick Settings (`Win + A`). Bluetooth Manager automatically detects external radio toggles in real time and resumes auto-reconnection when Bluetooth turns back on.

---

## 3. Bluetooth Headphones / Speakers Fail to Reconnect (`TimedOut`)

**Symptom:** Connection Activity logs `KSPROPERTY_ONESHOT_RECONNECT accepted` followed by `TimedOut`.

**Checklist:**
1. **Device power & range**: Confirm the headphones/speaker are powered on and within Bluetooth range.
2. **Multipoint / another host lock**: Many Bluetooth headphones stay locked to a phone or tablet and ignore page requests from Windows until disconnected or multipoint is enabled.
3. **Disabled Windows Audio Endpoint**: Open `mmsys.cpl` (**Sound Control Panel → Playback**) -> right-click -> **Show Disabled Devices** -> confirm your headphones' **Stereo** endpoint is **Enabled**. Disabled audio endpoints reject `KSPROPERTY_ONESHOT_RECONNECT`.
4. **Connection timeout**: Some older headsets take 12–20 seconds to complete A2DP negotiation. Increase **Connection Timeout** in **Settings** (e.g., `20` seconds).

---

## 4. Gamepad, Keyboard, or Mouse Shows "Monitor Only (OS HID)"

**Cause:** Bluetooth Classic HID devices (such as Sony DualShock/DualSense controllers, Xbox Classic controllers, and Classic HID keyboards/mice) do not expose a public Windows API for host-initiated reconnection.

**Behavior:**
- Bluetooth Manager intentionally does **not** fake a connection or attempt unsupported GATT connections on Classic HID devices.
- Simply press a key or the controller power/PS/Xbox button to wake the peripheral; Windows reconnects the HID link and Bluetooth Manager immediately detects and logs the verified `Connected` state.

---

## 5. BLE Device Does Not Reconnect Automatically After Waking Up

1. Open **Settings → Automatic Reconnection** and verify both **Enable automatic reconnection globally** and **Enable battery-saving passive BLE advertisement wakeup detection** are enabled.
2. Open **Devices**, select the BLE device, confirm its **Auto** toggle is enabled, and verify `BluetoothLEDevice` access is allowed in **Windows Settings → Privacy & security**.
3. Note: Some BLE devices use Resolvable Private Addresses (RPA) or only advertise briefly when woken up; verify in the Activity log whether `DeviceAvailable` was recorded.

---

## 6. Device Does Not Reconnect Immediately After Manual Disconnect

**Expected Behavior:** When you explicitly click **Disconnect**, Bluetooth Manager pauses automatic reconnection for that device so it does not immediately fight your manual action.

**How to resume:**
- Click **Connect** manually, **OR**
- Power the device off/out-of-range and back on, **OR**
- Toggle the device's **Auto** switch off and on again.

---

## 7. Viewing Logs or Resetting Local Data

- **Logs**: Open **Settings → Open Logs Folder** (or `%LOCALAPPDATA%\BluetoothManager\logs\`).
- **Clear Logs / History**: Use **Clear Application Logs** or **Clear Connection History** in **Settings**.
- **Full App Data Reset** (never touches Windows Bluetooth pairings):
  1. Exit Bluetooth Manager from the system tray.
  2. Delete `%LOCALAPPDATA%\BluetoothManager\bluetooth_manager.db` and `appsettings.json`.
  3. Relaunch Bluetooth Manager; fresh SQLite migrations will run automatically.
