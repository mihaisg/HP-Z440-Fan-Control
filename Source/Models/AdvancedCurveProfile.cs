using System.Runtime.Serialization;

namespace HP_Z440_FanControl.Models
{
    /// <summary>
    /// Controllable HP Z440 PWM fan zones for the unified custom curve table.
    /// </summary>
    public enum CurveZone
    {
        Cpu = 0,
        Rear = 1,
        Front = 2,
        Mem = 3
    }

    /// <summary>
    /// Profile model for the unified 4-row custom curve table (Point | Temp | CPU | Rear | Front | Mem)
    /// and "Sync all fans to CPU" toggle.
    /// </summary>
    [DataContract]
    public sealed class AdvancedCurveProfile
    {
        #region Properties

        /// <summary>When true, Rear, Front, and Memory mirror the CPU column.</summary>
        [DataMember]
        public bool IsSyncedToCpu { get; set; }

        [DataMember] public int T1 { get; set; }
        [DataMember] public int T2 { get; set; }
        [DataMember] public int T3 { get; set; }
        [DataMember] public int T4 { get; set; }

        [DataMember] public ChannelCurveConfig CpuCurve { get; set; }
        [DataMember] public ChannelCurveConfig RearCurve { get; set; }
        [DataMember] public ChannelCurveConfig FrontCurve { get; set; }
        [DataMember] public ChannelCurveConfig MemCurve { get; set; }

        #endregion

        #region Construction & Serialization Guards

        public AdvancedCurveProfile()
        {
            ResetDefaults();
        }

        public void ResetDefaults()
        {
            IsSyncedToCpu = true;

            T1 = FanProfile.DefaultCurveT1;
            T2 = FanProfile.DefaultCurveT2;
            T3 = FanProfile.DefaultCurveT3;
            T4 = FanProfile.DefaultCurveT4;

            CpuCurve = new ChannelCurveConfig();
            RearCurve = new ChannelCurveConfig();
            FrontCurve = new ChannelCurveConfig();
            MemCurve = new ChannelCurveConfig();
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
        /// Enforces strictly ascending shared temperatures (T1 &lt; T2 &lt; T3 &lt; T4),
        /// aligns all four channel configs to those temperatures, and enforces monotonic duties (5%–100%).
        /// </summary>
        public void Sanitize()
        {
            if (CpuCurve == null) CpuCurve = new ChannelCurveConfig();
            if (RearCurve == null) RearCurve = new ChannelCurveConfig();
            if (FrontCurve == null) FrontCurve = new ChannelCurveConfig();
            if (MemCurve == null) MemCurve = new ChannelCurveConfig();

            int t1 = T1, p1 = CpuCurve.P1;
            int t2 = T2, p2 = CpuCurve.P2;
            int t3 = T3, p3 = CpuCurve.P3;
            int t4 = T4, p4 = CpuCurve.P4;

            ChannelCurveConfig.SanitizeFourPointValues(ref t1, ref p1, ref t2, ref p2, ref t3, ref p3, ref t4, ref p4);

            T1 = t1; T2 = t2; T3 = t3; T4 = t4;
            CpuCurve.P1 = p1; CpuCurve.P2 = p2; CpuCurve.P3 = p3; CpuCurve.P4 = p4;

            AlignChannelAxes(CpuCurve);
            AlignChannelAxes(RearCurve);
            AlignChannelAxes(FrontCurve);
            AlignChannelAxes(MemCurve);

        }

        private void AlignChannelAxes(ChannelCurveConfig cfg)
        {
            cfg.T1 = T1;
            cfg.T2 = T2;
            cfg.T3 = T3;
            cfg.T4 = T4;
            cfg.Sanitize();
        }

        #endregion

        #region Zone Accessors

        public ChannelCurveConfig GetZoneConfig(CurveZone zone)
        {
            switch (zone)
            {
                case CurveZone.Cpu: return CpuCurve ?? (CpuCurve = new ChannelCurveConfig());
                case CurveZone.Rear: return RearCurve ?? (RearCurve = new ChannelCurveConfig());
                case CurveZone.Front: return FrontCurve ?? (FrontCurve = new ChannelCurveConfig());
                case CurveZone.Mem: return MemCurve ?? (MemCurve = new ChannelCurveConfig());
                default: return CpuCurve ?? (CpuCurve = new ChannelCurveConfig());
            }
        }

        public CurvePoint[] GetEffectiveZonePoints(CurveZone zone)
        {
            Sanitize();
            return IsSyncedToCpu
                ? CpuCurve.ToCurvePoints()
                : GetZoneConfig(zone).ToCurvePoints();
        }

        #endregion
    }
}