using Inferno.Api.Controllers;
using Inferno.Api.Interfaces;
using Inferno.Api.Services;
using Inferno.Common.Models;
using Inferno.Common.Tuning;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Inferno.Tests;

/// <summary>
/// The Smoker state machine, driven one step at a time on a fake clock with fake
/// relays and a fake RTD. Nothing runs in the background (autoStart: false): each
/// test calls <see cref="Rig.Step"/> to run one mode step and Tick() FireMinder by hand.
/// </summary>
public class SmokerTests
{
    internal sealed class FakeRelay : IRelayDevice, IDisposable
    {
        readonly FakeTimeProvider _clock;
        long? _onSince;
        public FakeRelay(FakeTimeProvider clock) => _clock = clock;
        public bool IsOn { get; private set; }
        public bool Disposed { get; private set; }
        public TimeSpan TotalOn { get; private set; }
        public void On()
        {
            if (IsOn) return;
            IsOn = true;
            _onSince = _clock.GetTimestamp();
        }
        public void Off()
        {
            if (!IsOn) return;
            IsOn = false;
            TotalOn += _clock.GetElapsedTime(_onSince!.Value);
            _onSince = null;
        }
        public void ResetTotal()
        {
            TotalOn = TimeSpan.Zero;
            if (IsOn) _onSince = _clock.GetTimestamp();
        }
        public TimeSpan OnTimeSoFar => TotalOn + (IsOn ? _clock.GetElapsedTime(_onSince!.Value) : TimeSpan.Zero);
        public void Dispose()
        {
            Disposed = true;
            Off();
        }
    }

    /// <summary>A FakeTimeProvider that also counts the timers created on it.</summary>
    internal sealed class CountingTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        int _timers;
        public int TimersCreated => Volatile.Read(ref _timers);
        /// <summary>When the most recently created timer is due.</summary>
        public DateTimeOffset LastDue { get; private set; }
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            LastDue = inner.GetUtcNow() + dueTime;
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    internal sealed class FakeRtd : IRtdArray
    {
        public double GrillTemp { get; set; } = 70;
        public double ProbeTemp { get; set; } = double.NaN;
        public TimeSpan GrillUnchangedFor { get; set; } = TimeSpan.Zero;
    }

    internal sealed class FakeDisplay : IDisplay
    {
        public int Writes;
        public bool Throw;
        public void DisplayInfo(Temps temps, string mode, string hardwareStatus) { Writes++; if (Throw) throw new IOException("i2c"); }
        public void DisplayText(string line1, string line2, string line3, string line4) { Writes++; if (Throw) throw new IOException("i2c"); }
        public void Init() { }
    }

    internal sealed class Rig : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly CountingTimeProvider Time;
        public readonly FakeRelay Auger;
        public readonly FakeRelay Blower;
        public readonly FakeRelay Igniter;
        public readonly FakeRtd Rtd = new();
        public readonly FakeDisplay Display = new();
        public readonly Smoker Smoker;

        public Rig(double grill = 70, bool autoStart = false)
        {
            Time = new CountingTimeProvider(Clock);
            Auger = new FakeRelay(Clock);
            Blower = new FakeRelay(Clock);
            Igniter = new FakeRelay(Clock);
            Rtd.GrillTemp = grill;
            Smoker = new Smoker(Auger, Blower, Igniter, Rtd, Display, NullLoggerFactory.Instance, Time, autoStart);
        }

        public FireMinder Fire => Smoker.FireMinder;


