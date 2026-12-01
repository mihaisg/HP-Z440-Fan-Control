using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Controls;

namespace HP_Z440_FanControl.Helpers
{
    /// <summary>
    /// Maintains a bounded, timestamped log buffer bound to a WPF console TextBox.
    /// </summary>
    public sealed class ConsoleLogHelper
    {
        #region Constants & Fields

        private const int DefaultMaxLines = 250;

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
        /// Appends a timestamped line, evicting the oldest line once the buffer is full.
        /// </summary>
        public void Append(string message)
        {
            if (_console == null)
                return;

            try
            {
                if (_buffer.Count >= _maxLines)
                    _buffer.Dequeue();

                _buffer.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
                _console.Text = string.Join(Environment.NewLine, _buffer) + Environment.NewLine;
                _console.ScrollToEnd();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ConsoleLogHelper.Append failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Clears both the internal ring buffer and the bound TextBox.
        /// </summary>
        public void Clear()
        {
            _buffer.Clear();
            _console?.Clear();
        }

        #endregion
    }
}