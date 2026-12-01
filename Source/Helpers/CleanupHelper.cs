using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Removes the temporary inpoutx64 kernel service/driver and cached DLL
    /// after both the main app and watchdog have fully exited, preserving saved user profiles.
    /// </summary>
    public static class CleanupHelper
    {
        #region Constants

        private const string DriverServiceName = "inpoutx64";
        private const string DriverFileName = "inpoutx64.sys";

        private const int WatchdogExitTimeoutMs = 10000;
        private const int PostExitSettleDelayMs = 250;
        private const int ServiceStopDelayMs = 250;
        private const int CommandTimeoutMs = 5000;
        private const int DeleteRetryAttempts = 8;
        private const int DeleteRetryDelayMs = 250;

        #endregion

        #region Public Cleanup Entry Points

        /// <summary>
        /// Spawns a detached --cleanup process that waits for the current (watchdog) PID to exit.
        /// </summary>
        public static void LaunchCleanupAfterExit()
        {
            try
            {
                string exePath;
                int currentPid;
                using (Process current = Process.GetCurrentProcess())
                {
                    exePath = current.MainModule?.FileName;
                    currentPid = current.Id;
                }

                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                using (Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--cleanup {currentPid}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"LaunchCleanupAfterExit failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Waits for the watchdog process to exit, then stops/deletes inpoutx64.sys and the cached DLL.
        /// Best-effort: never throws so the hidden cleanup process exits silently.
        /// </summary>
        public static void RunCleanup(int waitForPid)
        {
            try
            {
                WaitForProcessExit(waitForPid, WatchdogExitTimeoutMs);
                Thread.Sleep(PostExitSettleDelayMs);

                // Abort cleanup if the user already launched a fresh instance of the app
                if (IsAnotherInstanceRunning())
                    return;

                if (ProcessHelper.IsRunningAsAdministrator())
                {
                    string scPath = Path.Combine(Environment.SystemDirectory, "sc.exe");

                    RunHiddenCommand(scPath, $"stop {DriverServiceName}");
                    Thread.Sleep(ServiceStopDelayMs);
                    RunHiddenCommand(scPath, $"delete {DriverServiceName}");

                    string driverPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "drivers",
                        DriverFileName);

                    TryDeleteFileWithRetry(driverPath, DeleteRetryAttempts, DeleteRetryDelayMs);
                }

                TryDeleteFileWithRetry(Variables.InpOutDllPath, DeleteRetryAttempts, DeleteRetryDelayMs);
                TryDeleteDirectoryIfEmptyWithRetry(Variables.LocalDataDirectory, DeleteRetryAttempts, DeleteRetryDelayMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RunCleanup failed: {ex.Message}");
            }
        }

        #endregion

        #region Process & Command Helpers

        /// <summary>
        /// Checks whether another instance of this executable is currently running.
        /// </summary>
        private static bool IsAnotherInstanceRunning()
        {
            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    Process[] matches = Process.GetProcessesByName(current.ProcessName);
                    try
                    {
                        foreach (Process p in matches)
                        {
                            if (p.Id != current.Id)
                                return true;
                        }
                    }
                    finally
                    {
                        foreach (Process p in matches)
                            p.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsAnotherInstanceRunning check failed: {ex.Message}");
            }

            return false;
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> for the specified process ID to exit.
        /// </summary>
        private static void WaitForProcessExit(int pid, int timeoutMs)
        {
            if (pid <= 0)
                return;

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    p.WaitForExit(timeoutMs);
                }
            }
            catch (ArgumentException)
            {
                // Watchdog already exited before lookup
            }
            catch (InvalidOperationException)
            {
                // Watchdog exited between lookup and WaitForExit
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WaitForProcessExit failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Executes a system utility hidden with no window and waits briefly for completion.
        /// </summary>
        private static void RunHiddenCommand(string fileName, string args)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    p?.WaitForExit(CommandTimeoutMs);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Command '{fileName} {args}' failed: {ex.Message}");
            }
        }

        #endregion

        #region File System Cleanup Helpers

        /// <summary>
        /// Attempts to delete a file with retries to allow OS handle/driver release.
        /// </summary>
        private static void TryDeleteFileWithRetry(string path, int attempts, int delayMs)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!File.Exists(path))
                        return;

                    File.Delete(path);
                    return;
                }
                catch (Exception ex)
                {
                    if (i == attempts - 1)
                    {
                        Debug.WriteLine($"Failed to delete file '{path}' after {attempts} attempts: {ex.Message}");
                    }
                    else
                    {
                        Thread.Sleep(delayMs);
                    }
                }
            }
        }

        /// <summary>
        /// Attempts to delete a directory only if it is completely empty (preserving saved JSON profiles).
        /// </summary>
        private static void TryDeleteDirectoryIfEmptyWithRetry(string path, int attempts, int delayMs)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    if (!Directory.Exists(path))
                        return;

                    if (Directory.EnumerateFileSystemEntries(path).Any())
                        return;

                    Directory.Delete(path, recursive: false);
                    return;
                }
                catch (Exception ex)
                {
                    if (i == attempts - 1)
                    {
                        Debug.WriteLine($"Failed to delete empty directory '{path}' after {attempts} attempts: {ex.Message}");
                    }
                    else
                    {
                        Thread.Sleep(delayMs);
                    }
                }
            }
        }

        #endregion
    }
}