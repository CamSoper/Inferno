using Inferno.Api.Interfaces;
using Inferno.Common.Interfaces;
using Inferno.Common.Models;
using Inferno.Common.Tuning;
using Inferno.Api.Pid;
using Inferno.Common.Extensions;
using Microsoft.Extensions.Logging;

namespace Inferno.Api.Services
{
    /// <summary>
    /// The smoker's state machine. <see cref="ModeLoop"/> runs the current mode one
    /// step at a time (one auger cycle, or a one-second idle tick); <see cref="SetMode"/>
    /// changes the mode and interrupts the running step.
    ///
    /// Safety rules this class owns (see the Dec 2026 review, INF-1..29):
    /// - Only defined modes are accepted, and every step ends with the auger off
    ///   unless it's deliberately feeding.
    /// - Error is sticky: it clears only to Ready, and only once the grill is cool.
    /// - A hot grill keeps its blower: Shutdown runs until the grill cools, Ready is
    ///   refused while hot, and a restart on a hot grill starts in Shutdown.
    /// - Every cooking mode runs the same safety diversions first (lid open,
    ///   relighting, fire not started yet).
    /// </summary>
    public class Smoker : ISmoker, IDisposable
    {
        volatile SmokerMode _mode;
        volatile FaultReason _fault = FaultReason.None;
        IRelayDevice _auger;
        IRelayDevice _blower;
        IRelayDevice _igniter;
        IRtdArray _rtdArray;
        IDisplay _display;
        volatile PidState? _lastPid;
        readonly ILogger<Smoker> _logger;
        // Monotonic clock for durations (shutdown cooldown), plus wall time for the
        // status timestamps. Injected so a Pi's NTP step can't corrupt elapsed-time
        // measurements and so tests can drive time deterministically.
        readonly TimeProvider _timeProvider;

        // One lock for every mode change and every FireMinder decision, so a mode
        // set from the API can't overwrite a fault FireMinder is raising (INF-19).
        readonly object _stateLock = new();

        int _setPoint;
        /// <summary>
        /// Arbitrary factor to determine how much to run the auger each cycle in Smoke mode.
        /// Borrowed from Traeger's "P" setting. 0 is the most fuel, 5 the least.
        /// </summary>
        int _pValue;

        // Per-mode token: cancelled by SetMode to interrupt the running mode's delay.
        // Swapped under _ctsLock; ChangeMode cancels a copy of the reference outside it.
        CancellationTokenSource _cts = null!;
        readonly object _ctsLock = new();
        // Cancelled once, on Dispose, to stop every background loop for a clean shutdown.
        readonly CancellationTokenSource _lifetimeCts = new();
        SmokerPid _pid;
        DateTime _lastModeChange;
        // Monotonic timestamp of the last mode change, used for the shutdown-cooldown
        // duration so a wall-clock step can't cut the cooldown short or hang it.
        long _lastModeChangeTimestamp;

        // Until the first valid grill reading after start-up, we don't know whether
        // we came back from a crash or deploy on a lit firepot (INF-5).
        bool _startupCheckPending = true;
        readonly long _startedTimestamp;

        Task _modeLoopTask;
        Task _preheatLoopTask;
        DisplayUpdater _displayUpdater;
        FireMinder _fireMinder;
        PreheatMonitor _preheatMonitor;

