using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Models;
using System;
using System.Diagnostics;
using System.Windows;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region System Tray Management

        /// <summary>
        /// Creates the system tray icon and wires its Fluent context menu actions.
        /// </summary>
        private void InitializeTrayIcon()
        {
            try
            {
                _trayHelper = new TrayIconHelper(this);
                _trayHelper.ShowRequested += RestoreFromTray;
                _trayHelper.BiosModeRequested += OnTrayBiosModeRequested;
                _trayHelper.ManualModeRequested += OnTrayManualModeRequested;
                _trayHelper.CurveModeRequested += OnTrayCurveModeRequested;
                _trayHelper.ExitRequested += ExitApplication;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Tray icon initialization failed: {ex}");
                AppendLog($"Warning: System tray icon could not be initialized ({ex.Message}).", InfoBarSeverity.Warning);
            }
        }

        /// <summary>
        /// Hides the main window from the screen and taskbar while keeping background polling active.
        /// </summary>
        private void HideToTray()
        {
            if (_trayHelper == null)
                return;

            ShowInTaskbar = false;
            Hide();
        }

        /// <summary>
        /// Restores the main window from the system tray and brings it to the foreground.
        /// </summary>
        private void RestoreFromTray()
        {
            ShowInTaskbar = true;
            Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Activate();
            Focus();
        }

        /// <summary>
        /// Requests a full application exit, bypassing hide-to-tray behavior.
        /// </summary>
        private void ExitApplication()
        {
            _allowClose = true;
            Close();
        }

        private async void OnTrayBiosModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.BiosAuto);
                return;
            }

            await SwitchToBiosAutoAsync();
        }

        private async void OnTrayManualModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.Manual);
                return;
            }

            await ApplyAllManualFromUiAsync();
        }

        private async void OnTrayCurveModeRequested()
        {
            if (_isUnsupportedHardware)
            {
                RestoreFromTray();
                return;
            }

            if (!ProcessHelper.IsRunningAsAdministrator())
            {
                RequestElevationForMode(FanControlMode.CustomCurve);
                return;
            }

            await ApplyCustomCurveFromUiAsync();
        }

        #endregion
    }
}