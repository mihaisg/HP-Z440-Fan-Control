using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Controls;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region Control Event Handlers

        private void NumericTextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsDigit))
            {
                e.Handled = true;
                return;
            }

            if (sender is TextBox tb)
            {
                string prospective = GetProspectiveText(tb, e.Text);
                if (!int.TryParse(prospective, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                    value > MaxCurveInputValue)
                {
                    e.Handled = true;
                }
            }
        }

        private void NumericTextBox_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (e.DataObject == null || !e.DataObject.GetDataPresent(typeof(string)))
            {
                e.CancelCommand();
                return;
            }

            string pasted = e.DataObject.GetData(typeof(string)) as string;
            if (string.IsNullOrEmpty(pasted) || !pasted.All(char.IsDigit))
            {
                e.CancelCommand();
                return;
            }

            if (sender is TextBox tb)
            {
                string prospective = GetProspectiveText(tb, pasted);
                if (!int.TryParse(prospective, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                    value > MaxCurveInputValue)
                {
                    e.CancelCommand();
                }
            }
        }

        private void CurveInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded || _isSyncingCurveUi)
                return;

            UpdateCurveDirtyVisuals();
        }

        private void CurveInput_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isSyncingCurveUi || !(sender is TextBox tb) || tb == CurveMemPercent)
                return;

            int pointIndex = GetCurvePointIndex(tb);
            bool isTempBox = tb == CurveT1 || tb == CurveT2 || tb == CurveT3 || tb == CurveT4;

            if (string.IsNullOrWhiteSpace(tb.Text))
            {
                tb.Text = (isTempBox
                    ? FanProfile.GetDefaultTemp(pointIndex)
                    : FanProfile.GetDefaultDuty(pointIndex)).ToString(CultureInfo.InvariantCulture);
            }

            // Re-sanitize all 4 points live so T1 <= 65 °C, T[n] >= T[n-1] + step, and P[n] >= P[n-1] >= 5%
            if (_isCurveSyncedToCpu)
                CaptureSyncedCurveFromUi();
            else
                CaptureIndependentCurveFromUi();

            UpdateCurveDirtyVisuals();

        }

        private int GetCurvePointIndex(TextBox tb)
        {
            if (tb == CurveT1 || tb == CurveP1 || tb == CurveRearP1 || tb == CurveFrontP1 || tb == CurveMemP1) return 1;
            if (tb == CurveT2 || tb == CurveP2 || tb == CurveRearP2 || tb == CurveFrontP2 || tb == CurveMemP2) return 2;
            if (tb == CurveT3 || tb == CurveP3 || tb == CurveRearP3 || tb == CurveFrontP3 || tb == CurveMemP3) return 3;
            if (tb == CurveT4 || tb == CurveP4 || tb == CurveRearP4 || tb == CurveFrontP4 || tb == CurveMemP4) return 4;
            return 1;
        }

        private void ChkSyncAllToCpu_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || _isSyncingCurveUi)
                return;

            bool newSyncedState = ChkSyncAllToCpu?.IsChecked != false;
            if (newSyncedState == _isCurveSyncedToCpu)
                return;

            // Preserve the current view's values in its own profile before switching
            if (_isCurveSyncedToCpu)
                CaptureSyncedCurveFromUi();
            else
                CaptureIndependentCurveFromUi();

            _isCurveSyncedToCpu = newSyncedState;

            if (_isCurveSyncedToCpu)
                ApplySyncedCurveToUi(_syncedCurveProfile);
            else
                ApplyIndependentCurveToUi(_advancedCurveProfile);

            ApplyDetectedFanVisibility();

            UpdateCurveDirtyVisuals();

        }

        private void BtnTabCurveEditor_Click(object sender, RoutedEventArgs e) => SelectCurveTab(0);
        private void BtnTabCurveGraph_Click(object sender, RoutedEventArgs e) => SelectCurveTab(1);

        private void SelectCurveTab(int tabIndex)
        {
            if (_isUnsupportedHardware || !ProcessHelper.IsRunningAsAdministrator())
                return;

            _activeCurveTabIndex = tabIndex;
            bool isGraphTab = tabIndex == 1;

            if (BtnTabCurveEditor != null)
                BtnTabCurveEditor.Appearance = !isGraphTab ? ControlAppearance.Primary : ControlAppearance.Secondary;
            if (BtnTabCurveGraph != null)
                BtnTabCurveGraph.Appearance = isGraphTab ? ControlAppearance.Primary : ControlAppearance.Secondary;

            if (HeaderCustomCurve != null)
                HeaderCustomCurve.Visibility = isGraphTab ? Visibility.Collapsed : Visibility.Visible;
            if (ChkSyncAllToCpu != null)
                ChkSyncAllToCpu.Visibility = isGraphTab ? Visibility.Collapsed : Visibility.Visible;
            if (BtnClearGraph != null)
                BtnClearGraph.Visibility = isGraphTab ? Visibility.Visible : Visibility.Collapsed;

            if (GridDashboardSection != null && RowDashboardTop != null)
            {
                if (isGraphTab)
                {
                    if (RowDashboardTop.MinHeight <= 0 && RowDashboardTop.ActualHeight > 0)
                        RowDashboardTop.MinHeight = RowDashboardTop.ActualHeight;

                    if (GridDashboardSection.MinHeight <= 0 && GridDashboardSection.ActualHeight > 0)
                        GridDashboardSection.MinHeight = GridDashboardSection.ActualHeight;
                }
                else
                {
                    RowDashboardTop.MinHeight = 0;
                    GridDashboardSection.MinHeight = 0;
                }
            }

            if (PanelFanTelemetry != null)
                PanelFanTelemetry.Visibility = isGraphTab ? Visibility.Collapsed : Visibility.Visible;

            if (PanelCustomCurve != null)
            {
                System.Windows.Controls.Grid.SetRow(PanelCustomCurve, isGraphTab ? 0 : 1);
                System.Windows.Controls.Grid.SetRowSpan(PanelCustomCurve, isGraphTab ? 2 : 1);
            }

            if (PanelCurveTabEditor != null)
                PanelCurveTabEditor.Visibility = !isGraphTab ? Visibility.Visible : Visibility.Collapsed;
            if (PanelCurveTabGraph != null)
                PanelCurveTabGraph.Visibility = isGraphTab ? Visibility.Visible : Visibility.Collapsed;

            if (isGraphTab)
                RefreshCurveGraphIfVisible();
            else
                _graphHoverX = null;
        }

        private void BtnClearGraph_Click(object sender, RoutedEventArgs e)
        {
            _fanService.ClearCurveHistory();
            _graphHoverX = null;
            RefreshCurveGraphIfVisible();
        }

        private void CurveHistoryCanvas_SizeChanged(object sender, SizeChangedEventArgs e) =>
            RefreshCurveGraphIfVisible();

        private void CurveHistoryCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (CurveHistoryCanvas == null)
                return;

            double newX = e.GetPosition(CurveHistoryCanvas).X;
            if (_graphHoverX.HasValue && Math.Abs(newX - _graphHoverX.Value) < 0.5)
                return;

            _graphHoverX = newX;
            RefreshCurveGraphIfVisible();
        }

        private void CurveHistoryCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            _graphHoverX = null;
            RefreshCurveGraphIfVisible();
        }

        /// <summary>
        /// Refreshes the Live Graph legend labels and redraws the telemetry canvas when the graph tab is active.
        /// </summary>
        private void RefreshCurveGraphIfVisible()
        {
            if (_activeCurveTabIndex != 1 || CurveHistoryCanvas == null)
                return;

            IReadOnlyList<CurveHistorySample> history = _fanService.GetCurveHistorySnapshot();
            Z440Telemetry snap = _fanService.LastTelemetry;

            if (history != null && history.Count > 0 && snap != null)
            {
                if (LblLegendGraphCpu != null) LblLegendGraphCpu.Text = $"CPU {snap.RpmCpu} RPM";
                if (LblLegendGraphRear != null) LblLegendGraphRear.Text = $"Rear {snap.RpmRear} RPM";
                if (LblLegendGraphFront != null) LblLegendGraphFront.Text = $"Front {snap.RpmFront} RPM";
                if (LblLegendGraphMem1 != null) LblLegendGraphMem1.Text = $"Mem1 {snap.RpmMem1} RPM";
                if (LblLegendGraphMem2 != null) LblLegendGraphMem2.Text = $"Mem2 {snap.RpmMem2} RPM";
                if (LblLegendGraphTemp != null) LblLegendGraphTemp.Text = $"CPU {FormatTemp(snap.CpuTempC)}";
            }
            else
            {
                if (LblLegendGraphCpu != null) LblLegendGraphCpu.Text = "CPU -- RPM";
                if (LblLegendGraphRear != null) LblLegendGraphRear.Text = "Rear -- RPM";
                if (LblLegendGraphFront != null) LblLegendGraphFront.Text = "Front -- RPM";
                if (LblLegendGraphMem1 != null) LblLegendGraphMem1.Text = "Mem1 -- RPM";
                if (LblLegendGraphMem2 != null) LblLegendGraphMem2.Text = "Mem2 -- RPM";
                if (LblLegendGraphTemp != null) LblLegendGraphTemp.Text = "CPU -- °C";
            }

            CurveGraphRenderer.RenderHistory(
                CurveHistoryCanvas,
                history,
                _fanService.DetectedCpuFan,
                _fanService.DetectedRearFan,
                _fanService.DetectedFrontFan,
                _fanService.DetectedMem1Fan,
                _fanService.DetectedMem2Fan,
                _graphHoverX);
        }


        private void CmbCurveMemMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _isSyncingCurveUi)
                return;

            _syncedCurveProfile.CurveMemMode = GetSelectedCurveMemMode();
            UpdateCurveMemPercentUiState();

            UpdateCurveDirtyVisuals();

        }

        private void CurveMemPercent_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isSyncingCurveUi || CurveMemPercent == null)
                return;

            int clamped = GetSelectedCurveMemPercent();
            _syncedCurveProfile.CurveMemPercent = clamped;
            CurveMemPercent.Text = clamped.ToString(CultureInfo.InvariantCulture);
        }

        private CurveMemoryMode GetSelectedCurveMemMode() =>
            (CmbCurveMemMode != null && CmbCurveMemMode.SelectedIndex == 1)
                ? CurveMemoryMode.FollowCurve
                : CurveMemoryMode.FixedPercent;

        private int GetSelectedCurveMemPercent()
        {
            int fallback = _fanService.GetBiosDefaultMemPercent();
            int raw = CurveMemPercent != null
                ? ParseIntOrDefault(CurveMemPercent.Text, fallback)
                : fallback;
            return ClampRange(raw, Variables.MinSafeDutyPercent, Variables.MaxSafeDutyPercent);
        }

        private void UpdateCurveMemPercentUiState()
        {
            if (PanelCurveMemPercent == null)
                return;

            bool isFixed = GetSelectedCurveMemMode() == CurveMemoryMode.FixedPercent;
            PanelCurveMemPercent.IsEnabled = isFixed;
            PanelCurveMemPercent.Opacity = isFixed ? 1.0 : 0.45;
        }

        private static string GetProspectiveText(TextBox tb, string incoming)
        {
            string current = tb.Text ?? string.Empty;
            int start = Math.Max(0, Math.Min(tb.SelectionStart, current.Length));
            int length = Math.Max(0, Math.Min(tb.SelectionLength, current.Length - start));
            return current.Remove(start, length).Insert(start, incoming);
        }

        private void BtnRunAsAdmin_Click(object sender, RoutedEventArgs e) =>
            RestartAsAdministrator();

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded || _isSyncingSliders) return;

            int val = RoundPercent(e.NewValue);
            if (sender == SldCpu && TxtSldCpu != null) TxtSldCpu.Text = $"{val}%";
            else if (sender == SldRear && TxtSldRear != null) TxtSldRear.Text = $"{val}%";
            else if (sender == SldFront && TxtSldFront != null) TxtSldFront.Text = $"{val}%";
            else if (sender == SldMem && TxtSldMem != null) TxtSldMem.Text = $"{val}%";
        }

        private async void BtnModeBios_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.BiosAuto);
                return;
            }

            await SwitchToBiosAutoAsync();
        }

        private async void BtnModeManual_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.Manual);
                return;
            }

            await ApplyAllManualFromUiAsync();
        }

        private async void BtnModeCurve_Click(object sender, RoutedEventArgs e)
        {
            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.CustomCurve);
                return;
            }

            await ApplyCustomCurveFromUiAsync();
        }

        private async void BtnApplyManual_Click(object sender, RoutedEventArgs e) =>
            await ApplyAllManualFromUiAsync();

        private async void BtnApplyCurve_Click(object sender, RoutedEventArgs e) =>
            await ApplyCustomCurveFromUiAsync();

        private async void BtnSetCpu_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("CPU", Variables.RegPwmCpu, RoundPercent(SldCpu.Value));

        private async void BtnSetRear_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("Rear", Variables.RegPwmRear, RoundPercent(SldRear.Value));

        private async void BtnSetFront_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync("Front", Variables.RegPwmFront, RoundPercent(SldFront.Value));

        private async void BtnSetMem_Click(object sender, RoutedEventArgs e) =>
            await ApplySingleChannelFromUiAsync(GetMemoryChannelLabel(), Variables.RegPwmMem, RoundPercent(SldMem.Value));

        private async void BtnResetCurve_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_isCurveSyncedToCpu)
                {
                    var defaults = new FanProfile
                    {
                        CurveMemPercent = _fanService.GetBiosDefaultMemPercent()
                    };

                    defaults.Sanitize();
                    _syncedCurveProfile = defaults;
                    ApplySyncedCurveToUi(defaults);

                    string memSuffix = _fanService.DetectedAnyMemFan
                                            ? $" ({GetMemoryChannelLabel()}: Fixed {defaults.CurveMemPercent}%)"
                                            : string.Empty;

                    // If Custom Curve is currently active, apply the restored defaults immediately to hardware.
                    // Otherwise (Manual or BIOS Auto), only reset the UI boxes without changing the active fan mode.
                    if (_fanService.CurrentMode == FanControlMode.CustomCurve && ProcessHelper.IsRunningAsAdministrator())
                    {
                        CurvePoint[] points = ReadSyncedCurvePointsFromUi();
                        if (_fanService.ApplyCustomCurve(points, defaults.CurveMemMode, defaults.CurveMemPercent))
                        {
                            SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                            AppendLog(
                                $"Reset and applied default Fan Curve{memSuffix} [P1:{points[0].TempC}°C->{points[0].DutyPercent}%, P2:{points[1].TempC}°C->{points[1].DutyPercent}%, P3:{points[2].TempC}°C->{points[2].DutyPercent}%, P4:{points[3].TempC}°C->{points[3].DutyPercent}%].",
                                InfoBarSeverity.Success);
                            await PollAndRefreshUiAsync(waitForGate: true);
                        }
                    }
                    else
                    {
                        AppendLog(
                            $"Reset curve inputs to defaults{memSuffix} [P1:{defaults.CurveT1}°C->{defaults.CurveP1}%, P2:{defaults.CurveT2}°C->{defaults.CurveP2}%, P3:{defaults.CurveT3}°C->{defaults.CurveP3}%, P4:{defaults.CurveT4}°C->{defaults.CurveP4}%].",
                            InfoBarSeverity.Success);
                    }
                }
                else
                {
                    _advancedCurveProfile.ResetDefaults();
                    _advancedCurveProfile.IsSyncedToCpu = false;
                    _advancedCurveProfile.Sanitize();
                    ApplyIndependentCurveToUi(_advancedCurveProfile);

                    if (_fanService.CurrentMode == FanControlMode.CustomCurve && ProcessHelper.IsRunningAsAdministrator())
                    {
                        AdvancedCurveProfile curveProfile = CaptureIndependentCurveFromUi();
                        if (_fanService.ApplyAdvancedCurve(curveProfile))
                        {
                            var activeZones = new List<string>();
                            if (_fanService.DetectedCpuFan) activeZones.Add("CPU");
                            if (_fanService.DetectedRearFan) activeZones.Add("Rear");
                            if (_fanService.DetectedFrontFan) activeZones.Add("Front");
                            if (_fanService.DetectedAnyMemFan) activeZones.Add(GetMemoryChannelLabel());

                            SetActiveModeVisuals(FanControlMode.CustomCurve, curveApplied: true);
                            AppendLog(
                                $"Reset and applied default Fan Curve ({string.Join(", ", activeZones)}) [{FormatIndependentPointSummary(curveProfile, 1)}, {FormatIndependentPointSummary(curveProfile, 2)}, {FormatIndependentPointSummary(curveProfile, 3)}, {FormatIndependentPointSummary(curveProfile, 4)}].",
                                InfoBarSeverity.Success);
                            await PollAndRefreshUiAsync(waitForGate: true);
                        }
                    }
                    else
                    {
                        AppendLog(
                            $"Reset independent curve inputs to defaults [P1:{_advancedCurveProfile.T1}°C->{_advancedCurveProfile.CpuCurve.P1}%, P2:{_advancedCurveProfile.T2}°C->{_advancedCurveProfile.CpuCurve.P2}%, P3:{_advancedCurveProfile.T3}°C->{_advancedCurveProfile.CpuCurve.P3}%, P4:{_advancedCurveProfile.T4}°C->{_advancedCurveProfile.CpuCurve.P4}%].",
                            InfoBarSeverity.Success);
                    }
                }

                // Resetting restores defaults in memory without saving to JSON -> mark as unsaved (Red)
                _savedCurveSnapshot = null;
                _hasSavedCurveInSession = false;
                UpdateCurveDirtyVisuals();

            }

            catch (Exception ex)
            {
                AppendLog($"Failed to reset curve defaults: {ex.Message}", InfoBarSeverity.Error);
            }

        }

        private void BtnSaveProfile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                FanProfile profile = BuildProfileFromUi();
                FanCurveEngine.SaveProfile(profile);

                _hasSavedManualSpeeds = true;
                _hasSavedCurveMemSettings = true;
                _savedCurveSnapshot = BuildCurveSnapshot();
                _hasSavedCurveInSession = true;
                UpdateCurveDirtyVisuals();

                AppendLog($"Saved profile to {Variables.ProfileJsonPath}.", InfoBarSeverity.Success);
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to save profile: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) =>
            _consoleLog?.Clear();

        private void BtnExit_Click(object sender, RoutedEventArgs e) =>
            ExitApplication();

        #endregion
    }
}