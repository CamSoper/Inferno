using System.Device.Spi;
using Inferno.Api.Interfaces;
using Iot.Device.Adc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Inferno.Api.Devices
{
    /// <summary>
    /// Reads the grill and probe RTDs through the MCP3008 ADC and keeps a one-second
    /// rolling average of each. A channel reads NaN whenever it can't be trusted:
    /// unplugged, a dead ADC, or a connection that drops out more than it works.
    /// </summary>
    public class RtdArray : IRtdArray, IDisposable
    {
        /// <summary>Time between ADC reads. 40 reads = the same ~1 s average as before at a fraction of the CPU (INF-24).</summary>
        internal static readonly TimeSpan ReadInterval = TimeSpan.FromMilliseconds(25);

        /// <summary>
        /// Consecutive ADC exceptions before both channels are cleared to NaN. Reads
        /// back off to 1 s while failing, so this is ~3 s of a dead ADC (INF-3).
        /// </summary>
        internal const int AdcFailuresBeforeClear = 3;

        readonly Mcp3008 _adc;
        readonly RtdChannel _grill;
        readonly RtdChannel _probe;
        readonly TimeProvider _timeProvider;

        Task _adcReadTask;
        readonly CancellationTokenSource _stopCts = new();
        readonly ILogger<RtdArray> _logger;
        int _adcFailures;

        public RtdArray(SpiDevice spi, ILogger<RtdArray>? logger = null, TimeProvider? timeProvider = null, bool autoStart = true)
        {
            _adc = new Mcp3008(spi);
            _logger = logger ?? NullLogger<RtdArray>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _grill = new RtdChannel("Grill", _timeProvider, _logger);
            _probe = new RtdChannel("Probe", _timeProvider, _logger);

            _adcReadTask = autoStart ? Task.Run(ReadAdc) : Task.CompletedTask;
        }

        public double GrillTemp => _grill.Temperature;

        public double ProbeTemp => _probe.Temperature;

        public TimeSpan GrillUnchangedFor => _grill.UnchangedFor;

        internal RtdChannel Grill => _grill;
        internal RtdChannel Probe => _probe;

        private async Task ReadAdc()
        {
            while (!_stopCts.IsCancellationRequested)
            {
                TimeSpan delay = ReadOnce() ? ReadInterval : TimeSpan.FromSeconds(1);
                try { await Task.Delay(delay, _timeProvider, _stopCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>One read of both channels. Returns false if the ADC threw.</summary>
        internal bool ReadOnce()
        {
            int grillValue;
            int probeValue;
            try
            {
                grillValue = _adc.Read(0);
                probeValue = _adc.Read(1);
            }
            catch (Exception ex)
            {
                OnAdcFailure(ex);
                return false;
            }

            if (_adcFailures > 0)
            {
                _logger.LogWarning("ADC recovered after {Count} failed attempts.", _adcFailures);
                _adcFailures = 0;
            }

            _grill.Add(grillValue);
            _probe.Add(probeValue);
            return true;
        }

        void OnAdcFailure(Exception ex)
        {
            // A missing SPI device fails every read. Logging each one pegged the CPU
            // and journald, so: the first failure in full, then a line a minute.
            if (_adcFailures++ == 0)
            {
                _logger.LogError(ex, "ADC read failed.");
            }
            else if (_adcFailures % 60 == 0)
            {
                _logger.LogError("ADC still failing ({Count} attempts): {Message}", _adcFailures, ex.Message);
            }

            // A dead ADC used to leave the last good average in place forever, so a
            // frozen 225F kept Hold feeding and the sensor fail-safe never saw a
            // fault. Past a few failures, drop both readings to NaN (INF-3).
            if (_adcFailures == AdcFailuresBeforeClear)
            {
                _logger.LogError("ADC failed {Count} times in a row; grill and probe readings cleared.", _adcFailures);
            }
            if (_adcFailures >= AdcFailuresBeforeClear)
            {
                _grill.Clear();
                _probe.Clear();
            }
        }

        internal static double CalculateResistanceFromAdc(double adcValue)
        {
            // A 10-bit ADC code N means N/1024 of Vref (the MCP3008 datasheet's
            // transfer function), not N/1023: the old divisor read ~1.3 F low at 400 F (INF-30).
            double rtdV = (adcValue / 1024) * 3.3;
            return ((3.3 * 1000) - (rtdV * 1000)) / rtdV;
        }

        internal static double RtdTempFahrenheitFromResistance(double Resistance)
        {
            double A = 3.90830e-3; // Coefficient A
            double B = -5.775e-7; // Coefficient B
            double ReferenceResistor = 1000;

            double TempCelsius = (-A + Math.Sqrt(A * A - 4 * B * (1 - Resistance / ReferenceResistor))) / (2 * B);
            return TempCelsius * 9 / 5 + 32;
        }


        private bool disposedValue;

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    _stopCts.Cancel();
                    _adc.Dispose();
                }
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// One RTD input: a rolling average of the last <see cref="WindowSize"/> valid
    /// readings (a ring buffer with a running sum, so nothing allocates per read),
    /// plus the checks that decide when the reading can't be trusted.
    /// </summary>
    internal sealed class RtdChannel
    {
        /// <summary>Readings averaged: ~1 s at the 25 ms read interval.</summary>
        internal const int WindowSize = 40;

        // Physically reasonable temperature range for a pellet grill.
        // Below -20F the sensor or wiring is likely failed/shorted.
        // Above 1000F something is very wrong (firepot max is ~600F).
        internal const double MinValidTempF = -20;
        internal const double MaxValidTempF = 1000;

        /// <summary>
        /// A brief burst of out-of-range readings is noise. A sustained run (~2 s)
        /// means the sensor is disconnected: clear the average so it reads NaN.
        /// </summary>
        internal const int MaxConsecutiveInvalidReadings = 80;

        /// <summary>
        /// Flapping (INF-20): reads are judged in blocks of this many (~10 s). A block
        /// where more than half were invalid marks the channel degraded: it reads NaN
        /// until a block comes back at least half valid.
        /// </summary>
        internal const int FlapBlockSize = 400;

        readonly string _name;
        readonly TimeProvider _timeProvider;
        readonly ILogger _logger;
        readonly object _lock = new();

        readonly double[] _ring = new double[WindowSize];
        int _count;
        int _next;
        double _sum;

        int _consecutiveInvalid;
        int _blockReads;
        int _blockInvalid;
        bool _flapping;

        int? _lastRawCode;
        long _lastChangeTimestamp;

        public RtdChannel(string name, TimeProvider timeProvider, ILogger logger)
        {
            _name = name;
            _timeProvider = timeProvider;
            _logger = logger;
            _lastChangeTimestamp = _timeProvider.GetTimestamp();
        }

        /// <summary>Average temperature in F (rounded), or NaN when there's nothing trustworthy.</summary>
        public double Temperature
        {
            get
            {
                lock (_lock)
                {
                    if (_count == 0 || _flapping) return double.NaN;
                    return Math.Round(RtdArray.RtdTempFahrenheitFromResistance(_sum / _count), 0);
                }
            }
        }

        /// <summary>How long the raw ADC code has been exactly the same.</summary>
        public TimeSpan UnchangedFor
        {
            get
            {
                lock (_lock)
                {
                    return _timeProvider.GetElapsedTime(_lastChangeTimestamp);
                }
            }
        }

        public bool IsFlapping { get { lock (_lock) return _flapping; } }

        public int Count { get { lock (_lock) return _count; } }

        public void Clear()
        {
            lock (_lock)
            {
                ClearLocked();
            }
        }

        void ClearLocked()
        {
            _count = 0;
            _next = 0;
            _sum = 0;
        }

        public void Add(int adcValue)
        {
            lock (_lock)
            {
                if (_lastRawCode != adcValue)
                {
                    _lastRawCode = adcValue;
                    _lastChangeTimestamp = _timeProvider.GetTimestamp();
                }

                double resistance = RtdArray.CalculateResistanceFromAdc(adcValue);
                double tempF = RtdArray.RtdTempFahrenheitFromResistance(resistance);
                bool valid = !(double.IsNaN(tempF) || double.IsInfinity(tempF) ||
                               tempF < MinValidTempF || tempF > MaxValidTempF);

                TrackFlapping(valid);

                if (!valid)
                {
                    // A few bad readings in a row are noise. A sustained run means the
                    // sensor is gone — drain the stale samples so the temp reads NaN.
                    // Clear once, on the transition, not on every read after it.
                    if (_consecutiveInvalid < MaxConsecutiveInvalidReadings &&
                        ++_consecutiveInvalid == MaxConsecutiveInvalidReadings)
                    {
                        _logger.LogWarning("{Sensor} sensor: {Count} invalid readings in a row (last {Temp:F1}F, ADC {Adc}); reading cleared.",
                            _name, _consecutiveInvalid, tempF, adcValue);
                        ClearLocked();
                    }
                    return;
                }

                _consecutiveInvalid = 0;

                if (_count == WindowSize)
                {
                    _sum -= _ring[_next];
                }
                else
                {
                    _count++;
                }
                _ring[_next] = resistance;
                _sum += resistance;
                _next = (_next + 1) % WindowSize;
            }
        }

        void TrackFlapping(bool valid)
        {
            _blockReads++;
            if (!valid) _blockInvalid++;
            if (_blockReads < FlapBlockSize) return;

            bool degraded = _blockInvalid * 2 > _blockReads;
            if (degraded != _flapping)
            {
                if (degraded)
                    _logger.LogWarning("{Sensor} sensor: {Invalid} of the last {Reads} readings were invalid; treating it as failed.", _name, _blockInvalid, _blockReads);
                else
                    _logger.LogWarning("{Sensor} sensor: readings steady again.", _name);
                _flapping = degraded;
                if (degraded) ClearLocked();
            }
            _blockReads = 0;
            _blockInvalid = 0;
        }
    }
}
