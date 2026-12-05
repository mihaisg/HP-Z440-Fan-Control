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
using System.Security.Cryptography;
using System.Threading;

namespace HP_Z440_FanControl.Hardware
{
    /// <summary>
    /// Thread-safe hardware driver bridge for the HP Z440 NPCD379H Super I/O HWM (0x0800–0x08FF).
    /// Handles workstation model detection, inpoutx64.dll verification/loading, cross-process EC locking,
    /// tear-free telemetry polling, atomic Page 1 PWM writes, and safe factory BIOS restoration.
    /// </summary>
    public static class Z440Hardware
    {
        #region Native P/Invoke Declarations

        private const string InpOutModuleName = "inpoutx64.dll";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport(InpOutModuleName, EntryPoint = "IsInpOutDriverOpen")]
        private static extern uint IsInpOutDriverOpen();

        [DllImport(InpOutModuleName, EntryPoint = "DlPortReadPortUchar")]
        private static extern byte ReadPort(ushort port);

        [DllImport(InpOutModuleName, EntryPoint = "DlPortWritePortUchar")]
        private static extern void WritePort(ushort port, byte val);

        #endregion

        #region Constants

        private const int EcMutexTimeoutMs = 1000;
        private const int MaxValidRpm = 12000;
        private const int MinValidTempC = 1;
        private const int MaxValidTempC = 125;

        // Host Write CTRL (Page 0, 0x04) bit 0: clear to unlock Page 1 writes, set to commit and lock
        private const byte HostWriteUnlockMask = 0xFE;
        private const byte HostWriteCommitMask = 0x01;

        private const string BiosRegistryKeyPath = @"HARDWARE\DESCRIPTION\System\BIOS";
        private const string BiosProductValueName = "SystemProductName";
        private const string UnknownModelFallback = "Unknown Workstation";

        #endregion

        #region State & Synchronization

        private static readonly object InitLock = new object();
        private static readonly object ModelLock = new object();
        private static readonly object LocalEcFallbackLock = new object();

        // Lazily initialized so a restricted-ACL named mutex never poisons static type initialization
        private static Mutex _ecMutex;
        private static volatile bool _ecMutexInitAttempted;

        private static bool _dllLoaded;
        private static volatile bool _driverInitialized;
        private static volatile bool _hasFactoryBackup;
        private static volatile string _cachedMotherboardModel;

        private static volatile byte _factoryCpu = Variables.DefaultFactoryCpu;
        private static volatile byte _factoryRear = Variables.DefaultFactoryRear;
        private static volatile byte _factoryFront = Variables.DefaultFactoryFront;
        private static volatile byte _factoryMem = Variables.DefaultFactoryMem;

        /// <summary>True once inpoutx64.dll has been loaded and its kernel driver verified open in this process.</summary>
        public static bool IsDriverInitialized => _driverInitialized;

        /// <summary>Boot-captured (or safe fallback) HP BIOS idle PWM byte for the CPU cooler channel.</summary>
        public static byte FactoryCpu => _factoryCpu;

        /// <summary>Boot-captured (or safe fallback) HP BIOS idle PWM byte for the Rear exhaust channel.</summary>
        public static byte FactoryRear => _factoryRear;

        /// <summary>Boot-captured (or safe fallback) HP BIOS idle PWM byte for the Front chassis channel.</summary>
        public static byte FactoryFront => _factoryFront;

        /// <summary>Boot-captured (or safe fallback) HP BIOS idle PWM byte for the shared Memory channel.</summary>
        public static byte FactoryMem => _factoryMem;

        #endregion

        #region Workstation Identification

        /// <summary>
        /// Reads and caches the workstation model name from the SMBIOS Registry (fast, shutdown-safe)
        /// with a WMI (Win32_ComputerSystem) fallback.
        /// </summary>
        public static string GetMotherboardModel()
        {
            string cached = _cachedMotherboardModel;
            if (!string.IsNullOrEmpty(cached))
                return cached;

            lock (ModelLock)
            {
                if (!string.IsNullOrEmpty(_cachedMotherboardModel))
                    return _cachedMotherboardModel;

                string resolved = TryReadRegistryModel();
                if (IsMissingOrGenericModel(resolved))
                {
                    string wmiModel = TryReadWmiModel();
                    if (!string.IsNullOrEmpty(wmiModel))
                        resolved = wmiModel;
                }

                if (string.IsNullOrWhiteSpace(resolved))
                    resolved = UnknownModelFallback;

                _cachedMotherboardModel = resolved;
                return resolved;
            }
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

        private static string TryReadRegistryModel()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(BiosRegistryKeyPath))
                {
                    string regModel = key?.GetValue(BiosProductValueName)?.ToString().Trim();
                    if (!string.IsNullOrEmpty(regModel))
                        return regModel;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Registry GetMotherboardModel failed: {ex.Message}");
            }

