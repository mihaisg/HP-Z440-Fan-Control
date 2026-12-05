using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace HP_Z440_FanControl
{
    /// <summary>
    /// Thin Fluent UI presentation layer for HP Z440 Workstation Fan Control.
    /// Initializes window components, bounded console logging, tray icon, and the telemetry timer.
    /// </summary>
    public partial class MainWindow : FluentWindow
    {
        #region Constants & Brushes

        private const int PollIntervalMs = 1000;
        private const int MaxCurveInputValue = 100;
        private const int StatusBannerDurationMs = 5000;

        private const int StatusBannerMinHoldMs = 1800;
        private const int StatusBannerAlertHoldMs = 2800;
        private const int StatusBannerGapMs = 180;
        private const int MaxStatusQueueSize = 5;

        private const string StatusOnline = "Z440 Fan Controller Online";
        private const string StatusHardwareError = "Hardware Error";
        private const string StatusX64Required = "x64 Required";

        private static readonly Brush OnlineBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
        private static readonly Brush OfflineBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
        private static readonly Brush WarningBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);

        private static readonly Brush UnsavedCurveBrush = CreateFrozenBrush(0xF8, 0x71, 0x71); // #F87171 (Unsaved Curve)

        // Mode indicator brushes matching the top mode button icons in MainWindow.xaml
        private static readonly Brush BiosModeBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);   // #22C55E (BIOS Auto)
        private static readonly Brush ManualModeBrush = CreateFrozenBrush(0x60, 0xA5, 0xFA); // #60A5FA (Manual Speed)
        private static readonly Brush CurveModeBrush = CreateFrozenBrush(0xA7, 0x8B, 0xFA);  // #A78BFA (Custom Curve)

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #endregion

        #region Fields

        private readonly FanControlService _fanService = new FanControlService();
        private readonly DispatcherTimer _pollTimer = new DispatcherTimer(DispatcherPriority.Normal);
        private ConsoleLogHelper _consoleLog;
        private TrayIconHelper _trayHelper;
        private bool _isSyncingSliders;
        private bool _isSyncingCurveUi;
        private bool _isPollInProgress;
        private bool _allowClose;
        private bool _isClosing;
        private bool _isUnsupportedHardware;
        private bool _hasSavedManualSpeeds;
        private bool _hasSavedCurveMemSettings;
        private bool _isCurveSyncedToCpu = true;
        private int _activeCurveTabIndex;
        private FanProfile _syncedCurveProfile = new FanProfile();
        private AdvancedCurveProfile _advancedCurveProfile = new AdvancedCurveProfile();
        private bool _wasEmergencyOverrideActive;
        private readonly List<StatusBannerItem> _statusQueue = new List<StatusBannerItem>();
        private TaskCompletionSource<bool> _statusWakeSignal;
        private bool _isProcessingStatusQueue;
        private double? _graphHoverX;

        private string _savedCurveSnapshot;
        private bool _hasSavedCurveInSession;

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
                ApplyDetectedFanVisibility();
                SetHardwareControlsEnabled(false);

                if (!Environment.Is64BitProcess)
                {
                    _trayHelper?.SetElevationState(isElevated: false);
                    SetConnectionBadge(StatusX64Required, OfflineBrush);
                    SetBlockedModeVisuals(StatusX64Required, OfflineBrush);
                    LblFooterBios.Text = $"BIOS Idle Mode: {StatusX64Required}";
                    AppendLog("Error: This application must be compiled and launched as a 64-bit (x64) process to load inpoutx64.dll.", InfoBarSeverity.Error);
                    return;
                }

                bool isAdmin = ProcessHelper.IsRunningAsAdministrator();
                _trayHelper?.SetElevationState(isAdmin);

                if (!isAdmin)
                {
                    BadgeConnStatus.Visibility = Visibility.Collapsed;
                    BtnRunAsAdmin.Visibility = Visibility.Visible;
                    SetBlockedModeVisuals("Admin Required", WarningBrush);
                    AppendLog("Running without Administrator privileges. Click 'Run as Admin' to enable hardware control.", InfoBarSeverity.Warning);
                    return;
                }

                BtnRunAsAdmin.Visibility = Visibility.Collapsed;
                BadgeConnStatus.Visibility = Visibility.Visible;
                LblFooterBios.Text = "BIOS Idle Mode: Detecting...";
                SetActiveModeVisuals(_fanService.CurrentMode);
                SetHardwareControlsEnabled(false);
                AppendLog("HP Z440 Fan Control initialized.", InfoBarSeverity.Informational, showInfoBar: false);

                LoadSavedProfile();

                await PollAndRefreshUiAsync();
                if (_isClosing) return;

                if (!_hasSavedCurveMemSettings && CurveMemPercent != null)
                {
                    int biosMemPct = _fanService.GetBiosDefaultMemPercent();
                    _syncedCurveProfile.CurveMemPercent = biosMemPct;
                    CurveMemPercent.Text = biosMemPct.ToString(CultureInfo.InvariantCulture);
                }

                _savedCurveSnapshot = BuildCurveSnapshot();
                _hasSavedCurveInSession = false;
                UpdateCurveDirtyVisuals();

                BiosIdleInfo biosIdle = await Task.Run(() => FanCurveEngine.DetectBiosIdleSetting());
                if (_isClosing) return;

                LblBiosIdleMode.Text = biosIdle.DisplayText;
                LblFooterBios.Text = $"BIOS Idle Mode: {biosIdle.DisplayText} ({biosIdle.Source})";

                AppendLog($"Detected HP BIOS Fan Idle Mode: {biosIdle.DisplayText} via {biosIdle.Source} ({biosIdle.SettingName}) [EC Floors: CPU:0x{Z440Hardware.FactoryCpu:X2}, Rear:0x{Z440Hardware.FactoryRear:X2}, Front:0x{Z440Hardware.FactoryFront:X2}, Mem:0x{Z440Hardware.FactoryMem:X2}].", InfoBarSeverity.Informational, showInfoBar: false);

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
                {
                    _fanService.Dispose();
                }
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

    }
}