using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region UI State & Slider Sync

        /// <summary>
        /// Locks all hardware, profile, and elevation controls when running on non-HP Z440 hardware.
        /// </summary>
        private void FreezeForUnsupportedHardware()
        {
            _isUnsupportedHardware = true;

            BtnRunAsAdmin.Visibility = Visibility.Collapsed;
            BadgeConnStatus.Visibility = Visibility.Visible;
            SetConnectionBadge("Unsupported Hardware", OfflineBrush);
            SetBlockedModeVisuals("Not Supported", OfflineBrush);
            LblFooterBios.Text = "BIOS Idle Mode: Not Supported";

            BtnModeBios.IsEnabled = false;
            BtnModeManual.IsEnabled = false;
            BtnModeCurve.IsEnabled = false;
            BtnResetCurve.IsEnabled = false;
            BtnSaveProfile.IsEnabled = false;

            PanelThermalSensors.IsEnabled = false;
            PanelFanTelemetry.IsEnabled = false;
            PanelManualSpeed.IsEnabled = false;
            PanelCustomCurve.IsEnabled = false;
            SetCurveTabsEnabled(false);

            _trayHelper?.SetElevationState(isElevated: false, isUnsupportedHardware: true);

            AppendLog("This app only works on HP Z440.", InfoBarSeverity.Error);
        }

        /// <summary>
        /// Applies hardware duty percentage limits (5%–100%) to all manual sliders and curve inputs.
        /// </summary>
        private void ApplyDutyBoundsToUi()
        {
            int minPct = Variables.MinSafeDutyPercent;
            int maxPct = Variables.MaxSafeDutyPercent;

            if (LblManualHeader != null)
                LblManualHeader.Text = $"Manual Fan Speed ({minPct}% - {maxPct}%)";

            SldCpu.Minimum = SldRear.Minimum = SldFront.Minimum = SldMem.Minimum = minPct;
            SldCpu.Maximum = SldRear.Maximum = SldFront.Maximum = SldMem.Maximum = maxPct;

            SetManualSliderValues(
                RoundPercent(SldCpu.Value),
                RoundPercent(SldRear.Value),
                RoundPercent(SldFront.Value),
                RoundPercent(SldMem.Value));

            _syncedCurveProfile.Sanitize();
            _advancedCurveProfile.Sanitize();

            if (CurveMemPercent != null)
            {
                int memPct = ClampRange(
                    ParseIntOrDefault(CurveMemPercent.Text, _fanService.GetBiosDefaultMemPercent()),
                    minPct,
                    maxPct);
                _syncedCurveProfile.CurveMemPercent = memPct;
                CurveMemPercent.Text = memPct.ToString(CultureInfo.InvariantCulture);
                UpdateCurveMemPercentUiState();
            }

            ApplySyncedCurveToUi(_syncedCurveProfile);
        }

        /// <summary>
        /// Mirrors live BIOS PWM percentages onto the manual sliders while in BIOS Auto mode.
        /// </summary>
        private void SyncSlidersToTelemetry(Z440Telemetry snap)
        {
            if (snap == null) return;

            SetManualSliderValues(
                FanCurveEngine.PwmByteToPercent(snap.PwmCpu, Variables.RegPwmCpu),
                FanCurveEngine.PwmByteToPercent(snap.EffectiveRearPwm, Variables.RegPwmRear),
                FanCurveEngine.PwmByteToPercent(snap.PwmFront, Variables.RegPwmFront),
                FanCurveEngine.PwmByteToPercent(snap.PwmMem, Variables.RegPwmMem));
        }

        /// <summary>
        /// Programmatically updates all four manual sliders and percentage labels without firing user change logic.
        /// </summary>
        private void SetManualSliderValues(int cpuPct, int rearPct, int frontPct, int memPct)
        {
            _isSyncingSliders = true;
            try
            {
                int minPct = Variables.MinSafeDutyPercent;
                int maxPct = Variables.MaxSafeDutyPercent;

                SldCpu.Value = ClampRange(cpuPct, minPct, maxPct);
                SldRear.Value = ClampRange(rearPct, minPct, maxPct);
                SldFront.Value = ClampRange(frontPct, minPct, maxPct);
                SldMem.Value = ClampRange(memPct, minPct, maxPct);

                TxtSldCpu.Text = $"{RoundPercent(SldCpu.Value)}%";
                TxtSldRear.Text = $"{RoundPercent(SldRear.Value)}%";
                TxtSldFront.Text = $"{RoundPercent(SldFront.Value)}%";
                TxtSldMem.Text = $"{RoundPercent(SldMem.Value)}%";
            }
            finally
            {
                _isSyncingSliders = false;
            }
        }

        /// <summary>
        /// Keeps top mode buttons responsive for UAC elevation while locking hardware panels when unprivileged.
        /// </summary>
        private void SetHardwareControlsEnabled(bool isEnabled)
        {
            BtnModeBios.IsEnabled = true;
            BtnModeManual.IsEnabled = true;
            BtnModeCurve.IsEnabled = true;
            BtnResetCurve.IsEnabled = isEnabled;
            BtnSaveProfile.IsEnabled = isEnabled;

            if (!isEnabled)
            {
                PanelManualSpeed.IsEnabled = false;
                PanelCustomCurve.IsEnabled = false;
                SetCurveTabsEnabled(false);
                SetCurveEditorEnabled(false);
            }
            else
            {
                SetCurveTabsEnabled(true);
                UpdateModePanelsEnabled(_fanService.CurrentMode);
            }
        }

        /// <summary>
        /// Enables or disables the Curve and Live Graph tab buttons (disabled when unprivileged or on unsupported hardware).
        /// </summary>
        private void SetCurveTabsEnabled(bool isEnabled)
        {
            if (BtnTabCurveEditor != null)
                BtnTabCurveEditor.IsEnabled = isEnabled;

            if (BtnTabCurveGraph != null)
                BtnTabCurveGraph.IsEnabled = isEnabled;
        }

        /// <summary>
        /// Prompts for UAC elevation and restarts the application directly into the requested fan mode.
        /// </summary>
        private void RequestElevationForMode(FanControlMode targetMode)
        {
            string modeArg;
            switch (targetMode)
            {
                case FanControlMode.Manual:
                    modeArg = "manual";
                    break;
                case FanControlMode.CustomCurve:
                    modeArg = "curve";
                    break;
                default:
                    modeArg = "bios";
                    break;
            }

            RestartAsAdministrator($"--mode {modeArg}");
        }

        /// <summary>
        /// Validates x64 support, prompts for UAC elevation with optional CLI arguments,
        /// and exits the current unprivileged instance when the elevated child launches.
        /// </summary>
        private void RestartAsAdministrator(string arguments = null)
        {
            if (!Environment.Is64BitProcess)
            {
                AppendLog("Hardware control unavailable: 64-bit (x64) process required.", InfoBarSeverity.Error);
                return;
            }

            try
            {
                if (ProcessHelper.TryRestartAsAdministrator(arguments, out bool cancelled, out string error))
                {
                    App.ReleaseSingleInstanceLock();
                    ExitApplication();
                    return;
                }

                if (cancelled)
                {
                    AppendLog("Administrator elevation was cancelled by the user.", InfoBarSeverity.Warning);
                    if (!IsVisible)
                        _trayHelper?.ShowElevationRequiredNotice();
                }
                else if (!string.IsNullOrEmpty(error))
                {
                    AppendLog($"Failed to restart as Administrator: {error}", InfoBarSeverity.Error);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Failed to restart as Administrator: {ex.Message}", InfoBarSeverity.Error);
            }
        }

        /// <summary>
        /// Executes the mode requested via --mode command-line argument after elevated hardware startup.
        /// </summary>
        private async Task ApplyRequestedStartupModeAsync()
        {
            FanControlMode? requestedMode = GetRequestedStartupMode();
            if (!requestedMode.HasValue || _isClosing)
                return;

            switch (requestedMode.Value)
            {
                case FanControlMode.BiosAuto:
                    SetActiveModeVisuals(FanControlMode.BiosAuto);
                    AppendLog("Started in BIOS Auto Mode.", InfoBarSeverity.Success);
                    break;

                case FanControlMode.Manual:
                    await ApplyAllManualFromUiAsync();
                    break;

                case FanControlMode.CustomCurve:
                    await ApplyCustomCurveFromUiAsync();
                    break;
            }
        }

        /// <summary>
        /// Parses the --mode startup flag from process command-line arguments, if present.
        /// </summary>
        private static FanControlMode? GetRequestedStartupMode()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    string value = args[i + 1].Trim();
                    if (string.Equals(value, "bios", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.BiosAuto;
                    if (string.Equals(value, "manual", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.Manual;
                    if (string.Equals(value, "curve", StringComparison.OrdinalIgnoreCase))
                        return FanControlMode.CustomCurve;
                }
            }

            return null;
        }

        private void SetConnectionBadge(string text, Brush dotBrush)
        {
            LblConnStatus.Text = text;
            DotConnStatus.Fill = dotBrush;
        }

        /// <summary>
        /// Updates mode button highlights, active panel enablement, mode status labels,
        /// accent colors, and tray menu state to match the active fan control mode.
        /// </summary>
        private void SetActiveModeVisuals(FanControlMode mode, bool curveApplied = false)
        {
            BtnModeBios.Appearance = mode == FanControlMode.BiosAuto ? ControlAppearance.Primary : ControlAppearance.Secondary;
            BtnModeManual.Appearance = mode == FanControlMode.Manual ? ControlAppearance.Primary : ControlAppearance.Secondary;
            BtnModeCurve.Appearance = mode == FanControlMode.CustomCurve ? ControlAppearance.Primary : ControlAppearance.Secondary;

            if (ProcessHelper.IsRunningAsAdministrator())
                UpdateModePanelsEnabled(mode);

            switch (mode)
            {
                case FanControlMode.BiosAuto:
                    ApplyModeAccent(SymbolRegular.ShieldCheckmark24, BiosModeBrush);
                    LblActiveMode.Text = "BIOS Auto";
                    LblCurveOut.Text = "BIOS Auto";
                    break;

                case FanControlMode.Manual:
                    ApplyModeAccent(SymbolRegular.Options24, ManualModeBrush);
                    LblActiveMode.Text = "Manual";
                    LblCurveOut.Text = "Manual Override";
                    break;

                case FanControlMode.CustomCurve:
                    ApplyModeAccent(SymbolRegular.DataTrending24, CurveModeBrush);
                    LblActiveMode.Text = "Custom Curve";
                    if (!curveApplied)
                        LblCurveOut.Text = "Pending Apply";
                    break;
            }

            _trayHelper?.UpdateActiveMode(mode);
        }

        /// <summary>
        /// Synchronizes the active mode icon, mode badge text, and Curve Target Output text color.
        /// </summary>
        private void ApplyModeAccent(SymbolRegular iconSymbol, Brush accentBrush)
        {
            if (IconActiveMode != null)
            {
                IconActiveMode.Symbol = iconSymbol;
                IconActiveMode.Foreground = accentBrush;
            }

            LblActiveMode.Foreground = accentBrush;
            LblCurveOut.Foreground = accentBrush;
        }

        private void SetBlockedModeVisuals(string statusText, Brush statusBrush)
        {
            BtnModeBios.Appearance = ControlAppearance.Secondary;
            BtnModeManual.Appearance = ControlAppearance.Secondary;
            BtnModeCurve.Appearance = ControlAppearance.Secondary;

            ApplyModeAccent(SymbolRegular.LockClosed24, statusBrush);
            LblActiveMode.Text = statusText;
            LblBiosIdleMode.Text = statusText;
            LblCurveOut.Text = statusText;
        }

        /// <summary>
        /// Enables Manual controls only in Manual mode while keeping the Custom Curve panel container
        /// active so the Live Graph tab stays interactive in all modes.
        /// </summary>
        private void UpdateModePanelsEnabled(FanControlMode mode)
        {
            PanelManualSpeed.IsEnabled = mode == FanControlMode.Manual;

            // Keep PanelCustomCurve enabled so Curve / Live Graph tabs stay clickable in all modes
            PanelCustomCurve.IsEnabled = true;
            SetCurveEditorEnabled(mode == FanControlMode.CustomCurve);
        }

        /// <summary>
        /// Enables or disables the curve editor inputs and Apply button based on active mode.
        /// </summary>
        private void SetCurveEditorEnabled(bool isCurveActive)
        {
            if (ChkSyncAllToCpu != null)
            {
                ChkSyncAllToCpu.IsEnabled = isCurveActive;
                ChkSyncAllToCpu.Opacity = isCurveActive ? 1.0 : 0.65;
            }

            if (GridUnifiedCurveTable != null)
            {
                GridUnifiedCurveTable.IsEnabled = isCurveActive;
                GridUnifiedCurveTable.Opacity = isCurveActive ? 1.0 : 0.55;
            }

            if (RowCurveMem != null)
            {
                RowCurveMem.IsEnabled = isCurveActive;
                RowCurveMem.Opacity = isCurveActive ? 1.0 : 0.55;
            }

            if (BtnApplyCurve != null)
                BtnApplyCurve.IsEnabled = isCurveActive && _fanService.DetectedAnyFan;
        }

        #endregion
    }
}