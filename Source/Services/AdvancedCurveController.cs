using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using System.Collections.Generic;

namespace HP_Z440_FanControl.Services
{
    #region Evaluation Result DTO

    /// <summary>
    /// Evaluated per-channel duty targets (null for undetected channels) and formatted UI status.
    /// </summary>
    public sealed class CurveEvaluationResult
    {
        /// <summary>True when an advanced curve profile has been applied and evaluated.</summary>
        public bool IsActive { get; set; }

        /// <summary>Target duty percentage (%) for the CPU cooler fan, or null if undetected.</summary>
        public int? CpuDutyPercent { get; set; }

        /// <summary>Target duty percentage (%) for the Rear exhaust fan, or null if undetected.</summary>
        public int? RearDutyPercent { get; set; }

        /// <summary>Target duty percentage (%) for the Front PCIe fan, or null if undetected.</summary>
        public int? FrontDutyPercent { get; set; }

        /// <summary>Target duty percentage (%) for the shared Memory fans, or null if undetected.</summary>
        public int? MemDutyPercent { get; set; }

        /// <summary>True when persistent invalid CPU temperature reads triggered failsafe duty.</summary>
        public bool IsSensorFaultActive { get; set; }

        /// <summary>Formatted summary string for the UI curve target output label.</summary>
        public string StatusText { get; set; }
    }

    #endregion

    /// <summary>
    /// Manages independent <see cref="FanCurveEngine"/> instances (each with separate 2 °C hysteresis)
    /// for CPU, Rear, Front, and Memory fan zones in both Synced-to-CPU and Independent modes.
    /// </summary>
    public sealed class AdvancedCurveController
    {
        #region Nested Types

        private sealed class ActiveCurveSnapshot
        {
            public bool IsSyncedToCpu { get; set; }
            public CurvePoint[] CpuPoints { get; set; }
            public CurvePoint[] RearPoints { get; set; }
            public CurvePoint[] FrontPoints { get; set; }
            public CurvePoint[] MemPoints { get; set; }
        }

        #endregion

        #region Fields

        private readonly object _stateLock = new object();
        private readonly FanCurveEngine _cpuEngine = new FanCurveEngine();
        private readonly FanCurveEngine _rearEngine = new FanCurveEngine();
        private readonly FanCurveEngine _frontEngine = new FanCurveEngine();
        private readonly FanCurveEngine _memEngine = new FanCurveEngine();

        private volatile ActiveCurveSnapshot _activeSnapshot;

        #endregion

        #region Properties

        /// <summary>True when a curve configuration has been applied and is ready for evaluation.</summary>
        public bool IsApplied => _activeSnapshot != null;

        /// <summary>True when all active zones mirror the CPU curve; false when zones evaluate independently.</summary>
        public bool IsSyncedToCpu => _activeSnapshot?.IsSyncedToCpu ?? true;

        #endregion

        #region Public Methods

        /// <summary>
        /// Captures an immutable snapshot of the unified table profile, resets hysteresis atomically,
        /// and activates curve evaluation.
        /// </summary>
        public bool Apply(AdvancedCurveProfile profile)
        {
            if (profile == null)
                return false;

            profile.Sanitize();

            var snapshot = new ActiveCurveSnapshot
            {
                IsSyncedToCpu = profile.IsSyncedToCpu,
                CpuPoints = profile.GetEffectiveZonePoints(CurveZone.Cpu),
                RearPoints = profile.GetEffectiveZonePoints(CurveZone.Rear),
                FrontPoints = profile.GetEffectiveZonePoints(CurveZone.Front),
                MemPoints = profile.GetEffectiveZonePoints(CurveZone.Mem)
            };

            lock (_stateLock)
            {
                ResetAllHysteresisUnsafe();
                _activeSnapshot = snapshot;
            }

            return true;
        }

        /// <summary>
        /// Clears the active curve snapshot and resets hysteresis across all four fan zone engines.
        /// </summary>
        public void Clear()
        {
            lock (_stateLock)
            {
                _activeSnapshot = null;
                ResetAllHysteresisUnsafe();
            }
        }

        /// <summary>
        /// Resets cached temperature hysteresis across CPU, Rear, Front, and Memory curve engines.
        /// </summary>
        public void ResetAllHysteresis()
        {
            lock (_stateLock)
            {
                ResetAllHysteresisUnsafe();
            }
        }

