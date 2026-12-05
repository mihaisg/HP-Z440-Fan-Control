using HP_Z440_FanControl.Hardware;
using HP_Z440_FanControl.Helpers;
using HP_Z440_FanControl.Services;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Wpf.Ui.Controls;

namespace HP_Z440_FanControl
{
    public partial class MainWindow
    {
        #region Formatting & Parsing Helpers

        /// <summary>Formats a sensor temperature reading in degrees Celsius, or "-- °C" when unavailable.</summary>
        private static string FormatTemp(int tempC) =>
            tempC > 0 ? $"{tempC} °C" : "-- °C";

        /// <summary>Formats a fan tachometer reading alongside its effective PWM duty percentage.</summary>
        private static string FormatRpmWithDuty(int rpm, byte pwmByte, byte regOffset) =>
            $"{rpm} RPM ({FanCurveEngine.PwmByteToPercent(pwmByte, regOffset)}%)";

        /// <summary>Rounds a slider value to the nearest integer duty percentage.</summary>
        private static int RoundPercent(double value) =>
            (int)Math.Round(value);

        /// <summary>Parses a non-negative invariant-culture integer from text, returning <paramref name="fallback"/> if invalid.</summary>
        private static int ParseIntOrDefault(string text, int fallback) =>
            int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                ? value
                : fallback;

        /// <summary>Clamps an integer <paramref name="value"/> into [<paramref name="min"/>, <paramref name="max"/>].</summary>
        private static int ClampRange(int value, int min, int max) =>
            Math.Max(min, Math.Min(max, value));

        /// <summary>
        /// Writes a message to the Activity Log and optionally displays it in the self-closing InfoBar.
        /// </summary>
        private void AppendLog(
            string message,
            InfoBarSeverity severity = InfoBarSeverity.Informational,
            bool showInfoBar = true)
        {
            _consoleLog?.Append(message);

            if (showInfoBar)
                ShowStatus(message, severity);
        }

        private struct StatusBannerItem
        {
            public readonly string Message;
            public readonly InfoBarSeverity Severity;

            public StatusBannerItem(string message, InfoBarSeverity severity)
            {
                Message = message;
                Severity = severity;
            }
        }

        /// <summary>
        /// Enqueues a status message so multiple rapid notifications display sequentially without overwriting each other.
        /// </summary>
        private void ShowStatus(string message, InfoBarSeverity severity)
        {
            if (_isClosing || StatusInfoBar == null || string.IsNullOrWhiteSpace(message))
                return;

            // Ignore exact back-to-back duplicates
            if (_statusQueue.Count > 0)
            {
                StatusBannerItem last = _statusQueue[_statusQueue.Count - 1];
                if (last.Severity == severity && string.Equals(last.Message, message, StringComparison.Ordinal))
                    return;
            }
            else if (StatusInfoBar.IsOpen &&
                     StatusInfoBar.Severity == severity &&
                     string.Equals(StatusInfoBar.Message, message, StringComparison.Ordinal))
            {
                return;
            }

            // Cap backlog during rapid clicks without dropping queued Warnings/Errors first
            if (_statusQueue.Count >= MaxStatusQueueSize)
            {
                int dropIndex = _statusQueue.FindIndex(
                    x => x.Severity != InfoBarSeverity.Warning && x.Severity != InfoBarSeverity.Error);
                _statusQueue.RemoveAt(dropIndex >= 0 ? dropIndex : 0);
            }

            _statusQueue.Add(new StatusBannerItem(message, severity));
            _statusWakeSignal?.TrySetResult(true);

            if (!_isProcessingStatusQueue)
                ProcessStatusQueueAsync();
        }

        /// <summary>
        /// Drains queued status banners one at a time, shortening hold duration when additional messages are waiting.
        /// </summary>
        private async void ProcessStatusQueueAsync()
        {
            if (_isProcessingStatusQueue)
                return;

            _isProcessingStatusQueue = true;
            try
            {
                while (!_isClosing && _statusQueue.Count > 0 && StatusInfoBar != null)
                {
                    StatusBannerItem item = _statusQueue[0];
                    _statusQueue.RemoveAt(0);

                    StatusInfoBar.Message = item.Message;
                    StatusInfoBar.Severity = item.Severity;

                    switch (item.Severity)
                    {
                        case InfoBarSeverity.Informational:
                            StatusInfoBar.Title = "Information";
                            break;
                        case InfoBarSeverity.Success:
                            StatusInfoBar.Title = "Success";
                            break;
                        case InfoBarSeverity.Warning:
                            StatusInfoBar.Title = "Warning";
                            break;
                        case InfoBarSeverity.Error:
                            StatusInfoBar.Title = "Error";
                            break;
                        default:
                            StatusInfoBar.Title = item.Severity.ToString();
                            break;
                    }

                    StatusInfoBar.IsOpen = true;

                    int minHoldMs = (item.Severity == InfoBarSeverity.Warning || item.Severity == InfoBarSeverity.Error)
                        ? StatusBannerAlertHoldMs
                        : StatusBannerMinHoldMs;

                    Stopwatch shownTimer = Stopwatch.StartNew();
                    while (!_isClosing && StatusInfoBar != null && StatusInfoBar.IsOpen)
                    {
                        _statusWakeSignal = new TaskCompletionSource<bool>();
                        int targetMs = _statusQueue.Count > 0 ? minHoldMs : StatusBannerDurationMs;
                        int waitMs = targetMs - (int)shownTimer.ElapsedMilliseconds;
                        if (waitMs <= 0)
                            break;

                        await Task.WhenAny(Task.Delay(waitMs), _statusWakeSignal.Task);
                    }

                    _statusWakeSignal = null;
                    if (_isClosing || StatusInfoBar == null)
                        break;

                    bool wasOpen = StatusInfoBar.IsOpen;
                    StatusInfoBar.IsOpen = false;

                    if (wasOpen && _statusQueue.Count > 0)
                        await Task.Delay(StatusBannerGapMs);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ProcessStatusQueueAsync error: {ex.Message}");
            }
            finally
            {
                _statusWakeSignal = null;
                _isProcessingStatusQueue = false;
            }
        }

        #endregion
    }
}