            return null;
        }

        private static string TryReadWmiModel()
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    {
                        using (obj)
                        {
                            string wmiModel = obj["Model"]?.ToString().Trim();
                            if (!string.IsNullOrEmpty(wmiModel))
                                return wmiModel;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WMI GetMotherboardModel failed: {ex.Message}");
            }

            return null;
        }

        private static bool IsMissingOrGenericModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model))
                return true;

            return string.Equals(model, "System Product Name", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(model, "To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(model, "Default string", StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region Driver Initialization

        /// <summary>
        /// Verifies a 64-bit process, extracts/validates embedded inpoutx64.dll once per process lifetime,
        /// and confirms the kernel driver handle is open.
        /// </summary>
        private static void EnsureDriverInitialized()
        {
            if (!Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("HP Z440 hardware driver requires a 64-bit (x64) process.");

            lock (InitLock)
            {
                if (!_dllLoaded)
                {
                    // LoadLibrary handle is intentionally held for the process lifetime while P/Invoke is active
                    if (GetModuleHandle(InpOutModuleName) == IntPtr.Zero)
                    {
                        string dllPath = ExtractEmbeddedInpOutDll();
                        IntPtr handle = LoadLibrary(dllPath);
                        if (handle == IntPtr.Zero)
                        {
                            throw new Win32Exception(
                                Marshal.GetLastWin32Error(),
                                $"Failed to load {InpOutModuleName} from: {dllPath}");
                        }
                    }

                    _dllLoaded = true;
                }
            }

            if (IsInpOutDriverOpen() == 0)
                throw new InvalidOperationException("inpoutx64 kernel driver is not open. Run the app as Administrator.");

            _driverInitialized = true;
        }

        /// <summary>
        /// Extracts the embedded inpoutx64.dll into LocalAppData and verifies its SHA-256 hash before loading.
        /// </summary>
        private static string ExtractEmbeddedInpOutDll()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(InpOutModuleName, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(resourceName))
            {
                throw new FileNotFoundException(
                    "inpoutx64.dll was not found as an Embedded Resource. Set Build Action to 'Embedded Resource' on Native\\inpoutx64.dll.");
            }

            byte[] embeddedBytes;
            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException($"Could not read embedded resource stream: {resourceName}");

                using (var ms = new MemoryStream())
                {
                    stream.CopyTo(ms);
                    embeddedBytes = ms.ToArray();
                }
            }

            byte[] expectedHash = ComputeSha256(embeddedBytes);

            string targetPath = Variables.InpOutDllPath;
            string targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
                Directory.CreateDirectory(targetDir);

            bool hashMatches = File.Exists(targetPath) && FileMatchesSha256(targetPath, expectedHash);
            if (!hashMatches)
            {
                try
                {
                    File.WriteAllBytes(targetPath, embeddedBytes);
                }
                catch (IOException) when (File.Exists(targetPath))
                {
                    // Another instance (e.g., watchdog) may have the file locked; re-verify below
                }
                catch (UnauthorizedAccessException) when (File.Exists(targetPath))
                {
                    // Cached DLL may be read-only or locked by an elevated instance; re-verify below
                }

                if (!FileMatchesSha256(targetPath, expectedHash))
                {
                    throw new IOException(
                        $"Cached inpoutx64.dll at '{targetPath}' failed SHA-256 verification and could not be replaced.");
                }
            }

            return targetPath;
        }

        private static byte[] ComputeSha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
                return sha.ComputeHash(data);
        }

        private static bool FileMatchesSha256(string path, byte[] expectedHash)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] actualHash = sha.ComputeHash(fs);
                    return actualHash.Length == expectedHash.Length && actualHash.SequenceEqual(expectedHash);
                }
            }
            catch
            {
                return false;
            }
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

        private static void SelectPage(byte page) =>
            WritePort(Variables.HwmPagePort, (byte)(page & 0x0F));

        private static void SafeResetHwmPage()
        {
            try
            {
                SelectPage(0);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to reset HWM page to 0: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads a single byte from the currently selected HWM page, retrying once on 0xFF bus turnaround glitches.
        /// </summary>
        private static byte ReadCurrentPageByte(byte offset)
        {
            ushort port = HwmPort(offset);
            byte value = ReadPort(port);

            if (value == Variables.InvalidBusReadByte)
                value = ReadPort(port);

            return value;
        }

        /// <summary>
        /// Selects an HWM register page (0–15) and reads a single byte with turnaround retry.
        /// </summary>
        private static byte RawRead(byte page, byte offset)
        {
            SelectPage(page);
            return ReadCurrentPageByte(offset);
        }

        /// <summary>
        /// Executes Page 1 PWM/coupling writes inside a guaranteed Host Write CTRL (0x04) unlock/commit bracket.
        /// Aborts before touching hardware if register 0x04 returns an invalid 0xFF bus read.
        /// </summary>
        private static void ExecuteHostWriteCommitUnlocked(Action page1Writes)
        {
            ushort hostCtrlPort = HwmPort(Variables.RegHostWriteCtrl);

            SelectPage(0);
            byte ctrl = ReadCurrentPageByte(Variables.RegHostWriteCtrl);
            if (ctrl == Variables.InvalidBusReadByte)
            {
                throw new IOException(
                    "NPCD379H Host Write Control register (0x04) returned invalid bus read (0xFF); aborting Page 1 write.");
            }

            // Clear bit 0 to unlock Page 1 host writes
            WritePort(hostCtrlPort, (byte)(ctrl & HostWriteUnlockMask));
            try
            {
                SelectPage(1);
                page1Writes();
            }
            finally
            {
                // Always restore Page 0 and set bit 0 to commit writes and release the host write lock
                SelectPage(0);
                WritePort(hostCtrlPort, (byte)(ctrl | HostWriteCommitMask));
            }
        }

        #endregion

        #region Sensor & Value Sanitization

        /// <summary>
        /// Returns true when the Page 1 Rear coupling register byte (0xA9) has HP BIOS coupling (0x03) active.
        /// </summary>
        public static bool IsBiosCoupledMask(byte rearCoupleMask) =>
            rearCoupleMask != Variables.InvalidBusReadByte &&
            (rearCoupleMask & Variables.RearCoupleBios) == Variables.RearCoupleBios;

        /// <summary>
        /// Reads a 16-bit little-endian tachometer register pair from the active Page 0 window,
        /// guarding against high-byte rollover spikes (hi1 != hi2) and out-of-range readings.
        /// </summary>
        private static int ReadWordRpmOnPage0(byte loOffset)
        {
            try
            {
                byte hiOffset = (byte)(loOffset + 1);
                byte hi1 = ReadCurrentPageByte(hiOffset);
                byte lo = ReadCurrentPageByte(loOffset);
                byte hi2 = ReadCurrentPageByte(hiOffset);

                // If the high byte rolled over mid-read, re-latch the low byte to match hi2
                if (hi1 != hi2)
                    lo = ReadCurrentPageByte(loOffset);

                int rpm = lo | (hi2 << 8);
                return (rpm <= 0 || rpm >= 0xFFFF || rpm > MaxValidRpm) ? 0 : rpm;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ReadWordRpmOnPage0(0x{loOffset:X2}) failed: {ex.Message}");
                return 0;
            }
        }

        private static int SanitizeTempC(byte rawTemp) =>
            (rawTemp >= MinValidTempC && rawTemp <= MaxValidTempC) ? rawTemp : 0;

        /// <summary>
        /// Validates a factory BIOS PWM byte against [MinSafePwmByte, MaxSafePwmByte], substituting
        /// the channel's factory fallback if out of bounds.
        /// </summary>
        private static byte SanitizeFactoryPwm(byte value, byte fallback)
        {
            byte candidate = (value >= Variables.MinSafePwmByte && value <= Variables.MaxSafePwmByte)
                ? value
                : fallback;

            return ClampPwmByte(candidate);
        }

        private static byte ClampPwmByte(byte duty)
        {
            if (duty < Variables.MinSafePwmByte) return Variables.MinSafePwmByte;
            if (duty > Variables.MaxSafePwmByte) return Variables.MaxSafePwmByte;
            return duty;
        }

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

        /// <summary>
        /// Snapshots live HP BIOS PWM idle floors once on the first valid BIOS-coupled telemetry read.
        /// </summary>
        private static void CaptureFactoryDefaultsIfNeeded(Z440Telemetry snap)
        {
            if (_hasFactoryBackup || snap == null || !IsBiosCoupledMask(snap.RearCoupleMask))
                return;

            bool hasValidPrimary =
                (snap.PwmCpu >= Variables.MinSafePwmByte && snap.PwmCpu <= Variables.MaxSafePwmByte) ||
                (snap.PwmRear >= Variables.MinSafePwmByte && snap.PwmRear <= Variables.MaxSafePwmByte);

            if (!hasValidPrimary)
                return;

            _factoryCpu = SanitizeFactoryPwm(snap.PwmCpu, Variables.DefaultFactoryCpu);
            _factoryRear = SanitizeFactoryPwm(snap.PwmRear, Variables.DefaultFactoryRear);
            _factoryFront = SanitizeFactoryPwm(snap.PwmFront, Variables.DefaultFactoryFront);
            _factoryMem = SanitizeFactoryPwm(snap.PwmMem, Variables.DefaultFactoryMem);
            _hasFactoryBackup = true;
        }

        #endregion

        #region Public Hardware Operations

        /// <summary>
        /// Polls temperatures, 5 fan tachometers, 4 PWM registers, and the Rear coupling mask in one atomic lock
        /// using single per-page switches. Captures factory BIOS idle floors on the first valid BIOS-coupled read.
        /// </summary>
        public static Z440Telemetry PollAll()
        {
            EnsureDriverInitialized();

            return ExecuteLocked(() =>
            {
                SelectPage(0);
                int cpuTempC = SanitizeTempC(ReadCurrentPageByte(Variables.RegTempCpu));
                int ambientTempC = SanitizeTempC(ReadCurrentPageByte(Variables.RegTempAmbient));
                int rpmMem1 = ReadWordRpmOnPage0(Variables.RegTachMem1);
                int rpmMem2 = ReadWordRpmOnPage0(Variables.RegTachMem2);
                int rpmRear = ReadWordRpmOnPage0(Variables.RegTachRear);
                int rpmCpu = ReadWordRpmOnPage0(Variables.RegTachCpu);
                int rpmFront = ReadWordRpmOnPage0(Variables.RegTachFront);

                SelectPage(1);
                byte pwmFront = ReadCurrentPageByte(Variables.RegPwmFront);
                byte pwmMem = ReadCurrentPageByte(Variables.RegPwmMem);
                byte pwmRear = ReadCurrentPageByte(Variables.RegPwmRear);
                byte pwmCpu = ReadCurrentPageByte(Variables.RegPwmCpu);
                byte rearCoupleMask = ReadCurrentPageByte(Variables.RegRearCoupleMask);

                var snap = new Z440Telemetry
                {
                    CpuTempC = cpuTempC,
                    AmbientTempC = ambientTempC,
                    RpmMem1 = rpmMem1,
                    RpmMem2 = rpmMem2,
                    RpmRear = rpmRear,
                    RpmCpu = rpmCpu,
                    RpmFront = rpmFront,
                    PwmFront = pwmFront,
                    PwmMem = pwmMem,
                    PwmRear = pwmRear,
                    PwmCpu = pwmCpu,
                    RearCoupleMask = rearCoupleMask
                };

                CaptureFactoryDefaultsIfNeeded(snap);
                return snap;
            });
        }

        /// <summary>
        /// Unlinks Rear cross-channel coupling and writes a single Z440 PWM channel without modifying the others.
        /// Propagates driver/mutex/bus errors so the UI can report write failures.
        /// </summary>
        public static void SetSinglePwm(byte page1Offset, byte duty)
        {
            ValidatePwmRegister(page1Offset);
            EnsureDriverInitialized();

            byte safeDuty = ClampPwmByte(duty);

            ExecuteLocked(() =>
            {
                ExecuteHostWriteCommitUnlocked(() =>
                {
                    WritePort(HwmPort(Variables.RegRearCoupleMask), Variables.RearCoupleUnlinked);
                    WritePort(HwmPort(page1Offset), safeDuty);
                });

                if (RawRead(1, page1Offset) == Variables.InvalidBusReadByte)
                    throw new IOException($"PWM channel 0x{page1Offset:X2} did not respond (readback 0xFF).");
            });
        }

        /// <summary>
        /// Unlinks Rear cross-channel coupling and writes only the specified (detected) Z440 PWM channels
        /// inside a single atomic 0x04 host-write commit. Safely no-ops if all channels are null (0 fans detected).
        /// </summary>
        public static void ApplySelectedPwms(byte? cpu, byte? rear, byte? front, byte? mem)
        {
            if (!cpu.HasValue && !rear.HasValue && !front.HasValue && !mem.HasValue)
                return;

            EnsureDriverInitialized();

            byte? c = cpu.HasValue ? ClampPwmByte(cpu.Value) : (byte?)null;
            byte? r = rear.HasValue ? ClampPwmByte(rear.Value) : (byte?)null;
            byte? f = front.HasValue ? ClampPwmByte(front.Value) : (byte?)null;
            byte? m = mem.HasValue ? ClampPwmByte(mem.Value) : (byte?)null;

            ExecuteLocked(() =>
            {
                ExecuteHostWriteCommitUnlocked(() =>
                {
                    WritePort(HwmPort(Variables.RegRearCoupleMask), Variables.RearCoupleUnlinked);
                    if (c.HasValue) WritePort(HwmPort(Variables.RegPwmCpu), c.Value);
                    if (r.HasValue) WritePort(HwmPort(Variables.RegPwmRear), r.Value);
                    if (f.HasValue) WritePort(HwmPort(Variables.RegPwmFront), f.Value);
                    if (m.HasValue) WritePort(HwmPort(Variables.RegPwmMem), m.Value);
                });

                SelectPage(1);
                if ((c.HasValue && ReadCurrentPageByte(Variables.RegPwmCpu) == Variables.InvalidBusReadByte) ||
                    (r.HasValue && ReadCurrentPageByte(Variables.RegPwmRear) == Variables.InvalidBusReadByte) ||
                    (f.HasValue && ReadCurrentPageByte(Variables.RegPwmFront) == Variables.InvalidBusReadByte) ||
                    (m.HasValue && ReadCurrentPageByte(Variables.RegPwmMem) == Variables.InvalidBusReadByte))
                {
                    throw new IOException("One or more PWM channels did not respond (readback 0xFF).");
                }
            });
        }

        /// <summary>
        /// Returns true if HP BIOS coupling (0xA9 == 0x03) is currently active on hardware.
        /// </summary>
        public static bool IsBiosCouplingActive()
        {
            try
            {
                EnsureDriverInitialized();
                return ExecuteLocked(() => IsBiosCoupledMask(RawRead(1, Variables.RegRearCoupleMask)));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"IsBiosCouplingActive failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Restores the captured Z440 factory BIOS coupling mask (0x03) and idle floor values
        /// if this process has initialized the hardware driver and unlinked BIOS control.
        /// </summary>
        public static void RestoreBiosDefaults()
        {
            // Skip loading inpoutx64 during exit/crash teardown if this process never opened the driver
            if (!_driverInitialized)
                return;

            RestoreBiosDefaults(_factoryCpu, _factoryRear, _factoryFront, _factoryMem);
        }

        /// <summary>
        /// Best-effort restoration of specific factory BIOS PWM floor bytes and coupling mask (0x03).
        /// Skips overwriting Page 1 PWM registers if HP BIOS coupling (0x03) is already active.
        /// Used by normal mode switches, exit/crash handlers, and the headless End-Task watchdog.
        /// </summary>
        public static void RestoreBiosDefaults(byte cpu, byte rear, byte front, byte mem)
        {
            try
            {
                EnsureDriverInitialized();

                byte safeCpu = SanitizeFactoryPwm(cpu, Variables.DefaultFactoryCpu);
                byte safeRear = SanitizeFactoryPwm(rear, Variables.DefaultFactoryRear);
                byte safeFront = SanitizeFactoryPwm(front, Variables.DefaultFactoryFront);
                byte safeMem = SanitizeFactoryPwm(mem, Variables.DefaultFactoryMem);

                ExecuteLocked(() =>
                {
                    // Preserve live thermally-scaled BIOS fan speeds if BIOS coupling is already active
                    if (IsBiosCoupledMask(RawRead(1, Variables.RegRearCoupleMask)))
                        return;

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