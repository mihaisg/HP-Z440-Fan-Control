using HP_Z440_FanControl.Models;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Wpf.Ui.Controls;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Forms = System.Windows.Forms;
using Point = System.Windows.Point;
using TextBlock = System.Windows.Controls.TextBlock;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Manages the Windows system tray icon and a compact rounded Fluent dark flyout
    /// styled to match MainWindow's WPF-UI dark theme resources.
    /// </summary>
    public sealed class TrayIconHelper : IDisposable
    {
        #region Win32, DWM & DPI Interop

        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaBorderColor = 34;
        private const int DwmwcpRound = 2;

        // COLORREF (0x00BBGGRR) matching WPF-UI CardStrokeColorDefaultBrush (#333333)
        private const uint FluentBorderColorRef = 0x00333333;

        private const uint MonitorDefaultToNearest = 2;
        private const int MdtEffectiveDpi = 0;
        private const double StandardDpi = 96.0;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Point
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Win32Point pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

        #endregion

        #region Constants & Palette

        private const string AppTitle = "HP Z440 Fan Control";
        private const int MaxNotifyIconTextLength = 63;
        private const int BalloonTipTimeoutMs = 3000;

        private const double FlyoutWidth = 172.0;
        private const double FallbackFlyoutHeight = 196.0;
        private const double WorkAreaMargin = 6.0;
        private const double CursorVerticalGap = 8.0;

        // Dynamic WPF-UI theme resource keys
        private const string ResAppBackground = "ApplicationBackgroundBrush";
        private const string ResTextPrimary = "TextFillColorPrimaryBrush";
        private const string ResTextSecondary = "TextFillColorSecondaryBrush";
        private const string ResHoverFill = "SubtleFillColorSecondaryBrush";
        private const string ResSelectedFill = "SubtleFillColorTertiaryBrush";

        private static readonly Brush ShowAccentBrush = CreateFrozenBrush(0x38, 0xBD, 0xF8);
        private static readonly Brush OnlineAccentBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
        private static readonly Brush ManualAccentBrush = CreateFrozenBrush(0x60, 0xA5, 0xFA);
        private static readonly Brush CurveAccentBrush = CreateFrozenBrush(0xA7, 0x8B, 0xFA);
        private static readonly Brush WarningAccentBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
        private static readonly Brush ErrorAccentBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);

        private static readonly FontFamily UiFont = new FontFamily("Segoe UI");

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #endregion

        #region Nested Types

        /// <summary>
        /// Tracks the visual elements and selection state of a single flyout menu row.
        /// </summary>
        private sealed class FlyoutRow
        {
            public Border Container { get; set; }
            public TextBlock Label { get; set; }
            public bool IsSelected { get; set; }
        }

        #endregion

        #region Fields

        private readonly Window _owner;
        private readonly Forms.NotifyIcon _notifyIcon;
        private readonly Icon _extractedIcon;
        private readonly StackPanel _rootStack;
        private readonly Window _flyoutWindow;

        private readonly SymbolIcon _statusIcon;
        private readonly TextBlock _statusText;
        private readonly FlyoutRow _rowShow;
        private readonly FlyoutRow _rowBios;
        private readonly FlyoutRow _rowManual;
        private readonly FlyoutRow _rowCurve;
        private readonly FlyoutRow _rowExit;

        private bool _isDisposed;
        private bool _isElevated;
        private bool _isUnsupportedHardware;
        private FanControlMode _currentMode = FanControlMode.BiosAuto;

        #endregion

        #region Events

        /// <summary>Raised when the user requests to restore the main window.</summary>
        public event Action ShowRequested;

        /// <summary>Raised when the user selects BIOS Auto Mode from the tray menu.</summary>
        public event Action BiosModeRequested;

        /// <summary>Raised when the user selects Manual Mode from the tray menu.</summary>
        public event Action ManualModeRequested;

        /// <summary>Raised when the user selects Curve Mode from the tray menu.</summary>
        public event Action CurveModeRequested;

        /// <summary>Raised when the user clicks Exit from the tray menu.</summary>
        public event Action ExitRequested;

        #endregion

        #region Constructor

        /// <summary>
        /// Initializes the system tray icon and compact rounded dark Fluent flyout window.
        /// </summary>
        public TrayIconHelper(Window owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));

            try
            {
                _statusIcon = new SymbolIcon
                {
                    Symbol = SymbolRegular.ShieldError24,
                    Foreground = WarningAccentBrush,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };

                _statusText = new TextBlock
                {
                    Text = "Admin Required",
                    FontFamily = UiFont,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center
                };
                _statusText.SetResourceReference(TextBlock.ForegroundProperty, ResTextSecondary);

                _rowShow = CreateActionRow("Show", SymbolRegular.Window24, ShowAccentBrush, () => ShowRequested?.Invoke());
                _rowBios = CreateActionRow("BIOS Mode", SymbolRegular.ShieldCheckmark24, OnlineAccentBrush, () => BiosModeRequested?.Invoke());
                _rowManual = CreateActionRow("Manual Mode", SymbolRegular.Options24, ManualAccentBrush, () => ManualModeRequested?.Invoke());
                _rowCurve = CreateActionRow("Curve Mode", SymbolRegular.DataTrending24, CurveAccentBrush, () => CurveModeRequested?.Invoke());
                _rowExit = CreateActionRow("Exit", SymbolRegular.Power24, ErrorAccentBrush, () => ExitRequested?.Invoke());

                _rootStack = BuildRootStack();
                _flyoutWindow = BuildFlyoutWindow(_rootStack);

                _extractedIcon = TryExtractAppIcon();
                _notifyIcon = new Forms.NotifyIcon
                {
                    Icon = _extractedIcon ?? SystemIcons.Application,
                    Visible = true
                };
                SetNotifyIconText($"{AppTitle} (Admin Required)");

                _notifyIcon.MouseUp += NotifyIcon_MouseUp;
                _notifyIcon.DoubleClick += NotifyIcon_DoubleClick;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Updates the tray status header, tooltip, and mode highlights based on elevation and hardware support.
        /// </summary>
        public void SetElevationState(bool isElevated, bool isUnsupportedHardware = false)
        {
            RunOnUiThread(() =>
            {
                if (_isDisposed)
                    return;

                _isElevated = isElevated;
                _isUnsupportedHardware = isUnsupportedHardware;

                if (isUnsupportedHardware)
                {
                    SetNotifyIconText($"{AppTitle} (Unsupported PC)");
                    UpdateStatusHeader("Unsupported PC", SymbolRegular.ErrorCircle24, ErrorAccentBrush);
                    ClearModeHighlights();
                    return;
                }

                if (!isElevated)
                {
                    SetNotifyIconText($"{AppTitle} (Admin Required)");
                    UpdateStatusHeader("Admin Required", SymbolRegular.ShieldError24, WarningAccentBrush);
                    ClearModeHighlights();
                    return;
                }

                UpdateActiveModeCore(_currentMode);
            });
        }

        /// <summary>
        /// Updates the active row highlight, status header, and tooltip text for the current mode.
        /// </summary>
        public void UpdateActiveMode(FanControlMode mode)
        {
            RunOnUiThread(() => UpdateActiveModeCore(mode));
        }

        /// <summary>
        /// Displays a Windows tray notification when a mode change is attempted without Administrator privileges.
        /// </summary>
        public void ShowElevationRequiredNotice()
        {
            RunOnUiThread(() =>
            {
                if (_isDisposed || _notifyIcon == null)
                    return;

                try
                {
                    _notifyIcon.ShowBalloonTip(
                        BalloonTipTimeoutMs,
                        AppTitle,
                        "Administrator privileges are required to change fan modes.",
                        Forms.ToolTipIcon.Warning);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"TrayIconHelper.ShowElevationRequiredNotice failed: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Unsubscribes events, closes the flyout window, removes the tray icon, and releases GDI icon handles.
        /// </summary>
        public void Dispose()
        {
            if (_flyoutWindow != null &&
                !_flyoutWindow.Dispatcher.CheckAccess() &&
                !_flyoutWindow.Dispatcher.HasShutdownStarted)
            {
                try
                {
                    _flyoutWindow.Dispatcher.Invoke(DisposeCore);
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"TrayIconHelper dispatcher dispose fallback: {ex.Message}");
                }
            }

            DisposeCore();
        }

        #endregion

        #region Flyout UI Builders

        /// <summary>
        /// Assembles the vertical stack containing the status header and all action rows.
        /// </summary>
        private StackPanel BuildRootStack()
        {
            var stack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Margin = new Thickness(4)
            };

            stack.Children.Add(BuildStatusHeaderRow());
            stack.Children.Add(BuildDivider());
            stack.Children.Add(_rowShow.Container);
            stack.Children.Add(_rowBios.Container);
            stack.Children.Add(_rowManual.Container);
            stack.Children.Add(_rowCurve.Container);
            stack.Children.Add(_rowExit.Container);

            return stack;
        }

        /// <summary>
        /// Creates the borderless topmost flyout window configured with WindowChrome for native Windows 11 rounding.
        /// </summary>
        private Window BuildFlyoutWindow(UIElement content)
        {
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.CanResize,
                ShowInTaskbar = false,
                ShowActivated = true,
                Topmost = true,
                MinWidth = 0,
                MinHeight = 0,
                Width = FlyoutWidth,
                MaxWidth = FlyoutWidth,
                SizeToContent = SizeToContent.Height,
                Content = content
            };

            window.SetResourceReference(Control.BackgroundProperty, ResAppBackground);

            // Preserve WS_THICKFRAME with a 0px resize border so DWM renders rounded corners and drop shadow
            WindowChrome.SetWindowChrome(window, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                UseAeroCaptionButtons = false
            });

            window.SourceInitialized += FlyoutWindow_SourceInitialized;
            window.Deactivated += FlyoutWindow_Deactivated;
            window.PreviewKeyDown += FlyoutWindow_PreviewKeyDown;
            return window;
        }

        /// <summary>
        /// Builds the non-interactive status header displayed at the top of the flyout.
        /// </summary>
        private UIElement BuildStatusHeaderRow()
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(10, 5, 10, 5)
            };

            panel.Children.Add(_statusIcon);
            panel.Children.Add(_statusText);
            return panel;
        }

        private static UIElement BuildDivider()
        {
            return new Border
            {
                Height = 1,
                Background = Brushes.White,
                Opacity = 0.35,
                Margin = new Thickness(8, 4, 8, 4),
                SnapsToDevicePixels = true
            };
        }

        /// <summary>
        /// Builds a clickable flyout menu row with a colored symbol icon, label, and hover/selection states.
        /// </summary>
        private FlyoutRow CreateActionRow(
            string text,
            SymbolRegular iconSymbol,
            Brush iconBrush,
            Action onClick)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new SymbolIcon
            {
                Symbol = iconSymbol,
                Foreground = iconBrush,
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 11, 0)
            };
            Grid.SetColumn(icon, 0);

            var label = new TextBlock
            {
                Text = text,
                FontFamily = UiFont,
                FontSize = 14,
                FontWeight = FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, ResTextPrimary);
            Grid.SetColumn(label, 1);

            grid.Children.Add(icon);
            grid.Children.Add(label);

            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = grid
            };

            var row = new FlyoutRow
            {
                Container = border,
                Label = label,
                IsSelected = false
            };

            AttachRowInteractions(row, onClick);
            return row;
        }

        private void AttachRowInteractions(FlyoutRow row, Action onClick)
        {
            row.Container.MouseEnter += (s, e) =>
                row.Container.SetResourceReference(Border.BackgroundProperty, ResHoverFill);

            row.Container.MouseLeave += (s, e) => ApplyRowBackground(row);

            row.Container.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                HideFlyout();
                InvokeActionSafely(onClick);
            };
        }

        #endregion

        #region Flyout Positioning & State Helpers

        private void UpdateActiveModeCore(FanControlMode mode)
        {
            if (_isDisposed)
                return;

            _currentMode = mode;

            if (_isUnsupportedHardware || !_isElevated)
            {
                ClearModeHighlights();
                return;
            }

            string modeLabel = GetModeDisplayName(mode);
            GetModeVisuals(mode, out SymbolRegular modeSymbol, out Brush modeBrush);

            SetNotifyIconText($"{AppTitle} ({modeLabel})");
            UpdateStatusHeader(modeLabel, modeSymbol, modeBrush);

            SetRowSelected(_rowBios, mode == FanControlMode.BiosAuto);
            SetRowSelected(_rowManual, mode == FanControlMode.Manual);
            SetRowSelected(_rowCurve, mode == FanControlMode.CustomCurve);
        }

        private static void GetModeVisuals(FanControlMode mode, out SymbolRegular symbol, out Brush brush)
        {
            switch (mode)
            {
                case FanControlMode.Manual:
                    symbol = SymbolRegular.Options24;
                    brush = ManualAccentBrush;
                    break;
                case FanControlMode.CustomCurve:
                    symbol = SymbolRegular.DataTrending24;
                    brush = CurveAccentBrush;
                    break;
                default:
                    symbol = SymbolRegular.ShieldCheckmark24;
                    brush = OnlineAccentBrush;
                    break;
            }
        }

        /// <summary>
        /// Measures the flyout content, clamps its position to the active monitor's work area, and displays it near the cursor.
        /// </summary>
        private void ShowFlyoutAtCursor()
        {
            if (_isDisposed)
                return;

            try
            {
                _rootStack.Measure(new System.Windows.Size(FlyoutWidth, double.PositiveInfinity));
                double height = _rootStack.DesiredSize.Height > 0
                    ? _rootStack.DesiredSize.Height + 2.0
                    : FallbackFlyoutHeight;

                Point topLeft = CalculateFlyoutOrigin(Forms.Cursor.Position, height);
                _flyoutWindow.Left = topLeft.X;
                _flyoutWindow.Top = topLeft.Y;
                _flyoutWindow.Show();
                _flyoutWindow.Activate();

                IntPtr hwnd = new WindowInteropHelper(_flyoutWindow).Handle;
                if (hwnd != IntPtr.Zero)
                    SetForegroundWindow(hwnd);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper.ShowFlyoutAtCursor failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Computes the clamped DIP top-left position for the flyout on the monitor containing <paramref name="cursorPx"/>.
        /// </summary>
        private Point CalculateFlyoutOrigin(System.Drawing.Point cursorPx, double flyoutHeight)
        {
            GetDpiScaleAtPoint(cursorPx, out double scaleX, out double scaleY);
            Point cursorDip = new Point(cursorPx.X / scaleX, cursorPx.Y / scaleY);
            Rect workArea = GetWorkAreaDipsAtPoint(cursorPx, scaleX, scaleY);

            double left = cursorDip.X - (FlyoutWidth * 0.45);
            if (left + FlyoutWidth > workArea.Right - WorkAreaMargin)
                left = workArea.Right - FlyoutWidth - WorkAreaMargin;
            if (left < workArea.Left + WorkAreaMargin)
                left = workArea.Left + WorkAreaMargin;

            double top = cursorDip.Y - flyoutHeight - CursorVerticalGap;
            if (top < workArea.Top + WorkAreaMargin)
                top = Math.Min(cursorDip.Y + CursorVerticalGap, workArea.Bottom - flyoutHeight - WorkAreaMargin);
            if (top + flyoutHeight > workArea.Bottom - WorkAreaMargin)
                top = workArea.Bottom - flyoutHeight - WorkAreaMargin;

            return new Point(left, top);
        }

        /// <summary>
        /// Hides the flyout window if it is currently visible.
        /// </summary>
        private void HideFlyout()
        {
            try
            {
                if (_flyoutWindow.IsVisible)
                    _flyoutWindow.Hide();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper.HideFlyout failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Applies dark mode, rounded corners, and subtle border color via Windows 11 DWM attributes.
        /// </summary>
        private static void ApplyDwmRoundedStyle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                int darkMode = 1;
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int));

                int cornerPreference = DwmwcpRound;
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

                uint borderColor = FluentBorderColorRef;
                DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(uint));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"DWM rounded style skipped: {ex.Message}");
            }
        }

        /// <summary>
        /// Updates the status header text, icon glyph, and accent color.
        /// </summary>
        private void UpdateStatusHeader(string text, SymbolRegular symbol, Brush accentBrush)
        {
            _statusText.Text = text;
            _statusIcon.Symbol = symbol;
            _statusIcon.Foreground = accentBrush;
        }

        /// <summary>
        /// Clears active mode row highlights when unprivileged or on unsupported hardware.
        /// </summary>
        private void ClearModeHighlights()
        {
            SetRowSelected(_rowBios, false);
            SetRowSelected(_rowManual, false);
            SetRowSelected(_rowCurve, false);
        }

        /// <summary>
        /// Applies or removes semibold weight and selection background on a mode row.
        /// </summary>
        private static void SetRowSelected(FlyoutRow row, bool isSelected)
        {
            if (row == null)
                return;

            row.IsSelected = isSelected;
            row.Label.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
            ApplyRowBackground(row);
        }

        /// <summary>
        /// Restores a row's background while preserving active mouse-over hover styling.
        /// </summary>
        private static void ApplyRowBackground(FlyoutRow row)
        {
            if (row?.Container == null)
                return;

            if (row.Container.IsMouseOver)
            {
                row.Container.SetResourceReference(Border.BackgroundProperty, ResHoverFill);
                return;
            }

            if (row.IsSelected)
                row.Container.SetResourceReference(Border.BackgroundProperty, ResSelectedFill);
            else
                row.Container.Background = Brushes.Transparent;
        }

        /// <summary>
        /// Safely assigns the tray tooltip text while respecting Windows' 63-character NotifyIcon limit.
        /// </summary>
        private void SetNotifyIconText(string text)
        {
            if (_notifyIcon == null || string.IsNullOrEmpty(text))
                return;

            try
            {
                _notifyIcon.Text = text.Length <= MaxNotifyIconTextLength
                    ? text
                    : text.Substring(0, MaxNotifyIconTextLength);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper.SetNotifyIconText failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Maps a <see cref="FanControlMode"/> enum value to its user-facing display label.
        /// </summary>
        private static string GetModeDisplayName(FanControlMode mode)
        {
            switch (mode)
            {
                case FanControlMode.Manual:
                    return "Manual";
                case FanControlMode.CustomCurve:
                    return "Custom Curve";
                default:
                    return "BIOS Auto";
            }
        }

        /// <summary>
        /// Resolves the DPI scale factors for the monitor at <paramref name="cursorPx"/>,
        /// ensuring accurate positioning across mixed-DPI multi-monitor setups even before the flyout is first shown.
        /// </summary>
        private void GetDpiScaleAtPoint(System.Drawing.Point cursorPx, out double scaleX, out double scaleY)
        {
            try
            {
                var pt = new Win32Point { X = cursorPx.X, Y = cursorPx.Y };
                IntPtr hMonitor = MonitorFromPoint(pt, MonitorDefaultToNearest);
                if (hMonitor != IntPtr.Zero &&
                    GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out uint dpiX, out uint dpiY) == 0 &&
                    dpiX > 0 &&
                    dpiY > 0)
                {
                    scaleX = dpiX / StandardDpi;
                    scaleY = dpiY / StandardDpi;
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Per-monitor DPI lookup fallback: {ex.Message}");
            }

            try
            {
                PresentationSource source =
                    PresentationSource.FromVisual(_flyoutWindow) ??
                    PresentationSource.FromVisual(_owner);

                if (source?.CompositionTarget != null)
                {
                    Matrix m = source.CompositionTarget.TransformFromDevice;
                    if (m.M11 > 0 && m.M22 > 0)
                    {
                        scaleX = 1.0 / m.M11;
                        scaleY = 1.0 / m.M22;
                        return;
                    }
                }

                DpiScale dpi = VisualTreeHelper.GetDpi(_flyoutWindow ?? _owner);
                if (dpi.DpiScaleX > 0 && dpi.DpiScaleY > 0)
                {
                    scaleX = dpi.DpiScaleX;
                    scaleY = dpi.DpiScaleY;
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"VisualTree DPI fallback: {ex.Message}");
            }

            scaleX = 1.0;
            scaleY = 1.0;
        }

        /// <summary>
        /// Returns the working area (in DIPs) of the monitor containing <paramref name="cursorPx"/>.
        /// </summary>
        private static Rect GetWorkAreaDipsAtPoint(System.Drawing.Point cursorPx, double scaleX, double scaleY)
        {
            try
            {
                Rectangle screenWorkPx = Forms.Screen.FromPoint(cursorPx).WorkingArea;
                Point topLeft = new Point(screenWorkPx.Left / scaleX, screenWorkPx.Top / scaleY);
                Point bottomRight = new Point(screenWorkPx.Right / scaleX, screenWorkPx.Bottom / scaleY);

                if (bottomRight.X > topLeft.X && bottomRight.Y > topLeft.Y)
                    return new Rect(topLeft, bottomRight);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Screen work area fallback: {ex.Message}");
            }

            return SystemParameters.WorkArea;
        }

        /// <summary>
        /// Extracts the application executable icon; returns null so callers can fall back to a shared system icon.
        /// </summary>
        private static Icon TryExtractAppIcon()
        {
            try
            {
                if (ProcessHelper.TryGetCurrentProcessInfo(out string exePath, out _))
                    return Icon.ExtractAssociatedIcon(exePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to extract executable icon: {ex.Message}");
            }

            return null;
        }

        private void RunOnUiThread(Action action)
        {
            if (_isDisposed)
                return;

            if (_flyoutWindow != null && !_flyoutWindow.Dispatcher.CheckAccess())
            {
                if (!_flyoutWindow.Dispatcher.HasShutdownStarted)
                    _flyoutWindow.Dispatcher.BeginInvoke(action);
                return;
            }

            action();
        }

        /// <summary>
        /// Executes a menu callback safely so an exception in a subscriber does not crash the tray message loop.
        /// </summary>
        private static void InvokeActionSafely(Action action)
        {
            try
            {
                action?.Invoke();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper action callback failed: {ex.Message}");
            }
        }

        private void DisposeCore()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;

            try
            {
                if (_flyoutWindow != null)
                {
                    _flyoutWindow.SourceInitialized -= FlyoutWindow_SourceInitialized;
                    _flyoutWindow.Deactivated -= FlyoutWindow_Deactivated;
                    _flyoutWindow.PreviewKeyDown -= FlyoutWindow_PreviewKeyDown;
                    _flyoutWindow.Close();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper flyout cleanup failed: {ex.Message}");
            }

            try
            {
                if (_notifyIcon != null)
                {
                    _notifyIcon.MouseUp -= NotifyIcon_MouseUp;
                    _notifyIcon.DoubleClick -= NotifyIcon_DoubleClick;
                    _notifyIcon.Visible = false;
                    _notifyIcon.Icon = null;
                    _notifyIcon.Dispose();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper NotifyIcon cleanup failed: {ex.Message}");
            }

            try
            {
                _extractedIcon?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TrayIconHelper icon handle cleanup failed: {ex.Message}");
            }
        }

        #endregion

        #region Event Handlers

        private static void FlyoutWindow_SourceInitialized(object sender, EventArgs e)
        {
            if (sender is Window win)
            {
                IntPtr hwnd = new WindowInteropHelper(win).Handle;
                ApplyDwmRoundedStyle(hwnd);
            }
        }

        private void NotifyIcon_MouseUp(object sender, Forms.MouseEventArgs e)
        {
            if (_isDisposed || e.Button != Forms.MouseButtons.Right)
                return;

            ShowFlyoutAtCursor();
        }

        private void NotifyIcon_DoubleClick(object sender, EventArgs e)
        {
            if (!_isDisposed)
                InvokeActionSafely(() => ShowRequested?.Invoke());
        }

        private void FlyoutWindow_Deactivated(object sender, EventArgs e)
        {
            HideFlyout();
        }

        private void FlyoutWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideFlyout();
            }
        }

        #endregion
    }
}