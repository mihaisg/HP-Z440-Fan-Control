# HP Z440 Fan Control

Native Fluent UI fan monitoring, custom per-fan curves, and live telemetry for the HP Z440 Workstation.

[![Version](https://img.shields.io/badge/Version-2.0-22C55E?style=flat-square)](https://github.com/mihaisg/HP-Z440-Fan-Control/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-60A5FA?style=flat-square)](#compiling)
[![Framework](https://img.shields.io/badge/.NET%20Framework-4.8.1-A78BFA?style=flat-square)](#compiling)
[![Hardware](https://img.shields.io/badge/Hardware-HP%20Z440-F59E0B?style=flat-square)](#disclaimer)

**[Website](https://mihaisg.github.io/HP-Z440-Fan-Control)** · **[Usage](#usage)** · **[Screenshots](#screenshots)** · **[Technical Details](#technical-details)** · **[Support](#support)**

## Highlights (v2.0)

- **Three Operating Modes:** Switch seamlessly between **BIOS Auto**, **Manual Speed (5%–100%)**, and **Custom 4-Point Fan Curves** from the dashboard or system tray.
- **Unified Per-Fan Curve Matrix:** Configure all detected fans (`CPU`, `Rear`, `Front`, `Mem`) side by side in a single 4-point table with 2 °C hysteresis. Toggle **Sync All Fans** to mirror the CPU curve—with an independent **Memory Fans** override (`Fixed %` or `Follow Curve`)—or uncheck it to tune every fan channel independently without losing either profile.
- **Live Telemetry Graph:** Native WPF dual-pane **Live Graph** plotting rolling **CPU °C** and color-coded per-fan **RPM** traces with live legend readouts and mouse hover inspection, accessible in every operating mode.
- **Built-in Thermal & Wake Protection:** Automatic **85 °C → 100%** emergency override (releasing at ≤ 81 °C), **60%** failsafe fallback on consecutive invalid (`≤ 0 °C`) sensor reads, and automatic Manual-mode recovery after Sleep/Hibernate resets.
- **Dynamic Hardware Detection:** Automatically adapts telemetry tiles, manual sliders, curve columns, graph legends, and EC writes to whichever physical fans (`0–4` channels, `CPU`, `Rear`, `Front`, `Mem1`, `Mem2`) are installed.
- **Safe Architecture:** Starts safely in **BIOS Auto**, verifies the cached `inpoutx64.dll` via SHA-256 before loading, restores factory BIOS PWM floors on exit or crash via a background watchdog, and cleans up the kernel driver service after closing.

---

## Disclaimer

> [!CAUTION]
> This software communicates directly with motherboard hardware via low-level I/O ports and overrides firmware-managed fan control. It is provided **"as is"**, without warranty of any kind. By using this utility, you assume full responsibility for system stability, thermal management, and hardware integrity.

- **Kernel Driver & Windows Security:** Windows restricts user-mode applications from accessing x86 hardware ports directly. To communicate with the **NPCD379H** Super I/O controller, this utility extracts and loads the third-party `inpoutx64.sys` kernel driver (`inpoutx64.dll`), verifying its SHA-256 hash against the embedded resource before loading. Because `inpoutx64.sys` exposes low-level port access, it is listed on Microsoft's **Vulnerable Driver Blocklist** and will not load while **Memory Integrity (Core Isolation / HVCI)** is enabled.
- **Anti-Cheat Compatibility:** Kernel-level anti-cheat services (such as Riot Vanguard, Easy Anti-Cheat, and BattlEye) may flag or block execution while the driver is loaded. To keep exposure strictly temporary, a detached background cleanup process stops and removes the `inpoutx64` service and cached driver files as soon as the utility exits.
- **Supported Hardware Only:** Developed and verified exclusively for the **HP Z440 Workstation** (`212B` system board). Do not run this utility on other models such as the HP Z640 or Z840—the application automatically locks hardware controls if a non-Z440 board is detected.
- **BIOS Restoration:** Active control suspends the default BIOS fan curve while running. Firmware control is restored automatically on normal exit, Windows logoff/shutdown, or via the background `--watchdog` process if terminated abruptly. However, an unrecoverable crash or sudden power loss can leave fans at their last commanded speed until the app is reopened or the workstation is rebooted.

---

## Download

Download the standalone 64-bit executable from [**GitHub Releases**](https://github.com/mihaisg/HP-Z440-Fan-Control/releases), or build from source using Visual Studio 2026 (see [Compiling](#compiling)).

---

## Usage

### Prerequisites
1. Ensure **.NET Framework 4.8.1** is installed/enabled in Windows.
2. Open **Windows Security → Device security → Core isolation** and turn **Off** both **Memory integrity** and **Local Security Authority protection** so `inpoutx64.sys` can load.
3. Extract the release package into a folder and run `HP-Z440-Fan-Control.exe`.

### Getting Started
Administrator privileges are required for hardware I/O. If launched as a standard user, click **Run as Admin** (or click any mode button directly from the toolbar or system tray) to elevate via UAC and enter that mode immediately. Once elevated, the status badge switches to **Z440 Fan Controller Online**.

On startup, the utility always initializes in **1. BIOS Auto Mode** so native firmware thermal control stays active until you explicitly switch modes—even after loading a saved profile.

### Dashboard & Modes
The top telemetry cards display real-time **CPU** and **Ambient** temperatures, the active **HP BIOS Fan Idle Mode** read via WMI, and live **RPM + PWM %** across all detected fans. The bottom **Activity Log** records initialization, detected EC floor bytes, thermal events, and mode switches without yanking your scroll position when reviewing earlier entries.

1. **BIOS Auto Mode** — Leaves HP's native firmware curve in full control while continuing to monitor temperatures, tachometers, and live graphs.
2. **Manual Speed** — Unlocks sliders (`5%–100%`) for all detected channels (`CPU`, `Rear`, `Front`, and paired `Memory Fans`). Apply channels individually with **Set** or commit all detected channels atomically with **Apply All**. If Windows Sleep/Hibernate resets the EC back to BIOS coupling, Manual speeds are re-applied automatically on wake.
3. **Custom Fan Curve** — Unlocks the unified 4-point curve table (**Idle**, **Light**, **Load**, **Max**) with 2 °C hysteresis and live monotonic input validation:
   - **Sync All Fans (Checked):** Mirrors the CPU curve across Rear and Front fans and enables the dedicated **Memory Fans** row (`Fixed %` or `Follow Curve`, defaulting to the BIOS-detected memory floor when no JSON profile exists).
   - **Sync All Fans (Unchecked):** Enables independent 4-point curves for every detected fan channel (`CPU`, `Rear`, `Front`, `Mem`) with independent hysteresis per zone. Toggling between Synced and Independent preserves both curves separately.
   - **Curve / Live Graph Tabs:** Switch to **Live Graph** at any time (in BIOS Auto, Manual, or Custom Curve mode) to expand the dual **CPU °C / RPM** chart with live legend stats, hover inspection, and **Clear Graph**.

### Profiles & System Tray
- **Save Profile (JSON):** Stores manual slider speeds, both Synced and Independent curve tables, and Memory Fan settings to `%LOCALAPPDATA%\Hpz440FanControl\Z440_FanProfile.json`. The Custom Curve header tracks unsaved changes live (`JSON Not Saved` / `JSON Saved`).
- **Reset Curve:** Restores default curve points for the active view (and applies immediately if Custom Curve mode is active).
- **System Tray:** Clicking the window's **X** or minimizing sends the app to the system tray. Right-click the tray icon to reopen the dashboard, switch modes (`BIOS Mode`, `Manual Mode`, `Curve Mode`), or quit.
- **Exit:** Click **Exit** (bottom-right or tray menu) to quit completely, restore factory HP BIOS PWM floors, and unload/clean up the `inpoutx64` driver.

---

## Screenshots

**Standard User Prompt (Elevation Required)**
<img width="1360" height="940" alt="1" src="https://github.com/user-attachments/assets/6b48b91a-f679-4b33-a3f6-fbeef13934cc" />

**BIOS Auto Mode**
<img width="1360" height="940" alt="2" src="https://github.com/user-attachments/assets/113ce599-65da-445c-8671-651cdd96d812" />

**Manual Fan Speed**
<img width="1360" height="940" alt="3" src="https://github.com/user-attachments/assets/604146f8-f662-41cb-afa6-f4655c9ef037" />

**Custom 4-Point Fan Curve (Synced)**
<img width="1360" height="940" alt="4" src="https://github.com/user-attachments/assets/399d8617-6dd2-42f7-b389-5f8965c5b77b" />

**Custom 4-Point Fan Curve (Independent Per-Fan Matrix)**
<img width="1360" height="940" alt="5" src="https://github.com/user-attachments/assets/c5c08d4b-9703-48c3-bdc8-8335f266ae29" />

**Live Telemetry Graph**
<img width="1360" height="940" alt="6" src="https://github.com/user-attachments/assets/5f7129ea-c1ad-4002-9aaa-bbbc8022786d" />

**Tray Menu**
<img width="1360" height="976" alt="7" src="https://github.com/user-attachments/assets/a34c82a1-0aba-4a6a-b6ed-399bbf90035b" />

---

## Technical Details

The application verifies that the system is an HP Z440 via WMI and the BIOS registry key, enforces a `Global\` single-instance mutex (released cleanly during `--mode` UAC elevation handoffs), and communicates with the **NPCD379H** Super I/O Hardware Monitor across its 16-page x86 I/O window (`0x0800–0x08FE`, page selector at `0x08FF`) through SHA-256–verified `inpoutx64.dll`.

All hardware transactions are serialized under the `Global\HPZ_EC_Mailbox_Lock` named mutex (with a local lock fallback), filter transient `0xFF` bus-glitch readbacks (retried once), cap maximum safe PWM writes at `0xFE`, and bracket Page 1 writes by clearing bit 0 of Page 0's Host Write Control register (`0x04`) before committing and relocking. Physical fan speed is controlled exclusively by writing 8-bit PWM duty values to **Page 1**; **Page 0** tachometer registers are strictly read-only.

### 1. Write Addresses (Unlocking, Decoupling & Fan Speed Control)

Every speed change or decoupling command writes to the following x86 I/O ports (`0x0800 + offset`):

| Function | x86 I/O Port | HWM Page & Offset | Constant in `Variables.cs` | Values Written |
| :--- | :--- | :--- | :--- | :--- |
| **Page Selector** | `0x08FF` | Global (`0xFF`) | `HwmPagePort` | `0x00` selects Page 0; `0x01` selects Page 1 |
| **Host Write Lock / Commit** | `0x0804` | Page 0, `0x04` | `RegHostWriteCtrl` | Clear bit 0 (`ctrl & 0xFE`) to unlock Page 1; set bit 0 (`ctrl \| 0x01`) on Page 0 to commit |
| **Decouple / Re-couple BIOS** | `0x08A9` | Page 1, `0xA9` | `RegRearCoupleMask` | `0x00` unlinks Rear from CPU/Front; `0x03` restores HP BIOS coupling |
| **CPU Fan Speed (PWM)** | `0x0898` | Page 1, `0x98` | `RegPwmCpu` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x25` fallback restore |
| **Memory Fans 1 & 2 Speed (PWM)** | `0x089A` | Page 1, `0x9A` | `RegPwmMem` | `0x0D` (5% floor) to `0xCC` (100% ceiling); `0x2C` fallback restore |
| **Rear Exhaust Speed (PWM)** | `0x089C` | Page 1, `0x9C` | `RegPwmRear` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x23` fallback restore |
| **Front PCIe Speed (PWM)** | `0x089D` | Page 1, `0x9D` | `RegPwmFront` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x25` fallback restore |

### 2. Exact Port Sequence When Changing Speed or Decoupling

Whenever `SetSinglePwm`, `ApplySelectedPwms` (atomic detected-channel write), or `RestoreBiosDefaults` runs in `Z440Hardware.cs`, it executes this sequence under `Global\HPZ_EC_Mailbox_Lock`:

1. Write `0x00` to `0x08FF` to select **Page 0**.
2. Read `0x0804` (`RegHostWriteCtrl`) and write back `ctrl & 0xFE` to unlock host writes.
3. Write `0x01` to `0x08FF` to switch to **Page 1**.
4. Write `0x00` to `0x08A9` to decouple channels (or `0x03` when restoring BIOS mode).
5. Write the target PWM byte (`0x0D`–`0x80` or `0x0D`–`0xCC`, clamped ≤ `0xFE`) only to the selected/detected fan registers (`0x0898`, `0x089A`, `0x089C`, `0x089D`).
6. Write `0x00` to `0x08FF` to return to **Page 0**, then write `ctrl | 0x01` to `0x0804` to commit the new speeds and relock the controller.

### 3. Read-Only RPM & Thermal Addresses (Feedback & Curve Input)

To read back fan RPMs (16-bit little-endian pairs) and evaluate the custom curves, `PollAll()` reads these **Page 0** ports:

| Sensor / Tachometer | x86 I/O Ports | HWM Page & Offset | Constant in `Variables.cs` | Role in App |
| :--- | :--- | :--- | :--- | :--- |
| **Memory Fan 1 RPM** | `0x0864`, `0x0865` | Page 0, `0x64` (lo) & `0x65` (hi) | `RegTachMem1` | Read-only RPM feedback (`0x089A` controls its speed) |
| **Memory Fan 2 RPM** | `0x0866`, `0x0867` | Page 0, `0x66` (lo) & `0x67` (hi) | `RegTachMem2` | Read-only RPM feedback (`0x089A` controls its speed) |
| **Rear Exhaust RPM** | `0x086A`, `0x086B` | Page 0, `0x6A` (lo) & `0x6B` (hi) | `RegTachRear` | Read-only RPM feedback (`0x089C` controls its speed) |
| **Front PCIe RPM** | `0x086E`, `0x086F` | Page 0, `0x6E` (lo) & `0x6F` (hi) | `RegTachFront` | Read-only RPM feedback (`0x089D` controls its speed) |
| **CPU Cooler RPM** | `0x0872`, `0x0873` | Page 0, `0x72` (lo) & `0x73` (hi) | `RegTachCpu` | Read-only RPM feedback (`0x0898` controls its speed) |
| **CPU Temperature** | `0x0850` | Page 0, `0x50` | `RegTempCpu` | Read-only °C input driving curves & 85 °C thermal override |
| **Ambient Temperature** | `0x0854` | Page 0, `0x54` | `RegTempAmbient` | Read-only °C chassis intake telemetry |

### Thermal Safety, Polling & Watchdog Cleanup
- **Linear PWM Scaling & Glitch Filtering:** Manual and curve duties enforce a `0x0D` hardware floor and scale `5%–100%` linearly up to the Z440's measured ceilings (`0x80` for CPU/Rear/Front; `0xCC` for Memory). Isolated zero-RPM dropouts and `0xFF` bus read glitches are filtered automatically.
- **Thermal Failsafes:** In Manual and Custom Curve modes, reaching `≥ 85 °C` forces all detected fans to **100%** until CPU temperature drops to `≤ 81 °C`. Three consecutive invalid (`≤ 0 °C`) CPU reads trigger a **60%** failsafe duty instead of freezing at idle.
- **BIOS Detection & Atomic Persistence:** Queries `root\HP\InstrumentedBIOS` via WMI for the 6-step `FAN Idle Mode` bar (`------` to `++++++`) with an EC boot-floor fallback, and saves `Z440_FanProfile.json` atomically via a temporary file swap.
- **Watchdog & Driver Cleanup:** On startup, live BIOS PWM floor bytes are snapshotted and a hidden `--watchdog` sibling monitors the parent PID. Normal exit, Windows shutdown/logoff, unhandled exceptions, or `--watchdog` recovery execute a single thread-safe BIOS restoration pass, followed by a detached `--cleanup` process that stops and deletes the `inpoutx64` service and removes `inpoutx64.sys` and the cached DLL while leaving JSON profiles intact.

---

## Compiling

Building from source requires **Visual Studio 2026** with the **.NET desktop development** workload and the **.NET Framework 4.8.1** targeting pack installed. Recent builds of **Visual Studio 2022** with `.slnx` support also work (on older builds, open `HP-Z440-FanControl.csproj` directly).

1. Clone or download the repository and open `HP-Z440-FanControl.slnx` in Visual Studio 2026.
2. Restore NuGet packages (`WPF-UI`, `Fody`, and `Costura.Fody` from `packages.config`).
3. Verify `Imports\inpoutx64.dll` is present with **Build Action** set to **Embedded Resource**.
4. Set the build configuration to **Release** and target platform to **x64** (`Any CPU` is unsupported due to the 64-bit `inpoutx64.dll` bridge).
5. Build the solution (`Ctrl+Shift+B`).

**Costura.Fody** bundles all managed dependencies alongside the embedded `inpoutx64.dll` into a single executable at `bin\x64\Release\HP-Z440-Fan-Control.exe`.

---

## Support

HP Z440 Fan Control is free and open source. If you encounter a bug or unexpected behavior, please open an issue on [**GitHub Issues**](https://github.com/mihaisg/HP-Z440-Fan-Control/issues).

If this utility helped quiet down your workstation and you would like to support ongoing development:

- **Donate via Revolut:** [revolut.me/mihaismg](https://revolut.me/mihaismg)
- **Check out my Microsoft Store app:** [**Music Manager WPF**](https://apps.microsoft.com/detail/9pd099mw2hgj) — an offline Windows utility for organizing, batch-renaming, and mass-tagging large local music libraries.

Starring the repository is always appreciated.
