# Changelog

All notable changes to **HP Z440 Fan Control** are documented in this file.

## [2.0.0] - 2026-12-04

### Added
- **Unified 4-Point Custom Fan Curve Matrix:** Replaced the single-channel curve editor with a 4-row table displaying all detected fans (`CPU`, `Rear`, `Front`, `Mem`) side by side, with a **Sync All Fans** toggle that preserves separate Synced and Independent curve profiles.
- **Per-Channel Independent Curves:** Unchecking **Sync All Fans** enables independent 4-point duty curves for each detected fan channel with independent 2 °C hysteresis.
- **Memory Fan Override (Synced Curve Mode):** Added a dedicated **Memory Fans** control (`Fixed %` or `Follow Curve`) when synced to CPU, defaulting to the live BIOS-detected Memory duty percentage when no profile exists.
- **Live Telemetry Graph:** Added a native WPF dual-pane **Live Graph** tab inside the Custom Curve panel showing rolling `CPU °C` and color-coded per-fan RPM traces, live legend values, mouse hover inspection, and a **Clear Graph** button. Switching to Live Graph expands across the right dashboard column without shrinking the Activity Log.
- **Automatic 85 °C Thermal Safety Override:** Enforces an automatic 100% emergency boost across detected fans when CPU temperature reaches `≥ 85 °C` (releasing at `≤ 81 °C`) in Manual and Custom Curve modes, plus a failsafe duty fallback (`60%`) after consecutive invalid (`≤ 0 °C`) sensor reads.
- **Dynamic 0–4 Fan Detection:** Centralized physical tachometer detection (`CPU`, `Rear`, `Front`, `Mem1`, `Mem2`) so telemetry tiles, manual rows, curve columns, graph legends, and EC writes adapt automatically to installed hardware (including safe no-op handling when 0 fans are detected).
- **JSON Profile Persistence & Dirty-State Tracking:** Saves and restores Manual slider speeds, Synced/Independent curve tables, and Memory Fan settings in `Z440_FanProfile.json`, with live `JSON Saved` / `JSON Not Saved` header state indicators and automatic cleanup of incompatible profiles.
- **Queued InfoBar Notifications:** Added sequential status notification queueing with duplicate suppression and alert priority so rapid actions do not overwrite warnings or errors.
- **Direct Mode Elevation (`--mode`):** Added CLI startup flags (`--mode bios|manual|curve`) allowing unprivileged toolbar and system tray actions to elevate via UAC and enter the selected mode immediately.

### Changed
- **Atomic Hardware Writes:** Replaced sequential single-channel manual writes with atomic detected-only PWM commits (`ApplySelectedPwms`) inside a single `0x04` host-write cycle.
- **All-Mode Graph Access:** Kept the **Curve** and **Live Graph** tabs interactive in BIOS Auto and Manual modes while dimming and locking inactive control inputs.
- **Codebase Modularization:** Split `MainWindow.xaml.cs` into dedicated `partial class` files (`Tray`, `Telemetry`, `UiState`, `ProfileMapping`, `Commands`, `StatusAndHelpers`, `Events`).

### Fixed
- **Sleep / Hibernate Manual Mode Reset:** Detects Windows wake events and EC BIOS-coupling (`0xA9`) resets during polling, automatically re-applying active Manual fan speeds.
- **Curve Input Validation:** Enforced non-decreasing fan duties (`P1 ≤ P2 ≤ P3 ≤ P4`, minimum `5%`), capped Point 1 idle temperature, enforced minimum temperature spacing on `LostFocus`, and restored per-point defaults when inputs are cleared.
- **UAC Elevation Single-Instance Race:** Upgraded to a `Global\` single-instance mutex and released the lock prior to elevated relaunch to prevent false "Application Already Open" errors.
- **`0xFF` Bus Glitch Filtering:** Filtered invalid `0xFF` bus readbacks on `0xA9` coupling checks and PWM duty conversion, and capped maximum safe PWM writes to `0xFE`.
- **Activity Log Scroll Locking:** Stopped forcing scroll-to-end when the user has scrolled up to inspect earlier log entries.
- **Startup Initialization & Icon Resource:** Cleaned up startup initialization logging into BIOS Auto and updated `TitleBar.Icon` to `pack://application:,,,/Icon.ico`.

### Security
- **Embedded Driver Verification:** Added SHA-256 hash verification of cached `%LocalAppData%\Hpz440FanControl\inpoutx64.dll` against the embedded resource before loading under Administrator privileges.

---

## [1.0.0]

### Added
- Initial Fluent UI release for HP Z440 Workstation fan monitoring and control.
- **BIOS Auto**, **Manual Speed** (`5%–100%`), and basic **Custom 4-Point CPU Curve** modes.
- Live CPU/Ambient temperature and chassis/memory tachometer telemetry.
- HP BIOS WMI Fan Idle Mode detection and automatic factory PWM floor restoration via exit watchdog.
- System tray integration, JSON curve saving, and bounded Activity Log output.
