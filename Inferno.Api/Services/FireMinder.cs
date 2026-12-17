using Inferno.Api.Interfaces;
using Inferno.Common.Extensions;
using Inferno.Common.Interfaces;
using Inferno.Common.Models;
using Inferno.Common.Tuning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Inferno.Api.Services
{
    /// <summary>
    /// Watches the fire once a second and trips the smoker to Error when something
    /// is unsafe: an igniter that won't light it, a fire that went out, too many
    /// relights, a dead, stuck or implausible grill sensor, or a grill that's too hot.
    /// It also runs the relight (recovery) logic for a fire that's struggling.
    /// </summary>
    public class FireMinder : IDisposable
    {
        ISmoker _smoker;
        IRelayDevice _igniter;
        readonly IRelayDevice? _auger;
        // Monotonic clock: durations are measured with GetTimestamp/GetElapsedTime so
        // an NTP step (the Pi has no RTC) can't spuriously trip or hang a timeout.
        TimeProvider _timeProvider;
        readonly ILogger<FireMinder> _logger;
        // Raw grill temperature: NaN means no valid reading. Kept separate from the
        // API's Temps (which use -1 for "missing") so a real sub-zero reading isn't
        // mistaken for a dead sensor.
        readonly Func<double> _readGrill;
        readonly Func<TimeSpan> _grillUnchangedFor;
        // Shared with the Smoker so a mode change from the API and a fault from this
        // loop can't interleave (INF-19). Monitor locks are reentrant, so Tick can
        // call back into the Smoker while holding it.
        readonly object _sync;
        LidMonitor _lidMonitor;
        Task _fireMinderLoop;
        readonly CancellationTokenSource _stopCts = new();
        int _invalidGrillTicks;
        long _igniterOnTimestamp;      // reset on progress: the no-progress clock
        long _igniterAttemptTimestamp; // never reset on progress: the hard cap
        bool _fireCheck;
        long _fireCheckTimestamp;
        long _recoveryStartTimestamp;
        double _recoveryStartTemp;
        long? _belowCheckSince;
        double _recoveryHigh;
        double _ignitionHigh;
        double _ignitionStartTemp;
        double _climbHigh;             // highest grill temp since the fire caught, until established
        double? _climbRecoveryTarget;  // set while relighting a fire that died on the way up
        bool _fireStarted;
        int _ignitionTemp;
        int _reignitions;
        long? _cookingSince;
        int _absoluteOverTempTicks;
        long? _overSetPointSince;
        int? _lastOverSetPointLimit;
        long? _limitDroppedAt;
        readonly Queue<(long Timestamp, bool AugerOn, double Grill)> _runawayWindow = new();
        /// <summary>
        /// Grill temperature at which the fire was first declared started, captured
        /// once on the initial ignition. Unlike <see cref="_ignitionTemp"/> — which the
        /// recovery path raises to the fire-check temp when relighting a struggling
        /// fire — this stays anchored to where the fire actually caught. That lets Sear
        /// gate its full-feed transition on a margin above the catch temp instead of a
        /// fixed absolute temperature that a cold or windy firepot may never reach.
        /// </summary>
        int _initialIgnitionTemp;
        bool _initialIgnition;

        public bool IsFireHealthy => !_fireCheck;
        public bool IsFireStarted => _fireStarted;
        /// <summary>
        /// True during the first light once the grill has climbed enough to prove there's
        /// a fire, and is still climbing. The igniter is still on, so the Smoker can feed
        /// more than the gentle starting rate. Goes false if the climb stalls, so a weak
        /// fire isn't buried.
        /// </summary>
        public bool IsFireBuilding
        {
            get
            {
                lock (_sync)
                {
                    return !_fireStarted &&
                        _igniter.IsOn &&
                        _ignitionHigh - _ignitionStartTemp >= SmokerTuning.FireBuildingRiseF &&
                        _timeProvider.GetElapsedTime(_igniterOnTimestamp) <= SmokerTuning.FireBuildingStall;
                }
            }
        }
        /// <summary>
        /// Grill temp (F) at which the fire was first declared started. Anchored to the
        /// initial catch — never raised by recovery relights — so callers can derive a
        /// relative establish threshold from it.
        /// </summary>
        public int InitialIgnitionTemp => _initialIgnitionTemp;
        public bool IsReigniting => _fireCheck && _igniter.IsOn;
        // Recovery dominates: never report a lid-open while we're actively recovering,
        // so the Smoker stays on the aggressive RecoveryFeed instead of the floor.
        public bool IsLidOpen => _lidMonitor.IsLidOpen && !_fireCheck;
        /// <summary>Relights so far this cook.</summary>
        public int Reignitions => _reignitions;

        public FireMinder(ISmoker smoker,
                          IRelayDevice igniter,
                          TimeProvider? timeProvider = null,
                          bool autoStart = true,
                          ILogger<FireMinder>? logger = null,
                          IRelayDevice? auger = null,
                          Func<double>? readGrill = null,
                          Func<TimeSpan>? grillUnchangedFor = null,
                          object? syncRoot = null)
        {
            _smoker = smoker;
            _igniter = igniter;
            _auger = auger;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _logger = logger ?? NullLogger<FireMinder>.Instance;
            _readGrill = readGrill ?? ReadGrillFromTemps;
            _grillUnchangedFor = grillUnchangedFor ?? (() => TimeSpan.Zero);
            _sync = syncRoot ?? new object();
            _lidMonitor = new LidMonitor();
            ResetFireStatus();
            // Tests drive Tick() directly with a controllable clock; skip the live loop.
            _fireMinderLoop = autoStart ? Task.Run(FireMinderLoop) : Task.CompletedTask;
        }

        // Without a raw reader, fall back to the API's Temps, where -1 means "missing".
        double ReadGrillFromTemps()
        {
            double t = _smoker.Temps.GrillTemp;
            return t == -1 ? double.NaN : t;
        }

        public void ResetFireStatus()
        {
            lock (_sync)
            {
                _logger.LogDebug("Resetting fire status.");
                _fireStarted = false;
                _fireCheck = false;
                _initialIgnition = true;
                _ignitionTemp = SmokerTuning.HotGrillTemp;
                // Conservative default so Sear's relative establish gate stays high until
                // the fire actually catches (and overwrites this with the real catch temp).
                _initialIgnitionTemp = SmokerTuning.HotGrillTemp;
                _belowCheckSince = null;
                _recoveryHigh = 0;
                _ignitionHigh = 0;
                _ignitionStartTemp = 0;
                _climbHigh = 0;
                _climbRecoveryTarget = null;
                _invalidGrillTicks = 0;
                _reignitions = 0;
                _cookingSince = null;
                _absoluteOverTempTicks = 0;
                _overSetPointSince = null;
                _limitDroppedAt = null;
                _runawayWindow.Clear();
                _lidMonitor.Reset();
            }
        }

        public int GetFireCheckTemp()
        {
            if(_smoker.Mode == SmokerMode.Smoke)
            {
                return SmokerTuning.SmokeFireCheckTemp;
            }
            else
            {
                // Fire-check temp is a fixed fraction of the setpoint: a 30F margin at
                // the 180F floor (150F), scaling proportionally with setpoint. The math
                // is deliberately floating-point — the old integer `SetPoint / 180`
                // collapsed to a step function, putting a ~30F cliff in the threshold
                // at setpoint 360.
                return (int)(_smoker.SetPoint * (150.0 / 180.0));
            }
        }

        private async Task FireMinderLoop()
        {
            _logger.LogDebug("Starting Fire Minder loop.");
            while (!_stopCts.IsCancellationRequested)
            {
                try
                {
                    Tick();
                    await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, _stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fire Minder loop exception.");
                    // Back off after a fault so a persistent throw can't hot-spin.
                    try { await Task.Delay(TimeSpan.FromSeconds(1), _timeProvider, _stopCts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        public void Dispose()
        {
            _stopCts.Cancel();
        }

        void Fault(FaultReason reason, string message, params object?[] args)
        {
            _logger.LogError("Fire fault ({Reason}): " + message, [reason, .. args]);
            _igniter.Off();
            _smoker.SetError(reason);
        }

        void IgniterOn()
        {
            _igniter.On();
            long now = _timeProvider.GetTimestamp();
            _igniterOnTimestamp = now;
            _igniterAttemptTimestamp = now;
        }

        /// <summary>
        /// Longest this igniter attempt may run. A first light on a cold day gets extra
        /// time, as long as the grill has kept climbing; relights never do.
        /// </summary>
        TimeSpan IgniterCap(double currentGrill)
        {
            double degreesCold = SmokerTuning.ColdStartTemp - _ignitionStartTemp;
            if (_fireStarted || degreesCold <= 0)
            {
                return SmokerTuning.IgniterMaxOnTime;
            }

            double minutes = _timeProvider.GetElapsedTime(_igniterAttemptTimestamp).TotalMinutes;
            if (currentGrill - _ignitionStartTemp < minutes * SmokerTuning.ColdStartMinClimbFPerMinute)
            {
                return SmokerTuning.IgniterMaxOnTime;
            }

            TimeSpan extra = degreesCold * SmokerTuning.ColdStartExtraPerDegree;
            if (extra > SmokerTuning.ColdStartExtraMax) extra = SmokerTuning.ColdStartExtraMax;
            return SmokerTuning.IgniterMaxOnTime + extra;
        }

        /// <summary>
        /// One iteration of the fire-health state machine. Extracted from the loop so
        /// it can be driven deterministically in tests with an injected clock.
        /// </summary>
        internal void Tick()
        {
            lock (_sync)
            {
                TickLocked();
            }
        }

        void TickLocked()
        {
            double currentGrill = _readGrill();
            bool cooking = _smoker.Mode.IsCookingMode();
            long now = _timeProvider.GetTimestamp();

            if (!cooking)
            {
                // Nothing to mind outside a cook. Clear the per-cook watchdogs so the
                // next cook starts them fresh, and drop any fire-health alarm: once the
                // cook is over (Shutdown, Error, Ready) there's no fire to recover, so
                // "Fire Problem" shouldn't stay on until the next cook starts (#9).
                _fireCheck = false;
                _belowCheckSince = null;
                _lidMonitor.Reset();
                _invalidGrillTicks = 0;
                _cookingSince = null;
                _absoluteOverTempTicks = 0;
                _overSetPointSince = null;
                _limitDroppedAt = null;
                _runawayWindow.Clear();
                return;
            }

            _cookingSince ??= now;

            // Sensor-fault fail-safe: a sustained invalid grill reading during a cook
            // means we're managing fire blind. Never drive ignition or the aggressive
            // recovery feed off a garbage temperature — fail safe to Error, where the
            // Smoker cuts fuel and igniter and runs the blower to clear the firepot.
            if (double.IsNaN(currentGrill))
            {
                if (++_invalidGrillTicks >= SmokerTuning.SensorFaultTicks)
                {
                    Fault(FaultReason.GrillSensorFault, "{Ticks} consecutive invalid grill readings during cook.", _invalidGrillTicks);
                }
                return;
            }
            _invalidGrillTicks = 0;

            // A grill reading whose raw ADC code hasn't moved in minutes while there's
            // supposed to be a fire is a latched ADC or a stuck sensor (INF-20). Only
            // count time spent cooking: an idle grill can sit on one code for hours.
            TimeSpan cookingFor = _timeProvider.GetElapsedTime(_cookingSince.Value);
            TimeSpan unchanged = _grillUnchangedFor();
            if (unchanged > cookingFor) unchanged = cookingFor;
            if (unchanged >= SmokerTuning.StuckSensorDuration)
            {
                Fault(FaultReason.GrillSensorStuck, "grill reading hasn't changed in {Minutes:F0} minutes of cooking.", unchanged.TotalMinutes);
                return;
            }

            if (CheckOverTemperature(currentGrill, now))
            {
                return;
            }

            // Feed the lid detector during cooking.
            _lidMonitor.Update(currentGrill);

            if (currentGrill < _ignitionTemp && !_fireStarted)
            {
                if (!_igniter.IsOn)
                {
                    // The fire is not started, turn on the igniter
                    IgniterOn();
                    _ignitionTemp = Math.Max(_ignitionTemp, Convert.ToInt32(currentGrill) + 10);
                    _ignitionHigh = currentGrill;
                    _ignitionStartTemp = currentGrill;
                }
                else if (currentGrill > _ignitionHigh + SmokerTuning.ProgressStepF)
                {
                    // The grill is climbing toward ignition — the fire is catching,
                    // even if slowly. Reset the no-progress clock so a cold or slow
                    // start isn't killed by it. The hard cap on the attempt still
                    // applies, so a slow creep can't keep the igniter on for hours.
                    _ignitionHigh = currentGrill;
                    _igniterOnTimestamp = now;
                }
            }

            if (currentGrill > GetFireCheckTemp() &&
                _fireStarted &&
                _initialIgnition)
            {
                // The fire has been lit at least once.
                _initialIgnition = false;
            }

            if (_igniter.IsOn)
            {
                if (_timeProvider.GetElapsedTime(_igniterOnTimestamp) > SmokerTuning.IgniterNoProgressTimeout)
                {
                    Fault(FaultReason.IgniterTimeout, "igniter on {Timeout} with no progress.", SmokerTuning.IgniterNoProgressTimeout);
                    return;
                }
                TimeSpan igniterCap = IgniterCap(currentGrill);
                if (_timeProvider.GetElapsedTime(_igniterAttemptTimestamp) > igniterCap)
                {
                    Fault(FaultReason.IgniterTimeout, "igniter on longer than the {Cap} cap.", igniterCap);
                    return;
                }
            }

            if (currentGrill >= _ignitionTemp)
            {
                // The fire has started, make sure the igniter is off
                if (!_fireStarted)
                {
                    // Capture where the fire caught, once. Recovery may later raise
                    // _ignitionTemp, but this anchor must stay at the initial catch.
                    _initialIgnitionTemp = _ignitionTemp;
                }
                _fireStarted = true;
                _igniter.Off();
            }

            bool established = _fireStarted && !_initialIgnition;
            double checkTemp = GetFireCheckTemp();

            if (_fireStarted && !established)
            {
                // The fire has caught but the grill hasn't reached the normal check temp
                // yet, so judge it against its own high point instead. Without this a
                // fire that died on the way up would be fed flat out with no igniter.
                if (!_fireCheck)
                {
                    _climbHigh = Math.Max(_climbHigh, currentGrill);
                }
                checkTemp = Math.Min(checkTemp, _climbHigh - SmokerTuning.ClimbFadeF);
            }

            if (_fireCheck && _climbRecoveryTarget is double target)
            {
                // Relit on the way up: healthy again once it's back where it was, not
                // at the setpoint's check temp, which can be far above.
                checkTemp = Math.Min(GetFireCheckTemp(), target);
            }

            if (!_fireStarted)
            {
                // Still lighting; the igniter timeouts above cover this.
            }
            else if (_fireCheck)
            {
                // Already in recovery: the igniter is lit and the Smoker is
                // running an aggressive recovery feed.
                if (currentGrill >= checkTemp)
                {
                    // The fire is healthy again.
                    _igniter.Off();
                    _fireCheck = false;
                    _climbRecoveryTarget = null;
                    _belowCheckSince = null;
                }
                else
                {
                    if (currentGrill > _recoveryHigh + SmokerTuning.ProgressStepF)
                    {
                        // The fire is climbing — recovery is working. Restart the
                        // no-progress clocks so a slow-but-steady recovery isn't
                        // killed by a fixed deadline.
                        _recoveryHigh = currentGrill;
                        _fireCheckTimestamp = now;
                        _igniterOnTimestamp = now;
                    }

                    TimeSpan inRecovery = _timeProvider.GetElapsedTime(_recoveryStartTimestamp);
                    double climbPerMinute = (currentGrill - _recoveryStartTemp) / Math.Max(inRecovery.TotalMinutes, 1e-9);
                    if (_timeProvider.GetElapsedTime(_fireCheckTimestamp) > SmokerTuning.FireNoProgressTimeout)
                    {
                        // No upward progress for the whole timeout — the fire is out.
                        Fault(FaultReason.FireOut, "no recovery progress in {Timeout}.", SmokerTuning.FireNoProgressTimeout);
                        return;
                    }
                    if (inRecovery >= SmokerTuning.RecoveryClimbGrace &&
                        climbPerMinute < SmokerTuning.RecoveryMinClimbFPerMinute)
                    {
                        // The recovery feed is ~75% duty. Pouring that into a pot
                        // that's barely warming just piles up pellets: call it out.
                        Fault(FaultReason.FireOut, "recovery climbing only {Rate:F1}F/min after {Minutes:F0} minutes.", climbPerMinute, inRecovery.TotalMinutes);
                        return;
                    }
                }
            }
            else if (_lidMonitor.IsLidOpen)
            {
                // A catastrophic drop means the lid is open — cold air, not a dying
                // fire. Don't start recovery; reset the debounce so a real decline
                // after the lid closes still has to prove itself.
                _belowCheckSince = null;
            }
            else if (currentGrill < checkTemp)
            {
                // The fire might be going out. Require it to stay low for the
                // debounce window before declaring it unhealthy.
                _belowCheckSince ??= now;

                if (_timeProvider.GetElapsedTime(_belowCheckSince.Value) >= SmokerTuning.FireCheckDebounce)
                {
                    if (_reignitions >= SmokerTuning.MaxReignitionsPerCook)
                    {
                        Fault(FaultReason.ReignitionLimit, "fire faltered again after {Count} relights.", _reignitions);
                        return;
                    }

                    // Sustained decline — declare unhealthy and light the igniter
                    // immediately so the recovery feed has an ignition source.
                    _reignitions++;
                    _fireCheck = true;
                    _fireCheckTimestamp = now;
                    _recoveryStartTimestamp = now;
                    _recoveryStartTemp = currentGrill;
                    _recoveryHigh = currentGrill;
                    _runawayWindow.Clear();
                    _climbRecoveryTarget = established ? null : _climbHigh;
                    if (!_igniter.IsOn)
                    {
                        IgniterOn();
                        double relitAt = established ? checkTemp : Math.Min(GetFireCheckTemp(), _climbHigh);
                        _ignitionTemp = Math.Max(SmokerTuning.HotGrillTemp, (int)Math.Ceiling(relitAt));
                    }
                    _logger.LogWarning("Fire faltering at {Grill}F (check {Check}F); relight {Count} of {Max}.",
                        currentGrill, checkTemp, _reignitions, SmokerTuning.MaxReignitionsPerCook);
                }
            }
            else
            {
                // Healthy: at or above the check temp.
                _belowCheckSince = null;
            }

            CheckRunaway(currentGrill, now);
        }

        /// <summary>
        /// Too hot is an Error in every cooking mode (INF-2): instantly past an
        /// absolute limit, or after a few minutes well above the setpoint. Error
        /// cuts the auger, so this starves a runaway fire.
        /// </summary>
        bool CheckOverTemperature(double grill, long now)
        {
            if (grill > SmokerTuning.AbsoluteMaxGrillTemp)
            {
                if (++_absoluteOverTempTicks >= SmokerTuning.AbsoluteOverTempTicks)
                {
                    Fault(FaultReason.OverTemperature, "grill {Grill}F is past the {Limit}F limit.", grill, SmokerTuning.AbsoluteMaxGrillTemp);
                    return true;
                }
            }
            else
            {
                _absoluteOverTempTicks = 0;
            }

            int limit = OverSetPointLimit(_smoker.SetPoint);
            if (_lastOverSetPointLimit is { } previous && limit < previous)
            {
                // The setpoint just came down under a hot grill (Sear -> Hold 225).
                // Being over the new limit is expected until it cools.
                _limitDroppedAt = now;
            }
            _lastOverSetPointLimit = limit;

            if (grill <= limit)
            {
                _limitDroppedAt = null;
                _overSetPointSince = null;
            }
            else if (_limitDroppedAt is { } dropped &&
                     _timeProvider.GetElapsedTime(dropped) < SmokerTuning.OverSetPointCooldownGrace)
            {
                _overSetPointSince = null;
            }
            else
            {
                _overSetPointSince ??= now;
                if (_timeProvider.GetElapsedTime(_overSetPointSince.Value) >= SmokerTuning.OverSetPointDuration)
                {
                    Fault(FaultReason.OverTemperature, "grill above {Limit}F for {Minutes:F0} minutes (setpoint {SetPoint}F).",
                        limit, SmokerTuning.OverSetPointDuration.TotalMinutes, _smoker.SetPoint);
                    return true;
                }
            }
            return false;
        }

        internal static int OverSetPointLimit(int setPoint) =>
            Math.Max(setPoint + SmokerTuning.OverSetPointMargin, SmokerTuning.OverSetPointFloor);

        /// <summary>
        /// Plausibility check (INF-2): in Hold, a fire that has caught and had the
        /// auger running nearly flat out for a long stretch must be getting hotter.
        /// If it isn't, either the sensor reads cold while the fire is hot (grease on
        /// the probe) or the firepot is choking on pellets. Both mean stop feeding.
        /// Sear and Hold at the max setpoint feed continuously by design, so they're
        /// exempt; so are recovery and lid-open, which have their own feeds.
        /// </summary>
        void CheckRunaway(double grill, long now)
        {
            if (_auger is null ||
                !_fireStarted ||
                _fireCheck ||
                _lidMonitor.IsLidOpen ||
                _smoker.Mode != SmokerMode.Hold ||
                _smoker.SetPoint >= SmokerTuning.MaxSetPoint)
            {
                _runawayWindow.Clear();
                return;
            }

            _runawayWindow.Enqueue((now, _auger.IsOn, grill));
            long windowTicks = (long)(SmokerTuning.RunawayWindow.TotalSeconds * _timeProvider.TimestampFrequency);
            while (_runawayWindow.Count > 0 && now - _runawayWindow.Peek().Timestamp > windowTicks)
            {
                _runawayWindow.Dequeue();
            }

            var first = _runawayWindow.Peek();
            // Not enough history yet: wait for (nearly) a full window.
            if (_timeProvider.GetElapsedTime(first.Timestamp) < SmokerTuning.RunawayWindow - TimeSpan.FromSeconds(2))
            {
                return;
            }

            int on = 0;
            double low = double.MaxValue;
            foreach (var s in _runawayWindow)
            {
                if (s.AugerOn) on++;
                if (s.Grill < low) low = s.Grill;
            }
            double duty = (double)on / _runawayWindow.Count;
            // Rise from the window's low point, so a dip-then-climb counts as climbing.
            double rise = grill - low;
            if (duty >= SmokerTuning.RunawayDutyThreshold && rise < SmokerTuning.RunawayMinRiseF)
            {
                Fault(FaultReason.Runaway, "auger ran {Duty:P0} of the last {Minutes:F0} minutes and the grill rose only {Rise:F0}F.",
                    duty, SmokerTuning.RunawayWindow.TotalMinutes, rise);
                _runawayWindow.Clear();
            }
        }
    }
}
