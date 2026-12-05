using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region Command Helpers

        /// <summary>
        /// Restores HP Z440 BIOS factory PWM floors and updates the UI and tray state.
        /// </summary>
        private async Task SwitchToBiosAutoAsync()
        {
            try
            {
                bool changed = await _fanService.SetBiosAutoAsync();
                if (!changed || _isClosing) return;

                SetActiveModeVisuals(FanControlMode.BiosAuto);
                if (!_hasSavedManualSpeeds)
                    SyncSlidersToTelemetry(_fanService.LastTelemetry);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);
                AppendLog("Restored HP Z440 BIOS factory PWM floors and coupling.", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"BIOS restore error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Applies all detected manual slider percentages to the hardware atomically.
        /// </summary>
        private async Task ApplyAllManualFromUiAsync()
        {
            try
            {
                if (!_fanService.DetectedAnyFan)
                {
                    AppendLog("No controllable fans detected on hardware.", InfoBarSeverity.Warning);
                    return;
                }

                int cpu = RoundPercent(SldCpu.Value);
                int rear = RoundPercent(SldRear.Value);
                int front = RoundPercent(SldFront.Value);
                int mem = RoundPercent(SldMem.Value);

                ManualApplyResult result = await _fanService.ApplyAllManualAsync(cpu, rear, front, mem);
                if (_isClosing) return;

                if (!result.AnyApplied)
                {
                    AppendLog("Could not control any detected fan channels — hardware did not respond.", InfoBarSeverity.Warning);
                    return;
                }

                var appliedParts = new List<string>();
                var failedChannels = new List<string>();

                if (_fanService.DetectedCpuFan)
                {
                    if (result.CpuByte.HasValue) appliedParts.Add($"CPU:{cpu}%");
                    else failedChannels.Add("CPU");
                }

                if (_fanService.DetectedRearFan)
                {
                    if (result.RearByte.HasValue) appliedParts.Add($"Rear:{rear}%");
                    else failedChannels.Add("Rear");
                }

                if (_fanService.DetectedFrontFan)
                {
                    if (result.FrontByte.HasValue) appliedParts.Add($"Front:{front}%");
                    else failedChannels.Add("Front");
                }

                if (_fanService.DetectedAnyMemFan)
                {
                    if (result.MemByte.HasValue) appliedParts.Add($"{GetMemoryChannelLabel()}:{mem}%");
                    else failedChannels.Add(GetMemoryChannelLabel());
                }

                SetActiveModeVisuals(FanControlMode.Manual);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);

                if (failedChannels.Count > 0)
                    AppendLog($"Applied Manual Speeds [{string.Join(", ", appliedParts)}] (uncontrollable/skipped: {string.Join(", ", failedChannels)}).", InfoBarSeverity.Warning);
                else
                    AppendLog($"Applied Manual Speeds [{string.Join(", ", appliedParts)}].", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Manual apply error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Returns a display label reflecting the detected Memory fan configuration ("Mem(x2)", "Mem1", or "Mem2").
        /// </summary>
        private string GetMemoryChannelLabel()
        {
            if (_fanService.DetectedMem1Fan && _fanService.DetectedMem2Fan) return "Mem(x2)";
            if (_fanService.DetectedMem1Fan) return "Mem1";
            if (_fanService.DetectedMem2Fan) return "Mem2";
            return "Mem";
        }

        /// <summary>
        /// Writes a single manual channel duty percentage to the hardware.
        /// </summary>
        private async Task ApplySingleChannelFromUiAsync(string channelName, byte regOffset, int percent)
        {
            try
            {
                byte? rawByte = await _fanService.ApplySingleChannelAsync(regOffset, percent);
                if (_isClosing) return;

                if (!rawByte.HasValue)
                {
                    AppendLog($"Could not control {channelName} fan (0x{regOffset:X2}) — channel unavailable or not responding.", InfoBarSeverity.Warning);
                    return;
                }

                SetActiveModeVisuals(FanControlMode.Manual);
                UpdateTelemetryUi(_fanService.LastTelemetry, _fanService.CachedAmbientTempC);
                AppendLog($"Applied Manual Speed [{channelName}:0x{regOffset:X2}, Duty:{percent}%, Raw:0x{rawByte.Value:X2}].", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Single-channel write error ({channelName}): {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Commits the active curve (Synced with Memory override or Independent per-zone) and triggers a poll cycle.
        /// </summary>
        private async Task ApplyCustomCurveFromUiAsync()
        {
            try
            {
                if (!_fanService.DetectedAnyFan)
                {
                    AppendLog("No controllable fans detected on hardware.", InfoBarSeverity.Warning);
                    return;
                }

                if (_isCurveSyncedToCpu)
                {
                    CurvePoint[] points = ReadSyncedCurvePointsFromUi();
                    CurveMemoryMode memMode = GetSelectedCurveMemMode();
                    int memPct = GetSelectedCurveMemPercent();

                    if (!_fanService.ApplyCustomCurve(points, memMode, memPct))
                        return;

                    var activeZones = new List<string>();
                    if (_fanService.DetectedCpuFan) activeZones.Add("CPU");
                    if (_fanService.DetectedRearFan) activeZones.Add("Rear");
                    if (_fanService.DetectedFrontFan) activeZones.Add("Front");
                    if (_fanService.DetectedAnyMemFan)
                    {
                        string memBehavior = memMode == CurveMemoryMode.FixedPercent
                            ? $"{GetMemoryChannelLabel()}:Fixed {memPct}%"
                            : $"{GetMemoryChannelLabel()}:Curve";
                        activeZones.Add(memBehavior);
                    }

                    SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                    AppendLog($"Applied Custom 4-Point Fan Curve ({string.Join(", ", activeZones)}) [P1:{points[0].TempC}°C->{points[0].DutyPercent}%, P2:{points[1].TempC}°C->{points[1].DutyPercent}%, P3:{points[2].TempC}°C->{points[2].DutyPercent}%, P4:{points[3].TempC}°C->{points[3].DutyPercent}%].", InfoBarSeverity.Success);
                }
                else
                {
                    AdvancedCurveProfile curveProfile = CaptureIndependentCurveFromUi();
                    if (!_fanService.ApplyAdvancedCurve(curveProfile))
                        return;

                    var activeZones = new List<string>();
                    if (_fanService.DetectedCpuFan) activeZones.Add("CPU");
                    if (_fanService.DetectedRearFan) activeZones.Add("Rear");
                    if (_fanService.DetectedFrontFan) activeZones.Add("Front");
                    if (_fanService.DetectedAnyMemFan) activeZones.Add(GetMemoryChannelLabel());

                    SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                    AppendLog($"Applied Custom 4-Point Fan Curve ({string.Join(", ", activeZones)}) [{FormatIndependentPointSummary(curveProfile, 1)}, {FormatIndependentPointSummary(curveProfile, 2)}, {FormatIndependentPointSummary(curveProfile, 3)}, {FormatIndependentPointSummary(curveProfile, 4)}].", InfoBarSeverity.Success);
                }

                await PollAndRefreshUiAsync(waitForGate: true);
            }
            catch (Exception ex)
            {
                AppendLog($"Custom curve apply error: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private string FormatIndependentPointSummary(AdvancedCurveProfile p, int pointIndex)
        {
            int temp;
            var duties = new List<int>(4);
            switch (pointIndex)
            {
                case 1:
                    temp = p.T1;
                    if (_fanService.DetectedCpuFan) duties.Add(p.CpuCurve.P1);
                    if (_fanService.DetectedRearFan) duties.Add(p.RearCurve.P1);
                    if (_fanService.DetectedFrontFan) duties.Add(p.FrontCurve.P1);
                    if (_fanService.DetectedAnyMemFan) duties.Add(p.MemCurve.P1);
                    break;
                case 2:
                    temp = p.T2;
                    if (_fanService.DetectedCpuFan) duties.Add(p.CpuCurve.P2);
                    if (_fanService.DetectedRearFan) duties.Add(p.RearCurve.P2);
                    if (_fanService.DetectedFrontFan) duties.Add(p.FrontCurve.P2);
                    if (_fanService.DetectedAnyMemFan) duties.Add(p.MemCurve.P2);
                    break;
                case 3:
                    temp = p.T3;
                    if (_fanService.DetectedCpuFan) duties.Add(p.CpuCurve.P3);
                    if (_fanService.DetectedRearFan) duties.Add(p.RearCurve.P3);
                    if (_fanService.DetectedFrontFan) duties.Add(p.FrontCurve.P3);
                    if (_fanService.DetectedAnyMemFan) duties.Add(p.MemCurve.P3);
                    break;
                default:
                    temp = p.T4;
                    if (_fanService.DetectedCpuFan) duties.Add(p.CpuCurve.P4);
                    if (_fanService.DetectedRearFan) duties.Add(p.RearCurve.P4);
                    if (_fanService.DetectedFrontFan) duties.Add(p.FrontCurve.P4);
                    if (_fanService.DetectedAnyMemFan) duties.Add(p.MemCurve.P4);
                    break;
            }

            string dutyText = duties.Distinct().Count() <= 1
                ? (duties.Count > 0 ? duties[0] : p.CpuCurve.P1).ToString(CultureInfo.InvariantCulture)
                : string.Join("/", duties);

            return $"P{pointIndex}:{temp}°C->{dutyText}%";
        }

        #endregion
    }
}