        /// <summary>
        /// Runs one mode step to completion. Each time the step parks on a delay, the
        /// fake clock jumps exactly to that delay's due time, so timings are exact.
        /// <paramref name="midStep"/> runs once, at the first park (mid-feed for a
        /// feeding step).
        /// </summary>
        public async Task<TimeSpan> Step(Action? midStep = null)
        {
            long start = Clock.GetTimestamp();
            int seen = Time.TimersCreated;
            // Start on the thread pool, away from xUnit's sync context.
            var task = Task.Run(() => Smoker.StepAsync());
            for (int i = 0; i < 10_000; i++)
            {
                if (!WaitForParkOrDone(task, ref seen)) break;
                if (midStep is not null)
                {
                    var action = midStep;
                    midStep = null;
                    action();
                    continue;
                }
                var wait = Time.LastDue - Clock.GetUtcNow();
                Clock.Advance(wait > TimeSpan.Zero ? wait : TimeSpan.Zero);
            }
            Assert.True(task.IsCompleted, "Step never finished.");
            await task;
            return Clock.GetElapsedTime(start);
        }

        /// <summary>True once the step has created a new timer; false once it's finished.</summary>
        bool WaitForParkOrDone(Task task, ref int seen)
        {
            var spin = System.Diagnostics.Stopwatch.StartNew();
            while (spin.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (Time.TimersCreated != seen)
                {
                    seen = Time.TimersCreated;
                    return true;
                }
                if (task.IsCompleted) return false;
                Thread.Yield();
            }
            throw new TimeoutException("Step neither parked nor finished.");
        }

        /// <summary>Steps until at least <paramref name="duration"/> of fake time has passed.</summary>
        public async Task RunFor(TimeSpan duration, bool tickFireMinder = true)
        {
            long start = Clock.GetTimestamp();
            while (Clock.GetElapsedTime(start) < duration)
            {
                if (tickFireMinder) Fire.Tick();
                await Step();
            }
        }

        /// <summary>Gets a cook to an established, healthy fire in <paramref name="mode"/>.</summary>
        public void Establish(SmokerMode mode, int setPoint = 225, double grill = 230)
        {
            Assert.True(Smoker.SetMode(mode));
            if (mode == SmokerMode.Hold) Smoker.SetPoint = setPoint;
            Rtd.GrillTemp = grill;
            Fire.Tick(); // fire started
            Fire.Tick(); // initial ignition over
            Assert.True(Fire.IsFireStarted);
            Assert.True(Fire.IsFireHealthy);
        }

