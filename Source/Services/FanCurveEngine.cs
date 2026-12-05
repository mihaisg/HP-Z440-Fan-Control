using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Text;

namespace HP_Z440_FanControl.Services
{
    #region BIOS Idle Info DTO

    /// <summary>
    /// Represents the detected HP Z440 BIOS Fan Idle Mode bar ("------" to "++++++").
    /// </summary>
    public sealed class BiosIdleInfo
    {
        /// <summary>Detected idle step index (0..6).</summary>
        public int Level { get; set; }

        /// <summary>Maximum step count for the BIOS bar (typically 6).</summary>
        public int MaxLevel { get; set; }

        /// <summary>Origin of the detected setting (e.g., "HP BIOS WMI" or "EC Boot PWM").</summary>
        public string Source { get; set; }

        /// <summary>Raw BIOS setting name reported by WMI or fallback.</summary>
        public string SettingName { get; set; }

        /// <summary>Formatted 6-slot visual bar (e.g., "+-----").</summary>
        public string DisplayText => FanCurveEngine.FormatStepBar(Level, MaxLevel);
    }

    #endregion

    /// <summary>
    /// Per-channel effective PWM duty scaling, 4-point fan curve interpolation
    /// with hysteresis, HP BIOS idle bar detection, and atomic JSON profile storage.
    /// </summary>
    public sealed class FanCurveEngine
    {
        #region Constants

        /// <summary>Minimum HP BIOS idle step ("------").</summary>
        public const int MinBiosStep = 0;

        /// <summary>Maximum HP BIOS idle step ("++++++").</summary>
        public const int MaxBiosStep = 6;

        private const double BiosZeroFloorPwmByte = 16.0; // 0x10 heuristic for EC fallback
        private const double BiosMaxIdlePwmByte = 136.0;  // 0x88 heuristic for EC fallback
        private const double HysteresisC = 2.0;
        private const int DefaultFallbackDutyPercent = 15;

        private const string WbemLocatorProgId = "WbemScripting.SWbemLocator";
        private const string HpBiosWmiNamespace = @"root\HP\InstrumentedBIOS";
        private const string WqlBiosSetting = "SELECT Name, Value FROM HP_BIOSSetting";
        private const string WqlBiosEnumeration = "SELECT Name, CurrentValue FROM HP_BIOSEnumeration";

        #endregion

        #region State & Synchronization

        private static readonly object FileIoLock = new object();

        private readonly object _stateLock = new object();
        private double _effectiveTempC;
        private int _invalidTempStreak;

        /// <summary>
        /// True when consecutive invalid (&lt;= 0 °C) CPU readings have reached the failsafe threshold.
        /// </summary>
        public bool IsSensorFaultActive
        {
            get
            {
                lock (_stateLock)
                    return _invalidTempStreak >= Variables.MaxInvalidTempStreak;
            }
        }

        #endregion

        #region HP BIOS Idle Detection ("------" to "++++++")

        /// <summary>
        /// Formats a 0..6 index into HP's 6-slot visual bar (e.g. 0 -&gt; "------", 1 -&gt; "+-----", 6 -&gt; "++++++").
        /// </summary>
        public static string FormatStepBar(int step, int maxSteps = MaxBiosStep)
        {
            int safeMax = maxSteps > 0 ? maxSteps : MaxBiosStep;
            int clamped = ClampInt(step, 0, safeMax);
            return new string('+', clamped) + new string('-', safeMax - clamped);
        }

        /// <summary>
        /// Queries HP BIOS WMI (root\HP\InstrumentedBIOS) directly for the Fan Idle Mode setting,
        /// falling back to the EC factory idle floors captured at boot if WMI is unavailable.
        /// </summary>
        public static BiosIdleInfo DetectBiosIdleSetting()
        {
            BiosIdleInfo wmiInfo = TryReadHpBiosWmiIdleSetting();
            if (wmiInfo != null)
                return wmiInfo;

            double oneFloor = (Variables.DefaultFactoryCpu +
                               Variables.DefaultFactoryRear +
                               Variables.DefaultFactoryFront +
                               Variables.DefaultFactoryMem) / 4.0;

            double liveAvg = (Z440Hardware.FactoryCpu +
                              Z440Hardware.FactoryRear +
                              Z440Hardware.FactoryFront +
                              Z440Hardware.FactoryMem) / 4.0;

            int level;
            if (liveAvg <= (BiosZeroFloorPwmByte + oneFloor) / 2.0)
            {
                level = 0;
            }
            else
            {
                double span = BiosMaxIdlePwmByte - oneFloor;
                level = 1;
                if (span > 0)
                {
                    double step = span / (MaxBiosStep - 1);
                    level = ClampInt(1 + (int)Math.Round((liveAvg - oneFloor) / step), 1, MaxBiosStep);
                }
            }

            return new BiosIdleInfo
            {
                Level = level,
                MaxLevel = MaxBiosStep,
                Source = "EC Boot PWM",
                SettingName = "FAN Idle Mode"
            };
        }

