using System;
using System.ComponentModel;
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

        public const string CleanupArgFlag = "--cleanup";

        private const string DriverServiceName = "inpoutx64";
        private const string DriverFileName = "inpoutx64.sys";
        private const string ServiceControlExeName = "sc.exe";
        private const string DriversSubFolderName = "drivers";

        private const int WatchdogExitTimeoutMs = 10000;
        private const int PostExitSettleDelayMs = 250;
        private const int ServiceStopDelayMs = 250;
        private const int CommandTimeoutMs = 5000;
        private const int DeleteRetryAttempts = 8;
        private const int DeleteRetryDelayMs = 250;

        #endregion

        #region Public Cleanup Entry Points

        /// <summary>
        /// Spawns a detached --cleanup process from the system directory so it does not lock
        /// the application folder while waiting for the current (watchdog) PID to exit.
        /// </summary>
        public static void LaunchCleanupAfterExit()
        {
            try
            {
                if (!TryGetCurrentProcessInfo(out string exePath, out int currentPid, out _))
                    return;

                using (Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"{CleanupArgFlag} {currentPid}",
                    WorkingDirectory = Environment.SystemDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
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
                if (waitForPid <= 0)
                    return;

                if (!WaitForProcessExit(waitForPid, WatchdogExitTimeoutMs))
                {
                    Debug.WriteLine($"RunCleanup aborted: process {waitForPid} did not exit within {WatchdogExitTimeoutMs} ms.");
                    return;
                }

                Thread.Sleep(PostExitSettleDelayMs);

                // Abort cleanup if the user already launched a fresh instance of the app
                if (IsAnotherInstanceRunning())
                    return;

                if (ProcessHelper.IsRunningAsAdministrator())
                {
                    UninstallKernelDriver();
                }

                // Re-check before removing cached binaries in case a new instance started during driver teardown
                if (IsAnotherInstanceRunning())
                    return;

                TryDeleteFileWithRetry(Variables.InpOutDllPath, DeleteRetryAttempts, DeleteRetryDelayMs);
                TryDeleteDirectoryIfEmptyWithRetry(Variables.LocalDataDirectory, DeleteRetryAttempts, DeleteRetryDelayMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RunCleanup failed: {ex.Message}");
            }
        }

        #endregion

        #region Driver & Process Helpers

        /// <summary>
        /// Stops and deletes the temporary inpoutx64 service and removes inpoutx64.sys from System32\drivers.
        /// </summary>
        private static void UninstallKernelDriver()
        {
            string systemDir = Environment.SystemDirectory;
            string scPath = Path.Combine(systemDir, ServiceControlExeName);

            RunHiddenCommand(scPath, $"stop {DriverServiceName}");
            Thread.Sleep(ServiceStopDelayMs);
            RunHiddenCommand(scPath, $"delete {DriverServiceName}");

            string driverPath = Path.Combine(systemDir, DriversSubFolderName, DriverFileName);
            TryDeleteFileWithRetry(driverPath, DeleteRetryAttempts, DeleteRetryDelayMs);
        }

        /// <summary>
        /// Reads the current process executable path, PID, and process name in a single lookup.
        /// </summary>
        private static bool TryGetCurrentProcessInfo(out string exePath, out int pid, out string processName)
        {
            exePath = null;
            pid = 0;
            processName = null;

            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    exePath = current.MainModule?.FileName;
                    pid = current.Id;
                    processName = current.ProcessName;
                }

                return !string.IsNullOrWhiteSpace(exePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TryGetCurrentProcessInfo failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Checks whether another live instance of this application is currently running.
        /// Fails safe (returns true) if process enumeration is denied or encounters an unexpected error.
        /// </summary>
        private static bool IsAnotherInstanceRunning()
        {
            if (IsSingleInstanceMutexHeldByAnotherProcess())
                return true;

            try
            {
                using (Process current = Process.GetCurrentProcess())
                {
                    Process[] matches = Process.GetProcessesByName(current.ProcessName);
                    try
                    {
                        foreach (Process p in matches)
                        {
                            if (p.Id == current.Id)
                                continue;

                            try
                            {
                                if (!p.HasExited)
                                    return true;
                            }
                            catch (Win32Exception)
                            {
                                // Access denied typically indicates an elevated instance is running
                                return true;
                            }
                            catch (InvalidOperationException)
                            {
                                // Process exited between enumeration and HasExited check
                            }
                        }
                    }
                    finally
                    {
                        foreach (Process p in matches)
                            p.Dispose();
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsAnotherInstanceRunning check failed (failing safe): {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Non-blockingly probes the single-instance mutex; returns true if already owned by another session/process.
        /// </summary>
        private static bool IsSingleInstanceMutexHeldByAnotherProcess()
        {
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(false, Variables.SingleInstanceMutexName);
                bool acquired = false;
                try
                {
                    acquired = mutex.WaitOne(0);
                    return !acquired;
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner exited abruptly; release immediately so cleanup does not hold it
                    acquired = true;
                    return false;
                }
                finally
                {
                    if (acquired)
                        mutex.ReleaseMutex();
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Held by an elevated instance with a restricted ACL
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Single-instance mutex probe failed: {ex.Message}");
                return false;
            }
            finally
            {
                mutex?.Dispose();
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> for the specified watchdog PID to exit.
        /// Guards against PID reuse by verifying the target process name matches this executable.
        /// </summary>
        private static bool WaitForProcessExit(int pid, int timeoutMs)
        {
            if (pid <= 0)
                return false;

            TryGetCurrentProcessInfo(out _, out _, out string expectedName);

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (!string.IsNullOrEmpty(expectedName) &&
                        !string.Equals(p.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
                    {
                        // Original watchdog already exited and Windows reassigned the PID
                        return true;
                    }

                    if (p.HasExited)
                        return true;

                    return p.WaitForExit(timeoutMs);
                }
            }
            catch (ArgumentException)
            {
                // Target process already exited before lookup
                return true;
            }
            catch (InvalidOperationException)
            {
                // Target process exited between lookup and WaitForExit
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WaitForProcessExit failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Executes a system utility with no window and terminates it if it exceeds <see cref="CommandTimeoutMs"/>.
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
                    CreateNoWindow = true
                }))
                {
                    if (p == null)
                        return;

                    if (!p.WaitForExit(CommandTimeoutMs))
                    {
                        try
                        {
                            if (!p.HasExited)
                                p.Kill();
                        }
                        catch (Exception killEx)
                        {
                            Debug.WriteLine($"Failed to terminate timed-out command '{fileName} {args}': {killEx.Message}");
                        }
                    }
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
        /// Attempts to delete a file with retries, clearing read-only attributes if needed.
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
                catch (FileNotFoundException)
                {
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    TryClearReadOnlyAttribute(path);
                    if (i == attempts - 1)
                    {
                        Debug.WriteLine($"Failed to delete read-only/locked file '{path}' after {attempts} attempts.");
                    }
                    else
                    {
                        Thread.Sleep(delayMs);
                    }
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

        private static void TryClearReadOnlyAttribute(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
                // Best-effort attribute clear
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
                catch (DirectoryNotFoundException)
                {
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