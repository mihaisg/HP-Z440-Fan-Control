using System;
using System.Diagnostics;
using System.IO;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Centralized hardware register map, safety limits, effective PWM ceilings, and file paths for the HP Z440.
    /// </summary>
    public static class Variables
    {
        #region File Paths

        private const string InpOutDllFileName = "inpoutx64.dll";
        private const string ProfileJsonFileName = "Z440_FanProfile.json";
        private const string LocalDataFolderName = "Hpz440FanControl";

        private static readonly string _localDataDirectory = ResolveLocalDataDirectory();
        private static readonly string _inpOutDllPath = Path.Combine(_localDataDirectory, InpOutDllFileName);
        private static readonly string _profileJsonPath = Path.Combine(_localDataDirectory, ProfileJsonFileName);

        /// <summary>
        /// Per-user local application data directory (%LocalAppData%\Hpz440FanControl) for cached binaries and profiles.
        /// </summary>
        public static string LocalDataDirectory => _localDataDirectory;

        /// <summary>
        /// Cached extraction path for inpoutx64.dll inside %LocalAppData%\Hpz440FanControl.
        /// </summary>
        public static string InpOutDllPath => _inpOutDllPath;

        /// <summary>
        /// Path to the saved JSON fan profile inside %LocalAppData%\Hpz440FanControl.
        /// </summary>
        public static string ProfileJsonPath => _profileJsonPath;

        /// <summary>
        /// Resolves a writable per-user local data directory (%LocalAppData%\Hpz440FanControl)
        /// with environment and temp-folder fallbacks so static initialization never throws.
        /// </summary>
        private static string ResolveLocalDataDirectory()
        {
            string baseDir = TryGetSpecialFolder(Environment.SpecialFolder.LocalApplicationData);

            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = TryGetEnvironmentVariable("LOCALAPPDATA");

            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = TryGetTempPath();

            return Path.Combine(
                baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                LocalDataFolderName);
        }

        private static string TryGetSpecialFolder(Environment.SpecialFolder folder)
        {
            try
            {
                return Environment.GetFolderPath(folder);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetFolderPath({folder}) failed: {ex.Message}");
                return null;
            }
        }

        private static string TryGetEnvironmentVariable(string name)
        {
            try
            {
                return Environment.GetEnvironmentVariable(name);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetEnvironmentVariable('{name}') failed: {ex.Message}");
                return null;
            }
        }

        private static string TryGetTempPath()
        {
            try
            {
                string temp = Path.GetTempPath();
                return string.IsNullOrWhiteSpace(temp) ? "." : temp;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetTempPath failed: {ex.Message}");
                return ".";
            }
        }

        #endregion

        #region NPCD379H Super I/O HWM Ports & Locking

        /// <summary>Base I/O port for the NPCD379H Hardware Monitor (0x0800–0x08FF).</summary>
        public const ushort HwmBasePort = 0x0800;

        /// <summary>Page selector I/O port for the NPCD379H HWM window.</summary>
        public const ushort HwmPagePort = 0x08FF;

        /// <summary>Page 0 Host Write Control register (clear bit 0 to unlock Page 1 writes, set bit 0 to commit).</summary>
        public const byte RegHostWriteCtrl = 0x04;

        /// <summary>Cross-process mutex serializing EC/HWM access between the main app and watchdog.</summary>
        public const string EcMutexName = @"Global\HPZ_EC_Mailbox_Lock";

        /// <summary>Global single-instance mutex preventing duplicate UI instances across Windows user sessions.</summary>
        public const string SingleInstanceMutexName = @"Global\HP_Z440_FanControl_SingleInstance_Lock";

        /// <summary>Floating/unresponsive Super I/O bus readback sentinel byte (0xFF).</summary>
        public const byte InvalidBusReadByte = 0xFF;

        #endregion

        #region Page 0 — Thermal & Direct RPM Tachometer Offsets

        /// <summary>CPU thermal sensor register (°C).</summary>
        public const byte RegTempCpu = 0x50;

        /// <summary>Ambient intake thermal sensor register (°C).</summary>
        public const byte RegTempAmbient = 0x54;

        /// <summary>Memory Fan 1 16-bit little-endian tachometer low-byte offset (high byte at +1).</summary>
        public const byte RegTachMem1 = 0x64;

        /// <summary>Memory Fan 2 16-bit little-endian tachometer low-byte offset (high byte at +1).</summary>
        public const byte RegTachMem2 = 0x66;

        /// <summary>Rear exhaust fan 16-bit little-endian tachometer low-byte offset (high byte at +1).</summary>
        public const byte RegTachRear = 0x6A;

        /// <summary>Front PCIe fan 16-bit little-endian tachometer low-byte offset (high byte at +1).</summary>
        public const byte RegTachFront = 0x6E;

        /// <summary>CPU cooler fan 16-bit little-endian tachometer low-byte offset (high byte at +1).</summary>
        public const byte RegTachCpu = 0x72;

        #endregion

        #region Page 1 — PWM & Coupling Registers

        /// <summary>Independent CPU cooler PWM register.</summary>
        public const byte RegPwmCpu = 0x98;

        /// <summary>Shared Memory Fan 1 &amp; Memory Fan 2 PWM register.</summary>
        public const byte RegPwmMem = 0x9A;

        /// <summary>Rear exhaust fan PWM register.</summary>
        public const byte RegPwmRear = 0x9C;

        /// <summary>Front PCIe fan PWM register.</summary>
        public const byte RegPwmFront = 0x9D;

        /// <summary>Rear cross-channel coupling mask (Bits 0 &amp; 1 link CPU/Front into Rear).</summary>
        public const byte RegRearCoupleMask = 0xA9;

        /// <summary>Factory HP BIOS coupling enabled (default boot state across all BIOS idle modes).</summary>
        public const byte RearCoupleBios = 0x03;

        /// <summary>All 4 PWM channels unlinked for independent software control.</summary>
        public const byte RearCoupleUnlinked = 0x00;

        #endregion

        #region PWM Safety Limits & Effective Ceilings

        /// <summary>Absolute hardware safety floor (0x15 = 20) aligned to the active fan ramp knee.</summary>
        public const byte MinSafePwmByte = 0x14;

        /// <summary>Maximum allowed hardware PWM byte (0xFE = 254, reserving 0xFF as the invalid bus read sentinel).</summary>
        public const byte MaxSafePwmByte = 0xFE;

        /// <summary>Measured effective 100% PWM byte ceiling for the CPU fan (0x80 = 128).</summary>
        public const byte MaxEffectivePwmCpu = 0x80;

        /// <summary>Measured effective 100% PWM byte ceiling for the Rear fan (0x80 = 128).</summary>
        public const byte MaxEffectivePwmRear = 0x80;

        /// <summary>Measured effective 100% PWM byte ceiling for the Front fan (0x80 = 128).</summary>
        public const byte MaxEffectivePwmFront = 0x80;

        /// <summary>Measured effective 100% PWM byte ceiling for the Memory fans (0xCC = 204).</summary>
        public const byte MaxEffectivePwmMem = 0xCC;

        /// <summary>Absolute minimum allowed UI duty percentage (5%).</summary>
        public const int MinSafeDutyPercent = 5;

        /// <summary>Absolute maximum allowed UI duty percentage (100%).</summary>
        public const int MaxSafeDutyPercent = 100;

        /// <summary>
        /// Returns true if <paramref name="regOffset"/> is one of the four controllable HP Z440 Page 1 PWM registers.
        /// </summary>
        public static bool IsValidPwmRegister(byte regOffset)
        {
            switch (regOffset)
            {
                case RegPwmCpu:
                case RegPwmRear:
                case RegPwmFront:
                case RegPwmMem:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Returns the measured effective 100% PWM ceiling byte for the given Page 1 channel register.
        /// </summary>
        public static byte GetMaxEffectivePwmByte(byte regOffset)
        {
            switch (regOffset)
            {
                case RegPwmCpu: return MaxEffectivePwmCpu;
                case RegPwmRear: return MaxEffectivePwmRear;
                case RegPwmFront: return MaxEffectivePwmFront;
                case RegPwmMem: return MaxEffectivePwmMem;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(regOffset),
                        $"Register 0x{regOffset:X2} is not a valid HP Z440 PWM channel.");
            }
        }

        #endregion

        #region Thermal Failsafe & Factory BIOS Defaults

        /// <summary>CPU temperature (°C) that triggers automatic 100% emergency fan override.</summary>
        public const int EmergencyCpuTempC = 85;

        /// <summary>CPU temperature (°C) at or below which emergency 100% override releases.</summary>
        public const int EmergencyReleaseTempC = 81;

        /// <summary>Consecutive invalid (0 °C) CPU sensor polls before engaging failsafe fan duty.</summary>
        public const int MaxInvalidTempStreak = 3;

        /// <summary>Minimum failsafe duty (%) enforced during persistent CPU sensor faults.</summary>
        public const int SensorFaultFallbackDutyPercent = 60;

        /// <summary>Fallback factory BIOS idle PWM byte for CPU if live boot values were not captured.</summary>
        public const byte DefaultFactoryCpu = 0x25;

        /// <summary>Fallback factory BIOS idle PWM byte for Rear if live boot values were not captured.</summary>
        public const byte DefaultFactoryRear = 0x23;

        /// <summary>Fallback factory BIOS idle PWM byte for Front if live boot values were not captured.</summary>
        public const byte DefaultFactoryFront = 0x25;

        /// <summary>Fallback factory BIOS idle PWM byte for Memory if live boot values were not captured.</summary>
        public const byte DefaultFactoryMem = 0x2C;

        #endregion
    }
}