        /// <summary>
        /// Connects to HP's InstrumentedBIOS WMI namespace via late-bound COM to read Fan Idle Mode.
        /// </summary>
        private static BiosIdleInfo TryReadHpBiosWmiIdleSetting()
        {
            Type locatorType = Type.GetTypeFromProgID(WbemLocatorProgId);
            if (locatorType == null)
                return null;

            object locator = null;
            object services = null;
            try
            {
                locator = Activator.CreateInstance(locatorType);
                services = locatorType.InvokeMember(
                    "ConnectServer",
                    BindingFlags.InvokeMethod,
                    null,
                    locator,
                    new object[] { ".", HpBiosWmiNamespace });

                if (services == null)
                    return null;

                BiosIdleInfo fromSettings = QueryWmiClassForIdleSetting(services, WqlBiosSetting, "Value");
                if (fromSettings != null)
                    return fromSettings;

                BiosIdleInfo fromEnum = QueryWmiClassForIdleSetting(services, WqlBiosEnumeration, "CurrentValue");
                if (fromEnum != null)
                    return fromEnum;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"HP BIOS WMI query unavailable: {ex.Message}");
            }
            finally
            {
                ReleaseComObjectSafe(services);
                ReleaseComObjectSafe(locator);
            }

            return null;
        }

