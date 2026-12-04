using HP_Z440_FanControl.Helpers;
using System;
using System.Runtime.Serialization;

namespace HP_Z440_FanControl.Models
{
    /// <summary>
    /// Encapsulates a single channel's 4-point temperature-to-duty curve (T1..T4, P1..P4)
    /// with self-contained serialization guards, defaults, and monotonic sanitization.
    /// </summary>
    [DataContract]
    public sealed class ChannelCurveConfig
    {
        #region Constants

        /// <summary>Number of temperature-to-duty control points per channel curve.</summary>
        public const int PointCount = 4;

        #endregion

        #region Properties

        /// <summary>Point 1 temperature threshold (°C).</summary>
        [DataMember]
        public int T1 { get; set; }

        /// <summary>Point 1 target fan duty percentage (%).</summary>
        [DataMember]
        public int P1 { get; set; }

        /// <summary>Point 2 temperature threshold (°C).</summary>
        [DataMember]
        public int T2 { get; set; }

        /// <summary>Point 2 target fan duty percentage (%).</summary>
        [DataMember]
        public int P2 { get; set; }

        /// <summary>Point 3 temperature threshold (°C).</summary>
        [DataMember]
        public int T3 { get; set; }

        /// <summary>Point 3 target fan duty percentage (%).</summary>
        [DataMember]
        public int P3 { get; set; }

        /// <summary>Point 4 temperature threshold (°C).</summary>
        [DataMember]
        public int T4 { get; set; }

        /// <summary>Point 4 target fan duty percentage (%).</summary>
        [DataMember]
        public int P4 { get; set; }

        #endregion

        #region Construction & Serialization Guards

        /// <summary>
        /// Initializes a new channel curve configuration populated with default HP Z440 curve points.
        /// </summary>
        public ChannelCurveConfig()
        {
            ResetDefaults();
        }

        /// <summary>
        /// Restores all four temperature thresholds and duty percentages to their factory defaults.
        /// </summary>
        public void ResetDefaults()
        {
            T1 = FanProfile.DefaultCurveT1;
            P1 = FanProfile.DefaultCurveP1;

            T2 = FanProfile.DefaultCurveT2;
            P2 = FanProfile.DefaultCurveP2;

            T3 = FanProfile.DefaultCurveT3;
            P3 = FanProfile.DefaultCurveP3;

            T4 = FanProfile.DefaultCurveT4;
            P4 = FanProfile.DefaultCurveP4;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ResetDefaults();
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            Sanitize();
        }

        /// <summary>
        /// Enforces safe duty bounds (5%–100%), non-decreasing speeds (P1 &lt;= P2 &lt;= P3 &lt;= P4),
        /// idle ceiling on T1 (&lt;= 65 °C), and strictly ascending temperatures (T1 &lt; T2 &lt; T3 &lt; T4).
        /// </summary>
        public void Sanitize()
        {
            int t1 = T1, p1 = P1, t2 = T2, p2 = P2;
            int t3 = T3, p3 = P3, t4 = T4, p4 = P4;

            SanitizeFourPointValues(ref t1, ref p1, ref t2, ref p2, ref t3, ref p3, ref t4, ref p4);

            T1 = t1; P1 = p1;
            T2 = t2; P2 = p2;
            T3 = t3; P3 = p3;
            T4 = t4; P4 = p4;
        }

        /// <summary>
        /// Shared single-source-of-truth monotonic sanitizer for any 4-point curve.
        /// </summary>
        public static void SanitizeFourPointValues(
            ref int t1, ref int p1,
            ref int t2, ref int p2,
            ref int t3, ref int p3,
            ref int t4, ref int p4)
        {
            int minPct = Variables.MinSafeDutyPercent;
            int maxPct = Variables.MaxSafeDutyPercent;

            p1 = ClampInt(p1, minPct, maxPct);
            p2 = ClampInt(p2, p1, maxPct);
            p3 = ClampInt(p3, p2, maxPct);
            p4 = ClampInt(p4, p3, maxPct);

            int step = FanProfile.MinCurveTempStepC;
            int maxTemp = FanProfile.MaxCurveTempC;
            int maxT1 = Math.Min(FanProfile.MaxIdleCurveTempC, maxTemp - ((PointCount - 1) * step));

            t1 = ClampInt(t1, FanProfile.MinCurveTempC, maxT1);
            t2 = ClampInt(t2, t1 + step, maxTemp - ((PointCount - 2) * step));
            t3 = ClampInt(t3, t2 + step, maxTemp - step);
            t4 = ClampInt(t4, t3 + step, maxTemp);
        }

        #endregion

        #region Conversion Helpers

        /// <summary>
        /// Sanitizes this configuration in-place and returns a 4-element <see cref="CurvePoint"/> array.
        /// </summary>
        public CurvePoint[] ToCurvePoints()
        {
            Sanitize();
            return new[]
            {
                new CurvePoint(T1, P1),
                new CurvePoint(T2, P2),
                new CurvePoint(T3, P3),
                new CurvePoint(T4, P4)
            };
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        #endregion
    }
}