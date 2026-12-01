using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    /// <summary>
    /// Thin Fluent UI presentation layer for HP Z440 Workstation Fan Control.
    /// Initializes window components, bounded console logging, tray icon, and the telemetry timer.
    /// </summary>
    public partial class MainWindow : FluentWindow
    {
        #region Constants & Brushes

        private const int PollIntervalMs = 1500;

        private const string StatusOnline = "Z440 Fan Controller Online";
        private const string StatusHardwareError = "Hardware Error";
        private const string StatusX64Required = "x64 Required";

        private static readonly Brush OnlineBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
        private static readonly Brush OfflineBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);

        // Mode indicator brushes matching the top mode button icons in MainWindow.xaml
        private static readonly Brush BiosModeBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);   // #22C55E (BIOS Auto)
        private static readonly Brush ManualModeBrush = CreateFrozenBrush(0x60, 0xA5, 0xFA); // #60A5FA (Manual Speed)
        private static readonly Brush CurveModeBrush = CreateFrozenBrush(0xA7, 0x8B, 0xFA);  // #A78BFA (Custom Curve)

        private const int MaxCurveInputValue = 100;

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #endregion

        #region Fields

        private readonly FanControlService _fanService = new FanControlService();
        private readonly DispatcherTimer _pollTimer = new DispatcherTimer();
        private ConsoleLogHelper _consoleLog;
        private TrayIconHelper _trayHelper;
        private bool _isSyncingSliders;
        private bool _allowClose;
        private bool _isClosing;
        private bool _isUnsupportedHardware;
        private int _currentStatusId;
        private bool _detectedCpuFan;
        private bool _detectedRearFan;
        private bool _detectedFrontFan;
        private bool _detectedMem1Fan;
        private bool _detectedMem2Fan;

        #endregion

        #region Constructor & Lifecycle

        /// <summary>
        /// Initializes window components, bounded console logging, tray icon, and the telemetry timer.
        /// </summary>
        public MainWindow()
        {
            try
            {

                InitializeComponent();

                Wpf.Ui.Appearance.ApplicationThemeManager.Apply(Wpf.Ui.Appearance.ApplicationTheme.Dark);

                _consoleLog = new ConsoleLogHelper(TxtConsole);
                InitializeTrayIcon();

                _pollTimer.Interval = TimeSpan.FromMilliseconds(PollIntervalMs);
                _pollTimer.Tick += PollTimer_Tick;

                if (Application.Current != null)
                    Application.Current.SessionEnding += Application_SessionEnding;

                Loaded += MainWindow_Loaded;
                Closing += MainWindow_Closing;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MainWindow constructor failed: {ex}");
                AppendLog($"Failed to initialize the main window: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Validates x64/Admin prerequisites, performs the initial hardware poll and BIOS idle detection,
        /// starts the exit watchdog, loads the saved profile, and starts periodic polling.
        /// </summary>
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                string model = Z440Hardware.GetMotherboardModel();

                LblFooterDevice.Text = $"Device: {model}";
                LblFooterBios.Text = "BIOS Idle Mode: Admin Required";
                LblFooterConfig.Text = $"Config Folder: {Variables.LocalDataDirectory}";

                if (!Z440Hardware.IsHpZ440(model))
                {
                    FreezeForUnsupportedHardware();
                    return;
                }

                ApplyDutyBoundsToUi();
                LoadSavedProfile();
                SetActiveModeVisuals(_fanService.CurrentMode);

                ApplyDetectedFanVisibility();

                SetHardwareControlsEnabled(false);

                if (!Environment.Is64BitProcess)
                {
                    _trayHelper?.SetElevationState(isElevated: false);
                    SetConnectionBadge(StatusX64Required, OfflineBrush);
                    AppendLog("Error: This application must be compiled and launched as a 64-bit (x64) process to load inpoutx64.dll.", InfoBarSeverity.Error);
                    return;
                }

                bool isAdmin = ProcessHelper.IsRunningAsAdministrator();
                _trayHelper?.SetElevationState(isAdmin);

                if (!isAdmin)
                {
                    BadgeConnStatus.Visibility = Visibility.Collapsed;
                    BtnRunAsAdmin.Visibility = Visibility.Visible;
                    AppendLog("Running without Administrator privileges. Click 'Run as Admin' to enable hardware control.", InfoBarSeverity.Warning);
                    return;
                }

                BtnRunAsAdmin.Visibility = Visibility.Collapsed;
                BadgeConnStatus.Visibility = Visibility.Visible;
                AppendLog("HP Z440 Fan Control initialized.", InfoBarSeverity.Informational);

                await PollAndRefreshUiAsync();
                if (_isClosing) return;

                BiosIdleInfo biosIdle = await Task.Run(() => FanCurveEngine.DetectBiosIdleSetting());
                if (_isClosing) return;

                LblBiosIdleMode.Text = biosIdle.DisplayText;

                LblFooterBios.Text = $"BIOS Idle Mode: {biosIdle.DisplayText} ({biosIdle.Source})";

                AppendLog($"Detected HP BIOS Fan Idle Mode: {biosIdle.DisplayText} via {biosIdle.Source} ({biosIdle.SettingName}) [EC Floors: CPU:0x{Z440Hardware.FactoryCpu:X2}, Rear:0x{Z440Hardware.FactoryRear:X2}, Front:0x{Z440Hardware.FactoryFront:X2}, Mem:0x{Z440Hardware.FactoryMem:X2}].", InfoBarSeverity.Informational);

                ProcessHelper.StartExitWatchdog(
                    Z440Hardware.FactoryCpu,
                    Z440Hardware.FactoryRear,
                    Z440Hardware.FactoryFront,
                    Z440Hardware.FactoryMem);

                if (!_isClosing)
                {
                    SetHardwareControlsEnabled(true);
                    _pollTimer.Start();
                    await ApplyRequestedStartupModeAsync();
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Startup initialization failed: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Minimizes the window to the system tray on title-bar close, or performs full cleanup when exiting.
        /// </summary>
        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            _isClosing = true;

            try
            {
                if (Application.Current != null)
                    Application.Current.SessionEnding -= Application_SessionEnding;

                _pollTimer.Stop();
                _pollTimer.Tick -= PollTimer_Tick;
                _trayHelper?.Dispose();

                if (!_isUnsupportedHardware)

                    _fanService.StopAndRestoreBios();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"MainWindow_Closing error: {ex.Message}");
            }
        }

        /// <summary>
        /// Allows clean application shutdown when Windows logs off or shuts down.
        /// </summary>
        private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            _allowClose = true;
        }

        /// <summary>
        /// Hides the window to the system tray when minimized.
        /// </summary>
        protected override void OnStateChanged(EventArgs e)
        {
            if (WindowState == WindowState.Minimized && !_isClosing)
            {
                HideToTray();
            }

            base.OnStateChanged(e);
        }

        #endregion

        #region System Tray Management

        /// <summary>
        /// Creates the system tray icon and wires its Fluent context menu actions.
        /// </summary>
        private void InitializeTrayIcon()
        {
            try
            {
                _trayHelper = new TrayIconHelper(this);
                _trayHelper.ShowRequested += RestoreFromTray;
                _trayHelper.BiosModeRequested += OnTrayBiosModeRequested;
                _trayHelper.ManualModeRequested += OnTrayManualModeRequested;
                _trayHelper.CurveModeRequested += OnTrayCurveModeRequested;
                _trayHelper.ExitRequested += ExitApplication;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Tray icon initialization failed: {ex}");
                AppendLog($"Warning: System tray icon could not be initialized ({ex.Message}).", InfoBarSeverity.Warning);
            }
        }

        /// <summary>
        /// Hides the main window from the screen and taskbar while keeping background polling active.
        /// </summary>
        private void HideToTray()
        {
            if (_trayHelper == null)
                return;

            ShowInTaskbar = false;
            Hide();
        }

        /// <summary>
        /// Restores the main window from the system tray and brings it to the foreground.
        /// </summary>
        private void RestoreFromTray()
        {
            ShowInTaskbar = true;
            Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Activate();
            Focus();
        }

        /// <summary>
        /// Requests a full application exit, bypassing hide-to-tray behavior.
        /// </summary>
        private void ExitApplication()
        {
            _allowClose = true;
            Close();
        }

        private async void OnTrayBiosModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.BiosAuto);
                return;
            }

            await SwitchToBiosAutoAsync();
        }

        private async void OnTrayManualModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.Manual);
                return;
            }

            await ApplyAllManualFromUiAsync();
        }

        private async void OnTrayCurveModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.CustomCurve);
                return;
            }

            await ApplyCustomCurveFromUiAsync();
        }

        #endregion

        #region Telemetry Polling & Display

        /// <summary>
        /// Periodic UI timer tick that triggers a non-blocking hardware telemetry poll.
        /// </summary>
        private async void PollTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing) return;

            try
            {
                await PollAndRefreshUiAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PollTimer_Tick error: {ex.Message}");
            }
        }

        /// <summary>
        /// Executes a poll cycle via <see cref="FanControlService"/> and refreshes telemetry and sliders.
        /// </summary>
        private async Task PollAndRefreshUiAsync(bool waitForGate = false)
        {
            try
            {
                PollCycleResult result = await _fanService.PollAsync(waitForGate);
                if (result == null || _isClosing)
                    return;

                if (!string.IsNullOrEmpty(result.CurveStatusText))
                    LblCurveOut.Text = result.CurveStatusText;

                UpdateTelemetryUi(result.Telemetry, result.AmbientTempC);

                if (_fanService.CurrentMode == FanControlMode.BiosAuto)
                    SyncSlidersToTelemetry(result.Telemetry);
            }
            catch (Exception ex)
            {
                if (!_isClosing)
                {
                    SetConnectionBadge(StatusHardwareError, OfflineBrush);
                    AppendLog($"Poll error: {ex.Message}", InfoBarSeverity.Error);
                }
            }
        }

        /// <summary>
        /// Updates the connection badge, temperature readouts, and per-channel RPM/PWM labels.
        /// </summary>
        private void UpdateTelemetryUi(Z440Telemetry snap, int ambientTempC)
        {
            if (snap == null) return;

            try
            {
                SetConnectionBadge(StatusOnline, OnlineBrush);

                LblCpuTemp.Text = FormatTemp(snap.CpuTempC);
                LblAmbientTemp.Text = FormatTemp(ambientTempC);

                UpdateDetectedFanLatch(snap);
                ApplyDetectedFanVisibility();

                if (_detectedCpuFan)
                    LblRpmCpu.Text = FormatRpmWithDuty(snap.RpmCpu, snap.PwmCpu, Variables.RegPwmCpu);

                if (_detectedRearFan)
                    LblRpmRear.Text = FormatRpmWithDuty(snap.RpmRear, snap.EffectiveRearPwm, Variables.RegPwmRear);

                if (_detectedFrontFan)
                    LblRpmFront.Text = FormatRpmWithDuty(snap.RpmFront, snap.PwmFront, Variables.RegPwmFront);

                if (_detectedMem1Fan)
                    LblRpmMem1.Text = FormatRpmWithDuty(snap.RpmMem1, snap.PwmMem, Variables.RegPwmMem);

                if (_detectedMem2Fan)
                    LblRpmMem2.Text = FormatRpmWithDuty(snap.RpmMem2, snap.PwmMem, Variables.RegPwmMem);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"UpdateTelemetryUi error: {ex.Message}");
            }
        }

        private void UpdateDetectedFanLatch(Z440Telemetry snap)
        {
            if (snap == null)
                return;

            if (snap.HasCpuFan) _detectedCpuFan = true;
            if (snap.HasRearFan) _detectedRearFan = true;
            if (snap.HasFrontFan) _detectedFrontFan = true;
            if (snap.HasMem1Fan) _detectedMem1Fan = true;
            if (snap.HasMem2Fan) _detectedMem2Fan = true;
        }

        private void ApplyDetectedFanVisibility()
        {
            TileFanCpu.Visibility = _detectedCpuFan ? Visibility.Visible : Visibility.Collapsed;
            TileFanRear.Visibility = _detectedRearFan ? Visibility.Visible : Visibility.Collapsed;
            TileFanFront.Visibility = _detectedFrontFan ? Visibility.Visible : Visibility.Collapsed;
            TileFanMem1.Visibility = _detectedMem1Fan ? Visibility.Visible : Visibility.Collapsed;
            TileFanMem2.Visibility = _detectedMem2Fan ? Visibility.Visible : Visibility.Collapsed;

            RowManualCpu.Visibility = _detectedCpuFan ? Visibility.Visible : Visibility.Collapsed;
            RowManualRear.Visibility = _detectedRearFan ? Visibility.Visible : Visibility.Collapsed;
            RowManualFront.Visibility = _detectedFrontFan ? Visibility.Visible : Visibility.Collapsed;

            bool hasAnyMem = _detectedMem1Fan || _detectedMem2Fan;
            RowManualMem.Visibility = hasAnyMem ? Visibility.Visible : Visibility.Collapsed;

            if (hasAnyMem && LblManualMem != null)
            {
                if (_detectedMem1Fan && _detectedMem2Fan)
                    LblManualMem.Text = "Memory Fans";
                else if (_detectedMem1Fan)
                    LblManualMem.Text = "Memory Fan 1";
                else
                    LblManualMem.Text = "Memory Fan 2";
            }

            if (BtnApplyManual != null)
                BtnApplyManual.IsEnabled = _detectedCpuFan || _detectedRearFan || _detectedFrontFan || hasAnyMem;
        }

        #endregion

        #region UI State & Slider Sync

        /// <summary>
        /// Locks all hardware, profile, and elevation controls when running on non-HP Z440 hardware.
        /// </summary>
        private void FreezeForUnsupportedHardware()
        {
            _isUnsupportedHardware = true;

            BtnRunAsAdmin.Visibility = Visibility.Collapsed;
            BadgeConnStatus.Visibility = Visibility.Visible;
            SetConnectionBadge("Unsupported Hardware", OfflineBrush);

            LblActiveMode.Text = "Locked";
            LblActiveMode.Foreground = OfflineBrush;
            if (IconActiveMode != null)
            {
                IconActiveMode.Symbol = SymbolRegular.LockClosed24;
                IconActiveMode.Foreground = OfflineBrush;
            }

            LblCurveOut.Text = "Disabled";
            LblCurveOut.Foreground = OfflineBrush;

            BtnModeBios.IsEnabled = false;
            BtnModeManual.IsEnabled = false;
            BtnModeCurve.IsEnabled = false;
            BtnResetCurve.IsEnabled = false;
            BtnSaveProfile.IsEnabled = false;

            PanelThermalSensors.IsEnabled = false;
            PanelFanTelemetry.IsEnabled = false;
            PanelManualSpeed.IsEnabled = false;
            PanelCustomCurve.IsEnabled = false;

            _trayHelper?.SetElevationState(isElevated: false, isUnsupportedHardware: true);

            AppendLog("This app only works on HP Z440.", InfoBarSeverity.Error);
        }

        /// <summary>
        /// Applies hardware duty percentage limits (5%–100%) to all manual sliders and curve inputs.
        /// </summary>
        private void ApplyDutyBoundsToUi()
        {
            int minPct = Variables.MinSafeDutyPercent;
            int maxPct = Variables.MaxSafeDutyPercent;

            if (LblManualHeader != null)
                LblManualHeader.Text = $"Manual Fan Speed ({minPct}% - {maxPct}%)";

            SldCpu.Minimum = SldRear.Minimum = SldFront.Minimum = SldMem.Minimum = minPct;
            SldCpu.Maximum = SldRear.Maximum = SldFront.Maximum = SldMem.Maximum = maxPct;

            SetManualSliderValues(
                RoundPercent(SldCpu.Value),
                RoundPercent(SldRear.Value),
                RoundPercent(SldFront.Value),
                RoundPercent(SldMem.Value));

            CurveP1.Text = ClampRange(ParseIntOrDefault(CurveP1.Text, FanProfile.DefaultCurveP1), minPct, maxPct).ToString();
            CurveP2.Text = ClampRange(ParseIntOrDefault(CurveP2.Text, FanProfile.DefaultCurveP2), minPct, maxPct).ToString();
            CurveP3.Text = ClampRange(ParseIntOrDefault(CurveP3.Text, FanProfile.DefaultCurveP3), minPct, maxPct).ToString();
            CurveP4.Text = ClampRange(ParseIntOrDefault(CurveP4.Text, FanProfile.DefaultCurveP4), minPct, maxPct).ToString();
        }

        /// <summary>
        /// Mirrors live BIOS PWM percentages onto the manual sliders while in BIOS Auto mode.
        /// </summary>
        private void SyncSlidersToTelemetry(Z440Telemetry snap)
        {
            if (snap == null) return;

            SetManualSliderValues(
                FanCurveEngine.PwmByteToPercent(snap.PwmCpu, Variables.RegPwmCpu),
                FanCurveEngine.PwmByteToPercent(snap.EffectiveRearPwm, Variables.RegPwmRear),
                FanCurveEngine.PwmByteToPercent(snap.PwmFront, Variables.RegPwmFront),
                FanCurveEngine.PwmByteToPercent(snap.PwmMem, Variables.RegPwmMem));
        }

        /// <summary>
        /// Programmatically updates all four manual sliders and percentage labels without firing user change logic.
        /// </summary>
        private void SetManualSliderValues(int cpuPct, int rearPct, int frontPct, int memPct)
        {
            _isSyncingSliders = true;
            try
            {
                int minPct = Variables.MinSafeDutyPercent;
                int maxPct = Variables.MaxSafeDutyPercent;

                SldCpu.Value = ClampRange(cpuPct, minPct, maxPct);
                SldRear.Value = ClampRange(rearPct, minPct, maxPct);
                SldFront.Value = ClampRange(frontPct, minPct, maxPct);
                SldMem.Value = ClampRange(memPct, minPct, maxPct);

                TxtSldCpu.Text = $"{RoundPercent(SldCpu.Value)}%";
                TxtSldRear.Text = $"{RoundPercent(SldRear.Value)}%";
                TxtSldFront.Text = $"{RoundPercent(SldFront.Value)}%";
                TxtSldMem.Text = $"{RoundPercent(SldMem.Value)}%";
            }
            finally
            {
                _isSyncingSliders = false;
            }
        }

        /// <summary>
        /// Keeps top mode buttons responsive for UAC elevation while locking hardware panels when unprivileged.
        /// </summary>
        private void SetHardwareControlsEnabled(bool isEnabled)
        {
            BtnModeBios.IsEnabled = true;
            BtnModeManual.IsEnabled = true;
            BtnModeCurve.IsEnabled = true;
            BtnResetCurve.IsEnabled = isEnabled;
            BtnSaveProfile.IsEnabled = isEnabled;

            if (!isEnabled)
            {
                PanelManualSpeed.IsEnabled = false;
                PanelCustomCurve.IsEnabled = false;
            }
            else
            {
                UpdateModePanelsEnabled(_fanService.CurrentMode);
            }
        }

        /// <summary>
        /// Prompts for UAC elevation and restarts the application directly into the requested fan mode.
        /// </summary>
        private void RequestElevationForMode(FanControlMode targetMode)
        {
            if (!Environment.Is64BitProcess)
            {
                AppendLog("Hardware control unavailable: 64-bit (x64) process required.", InfoBarSeverity.Error);
                return;
            }

            string modeArg;
            switch (targetMode)
            {
                case FanControlMode.Manual:
                    modeArg = "manual";
                    break;
                case FanControlMode.CustomCurve:
                    modeArg = "curve";
                    break;
                default:
                    modeArg = "bios";
                    break;
            }

            try
            {
                string exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exePath))
                    exePath = Assembly.GetExecutingAssembly().Location;

                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--mode {modeArg}",
                    WorkingDirectory = Variables.AppDirectory,
                    UseShellExecute = true,
                    Verb = "runas"
                };

                Process.Start(startInfo);
                ExitApplication();
            }

            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                AppendLog("Administrator elevation was cancelled by the user.", InfoBarSeverity.Warning);
                if (!IsVisible)
                    _trayHelper?.ShowElevationRequiredNotice();
            }

            catch (Exception ex)
            {
                AppendLog($"Failed to restart as Administrator: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Executes the mode requested via --mode command-line argument after elevated hardware startup.
        /// </summary>
        private async Task ApplyRequestedStartupModeAsync()
        {
            FanControlMode? requestedMode = GetRequestedStartupMode();
            if (!requestedMode.HasValue || _isClosing)
                return;

            switch (requestedMode.Value)
            {
                case FanControlMode.BiosAuto:
                    SetActiveModeVisuals(FanControlMode.BiosAuto);
                    AppendLog("Started in BIOS Auto Mode.", InfoBarSeverity.Success);
                    break;

                case FanControlMode.Manual:
                    await ApplyAllManualFromUiAsync();
                    break;

                case FanControlMode.CustomCurve:
                    await ApplyCustomCurveFromUiAsync();
                    break;
            }
        }

        private static FanControlMode? GetRequestedStartupMode()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string value = args[i + 1].Trim();
                    if (string.Equals(value, "bios", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.BiosAuto;
                    if (string.Equals(value, "manual", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.Manual;
                    if (string.Equals(value, "curve", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.CustomCurve;
                }
            }

            return null;
        }

        private void SetConnectionBadge(string text, Brush dotBrush)
        {
            LblConnStatus.Text = text;
            DotConnStatus.Fill = dotBrush;
        }

        /// <summary>
        /// Updates mode button highlights, active panel enablement, mode status labels,
        /// accent colors, and tray menu state to match the active fan control mode.
        /// </summary>
        private void SetActiveModeVisuals(FanControlMode mode, bool curveApplied = false)
        {
            BtnModeBios.Appearance = mode == FanControlMode.BiosAuto ? ControlAppearance.Primary : ControlAppearance.Secondary;
            BtnModeManual.Appearance = mode == FanControlMode.Manual ? ControlAppearance.Primary : ControlAppearance.Secondary;
            BtnModeCurve.Appearance = mode == FanControlMode.CustomCurve ? ControlAppearance.Primary : ControlAppearance.Secondary;

            if (ProcessHelper.IsRunningAsAdministrator())
                UpdateModePanelsEnabled(mode);

            switch (mode)
            {
                case FanControlMode.BiosAuto:
                    ApplyModeAccent(SymbolRegular.ShieldCheckmark24, BiosModeBrush);
                    LblActiveMode.Text = "BIOS Auto";
                    LblCurveOut.Text = "BIOS Auto";
                    break;

                case FanControlMode.Manual:
                    ApplyModeAccent(SymbolRegular.Options24, ManualModeBrush);
                    LblActiveMode.Text = "Manual";
                    LblCurveOut.Text = "Manual Override";
                    break;

                case FanControlMode.CustomCurve:
                    ApplyModeAccent(SymbolRegular.DataTrending24, CurveModeBrush);
                    LblActiveMode.Text = "Custom Curve";
                    if (!curveApplied)
                        LblCurveOut.Text = "Pending Apply";
                    break;
            }

            _trayHelper?.UpdateActiveMode(mode);
        }

        /// <summary>
        /// Synchronizes the active mode icon, mode badge text, and Curve Target Output text color.
        /// </summary>
        private void ApplyModeAccent(SymbolRegular iconSymbol, Brush accentBrush)
        {
            if (IconActiveMode != null)
            {
                IconActiveMode.Symbol = iconSymbol;
                IconActiveMode.Foreground = accentBrush;
            }

            LblActiveMode.Foreground = accentBrush;
            LblCurveOut.Foreground = accentBrush;
        }

        private void UpdateModePanelsEnabled(FanControlMode mode)
        {
            PanelManualSpeed.IsEnabled = mode == FanControlMode.Manual;
            PanelCustomCurve.IsEnabled = mode == FanControlMode.CustomCurve;
        }

        #endregion

        #region Profile UI Mapping

        /// <summary>
        /// Reads current UI slider and curve inputs into a sanitized <see cref="FanProfile"/> and normalizes text boxes.
        /// </summary>
        private FanProfile BuildProfileFromUi()
        {
            var profile = new FanProfile
            {
                Mode = FanControlMode.BiosAuto,
                ManualCpu = RoundPercent(SldCpu.Value),
                ManualRear = RoundPercent(SldRear.Value),
                ManualFront = RoundPercent(SldFront.Value),
                ManualMem = RoundPercent(SldMem.Value),
                CurveT1 = ParseIntOrDefault(CurveT1.Text, FanProfile.DefaultCurveT1),
                CurveP1 = ParseIntOrDefault(CurveP1.Text, FanProfile.DefaultCurveP1),
                CurveT2 = ParseIntOrDefault(CurveT2.Text, FanProfile.DefaultCurveT2),
                CurveP2 = ParseIntOrDefault(CurveP2.Text, FanProfile.DefaultCurveP2),
                CurveT3 = ParseIntOrDefault(CurveT3.Text, FanProfile.DefaultCurveT3),
                CurveP3 = ParseIntOrDefault(CurveP3.Text, FanProfile.DefaultCurveP3),
                CurveT4 = ParseIntOrDefault(CurveT4.Text, FanProfile.DefaultCurveT4),
                CurveP4 = ParseIntOrDefault(CurveP4.Text, FanProfile.DefaultCurveP4)
            };

            profile.Sanitize();
            ApplyCurveToUi(profile);
            return profile;
        }

        /// <summary>
        /// Builds the sanitized 4-point curve array from the current UI text boxes.
        /// </summary>
        private CurvePoint[] ReadCurvePointsFromUi()
        {
            FanProfile sanitized = BuildProfileFromUi();
            return new[]
            {
                new CurvePoint(sanitized.CurveT1, sanitized.CurveP1),
                new CurvePoint(sanitized.CurveT2, sanitized.CurveP2),
                new CurvePoint(sanitized.CurveT3, sanitized.CurveP3),
                new CurvePoint(sanitized.CurveT4, sanitized.CurveP4)
            };
        }

        private void ApplyCurveToUi(FanProfile profile)
        {
            CurveT1.Text = profile.CurveT1.ToString();
            CurveP1.Text = profile.CurveP1.ToString();
            CurveT2.Text = profile.CurveT2.ToString();
            CurveP2.Text = profile.CurveP2.ToString();
            CurveT3.Text = profile.CurveT3.ToString();
            CurveP3.Text = profile.CurveP3.ToString();
            CurveT4.Text = profile.CurveT4.ToString();
            CurveP4.Text = profile.CurveP4.ToString();
        }

        /// <summary>
        /// Loads saved curve points from JSON into the UI without overriding BIOS Auto mode at startup.
        /// </summary>
        private void LoadSavedProfile()
        {
            try
            {
                FanProfile profile = FanCurveEngine.LoadProfile();
                if (profile == null) return;

                ApplyCurveToUi(profile);
                AppendLog($"Loaded saved curve points from {Path.GetFileName(Variables.ProfileJsonPath)} (BIOS Auto is active until you select the Custom Fan Curve Mode).", InfoBarSeverity.Informational);
            }
            catch (Exception ex)
            {
                AppendLog($"Could not load saved profile (using defaults): {ex.Message}", InfoBarSeverity.Warning);
            }
        }

        #endregion

        #region Command Helpers

        /// <summary>
        /// Restores HP Z440 BIOS factory PWM floors and updates the UI and tray state.
        /// </summary>
        private async Task SwitchToBiosAutoAsync()
        {
            try
            {
                bool changed = await _fanService.SetBiosAutoAsync();
                if (!changed || _isClosing) return;

                SetActiveModeVisuals(FanControlMode.BiosAuto);
                SyncSlidersToTelemetry(_fanService.LastTelemetry);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);
                AppendLog("Restored HP Z440 BIOS factory PWM floors and coupling.", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"BIOS restore error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Applies all four manual slider percentages to the hardware simultaneously.
        /// </summary>
        private async Task ApplyAllManualFromUiAsync()
        {
            try
            {
                bool anyDetected = _detectedCpuFan || _detectedRearFan || _detectedFrontFan || _detectedMem1Fan || _detectedMem2Fan;
                if (!anyDetected)
                {
                    AppendLog("No controllable fans detected on hardware.", InfoBarSeverity.Warning);
                    return;
                }

                int cpu = RoundPercent(SldCpu.Value);
                int rear = RoundPercent(SldRear.Value);
                int front = RoundPercent(SldFront.Value);
                int mem = RoundPercent(SldMem.Value);

                bool anyApplied = false;
                var failedChannels = new List<string>();
                var appliedParts = new List<string>();

                if (_detectedCpuFan)
                {
                    if (await TryApplyChannelSafelyAsync(Variables.RegPwmCpu, cpu)) { anyApplied = true; appliedParts.Add($"CPU:{cpu}%"); }
                    else failedChannels.Add("CPU");
                }

                if (_detectedRearFan)
                {
                    if (await TryApplyChannelSafelyAsync(Variables.RegPwmRear, rear)) { anyApplied = true; appliedParts.Add($"Rear:{rear}%"); }
                    else failedChannels.Add("Rear");
                }

                if (_detectedFrontFan)
                {
                    if (await TryApplyChannelSafelyAsync(Variables.RegPwmFront, front)) { anyApplied = true; appliedParts.Add($"Front:{front}%"); }
                    else failedChannels.Add("Front");
                }

                if (_detectedMem1Fan || _detectedMem2Fan)
                {
                    if (await TryApplyChannelSafelyAsync(Variables.RegPwmMem, mem)) { anyApplied = true; appliedParts.Add($"{GetMemoryChannelLabel()}:{mem}%"); }
                    else failedChannels.Add(GetMemoryChannelLabel());
                }

                if (_isClosing) return;

                if (!anyApplied)
                {
                    AppendLog("Could not control any detected fan channels — hardware did not respond.", InfoBarSeverity.Warning);
                    return;
                }

                SetActiveModeVisuals(FanControlMode.Manual);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);

                if (failedChannels.Count > 0)
                    AppendLog($"Applied Manual Speeds [{string.Join(", ", appliedParts)}] (uncontrollable/skipped: {string.Join(", ", failedChannels)}).", InfoBarSeverity.Warning);
                else
                    AppendLog($"Applied Manual Speeds [{string.Join(", ", appliedParts)}].", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Manual apply error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private async Task<bool> TryApplyChannelSafelyAsync(byte regOffset, int percent)
        {
            try
            {
                byte? raw = await _fanService.ApplySingleChannelAsync(regOffset, percent);
                return raw.HasValue;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Channel 0x{regOffset:X2} write failed: {ex.Message}");
                return false;
            }
        }

        private string GetMemoryChannelLabel()
        {
            if (_detectedMem1Fan && _detectedMem2Fan) return "Mem(x2)";
            if (_detectedMem1Fan) return "Mem1";
            if (_detectedMem2Fan) return "Mem2";
            return "Mem";
        }

        /// <summary>
        /// Writes a single manual channel duty percentage to the hardware.
        /// </summary>
        private async Task ApplySingleChannelFromUiAsync(string channelName, byte regOffset, int percent)
        {
            try
            {
                byte? rawByte = await _fanService.ApplySingleChannelAsync(regOffset, percent);
               
                if (_isClosing) return;

                if (!rawByte.HasValue)
                {
                    AppendLog($"Could not control {channelName} fan (0x{regOffset:X2}) — channel unavailable or not responding.", InfoBarSeverity.Warning);
                    return;
                }

                SetActiveModeVisuals(FanControlMode.Manual);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);
                AppendLog($"Applied Manual Speed [{channelName}:0x{regOffset:X2}, Duty:{percent}%, Raw:0x{rawByte.Value:X2}].", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Single-channel write error ({channelName}): {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Commits the 4-point curve from the UI and immediately triggers a poll cycle to apply it.
        /// </summary>
        private async Task ApplyCustomCurveFromUiAsync()
        {
            try
            {
                CurvePoint[] points = ReadCurvePointsFromUi();
                if (!_fanService.ApplyCustomCurve(points))
                    return;

                SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                AppendLog($"Applied Custom 4-Point CPU Fan Curve [P1:{points[0].TempC}°C->{points[0].DutyPercent}%, P2:{points[1].TempC}°C->{points[1].DutyPercent}%, P3:{points[2].TempC}°C->{points[2].DutyPercent}%, P4:{points[3].TempC}°C->{points[3].DutyPercent}%].", InfoBarSeverity.Success);
                await PollAndRefreshUiAsync(waitForGate: true);
            }
            catch (Exception ex)
            {
                AppendLog($"Custom curve apply error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        #endregion

        #region Formatting & Parsing Helpers

        private static string FormatTemp(int tempC) =>
            tempC > 0 ? $"{tempC} °C" : "-- °C";

        private static string FormatRpmWithDuty(int rpm, byte pwmByte, byte regOffset) =>
            $"{rpm} RPM ({FanCurveEngine.PwmByteToPercent(pwmByte, regOffset)}%)";

        private static int RoundPercent(double value) =>
            (int)Math.Round(value);

        private static int ParseIntOrDefault(string text, int fallback) =>
            int.TryParse(text?.Trim(), out int value) ? value : fallback;

        private static int ClampRange(int value, int min, int max) =>
            Math.Max(min, Math.Min(max, value));

        /// <summary>
        /// Writes a message to the Activity Log and optionally displays it in the self-closing InfoBar.
        /// </summary>
        private void AppendLog(
            string message,
            InfoBarSeverity severity = InfoBarSeverity.Informational,
            bool showInfoBar = true)
        {
            _consoleLog?.Append(message);

            if (TxtConsole != null &&
                TxtConsole.VerticalOffset + TxtConsole.ViewportHeight >= TxtConsole.ExtentHeight - 20)
            {
                TxtConsole.ScrollToEnd();
            }

            if (showInfoBar)
                ShowStatus(message, severity);
        }

        /// <summary>
        /// Displays a self-closing status message inside the Fluent UI InfoBar control.
        /// </summary>
        private async void ShowStatus(string message, InfoBarSeverity severity)
        {
            if (_isClosing || StatusInfoBar == null || string.IsNullOrWhiteSpace(message))
                return;

            try
            {
                StatusInfoBar.Message = message;
                StatusInfoBar.Severity = severity;

                switch (severity)
                {
                    case InfoBarSeverity.Informational:
                        StatusInfoBar.Title = "Information";
                        break;
                    case InfoBarSeverity.Success:
                        StatusInfoBar.Title = "Success";
                        break;
                    case InfoBarSeverity.Warning:
                        StatusInfoBar.Title = "Warning";
                        break;
                    case InfoBarSeverity.Error:
                        StatusInfoBar.Title = "Error";
                        break;
                    default:
                        StatusInfoBar.Title = severity.ToString();
                        break;
                }

                StatusInfoBar.IsOpen = true;

                int currentId = ++_currentStatusId;
                await Task.Delay(5000);

                if (!_isClosing && currentId == _currentStatusId)
                    StatusInfoBar.IsOpen = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShowStatus error: {ex.Message}");
            }
        }

        #endregion

        #region Control Event Handlers

        private void NumericTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsDigit))
            {
                e.Handled = true;
                return;
            }

            if (sender is System.Windows.Controls.TextBox tb)
            {
                string prospective = GetProspectiveText(tb, e.Text);
                if (!int.TryParse(prospective, out int value) || value > MaxCurveInputValue)
                    e.Handled = true;
            }
        }

        private void NumericTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e.DataObject == null || !e.DataObject.GetDataPresent(typeof(string)))
            {
                e.CancelCommand();
                return;
            }

            string pasted = e.DataObject.GetData(typeof(string)) as string;
            if (string.IsNullOrEmpty(pasted) || !pasted.All(char.IsDigit))
            {
                e.CancelCommand();
                return;
            }

            if (sender is System.Windows.Controls.TextBox tb)
            {
                string prospective = GetProspectiveText(tb, pasted);
                if (!int.TryParse(prospective, out int value) || value > MaxCurveInputValue)
                    e.CancelCommand();
            }
        }

        private void CurveInput_LostFocus(object sender, RoutedEventArgs e)
        {
            if (!(sender is System.Windows.Controls.TextBox tb))
                return;

            bool isTempBox = tb == CurveT1 || tb == CurveT2 || tb == CurveT3 || tb == CurveT4;
            int min = isTempBox ? 20 : Variables.MinSafeDutyPercent;
            int max = isTempBox ? MaxCurveInputValue : Variables.MaxSafeDutyPercent;
            int fallback = isTempBox ? FanProfile.DefaultCurveT1 : FanProfile.DefaultCurveP1;

            tb.Text = ClampRange(ParseIntOrDefault(tb.Text, fallback), min, max).ToString();
        }

        private static string GetProspectiveText(System.Windows.Controls.TextBox tb, string incoming)
        {
            string current = tb.Text ?? string.Empty;
            int start = Math.Max(0, Math.Min(tb.SelectionStart, current.Length));
            int length = Math.Max(0, Math.Min(tb.SelectionLength, current.Length - start));
            return current.Remove(start, length).Insert(start, incoming);
        }

        private void BtnRunAsAdmin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (ProcessHelper.TryRestartAsAdministrator(out bool cancelled, out string error))
                {
                    App.ReleaseSingleInstanceLock();
                    ExitApplication();
                    return;
                }

                if (cancelled)
                {
                    AppendLog("Administrator elevation was cancelled by the user.", InfoBarSeverity.Warning);
                }
                else if (!string.IsNullOrEmpty(error))
                {
                    AppendLog($"Failed to restart as Administrator: {error}", InfoBarSeverity.Error);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Elevation error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || _isSyncingSliders) return;

            int val = RoundPercent(e.NewValue);
            if (sender == SldCpu && TxtSldCpu != null) TxtSldCpu.Text = $"{val}%";
            else if (sender == SldRear && TxtSldRear != null) TxtSldRear.Text = $"{val}%";
            else if (sender == SldFront && TxtSldFront != null) TxtSldFront.Text = $"{val}%";
            else if (sender == SldMem && TxtSldMem != null) TxtSldMem.Text = $"{val}%";
        }

        private async void BtnModeBios_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.BiosAuto);
                return;
            }

            await SwitchToBiosAutoAsync();
        }

        private async void BtnModeManual_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.Manual);
                return;
            }

            await ApplyAllManualFromUiAsync();
        }

        private async void BtnModeCurve_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.CustomCurve);
                return;
            }

            await ApplyCustomCurveFromUiAsync();
        }

        private async void BtnApplyManual_Click(object sender, RoutedEventArgs e) =>
            await ApplyAllManualFromUiAsync();

        private async void BtnApplyCurve_Click(object sender, RoutedEventArgs e) =>
            await ApplyCustomCurveFromUiAsync();

        private async void BtnSetCpu_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("CPU", Variables.RegPwmCpu, RoundPercent(SldCpu.Value));

        private async void BtnSetRear_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("Rear", Variables.RegPwmRear, RoundPercent(SldRear.Value));

        private async void BtnSetFront_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("Front", Variables.RegPwmFront, RoundPercent(SldFront.Value));

        private async void BtnSetMem_Click(object sender, RoutedEventArgs e) =>
                    await ApplySingleChannelFromUiAsync(GetMemoryChannelLabel(), Variables.RegPwmMem, RoundPercent(SldMem.Value));

        private async void BtnResetCurve_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var defaults = new FanProfile
                {
                    CurveT1 = FanProfile.DefaultCurveT1,
                    CurveP1 = FanProfile.DefaultCurveP1,
                    CurveT2 = FanProfile.DefaultCurveT2,
                    CurveP2 = FanProfile.DefaultCurveP2,
                    CurveT3 = FanProfile.DefaultCurveT3,
                    CurveP3 = FanProfile.DefaultCurveP3,
                    CurveT4 = FanProfile.DefaultCurveT4,
                    CurveP4 = FanProfile.DefaultCurveP4
                };

                defaults.Sanitize();
                ApplyCurveToUi(defaults);

                // If Custom Curve is currently active, apply the restored defaults immediately to hardware.
                // Otherwise (Manual or BIOS Auto), only reset the UI boxes without changing the active fan mode.
                if (_fanService.CurrentMode == FanControlMode.CustomCurve && ProcessHelper.IsRunningAsAdministrator())
                {
                    CurvePoint[] points = ReadCurvePointsFromUi();
                    if (_fanService.ApplyCustomCurve(points))
                    {
                        SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                        AppendLog(
                            $"Reset and applied default CPU Fan Curve [P1:{points[0].TempC}°C->{points[0].DutyPercent}%, P2:{points[1].TempC}°C->{points[1].DutyPercent}%, P3:{points[2].TempC}°C->{points[2].DutyPercent}%, P4:{points[3].TempC}°C->{points[3].DutyPercent}%].",
                            InfoBarSeverity.Success);
                        await PollAndRefreshUiAsync(waitForGate: true);
                    }
                }
                else
                {
                    AppendLog(
                        $"Reset curve inputs to app defaults [P1:{defaults.CurveT1}°C->{defaults.CurveP1}%, P2:{defaults.CurveT2}°C->{defaults.CurveP2}%, P3:{defaults.CurveT3}°C->{defaults.CurveP3}%, P4:{defaults.CurveT4}°C->{defaults.CurveP4}%].",
                        InfoBarSeverity.Success);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to reset curve defaults: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private void BtnSaveProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                FanProfile profile = BuildProfileFromUi();
                FanCurveEngine.SaveProfile(profile);
                AppendLog($"Saved profile to {Variables.ProfileJsonPath}.", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to save profile: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) =>
            _consoleLog?.Clear();

        private void BtnExit_Click(object sender, RoutedEventArgs e) =>
            ExitApplication();

        #endregion
    }
}