        /// <summary>
        /// Executes a WQL query against the HP BIOS WMI service and parses the first matching fan idle setting.
        /// </summary>
        private static BiosIdleInfo QueryWmiClassForIdleSetting(object services, string wql, string valueProp)
        {
            object items = null;
            try
            {
                items = services.GetType().InvokeMember(
                    "ExecQuery",
                    BindingFlags.InvokeMethod,
                    null,
                    services,
                    new object[] { wql });

                IEnumerable enumerable = items as IEnumerable;
                if (enumerable == null)
                    return null;

                foreach (object item in enumerable)
                {
                    try
                    {
                        string name = GetComPropertyString(item, "Name");
                        if (!IsFanIdleSettingName(name))
                            continue;

                        string rawValue = GetComPropertyString(item, valueProp);
                        if (TryParseBiosLevel(rawValue, out int level, out int maxLevel))
                        {
                            return new BiosIdleInfo
                            {
                                Level = level,
                                MaxLevel = maxLevel,
                                Source = "HP BIOS WMI",
                                SettingName = name
                            };
                        }
                    }
                    finally
                    {
                        ReleaseComObjectSafe(item);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WMI query '{wql}' failed: {ex.Message}");
            }
            finally
            {
                ReleaseComObjectSafe(items);
            }

            return null;
        }

        /// <summary>
        /// Returns true if the WMI setting name corresponds to HP's BIOS fan idle floor setting.
        /// </summary>
        private static bool IsFanIdleSettingName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            return name.IndexOf("Fan Idle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Idle Mode", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Minimum Fan", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Parses either a comma-delimited WMI enumeration string (marked with '*') or a single BIOS token.
        /// </summary>
        private static bool TryParseBiosLevel(string rawValue, out int level, out int maxLevel)
        {
            level = 0;
            maxLevel = MaxBiosStep;
            if (string.IsNullOrWhiteSpace(rawValue))
                return false;

            // Enumeration list format e.g. "------,*+-----,++----,+++---,++++--,+++++-,++++++"
            if (rawValue.Contains(","))
            {
                string[] parts = rawValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string part in parts)
                {
                    string trimmed = part.Trim();
                    if (!trimmed.StartsWith("*", StringComparison.Ordinal))
                        continue;

                    string activeToken = trimmed.Substring(1).Trim();
                    if (TryParseSingleBiosToken(activeToken, out level, out maxLevel))
                        return true;
                }
                return false;
            }

            string clean = rawValue.Trim().TrimStart('*').Trim();
            return TryParseSingleBiosToken(clean, out level, out maxLevel);
        }

        /// <summary>
        /// Parses a single BIOS idle bar token in '+'/'-' bar, "x/y" ratio, or numeric step format.
        /// </summary>
        private static bool TryParseSingleBiosToken(string token, out int level, out int maxLevel)
        {
            level = 0;
            maxLevel = MaxBiosStep;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            // Visual '+' / '-' bar format (e.g. "------", "+-----", "++++++")
            if (token.Length >= 5 && token.Length <= 8 && token.All(c => c == '+' || c == '-'))
            {
                int plusCount = token.Count(c => c == '+');
                level = ClampInt(plusCount, MinBiosStep, MaxBiosStep);
                return true;
            }

            // Slash format "1/6"
            string[] slashParts = token.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (slashParts.Length == 2 &&
                int.TryParse(slashParts[0].Trim(), out int lhs) &&
                int.TryParse(slashParts[1].Trim(), out int rhs) &&
                lhs >= 0 && rhs > 0 && lhs <= rhs && rhs <= 10)
            {
                if (rhs <= MaxBiosStep)
                    maxLevel = rhs;

                level = ClampInt(lhs, MinBiosStep, maxLevel);
                return true;
            }

            // Numeric fallback "0".."6"
            if (int.TryParse(token, out int single) && single >= MinBiosStep && single <= MaxBiosStep)
            {
                level = single;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Safely reads a string property from a late-bound COM object without aborting enumeration on errors.
        /// </summary>
        private static string GetComPropertyString(object comObj, string propName)
        {
            if (comObj == null)
                return null;

            try
            {
                object val = comObj.GetType().InvokeMember(
                    propName,
                    BindingFlags.GetProperty,
                    null,
                    comObj,
                    null);
                return val?.ToString()?.Trim();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetComPropertyString('{propName}') failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Releases a COM RCW safely without throwing during cleanup.
        /// </summary>
        private static void ReleaseComObjectSafe(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try
                {
                    Marshal.ReleaseComObject(obj);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"ReleaseComObjectSafe failed: {ex.Message}");
                }
            }
        }

        #endregion

        #region Per-Channel Effective PWM Scaling

        /// <summary>
        /// Converts a UI duty percentage (5%–100%) to the effective hardware PWM byte for the
        /// specified channel register (0x0D to 0x80 for CPU/Rear/Front; 0x0D to 0xCC for Memory).
        /// </summary>
        public static byte PercentToPwmByte(int percent, byte regOffset)
        {
            int clamped = ClampInt(percent, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);
            byte maxByte = Variables.GetMaxEffectivePwmByte(regOffset);
            double ratio = (double)(clamped - Variables.MinSafeDutyPercent) /
                           (Variables.MaxSafeDutyPercent - Variables.MinSafeDutyPercent);
            int raw = (int)Math.Round(Variables.MinSafePwmByte + (ratio * (maxByte - Variables.MinSafePwmByte)));
            return (byte)ClampInt(raw, Variables.MinSafePwmByte, maxByte);
        }

        /// <summary>
        /// Converts a raw NPCD379H PWM register byte to its effective UI percentage (0%–100%)
        /// for the specified channel register.
        /// </summary>
        public static int PwmByteToPercent(byte raw, byte regOffset)
        {
            byte maxByte = Variables.GetMaxEffectivePwmByte(regOffset);

            if (raw == 0 || raw == Variables.InvalidBusReadByte)
                return 0;

            if (raw <= Variables.MinSafePwmByte)
            {
                int lowPct = (int)Math.Round((raw / (double)Variables.MinSafePwmByte) * Variables.MinSafeDutyPercent);
                return ClampInt(lowPct, 0, Variables.MinSafeDutyPercent);
            }

            if (raw >= maxByte)
                return Variables.MaxSafeDutyPercent;

            double ratio = (double)(raw - Variables.MinSafePwmByte) / (maxByte - Variables.MinSafePwmByte);
            int pct = (int)Math.Round(Variables.MinSafeDutyPercent +
                                      (ratio * (Variables.MaxSafeDutyPercent - Variables.MinSafeDutyPercent)));
            return ClampInt(pct, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);
        }

        #endregion

        #region 4-Point Curve Evaluation

        /// <summary>
        /// Clears the tracked hysteresis temperature and invalid-sensor streak so the next poll starts fresh.
        /// </summary>
        public void ResetHysteresis()
        {
            lock (_stateLock)
            {
                _effectiveTempC = 0.0;
                _invalidTempStreak = 0;
            }
        }

        /// <summary>
        /// Computes target duty percentage within [minLimitPct, maxLimitPct] using piecewise linear
        /// interpolation, non-decreasing duty enforcement, 2 °C ramp-down hysteresis, and persistent
        /// 0 °C sensor-fault failsafe escalation.
        /// </summary>
        public int EvaluateDutyPercent(
            int liveCpuTempC,
            CurvePoint[] points,
            int minLimitPct = Variables.MinSafeDutyPercent,
            int maxLimitPct = Variables.MaxSafeDutyPercent)
        {
            NormalizeLimits(ref minLimitPct, ref maxLimitPct);

            if (points == null || points.Length == 0)
                return ClampInt(DefaultFallbackDutyPercent, minLimitPct, maxLimitPct);

            CurvePoint[] sorted = points
                .Where(p => p != null && !double.IsNaN(p.TempC) && !double.IsInfinity(p.TempC))
                .OrderBy(p => p.TempC)
                .ToArray();

            if (sorted.Length == 0)
                return ClampInt(DefaultFallbackDutyPercent, minLimitPct, maxLimitPct);

            // Enforce non-decreasing duty percentages without mutating caller points
            double[] duties = new double[sorted.Length];
            for (int i = 0; i < sorted.Length; i++)
            {
                double rawDuty = double.IsNaN(sorted[i].DutyPercent) || double.IsInfinity(sorted[i].DutyPercent)
                    ? DefaultFallbackDutyPercent
                    : sorted[i].DutyPercent;

                double clampedDuty = ClampInt((int)Math.Round(rawDuty), minLimitPct, maxLimitPct);
                duties[i] = i == 0 ? clampedDuty : Math.Max(duties[i - 1], clampedDuty);
            }

            double effectiveTemp = UpdateHysteresisAndFaultState(liveCpuTempC, out bool sensorFaultActive);
            int targetDuty = InterpolateCurveDuty(sorted, duties, effectiveTemp, minLimitPct, maxLimitPct);

            if (sensorFaultActive)
            {
                int failsafeDuty = ClampInt(Variables.SensorFaultFallbackDutyPercent, minLimitPct, maxLimitPct);
                return Math.Max(targetDuty, failsafeDuty);
            }

            return targetDuty;
        }

        /// <summary>
        /// Updates the 2 °C downward hysteresis temperature and consecutive invalid-reading streak.
        /// </summary>
        private double UpdateHysteresisAndFaultState(int liveCpuTempC, out bool sensorFaultActive)
        {
            lock (_stateLock)
            {
                if (liveCpuTempC > 0)
                {
                    _invalidTempStreak = 0;

                    if (_effectiveTempC <= 0.0 || liveCpuTempC > _effectiveTempC)
                    {
                        _effectiveTempC = liveCpuTempC;
                    }
                    else if (liveCpuTempC <= (_effectiveTempC - HysteresisC))
                    {
                        _effectiveTempC = liveCpuTempC;
                    }
                }
                else
                {
                    if (_invalidTempStreak < Variables.MaxInvalidTempStreak)
                        _invalidTempStreak++;
                }

                sensorFaultActive = _invalidTempStreak >= Variables.MaxInvalidTempStreak;
                return _effectiveTempC;
            }
        }

        /// <summary>
        /// Performs piecewise linear interpolation across sorted curve points for <paramref name="effectiveTemp"/>.
        /// </summary>
        private static int InterpolateCurveDuty(
            CurvePoint[] sorted,
            double[] duties,
            double effectiveTemp,
            int minLimitPct,
            int maxLimitPct)
        {
            if (effectiveTemp <= 0.0 || effectiveTemp <= sorted[0].TempC)
                return ClampPercent(duties[0], minLimitPct, maxLimitPct);

            if (effectiveTemp >= sorted[sorted.Length - 1].TempC)
                return ClampPercent(duties[duties.Length - 1], minLimitPct, maxLimitPct);

            for (int i = 0; i < sorted.Length - 1; i++)
            {
                CurvePoint a = sorted[i];
                CurvePoint b = sorted[i + 1];

                if (effectiveTemp >= a.TempC && effectiveTemp <= b.TempC)
                {
                    double span = b.TempC - a.TempC;
                    if (span <= 0.0)
                        return ClampPercent(Math.Max(duties[i], duties[i + 1]), minLimitPct, maxLimitPct);

                    double ratio = (effectiveTemp - a.TempC) / span;
                    double interpolated = duties[i] + (ratio * (duties[i + 1] - duties[i]));
                    return ClampPercent(interpolated, minLimitPct, maxLimitPct);
                }
            }

            return ClampPercent(duties[0], minLimitPct, maxLimitPct);
        }

        #endregion

        #region JSON Profile Persistence

        /// <summary>
        /// Sanitizes and atomically writes the versioned fan profile to disk as indented UTF-8 JSON.
        /// </summary>
        public static void SaveProfile(FanProfile profile, string filePath = null)
        {
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            profile.SchemaVersion = FanProfile.CurrentSchemaVersion;
            profile.Sanitize();

            string targetPath = string.IsNullOrWhiteSpace(filePath)
                ? Variables.ProfileJsonPath
                : filePath;

            string dir = Path.GetDirectoryName(targetPath);
            string tempPath = targetPath + ".tmp";

            lock (FileIoLock)
            {
                try
                {
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    // Write to a temporary file first so an abrupt crash never corrupts the saved profile
                    using (var ms = new MemoryStream())
                    using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, ownsStream: false, indent: true))
                    {
                        var serializer = new DataContractJsonSerializer(typeof(FanProfile));
                        serializer.WriteObject(writer, profile);
                        writer.Flush();
                        File.WriteAllBytes(tempPath, ms.ToArray());
                    }

                    if (File.Exists(targetPath))
                    {
                        File.Replace(tempPath, targetPath, destinationBackupFileName: null);
                    }
                    else
                    {
                        File.Move(tempPath, targetPath);
                    }
                }
                catch
                {
                    TryDeleteFileSafe(tempPath);
                    throw;
                }
            }
        }

        /// <summary>
        /// Loads and sanitizes the saved fan profile from disk. Deletes the file and returns null
        /// if its schema version does not match <see cref="FanProfile.CurrentSchemaVersion"/> or if it is unreadable.
        /// </summary>
        public static FanProfile LoadProfile(out bool deletedIncompatible, string filePath = null)
        {
            deletedIncompatible = false;

            string targetPath = string.IsNullOrWhiteSpace(filePath)
                ? Variables.ProfileJsonPath
                : filePath;

            lock (FileIoLock)
            {
                if (!File.Exists(targetPath))
                    return null;

                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(targetPath);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"LoadProfile could not read '{targetPath}': {ex.Message}");
                    return null;
                }

                if (bytes.Length == 0)
                {
                    deletedIncompatible = TryDeleteFileSafe(targetPath);
                    return null;
                }

                try
                {
                    var serializer = new DataContractJsonSerializer(typeof(FanProfile));
                    using (var ms = new MemoryStream(bytes))
                    {
                        var profile = serializer.ReadObject(ms) as FanProfile;
                        if (profile == null || profile.SchemaVersion != FanProfile.CurrentSchemaVersion)
                        {
                            deletedIncompatible = TryDeleteFileSafe(targetPath);
                            return null;
                        }

                        profile.Sanitize();
                        return profile;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"LoadProfile failed for '{targetPath}': {ex.Message}");
                    deletedIncompatible = TryDeleteFileSafe(targetPath);
                    return null;
                }
            }
        }

        private static bool TryDeleteFileSafe(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to delete file '{filePath}': {ex.Message}");
            }

            return false;
        }

        #endregion

        #region Internal Math Helpers

        /// <summary>
        /// Clamps minimum and maximum duty percentage limits so <paramref name="minPct"/> &lt; <paramref name="maxPct"/>.
        /// </summary>
        private static void NormalizeLimits(ref int minPct, ref int maxPct)
        {
            minPct = ClampInt(minPct, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent - 1);
            maxPct = ClampInt(maxPct, minPct + 1, Variables.MaxSafeDutyPercent);
        }

        /// <summary>
        /// Rounds and clamps a floating-point duty percentage into [<paramref name="minPct"/>, <paramref name="maxPct"/>].
        /// </summary>
        private static int ClampPercent(double value, int minPct, int maxPct)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return ClampInt(DefaultFallbackDutyPercent, minPct, maxPct);

            return ClampInt((int)Math.Round(value), minPct, maxPct);
        }

        /// <summary>
        /// Clamps an integer <paramref name="value"/> into [<paramref name="min"/>, <paramref name="max"/>].
        /// </summary>
        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        #endregion
    }
}