        /// <param name="autoStart">
        /// False for tests: nothing runs in the background, and the test drives the
        /// state machine with <see cref="StepAsync"/> and <see cref="FireMinder"/>.Tick().
        /// </param>
        public Smoker(IRelayDevice auger,
                        IRelayDevice blower,
                        IRelayDevice igniter,
                        IRtdArray rtdArray,
                        IDisplay display,
                        ILoggerFactory loggerFactory,
                        TimeProvider? timeProvider = null,
                        bool autoStart = true)
        {
            _auger = auger;
            _blower = blower;
            _igniter = igniter;
            _rtdArray = rtdArray;
            _display = display;
            _logger = loggerFactory.CreateLogger<Smoker>();
            _timeProvider = timeProvider ?? TimeProvider.System;

            _mode = SmokerMode.Ready;
            _setPoint = SmokerTuning.MinSetPoint;
            _lastModeChange = _timeProvider.GetLocalNow().DateTime;
            _lastModeChangeTimestamp = _timeProvider.GetTimestamp();
            _startedTimestamp = _lastModeChangeTimestamp;
            PValue = SmokerTuning.DefaultPValue;

            // Until the startup check knows the grill is cold, run the blower: a
            // restart on a lit pot must not stop it (the real Blower also opens on).
            _blower.On();

            _pid = new SmokerPid(SmokerTuning.PidProportionalBand, SmokerTuning.PidIntegralTime, SmokerTuning.PidDerivativeTime,
                _timeProvider, loggerFactory.CreateLogger<SmokerPid>());

            _fireMinder = new FireMinder(this, _igniter, _timeProvider,
                autoStart: autoStart,
                logger: loggerFactory.CreateLogger<FireMinder>(),
                auger: _auger,
                readGrill: () => _rtdArray.GrillTemp,
                grillUnchangedFor: () => _rtdArray.GrillUnchangedFor,
                syncRoot: _stateLock);
            _preheatMonitor = new PreheatMonitor();
            _displayUpdater = new DisplayUpdater(this, _display, loggerFactory.CreateLogger<DisplayUpdater>(),
                _timeProvider, autoStart);

            lock (_ctsLock)
            {
                _cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            }

            // Task.Run so a constructor never runs loop code synchronously: the first
            // pass of a loop could otherwise block DI from ever finishing (INF-8).
            _modeLoopTask = autoStart ? Task.Run(ModeLoop) : Task.CompletedTask;
            _preheatLoopTask = autoStart ? Task.Run(PreheatLoop) : Task.CompletedTask;
        }

        internal FireMinder FireMinder => _fireMinder;

        /// <summary>True after Dispose if the blower was left running on a hot grill.</summary>
        public bool LeftBlowerRunning { get; private set; }

        public SmokerMode Mode => _mode;

        public FaultReason Fault => _fault;

        public int SetPoint
        {
            get
            {
                return _setPoint;
            }
            set
            {
                _setPoint = value.Clamp(SmokerTuning.MinSetPoint, SmokerTuning.MaxSetPoint);
            }
        }
        public int PValue
        {
            get => _pValue;
            set
            {
                _pValue = value.Clamp(SmokerTuning.MinPValue, SmokerTuning.MaxPValue);
            }
        }
        public Temps Temps => new Temps()
        {
            GrillTemp = Double.IsNaN(_rtdArray.GrillTemp) ? -1 : _rtdArray.GrillTemp,
            ProbeTemp = Double.IsNaN(_rtdArray.ProbeTemp) ? -1 : _rtdArray.ProbeTemp
        };

        public SmokerStatus Status
        {
            get
            {
                // Preheat sampling runs on its own fixed-cadence loop (PreheatLoop);
                // reading status no longer mutates it. This keeps the 60-sample window
                // a true ~60s and avoids a data race on the monitor's queue.
                return new SmokerStatus()
                {
                    AugerOn = _auger.IsOn,
                    BlowerOn = _blower.IsOn,
                    IgniterOn = _igniter.IsOn,
                    Temps = this.Temps,
                    FireHealthy = _fireMinder.IsFireHealthy,
                    Preheated = _preheatMonitor.IsPreheated,
                    Mode = this.Mode.ToString(),
                    SetPoint = _setPoint,
                    PValue = _pValue,
                    ModeTime = _lastModeChange,
                    CurrentTime = _timeProvider.GetLocalNow().DateTime,
                    Pid = _mode == SmokerMode.Hold ? _lastPid : null,
                    Fault = _fault.ToString(),
                };
            }
        }

        /// <summary>Selecting Error directly is an emergency stop, recorded as <see cref="FaultReason.Manual"/>.</summary>
        public bool SetMode(SmokerMode newMode) =>
            ChangeMode(newMode, newMode == SmokerMode.Error ? FaultReason.Manual : FaultReason.None);

        public bool SetError(FaultReason reason) =>
            ChangeMode(SmokerMode.Error, reason == FaultReason.None ? FaultReason.Manual : reason);

