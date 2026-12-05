using HP_Z440_FanControl.Helpers;

namespace HP_Z440_FanControl.Models
{
    /// <summary>
    /// Live temperature, tachometer RPM, and PWM register snapshot for the HP Z440.
    /// </summary>
    public sealed class Z440Telemetry
    {
        #region Constants

        private const byte CoupleCpuBit = 0x01;
        private const byte CoupleFrontBit = 0x02;

        #endregion

        #region Thermal Sensors (°C)

        /// <summary>NPCD379H Page 0 [0x50] CPU temperature in °C (0 if unavailable/invalid).</summary>
        public int CpuTempC { get; set; }

        /// <summary>NPCD379H Page 0 [0x54] ambient temperature in °C (0 if unavailable/invalid).</summary>
        public int AmbientTempC { get; set; }

        #endregion

        #region Fan Tachometers (RPM)

        /// <summary>CPU cooler fan speed in RPM (0 if disconnected/stopped).</summary>
        public int RpmCpu { get; set; }

        /// <summary>Rear exhaust fan speed in RPM (0 if disconnected/stopped).</summary>
        public int RpmRear { get; set; }

        /// <summary>Front PCIe fan speed in RPM (0 if disconnected/stopped).</summary>
        public int RpmFront { get; set; }

        /// <summary>Memory Fan 1 speed in RPM (0 if disconnected/stopped).</summary>
        public int RpmMem1 { get; set; }

        /// <summary>Memory Fan 2 speed in RPM (0 if disconnected/stopped).</summary>
        public int RpmMem2 { get; set; }

        #endregion

        #region Raw PWM Registers (Page 1)

        /// <summary>Raw PWM byte for CPU cooler [0x98].</summary>
        public byte PwmCpu { get; set; }

        /// <summary>Raw PWM byte for Rear exhaust [0x9C].</summary>
        public byte PwmRear { get; set; }

        /// <summary>Raw PWM byte for Front PCIe [0x9D].</summary>
        public byte PwmFront { get; set; }

        /// <summary>Raw PWM byte for Memory fans 1 &amp; 2 [0x9A].</summary>
        public byte PwmMem { get; set; }

        /// <summary>Raw Rear cross-channel coupling mask [0xA9] (0x03 = BIOS coupled, 0x00 = unlinked).</summary>
        public byte RearCoupleMask { get; set; }

        #endregion

        #region Computed State & Formatting

        /// <summary>
        /// True when any HP BIOS cross-channel coupling bit (0x01 CPU / 0x02 Front) is active on Page 1 [0xA9].
        /// </summary>
        public bool IsBiosCoupled =>
            RearCoupleMask != Variables.InvalidBusReadByte &&
            (RearCoupleMask & Variables.RearCoupleBios) != 0;

        /// <summary>True when the CPU cooler tachometer reports a spinning fan.</summary>
        public bool HasCpuFan => RpmCpu > 0;

        /// <summary>True when the Rear exhaust tachometer reports a spinning fan.</summary>
        public bool HasRearFan => RpmRear > 0;

        /// <summary>True when the Front chassis tachometer reports a spinning fan.</summary>
        public bool HasFrontFan => RpmFront > 0;

        /// <summary>True when Memory Fan 1 reports a spinning fan.</summary>
        public bool HasMem1Fan => RpmMem1 > 0;

        /// <summary>True when Memory Fan 2 reports a spinning fan.</summary>
        public bool HasMem2Fan => RpmMem2 > 0;

        /// <summary>True when at least one Memory fan is detected on the shared 0x9A PWM channel.</summary>
        public bool HasAnyMemFan => HasMem1Fan || HasMem2Fan;

        /// <summary>True when at least one tachometer channel reports a spinning fan.</summary>
        public bool HasAnyFan => HasCpuFan || HasRearFan || HasFrontFan || HasAnyMemFan;

        /// <summary>
        /// Effective rear exhaust duty: independent (PwmRear) when Page 1 [0xA9] is unlinked,
        /// or max(Rear, coupled channels) when HP BIOS coupling bits are active (ignoring 0xFF bus reads).
        /// </summary>
        public byte EffectiveRearPwm
        {
            get
            {
                if (!IsBiosCoupled)
                    return PwmRear;

                byte effective = PwmRear == Variables.InvalidBusReadByte ? (byte)0 : PwmRear;

                if ((RearCoupleMask & CoupleCpuBit) != 0 &&
                    PwmCpu != Variables.InvalidBusReadByte &&
                    PwmCpu > effective)
                {
                    effective = PwmCpu;
                }

                if ((RearCoupleMask & CoupleFrontBit) != 0 &&
                    PwmFront != Variables.InvalidBusReadByte &&
                    PwmFront > effective)
                {
                    effective = PwmFront;
                }

                return effective == 0 ? PwmRear : effective;
            }
        }

        /// <summary>
        /// Returns a single-line diagnostic summary of temperatures, fan RPMs, and BIOS coupling state.
        /// </summary>
        public override string ToString() =>
            $"CPU:{CpuTempC}°C Amb:{AmbientTempC}°C | RPM[CPU:{RpmCpu} Rear:{RpmRear} Front:{RpmFront} Mem:{RpmMem1}/{RpmMem2}] | Coupled:{IsBiosCoupled}";

        #endregion
    }
}