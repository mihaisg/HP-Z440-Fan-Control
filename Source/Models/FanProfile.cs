using HP_Z440_FanControl.Helpers;
using System;
using System.Runtime.Serialization;

namespace HP_Z440_FanControl.Models
{
    #region Enums

    /// <summary>
    /// Active fan control mode for the HP Z440 NPCD379H controller.
    /// </summary>
    public enum FanControlMode
    {
        /// <summary>HP factory BIOS automatic control (Rear coupling 0x03 active).</summary>
        BiosAuto = 0,

        /// <summary>Fixed user-defined PWM duty percentages per channel.</summary>
        Manual = 1,

        /// <summary>Temperature-driven 4-point piecewise linear fan curve.</summary>
        CustomCurve = 2
    }

    /// <summary>
    /// Memory fan behavior while the 4-point CPU custom curve is active.
    /// </summary>
    public enum CurveMemoryMode
    {
        /// <summary>Locks Memory fan(s) to a constant duty percentage (5%–100%, defaulted from BIOS).</summary>
        FixedPercent = 0,

        /// <summary>Ramps Memory fan(s) dynamically along the 4-point CPU curve.</summary>
        FollowCurve = 1
    }

    #endregion

    #region Curve Point Model

    /// <summary>
    /// Represents a single temperature-to-duty point on a fan curve (per-channel effective PWM duty %).
    /// </summary>
    [DataContract]
    public sealed class CurvePoint
    {
        #region Constants

        private const double MinPointTempC = 0.0;
        private const double MaxPointTempC = 125.0;

        #endregion

        #region Properties

        /// <summary>CPU temperature threshold in degrees Celsius (0–125 °C).</summary>
        [DataMember]
        public double TempC { get; set; }

        /// <summary>Target effective fan duty percentage (5%–100%).</summary>
        [DataMember]
        public double DutyPercent { get; set; }

        #endregion

        #region Constructors & Serialization

        /// <summary>
        /// Initializes a curve point with safe minimum defaults.
        /// </summary>
        public CurvePoint()
        {
            TempC = MinPointTempC;
            DutyPercent = Variables.MinSafeDutyPercent;
        }

        /// <summary>
        /// Initializes a curve point with sanitized temperature and clamped duty percentage.
        /// </summary>
        public CurvePoint(double tempC, double dutyPercent)
        {
            TempC = ClampDouble(tempC, MinPointTempC, MaxPointTempC);
            DutyPercent = ClampDouble(dutyPercent, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            TempC = ClampDouble(TempC, MinPointTempC, MaxPointTempC);
            DutyPercent = ClampDouble(DutyPercent, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);
        }

        public override string ToString() => $"{TempC:0.#} °C -> {DutyPercent:0.#}%";

        #endregion

        #region Validation Helpers

        private static double ClampDouble(double value, double min, double max)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return min;

            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        #endregion
    }

    #endregion

    #region Fan Profile Model

    /// <summary>
    /// Serializable user configuration for manual presets and the 4-point custom fan curves.
    /// </summary>
    [DataContract]
    public sealed class FanProfile
    {
        #region Limits & Defaults

        /// <summary>Current JSON profile schema version. Files without a matching version are deleted and reset.</summary>
        public const int CurrentSchemaVersion = 1;

        /// <summary>Minimum allowed curve point temperature (°C).</summary>
        public const int MinCurveTempC = 20;

        /// <summary>Maximum allowed curve point temperature (°C).</summary>
        public const int MaxCurveTempC = 100;

        /// <summary>Maximum allowed Point 1 (idle) temperature (°C) so Points 2–4 cannot bunch at 98–100 °C.</summary>
        public const int MaxIdleCurveTempC = 65;

        /// <summary>Minimum temperature spacing (°C) between consecutive curve points.</summary>
        public const int MinCurveTempStepC = 1;

        /// <summary>Default Point 1 temperature threshold (°C).</summary>
        public const int DefaultCurveT1 = 38;

        /// <summary>Default Point 1 target fan duty percentage (%).</summary>
        public const int DefaultCurveP1 = 15;