        bool ChangeMode(SmokerMode newMode, FaultReason reason)
        {
            bool changed;
            lock (_stateLock)
            {
                if (!TryChangeModeLocked(newMode, reason, out changed))
                {
                    return false;
                }
            }

            if (changed)
            {
                // Interrupt the running mode's in-flight delay. Cancel() can run the mode
                // loop's continuation inline on this thread, and that continuation takes
                // _stateLock and _ctsLock itself, so it must run with neither held here:
                // holding _ctsLock across it deadlocked against FireMinder (Tick holds
                // _stateLock and waits for _ctsLock via SetError). Grab the reference
                // under the lock, cancel outside it.
                CancellationTokenSource? cts;
                lock (_ctsLock)
                {
                    cts = _cts;
                }
                try
                {
                    if (cts != null && !cts.IsCancellationRequested)
                    {
                        cts.Cancel();
                    }
                }
                catch (ObjectDisposedException)
                {
                    // ModeLoop swapped in a fresh token between our read and Cancel();
                    // its next step reads the new _mode anyway.
                }
            }
            return true;
        }

        bool TryChangeModeLocked(SmokerMode newMode, FaultReason reason, out bool changed)
        {
            changed = false;
            SmokerMode currentMode = _mode;

            // Enum.Parse happily produces modes like (SmokerMode)99. No step handles
            // those, so they must never get in (INF-1).
            if (!Enum.IsDefined(newMode))
            {
                _logger.LogWarning("Rejected undefined mode {NewMode}.", (int)newMode);
                return false;
            }

            if (newMode == currentMode)
            {
                return true;
            }

            _logger.LogInformation("Mode change {CurrentMode} -> {NewMode}{Reason}.", currentMode, newMode,
                newMode == SmokerMode.Error ? $" ({reason})" : "");

            if (newMode == SmokerMode.Ready && currentMode.IsCookingMode())
            {
                _logger.LogWarning("Rejected {NewMode}: shut down first.", newMode);
                return false;
            }

            if (newMode.IsCookingMode() &&
                (currentMode == SmokerMode.Shutdown || currentMode == SmokerMode.Error))
            {
                // Relighting from Error would ignite onto whatever unburnt pellets the
                // failed attempt left in the pot (INF-7).
                _logger.LogWarning("Rejected {NewMode} from {CurrentMode}.", newMode, currentMode);
                return false;
            }

            if (newMode == SmokerMode.Shutdown && currentMode == SmokerMode.Error)
            {
                // Error is already running the blower; Shutdown would auto-clear it to
                // Ready after the cool-down without anyone seeing the fault.
                _logger.LogWarning("Rejected Shutdown from Error: acknowledge with Ready once cool.");
                return false;
            }

            if (newMode == SmokerMode.Ready &&
                (currentMode == SmokerMode.Shutdown || currentMode == SmokerMode.Error) &&
                !IsCoolEnoughForReady())
            {
                // Ready turns the blower off; on a hot firepot that invites burn-back
                // and smoke in the hopper (INF-6).
                _logger.LogWarning("Rejected Ready: grill is still hot ({Grill}F).", _rtdArray.GrillTemp);
                return false;
            }

            if (newMode.IsCookingMode() && currentMode == SmokerMode.Ready)
            {
                _fireMinder.ResetFireStatus();
            }

            // A new mode starts a fresh PID record; don't report the last hold's terms.
            _lastPid = null;

            if (newMode == SmokerMode.Smoke)
            {
                _setPoint = SmokerTuning.MinSetPoint;
            }

            if (newMode == SmokerMode.Sear)
            {
                _setPoint = SmokerTuning.MaxSetPoint;
            }

            if (!newMode.IsCookingMode())
            {
                SetPoint = SmokerTuning.MinSetPoint;
            }

            if (newMode == SmokerMode.Ready || newMode == SmokerMode.Shutdown || newMode == SmokerMode.Error)
            {
                _preheatMonitor.Reset();
            }

            if (newMode == SmokerMode.Error)
            {
                _fault = reason;
                // Cut fuel and spark now rather than at the next mode step.
                _auger.Off();
                _igniter.Off();
                _blower.On();
            }
            else
            {
                _fault = FaultReason.None;
            }

            _mode = newMode;
            _startupCheckPending = false;
            _lastModeChange = _timeProvider.GetLocalNow().DateTime;
            _lastModeChangeTimestamp = _timeProvider.GetTimestamp();
            changed = true;
            return true;
        }

        TimeSpan TimeInMode => _timeProvider.GetElapsedTime(_lastModeChangeTimestamp);

