using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace HP_Z440_FanControl.Services
{
    #region Result DTOs

    /// <summary>
    /// Snapshot returned after a completed hardware telemetry and custom curve poll cycle.
    /// </summary>
    public sealed class PollCycleResult
    {
        /// <summary>Filtered hardware telemetry captured during the poll cycle.</summary>
        public Z440Telemetry Telemetry { get; set; }

        /// <summary>Last valid ambient temperature in °C.</summary>
        public int AmbientTempC { get; set; }

        /// <summary>Status string for the active custom curve, or null when not running a curve.</summary>
        public string CurveStatusText { get; set; }

        /// <summary>True when the 85 °C emergency thermal override is actively forcing 100% duty.</summary>
        public bool IsEmergencyOverrideActive { get; set; }

        /// <summary>True when Manual Mode re-unlinked 0xA9 and reapplied speeds (e.g. after Sleep/Hibernate).</summary>
        public bool ManualReappliedAfterWake { get; set; }
    }

    /// <summary>
    /// Result of an atomic multi-channel manual PWM apply across detected fans only.
    /// </summary>
    public sealed class ManualApplyResult
    {
        /// <summary>Raw PWM byte written to CPU channel [0x98], or null if skipped/failed.</summary>
        public byte? CpuByte { get; set; }

        /// <summary>Raw PWM byte written to Rear channel [0x9C], or null if skipped/failed.</summary>
        public byte? RearByte { get; set; }

        /// <summary>Raw PWM byte written to Front channel [0x9D], or null if skipped/failed.</summary>
        public byte? FrontByte { get; set; }

        /// <summary>Raw PWM byte written to shared Memory channel [0x9A], or null if skipped/failed.</summary>
        public byte? MemByte { get; set; }

        /// <summary>True when at least one detected fan channel was successfully updated.</summary>
        public bool AnyApplied =>
            CpuByte.HasValue || RearByte.HasValue || FrontByte.HasValue || MemByte.HasValue;
    }

    #endregion

    /// <summary>
    /// Coordinates thread-safe hardware polling, transient RPM filtering, operating mode transitions,
    /// manual PWM writes, custom curve execution, and race-free BIOS restoration on shutdown.
    /// </summary>
    public sealed class FanControlService : IDisposable
    {
        #region Constants

        private const int MaxTransientZeroStreaks = 2;
        private const int ShutdownGateTimeoutMs = 1500;

        #endregion

        #region Fields

        private readonly object _curveStateLock = new object();
        private readonly FanCurveEngine _curveEngine = new FanCurveEngine();
        private readonly AdvancedCurveController _advancedCurve = new AdvancedCurveController();
        private readonly CurveHistoryBuffer _curveHistory = new CurveHistoryBuffer();
        private readonly SemaphoreSlim _hardwareGate = new SemaphoreSlim(1, 1);

        private volatile bool _isShuttingDown;
        private volatile bool _isCurveApplied;
        private volatile bool _pendingManualReapply;
        private volatile bool _emergencyBoostActive;
        private volatile int _currentMode = (int)FanControlMode.BiosAuto;
        private volatile int _cachedAmbientTempC;
        private volatile Z440Telemetry _lastTelemetry;

        private CurvePoint[] _appliedCurvePoints;
        private CurveMemoryMode _appliedCurveMemMode = CurveMemoryMode.FixedPercent;
        private int _appliedCurveMemPercent = Variables.MinSafeDutyPercent;

        private byte? _biosSyncCpuByte;
        private byte? _biosSyncRearByte;
        private byte? _biosSyncFrontByte;
        private byte? _biosSyncMemByte;

        private byte? _manualCpuByte;
        private byte? _manualRearByte;
        private byte? _manualFrontByte;
        private byte? _manualMemByte;

        private int _zeroStreakCpu;
        private int _zeroStreakRear;
        private int _zeroStreakFront;
        private int _zeroStreakMem1;
        private int _zeroStreakMem2;

        #endregion

        #region Properties

        /// <summary>Currently active fan control mode.</summary>
        public FanControlMode CurrentMode
        {
            get => (FanControlMode)_currentMode;
            private set => _currentMode = (int)value;
        }

        /// <summary>Most recent filtered telemetry snapshot, or null before the first poll.</summary>
        public Z440Telemetry LastTelemetry
        {
            get => _lastTelemetry;
            private set => _lastTelemetry = value;
        }

        /// <summary>Last valid non-zero ambient temperature reading (°C).</summary>
        public int CachedAmbientTempC
        {
            get => _cachedAmbientTempC;
            private set => _cachedAmbientTempC = value;
        }

        /// <summary>True when the 85 °C emergency thermal override is currently active.</summary>
        public bool IsEmergencyOverrideActive => _emergencyBoostActive;

        /// <summary>True when a spinning CPU cooler tachometer has been detected.</summary>
        public bool DetectedCpuFan { get; private set; }

        /// <summary>True when a spinning Rear exhaust tachometer has been detected.</summary>
        public bool DetectedRearFan { get; private set; }

        /// <summary>True when a spinning Front PCIe tachometer has been detected.</summary>
        public bool DetectedFrontFan { get; private set; }

        /// <summary>True when a spinning Memory Fan 1 tachometer has been detected.</summary>
        public bool DetectedMem1Fan { get; private set; }

        /// <summary>True when a spinning Memory Fan 2 tachometer has been detected.</summary>
        public bool DetectedMem2Fan { get; private set; }

        /// <summary>True when at least one Memory fan is detected on the shared 0x9A PWM channel.</summary>
        public bool DetectedAnyMemFan => DetectedMem1Fan || DetectedMem2Fan;

        /// <summary>True when at least one controllable fan channel has been detected.</summary>
        public bool DetectedAnyFan => DetectedCpuFan || DetectedRearFan || DetectedFrontFan || DetectedAnyMemFan;

        #endregion

        #region Constructor & Lifecycle

        /// <summary>
        /// Initializes the fan control service and subscribes to Windows power resume notifications.
        /// </summary>
        public FanControlService()
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume &&
                CurrentMode == FanControlMode.Manual &&
                !_isShuttingDown)
            {
                _pendingManualReapply = true;
            }
        }

        #endregion

        #region Polling & Curve Execution

        /// <summary>
        /// Clears all recorded temperature and fan RPM samples from the live graph history buffer.
        /// </summary>
        public void ClearCurveHistory() =>
            _curveHistory.Clear();

        /// <summary>
        /// Returns a thread-safe snapshot of recent CPU temp and per-channel duty samples for the Live Graph.
        /// </summary>
        public IReadOnlyList<CurveHistorySample> GetCurveHistorySnapshot() =>
            _curveHistory.GetSnapshot();

        /// <summary>
        /// Returns the live or boot-captured HP BIOS Memory fan duty percentage (5%–100%).
        /// </summary>
        public int GetBiosDefaultMemPercent()
        {
            byte raw = _biosSyncMemByte ?? Z440Hardware.FactoryMem;
            return ClampDuty(FanCurveEngine.PwmByteToPercent(raw, Variables.RegPwmMem));
        }

        /// <summary>
        /// Polls all sensors/tachometers and applies the custom curve only after Apply is clicked.
        /// Returns null if a previous poll/command is in progress (when <paramref name="waitForGate"/> is false) or shutting down.
        /// </summary>
        public async Task<PollCycleResult> PollAsync(bool waitForGate = false)
        {
            if (_isShuttingDown)
                return null;

            if (waitForGate)
            {
                await _hardwareGate.WaitAsync();
            }
            else if (!_hardwareGate.Wait(0))
            {
                return null;
            }

            try
            {
                if (_isShuttingDown)
                    return null;

                Z440Telemetry snap = await Task.Run(() => Z440Hardware.PollAll());
                if (snap == null)
                    return null;

                FilterTransientZeroRpms(snap);
                UpdateDetectedFans(snap);

                if (snap.AmbientTempC > 0)
                    CachedAmbientTempC = snap.AmbientTempC;

                if (CurrentMode == FanControlMode.BiosAuto && snap.IsBiosCoupled)
                    CacheLiveBiosBytes(snap);

                bool emergencyActive = await TryEnforceEmergencyThermalCeilingAsync(snap);
                bool manualReapplied = false;
                string curveStatus = null;

                if (emergencyActive)
                {
                    if (CurrentMode == FanControlMode.CustomCurve && _isCurveApplied)
                        curveStatus = $"EMERGENCY: 100% ({snap.CpuTempC}°C)";
                }
                else
                {
                    manualReapplied = await TryReapplyManualIfNeededAsync(snap);
                    curveStatus = await TryApplyCustomCurveAsync(snap);
                }

                LastTelemetry = snap;
                RecordHistorySample(snap);

                return new PollCycleResult
                {
                    Telemetry = snap,
                    AmbientTempC = CachedAmbientTempC,
                    CurveStatusText = curveStatus,
                    IsEmergencyOverrideActive = emergencyActive,
                    ManualReappliedAfterWake = manualReapplied
                };
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Enforces automatic 100% emergency cooling on detected fans when CPU temp reaches 85 °C
        /// (releasing at &lt;= 81 °C) in Manual or Custom Curve mode.
        /// </summary>
        private async Task<bool> TryEnforceEmergencyThermalCeilingAsync(Z440Telemetry snap)
        {
            if (CurrentMode == FanControlMode.BiosAuto || !DetectedAnyFan || _isShuttingDown)
            {
                _emergencyBoostActive = false;
                return false;
            }

            if (snap.CpuTempC >= Variables.EmergencyCpuTempC)
            {
                _emergencyBoostActive = true;
            }
            else if (_emergencyBoostActive &&
                     snap.CpuTempC > 0 &&
                     snap.CpuTempC <= Variables.EmergencyReleaseTempC)
            {
                _emergencyBoostActive = false;
                if (CurrentMode == FanControlMode.Manual)
                    _pendingManualReapply = true;
            }

            if (!_emergencyBoostActive)
                return false;

            byte? cpuByte = DetectedCpuFan ? FanCurveEngine.PercentToPwmByte(Variables.MaxSafeDutyPercent, Variables.RegPwmCpu) : (byte?)null;
            byte? rearByte = DetectedRearFan ? FanCurveEngine.PercentToPwmByte(Variables.MaxSafeDutyPercent, Variables.RegPwmRear) : (byte?)null;
            byte? frontByte = DetectedFrontFan ? FanCurveEngine.PercentToPwmByte(Variables.MaxSafeDutyPercent, Variables.RegPwmFront) : (byte?)null;
            byte? memByte = DetectedAnyMemFan ? FanCurveEngine.PercentToPwmByte(Variables.MaxSafeDutyPercent, Variables.RegPwmMem) : (byte?)null;

            if (NeedsHardwareWrite(snap, cpuByte, rearByte, frontByte, memByte))
                await WriteSelectedPwmsWithFallbackAsync(snap, cpuByte, rearByte, frontByte, memByte);

            return true;
        }

        /// <summary>
        /// Re-unlinks 0xA9 and restores saved manual PWM targets on detected fans if Sleep/Hibernate
        /// reset the EC back to BIOS Auto (0x03) or after an emergency thermal boost releases.
        /// </summary>
        private async Task<bool> TryReapplyManualIfNeededAsync(Z440Telemetry snap)
        {
            if (CurrentMode != FanControlMode.Manual || !DetectedAnyFan || _isShuttingDown)
                return false;

            if (!_pendingManualReapply && !snap.IsBiosCoupled)
                return false;

            byte? cpuByte = DetectedCpuFan ? _manualCpuByte : null;
            byte? rearByte = DetectedRearFan ? _manualRearByte : null;
            byte? frontByte = DetectedFrontFan ? _manualFrontByte : null;
            byte? memByte = DetectedAnyMemFan ? _manualMemByte : null;

            _pendingManualReapply = false;

            if (!cpuByte.HasValue && !rearByte.HasValue && !frontByte.HasValue && !memByte.HasValue)
                return false;

            await WriteSelectedPwmsWithFallbackAsync(snap, cpuByte, rearByte, frontByte, memByte);
            return true;
        }

        /// <summary>
        /// Evaluates and writes the active 4-point custom curve to detected fans only (0–4 channels).
        /// </summary>
        private Task<string> TryApplyCustomCurveAsync(Z440Telemetry snap)
        {
            bool useAdvanced;
            lock (_curveStateLock)
            {
                if (CurrentMode != FanControlMode.CustomCurve || !_isCurveApplied || _isShuttingDown)
                    return Task.FromResult<string>(null);

                useAdvanced = _advancedCurve.IsApplied;
            }

            return useAdvanced
                ? EvaluateAdvancedCurveAsync(snap)
                : EvaluateLegacyCurveAsync(snap);
        }

        private async Task<string> EvaluateAdvancedCurveAsync(Z440Telemetry snap)
        {
            CurveEvaluationResult eval;
            lock (_curveStateLock)
            {
                if (CurrentMode != FanControlMode.CustomCurve || !_isCurveApplied || _isShuttingDown || !_advancedCurve.IsApplied)
                    return null;

                eval = _advancedCurve.Evaluate(
                    snap.CpuTempC,
                    DetectedCpuFan,
                    DetectedRearFan,
                    DetectedFrontFan,
                    DetectedAnyMemFan);
            }

            if (!eval.IsActive)
                return null;

            byte? advCpuByte = eval.CpuDutyPercent.HasValue
                ? FanCurveEngine.PercentToPwmByte(eval.CpuDutyPercent.Value, Variables.RegPwmCpu)
                : (byte?)null;
            byte? advRearByte = eval.RearDutyPercent.HasValue
                ? FanCurveEngine.PercentToPwmByte(eval.RearDutyPercent.Value, Variables.RegPwmRear)
                : (byte?)null;
            byte? advFrontByte = eval.FrontDutyPercent.HasValue
                ? FanCurveEngine.PercentToPwmByte(eval.FrontDutyPercent.Value, Variables.RegPwmFront)
                : (byte?)null;
            byte? advMemByte = eval.MemDutyPercent.HasValue
                ? FanCurveEngine.PercentToPwmByte(eval.MemDutyPercent.Value, Variables.RegPwmMem)
                : (byte?)null;

            if (NeedsHardwareWrite(snap, advCpuByte, advRearByte, advFrontByte, advMemByte) &&
                CurrentMode == FanControlMode.CustomCurve &&
                _isCurveApplied &&
                !_isShuttingDown)
            {
                await WriteSelectedPwmsWithFallbackAsync(snap, advCpuByte, advRearByte, advFrontByte, advMemByte);
            }

            return eval.StatusText;
        }

        private async Task<string> EvaluateLegacyCurveAsync(Z440Telemetry snap)
        {
            int targetPct;
            CurveMemoryMode memMode;
            int memFixedPct;
            bool isSensorFault;

            lock (_curveStateLock)
            {
                if (CurrentMode != FanControlMode.CustomCurve || !_isCurveApplied || _isShuttingDown || _appliedCurvePoints == null)
                    return null;

                if (!DetectedAnyFan)
                    return "No Fans";

                targetPct = _curveEngine.EvaluateDutyPercent(
                    snap.CpuTempC,
                    _appliedCurvePoints,
                    Variables.MinSafeDutyPercent,
                    Variables.MaxSafeDutyPercent);

                memMode = _appliedCurveMemMode;
                memFixedPct = _appliedCurveMemPercent;
                isSensorFault = _curveEngine.IsSensorFaultActive;
            }

            byte? cpuByte = DetectedCpuFan ? FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmCpu) : (byte?)null;
            byte? rearByte = DetectedRearFan ? FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmRear) : (byte?)null;
            byte? frontByte = DetectedFrontFan ? FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmFront) : (byte?)null;
            byte? memByte = null;

            if (DetectedAnyMemFan)
            {
                memByte = memMode == CurveMemoryMode.FixedPercent
                    ? ResolveManualPwmByte(memFixedPct, Variables.RegPwmMem, _biosSyncMemByte)
                    : FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmMem);
            }

            if (NeedsHardwareWrite(snap, cpuByte, rearByte, frontByte, memByte) &&
                CurrentMode == FanControlMode.CustomCurve &&
                _isCurveApplied &&
                !_isShuttingDown)
            {
                await WriteSelectedPwmsWithFallbackAsync(snap, cpuByte, rearByte, frontByte, memByte);
            }

            string memSuffix = (DetectedAnyMemFan && memMode == CurveMemoryMode.FixedPercent)
                ? $" | Mem: {memFixedPct}%"
                : string.Empty;

            return isSensorFault
                ? $"Target: {targetPct}%{memSuffix} (Sensor Fault)"
                : $"Target: {targetPct}%{memSuffix}";
        }

        #endregion

        #region Operating Mode & Manual PWM Commands

        /// <summary>
        /// Switches to HP factory BIOS Auto mode and restores captured idle floors and coupling.
        /// </summary>
        public async Task<bool> SetBiosAutoAsync()
        {
            if (_isShuttingDown || CurrentMode == FanControlMode.BiosAuto)
                return false;

            await _hardwareGate.WaitAsync();
            try
            {
                if (_isShuttingDown)
                    return false;

                lock (_curveStateLock)
                {
                    _isCurveApplied = false;
                    _appliedCurvePoints = null;
                    _advancedCurve.Clear();
                    CurrentMode = FanControlMode.BiosAuto;
                    _curveEngine.ResetHysteresis();
                }

                _emergencyBoostActive = false;
                _pendingManualReapply = false;

                await Task.Run(() => Z440Hardware.RestoreBiosDefaults());

                Z440Telemetry telemetry = LastTelemetry;
                if (telemetry != null)
                {
                    telemetry.PwmCpu = Z440Hardware.FactoryCpu;
                    telemetry.PwmRear = Z440Hardware.FactoryRear;
                    telemetry.PwmFront = Z440Hardware.FactoryFront;
                    telemetry.PwmMem = Z440Hardware.FactoryMem;
                    telemetry.RearCoupleMask = Variables.RearCoupleBios;
                    CacheLiveBiosBytes(telemetry);
                }

                return true;
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Commits an <see cref="AdvancedCurveProfile"/> (unified 4-row table) and activates per-zone curve execution.
        /// </summary>
        public bool ApplyAdvancedCurve(AdvancedCurveProfile profile)
        {
            if (_isShuttingDown || profile == null)
                return false;

            lock (_curveStateLock)
            {
                if (_isShuttingDown || !_advancedCurve.Apply(profile))
                    return false;

                _appliedCurvePoints = null;
                CurrentMode = FanControlMode.CustomCurve;
                _isCurveApplied = true;
                return true;
            }
        }

        /// <summary>
        /// Commits a defensive copy of the 4-point curve parameters and Memory fan behavior,
        /// then activates live curve execution.
        /// </summary>
        public bool ApplyCustomCurve(
            CurvePoint[] curvePoints,
            CurveMemoryMode memMode = CurveMemoryMode.FixedPercent,
            int memPercent = Variables.MinSafeDutyPercent)
        {
            if (_isShuttingDown || curvePoints == null || curvePoints.Length == 0)
                return false;

            var clonedPoints = (CurvePoint[])curvePoints.Clone();
            CurveMemoryMode validMemMode = Enum.IsDefined(typeof(CurveMemoryMode), memMode)
                ? memMode
                : CurveMemoryMode.FixedPercent;
            int clampedMemPercent = ClampDuty(memPercent);

            lock (_curveStateLock)
            {
                if (_isShuttingDown)
                    return false;

                _advancedCurve.Clear();
                _appliedCurvePoints = clonedPoints;
                _appliedCurveMemMode = validMemMode;
                _appliedCurveMemPercent = clampedMemPercent;
                CurrentMode = FanControlMode.CustomCurve;
                _isCurveApplied = true;
                _curveEngine.ResetHysteresis();
                return true;
            }
        }

        /// <summary>
        /// Atomically unlinks 0xA9 and writes manual PWM speeds to detected fans only (0–4 channels)
        /// inside a single EC lock and host-write commit.
        /// </summary>
        public async Task<ManualApplyResult> ApplyAllManualAsync(int cpuPct, int rearPct, int frontPct, int memPct)
        {
            var result = new ManualApplyResult();
            if (_isShuttingDown || !DetectedAnyFan)
                return result;

            cpuPct = ClampDuty(cpuPct);
            rearPct = ClampDuty(rearPct);
            frontPct = ClampDuty(frontPct);
            memPct = ClampDuty(memPct);

            await _hardwareGate.WaitAsync();
            try
            {
                if (_isShuttingDown || !DetectedAnyFan)
                    return result;

                byte? bCpu = DetectedCpuFan
                    ? ResolveManualPwmByte(cpuPct, Variables.RegPwmCpu, _biosSyncCpuByte)
                    : (byte?)null;
                byte? bRear = DetectedRearFan
                    ? ResolveManualPwmByte(rearPct, Variables.RegPwmRear, _biosSyncRearByte)
                    : (byte?)null;
                byte? bFront = DetectedFrontFan
                    ? ResolveManualPwmByte(frontPct, Variables.RegPwmFront, _biosSyncFrontByte)
                    : (byte?)null;
                byte? bMem = DetectedAnyMemFan
                    ? ResolveManualPwmByte(memPct, Variables.RegPwmMem, _biosSyncMemByte)
                    : (byte?)null;

                if (!bCpu.HasValue && !bRear.HasValue && !bFront.HasValue && !bMem.HasValue)
                    return result;

                Z440Telemetry telemetry = LastTelemetry;
                bool hardwareMatches = telemetry != null &&
                    !NeedsHardwareWrite(telemetry, bCpu, bRear, bFront, bMem);

                if (hardwareMatches)
                {
                    result.CpuByte = bCpu;
                    result.RearByte = bRear;
                    result.FrontByte = bFront;
                    result.MemByte = bMem;
                }
                else
                {
                    result = await WriteSelectedPwmsWithFallbackAsync(telemetry, bCpu, bRear, bFront, bMem);
                }

                if (result.AnyApplied)
                {
                    lock (_curveStateLock)
                    {
                        _isCurveApplied = false;
                        _appliedCurvePoints = null;
                        _advancedCurve.Clear();
                        CurrentMode = FanControlMode.Manual;
                    }

                    _pendingManualReapply = false;

                    if (result.CpuByte.HasValue) _manualCpuByte = result.CpuByte;
                    if (result.RearByte.HasValue) _manualRearByte = result.RearByte;
                    if (result.FrontByte.HasValue) _manualFrontByte = result.FrontByte;
                    if (result.MemByte.HasValue) _manualMemByte = result.MemByte;
                }

                return result;
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Writes a single manual PWM channel within [MinSafeDutyPercent, MaxSafeDutyPercent].
        /// Returns the raw PWM byte written, or null if unchanged, invalid, or undetected.
        /// </summary>
        public async Task<byte?> ApplySingleChannelAsync(byte regOffset, int percent)
        {
            if (_isShuttingDown || !Variables.IsValidPwmRegister(regOffset))
                return null;

            percent = ClampDuty(percent);

            await _hardwareGate.WaitAsync();
            try
            {
                if (_isShuttingDown)
                    return null;

                Z440Telemetry telemetry = LastTelemetry;
                if (telemetry != null && !IsChannelDetected(regOffset))
                    return null;

                byte rawByte = ResolveManualPwmByte(percent, regOffset, GetSyncedBiosByte(regOffset));

                if (telemetry != null &&
                    CurrentMode == FanControlMode.Manual &&
                    GetCurrentChannelByte(telemetry, regOffset) == rawByte &&
                    !telemetry.IsBiosCoupled)
                {
                    CacheManualTargetByte(regOffset, rawByte);
                    return rawByte;
                }

                try
                {
                    await Task.Run(() => Z440Hardware.SetSinglePwm(regOffset, rawByte));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"SetSinglePwm(0x{regOffset:X2}) failed: {ex.Message}");
                    return null;
                }

                lock (_curveStateLock)
                {
                    _isCurveApplied = false;
                    _appliedCurvePoints = null;
                    _advancedCurve.Clear();
                    CurrentMode = FanControlMode.Manual;
                }

                _pendingManualReapply = false;
                CacheManualTargetByte(regOffset, rawByte);

                if (telemetry != null)
                {
                    switch (regOffset)
                    {
                        case Variables.RegPwmCpu: telemetry.PwmCpu = rawByte; break;
                        case Variables.RegPwmRear: telemetry.PwmRear = rawByte; break;
                        case Variables.RegPwmFront: telemetry.PwmFront = rawByte; break;
                        case Variables.RegPwmMem: telemetry.PwmMem = rawByte; break;
                    }
                    telemetry.RearCoupleMask = Variables.RearCoupleUnlinked;
                }

                return rawByte;
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        #endregion

        #region Shutdown & Disposal

        /// <summary>
        /// Blocks any further PWM overrides, waits briefly for any in-flight EC poll to finish,
        /// and restores HP BIOS factory defaults without throwing during application teardown.
        /// </summary>
        public void StopAndRestoreBios()
        {
            _isShuttingDown = true;
            _emergencyBoostActive = false;

            lock (_curveStateLock)
            {
                _isCurveApplied = false;
                _appliedCurvePoints = null;
                _advancedCurve.Clear();
            }

            try
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PowerModeChanged unsubscribe failed: {ex.Message}");
            }

            bool entered = false;
            try
            {
                entered = _hardwareGate.Wait(ShutdownGateTimeoutMs);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Shutdown gate wait failed: {ex.Message}");
            }

            try
            {
                App.TryRestoreBiosOnce();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Shutdown BIOS restore failed: {ex.Message}");
            }
            finally
            {
                if (entered)
                {
                    try
                    {
                        _hardwareGate.Release();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Shutdown gate release failed: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Stops hardware control, restores HP BIOS defaults, and releases service synchronization resources.
        /// </summary>
        public void Dispose()
        {
            StopAndRestoreBios();

            try
            {
                _hardwareGate.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"FanControlService semaphore dispose failed: {ex.Message}");
            }
        }

        #endregion

        #region Hardware & Telemetry Helpers

        private void RecordHistorySample(Z440Telemetry snap)
        {
            if (snap == null)
                return;

            _curveHistory.Record(new CurveHistorySample
            {
                TimestampUtc = DateTime.UtcNow,
                CpuTempC = snap.CpuTempC,
                CpuDutyPercent = DetectedCpuFan
                    ? FanCurveEngine.PwmByteToPercent(snap.PwmCpu, Variables.RegPwmCpu)
                    : (int?)null,
                RearDutyPercent = DetectedRearFan
                    ? FanCurveEngine.PwmByteToPercent(snap.EffectiveRearPwm, Variables.RegPwmRear)
                    : (int?)null,
                FrontDutyPercent = DetectedFrontFan
                    ? FanCurveEngine.PwmByteToPercent(snap.PwmFront, Variables.RegPwmFront)
                    : (int?)null,
                MemDutyPercent = DetectedAnyMemFan
                    ? FanCurveEngine.PwmByteToPercent(snap.PwmMem, Variables.RegPwmMem)
                    : (int?)null,
                RpmCpu = DetectedCpuFan ? snap.RpmCpu : (int?)null,
                RpmRear = DetectedRearFan ? snap.RpmRear : (int?)null,
                RpmFront = DetectedFrontFan ? snap.RpmFront : (int?)null,
                RpmMem1 = DetectedMem1Fan ? snap.RpmMem1 : (int?)null,
                RpmMem2 = DetectedMem2Fan ? snap.RpmMem2 : (int?)null
            });
        }

        private void UpdateDetectedFans(Z440Telemetry snap)
        {
            if (snap == null)
                return;

            if (snap.RpmCpu > 0) DetectedCpuFan = true;
            if (snap.RpmRear > 0) DetectedRearFan = true;
            if (snap.RpmFront > 0) DetectedFrontFan = true;
            if (snap.RpmMem1 > 0) DetectedMem1Fan = true;
            if (snap.RpmMem2 > 0) DetectedMem2Fan = true;
        }

        private bool IsChannelDetected(byte regOffset)
        {
            switch (regOffset)
            {
                case Variables.RegPwmCpu: return DetectedCpuFan;
                case Variables.RegPwmRear: return DetectedRearFan;
                case Variables.RegPwmFront: return DetectedFrontFan;
                case Variables.RegPwmMem: return DetectedAnyMemFan;
                default: return false;
            }
        }

        private void CacheManualTargetByte(byte regOffset, byte rawByte)
        {
            switch (regOffset)
            {
                case Variables.RegPwmCpu: _manualCpuByte = rawByte; break;
                case Variables.RegPwmRear: _manualRearByte = rawByte; break;
                case Variables.RegPwmFront: _manualFrontByte = rawByte; break;
                case Variables.RegPwmMem: _manualMemByte = rawByte; break;
            }
        }

        private static bool NeedsHardwareWrite(Z440Telemetry snap, byte? cpu, byte? rear, byte? front, byte? mem)
        {
            return (cpu.HasValue && snap.PwmCpu != cpu.Value) ||
                   (rear.HasValue && snap.PwmRear != rear.Value) ||
                   (front.HasValue && snap.PwmFront != front.Value) ||
                   (mem.HasValue && snap.PwmMem != mem.Value) ||
                   snap.IsBiosCoupled;
        }

        private static async Task<ManualApplyResult> WriteSelectedPwmsWithFallbackAsync(
            Z440Telemetry snap,
            byte? cpuByte,
            byte? rearByte,
            byte? frontByte,
            byte? memByte)
        {
            var result = new ManualApplyResult();

            try
            {
                await Task.Run(() => Z440Hardware.ApplySelectedPwms(cpuByte, rearByte, frontByte, memByte));
                result.CpuByte = cpuByte;
                result.RearByte = rearByte;
                result.FrontByte = frontByte;
                result.MemByte = memByte;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ApplySelectedPwms failed, falling back per-channel: {ex.Message}");
                await Task.Run(() =>
                {
                    if (cpuByte.HasValue && TryWriteSinglePwm(Variables.RegPwmCpu, cpuByte.Value)) result.CpuByte = cpuByte;
                    if (rearByte.HasValue && TryWriteSinglePwm(Variables.RegPwmRear, rearByte.Value)) result.RearByte = rearByte;
                    if (frontByte.HasValue && TryWriteSinglePwm(Variables.RegPwmFront, frontByte.Value)) result.FrontByte = frontByte;
                    if (memByte.HasValue && TryWriteSinglePwm(Variables.RegPwmMem, memByte.Value)) result.MemByte = memByte;
                });
            }

            if (snap != null && result.AnyApplied)
            {
                if (result.CpuByte.HasValue) snap.PwmCpu = result.CpuByte.Value;
                if (result.RearByte.HasValue) snap.PwmRear = result.RearByte.Value;
                if (result.FrontByte.HasValue) snap.PwmFront = result.FrontByte.Value;
                if (result.MemByte.HasValue) snap.PwmMem = result.MemByte.Value;
                snap.RearCoupleMask = Variables.RearCoupleUnlinked;
            }

            return result;
        }

        private static bool TryWriteSinglePwm(byte regOffset, byte rawByte)
        {
            try
            {
                Z440Hardware.SetSinglePwm(regOffset, rawByte);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"TryWriteSinglePwm(0x{regOffset:X2}) failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Filters out isolated 0-RPM tachometer dropouts across all five fan channels.
        /// </summary>
        private void FilterTransientZeroRpms(Z440Telemetry snap)
        {
            Z440Telemetry prev = LastTelemetry;
            if (snap == null || prev == null)
                return;

            snap.RpmCpu = FilterTransientZero(snap.RpmCpu, prev.RpmCpu, ref _zeroStreakCpu);
            snap.RpmRear = FilterTransientZero(snap.RpmRear, prev.RpmRear, ref _zeroStreakRear);
            snap.RpmFront = FilterTransientZero(snap.RpmFront, prev.RpmFront, ref _zeroStreakFront);
            snap.RpmMem1 = FilterTransientZero(snap.RpmMem1, prev.RpmMem1, ref _zeroStreakMem1);
            snap.RpmMem2 = FilterTransientZero(snap.RpmMem2, prev.RpmMem2, ref _zeroStreakMem2);
        }

        /// <summary>
        /// Records valid live BIOS PWM bytes while BIOS Auto mode is active so unchanged manual sliders
        /// preserve exact hardware values instead of rounding.
        /// </summary>
        private void CacheLiveBiosBytes(Z440Telemetry snap)
        {
            if (snap == null) return;
            if (snap.PwmCpu > 0 && snap.PwmCpu < Variables.InvalidBusReadByte) _biosSyncCpuByte = snap.PwmCpu;
            if (snap.EffectiveRearPwm > 0 && snap.EffectiveRearPwm < Variables.InvalidBusReadByte) _biosSyncRearByte = snap.EffectiveRearPwm;
            if (snap.PwmFront > 0 && snap.PwmFront < Variables.InvalidBusReadByte) _biosSyncFrontByte = snap.PwmFront;
            if (snap.PwmMem > 0 && snap.PwmMem < Variables.InvalidBusReadByte) _biosSyncMemByte = snap.PwmMem;
        }

        private byte? GetSyncedBiosByte(byte regOffset)
        {
            switch (regOffset)
            {
                case Variables.RegPwmCpu: return _biosSyncCpuByte;
                case Variables.RegPwmRear: return _biosSyncRearByte;
                case Variables.RegPwmFront: return _biosSyncFrontByte;
                case Variables.RegPwmMem: return _biosSyncMemByte;
                default: return null;
            }
        }

        private static byte GetCurrentChannelByte(Z440Telemetry telemetry, byte regOffset)
        {
            if (telemetry == null)
                return 0;

            switch (regOffset)
            {
                case Variables.RegPwmCpu: return telemetry.PwmCpu;
                case Variables.RegPwmRear: return telemetry.EffectiveRearPwm;
                case Variables.RegPwmFront: return telemetry.PwmFront;
                case Variables.RegPwmMem: return telemetry.PwmMem;
                default: return 0;
            }
        }

        /// <summary>
        /// Resolves a manual percentage to a raw channel PWM byte, preserving the exact synced BIOS byte
        /// when the requested percentage matches it.
        /// </summary>
        private static byte ResolveManualPwmByte(int targetPercent, byte regOffset, byte? syncedBiosByte)
        {
            if (syncedBiosByte.HasValue &&
                FanCurveEngine.PwmByteToPercent(syncedBiosByte.Value, regOffset) == targetPercent)
            {
                return Math.Max(Variables.MinSafePwmByte, syncedBiosByte.Value);
            }

            return FanCurveEngine.PercentToPwmByte(targetPercent, regOffset);
        }

        private static int ClampDuty(int percent)
        {
            if (percent < Variables.MinSafeDutyPercent) return Variables.MinSafeDutyPercent;
            if (percent > Variables.MaxSafeDutyPercent) return Variables.MaxSafeDutyPercent;
            return percent;
        }

        private static int FilterTransientZero(int newRpm, int prevRpm, ref int zeroStreak)
        {
            if (newRpm > 0)
            {
                zeroStreak = 0;
                return newRpm;
            }

            if (prevRpm > 0 && zeroStreak < MaxTransientZeroStreaks)
            {
                zeroStreak++;
                return prevRpm;
            }

            return 0;
        }

        #endregion
    }
}