        /// <summary>Default Point 2 temperature threshold (°C).</summary>
        public const int DefaultCurveT2 = 55;

        /// <summary>Default Point 2 target fan duty percentage (%).</summary>
        public const int DefaultCurveP2 = 32;

        /// <summary>Default Point 3 temperature threshold (°C).</summary>
        public const int DefaultCurveT3 = 70;

        /// <summary>Default Point 3 target fan duty percentage (%).</summary>
        public const int DefaultCurveP3 = 62;

        /// <summary>Default Point 4 temperature threshold (°C).</summary>
        public const int DefaultCurveT4 = 82;

        /// <summary>Default Point 4 target fan duty percentage (%).</summary>
        public const int DefaultCurveP4 = Variables.MaxSafeDutyPercent;

        /// <summary>Default fixed Memory fan duty percentage (%) when CurveMemMode is FixedPercent.</summary>
        public const int DefaultCurveMemPercent = Variables.MinSafeDutyPercent;

        #endregion

        #region Properties

        /// <summary>Schema version of this saved profile file.</summary>
        [DataMember]
        public int SchemaVersion { get; set; }

        /// <summary>Saved operating mode preference.</summary>
        [DataMember]
        public FanControlMode Mode { get; set; }

        /// <summary>Saved manual CPU fan duty percentage (5%–100%).</summary>
        [DataMember]
        public int ManualCpu { get; set; }

        /// <summary>Saved manual Rear fan duty percentage (5%–100%).</summary>
        [DataMember]
        public int ManualRear { get; set; }

        /// <summary>Saved manual Front fan duty percentage (5%–100%).</summary>
        [DataMember]
        public int ManualFront { get; set; }

        /// <summary>Saved manual Memory fan duty percentage (5%–100%).</summary>
        [DataMember]
        public int ManualMem { get; set; }

        /// <summary>Curve Point 1 temperature (°C).</summary>
        [DataMember]
        public int CurveT1 { get; set; }

        /// <summary>Curve Point 1 target duty (%).</summary>
        [DataMember]
        public int CurveP1 { get; set; }

        /// <summary>Curve Point 2 temperature (°C).</summary>
        [DataMember]
        public int CurveT2 { get; set; }

        /// <summary>Curve Point 2 target duty (%).</summary>
        [DataMember]
        public int CurveP2 { get; set; }

        /// <summary>Curve Point 3 temperature (°C).</summary>
        [DataMember]
        public int CurveT3 { get; set; }

        /// <summary>Curve Point 3 target duty (%).</summary>
        [DataMember]
        public int CurveP3 { get; set; }

        /// <summary>Curve Point 4 temperature (°C).</summary>
        [DataMember]
        public int CurveT4 { get; set; }

        /// <summary>Curve Point 4 target duty (%).</summary>
        [DataMember]
        public int CurveP4 { get; set; }

        /// <summary>Memory fan behavior during Custom Curve mode (Fixed % vs. Follow Curve).</summary>
        [DataMember]
        public CurveMemoryMode CurveMemMode { get; set; }

        /// <summary>Fixed duty percentage (5%–100%) applied to Memory fan(s) when CurveMemMode is FixedPercent.</summary>
        [DataMember]
        public int CurveMemPercent { get; set; }

        /// <summary>Independent per-zone 4-point curve configuration and sync toggle.</summary>
        [DataMember]
        public AdvancedCurveProfile AdvancedCurve { get; set; }

        #endregion

        #region Construction & Serialization Guards

        /// <summary>
        /// Initializes a new fan profile populated with safe factory-friendly defaults.
        /// </summary>
        public FanProfile()
        {
            ResetDefaults();
        }

