using Inferno.Api.Interfaces;
using Inferno.Common.Interfaces;
using Inferno.Common.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Inferno.Api.Services
{
    public class DisplayUpdater : IDisposable
    {
        static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);
        static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);
        static readonly TimeSpan ErrorLogInterval = TimeSpan.FromMinutes(1);

        ISmoker _smoker;
        IDisplay _display;
        readonly ILogger<DisplayUpdater> _logger;
        readonly TimeProvider _timeProvider;

        bool _heartbeatFlag;

        Task _updateDisplayLoop;
        readonly CancellationTokenSource _stopCts = new();
        long? _lastErrorLog;
        int _suppressedErrors;

        public DisplayUpdater(ISmoker smoker, IDisplay display, ILogger<DisplayUpdater>? logger = null,
            TimeProvider? timeProvider = null, bool autoStart = true)
        {
            _smoker = smoker;
            _display = display;
            _logger = logger ?? NullLogger<DisplayUpdater>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _heartbeatFlag = false;
            // Task.Run: the constructor runs inside the Smoker's, and an LCD that
            // throws on the first write must not be able to hold that up (INF-8).
            _updateDisplayLoop = autoStart ? Task.Run(UpdateDisplayLoop) : Task.CompletedTask;
        }

        private async Task UpdateDisplayLoop()
        {
            _logger.LogDebug("Starting display loop.");
            while (!_stopCts.IsCancellationRequested)
            {
                TimeSpan delay = RefreshInterval;
                try
                {
                    Render();
                }
                catch (Exception ex)
                {
                    // The Display already drops a dead LCD and retries it on its own
                    // timer. Anything that still gets here is logged at most once a
                    // minute, and the loop backs off instead of spinning (INF-8).
                    LogRenderError(ex);
                    delay = ErrorBackoff;
                }

                try
                {
                    await Task.Delay(delay, _timeProvider, _stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        void LogRenderError(Exception ex)
        {
            long now = _timeProvider.GetTimestamp();
            if (_lastErrorLog is null || _timeProvider.GetElapsedTime(_lastErrorLog.Value) >= ErrorLogInterval)
            {
                _logger.LogError(ex, "Display update failed ({Suppressed} more since the last log).", _suppressedErrors);
                _lastErrorLog = now;
                _suppressedErrors = 0;
            }
            else
            {
                _suppressedErrors++;
            }
        }

        internal void Render()
        {
            var now = _timeProvider.GetLocalNow();
            switch (_smoker.Mode)
            {
                case SmokerMode.Ready:
                    _display.DisplayText(now.DateTime.ToShortDateString().PadLeft(20),
                        now.DateTime.ToShortTimeString().PadLeft(20),
                        new string('-', 20),
                        "Ready");
                    break;

                case SmokerMode.Shutdown:
                    _display.DisplayInfo(_smoker.Temps, "Shutting Down", HardwareStatus());
                    break;

                case SmokerMode.Smoke:
                    _display.DisplayInfo(_smoker.Temps, $"{_smoker.Mode}", HardwareStatus());
                    break;

                case SmokerMode.Error:
                    // Say why: "Err Over temp". Fits the 20-char status line next to
                    // the hardware flags.
                    _display.DisplayInfo(_smoker.Temps, $"Err {_smoker.Fault.ShortLabel()}", HardwareStatus());
                    break;

                case SmokerMode.Sear:
                    _display.DisplayInfo(_smoker.Temps, $"{_smoker.Mode}", HardwareStatus());
                    break;

                case SmokerMode.Hold:
                default:
                    _display.DisplayInfo(_smoker.Temps, $"{_smoker.Mode} {_smoker.SetPoint}*F", HardwareStatus());
                    break;
            }

            _heartbeatFlag = !_heartbeatFlag;
        }

        public void Dispose()
        {
            _stopCts.Cancel();
        }

        private string HardwareStatus()
        {
            var status = _smoker.Status;
            string fire = " ";
            if (status.IgniterOn)
            {
                fire = "I";
            }
            else if (!status.FireHealthy)
            {
                fire = "F";
            }
            string auger = (status.AugerOn) ? "A" : " ";
            string heartbeat = (_heartbeatFlag) ? "*" : " ";
            return $"{fire}{auger}{heartbeat}";
        }
    }
}
