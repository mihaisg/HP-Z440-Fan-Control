using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region Telemetry Polling & Display

        /// <summary>
        /// Periodic UI timer tick that triggers a non-blocking hardware telemetry poll.
        /// </summary>
        private async void PollTimer_Tick(object sender, EventArgs e)
        {
            if (_isClosing) return;

            try
            {
                await PollAndRefreshUiAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PollTimer_Tick error: {ex.Message}");
            }
        }

        /// <summary>
        /// Executes a poll cycle via <see cref="FanControlService"/> and refreshes telemetry and sliders.
        /// </summary>
        private async Task PollAndRefreshUiAsync(bool waitForGate = false)
        {
            if (_isClosing || (!waitForGate && _isPollInProgress))
                return;

            _isPollInProgress = true;
            try
            {
                PollCycleResult result = await _fanService.PollAsync(waitForGate);
                if (result == null || _isClosing)
                    return;

                if (!string.IsNullOrEmpty(result.CurveStatusText))
                    LblCurveOut.Text = result.CurveStatusText;

                if (result.IsEmergencyOverrideActive && !_wasEmergencyOverrideActive)
                {
                    _wasEmergencyOverrideActive = true;
                    AppendLog(
                        $"THERMAL SAFETY: CPU reached {result.Telemetry.CpuTempC} °C (>= {Variables.EmergencyCpuTempC} °C). Forcing detected fans to 100% until <= {Variables.EmergencyReleaseTempC} °C.",
                        InfoBarSeverity.Error);
                }
                else if (!result.IsEmergencyOverrideActive && _wasEmergencyOverrideActive)
                {
                    _wasEmergencyOverrideActive = false;
                    AppendLog(
                        $"Thermal safety released at {result.Telemetry.CpuTempC} °C. Resuming active fan control.",
                        InfoBarSeverity.Success);
                }

                if (result.ManualReappliedAfterWake)
                {
                    AppendLog("Re-applied Manual fan speeds after system wake / BIOS coupling reset.", InfoBarSeverity.Informational);
                }

                UpdateTelemetryUi(result.Telemetry, result.AmbientTempC);
                RefreshCurveGraphIfVisible();

                if (_fanService.CurrentMode == FanControlMode.BiosAuto && !_hasSavedManualSpeeds)
                    SyncSlidersToTelemetry(result.Telemetry);
            }
            catch (Exception ex)
            {
                if (!_isClosing)
                {
                    SetConnectionBadge(StatusHardwareError, OfflineBrush);
                    AppendLog($"Poll error: {ex.Message}", InfoBarSeverity.Error);
                }
            }
            finally
            {
                _isPollInProgress = false;
            }
        }

        /// <summary>
        /// Updates the connection badge, temperature readouts, and per-channel RPM/PWM labels.
        /// </summary>
        private void UpdateTelemetryUi(Z440Telemetry snap, int ambientTempC)
        {
            if (snap == null) return;

            try
            {
                SetConnectionBadge(StatusOnline, OnlineBrush);

                LblCpuTemp.Text = FormatTemp(snap.CpuTempC);
                LblAmbientTemp.Text = FormatTemp(ambientTempC);

                ApplyDetectedFanVisibility();

                if (_fanService.DetectedCpuFan)
                    LblRpmCpu.Text = FormatRpmWithDuty(snap.RpmCpu, snap.PwmCpu, Variables.RegPwmCpu);

                if (_fanService.DetectedRearFan)
                    LblRpmRear.Text = FormatRpmWithDuty(snap.RpmRear, snap.EffectiveRearPwm, Variables.RegPwmRear);

                if (_fanService.DetectedFrontFan)
                    LblRpmFront.Text = FormatRpmWithDuty(snap.RpmFront, snap.PwmFront, Variables.RegPwmFront);

                if (_fanService.DetectedMem1Fan)
                    LblRpmMem1.Text = FormatRpmWithDuty(snap.RpmMem1, snap.PwmMem, Variables.RegPwmMem);

                if (_fanService.DetectedMem2Fan)
                    LblRpmMem2.Text = FormatRpmWithDuty(snap.RpmMem2, snap.PwmMem, Variables.RegPwmMem);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"UpdateTelemetryUi error: {ex.Message}");
            }
        }

        /// <summary>
        /// Shows or collapses telemetry tiles, manual rows, curve columns, and graph legend entries
        /// dynamically based on which physical fan tachometers have been detected.
        /// </summary>
        private void ApplyDetectedFanVisibility()
        {
            bool cpu = _fanService.DetectedCpuFan;
            bool rear = _fanService.DetectedRearFan;
            bool front = _fanService.DetectedFrontFan;
            bool mem1 = _fanService.DetectedMem1Fan;
            bool mem2 = _fanService.DetectedMem2Fan;
            bool hasAnyMem = _fanService.DetectedAnyMemFan;
            bool hasAnyFan = _fanService.DetectedAnyFan;

            TileFanCpu.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
            TileFanRear.Visibility = rear ? Visibility.Visible : Visibility.Collapsed;
            TileFanFront.Visibility = front ? Visibility.Visible : Visibility.Collapsed;
            TileFanMem1.Visibility = mem1 ? Visibility.Visible : Visibility.Collapsed;
            TileFanMem2.Visibility = mem2 ? Visibility.Visible : Visibility.Collapsed;

            RowManualCpu.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
            RowManualRear.Visibility = rear ? Visibility.Visible : Visibility.Collapsed;
            RowManualFront.Visibility = front ? Visibility.Visible : Visibility.Collapsed;
            RowManualMem.Visibility = hasAnyMem ? Visibility.Visible : Visibility.Collapsed;

            if (hasAnyMem)
            {
                string memLabel = (mem1 && mem2)
                    ? "Memory Fans"
                    : (mem1 ? "Memory Fan 1" : "Memory Fan 2");

                string shortMemLabel = (mem1 && mem2)
                    ? "Mem"
                    : (mem1 ? "Mem1" : "Mem2");

                if (LblManualMem != null)
                    LblManualMem.Text = memLabel;

                if (LblCurveMem != null)
                    LblCurveMem.Text = memLabel;

                if (LblColMem != null)
                    LblColMem.Text = shortMemLabel;
            }

            bool showCpuCol = cpu || (_isCurveSyncedToCpu && hasAnyFan);
            bool showMemCol = hasAnyMem && !_isCurveSyncedToCpu;
            bool showMemRow = hasAnyMem && _isCurveSyncedToCpu;

            SetCurveColumnVisibility(ColHeaderCpu, CellCpuP1, CellCpuP2, CellCpuP3, CellCpuP4, showCpuCol);
            SetCurveColumnVisibility(ColHeaderRear, CellRearP1, CellRearP2, CellRearP3, CellRearP4, rear);
            SetCurveColumnVisibility(ColHeaderFront, CellFrontP1, CellFrontP2, CellFrontP3, CellFrontP4, front);
            SetCurveColumnVisibility(ColHeaderMem, CellMemP1, CellMemP2, CellMemP3, CellMemP4, showMemCol);

            if (RowCurveMem != null)
            {
                if (!hasAnyMem)
                    RowCurveMem.Visibility = Visibility.Collapsed;
                else
                    RowCurveMem.Visibility = _isCurveSyncedToCpu ? Visibility.Visible : Visibility.Hidden;
            }

            if (GridUnifiedCurveTable != null)
                GridUnifiedCurveTable.Visibility = hasAnyFan ? Visibility.Visible : Visibility.Collapsed;

            if (LblCurveNoFans != null)
                LblCurveNoFans.Visibility = hasAnyFan ? Visibility.Collapsed : Visibility.Visible;

            if (LegendGraphCpu != null) LegendGraphCpu.Visibility = cpu ? Visibility.Visible : Visibility.Collapsed;
            if (LegendGraphRear != null) LegendGraphRear.Visibility = rear ? Visibility.Visible : Visibility.Collapsed;
            if (LegendGraphFront != null) LegendGraphFront.Visibility = front ? Visibility.Visible : Visibility.Collapsed;
            if (LegendGraphMem1 != null) LegendGraphMem1.Visibility = mem1 ? Visibility.Visible : Visibility.Collapsed;
            if (LegendGraphMem2 != null) LegendGraphMem2.Visibility = mem2 ? Visibility.Visible : Visibility.Collapsed;

            if (BtnApplyManual != null)
                BtnApplyManual.IsEnabled = hasAnyFan;

            if (BtnApplyCurve != null)
                BtnApplyCurve.IsEnabled = hasAnyFan &&
                                          ProcessHelper.IsRunningAsAdministrator() &&
                                          _fanService.CurrentMode == FanControlMode.CustomCurve;
        }

        /// <summary>
        /// Sets visibility for a single fan column header and its four curve point cells.
        /// </summary>
        private static void SetCurveColumnVisibility(
            UIElement header,
            UIElement p1,
            UIElement p2,
            UIElement p3,
            UIElement p4,
            bool isVisible)
        {
            Visibility vis = isVisible ? Visibility.Visible : Visibility.Collapsed;
            if (header != null) header.Visibility = vis;
            if (p1 != null) p1.Visibility = vis;
            if (p2 != null) p2.Visibility = vis;
            if (p3 != null) p3.Visibility = vis;
            if (p4 != null) p4.Visibility = vis;
        }

        #endregion
    }
}