        /// <summary>
        /// Cool enough to turn the blower off: the same bar Shutdown sets itself, at
        /// least the minimum blower run AND a cool chamber. The chamber RTD can drop
        /// fast on a cold day while the firepot still holds embers, so temperature
        /// alone isn't enough. With no valid reading there's no way to know, so allow
        /// it only after a long blind cool-down.
        /// </summary>
        bool IsCoolEnoughForReady()
        {
            double grill = _rtdArray.GrillTemp;
            if (double.IsNaN(grill))
            {
                return TimeInMode >= SmokerTuning.BlindCooldown;
            }
            return TimeInMode >= SmokerTuning.ShutdownMinimum && grill < SmokerTuning.HotGrillTemp;
        }

        Task Delay(TimeSpan delay, CancellationToken token) => Task.Delay(delay, _timeProvider, token);

        ///<summary>
        /// Main control loop.
        ///</summary>
        private async Task ModeLoop()
        {
            _logger.LogDebug("Starting mode loop.");
            while (!_lifetimeCts.IsCancellationRequested)
            {
                try
                {
                    await StepAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Mode loop exception in {Mode} mode.", _mode);
                    // Back off briefly so a persistently-throwing mode method can't
                    // spin the loop at 100% CPU.
                    try { await Delay(TimeSpan.FromSeconds(1), _lifetimeCts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        /// <summary>
        /// Runs one step of the current mode: one auger cycle, or a one-second tick.
        /// The loop calls it forever; tests call it directly.
        /// </summary>
        internal async Task StepAsync()
        {
            // Fresh per-mode token, linked to the lifetime token so Dispose() also
            // unblocks the running mode. The previous step's token is disposed
            // here (its awaits have all completed). ChangeMode reads _cts under the
            // same lock but cancels outside it, and tolerates a token disposed in
            // between: _mode is read below, after the swap, so the change isn't lost.
            lock (_ctsLock)
            {
                _cts?.Dispose();
                _cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            }

            SmokerMode mode = _mode;

            // The PID only runs in Hold. Any other mode is a gap in its updates,
            // so make the next Hold pass re-seed rather than integrate across it.
            if (mode != SmokerMode.Hold)
                _pid.Pause();

            if (mode.IsCookingMode() && await TryRunSafetyFeed())
            {
                return;
            }

            switch (mode)
            {
                case SmokerMode.Error:
                    await ErrorStep();
                    break;

                case SmokerMode.Shutdown:
                    await Shutdown();
                    break;

                case SmokerMode.Hold:
                    await Hold();
                    break;

                case SmokerMode.Sear:
                    await Sear();
                    break;

                case SmokerMode.Smoke:
                    await Smoke();
                    break;

                case SmokerMode.Ready:
                    await Ready();
                    break;

                default:
                    // Unreachable while SetMode validates, but if a mode ever slips
                    // through, cut fuel instead of spinning (INF-1).
                    _logger.LogError("No step for mode {Mode}; forcing Error.", (int)mode);
                    _auger.Off();
                    _igniter.Off();
                    lock (_stateLock)
                    {
                        _mode = SmokerMode.Error;
                        _fault = FaultReason.InvalidMode;
                        _lastModeChangeTimestamp = _timeProvider.GetTimestamp();
                    }
                    break;
            }
        }

        /// <summary>
        /// The diversions every cooking mode needs before it feeds (INF-22): ride out
        /// an open lid on a floor feed, run the recovery feed while relighting, and
        /// use the gentle Smoke feed until the fire has caught (INF-29: never a full
        /// Hold cycle or a continuous Sear feed onto an unlit pot).
        /// </summary>
        /// <returns>True if it ran a feed and the mode's own step should be skipped.</returns>
        async Task<bool> TryRunSafetyFeed()
        {
            if (_fireMinder.IsLidOpen)
            {
                // Lid open: ride out the temp drop on a maintenance feed and pause the
                // PID. Skipping the update alone isn't enough: the first update after
                // the lid closes would integrate the error over the whole lid-open gap
                // and overfeed. Pause() makes that update re-seed instead, keeping the
                // integral it had before the lid opened.
                _pid.Pause();
                await MaintenanceFeed();
                return true;
            }

            if (_fireMinder.IsReigniting)
            {
                _pid.Pause();
                await RecoveryFeed();
                return true;
            }

            if (_fireMinder.IsFireBuilding)
            {
                _pid.Pause();
                await BuildingFeed();
                return true;
            }

            if (!_fireMinder.IsFireStarted)
            {
                _logger.LogDebug("{Mode}: fire not started yet. Running the Smoke feed.", _mode);
                _pid.Pause();
                await SmokeFeed();
                return true;
            }

            return false;
        }

        ///<summary>
        /// Samples the preheat detector on a fixed 1 Hz cadence. Kept off the Status
        /// getter so the rolling window stays a true ~60s regardless of how many
        /// clients poll status, and so the (non-concurrent) window isn't raced.
        ///</summary>
        private async Task PreheatLoop()
        {
            while (!_lifetimeCts.IsCancellationRequested)
            {
                try
                {
                    _preheatMonitor.Update(
                        _rtdArray.GrillTemp, _setPoint,
                        _mode.IsCookingMode(), _fireMinder.IsFireHealthy);
                    await Delay(TimeSpan.FromSeconds(1), _lifetimeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Preheat loop exception.");
                    try { await Delay(TimeSpan.FromSeconds(1), _lifetimeCts.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        ///<summary>
        /// Releases pellets at a pre-determined rate for
        /// low-temperature cooking with lots of smoke.
        ///</summary>
        private Task Smoke() => SmokeFeed();

        private async Task SmokeFeed()
        {
            _blower.On();
            TimeSpan waitTime = SmokerTuning.SmokeWaitBase + (SmokerTuning.SmokeWaitPerP * PValue);
            await RunAuger(SmokerTuning.SmokeAugerOn, waitTime);
        }

        ///<summary>
        /// Steady heat driven by PID algorithm.
        ///</summary>
        private async Task Hold()
        {
            _blower.On();

            if (_setPoint == SmokerTuning.MaxSetPoint &&
                _rtdArray.GrillTemp < _setPoint - SmokerTuning.MaxSetPointPidMargin)
            {
                _logger.LogDebug("Hold: Max setting. Skipping the PID, running the auger continuously.");
                _pid.Pause();
                await RunAuger();
                return;
            }

            if (_pid.SetPoint != _setPoint)
            {
                _logger.LogDebug("Updating PID setpoint from {PidSetPoint} to {SetPoint}.", _pid.SetPoint, SetPoint);
                _pid.SetPoint = _setPoint;
            }

            double grillTemp = _rtdArray.GrillTemp;
            double u = _pid.GetControlVariable(grillTemp).Clamp(SmokerTuning.MinDuty, SmokerTuning.MaxDuty);
            if(double.IsNaN(u))
            {
                _logger.LogWarning("Hold: PID returned NaN. Falling back to minimum duty {UMin}.", SmokerTuning.MinDuty);
                u = SmokerTuning.MinDuty;
            }

            var terms = _pid.LastTerms;
            _lastPid = new PidState
            {
                Timestamp = _timeProvider.GetLocalNow().DateTime,
                SetPoint = _pid.SetPoint,
                GrillTemp = grillTemp,
                Error = terms.Error,
                P = terms.P,
                I = terms.I,
                D = terms.D,
                U = terms.U,
                Duty = u,
            };

            TimeSpan runTime = u * SmokerTuning.HoldCycle;
            if (runTime >= SmokerTuning.HoldCycle)
            {
                await RunAuger();
            }
            else
            {
                // Run a certain amount of time
                await RunAuger(runTime, SmokerTuning.HoldCycle - runTime);
            }
        }

        /// <summary>
        /// Runs the auger for <paramref name="runTime"/>, then rests for
        /// <paramref name="waitTime"/>. The auger is off when this returns, however
        /// it returns: a cancelled cycle used to leave it running (INF-1).
        /// </summary>
        private async Task RunAuger(TimeSpan runTime, TimeSpan waitTime)
        {
            var token = _cts.Token;
            _logger.LogTrace("Auger running for {RunSeconds:F0}s, waiting {WaitSeconds:F0}s.",
                runTime.TotalSeconds, waitTime.TotalSeconds);
            _auger.On();
            try
            {
                await Delay(runTime, token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogTrace("Cancelled while auger running.");
                return;
            }
            finally
            {
                _auger.Off();
            }

            try
            {
                await Delay(waitTime, token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogTrace("Cancelled while auger waiting.");
            }
        }

        /// <summary>
        /// One full Hold cycle of continuous feed. Back-to-back continuous cycles
        /// leave the auger on between them; a cancelled one turns it off.
        /// </summary>
        private async Task RunAuger()
        {
            var token = _cts.Token;
            _auger.On();
            try
            {
                await Delay(SmokerTuning.HoldCycle, token);
            }
            catch (OperationCanceledException)
            {
                _auger.Off();
                _logger.LogTrace("Continuous auger run cancelled.");
            }
        }


        ///<summary>
        /// Aggressive feed to recover a struggling fire. FireMinder lights the igniter
        /// the moment the fire is declared unhealthy, so pellets ignite as they land
        /// instead of accumulating. This rebuilds the coal bed rather than starving it.
        ///</summary>
        private async Task RecoveryFeed()
        {
            _blower.On();
            _logger.LogDebug("Recovery feed: aggressive auger to rebuild the fire.");
            await RunAuger(SmokerTuning.RecoveryFeedOn, SmokerTuning.RecoveryFeedOff);
        }

        ///<summary>
        /// Feed for a fire that has caught but isn't hot enough for full feed: more than
        /// the Smoke feed, which can't get a cold grill past about 140F, and well short
        /// of continuous, which could bury it.
        ///</summary>
        private async Task BuildingFeed()
        {
            _blower.On();
            _logger.LogDebug("{Mode}: building feed.", _mode);
            await RunAuger(SmokerTuning.BuildingFeedOn, SmokerTuning.BuildingFeedOff);
        }

        ///<summary>
        /// Minimal fire-sustaining feed while riding out a lid-open temperature drop.
        /// Keeps fuel on the fire without over-feeding an open, oxygen-rich firepot.
        /// Never zero — that would starve the fire.
        ///</summary>
        private async Task MaintenanceFeed()
        {
            _blower.On();
            _logger.LogDebug("Maintenance feed: lid open, sustaining the fire.");
            await RunAuger(SmokerTuning.MaintenanceFeedOn, SmokerTuning.MaintenanceFeedOff);
        }

        ///<summary>
        /// Burn hot
        ///</summary>
        private async Task Sear()
        {
            // Combustion air for the main sear path. Sear entered from a cold blower
            // (e.g. straight after Ready with a still-warm firepot) must not feed the
            // auger with no air, smoldering fuel in the tube.
            _blower.On();

            int establishTemp = _fireMinder.InitialIgnitionTemp + SmokerTuning.SearEstablishMargin;
            if (_rtdArray.GrillTemp < establishTemp)
            {
                _logger.LogDebug("Sear: Grill temp {GrillTemp} below establish temp {EstablishTemp} (ignition {IgnitionTemp} + {Margin}). Using the building feed to establish the fire.",
                    _rtdArray.GrillTemp, establishTemp, _fireMinder.InitialIgnitionTemp, SmokerTuning.SearEstablishMargin);
                await BuildingFeed();
                return;
            }

            if (_rtdArray.GrillTemp < SmokerTuning.SearMaxGrillTemp)
            {
                await RunAuger();
            }
            else
            {
                _logger.LogDebug("Sear: Over max grill temp. Running minimum auger time.");
                var runTime = SmokerTuning.HoldCycle * SmokerTuning.MinDuty;
                await RunAuger(runTime, SmokerTuning.HoldCycle - runTime);
            }
        }

        ///<summary>
        /// Turns off everything except the blower so the fire burns out. Ends in Ready
        /// once the minimum time has passed AND the grill is cool (INF-6); a grill
        /// that's still hot at the maximum goes to Error.
        ///</summary>
        private async Task Shutdown()
        {
            _auger.Off();
            _blower.On();
            _igniter.Off();

            TimeSpan inMode = TimeInMode;
            if (inMode >= SmokerTuning.ShutdownMinimum)
            {
                bool cool;
                lock (_stateLock) { cool = IsCoolEnoughForReady(); }
                if (cool)
                {
                    SetMode(SmokerMode.Ready);
                    return;
                }
                if (inMode >= SmokerTuning.ShutdownMaximum)
                {
                    _logger.LogError("Grill still {Grill}F after {Minutes:F0} minutes of shutdown.",
                        _rtdArray.GrillTemp, inMode.TotalMinutes);
                    SetError(FaultReason.CooldownTimeout);
                    return;
                }
            }

            await IdleTick();
        }

        ///<summary>
        /// Error: no fuel, no spark, blower on while the grill is hot. Unlike
        /// Shutdown it never clears itself: someone has to see the fault and select
        /// Ready (allowed once the grill is cool) (INF-7).
        ///</summary>
        private async Task ErrorStep()
        {
            _auger.Off();
            _igniter.Off();

            bool runBlower;
            lock (_stateLock)
            {
                runBlower = TimeInMode < SmokerTuning.ShutdownMinimum || !IsCoolEnoughForReady();
            }
            if (runBlower) _blower.On(); else _blower.Off();

            await IdleTick();
        }

        ///<summary>
        /// Ready to cook.
        ///</summary>
        private async Task Ready()
        {
            _auger.Off();
            _igniter.Off();

            if (_startupCheckPending)
            {
                // Just started. If we came back from a crash, restart or deploy on a
                // lit firepot, go straight to Shutdown so the blower keeps clearing
                // it, instead of sitting in Ready with the blower off (INF-5).
                double grill = _rtdArray.GrillTemp;
                if (!double.IsNaN(grill))
                {
                    _startupCheckPending = false;
                    if (grill >= SmokerTuning.HotGrillTemp)
                    {
                        _logger.LogWarning("Started on a hot grill ({Grill}F). Entering Shutdown to keep the blower running.", grill);
                        SetMode(SmokerMode.Shutdown);
                        return;
                    }
                }
                else if (_timeProvider.GetElapsedTime(_startedTimestamp) >= SmokerTuning.BlindCooldown)
                {
                    // No reading at all: the sensor or ADC is dead, so there's no way
                    // to know the pot is out. Treat it like a blind cool-down.
                    _logger.LogWarning("No valid grill reading {Minutes:F0} min after start; assuming the grill has cooled.",
                        SmokerTuning.BlindCooldown.TotalMinutes);
                    _startupCheckPending = false;
                }
                else
                {
                    // Keep the blower running until we know.
                    _blower.On();
                    await IdleTick();
                    return;
                }
            }

            _blower.Off();
            await IdleTick();
        }

        async Task IdleTick()
        {
            try
            {
                await Delay(TimeSpan.FromSeconds(1), _cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Stop every background loop first so nothing re-energizes a relay while
            // we're tearing down.
            _lifetimeCts.Cancel();
            _fireMinder?.Dispose();
            _displayUpdater?.Dispose();

            // Cut fuel and ignition. Process shutdown can't block for the timed
            // Shutdown-mode cooldown (systemd would SIGKILL us).
            try { _auger.Off(); } catch { }
            try { _igniter.Off(); } catch { }

            // The blower is different: killing it on a lit firepot invites burn-back
            // into the auger tube and smoke into the hopper (INF-5). If it's running,
            // or the grill reads hot, leave it running. The GPIO register holds its
            // state after the process exits, and the next start sees the hot grill and
            // enters Shutdown, which runs the cool-down properly.
            bool keepBlower;
            try
            {
                double grill = _rtdArray.GrillTemp;
                keepBlower = _blower.IsOn || (!double.IsNaN(grill) && grill >= SmokerTuning.HotGrillTemp);
            }
            catch
            {
                keepBlower = true;
            }

            if (keepBlower)
            {
                try { _blower.On(); } catch { }
                LeftBlowerRunning = true;
                _logger.LogWarning("Stopping with the blower left ON (grill {Grill}F, mode {Mode}).", _rtdArray.GrillTemp, _mode);
            }

            // Release hardware. RelayDevice.Dispose drives the pin off and closes it,
            // so a blower we're leaving on is not disposed. RtdArray stops its read loop
            // and frees the ADC/SPI; Display frees the LCD.
            (_auger as IDisposable)?.Dispose();
            if (!keepBlower)
            {
                (_blower as IDisposable)?.Dispose();
            }
            (_igniter as IDisposable)?.Dispose();
            (_rtdArray as IDisposable)?.Dispose();
            (_display as IDisposable)?.Dispose();

            lock (_ctsLock)
            {
                _cts?.Dispose();
            }
            // Deliberately not disposing _lifetimeCts: ModeLoop may still read its Token
            // as it winds down, and disposing it would throw. The process is exiting, so
            // the single lingering CancellationTokenSource is reclaimed anyway.
        }
    }
}
