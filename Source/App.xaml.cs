using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    /// <summary>
    /// Application entry point, global crash/shutdown safety nets, headless End-Task watchdog,
    /// and post-exit driver/cache cleanup runner.
    /// </summary>
    public partial class App : Application
    {
        #region Constants

        /// <summary>CLI flag launching post-exit driver and LocalAppData cleanup mode.</summary>
        private const string CleanupArgFlag = "--cleanup";

        /// <summary>CLI flag launching the headless parent-process supervisor watchdog.</summary>
        private const string WatchdogArgFlag = "--watchdog";

        /// <summary>Expected argument count for cleanup mode (--cleanup &lt;waitPid&gt;).</summary>
        private const int CleanupArgCount = 2;

        /// <summary>Expected argument count for watchdog mode (--watchdog &lt;pid&gt; &lt;cpu&gt; &lt;rear&gt; &lt;front&gt; &lt;mem&gt;).</summary>
        private const int WatchdogArgCount = 6;

        /// <summary>Maximum wait time (ms) to acquire the single-instance mutex during UAC elevation handoff.</summary>
        private const int SingleInstanceWaitTimeoutMs = 2000;

        #endregion

        #region State

        private static readonly object InstanceLock = new object();

        // Atomic 0/1 flag guaranteeing BIOS defaults are restored at most once across all exit/crash paths
        private static int _restoredOnExit;

        private static Mutex _instanceMutex;
        private static bool _ownsInstanceMutex;

        // Prevents OnExit() from touching Z440Hardware in --watchdog, --cleanup, or duplicate instances
        private bool _isHelperProcess;

        #endregion

        #region Lifecycle Overrides

        /// <summary>
        /// Routes headless helper invocations (--cleanup / --watchdog) or launches the main UI
        /// with global crash and session-ending safety handlers attached.
        /// </summary>
        protected override async void OnStartup(StartupEventArgs e)
        {
            string[] args = e?.Args ?? Array.Empty<string>();

            // Post-watchdog cleanup mode: never loads inpoutx64.dll, removes inpoutx64.sys + LocalAppData cache
            if (IsCleanupInvocation(args, out int waitPid))
            {
                RunHelperAndShutdown(() => CleanupHelper.RunCleanup(waitPid));
                return;
            }

            // Headless watchdog mode: waits for parent PID to exit (including Task Manager End Task)
            if (IsWatchdogInvocation(args))
            {
                RunHelperAndShutdown(() => RunWatchdog(args));
                return;
            }

            // Single-instance guard: block duplicate UI launches before touching hardware or BIOS hooks
            if (!AcquireSingleInstanceLock())
            {
                await RunAsyncHelperAndShutdown(ShowAlreadyRunningDialogAsync);
                return;
            }

            base.OnStartup(e);

            // Global crash, process-exit, and Windows logoff/shutdown safety nets
            DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            AppDomain.CurrentDomain.ProcessExit += CurrentDomain_ProcessExit;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
            SessionEnding += App_SessionEnding;

            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
        }

        /// <summary>
        /// Ensures HP BIOS defaults are restored and detaches global handlers when the UI process exits.
        /// </summary>
        protected override void OnExit(ExitEventArgs e)
        {
            if (!_isHelperProcess)
            {
                TryRestoreBiosOnce();

                // Unsubscribe static/application handlers cleanly
                DispatcherUnhandledException -= App_DispatcherUnhandledException;
                AppDomain.CurrentDomain.UnhandledException -= CurrentDomain_UnhandledException;
                AppDomain.CurrentDomain.ProcessExit -= CurrentDomain_ProcessExit;
                TaskScheduler.UnobservedTaskException -= TaskScheduler_UnobservedTaskException;
                SessionEnding -= App_SessionEnding;
            }

            ReleaseSingleInstanceLock();
            base.OnExit(e);
        }

        /// <summary>
        /// Determines whether the application was launched in post-exit cleanup mode with a valid parent PID.
        /// </summary>
        private static bool IsCleanupInvocation(string[] args, out int waitPid)
        {
            waitPid = 0;
            return args.Length == CleanupArgCount &&
                   string.Equals(args[0], CleanupArgFlag, StringComparison.OrdinalIgnoreCase) &&
                   int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out waitPid) &&
                   waitPid > 0;
        }

        /// <summary>
        /// Determines whether the application was launched in headless watchdog mode.
        /// </summary>
        private static bool IsWatchdogInvocation(string[] args)
        {
            return args.Length == WatchdogArgCount &&
                   string.Equals(args[0], WatchdogArgFlag, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Executes a synchronous helper routine without initializing the main window, then terminates cleanly.
        /// </summary>
        private void RunHelperAndShutdown(Action helperAction)
        {
            _isHelperProcess = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                helperAction();
            }
            finally
            {
                Shutdown(0);
            }
        }

        /// <summary>
        /// Executes an asynchronous helper routine without initializing the main window, then terminates cleanly.
        /// </summary>
        private async Task RunAsyncHelperAndShutdown(Func<Task> helperAction)
        {
            _isHelperProcess = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                await helperAction();
            }
            finally
            {
                Shutdown(0);
            }
        }

        #endregion

        #region Single-Instance Guard

        /// <summary>
        /// Acquires the single-instance UI lock, waiting briefly for UAC elevation handoffs
        /// and treating access-denied (Admin-owned mutex) as already running.
        /// </summary>
        private static bool AcquireSingleInstanceLock()
        {
            lock (InstanceLock)
            {
                if (_instanceMutex != null)
                    return _ownsInstanceMutex;

                try
                {
                    var mutex = new Mutex(false, Variables.SingleInstanceMutexName);
                    bool owns;

                    try
                    {
                        owns = mutex.WaitOne(SingleInstanceWaitTimeoutMs);
                    }
                    catch (AbandonedMutexException)
                    {
                        // Previous instance terminated abruptly (e.g., End Task); ownership is now ours
                        owns = true;
                    }

                    if (!owns)
                    {
                        mutex.Dispose();
                        return false;
                    }

                    _instanceMutex = mutex;
                    _ownsInstanceMutex = true;
                    return true;
                }
                catch (UnauthorizedAccessException)
                {
                    // An elevated (Administrator) instance already holds the lock
                    return false;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Single-instance mutex check failed: {ex.Message}");
                    return true;
                }
            }
        }

        /// <summary>
        /// Releases and disposes the single-instance mutex if owned by this process.
        /// </summary>
        public static void ReleaseSingleInstanceLock()
        {
            Mutex mutex;
            bool owns;

            lock (InstanceLock)
            {
                mutex = _instanceMutex;
                owns = _ownsInstanceMutex;
                _instanceMutex = null;
                _ownsInstanceMutex = false;
            }

            if (mutex == null)
                return;

            try
            {
                if (owns)
                {
                    mutex.ReleaseMutex();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ReleaseSingleInstanceLock failed: {ex.Message}");
            }
            finally
            {
                mutex.Dispose();
            }
        }

        /// <summary>
        /// Displays the single-button Fluent dark informational dialog when another instance is already open.
        /// </summary>
        private static async Task ShowAlreadyRunningDialogAsync()
        {
            const string title = "Application Already Open";
            const string message = "HP Z440 Fan Control is already running.\n\nCheck the taskbar or the system tray icon.";

            try
            {
                ApplicationThemeManager.Apply(ApplicationTheme.Dark);

                var infoBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246));
                infoBrush.Freeze();

                var okBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                okBrush.Freeze();

                var contentPanel = new Grid { Margin = new Thickness(0, 10, 0, 10) };
                contentPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                contentPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var symbolIcon = new SymbolIcon
                {
                    Symbol = SymbolRegular.Info24,
                    FontSize = 36,
                    Foreground = infoBrush,
                    Margin = new Thickness(0, 0, 15, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(symbolIcon, 0);

                var textBlock = new Wpf.Ui.Controls.TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 14
                };
                Grid.SetColumn(textBlock, 1);

                contentPanel.Children.Add(symbolIcon);
                contentPanel.Children.Add(textBlock);

                var msgBox = new Wpf.Ui.Controls.MessageBox
                {
                    Title = title,
                    Content = contentPanel,
                    Width = 480,
                    SizeToContent = SizeToContent.Height,
                    ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    CloseButtonText = "OK",
                    CloseButtonAppearance = ControlAppearance.Secondary,
                    CloseButtonIcon = new SymbolIcon
                    {
                        Symbol = SymbolRegular.Checkmark24,
                        Foreground = okBrush
                    }
                };

                RoutedEventHandler loadedHandler = null;
                loadedHandler = (s, e) =>
                {
                    msgBox.Loaded -= loadedHandler;
                    msgBox.MinHeight = msgBox.ActualHeight;
                    msgBox.MaxHeight = msgBox.ActualHeight;
                    msgBox.MinWidth = msgBox.ActualWidth;
                    msgBox.MaxWidth = msgBox.ActualWidth;
                };
                msgBox.Loaded += loadedHandler;

                await msgBox.ShowDialogAsync();
            }
            catch
            {
                System.Windows.MessageBox.Show(
                    message,
                    title,
                    System.Windows.MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        #endregion

        #region Watchdog Mode

        /// <summary>
        /// Monitors the parent process, restores HP BIOS fan coupling if the parent terminated abnormally,
        /// and launches a detached --cleanup process to remove inpoutx64.sys and LocalAppData cache after exit.
        /// Expected args: --watchdog &lt;parentPid&gt; &lt;factoryCpu&gt; &lt;factoryRear&gt; &lt;factoryFront&gt; &lt;factoryMem&gt;
        /// </summary>
        private static void RunWatchdog(string[] args)
        {
            bool shouldLaunchCleanup = false;

            try
            {
                if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parentPid) || parentPid <= 0) return;
                if (!byte.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out byte fCpu)) return;
                if (!byte.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out byte fRear)) return;
                if (!byte.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out byte fFront)) return;
                if (!byte.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out byte fMem)) return;

                shouldLaunchCleanup = true;

                try
                {
                    using (Process parent = Process.GetProcessById(parentPid))
                    {
                        parent.WaitForExit();
                    }
                }
                catch (ArgumentException)
                {
                    // Parent already exited before watchdog attached
                }
                catch (InvalidOperationException)
                {
                    // Parent exited between GetProcessById and WaitForExit
                }
                catch (Win32Exception ex)
                {
                    Debug.WriteLine($"Watchdog could not wait on parent PID {parentPid}: {ex.Message}");
                }

                if (!ProcessHelper.IsRunningAsAdministrator() || !Z440Hardware.IsHpZ440())
                    return;

                // Only write to EC if parent died before restoring BIOS (0xA9 still unlinked)
                if (!Z440Hardware.IsBiosCouplingActive())
                {
                    Z440Hardware.RestoreBiosDefaults(fCpu, fRear, fFront, fMem);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Watchdog error: {ex.Message}");
            }
            finally
            {
                // Spawn detached cleanup process; it waits for this watchdog PID to exit so all handles are released
                if (shouldLaunchCleanup && ProcessHelper.IsRunningAsAdministrator())
                {
                    CleanupHelper.LaunchCleanupAfterExit();
                }
            }
        }

        #endregion

        #region Safety Restoration & Global Exception Handlers

        /// <summary>
        /// Thread-safely restores HP Z440 factory BIOS fan defaults once per process lifetime.
        /// </summary>
        public static void TryRestoreBiosOnce()
        {
            if (Interlocked.Exchange(ref _restoredOnExit, 1) != 0)
                return;

            try
            {
                if (!ProcessHelper.IsRunningAsAdministrator() || !Z440Hardware.IsHpZ440())
                    return;

                Z440Hardware.RestoreBiosDefaults();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Mandatory BIOS restore failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Restores BIOS fan defaults when Windows logs off or shuts down.
        /// </summary>
        private void App_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            TryRestoreBiosOnce();
        }

        /// <summary>
        /// Restores BIOS fan defaults if the process exits directly (e.g., via Environment.Exit).
        /// </summary>
        private void CurrentDomain_ProcessExit(object sender, EventArgs e)
        {
            TryRestoreBiosOnce();
        }

        /// <summary>
        /// Restores BIOS fan defaults if an unhandled exception crashes the WPF UI dispatcher.
        /// </summary>
        private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Debug.WriteLine($"Unhandled UI exception: {e.Exception}");
            TryRestoreBiosOnce();
        }

        /// <summary>
        /// Restores BIOS fan defaults when a fatal AppDomain exception terminates the process.
        /// </summary>
        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            Debug.WriteLine($"Unhandled domain exception (Terminating={e.IsTerminating}): {e.ExceptionObject}");
            if (e.IsTerminating)
            {
                TryRestoreBiosOnce();
            }
        }

        /// <summary>
        /// Logs and marks unobserved background task exceptions so they do not disrupt active fan control.
        /// </summary>
        private void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            Debug.WriteLine($"Unobserved task exception: {e.Exception}");
            e.SetObserved();
        }

        #endregion
    }
}