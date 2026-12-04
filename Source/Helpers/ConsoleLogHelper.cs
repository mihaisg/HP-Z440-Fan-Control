using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Controls;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Maintains a thread-safe, bounded, timestamped log buffer bound to a WPF console TextBox.
    /// </summary>
    public sealed class ConsoleLogHelper
    {
        #region Constants

        private const int DefaultMaxLines = 250;
        private const double BottomSnapThresholdPx = 24.0;

        #endregion

        #region Fields

        private readonly TextBox _console;
        private readonly Queue<string> _buffer;
        private readonly int _maxLines;

        #endregion

        #region Constructor

        /// <summary>
        /// Initializes a bounded console logger for the target TextBox.
        /// </summary>
        public ConsoleLogHelper(TextBox console, int maxLines = DefaultMaxLines)
        {
            _console = console;
            _maxLines = maxLines > 0 ? maxLines : DefaultMaxLines;
            _buffer = new Queue<string>(_maxLines);
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Appends a single-line timestamped entry, evicting the oldest entry once the buffer is full
        /// and anchoring the user's scroll position when scrolled up. Safe to call from any thread.
        /// </summary>
        public void Append(string message)
        {
            if (_console == null)
                return;

            string normalized = NormalizeMessage(message);
            if (string.IsNullOrEmpty(normalized))
                return;

            if (!_console.Dispatcher.CheckAccess())
            {
                _console.Dispatcher.BeginInvoke(new Action(() => AppendOnUiThread(normalized)));
                return;
            }

            AppendOnUiThread(normalized);
        }

        /// <summary>
        /// Clears both the internal ring buffer and the bound TextBox. Safe to call from any thread.
        /// </summary>
        public void Clear()
        {
            if (_console == null)
            {
                _buffer.Clear();
                return;
            }

            if (!_console.Dispatcher.CheckAccess())
            {
                _console.Dispatcher.BeginInvoke(new Action(ClearOnUiThread));
                return;
            }

            ClearOnUiThread();
        }

        #endregion

        #region Internal Helpers

        private void AppendOnUiThread(string normalizedMessage)
        {
            try
            {
                bool isAtBottom = IsScrolledToBottom();
                double previousVerticalOffset = _console.VerticalOffset;
                double previousHorizontalOffset = _console.HorizontalOffset;
                double estimatedLineHeight = _buffer.Count > 0
                    ? _console.ExtentHeight / _buffer.Count
                    : 0.0;

                bool evicted = false;
                if (_buffer.Count >= _maxLines)
                {
                    _buffer.Dequeue();
                    evicted = true;
                }

                string line = $"[{DateTime.Now:HH:mm:ss}] {normalizedMessage}";
                _buffer.Enqueue(line);

                if (!evicted)
                {
                    _console.AppendText(line + Environment.NewLine);
                }
                else
                {
                    _console.Text = string.Join(Environment.NewLine, _buffer) + Environment.NewLine;
                }

                if (isAtBottom)
                {
                    _console.ScrollToEnd();
                }
                else if (evicted)
                {
                    double anchoredVerticalOffset = Math.Max(0.0, previousVerticalOffset - estimatedLineHeight);
                    _console.ScrollToVerticalOffset(anchoredVerticalOffset);
                    _console.ScrollToHorizontalOffset(previousHorizontalOffset);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ConsoleLogHelper.AppendOnUiThread failed: {ex.Message}");
            }
        }

        private void ClearOnUiThread()
        {
            try
            {
                _buffer.Clear();
                _console?.Clear();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ConsoleLogHelper.ClearOnUiThread failed: {ex.Message}");
            }
        }

        private bool IsScrolledToBottom()
        {
            return _console.ViewportHeight <= 0 ||
                   _console.ExtentHeight <= _console.ViewportHeight ||
                   (_console.VerticalOffset + _console.ViewportHeight >= _console.ExtentHeight - BottomSnapThresholdPx);
        }

        private static string NormalizeMessage(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return null;

            string flattened = message
                .Replace("\r\n", " ")
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();

            return string.IsNullOrWhiteSpace(flattened) ? null : flattened;
        }

        #endregion
    }
}