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
    /// Serializable user configuration for manual presets and the 4-point custom fan curve.
    /// </summary>
    [DataContract]
    public sealed class FanProfile
    {
        #region Limits & Defaults

        /// <summary>Minimum allowed curve point temperature (°C).</summary>
        public const int MinCurveTempC = 20;

        /// <summary>Maximum allowed curve point temperature (°C).</summary>
        public const int MaxCurveTempC = 100;

        public const int DefaultCurveT1 = 38;
        public const int DefaultCurveP1 = 15;

        public const int DefaultCurveT2 = 55;
        public const int DefaultCurveP2 = 32;

        public const int DefaultCurveT3 = 70;
        public const int DefaultCurveP3 = 62;

        public const int DefaultCurveT4 = 82;
        public const int DefaultCurveP4 = Variables.MaxSafeDutyPercent;

        #endregion

        #region Properties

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

        #endregion

        #region Construction & Serialization Guards

        public FanProfile()
        {
            ResetDefaults();
        }

        /// <summary>
        /// Resets all profile fields to safe factory-friendly defaults.
        /// </summary>
        public void ResetDefaults()
        {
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
        }

        /// <summary>
        /// Ensures missing JSON fields receive safe defaults during DataContract deserialization.
        /// </summary>
        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ResetDefaults();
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

            CurveP1 = ClampInt(CurveP1, minPct, maxPct);
            CurveP2 = ClampInt(CurveP2, minPct, maxPct);
            CurveP3 = ClampInt(CurveP3, minPct, maxPct);
            CurveP4 = ClampInt(CurveP4, minPct, maxPct);

            // Guarantee strictly ascending curve temperatures to prevent division-by-zero in interpolation
            CurveT1 = ClampInt(CurveT1, MinCurveTempC, MaxCurveTempC - 3);
            CurveT2 = ClampInt(CurveT2, CurveT1 + 1, MaxCurveTempC - 2);
            CurveT3 = ClampInt(CurveT3, CurveT2 + 1, MaxCurveTempC - 1);
            CurveT4 = ClampInt(CurveT4, CurveT3 + 1, MaxCurveTempC);
        }

        #endregion

        #region Validation Helpers

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        #endregion
    }

    #endregion
}