using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using HP_Z440_FanControl.Services;
using System;
using System.Globalization;
using System.IO;
using System.Windows;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region Profile UI Mapping

        /// <summary>
        /// Captures the synced 4-point curve and Memory Fan settings from the UI into <see cref="_syncedCurveProfile"/>.
        /// </summary>
        private FanProfile CaptureSyncedCurveFromUi()
        {
            _syncedCurveProfile.CurveT1 = ParseIntOrDefault(CurveT1.Text, FanProfile.DefaultCurveT1);
            _syncedCurveProfile.CurveP1 = ParseIntOrDefault(CurveP1.Text, FanProfile.DefaultCurveP1);
            _syncedCurveProfile.CurveT2 = ParseIntOrDefault(CurveT2.Text, FanProfile.DefaultCurveT2);
            _syncedCurveProfile.CurveP2 = ParseIntOrDefault(CurveP2.Text, FanProfile.DefaultCurveP2);
            _syncedCurveProfile.CurveT3 = ParseIntOrDefault(CurveT3.Text, FanProfile.DefaultCurveT3);
            _syncedCurveProfile.CurveP3 = ParseIntOrDefault(CurveP3.Text, FanProfile.DefaultCurveP3);
            _syncedCurveProfile.CurveT4 = ParseIntOrDefault(CurveT4.Text, FanProfile.DefaultCurveT4);
            _syncedCurveProfile.CurveP4 = ParseIntOrDefault(CurveP4.Text, FanProfile.DefaultCurveP4);
            _syncedCurveProfile.CurveMemMode = GetSelectedCurveMemMode();
            _syncedCurveProfile.CurveMemPercent = GetSelectedCurveMemPercent();

            _syncedCurveProfile.Sanitize();
            ApplySyncedCurveToUi(_syncedCurveProfile);
            return _syncedCurveProfile;
        }

        /// <summary>
        /// Captures all 4 independent channel columns from the UI into <see cref="_advancedCurveProfile"/>
        /// without affecting <see cref="_syncedCurveProfile"/>.
        /// </summary>
        private AdvancedCurveProfile CaptureIndependentCurveFromUi()
        {
            _advancedCurveProfile.IsSyncedToCpu = false;
            _advancedCurveProfile.T1 = ParseIntOrDefault(CurveT1.Text, FanProfile.DefaultCurveT1);
            _advancedCurveProfile.T2 = ParseIntOrDefault(CurveT2.Text, FanProfile.DefaultCurveT2);
            _advancedCurveProfile.T3 = ParseIntOrDefault(CurveT3.Text, FanProfile.DefaultCurveT3);
            _advancedCurveProfile.T4 = ParseIntOrDefault(CurveT4.Text, FanProfile.DefaultCurveT4);

            _advancedCurveProfile.CpuCurve.P1 = ParseIntOrDefault(CurveP1.Text, FanProfile.DefaultCurveP1);
            _advancedCurveProfile.CpuCurve.P2 = ParseIntOrDefault(CurveP2.Text, FanProfile.DefaultCurveP2);
            _advancedCurveProfile.CpuCurve.P3 = ParseIntOrDefault(CurveP3.Text, FanProfile.DefaultCurveP3);
            _advancedCurveProfile.CpuCurve.P4 = ParseIntOrDefault(CurveP4.Text, FanProfile.DefaultCurveP4);

            if (CurveRearP1 != null)
            {
                _advancedCurveProfile.RearCurve.P1 = ParseIntOrDefault(CurveRearP1.Text, FanProfile.DefaultCurveP1);
                _advancedCurveProfile.RearCurve.P2 = ParseIntOrDefault(CurveRearP2.Text, FanProfile.DefaultCurveP2);
                _advancedCurveProfile.RearCurve.P3 = ParseIntOrDefault(CurveRearP3.Text, FanProfile.DefaultCurveP3);
                _advancedCurveProfile.RearCurve.P4 = ParseIntOrDefault(CurveRearP4.Text, FanProfile.DefaultCurveP4);
            }

            if (CurveFrontP1 != null)
            {
                _advancedCurveProfile.FrontCurve.P1 = ParseIntOrDefault(CurveFrontP1.Text, FanProfile.DefaultCurveP1);
                _advancedCurveProfile.FrontCurve.P2 = ParseIntOrDefault(CurveFrontP2.Text, FanProfile.DefaultCurveP2);
                _advancedCurveProfile.FrontCurve.P3 = ParseIntOrDefault(CurveFrontP3.Text, FanProfile.DefaultCurveP3);
                _advancedCurveProfile.FrontCurve.P4 = ParseIntOrDefault(CurveFrontP4.Text, FanProfile.DefaultCurveP4);
            }

            if (CurveMemP1 != null)
            {
                _advancedCurveProfile.MemCurve.P1 = ParseIntOrDefault(CurveMemP1.Text, FanProfile.DefaultCurveP1);
                _advancedCurveProfile.MemCurve.P2 = ParseIntOrDefault(CurveMemP2.Text, FanProfile.DefaultCurveP2);
                _advancedCurveProfile.MemCurve.P3 = ParseIntOrDefault(CurveMemP3.Text, FanProfile.DefaultCurveP3);
                _advancedCurveProfile.MemCurve.P4 = ParseIntOrDefault(CurveMemP4.Text, FanProfile.DefaultCurveP4);
            }

            _advancedCurveProfile.Sanitize();
            ApplyIndependentCurveToUi(_advancedCurveProfile);
            return _advancedCurveProfile;
        }

        /// <summary>
        /// Reads current manual sliders and preserved synced curve settings into a sanitized <see cref="FanProfile"/>.
        /// </summary>
        private FanProfile BuildProfileFromUi()
        {
            if (_isCurveSyncedToCpu)
                CaptureSyncedCurveFromUi();
            else
                CaptureIndependentCurveFromUi();

            _advancedCurveProfile.IsSyncedToCpu = _isCurveSyncedToCpu;

            var profile = new FanProfile
            {
                Mode = FanControlMode.BiosAuto,
                ManualCpu = RoundPercent(SldCpu.Value),
                ManualRear = RoundPercent(SldRear.Value),
                ManualFront = RoundPercent(SldFront.Value),
                ManualMem = RoundPercent(SldMem.Value),
                CurveT1 = _syncedCurveProfile.CurveT1,
                CurveP1 = _syncedCurveProfile.CurveP1,
                CurveT2 = _syncedCurveProfile.CurveT2,
                CurveP2 = _syncedCurveProfile.CurveP2,
                CurveT3 = _syncedCurveProfile.CurveT3,
                CurveP3 = _syncedCurveProfile.CurveP3,
                CurveT4 = _syncedCurveProfile.CurveT4,
                CurveP4 = _syncedCurveProfile.CurveP4,
                CurveMemMode = _syncedCurveProfile.CurveMemMode,
                CurveMemPercent = _syncedCurveProfile.CurveMemPercent,
                AdvancedCurve = _advancedCurveProfile
            };

            profile.Sanitize();
            return profile;
        }

        /// <summary>
        /// Builds the sanitized 4-point curve array from the synced UI text boxes.
        /// </summary>
        private CurvePoint[] ReadSyncedCurvePointsFromUi()
        {
            FanProfile sanitized = CaptureSyncedCurveFromUi();
            return new[]
            {
                new CurvePoint(sanitized.CurveT1, sanitized.CurveP1),
                new CurvePoint(sanitized.CurveT2, sanitized.CurveP2),
                new CurvePoint(sanitized.CurveT3, sanitized.CurveP3),
                new CurvePoint(sanitized.CurveT4, sanitized.CurveP4)
            };
        }

        /// <summary>
        /// Populates the curve table and Memory bar controls from a synced <see cref="FanProfile"/>.
        /// </summary>
        private void ApplySyncedCurveToUi(FanProfile profile)
        {
            if (profile == null)
                return;

            _isSyncingCurveUi = true;
            try
            {
                if (ChkSyncAllToCpu != null)
                    ChkSyncAllToCpu.IsChecked = true;

                CurveT1.Text = profile.CurveT1.ToString(CultureInfo.InvariantCulture);
                CurveT2.Text = profile.CurveT2.ToString(CultureInfo.InvariantCulture);
                CurveT3.Text = profile.CurveT3.ToString(CultureInfo.InvariantCulture);
                CurveT4.Text = profile.CurveT4.ToString(CultureInfo.InvariantCulture);

                string p1 = profile.CurveP1.ToString(CultureInfo.InvariantCulture);
                string p2 = profile.CurveP2.ToString(CultureInfo.InvariantCulture);
                string p3 = profile.CurveP3.ToString(CultureInfo.InvariantCulture);
                string p4 = profile.CurveP4.ToString(CultureInfo.InvariantCulture);

                CurveP1.Text = p1;
                CurveP2.Text = p2;
                CurveP3.Text = p3;
                CurveP4.Text = p4;

                if (CurveRearP1 != null)
                {
                    CurveRearP1.Text = p1;
                    CurveRearP2.Text = p2;
                    CurveRearP3.Text = p3;
                    CurveRearP4.Text = p4;
                }

                if (CurveFrontP1 != null)
                {
                    CurveFrontP1.Text = p1;
                    CurveFrontP2.Text = p2;
                    CurveFrontP3.Text = p3;
                    CurveFrontP4.Text = p4;
                }

                ApplySyncedMemoryControlsToUi(profile);
                UpdateSyncedColumnsVisualState(isSyncedToCpu: true);
            }
            finally
            {
                _isSyncingCurveUi = false;
            }
        }

        /// <summary>
        /// Updates the Memory mode dropdown and fixed percentage input from <paramref name="profile"/>.
        /// </summary>
        private void ApplySyncedMemoryControlsToUi(FanProfile profile)
        {
            if (CmbCurveMemMode != null)
                CmbCurveMemMode.SelectedIndex = profile.CurveMemMode == CurveMemoryMode.FollowCurve ? 1 : 0;

            if (CurveMemPercent != null)
                CurveMemPercent.Text = profile.CurveMemPercent.ToString(CultureInfo.InvariantCulture);

            UpdateCurveMemPercentUiState();
        }

        /// <summary>
        /// Populates all four independent fan columns from an <see cref="AdvancedCurveProfile"/>.
        /// </summary>
        private void ApplyIndependentCurveToUi(AdvancedCurveProfile profile)
        {
            if (profile == null)
                return;

            _isSyncingCurveUi = true;
            try
            {
                if (ChkSyncAllToCpu != null)
                    ChkSyncAllToCpu.IsChecked = false;

                CurveT1.Text = profile.T1.ToString(CultureInfo.InvariantCulture);
                CurveT2.Text = profile.T2.ToString(CultureInfo.InvariantCulture);
                CurveT3.Text = profile.T3.ToString(CultureInfo.InvariantCulture);
                CurveT4.Text = profile.T4.ToString(CultureInfo.InvariantCulture);

                CurveP1.Text = profile.CpuCurve.P1.ToString(CultureInfo.InvariantCulture);
                CurveP2.Text = profile.CpuCurve.P2.ToString(CultureInfo.InvariantCulture);
                CurveP3.Text = profile.CpuCurve.P3.ToString(CultureInfo.InvariantCulture);
                CurveP4.Text = profile.CpuCurve.P4.ToString(CultureInfo.InvariantCulture);

                if (CurveRearP1 != null)
                {
                    CurveRearP1.Text = profile.RearCurve.P1.ToString(CultureInfo.InvariantCulture);
                    CurveRearP2.Text = profile.RearCurve.P2.ToString(CultureInfo.InvariantCulture);
                    CurveRearP3.Text = profile.RearCurve.P3.ToString(CultureInfo.InvariantCulture);
                    CurveRearP4.Text = profile.RearCurve.P4.ToString(CultureInfo.InvariantCulture);
                }

                if (CurveFrontP1 != null)
                {
                    CurveFrontP1.Text = profile.FrontCurve.P1.ToString(CultureInfo.InvariantCulture);
                    CurveFrontP2.Text = profile.FrontCurve.P2.ToString(CultureInfo.InvariantCulture);
                    CurveFrontP3.Text = profile.FrontCurve.P3.ToString(CultureInfo.InvariantCulture);
                    CurveFrontP4.Text = profile.FrontCurve.P4.ToString(CultureInfo.InvariantCulture);
                }

                if (CurveMemP1 != null)
                {
                    CurveMemP1.Text = profile.MemCurve.P1.ToString(CultureInfo.InvariantCulture);
                    CurveMemP2.Text = profile.MemCurve.P2.ToString(CultureInfo.InvariantCulture);
                    CurveMemP3.Text = profile.MemCurve.P3.ToString(CultureInfo.InvariantCulture);
                    CurveMemP4.Text = profile.MemCurve.P4.ToString(CultureInfo.InvariantCulture);
                }

                UpdateSyncedColumnsVisualState(isSyncedToCpu: false);
            }
            finally
            {
                _isSyncingCurveUi = false;
            }
        }

        /// <summary>
        /// Dims and locks non-CPU columns when synced to CPU, or unlocks them for independent editing.
        /// </summary>
        private void UpdateSyncedColumnsVisualState(bool isSyncedToCpu)
        {
            bool allowNonCpuEdit = !isSyncedToCpu;
            double columnOpacity = isSyncedToCpu ? 0.55 : 1.0;

            SetColumnEditableState(ColHeaderRear, CellRearP1, CellRearP2, CellRearP3, CellRearP4, allowNonCpuEdit, columnOpacity);
            SetColumnEditableState(ColHeaderFront, CellFrontP1, CellFrontP2, CellFrontP3, CellFrontP4, allowNonCpuEdit, columnOpacity);
            SetColumnEditableState(ColHeaderMem, CellMemP1, CellMemP2, CellMemP3, CellMemP4, allowNonCpuEdit, columnOpacity);
        }

        private static void SetColumnEditableState(
            UIElement header,
            UIElement p1,
            UIElement p2,
            UIElement p3,
            UIElement p4,
            bool isEnabled,
            double opacity)
        {
            if (header != null) header.Opacity = opacity;
            SetCellState(p1, isEnabled, opacity);
            SetCellState(p2, isEnabled, opacity);
            SetCellState(p3, isEnabled, opacity);
            SetCellState(p4, isEnabled, opacity);
        }

        private static void SetCellState(UIElement cell, bool isEnabled, double opacity)
        {
            if (cell == null) return;
            cell.IsEnabled = isEnabled;
            cell.Opacity = opacity;
        }

        /// <summary>
        /// Loads saved manual speeds, curve points, and sync toggle from JSON into the UI
        /// without overriding BIOS Auto mode at startup.
        /// </summary>
        private void LoadSavedProfile()
        {
            try
            {
                FanProfile profile = FanCurveEngine.LoadProfile(out bool deletedIncompatible);
                if (profile != null)
                {
                    SetManualSliderValues(profile.ManualCpu, profile.ManualRear, profile.ManualFront, profile.ManualMem);
                    _hasSavedManualSpeeds = true;
                    _hasSavedCurveMemSettings = true;
                    _syncedCurveProfile = profile;
                    _advancedCurveProfile = profile.AdvancedCurve ?? new AdvancedCurveProfile();
                }
                else
                {
                    _advancedCurveProfile = new AdvancedCurveProfile();
                }

                _advancedCurveProfile.Sanitize();

                _isCurveSyncedToCpu = _advancedCurveProfile.IsSyncedToCpu;
                if (_isCurveSyncedToCpu)
                {
                    ApplySyncedCurveToUi(_syncedCurveProfile);
                }
                else
                {
                    _isSyncingCurveUi = true;
                    try
                    {
                        ApplySyncedMemoryControlsToUi(_syncedCurveProfile);
                    }
                    finally
                    {
                        _isSyncingCurveUi = false;
                    }

                    ApplyIndependentCurveToUi(_advancedCurveProfile);
                }

                if (profile != null)
                {
                    AppendLog($"Loaded saved manual speeds and curve points from {Path.GetFileName(Variables.ProfileJsonPath)} (BIOS Auto remains active until you select Manual or Custom Curve).", InfoBarSeverity.Informational);
                }
                else if (deletedIncompatible)
                {
                    AppendLog($"Deleted outdated or incompatible profile {Path.GetFileName(Variables.ProfileJsonPath)} and reset to defaults.", InfoBarSeverity.Warning);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Could not load saved profile (using defaults): {ex.Message}", InfoBarSeverity.Warning);
            }
        }

        /// <summary>
        /// Builds a normalized snapshot of both synced and independent curve values (ignoring which view is currently toggled).
        /// </summary>
        private string BuildCurveSnapshot()
        {
            string syncedPart = _isCurveSyncedToCpu
                ? $"{CurveT1?.Text?.Trim()},{CurveT2?.Text?.Trim()},{CurveT3?.Text?.Trim()},{CurveT4?.Text?.Trim()}|" +
                  $"{CurveP1?.Text?.Trim()},{CurveP2?.Text?.Trim()},{CurveP3?.Text?.Trim()},{CurveP4?.Text?.Trim()}|" +
                  $"{CmbCurveMemMode?.SelectedIndex ?? 0}:{CurveMemPercent?.Text?.Trim()}"
                : $"{_syncedCurveProfile.CurveT1},{_syncedCurveProfile.CurveT2},{_syncedCurveProfile.CurveT3},{_syncedCurveProfile.CurveT4}|" +
                  $"{_syncedCurveProfile.CurveP1},{_syncedCurveProfile.CurveP2},{_syncedCurveProfile.CurveP3},{_syncedCurveProfile.CurveP4}|" +
                  $"{(_syncedCurveProfile.CurveMemMode == CurveMemoryMode.FollowCurve ? 1 : 0)}:{_syncedCurveProfile.CurveMemPercent}";

            string indPart = !_isCurveSyncedToCpu
                ? $"{CurveT1?.Text?.Trim()},{CurveT2?.Text?.Trim()},{CurveT3?.Text?.Trim()},{CurveT4?.Text?.Trim()}|" +
                  $"{CurveP1?.Text?.Trim()},{CurveP2?.Text?.Trim()},{CurveP3?.Text?.Trim()},{CurveP4?.Text?.Trim()}|" +
                  $"{CurveRearP1?.Text?.Trim()},{CurveRearP2?.Text?.Trim()},{CurveRearP3?.Text?.Trim()},{CurveRearP4?.Text?.Trim()}|" +
                  $"{CurveFrontP1?.Text?.Trim()},{CurveFrontP2?.Text?.Trim()},{CurveFrontP3?.Text?.Trim()},{CurveFrontP4?.Text?.Trim()}|" +
                  $"{CurveMemP1?.Text?.Trim()},{CurveMemP2?.Text?.Trim()},{CurveMemP3?.Text?.Trim()},{CurveMemP4?.Text?.Trim()}"
                : $"{_advancedCurveProfile.T1},{_advancedCurveProfile.T2},{_advancedCurveProfile.T3},{_advancedCurveProfile.T4}|" +
                  $"{_advancedCurveProfile.CpuCurve.P1},{_advancedCurveProfile.CpuCurve.P2},{_advancedCurveProfile.CpuCurve.P3},{_advancedCurveProfile.CpuCurve.P4}|" +
                  $"{_advancedCurveProfile.RearCurve.P1},{_advancedCurveProfile.RearCurve.P2},{_advancedCurveProfile.RearCurve.P3},{_advancedCurveProfile.RearCurve.P4}|" +
                  $"{_advancedCurveProfile.FrontCurve.P1},{_advancedCurveProfile.FrontCurve.P2},{_advancedCurveProfile.FrontCurve.P3},{_advancedCurveProfile.FrontCurve.P4}|" +
                  $"{_advancedCurveProfile.MemCurve.P1},{_advancedCurveProfile.MemCurve.P2},{_advancedCurveProfile.MemCurve.P3},{_advancedCurveProfile.MemCurve.P4}";

            return $"{syncedPart}||{indPart}";
        }

        /// <summary>
        /// Updates the Custom 4-Point Curve header color: Red when unsaved/reset, Green when saved, Default on load.
        /// </summary>
        private void UpdateCurveDirtyVisuals()
        {
            if (LblCustomCurveHeader == null)
                return;

            bool isDirty = _savedCurveSnapshot == null ||
                           !string.Equals(BuildCurveSnapshot(), _savedCurveSnapshot, StringComparison.Ordinal);

            LblCustomCurveHeader.Text = "Custom 4-Point Curve (2 °C Hysteresis)" + (isDirty ? " — JSON Not Saved" : (_hasSavedCurveInSession ? " — JSON Saved" : string.Empty));

            if (isDirty)
                LblCustomCurveHeader.Foreground = UnsavedCurveBrush;
            else if (_hasSavedCurveInSession)
                LblCustomCurveHeader.Foreground = OnlineBrush;
            else
                LblCustomCurveHeader.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        }

        #endregion
    }
}