        /// <summary>
        /// Resets all profile fields to safe factory-friendly defaults.
        /// </summary>
        public void ResetDefaults()
        {
            SchemaVersion = CurrentSchemaVersion;
            Mode = FanControlMode.BiosAuto;

            ManualCpu = Variables.MinSafeDutyPercent;
            ManualRear = Variables.MinSafeDutyPercent;
            ManualFront = Variables.MinSafeDutyPercent;
            ManualMem = Variables.MinSafeDutyPercent;

            CurveT1 = DefaultCurveT1;
            CurveP1 = DefaultCurveP1;

            CurveT2 = DefaultCurveT2;
            CurveP2 = DefaultCurveP2;

            CurveT3 = DefaultCurveT3;
            CurveP3 = DefaultCurveP3;

            CurveT4 = DefaultCurveT4;
            CurveP4 = DefaultCurveP4;

            CurveMemMode = CurveMemoryMode.FixedPercent;
            CurveMemPercent = DefaultCurveMemPercent;

            AdvancedCurve = new AdvancedCurveProfile();
        }

        /// <summary>
        /// Ensures missing JSON fields receive safe defaults during DataContract deserialization.
        /// </summary>
        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ResetDefaults();
            SchemaVersion = 0;
        }

        /// <summary>
        /// Clamps deserialized values into valid hardware and curve ranges.
        /// </summary>
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            Sanitize();
        }

        /// <summary>
        /// Clamps all profile duty values to the hardware safety bounds (5%–100%)
        /// and guarantees strictly ascending curve temperatures (T1 &lt; T2 &lt; T3 &lt; T4).
        /// </summary>
        public void Sanitize()
        {
            if (!Enum.IsDefined(typeof(FanControlMode), Mode))
                Mode = FanControlMode.BiosAuto;

            int minPct = Variables.MinSafeDutyPercent;
            int maxPct = Variables.MaxSafeDutyPercent;

            ManualCpu = ClampInt(ManualCpu, minPct, maxPct);
            ManualRear = ClampInt(ManualRear, minPct, maxPct);
            ManualFront = ClampInt(ManualFront, minPct, maxPct);
            ManualMem = ClampInt(ManualMem, minPct, maxPct);

            if (!Enum.IsDefined(typeof(CurveMemoryMode), CurveMemMode))
                CurveMemMode = CurveMemoryMode.FixedPercent;

            CurveMemPercent = ClampInt(CurveMemPercent, minPct, maxPct);

            int t1 = CurveT1, p1 = CurveP1;
            int t2 = CurveT2, p2 = CurveP2;
            int t3 = CurveT3, p3 = CurveP3;
            int t4 = CurveT4, p4 = CurveP4;

            ChannelCurveConfig.SanitizeFourPointValues(ref t1, ref p1, ref t2, ref p2, ref t3, ref p3, ref t4, ref p4);

            CurveT1 = t1; CurveP1 = p1;
            CurveT2 = t2; CurveP2 = p2;
            CurveT3 = t3; CurveP3 = p3;
            CurveT4 = t4; CurveP4 = p4;

            if (AdvancedCurve == null)
                AdvancedCurve = new AdvancedCurveProfile();
            AdvancedCurve.Sanitize();
        }

        #endregion

        #region Validation Helpers

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// Returns the default temperature (°C) for curve point 1..4.
        /// </summary>
        public static int GetDefaultTemp(int pointIndex)
        {
            switch (pointIndex)
            {
                case 1: return DefaultCurveT1;
                case 2: return DefaultCurveT2;
                case 3: return DefaultCurveT3;
                case 4: return DefaultCurveT4;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(pointIndex),
                        pointIndex,
                        $"Curve point index must be between 1 and {ChannelCurveConfig.PointCount}.");
            }
        }

        /// <summary>
        /// Returns the default duty percentage (%) for curve point 1..4.
        /// </summary>
        public static int GetDefaultDuty(int pointIndex)
        {
            switch (pointIndex)
            {
                case 1: return DefaultCurveP1;
                case 2: return DefaultCurveP2;
                case 3: return DefaultCurveP3;
                case 4: return DefaultCurveP4;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(pointIndex),
                        pointIndex,
                        $"Curve point index must be between 1 and {ChannelCurveConfig.PointCount}.");
            }
        }

        #endregion
    }

    #endregion
}