        /// <summary>
        /// Evaluates target duty percentages for detected channels only (0, 1, 2, 3, or 4 fans).
        /// </summary>
        public CurveEvaluationResult Evaluate(
            int cpuTempC,
            bool hasCpu,
            bool hasRear,
            bool hasFront,
            bool hasMem)
        {
            lock (_stateLock)
            {
                ActiveCurveSnapshot state = _activeSnapshot;
                if (state == null)
                    return new CurveEvaluationResult { IsActive = false };

                if (!hasCpu && !hasRear && !hasFront && !hasMem)
                {
                    ResetAllHysteresisUnsafe();
                    return new CurveEvaluationResult
                    {
                        IsActive = true,
                        StatusText = "No Fans"
                    };
                }

                return state.IsSyncedToCpu
                    ? EvaluateSyncedToCpu(state, cpuTempC, hasCpu, hasRear, hasFront, hasMem)
                    : EvaluateIndependentZones(state, cpuTempC, hasCpu, hasRear, hasFront, hasMem);
            }
        }

        #endregion

        #region Evaluation Helpers

        private CurveEvaluationResult EvaluateSyncedToCpu(
            ActiveCurveSnapshot state,
            int cpuTempC,
            bool hasCpu,
            bool hasRear,
            bool hasFront,
            bool hasMem)
        {
            int sharedPct = _cpuEngine.EvaluateDutyPercent(
                cpuTempC,
                state.CpuPoints,
                Variables.MinSafeDutyPercent,
                Variables.MaxSafeDutyPercent);

            string status = _cpuEngine.IsSensorFaultActive
                ? $"Target: {sharedPct}% (Sensor Fault)"
                : $"Target: {sharedPct}%";

            return new CurveEvaluationResult
            {
                IsActive = true,
                CpuDutyPercent = hasCpu ? sharedPct : (int?)null,
                RearDutyPercent = hasRear ? sharedPct : (int?)null,
                FrontDutyPercent = hasFront ? sharedPct : (int?)null,
                MemDutyPercent = hasMem ? sharedPct : (int?)null,
                IsSensorFaultActive = _cpuEngine.IsSensorFaultActive,
                StatusText = status
            };
        }

        private CurveEvaluationResult EvaluateIndependentZones(
            ActiveCurveSnapshot state,
            int cpuTempC,
            bool hasCpu,
            bool hasRear,
            bool hasFront,
            bool hasMem)
        {
            int? cpuPct = EvaluateZoneDuty(_cpuEngine, hasCpu, cpuTempC, state.CpuPoints);
            int? rearPct = EvaluateZoneDuty(_rearEngine, hasRear, cpuTempC, state.RearPoints);
            int? frontPct = EvaluateZoneDuty(_frontEngine, hasFront, cpuTempC, state.FrontPoints);
            int? memPct = EvaluateZoneDuty(_memEngine, hasMem, cpuTempC, state.MemPoints);

            bool sensorFault =
                (hasCpu && _cpuEngine.IsSensorFaultActive) ||
                (hasRear && _rearEngine.IsSensorFaultActive) ||
                (hasFront && _frontEngine.IsSensorFaultActive) ||
                (hasMem && _memEngine.IsSensorFaultActive);

            var parts = new List<string>(4);
            if (cpuPct.HasValue) parts.Add($"C:{cpuPct.Value}%");
            if (rearPct.HasValue) parts.Add($"R:{rearPct.Value}%");
            if (frontPct.HasValue) parts.Add($"F:{frontPct.Value}%");
            if (memPct.HasValue) parts.Add($"M:{memPct.Value}%");

            string summary = string.Join(" ", parts);
            string status = sensorFault ? $"{summary} (Fault)" : summary;

            return new CurveEvaluationResult
            {
                IsActive = true,
                CpuDutyPercent = cpuPct,
                RearDutyPercent = rearPct,
                FrontDutyPercent = frontPct,
                MemDutyPercent = memPct,
                IsSensorFaultActive = sensorFault,
                StatusText = status
            };
        }

        private static int? EvaluateZoneDuty(
            FanCurveEngine engine,
            bool isDetected,
            int cpuTempC,
            CurvePoint[] points)
        {
            if (!isDetected)
            {
                engine.ResetHysteresis();
                return null;
            }

            return engine.EvaluateDutyPercent(
                cpuTempC,
                points,
                Variables.MinSafeDutyPercent,
                Variables.MaxSafeDutyPercent);
        }

        private void ResetAllHysteresisUnsafe()
        {
            _cpuEngine.ResetHysteresis();
            _rearEngine.ResetHysteresis();
            _frontEngine.ResetHysteresis();
            _memEngine.ResetHysteresis();
        }

        #endregion
    }
}