        public void Dispose() => Smoker.Dispose();
    }

    // ---- INF-1: undefined modes ----

    [Theory]
    [InlineData(99)]
    [InlineData(-1)]
    [InlineData(6)]
    public void SetMode_UndefinedMode_IsRejected(int raw)
    {
        using var rig = new Rig();
        Assert.False(rig.Smoker.SetMode((SmokerMode)raw));
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        Assert.False(rig.Auger.IsOn);
    }

    [Theory]
    [InlineData("99")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    [InlineData("Smoke1")]
    [InlineData("Smoke,Hold")]
    public void SmokerModeParser_RejectsNumbersAndJunk(string? text)
    {
        Assert.False(SmokerModeParser.TryParse(text, out _));
    }

    [Theory]
    [InlineData("smoke", SmokerMode.Smoke)]
    [InlineData("HOLD", SmokerMode.Hold)]
    [InlineData(" Ready ", SmokerMode.Ready)]
    [InlineData("Error", SmokerMode.Error)]
    public void SmokerModeParser_AcceptsNames(string text, SmokerMode expected)
    {
        Assert.True(SmokerModeParser.TryParse(text, out var mode));
        Assert.Equal(expected, mode);
    }

    [Fact]
    public void ModeController_NumericMode_IsBadRequest()
    {
        using var rig = new Rig();
        var controller = new ModeController(rig.Smoker);
        Assert.IsType<BadRequestResult>(controller.Post("99"));
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        Assert.IsType<AcceptedResult>(controller.Post("smoke"));
        Assert.Equal(SmokerMode.Smoke, rig.Smoker.Mode);
    }

    [Theory]
    [InlineData(179, false)]
    [InlineData(180, true)]
    [InlineData(400, true)]
    [InlineData(401, false)]
    public void SetpointController_RejectsOutOfRange(int value, bool accepted)
    {
        using var rig = new Rig();
        var before = rig.Smoker.SetPoint;
        var result = new SetpointController(rig.Smoker).Post(value);
        if (accepted)
        {
            Assert.IsType<AcceptedResult>(result);
            Assert.Equal(value, rig.Smoker.SetPoint);
        }
        else
        {
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(before, rig.Smoker.SetPoint);
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void PValueController_RejectsOutOfRange(int value, bool accepted)
    {
        using var rig = new Rig();
        var result = new PValueController(rig.Smoker).Post(value);
        Assert.IsType(accepted ? typeof(AcceptedResult) : typeof(BadRequestObjectResult), result);
    }

    [Fact]
    public async Task CancelledFeed_LeavesAugerOff()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke);
        bool augerWasOn = false;

        // Change mode while the auger is running: the step must end with it off.
        await rig.Step(midStep: () =>
        {
            augerWasOn = rig.Auger.IsOn;
            rig.Smoker.SetMode(SmokerMode.Shutdown);
        });

        Assert.True(augerWasOn);
        Assert.False(rig.Auger.IsOn);
    }

    // ---- Mode timing ----

    [Theory]
    [InlineData(0, 45)]
    [InlineData(2, 65)]
    [InlineData(5, 95)]
    public async Task Smoke_FeedsFifteenSecondsThenWaitsByPValue(int p, int waitSeconds)
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 200);
        rig.Smoker.PValue = p;

        var elapsed = await rig.Step();

        Assert.Equal(15 + waitSeconds, elapsed.TotalSeconds, precision: 0);
        Assert.Equal(15, rig.Auger.TotalOn.TotalSeconds, precision: 0);
        Assert.True(rig.Blower.IsOn);
        Assert.False(rig.Auger.IsOn);
    }

    [Fact]
    public async Task Hold_BeforeFireStarts_UsesTheSmokeFeed_NotAFullCycle()
    {
        // INF-29: a cold Hold used to run a 100% PID cycle before the igniter lit.
        using var rig = new Rig();
        Assert.True(rig.Smoker.SetMode(SmokerMode.Hold));
        rig.Smoker.SetPoint = 300;
        rig.Fire.Tick(); // igniter on, fire not started
        Assert.True(rig.Igniter.IsOn);
        Assert.False(rig.Fire.IsFireStarted);

        var elapsed = await rig.Step();

        Assert.Equal(15, rig.Auger.TotalOn.TotalSeconds, precision: 0);
        Assert.Equal(80, elapsed.TotalSeconds, precision: 0); // Smoke cycle at P=2
    }

    /// <summary>Lights a cold Hold and climbs it, then runs one feed cycle and returns the auger's on time.</summary>
    private static async Task<double> StartupFeedSeconds(double from, double to, TimeSpan stalledFor = default, SmokerMode mode = SmokerMode.Hold)
    {
        using var rig = new Rig(grill: from);
        Assert.True(rig.Smoker.SetMode(mode));
        rig.Fire.Tick();
        Assert.True(rig.Igniter.IsOn);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Rtd.GrillTemp = to;
        rig.Fire.Tick();
        rig.Clock.Advance(stalledFor);
        rig.Fire.Tick();
        Assert.True(rig.Igniter.IsOn);
        Assert.False(rig.Fire.IsFireStarted);
        await rig.Step();
        return rig.Auger.TotalOn.TotalSeconds;
    }

    [Theory]
    [InlineData(SmokerMode.Smoke)]
    [InlineData(SmokerMode.Hold)]
    [InlineData(SmokerMode.Sear)]
    public async Task Startup_OnceTheGrillHasClimbed_UsesTheBuildingFeed(SmokerMode mode)
    {
        Assert.Equal(7, await StartupFeedSeconds(43, 94, mode: mode), precision: 0);
    }

    [Fact]
    public async Task Startup_BeforeTheGrillHasClimbed_StaysOnTheSmokeFeed()
    {
        Assert.Equal(15, await StartupFeedSeconds(43, 90), precision: 0);
    }

    [Fact]
    public async Task Startup_ClimbStalls_DropsBackToTheSmokeFeed()
    {
        // More pellets on a fire that isn't responding would bury it.
        Assert.Equal(7, await StartupFeedSeconds(43, 120, stalledFor: TimeSpan.FromMinutes(4)), precision: 0);
        Assert.Equal(15, await StartupFeedSeconds(43, 120, stalledFor: TimeSpan.FromMinutes(6)), precision: 0);
    }

    [Fact]
    public void Startup_ClimbResumes_GoesBackToTheBuildingFeed()
    {
        using var rig = new Rig(grill: 43);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Hold));
        rig.Fire.Tick();
        rig.Rtd.GrillTemp = 120;
        rig.Fire.Tick();
        rig.Clock.Advance(TimeSpan.FromMinutes(6));
        rig.Fire.Tick();
        Assert.False(rig.Fire.IsFireBuilding);

        rig.Rtd.GrillTemp = 126;
        rig.Fire.Tick();
        Assert.True(rig.Fire.IsFireBuilding);

        rig.Rtd.GrillTemp = 151; // lit: igniter off, normal control takes over
        rig.Fire.Tick();
        Assert.True(rig.Fire.IsFireStarted);
        Assert.False(rig.Fire.IsFireBuilding);
    }

    [Fact]
    public async Task Sear_LitButNotEstablished_UsesTheBuildingFeed()
    {
        // On the Smoke feed, a Sear on a cold night could sit under its 175F gate for good.
        using var rig = new Rig(grill: 43);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Sear));
        rig.Fire.Tick();
        rig.Rtd.GrillTemp = 160;
        rig.Fire.Tick();
        Assert.True(rig.Fire.IsFireStarted);

        await rig.Step();

        Assert.Equal(7, rig.Auger.TotalOn.TotalSeconds, precision: 0);
    }

    [Fact]
    public async Task Sear_BeforeFireStarts_DoesNotFeedContinuously()
    {
        using var rig = new Rig();
        Assert.True(rig.Smoker.SetMode(SmokerMode.Sear));
        rig.Fire.Tick();

        await rig.Step();

        Assert.Equal(15, rig.Auger.TotalOn.TotalSeconds, precision: 0);
    }

    [Fact]
    public async Task Hold_MaxSetPoint_FeedsContinuouslyUntilCloseThenUsesPid()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Hold, setPoint: SmokerTuning.MaxSetPoint, grill: 300);

        await rig.Step();
        Assert.Equal(20, rig.Auger.OnTimeSoFar.TotalSeconds, precision: 0);
        Assert.True(rig.Auger.IsOn); // continuous: still running into the next cycle

        // Within the margin: the PID decides, which for a grill at setpoint - 10 is
        // well short of a full cycle.
        rig.Rtd.GrillTemp = SmokerTuning.MaxSetPoint - SmokerTuning.MaxSetPointPidMargin + 5;
        rig.Auger.ResetTotal();
        await rig.Step();
        Assert.False(rig.Auger.IsOn);
        Assert.True(rig.Auger.TotalOn < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Hold_AtSetPoint_RunsWithinDutyLimits()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Hold, setPoint: 225, grill: 225);

        var elapsed = await rig.Step();

        Assert.Equal(20, elapsed.TotalSeconds, precision: 0);
        Assert.InRange(rig.Auger.TotalOn.TotalSeconds, 20 * SmokerTuning.MinDuty - 0.3, 20);
        Assert.NotNull(rig.Smoker.Status.Pid);
    }

    [Fact]
    public async Task Ready_TurnsEverythingOff()
    {
        using var rig = new Rig();
        rig.Blower.On();
        rig.Auger.On();
        await rig.Step(); // start-up check reads a cold grill
        await rig.Step();
        Assert.False(rig.Auger.IsOn);
        Assert.False(rig.Blower.IsOn);
        Assert.False(rig.Igniter.IsOn);
    }

    // ---- INF-5 / INF-6: blower on a hot grill ----

    [Fact]
    public async Task Startup_OnHotGrill_EntersShutdown()
    {
        using var rig = new Rig(grill: 260);
        await rig.Step();
        Assert.Equal(SmokerMode.Shutdown, rig.Smoker.Mode);
        await rig.Step();
        Assert.True(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Startup_OnColdGrill_StaysReady()
    {
        using var rig = new Rig(grill: 70);
        await rig.Step();
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        Assert.False(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Startup_NoReading_KeepsBlowerOnThroughABlindCooldown()
    {
        using var rig = new Rig(grill: double.NaN);
        Assert.True(rig.Blower.IsOn); // on from construction: don't know yet
        await rig.RunFor(TimeSpan.FromMinutes(5), tickFireMinder: false);
        Assert.True(rig.Blower.IsOn); // a dead sensor proves nothing about the pot
        await rig.RunFor(SmokerTuning.BlindCooldown, tickFireMinder: false);
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        Assert.False(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Startup_ColdGrill_TurnsBlowerOffRightAway()
    {
        using var rig = new Rig(grill: 70);
        Assert.True(rig.Blower.IsOn);
        await rig.Step();
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        Assert.False(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Shutdown_HotAfterTenMinutes_KeepsBlowerRunning()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 250);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));

        await rig.RunFor(TimeSpan.FromMinutes(12));

        Assert.Equal(SmokerMode.Shutdown, rig.Smoker.Mode);
        Assert.True(rig.Blower.IsOn);
        Assert.False(rig.Auger.IsOn);
        Assert.False(rig.Igniter.IsOn);
    }

    [Fact]
    public async Task Shutdown_EndsInReady_OnceCoolAndTenMinutesPassed()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 250);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));

        // Cool before ten minutes: still Shutdown (minimum blower run).
        rig.Rtd.GrillTemp = 120;
        await rig.RunFor(TimeSpan.FromMinutes(5));
        Assert.Equal(SmokerMode.Shutdown, rig.Smoker.Mode);

        await rig.RunFor(TimeSpan.FromMinutes(6));
        Assert.Equal(SmokerMode.Ready, rig.Smoker.Mode);
        await rig.Step();
        Assert.False(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Shutdown_StillHotAtThirtyMinutes_GoesToError()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 250);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));

        await rig.RunFor(TimeSpan.FromMinutes(31));

        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.CooldownTimeout, rig.Smoker.Fault);
        Assert.True(rig.Blower.IsOn);
    }

    [Fact]
    public void Ready_FromShutdown_RefusedWhileHot_AllowedWhenCool()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 450);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));

        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
        Assert.Equal(SmokerMode.Shutdown, rig.Smoker.Mode);

        // A cold-day chamber can read cool while the pot still smolders: the
        // minimum blower run applies too.
        rig.Rtd.GrillTemp = 100;
        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
        rig.Clock.Advance(SmokerTuning.ShutdownMinimum);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Ready));
    }

    [Fact]
    public void Ready_FromError_NeedsMinimumBlowerRunEvenWhenCool()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Error));
        rig.Rtd.GrillTemp = 100;
        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
        rig.Clock.Advance(SmokerTuning.ShutdownMinimum);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Ready));
        Assert.Equal(FaultReason.None, rig.Smoker.Fault);
    }

    [Fact]
    public void Ready_FromShutdown_NoSensor_OnlyAfterBlindCooldown()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 250);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));
        rig.Rtd.GrillTemp = double.NaN;

        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
        rig.Clock.Advance(SmokerTuning.BlindCooldown);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Ready));
    }

    [Fact]
    public void Dispose_OnHotGrill_LeavesBlowerRunning()
    {
        var rig = new Rig();
        rig.Establish(SmokerMode.Hold, grill: 250);
        rig.Blower.On();
        rig.Auger.On();
        rig.Igniter.On();

        rig.Smoker.Dispose();

        Assert.True(rig.Smoker.LeftBlowerRunning);
        Assert.True(rig.Blower.IsOn);
        Assert.False(rig.Blower.Disposed);
        Assert.False(rig.Auger.IsOn);
        Assert.False(rig.Igniter.IsOn);
        Assert.True(rig.Auger.Disposed);
    }

    [Fact]
    public async Task Dispose_ColdAndIdle_ReleasesBlower()
    {
        var rig = new Rig(grill: 70);
        await rig.Step();

        rig.Smoker.Dispose();

        Assert.False(rig.Smoker.LeftBlowerRunning);
        Assert.False(rig.Blower.IsOn);
        Assert.True(rig.Blower.Disposed);
    }

    // ---- INF-7: Error is sticky ----

    [Fact]
    public void Error_RefusesCookingAndShutdown()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke);
        Assert.True(rig.Smoker.SetError(FaultReason.IgniterTimeout));

        Assert.False(rig.Smoker.SetMode(SmokerMode.Smoke));
        Assert.False(rig.Smoker.SetMode(SmokerMode.Hold));
        Assert.False(rig.Smoker.SetMode(SmokerMode.Sear));
        Assert.False(rig.Smoker.SetMode(SmokerMode.Shutdown));
        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.IgniterTimeout, rig.Smoker.Fault);
        Assert.Equal("IgniterTimeout", rig.Smoker.Status.Fault);
        Assert.False(rig.Igniter.IsOn);
        Assert.False(rig.Auger.IsOn);
        Assert.True(rig.Blower.IsOn);
    }

    [Fact]
    public async Task Error_NeverClearsItself_BlowerStopsOnceCool()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 200);
        Assert.True(rig.Smoker.SetError(FaultReason.FireOut));

        await rig.RunFor(TimeSpan.FromMinutes(5));
        Assert.True(rig.Blower.IsOn);

        rig.Rtd.GrillTemp = 90;
        await rig.RunFor(TimeSpan.FromMinutes(40));

        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.FireOut, rig.Smoker.Fault);
        Assert.False(rig.Blower.IsOn);

        // Acknowledge.
        Assert.True(rig.Smoker.SetMode(SmokerMode.Ready));
        Assert.Equal(FaultReason.None, rig.Smoker.Fault);
    }

    [Fact]
    public void Error_ReadyRefusedWhileHot()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke, grill: 300);
        Assert.True(rig.Smoker.SetError(FaultReason.OverTemperature));
        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
    }

    [Fact]
    public void SelectingErrorByHand_IsAManualStop()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Error));
        Assert.Equal(FaultReason.Manual, rig.Smoker.Fault);
    }

    [Fact]
    public void ReadyFromCooking_IsStillRefused()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Hold);
        Assert.False(rig.Smoker.SetMode(SmokerMode.Ready));
    }

    // ---- INF-2 / INF-3 through the real Smoker ----

    [Fact]
    public async Task OverTemperature_CutsTheAugerAndErrors()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Sear, grill: 300);

        rig.Rtd.GrillTemp = 700;
        for (int i = 0; i < SmokerTuning.AbsoluteOverTempTicks; i++)
        {
            rig.Fire.Tick();
        }

        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.OverTemperature, rig.Smoker.Fault);
        await rig.Step();
        Assert.False(rig.Auger.IsOn);
        Assert.True(rig.Blower.IsOn);
    }

    [Fact]
    public void FrozenOrDeadGrillSensor_DuringHold_Errors()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Hold);

        rig.Rtd.GrillTemp = double.NaN;
        for (int i = 0; i < SmokerTuning.SensorFaultTicks; i++) rig.Fire.Tick();

        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.GrillSensorFault, rig.Smoker.Fault);
    }

    [Fact]
    public void SubZeroAmbient_IsNotASensorFault()
    {
        // INF-29: -1 used to double as "missing", so a cold-morning start tripped.
        using var rig = new Rig(grill: -5);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Smoke));
        for (int i = 0; i < 10; i++) rig.Fire.Tick();
        Assert.Equal(SmokerMode.Smoke, rig.Smoker.Mode);
        Assert.True(rig.Igniter.IsOn);
    }

    [Fact]
    public void StuckSensor_OnlyCountsTimeSpentCooking()
    {
        using var rig = new Rig();
        // Idle for hours on one ADC code, then a cook starts: not a fault yet.
        rig.Rtd.GrillUnchangedFor = TimeSpan.FromHours(3);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Smoke));
        rig.Fire.Tick();
        Assert.Equal(SmokerMode.Smoke, rig.Smoker.Mode);

        // Still frozen five minutes into the cook: stuck.
        rig.Clock.Advance(SmokerTuning.StuckSensorDuration);
        rig.Fire.Tick();
        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.GrillSensorStuck, rig.Smoker.Fault);
    }

    [Fact]
    public void ReadyToCook_ResetsFireStatus()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Smoke);
        rig.Rtd.GrillTemp = 100;
        Assert.True(rig.Smoker.SetMode(SmokerMode.Shutdown));
        rig.Clock.Advance(SmokerTuning.ShutdownMinimum);
        Assert.True(rig.Smoker.SetMode(SmokerMode.Ready));
        Assert.True(rig.Smoker.SetMode(SmokerMode.Smoke));
        Assert.False(rig.Fire.IsFireStarted);
    }

    // ---- INF-8: a broken LCD can't hang or spin anything ----

    [Fact]
    public async Task ThrowingDisplay_DoesNotBlockConstructionOrSpin()
    {
        var display = new FakeDisplay { Throw = true };
        var clock = new FakeTimeProvider();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var smoker = new Smoker(new FakeRelay(clock), new FakeRelay(clock), new FakeRelay(clock),
            new FakeRtd(), display, NullLoggerFactory.Instance, clock, autoStart: true);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));

        // Real time passes; the fake clock doesn't. A spinning loop would rack up
        // thousands of writes; a backed-off one makes one.
        await Task.Delay(300);
        Assert.InRange(display.Writes, 1, 2);
    }

    // ---- INF-19: concurrent mode changes don't corrupt state ----

    [Fact]
    public async Task ConcurrentModeChangesAndTicks_LeaveAConsistentState()
    {
        using var rig = new Rig();
        rig.Establish(SmokerMode.Hold);
        var tasks = new List<Task>();
        for (int t = 0; t < 4; t++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    rig.Smoker.SetMode(SmokerMode.Smoke);
                    rig.Smoker.SetMode(SmokerMode.Hold);
                    rig.Fire.Tick();
                }
            }));
        }
        tasks.Add(Task.Run(() => rig.Smoker.SetError(FaultReason.FireOut)));
        await Task.WhenAll(tasks);

        // Once Error lands, nothing can take the smoker back to cooking.
        Assert.Equal(SmokerMode.Error, rig.Smoker.Mode);
        Assert.Equal(FaultReason.FireOut, rig.Smoker.Fault);
    }
}

public class SmokerBridgeCommandTests
{
    [Fact]
    public void RetainedCommands_AreNotLive()
    {
        var retained = new MQTTnet.MqttApplicationMessageBuilder()
            .WithTopic("inferno/mode/command").WithPayload("Smoke").WithRetainFlag().Build();
        var live = new MQTTnet.MqttApplicationMessageBuilder()
            .WithTopic("inferno/mode/command").WithPayload("Smoke").Build();
        var empty = new MQTTnet.MqttApplicationMessageBuilder()
            .WithTopic("inferno/mode/command").WithPayload("").Build();

        Assert.False(Inferno.Mqtt.Services.SmokerBridge.IsLiveCommand(retained));
        Assert.True(Inferno.Mqtt.Services.SmokerBridge.IsLiveCommand(live));
        Assert.False(Inferno.Mqtt.Services.SmokerBridge.IsLiveCommand(empty));
    }
}
