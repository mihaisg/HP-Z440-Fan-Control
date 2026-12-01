using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using System;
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
    }

    #endregion

    /// <summary>
    /// Coordinates thread-safe hardware polling, transient RPM filtering, operating mode transitions,
    /// manual PWM writes, custom curve execution, and race-free BIOS restoration on shutdown.
    /// </summary>
    public sealed class FanControlService
    {
        #region Constants

        private const int MaxTransientZeroStreaks = 2;
        private const int ShutdownGateTimeoutMs = 1500;
        private const byte InvalidBusReadByte = 0xFF;

        #endregion

        #region Fields & Properties

        private readonly FanCurveEngine _curveEngine = new FanCurveEngine();
        private readonly SemaphoreSlim _hardwareGate = new SemaphoreSlim(1, 1);

        private volatile bool _isShuttingDown;
        private volatile bool _isCurveApplied;
        private volatile CurvePoint[] _appliedCurvePoints;

        private byte? _biosSyncCpuByte;
        private byte? _biosSyncRearByte;
        private byte? _biosSyncFrontByte;
        private byte? _biosSyncMemByte;

        private int _zeroStreakCpu;
        private int _zeroStreakRear;
        private int _zeroStreakFront;
        private int _zeroStreakMem1;
        private int _zeroStreakMem2;

        /// <summary>Currently active fan control mode.</summary>
        public FanControlMode CurrentMode { get; private set; } = FanControlMode.BiosAuto;

        /// <summary>Most recent filtered telemetry snapshot, or null before the first poll.</summary>
        public Z440Telemetry LastTelemetry { get; private set; }

        /// <summary>Last valid non-zero ambient temperature reading (°C).</summary>
        public int CachedAmbientTempC { get; private set; }

        #endregion

        #region Polling & Custom Curve Loop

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

                if (snap.AmbientTempC > 0)
                {
                    CachedAmbientTempC = snap.AmbientTempC;
                }

                if (CurrentMode == FanControlMode.BiosAuto && snap.IsBiosCoupled)
                {
                    CacheLiveBiosBytes(snap);
                }

                string curveStatus = await TryApplyCustomCurveAsync(snap);

                LastTelemetry = snap;

                return new PollCycleResult
                {
                    Telemetry = snap,
                    AmbientTempC = CachedAmbientTempC,
                    CurveStatusText = curveStatus
                };
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Evaluates and writes the active 4-point custom curve when CustomCurve mode is applied.
        /// </summary>
        private async Task<string> TryApplyCustomCurveAsync(Z440Telemetry snap)
        {
            CurvePoint[] activePoints = _appliedCurvePoints;

            if (CurrentMode != FanControlMode.CustomCurve ||
                !_isCurveApplied ||
                activePoints == null ||
                _isShuttingDown)
            {
                return null;
            }

            int targetPct = _curveEngine.EvaluateDutyPercent(
                snap.CpuTempC,
                activePoints,
                Variables.MinSafeDutyPercent,
                Variables.MaxSafeDutyPercent);

            byte cpuByte = FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmCpu);
            byte rearByte = FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmRear);
            byte frontByte = FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmFront);
            byte memByte = FanCurveEngine.PercentToPwmByte(targetPct, Variables.RegPwmMem);

            bool needsWrite =
                snap.PwmCpu != cpuByte ||
                snap.PwmRear != rearByte ||
                snap.PwmFront != frontByte ||
                snap.PwmMem != memByte ||
                (snap.RearCoupleMask & Variables.RearCoupleBios) != 0;

            if (needsWrite && !_isShuttingDown)
            {
                try
                {
                    await Task.Run(() => Z440Hardware.ApplyAllPwms(cpuByte, rearByte, frontByte, memByte));
                    snap.PwmCpu = cpuByte;
                    snap.PwmRear = rearByte;
                    snap.PwmFront = frontByte;
                    snap.PwmMem = memByte;
                    snap.RearCoupleMask = Variables.RearCoupleUnlinked;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Curve ApplyAllPwms failed, falling back per-channel: {ex.Message}");
                    await Task.Run(() =>
                    {
                        if (TryWriteSinglePwm(Variables.RegPwmCpu, cpuByte)) snap.PwmCpu = cpuByte;
                        if (TryWriteSinglePwm(Variables.RegPwmRear, rearByte)) snap.PwmRear = rearByte;
                        if (TryWriteSinglePwm(Variables.RegPwmFront, frontByte)) snap.PwmFront = frontByte;
                        if (TryWriteSinglePwm(Variables.RegPwmMem, memByte)) snap.PwmMem = memByte;
                    });
                }
            }

            return $"Target: {targetPct}%";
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

                _isCurveApplied = false;
                _appliedCurvePoints = null;
                CurrentMode = FanControlMode.BiosAuto;
                _curveEngine.ResetHysteresis();

                await Task.Run(() => Z440Hardware.RestoreBiosDefaults());

                if (LastTelemetry != null)
                {
                    LastTelemetry.PwmCpu = Z440Hardware.FactoryCpu;
                    LastTelemetry.PwmRear = Z440Hardware.FactoryRear;
                    LastTelemetry.PwmFront = Z440Hardware.FactoryFront;
                    LastTelemetry.PwmMem = Z440Hardware.FactoryMem;
                    LastTelemetry.RearCoupleMask = Variables.RearCoupleBios;
                    CacheLiveBiosBytes(LastTelemetry);
                }

                return true;
            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Switches to Manual mode without writing new speeds until the user clicks Set or Apply All.
        /// </summary>
        public bool EnterManualMode()
        {
            if (_isShuttingDown || CurrentMode == FanControlMode.Manual)
                return false;

            _isCurveApplied = false;
            CurrentMode = FanControlMode.Manual;
            return true;
        }

        /// <summary>
        /// Switches to Custom Curve mode without writing new speeds until the user clicks Apply.
        /// </summary>
        public bool EnterCustomCurveMode()
        {
            if (_isShuttingDown || CurrentMode == FanControlMode.CustomCurve)
                return false;

            _isCurveApplied = false;
            CurrentMode = FanControlMode.CustomCurve;
            _curveEngine.ResetHysteresis();
            return true;
        }

        /// <summary>
        /// Commits a defensive copy of the 4-point curve parameters and activates live curve execution.
        /// </summary>
        public bool ApplyCustomCurve(CurvePoint[] curvePoints)
        {
            if (_isShuttingDown || curvePoints == null || curvePoints.Length == 0)
                return false;

            _appliedCurvePoints = (CurvePoint[])curvePoints.Clone();
            CurrentMode = FanControlMode.CustomCurve;
            _isCurveApplied = true;
            _curveEngine.ResetHysteresis();
            return true;
        }

        /// <summary>
        /// Applies all four manual PWM slider percentages within [MinSafeDutyPercent, MaxSafeDutyPercent].
        /// Preserves the exact live BIOS PWM byte when a slider remains at its synced BIOS percentage.
        /// </summary>
        public async Task<bool> ApplyAllManualAsync(int cpuPct, int rearPct, int frontPct, int memPct)
        {
            if (_isShuttingDown)
                return false;

            cpuPct = ClampDuty(cpuPct);
            rearPct = ClampDuty(rearPct);
            frontPct = ClampDuty(frontPct);
            memPct = ClampDuty(memPct);

            await _hardwareGate.WaitAsync();
            try
            {
                if (_isShuttingDown)
                    return false;

                byte bCpu = ResolveManualPwmByte(cpuPct, Variables.RegPwmCpu, _biosSyncCpuByte);
                byte bRear = ResolveManualPwmByte(rearPct, Variables.RegPwmRear, _biosSyncRearByte);
                byte bFront = ResolveManualPwmByte(frontPct, Variables.RegPwmFront, _biosSyncFrontByte);
                byte bMem = ResolveManualPwmByte(memPct, Variables.RegPwmMem, _biosSyncMemByte);

                bool modeChanged = CurrentMode != FanControlMode.Manual;
                bool hardwareMatches = LastTelemetry != null &&
                    LastTelemetry.PwmCpu == bCpu &&
                    LastTelemetry.EffectiveRearPwm == bRear &&
                    LastTelemetry.PwmFront == bFront &&
                    LastTelemetry.PwmMem == bMem &&
                    (LastTelemetry.RearCoupleMask & Variables.RearCoupleBios) == 0;

                if (hardwareMatches)
                {
                    _isCurveApplied = false;
                    CurrentMode = FanControlMode.Manual;
                    return modeChanged;
                }

                bool anyWritten = false;
                try
                {
                    await Task.Run(() => Z440Hardware.ApplyAllPwms(bCpu, bRear, bFront, bMem));
                    anyWritten = true;

                    if (LastTelemetry != null)
                    {
                        LastTelemetry.PwmCpu = bCpu;
                        LastTelemetry.PwmRear = bRear;
                        LastTelemetry.PwmFront = bFront;
                        LastTelemetry.PwmMem = bMem;
                        LastTelemetry.RearCoupleMask = Variables.RearCoupleUnlinked;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Manual ApplyAllPwms failed, falling back per-channel: {ex.Message}");
                    await Task.Run(() =>
                    {
                        if (TryWriteSinglePwm(Variables.RegPwmCpu, bCpu))
                        {
                            anyWritten = true;
                            if (LastTelemetry != null) LastTelemetry.PwmCpu = bCpu;
                        }
                        if (TryWriteSinglePwm(Variables.RegPwmRear, bRear))
                        {
                            anyWritten = true;
                            if (LastTelemetry != null) LastTelemetry.PwmRear = bRear;
                        }
                        if (TryWriteSinglePwm(Variables.RegPwmFront, bFront))
                        {
                            anyWritten = true;
                            if (LastTelemetry != null) LastTelemetry.PwmFront = bFront;
                        }
                        if (TryWriteSinglePwm(Variables.RegPwmMem, bMem))
                        {
                            anyWritten = true;
                            if (LastTelemetry != null) LastTelemetry.PwmMem = bMem;
                        }
                    });
                }

                if (!anyWritten)
                    return false;

                _isCurveApplied = false;
                CurrentMode = FanControlMode.Manual;
                return true;

            }
            finally
            {
                _hardwareGate.Release();
            }
        }

        /// <summary>
        /// Writes a single manual PWM channel within [MinSafeDutyPercent, MaxSafeDutyPercent].
        /// Returns the raw PWM byte written, or null if unchanged.
        /// </summary>
        public async Task<byte?> ApplySingleChannelAsync(byte regOffset, int percent)
        {
            if (_isShuttingDown)
                return null;

            percent = ClampDuty(percent);

            await _hardwareGate.WaitAsync();
            try
            {
                if (_isShuttingDown)
                    return null;

                byte rawByte = ResolveManualPwmByte(percent, regOffset, GetSyncedBiosByte(regOffset));

                if (LastTelemetry != null &&
                    CurrentMode == FanControlMode.Manual &&
                    GetCurrentChannelByte(regOffset) == rawByte &&
                    (LastTelemetry.RearCoupleMask & Variables.RearCoupleBios) == 0)
                {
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

                _isCurveApplied = false;
                CurrentMode = FanControlMode.Manual;

                if (LastTelemetry != null)
                {
                    switch (regOffset)
                    {
                        case Variables.RegPwmCpu: LastTelemetry.PwmCpu = rawByte; break;
                        case Variables.RegPwmRear: LastTelemetry.PwmRear = rawByte; break;
                        case Variables.RegPwmFront: LastTelemetry.PwmFront = rawByte; break;
                        case Variables.RegPwmMem: LastTelemetry.PwmMem = rawByte; break;
                    }
                    LastTelemetry.RearCoupleMask = Variables.RearCoupleUnlinked;
                }

                return rawByte;

            }

            finally
            {
                _hardwareGate.Release();
            }
        }

        #endregion

        #region Shutdown

        /// <summary>
        /// Blocks any further PWM overrides, waits briefly for any in-flight EC poll to finish,
        /// and restores HP BIOS factory defaults without throwing during application teardown.
        /// </summary>
        public void StopAndRestoreBios()
        {
            _isShuttingDown = true;
            _isCurveApplied = false;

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

        #endregion

        #region Internal Helpers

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
            if (snap == null || LastTelemetry == null)
                return;

            snap.RpmCpu = FilterTransientZero(snap.RpmCpu, LastTelemetry.RpmCpu, ref _zeroStreakCpu);
            snap.RpmRear = FilterTransientZero(snap.RpmRear, LastTelemetry.RpmRear, ref _zeroStreakRear);
            snap.RpmFront = FilterTransientZero(snap.RpmFront, LastTelemetry.RpmFront, ref _zeroStreakFront);
            snap.RpmMem1 = FilterTransientZero(snap.RpmMem1, LastTelemetry.RpmMem1, ref _zeroStreakMem1);
            snap.RpmMem2 = FilterTransientZero(snap.RpmMem2, LastTelemetry.RpmMem2, ref _zeroStreakMem2);
        }

        /// <summary>
        /// Records valid live BIOS PWM bytes while BIOS Auto mode is active so unchanged manual sliders
        /// preserve exact hardware values instead of rounding.
        /// </summary>
        private void CacheLiveBiosBytes(Z440Telemetry snap)
        {
            if (snap == null) return;
            if (snap.PwmCpu > 0 && snap.PwmCpu < InvalidBusReadByte) _biosSyncCpuByte = snap.PwmCpu;
            if (snap.EffectiveRearPwm > 0 && snap.EffectiveRearPwm < InvalidBusReadByte) _biosSyncRearByte = snap.EffectiveRearPwm;
            if (snap.PwmFront > 0 && snap.PwmFront < InvalidBusReadByte) _biosSyncFrontByte = snap.PwmFront;
            if (snap.PwmMem > 0 && snap.PwmMem < InvalidBusReadByte) _biosSyncMemByte = snap.PwmMem;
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

        private byte GetCurrentChannelByte(byte regOffset)
        {
            if (LastTelemetry == null)
                return 0;

            switch (regOffset)
            {
                case Variables.RegPwmCpu: return LastTelemetry.PwmCpu;
                case Variables.RegPwmRear: return LastTelemetry.EffectiveRearPwm;
                case Variables.RegPwmFront: return LastTelemetry.PwmFront;
                case Variables.RegPwmMem: return LastTelemetry.PwmMem;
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

        private static int ClampDuty(int percent) =>
            ClampInt(percent, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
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