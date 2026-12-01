using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Process privilege checks, UAC elevation restart, and headless End-Task watchdog launcher.
    /// </summary>
    public static class ProcessHelper
    {
        #region Constants

        private const int ErrorCancelledByUser = 1223;
        private const string RunAsVerb = "runas";
        private const string WatchdogArgumentFlag = "--watchdog";

        #endregion

        #region State

        private static int _watchdogStarted;

        #endregion

        #region Privilege & Elevation

        /// <summary>
        /// Returns true if the current process is running with Administrator privileges.
        /// </summary>
        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    if (id == null)
                        return false;

                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsRunningAsAdministrator check failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Relaunches the current executable with the Windows UAC "runas" verb.
        /// </summary>
        public static bool TryRestartAsAdministrator(out bool cancelledByUser, out string errorMessage)
        {
            cancelledByUser = false;
            errorMessage = null;

            try
            {
                if (!TryGetCurrentProcessInfo(out string exePath, out _))
                {
                    errorMessage = "Could not locate the application executable path.";
                    return false;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = true,
                    Verb = RunAsVerb
                };

                using (Process elevated = Process.Start(startInfo))
                {
                    if (elevated == null)
                    {
                        errorMessage = "The elevated process could not be started.";
                        return false;
                    }

                    return true;
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelledByUser)
            {
                // Error 1223: User clicked "No" on the Windows UAC prompt
                cancelledByUser = true;
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        #endregion

        #region Exit Watchdog

        /// <summary>
        /// Launches a hidden sibling process that waits for this PID to exit and restores
        /// HP BIOS fan defaults if the app is killed via Task Manager or crashes abruptly.
        /// </summary>
        public static void StartExitWatchdog(byte factoryCpu, byte factoryRear, byte factoryFront, byte factoryMem)
        {
            if (!IsRunningAsAdministrator())
                return;

            if (Interlocked.Exchange(ref _watchdogStarted, 1) != 0)
                return;

            try
            {
                if (!TryGetCurrentProcessInfo(out string exePath, out int pid))
                {
                    Interlocked.Exchange(ref _watchdogStarted, 0);
                    Debug.WriteLine("Could not start exit watchdog: executable path unavailable.");
                    return;
                }

                string args = $"{WatchdogArgumentFlag} {pid} {factoryCpu} {factoryRear} {factoryFront} {factoryMem}";

                using (Process watchdog = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (watchdog == null)
                    {
                        Interlocked.Exchange(ref _watchdogStarted, 0);
                        Debug.WriteLine("Could not start exit watchdog: Process.Start returned null.");
                    }
                    // Dispose managed handle immediately; child process continues running independently
                }
            }
            catch (Exception ex)
            {
                // Reset flag so a retry is possible if startup failed transiently
                Interlocked.Exchange(ref _watchdogStarted, 0);
                Debug.WriteLine($"Could not start exit watchdog: {ex.Message}");
            }
        }

        #endregion

        #region Internal Helpers

        /// <summary>
        /// Reads the current process executable path and PID in a single process handle lookup.
        /// </summary>
        private static bool TryGetCurrentProcessInfo(out string exePath, out int pid)
        {
            exePath = null;
            pid = 0;

            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    exePath = current.MainModule?.FileName;
                    pid = current.Id;
                }

                return !string.IsNullOrWhiteSpace(exePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TryGetCurrentProcessInfo failed: {ex.Message}");
                return false;
            }
        }

        #endregion
    }
}