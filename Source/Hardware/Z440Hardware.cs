using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace HP_Z440_FanControl.Hardware
{
    /// <summary>
    /// Thread-safe hardware driver bridge for the HP Z440 NPCD379H Super I/O HWM (0x800–0x8FF).
    /// Handles inpoutx64.dll loading, cross-process EC locking, telemetry polling, PWM writes,
    /// and factory BIOS restoration.
    /// </summary>
    public static class Z440Hardware
    {
        #region Native P/Invoke Declarations

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("inpoutx64.dll", EntryPoint = "IsInpOutDriverOpen")]
        private static extern uint IsInpOutDriverOpen();

        [DllImport("inpoutx64.dll", EntryPoint = "DlPortReadPortUchar")]
        private static extern byte ReadPort(ushort port);

        [DllImport("inpoutx64.dll", EntryPoint = "DlPortWritePortUchar")]
        private static extern void WritePort(ushort port, byte val);

        #endregion

        #region Constants

        private const int EcMutexTimeoutMs = 1000;
        private const int MaxValidRpm = 12000;
        private const int MinValidTempC = 1;
        private const int MaxValidTempC = 125;

        // Host Write CTRL (0x04) bit 0: clear to unlock Page 1 writes, set to commit and release
        private const byte HostWriteUnlockMask = 0xFE;
        private const byte HostWriteCommitMask = 0x01;

        #endregion

        #region State & Synchronization

        private static readonly object InitLock = new object();
        private static readonly object LocalEcFallbackLock = new object();

        // Lazily initialized so a restricted-ACL named mutex never poisons static type initialization
        private static Mutex _ecMutex;
        private static volatile bool _ecMutexInitAttempted;

        private static bool _dllLoaded;
        private static bool _hasFactoryBackup;

        public static byte FactoryCpu { get; private set; } = Variables.DefaultFactoryCpu;
        public static byte FactoryRear { get; private set; } = Variables.DefaultFactoryRear;
        public static byte FactoryFront { get; private set; } = Variables.DefaultFactoryFront;
        public static byte FactoryMem { get; private set; } = Variables.DefaultFactoryMem;

        #endregion

        #region Initialization & System Info

        /// <summary>
        /// Reads the workstation model name via WMI (Win32_ComputerSystem) with a BIOS registry fallback.
        /// </summary>
        public static string GetMotherboardModel()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    {
                        string wmiModel = obj["Model"]?.ToString().Trim();
                        if (!string.IsNullOrEmpty(wmiModel))
                            return wmiModel;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WMI GetMotherboardModel failed: {ex.Message}");
            }

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
                {
                    object value = key?.GetValue("SystemProductName");
                    if (value != null)
                    {
                        string regModel = value.ToString().Trim();
                        if (!string.IsNullOrEmpty(regModel))
                            return regModel;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Registry GetMotherboardModel failed: {ex.Message}");
            }

            return "Unknown Workstation";
        }

        /// <summary>
        /// Returns true only when the detected workstation model identifies an HP Z440.
        /// </summary>
        public static bool IsHpZ440(string modelName = null)
        {
            string model = modelName ?? GetMotherboardModel();
            return !string.IsNullOrEmpty(model) &&
                   model.IndexOf("Z440", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Loads inpoutx64.dll once for the process lifetime and verifies the kernel driver is open.
        /// </summary>
        public static void InitializeDriver(string exactDllPath = null)
        {
            lock (InitLock)
            {
                if (!_dllLoaded)
                {
                    // LoadLibrary handle is intentionally held for the process lifetime while P/Invoke is active
                    if (GetModuleHandle("inpoutx64.dll") == IntPtr.Zero)
                    {
                        string dllPath = !string.IsNullOrWhiteSpace(exactDllPath) && File.Exists(exactDllPath)
                            ? exactDllPath
                            : ExtractEmbeddedInpOutDll();

                        IntPtr handle = LoadLibrary(dllPath);
                        if (handle == IntPtr.Zero)
                        {
                            throw new Win32Exception(
                                Marshal.GetLastWin32Error(),
                                $"Failed to load inpoutx64.dll from: {dllPath}");
                        }
                    }

                    _dllLoaded = true;
                }
            }

            if (IsInpOutDriverOpen() == 0)
                throw new InvalidOperationException("inpoutx64 kernel driver is not open. Run the app as Administrator.");
        }

        /// <summary>
        /// Locates a side-by-side inpoutx64.dll or extracts the embedded copy into LocalAppData.
        /// </summary>
        private static string ExtractEmbeddedInpOutDll()
        {
            if (File.Exists(Variables.InpOutDllPath))
                return Variables.InpOutDllPath;

            Assembly asm = Assembly.GetExecutingAssembly();
            string resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("inpoutx64.dll", StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(resourceName))
            {
                throw new FileNotFoundException(
                    "inpoutx64.dll was not found as an Embedded Resource. Set Build Action to 'Embedded Resource' on Native\\inpoutx64.dll.");
            }

            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Hpz440FanControl");
            Directory.CreateDirectory(cacheDir);

            string targetPath = Path.Combine(cacheDir, "inpoutx64.dll");

            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException($"Could not read embedded resource stream: {resourceName}");

                if (!File.Exists(targetPath) || new FileInfo(targetPath).Length != stream.Length)
                {
                    try
                    {
                        using (FileStream fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                        {
                            stream.CopyTo(fs);
                        }
                    }
                    catch (IOException) when (File.Exists(targetPath))
                    {
                        // Another instance (e.g., watchdog) already has the cached DLL loaded
                    }
                    catch (UnauthorizedAccessException) when (File.Exists(targetPath))
                    {
                        // Cached DLL is read-only or locked by another elevated process
                    }
                }
            }

            return targetPath;
        }

        #endregion

        #region Low-Level EC Mailbox & Locking

        private static ushort HwmPort(byte offset) => (ushort)(Variables.HwmBasePort + offset);

        /// <summary>
        /// Lazily creates or opens the named cross-process EC mutex, falling back to null (local lock) if blocked.
        /// </summary>
        private static Mutex GetOrCreateEcMutex()
        {
            if (_ecMutexInitAttempted)
                return _ecMutex;

            lock (InitLock)
            {
                if (!_ecMutexInitAttempted)
                {
                    try
                    {
                        _ecMutex = new Mutex(false, Variables.EcMutexName);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Named EC mutex unavailable, using local lock: {ex.Message}");
                        _ecMutex = null;
                    }
                    finally
                    {
                        _ecMutexInitAttempted = true;
                    }
                }
            }

            return _ecMutex;
        }

        /// <summary>
        /// Void convenience overload for <see cref="ExecuteLocked{T}"/>.
        /// </summary>
        private static void ExecuteLocked(Action action)
        {
            ExecuteLocked(() =>
            {
                action();
                return true;
            });
        }

        /// <summary>
        /// Serializes all NPCD379H HWM port access across processes and guarantees Page 0 is restored before exit.
        /// </summary>
        private static T ExecuteLocked<T>(Func<T> action)
        {
            Mutex mutex = GetOrCreateEcMutex();
            if (mutex == null)
            {
                lock (LocalEcFallbackLock)
                {
                    try
                    {
                        return action();
                    }
                    finally
                    {
                        SafeResetHwmPage();
                    }
                }
            }

            bool held = false;
            try
            {
                try
                {
                    held = mutex.WaitOne(EcMutexTimeoutMs);
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner exited abruptly; ownership is now safely ours
                    held = true;
                }

                if (!held)
                    throw new TimeoutException($"Timed out acquiring {Variables.EcMutexName}.");

                try
                {
                    return action();
                }
                finally
                {
                    SafeResetHwmPage();
                }
            }
            finally
            {
                if (held)
                    mutex.ReleaseMutex();
            }
        }

        private static void SafeResetHwmPage()
        {
            try
            {
                WritePort(Variables.HwmPagePort, 0);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to reset HWM page to 0: {ex.Message}");
            }
        }

        /// <summary>
        /// Executes Page 1 PWM/coupling writes inside a guaranteed Host Write CTRL (0x04) unlock/commit bracket.
        /// </summary>
        private static void ExecuteHostWriteCommitUnlocked(Action page1Writes)
        {
            ushort hostCtrlPort = HwmPort(Variables.RegHostWriteCtrl);

            WritePort(Variables.HwmPagePort, 0);
            byte ctrl = ReadPort(hostCtrlPort);

            // Clear bit 0 to unlock Page 1 host writes
            WritePort(hostCtrlPort, (byte)(ctrl & HostWriteUnlockMask));
            try
            {
                WritePort(Variables.HwmPagePort, 1);
                page1Writes();
            }
            finally
            {
                // Always restore Page 0 and set bit 0 to commit writes and release the host write lock
                WritePort(Variables.HwmPagePort, 0);
                WritePort(hostCtrlPort, (byte)(ctrl | HostWriteCommitMask));
            }
        }

        /// <summary>
        /// Selects an HWM register page (0–15) and reads a single byte, retrying once on 0xFF bus turnaround glitches.
        /// </summary>
        private static byte RawRead(byte page, byte offset)
        {
            WritePort(Variables.HwmPagePort, (byte)(page & 0x0F));
            ushort port = HwmPort(offset);
            byte value = ReadPort(port);

            if (value == 0xFF)
                value = ReadPort(port);

            return value;
        }

        #endregion

        #region Sensor & Value Sanitization

        /// <summary>
        /// Reads a 16-bit little-endian tachometer register pair from Page 0 and filters out-of-range spikes.
        /// </summary>
        private static int ReadWordRpm(byte loOffset)
        {
            try
            {
                int lo = RawRead(0, loOffset);
                int hi = RawRead(0, (byte)(loOffset + 1));
                int rpm = lo | (hi << 8);
                return (rpm <= 0 || rpm >= 0xFFFF || rpm > MaxValidRpm) ? 0 : rpm;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ReadWordRpm(0x{loOffset:X2}) failed: {ex.Message}");
                return 0;
            }
        }

        private static int SanitizeTempC(byte rawTemp) =>
            (rawTemp >= MinValidTempC && rawTemp <= MaxValidTempC) ? rawTemp : 0;

        private static byte SanitizeFactoryPwm(byte value, byte fallback) =>
            (value > 0 && value < 0xFF) ? value : fallback;

        private static void ValidatePwmRegister(byte page1Offset)
        {
            switch (page1Offset)
            {
                case Variables.RegPwmCpu:
                case Variables.RegPwmRear:
                case Variables.RegPwmFront:
                case Variables.RegPwmMem:
                    return;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(page1Offset),
                        $"Register 0x{page1Offset:X2} is not a valid HP Z440 PWM channel.");
            }
        }

        #endregion

        #region Public Hardware Operations

        /// <summary>
        /// Polls temperatures, 5 fan tachometers, 4 PWM registers, and the Rear coupling mask in one atomic lock.
        /// Captures factory BIOS idle floors on the first valid read while BIOS coupling is active.
        /// </summary>
        public static Z440Telemetry PollAll()
        {
            InitializeDriver();

            return ExecuteLocked(() =>
            {
                var snap = new Z440Telemetry
                {
                    CpuTempC = SanitizeTempC(RawRead(0, Variables.RegTempCpu)),
                    AmbientTempC = SanitizeTempC(RawRead(0, Variables.RegTempAmbient)),

                    RpmMem1 = ReadWordRpm(Variables.RegTachMem1),
                    RpmMem2 = ReadWordRpm(Variables.RegTachMem2),
                    RpmRear = ReadWordRpm(Variables.RegTachRear),
                    RpmCpu = ReadWordRpm(Variables.RegTachCpu),
                    RpmFront = ReadWordRpm(Variables.RegTachFront),

                    PwmFront = RawRead(1, Variables.RegPwmFront),
                    PwmMem = RawRead(1, Variables.RegPwmMem),
                    PwmRear = RawRead(1, Variables.RegPwmRear),
                    PwmCpu = RawRead(1, Variables.RegPwmCpu),
                    RearCoupleMask = RawRead(1, Variables.RegRearCoupleMask)
                };

                if (!_hasFactoryBackup)
                {
                    bool isBiosControlled = (snap.RearCoupleMask & Variables.RearCoupleBios) == Variables.RearCoupleBios;
                    bool hasValidPrimary = (snap.PwmCpu > 0 && snap.PwmCpu < 0xFF) ||
                                           (snap.PwmRear > 0 && snap.PwmRear < 0xFF);

                    if (isBiosControlled && hasValidPrimary)
                    {
                        FactoryCpu = SanitizeFactoryPwm(snap.PwmCpu, Variables.DefaultFactoryCpu);
                        FactoryRear = SanitizeFactoryPwm(snap.PwmRear, Variables.DefaultFactoryRear);
                        FactoryFront = SanitizeFactoryPwm(snap.PwmFront, Variables.DefaultFactoryFront);
                        FactoryMem = SanitizeFactoryPwm(snap.PwmMem, Variables.DefaultFactoryMem);
                        _hasFactoryBackup = true;
                    }
                }

                return snap;
            });
        }

        /// <summary>
        /// Unlinks Rear cross-channel coupling and writes a single Z440 PWM channel without modifying the others.
        /// Propagates driver/mutex errors so the UI can report write failures.
        /// </summary>
        public static void SetSinglePwm(byte page1Offset, byte duty)
        {
            ValidatePwmRegister(page1Offset);
            InitializeDriver();

            byte safeDuty = Math.Max(Variables.MinSafePwmByte, duty);

            ExecuteLocked(() =>
            {
                ExecuteHostWriteCommitUnlocked(() =>
                {
                    WritePort(HwmPort(Variables.RegRearCoupleMask), Variables.RearCoupleUnlinked);
                    WritePort(HwmPort(page1Offset), safeDuty);
                });

                if (RawRead(1, page1Offset) == 0xFF)
                    throw new IOException($"PWM channel 0x{page1Offset:X2} did not respond (readback 0xFF).");
            });
        }

        /// <summary>
        /// Unlinks Rear cross-channel coupling and writes all four Z440 PWM channels atomically.
        /// Propagates driver/mutex errors so the UI can report write failures.
        /// </summary>
        public static void ApplyAllPwms(byte cpu, byte rear, byte front, byte mem)
        {
            InitializeDriver();

            byte c = Math.Max(Variables.MinSafePwmByte, cpu);
            byte r = Math.Max(Variables.MinSafePwmByte, rear);
            byte f = Math.Max(Variables.MinSafePwmByte, front);
            byte m = Math.Max(Variables.MinSafePwmByte, mem);

            ExecuteLocked(() =>
            {
                ExecuteHostWriteCommitUnlocked(() =>
                {
                    WritePort(HwmPort(Variables.RegRearCoupleMask), Variables.RearCoupleUnlinked);
                    WritePort(HwmPort(Variables.RegPwmCpu), c);
                    WritePort(HwmPort(Variables.RegPwmRear), r);
                    WritePort(HwmPort(Variables.RegPwmFront), f);
                    WritePort(HwmPort(Variables.RegPwmMem), m);
                });

                if (RawRead(1, Variables.RegPwmCpu) == 0xFF ||
                    RawRead(1, Variables.RegPwmRear) == 0xFF ||
                    RawRead(1, Variables.RegPwmFront) == 0xFF ||
                    RawRead(1, Variables.RegPwmMem) == 0xFF)
                {
                    throw new IOException("One or more PWM channels did not respond (readback 0xFF).");
                }
            });
        }

        /// <summary>
        /// Returns true if HP BIOS coupling (0xA9 == 0x03) is currently active.
        /// </summary>
        public static bool IsBiosCouplingActive()
        {
            try
            {
                InitializeDriver();
                return ExecuteLocked(() =>
                    (RawRead(1, Variables.RegRearCoupleMask) & Variables.RearCoupleBios) == Variables.RearCoupleBios);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsBiosCouplingActive failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Restores the captured Z440 factory BIOS coupling mask (0x03) and idle floor values.
        /// </summary>
        public static void RestoreBiosDefaults() =>
            RestoreBiosDefaults(FactoryCpu, FactoryRear, FactoryFront, FactoryMem);

        /// <summary>
        /// Best-effort restoration of specific factory BIOS PWM floor bytes and coupling mask (0x03).
        /// Used by normal exit, crash handlers, and the background End-Task watchdog.
        /// </summary>
        public static void RestoreBiosDefaults(byte cpu, byte rear, byte front, byte mem)
        {
            try
            {
                InitializeDriver();

                byte safeCpu = SanitizeFactoryPwm(cpu, Variables.DefaultFactoryCpu);
                byte safeRear = SanitizeFactoryPwm(rear, Variables.DefaultFactoryRear);
                byte safeFront = SanitizeFactoryPwm(front, Variables.DefaultFactoryFront);
                byte safeMem = SanitizeFactoryPwm(mem, Variables.DefaultFactoryMem);

                ExecuteLocked(() =>
                {
                    ExecuteHostWriteCommitUnlocked(() =>
                    {
                        WritePort(HwmPort(Variables.RegRearCoupleMask), Variables.RearCoupleBios);
                        WritePort(HwmPort(Variables.RegPwmCpu), safeCpu);
                        WritePort(HwmPort(Variables.RegPwmRear), safeRear);
                        WritePort(HwmPort(Variables.RegPwmFront), safeFront);
                        WritePort(HwmPort(Variables.RegPwmMem), safeMem);
                    });
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"RestoreBiosDefaults failed: {ex.Message}");
            }
        }

        #endregion
    }
}