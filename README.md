## Website
 [**HP-Z440-Fan-Control**](https://mihaisg.github.io/HP-Z440-Fan-Control)

## Disclaimer

> **Caution:** This software communicates directly with motherboard hardware via low-level I/O ports and overrides firmware-managed fan control. It is provided "as is", without warranty of any kind. By using this utility, you assume full responsibility for system stability, thermal management, and hardware integrity.

Windows restricts user-mode applications from accessing x86 hardware ports directly. To communicate with the **NPCD379H** Super I/O controller, this application relies on the third-party `inpoutx64.sys` kernel driver (`inpoutx64.dll`). Because `inpoutx64.sys` exposes unrestricted low-level port access, it is included on Microsoft's **Vulnerable Driver Blocklist** and will not load while Windows **Memory Integrity (Core Isolation / HVCI)** is enabled. Kernel-level anti-cheat services (such as Riot Vanguard, Easy Anti-Cheat, and BattlEye) may also flag or block execution while the driver is active; to keep exposure temporary, a background cleanup process stops and removes the `inpoutx64` driver service and cached files after the utility exits.

This utility was developed and verified exclusively for the **HP Z440 Workstation** (`212B` system board) and must not be run on other models such as the HP Z640 or Z840. Active control suspends the default BIOS fan curve while the application is running. Firmware fan control is restored automatically upon normal exit, and a background watchdog process attempts to restore BIOS coupling if the application is terminated abruptly (such as via Task Manager), though an unrecoverable crash or sudden power loss can still leave fans at their last commanded speed until the application is restarted or the workstation is rebooted.

## Usage

Before running the application, ensure **.NET Framework 4.8.1** is enabled in Windows and turn **Off** both **Memory integrity** and **Local Security Authority protection** under **Windows Security → Device security → Core isolation** so the low-level hardware driver can load. The release package is ready to run out of the box—extract all files into a single folder and launch the executable. Administrator privileges are required to communicate with the fan controller; if started normally, click **Run as Admin** in the top-left corner to relaunch with elevation, which switches the status indicator to **Z440 Fan Controller Online**.

On startup, the utility always initializes in **1. BIOS Auto Mode** to keep firmware thermal management active until you explicitly switch modes, even when an existing profile is loaded. The upper dashboard displays real-time CPU and ambient temperatures, the active HP BIOS Fan Idle Mode read via WMI, and live RPM and duty-cycle percentages across the CPU, Rear, Front, and dual Memory fans. An **Activity Log** at the bottom records hardware initialization, detected EC floor values, and mode changes.

Fan behavior is controlled through the three mode buttons along the top bar:

1. **BIOS Auto Mode** leaves the workstation's native firmware curve in full control while continuing to monitor temperatures and fan speeds.
2. **Manual Speed** unlocks sliders (5%–100%) for the CPU, Rear, Front, and paired Memory fans, allowing you to apply speeds per channel with **Set** or across all channels at once with **Apply All**.
3. **Custom Fan Curve** enables a 4-point CPU temperature curve (**Idle**, **Light**, **Load**, and **Max**) with built-in 2 °C hysteresis to prevent rapid fan ramping, dynamically adjusting all cooling channels to match the calculated target output once **Apply** is clicked.

Click **Save Profile (JSON)** to store your custom curve points to `%LOCALAPPDATA%\Hpz440FanControl\Z440_FanProfile.json` (the active path is shown in the bottom status bar), or **Reset Curve** to revert to defaults. Closing the main window with the top-right **X** minimizes the application to the system tray, where you can right-click the tray icon to reopen the dashboard or switch between **BIOS Mode**, **Manual Mode**, and **Curve Mode** on the fly. To quit completely and return fan control to the HP BIOS, click **Exit** in the bottom-right corner or from the system tray menu.

## Screenshots

**BIOS Auto Mode**
<img width="1260" height="840" alt="1" src="https://github.com/user-attachments/assets/10e7ecfb-da2d-4a6a-b5e0-25ca445e16a8" />

**Manual Fan Speed**
<img width="1260" height="840" alt="2" src="https://github.com/user-attachments/assets/faacff7f-67cd-4862-847c-196dee022bbc" />

**Custom 4-Point Fan Curve**
<img width="1260" height="840" alt="3" src="https://github.com/user-attachments/assets/e97b6748-8f11-415a-91e9-544c151a2615" />

**Standard User Prompt (Elevation Required)**
<img width="1260" height="840" alt="4" src="https://github.com/user-attachments/assets/2334216c-45b0-44bf-a4db-04db1f71ead9" />

**System Tray Menu**
<img width="1259" height="934" alt="5" src="https://github.com/user-attachments/assets/c73f9a57-acfe-42ff-a943-38b574ec4e85" />

## Download
Download the exe from [**GitHub Releases**](https://github.com/mihaisg/HP-Z440-Fan-Control/releases) or compile the exe with Visual Studio 2026.

## Technical Details

The application verifies that the system is an HP Z440 via WMI and the BIOS registry key, then communicates with the **NPCD379H** Super I/O Hardware Monitor across its 16-page I/O port window (`0x0800–0x08FE` with page selection at `0x08FF`) using `inpoutx64.dll`. All hardware transactions are serialized under the `Global\HPZ_EC_Mailbox_Lock` named mutex (with a local lock fallback), retry transient `0xFF` turnaround reads once, and bracket Page 1 writes by clearing bit 0 of the Page 0 Host Write Control register (`0x04`) to unlock writes and setting bit 0 to commit and relock.

The application modifies physical fan RPM exclusively by writing 8-bit PWM duty values to **Page 1** of the NPCD379H Hardware Monitor (`0x0800–0x08FF` I/O window); it never writes directly to the **Page 0** RPM registers, which are read-only tachometer counters.

### 1. Write Addresses (Unlocking, Decoupling & Fan Speed Control)

Every speed change or decoupling command writes to the following x86 I/O ports (`0x0800 + offset`):

| Function | x86 I/O Port | HWM Page & Offset | Constant in `Variables.cs` | Values Written |
| :--- | :--- | :--- | :--- | :--- |
| **Page Selector** | `0x08FF` | Global (`0xFF`) | `HwmPagePort` | `0x00` selects Page 0; `0x01` selects Page 1 |
| **Host Write Lock / Commit** | `0x0804` | Page 0, `0x04` | `RegHostWriteCtrl` | Clear bit 0 (`ctrl & 0xFE`) to unlock Page 1 writes; set bit 0 (`ctrl \| 0x01`) on Page 0 to commit |
| **Decouple / Re-couple BIOS** | `0x08A9` | Page 1, `0xA9` | `RegRearCoupleMask` | `0x00` unlinks Rear from CPU/Front; `0x03` restores HP BIOS coupling |
| **CPU Fan Speed (PWM)** | `0x0898` | Page 1, `0x98` | `RegPwmCpu` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x25` fallback restore |
| **Memory Fans 1 & 2 Speed (PWM)** | `0x089A` | Page 1, `0x9A` | `RegPwmMem` | `0x0D` (5% floor) to `0xCC` (100% ceiling); `0x2C` fallback restore |
| **Rear Exhaust Speed (PWM)** | `0x089C` | Page 1, `0x9C` | `RegPwmRear` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x23` fallback restore |
| **Front PCIe Speed (PWM)** | `0x089D` | Page 1, `0x9D` | `RegPwmFront` | `0x0D` (5% floor) to `0x80` (100% ceiling); `0x25` fallback restore |

---

### 2. Exact Port Sequence When Changing Speed or Decoupling

Whenever `SetSinglePwm`, `ApplyAllPwms`, or `RestoreBiosDefaults` runs in `Z440Hardware.cs`, it executes this exact sequence under `Global\HPZ_EC_Mailbox_Lock`:

1. Write `0x00` to `0x08FF` to select **Page 0**.
2. Read `0x0804` (`RegHostWriteCtrl`) and write back `ctrl & 0xFE` to unlock host writes.
3. Write `0x01` to `0x08FF` to switch to **Page 1**.
4. Write `0x00` to `0x08A9` to decouple the channels (or `0x03` when restoring BIOS mode).
5. Write the target PWM byte (`0x0D`–`0x80` or `0x0D`–`0xCC`) to `0x0898`, `0x089A`, `0x089C`, and/or `0x089D`.
6. Write `0x00` to `0x08FF` to return to **Page 0**, then write `ctrl | 0x01` to `0x0804` to commit the new speeds and relock the controller.

---

### 3. Read-Only RPM & Thermal Addresses (Feedback & Curve Input)

To read back the resulting fan RPMs (16-bit little-endian pairs) and drive the 4-point custom curve, `PollAll()` reads these **Page 0** ports:

| Sensor / Tachometer | x86 I/O Ports | HWM Page & Offset | Constant in `Variables.cs` | Role in App |
| :--- | :--- | :--- | :--- | :--- |
| **Memory Fan 1 RPM** | `0x0864`, `0x0865` | Page 0, `0x64` (lo) & `0x65` (hi) | `RegTachMem1` | Read-only RPM feedback (`0x089A` controls its speed) |
| **Memory Fan 2 RPM** | `0x0866`, `0x0867` | Page 0, `0x66` (lo) & `0x67` (hi) | `RegTachMem2` | Read-only RPM feedback (`0x089A` controls its speed) |
| **Rear Exhaust RPM** | `0x086A`, `0x086B` | Page 0, `0x6A` (lo) & `0x6B` (hi) | `RegTachRear` | Read-only RPM feedback (`0x089C` controls its speed) |
| **Front PCIe RPM** | `0x086E`, `0x086F` | Page 0, `0x6E` (lo) & `0x6F` (hi) | `RegTachFront` | Read-only RPM feedback (`0x089D` controls its speed) |
| **CPU Cooler RPM** | `0x0872`, `0x0873` | Page 0, `0x72` (lo) & `0x73` (hi) | `RegTachCpu` | Read-only RPM feedback (`0x0898` controls its speed) |
| **CPU Temperature** | `0x0850` | Page 0, `0x50` | `RegTempCpu` | Read-only °C input used by Custom Curve mode to calculate PWM |
| **Ambient Temperature** | `0x0854` | Page 0, `0x54` | `RegTempAmbient` | Read-only °C chassis intake telemetry |

Writing manual or curve speeds clears Page 1 `0xA9` from `0x03` to `0x00` so each PWM channel can be driven independently, while enforcing a `0x0D` hardware floor and scaling 5%–100% UI percentages linearly up to the Z440's measured 100% PWM ceilings (`0x80` for CPU, Rear, and Front; `0xCC` for Memory). Telemetry polling filters isolated zero-RPM dropouts, queries HP's `root\HP\InstrumentedBIOS` WMI namespace for the 6-step `FAN Idle Mode` bar (`------` to `++++++`) with an EC boot-floor fallback, evaluates the 4-point curve with a 2 °C ramp-down hysteresis band, and saves profiles atomically via a temporary file before replacing `Z440_FanProfile.json`.

On startup, the utility snapshots live BIOS PWM floor bytes for restoration and launches a hidden `--watchdog` sibling process that monitors the parent process ID. Normal exit, Windows logoff/shutdown, unhandled exceptions, and `--watchdog` (if `0xA9` is still unlinked after the parent exits) trigger a single thread-safe BIOS restoration pass, after which a detached `--cleanup` process waits for the watchdog to finish, stops and deletes the `inpoutx64` service, removes `inpoutx64.sys` and the cached DLL, and leaves saved JSON profiles intact.

## Compiling

Building from source requires **Visual Studio 2026** with the **.NET desktop development** workload and the **.NET Framework 4.8.1** targeting pack installed. It may also compile in recent versions of **Visual Studio 2022** that support the `.slnx` solution format (on older builds, open `HP-Z440-FanControl.csproj` directly).

1. Clone or download the repository and open `HP-Z440-FanControl.slnx` in Visual Studio 2026.
2. Restore NuGet packages to pull `WPF-UI`, `Fody`, and `Costura.Fody` defined in `packages.config`.
3. Verify that `Imports\inpoutx64.dll` is present in the project directory with its **Build Action** set to **Embedded Resource**.
4. Set the build configuration to **Release** and the target platform to **x64** (the `Any CPU` target is not supported due to the 64-bit `inpoutx64.dll` driver bridge).
5. Build the solution (`Ctrl+Shift+B`).

During compilation, **Costura.Fody** embeds the managed dependencies alongside `inpoutx64.dll`, producing a standalone executable at `bin\x64\Release\HP-Z440-FanControl.exe`.

## Support

HP Z440 Fan Control is free and open source. If you run into any bugs or unexpected behavior, please open a ticket on the [GitHub Issues](https://github.com/mihaisg/HP-Z440-Fan-Control/issues) page.

If this utility helped quiet down your workstation and you would like to support ongoing development, you can contribute in two ways:

* **Donate via Revolut:** [revolut.me/mihaismg](https://revolut.me/mihaismg)
* **Support my Microsoft Store app:** Check out [**Music Manager WPF**](https://apps.microsoft.com/detail/9pd099mw2hgj), an offline Windows utility for organizing, batch-renaming, and mass-tagging large local music libraries.

Starring the repository is also greatly appreciated.







