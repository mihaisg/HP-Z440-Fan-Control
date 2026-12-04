using System;
using System.Collections.Generic;

namespace HP_Z440_FanControl.Services
{
    #region History Sample DTO

    /// <summary>
    /// Telemetry, tachometer RPM, and duty-cycle sample recorded on each poll cycle for the live history graph.
    /// Treated as a read-only snapshot once enqueued into <see cref="CurveHistoryBuffer"/>.
    /// </summary>
    public sealed class CurveHistorySample
    {
        /// <summary>UTC timestamp when the hardware telemetry sample was captured.</summary>
        public DateTime TimestampUtc { get; set; }

        /// <summary>CPU package/core sensor temperature in degrees Celsius (°C).</summary>
        public int CpuTempC { get; set; }

        /// <summary>Effective CPU fan duty percentage (%), or null if undetected.</summary>
        public int? CpuDutyPercent { get; set; }

        /// <summary>Effective Rear exhaust fan duty percentage (%), or null if undetected.</summary>
        public int? RearDutyPercent { get; set; }

        /// <summary>Effective Front PCIe fan duty percentage (%), or null if undetected.</summary>
        public int? FrontDutyPercent { get; set; }

        /// <summary>Effective shared Memory fan duty percentage (%), or null if undetected.</summary>
        public int? MemDutyPercent { get; set; }

        /// <summary>Measured CPU cooler tachometer speed (RPM), or null if undetected.</summary>
        public int? RpmCpu { get; set; }

        /// <summary>Measured Rear exhaust tachometer speed (RPM), or null if undetected.</summary>
        public int? RpmRear { get; set; }

        /// <summary>Measured Front PCIe tachometer speed (RPM), or null if undetected.</summary>
        public int? RpmFront { get; set; }

        /// <summary>Measured Memory Fan 1 tachometer speed (RPM), or null if undetected.</summary>
        public int? RpmMem1 { get; set; }

        /// <summary>Measured Memory Fan 2 tachometer speed (RPM), or null if undetected.</summary>
        public int? RpmMem2 { get; set; }
    }

    #endregion

    #region Circular History Buffer

    /// <summary>
    /// Thread-safe bounded circular history buffer for live temperature and per-channel fan RPM/duty plotting.
    /// </summary>
    public sealed class CurveHistoryBuffer
    {
        #region Constants

        /// <summary>Default sample retention capacity (600 samples at 1-second intervals = 10 minutes).</summary>
        public const int DefaultCapacity = 600;

        /// <summary>Minimum allowed sample retention capacity.</summary>
        public const int MinCapacity = 10;

        #endregion

        #region Fields

        private readonly object _sync = new object();
        private readonly Queue<CurveHistorySample> _samples;
        private readonly int _capacity;

        #endregion

        #region Constructor

        /// <summary>
        /// Initializes a bounded circular sample buffer with the specified maximum sample capacity.
        /// </summary>
        /// <param name="capacity">Maximum number of samples retained (must be at least <see cref="MinCapacity"/>).</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="capacity"/> is less than <see cref="MinCapacity"/>.</exception>
        public CurveHistoryBuffer(int capacity = DefaultCapacity)
        {
            if (capacity < MinCapacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(capacity),
                    capacity,
                    $"History buffer capacity must be at least {MinCapacity} samples.");
            }

            _capacity = capacity;
            _samples = new Queue<CurveHistorySample>(_capacity);
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Appends a new telemetry sample to the buffer, evicting the oldest sample once capacity is reached.
        /// </summary>
        public void Record(CurveHistorySample sample)
        {
            if (sample == null)
                return;

            if (sample.TimestampUtc == default)
                sample.TimestampUtc = DateTime.UtcNow;

            lock (_sync)
            {
                if (_samples.Count == _capacity)
                    _samples.Dequeue();

                _samples.Enqueue(sample);
            }
        }

        /// <summary>
        /// Returns a thread-safe point-in-time array copy of all buffered samples in chronological order.
        /// </summary>
        public IReadOnlyList<CurveHistorySample> GetSnapshot()
        {
            lock (_sync)
            {
                return _samples.ToArray();
            }
        }

        /// <summary>
        /// Removes all buffered samples from the history queue.
        /// </summary>
        public void Clear()
        {
            lock (_sync)
            {
                _samples.Clear();
            }
        }

        #endregion
    }

    #endregion
}