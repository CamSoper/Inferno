using Inferno.Api.Interfaces;
using Inferno.Api.Services;
using Inferno.Common.Interfaces;
using Inferno.Common.Models;
using Inferno.Common.Tuning;
using Microsoft.Extensions.Time.Testing;

namespace Inferno.Tests;

public class FireMinderTests
{
    private class FakeRelay : IRelayDevice
    {
        public bool IsOn { get; private set; }
        public void On() => IsOn = true;
        public void Off() => IsOn = false;
    }

    private class FakeSmoker : ISmoker
    {
        public SmokerMode Mode { get; set; } = SmokerMode.Ready;
        public int SetPoint { get; set; } = 225;
        public int PValue { get; set; } = 2;
        public Temps Temps { get; set; } = new Temps { GrillTemp = 70, ProbeTemp = 70 };
        public SmokerStatus Status => new SmokerStatus
        {
            Mode = Mode.ToString(),
            SetPoint = SetPoint,
            Temps = Temps
        };

        public FaultReason LastFault { get; private set; }

        public bool SetMode(SmokerMode mode)
        {
            Mode = mode;
            return true;
        }

        public bool SetError(FaultReason reason)
        {
            LastFault = reason;
            Mode = SmokerMode.Error;
            return true;
        }
    }

    private static void SetGrill(FakeSmoker smoker, double temp) =>
        smoker.Temps = new Temps { GrillTemp = temp, ProbeTemp = temp };

    /// <summary>
    /// Builds a FireMinder that does NOT auto-run its loop, drives it to an
    /// "established healthy fire" state (Hold @ 225, check temp = 187), and returns
    /// the pieces so the test can manipulate temp/clock and call Tick() directly.
    /// </summary>
    private static (FireMinder fm, FakeSmoker smoker, FakeRelay igniter, FakeTimeProvider clock) EstablishedFire()
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 225 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();

        // Two ticks above the check temp (187) proves the fire: first sets
        // _fireStarted, second clears _initialIgnition.
        SetGrill(smoker, 200);
        fm.Tick();
        fm.Tick();

        Assert.True(fm.IsFireStarted);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        return (fm, smoker, igniter, clock);
    }

    [Fact]
    public void SlowColdStart_KeepsClimbing_DoesNotErrorBeforeIgnition()
    {
        // Cold start in Hold: igniter lights and the grill climbs slowly toward the
        // 150F ignition threshold, taking far longer than the 10 minute igniter
        // timeout. Each step is upward progress, so the give-up clock keeps resetting
        // instead of killing a fire that's plainly catching.
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 250 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();

        SetGrill(smoker, 75);
        fm.Tick();
        Assert.True(igniter.IsOn);   // igniter lit for the cold start

        // Climb +6F every 90 s from 75 toward 150. Total elapsed (18 min) exceeds
        // the 10 min no-progress timeout, but steady progress keeps it alive (the
        // hard 20 min cap on one attempt is tested separately).
        foreach (var temp in new double[] { 81, 87, 93, 99, 105, 111, 117, 123, 129, 135, 141, 147 })
        {
            clock.Advance(TimeSpan.FromSeconds(90));
            SetGrill(smoker, temp);
            fm.Tick();

            Assert.NotEqual(SmokerMode.Error, smoker.Mode);
            Assert.True(igniter.IsOn);
            Assert.False(fm.IsFireStarted);
        }

        // Crosses the ignition threshold — fire is established, igniter off.
        SetGrill(smoker, 152);
        fm.Tick();

        Assert.True(fm.IsFireStarted);
        Assert.False(igniter.IsOn);
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void ColdStart_NoProgress_StillTimesOutToError()
    {
        // A genuinely dead light: igniter on, grill never rises. The progress reset
        // never triggers, so the fixed igniter timeout still gives up.
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 250 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();

        SetGrill(smoker, 75);
        fm.Tick();
        Assert.True(igniter.IsOn);

        // Flat for the whole igniter timeout → give up.
        clock.Advance(TimeSpan.FromMinutes(11));
        fm.Tick();

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.False(igniter.IsOn);
    }

    [Fact]
    public void GetFireCheckTemp_SmokeMode_Returns140()
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Smoke };
        var igniter = new FakeRelay();
        var fm = new FireMinder(smoker, igniter, autoStart: false);

        Assert.Equal(140, fm.GetFireCheckTemp());
    }

    [Theory]
    [InlineData(225)]
    [InlineData(300)]
    [InlineData(359)]
    [InlineData(360)]
    [InlineData(400)]
    public void GetFireCheckTemp_HoldMode_ReturnsExpected(int setPoint)
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = setPoint };
        var igniter = new FakeRelay();
        var fm = new FireMinder(smoker, igniter, autoStart: false);

        // 5/6 of the setpoint (a 30F margin at the 180F floor), as a smooth curve.
        int expected = (int)(setPoint * (150.0 / 180.0));
        Assert.Equal(expected, fm.GetFireCheckTemp());
    }

    [Fact]
    public void GetFireCheckTemp_HoldMode_HasNoCliffAtSetpoint360()
    {
        // Regression guard: the old integer `SetPoint / 180` made this a step function
        // with a ~30F jump between setpoint 359 and 360. The proportional formula must
        // stay continuous there.
        var igniter = new FakeRelay();
        var below = new FireMinder(new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 359 }, igniter, autoStart: false);
        var at = new FireMinder(new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 360 }, igniter, autoStart: false);

        Assert.True(Math.Abs(at.GetFireCheckTemp() - below.GetFireCheckTemp()) <= 2,
            $"Expected a smooth threshold across setpoint 360, got {below.GetFireCheckTemp()} → {at.GetFireCheckTemp()}");
    }

    [Fact]
    public void InitialState_FireNotStarted()
    {
        var smoker = new FakeSmoker();
        var igniter = new FakeRelay();
        var fm = new FireMinder(smoker, igniter, autoStart: false);

        Assert.False(fm.IsFireStarted);
        Assert.True(fm.IsFireHealthy);
        Assert.False(fm.IsReigniting);
        Assert.False(fm.IsLidOpen);
    }

    [Fact]
    public void ResetFireStatus_ClearsState()
    {
        var smoker = new FakeSmoker();
        var igniter = new FakeRelay();
        var fm = new FireMinder(smoker, igniter, autoStart: false);

        fm.ResetFireStatus();

        Assert.False(fm.IsFireStarted);
        Assert.True(fm.IsFireHealthy);
        Assert.False(fm.IsLidOpen);
    }

    [Fact]
    public void InitialIgnitionTemp_DefaultsToFloor_BeforeFireStarts()
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Sear, SetPoint = 400 };
        var igniter = new FakeRelay();
        var fm = new FireMinder(smoker, igniter, autoStart: false);
        fm.ResetFireStatus();

        // Before the fire catches, the anchor sits at the 150F floor so Sear's
        // relative establish gate stays conservative.
        Assert.False(fm.IsFireStarted);
        Assert.Equal(150, fm.InitialIgnitionTemp);
    }

    [Fact]
    public void ColdStart_CapturesInitialIgnitionTempAtCatch()
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Sear, SetPoint = 400 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();

        SetGrill(smoker, 75);
        fm.Tick();                       // igniter lights; ignition temp floors at 150
        Assert.True(igniter.IsOn);
        Assert.False(fm.IsFireStarted);

        SetGrill(smoker, 152);
        fm.Tick();                       // crosses 150 → fire started

        Assert.True(fm.IsFireStarted);
        Assert.Equal(150, fm.InitialIgnitionTemp);
    }

    [Fact]
    public void InitialIgnitionTemp_UnchangedByRecoveryRelight()
    {
        // EstablishedFire catches cold (grill jumps to 200 over the 150 floor).
        var (fm, smoker, igniter, clock) = EstablishedFire();
        Assert.Equal(150, fm.InitialIgnitionTemp);

        // Trip recovery: the relight raises the internal ignition threshold to the
        // fire-check temp (187), but the initial-catch anchor must stay put so Sear's
        // establish gate doesn't drift upward after a recovery.
        SetGrill(smoker, 180);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        Assert.Equal(150, fm.InitialIgnitionTemp);
    }

    [Fact]
    public void BriefDip_RecoversBeforeDebounce_DoesNotTrip()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // Dip below check temp (187), but recover before the 45s debounce elapses.
        SetGrill(smoker, 180);
        fm.Tick();
        Assert.True(fm.IsFireHealthy);   // not declared unhealthy yet
        Assert.False(igniter.IsOn);

        clock.Advance(TimeSpan.FromSeconds(20));
        SetGrill(smoker, 200);           // back above check temp
        fm.Tick();

        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.False(fm.IsReigniting);
    }

    [Fact]
    public void SustainedDecline_TripsAfterDebounce_AndLightsIgniterImmediately()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        SetGrill(smoker, 180);           // below check temp (187)
        fm.Tick();
        Assert.True(fm.IsFireHealthy);   // debounce not yet satisfied
        Assert.False(igniter.IsOn);

        clock.Advance(TimeSpan.FromSeconds(46)); // past the 45s debounce
        fm.Tick();

        Assert.False(fm.IsFireHealthy);  // declared unhealthy
        Assert.True(igniter.IsOn);       // igniter lit immediately, no reignite wait
        Assert.True(fm.IsReigniting);
    }

    [Fact]
    public void Recovery_TempBackAboveCheck_TurnsIgniterOffAndHealthy()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        SetGrill(smoker, 180);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        // Fire recovers above the check temp.
        SetGrill(smoker, 200);
        fm.Tick();

        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.False(fm.IsReigniting);
    }

    [Fact]
    public void SustainedDecline_PastFireTimeout_SetsError()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        SetGrill(smoker, 180);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        // Never recovers — past the 10 minute fire timeout.
        clock.Advance(TimeSpan.FromMinutes(11));
        fm.Tick();

        Assert.Equal(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void SlowlyClimbingFire_DoesNotError_ThenRecovers()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // Drop well below check temp (187) and trip recovery.
        SetGrill(smoker, 160);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        // Climb slowly: +6F every 3.5 min, staying below the check temp. Total elapsed
        // (~14 min) far exceeds the 10 min fire/igniter timeouts, but each step is
        // upward progress so the give-up clocks keep resetting.
        foreach (var temp in new double[] { 166, 172, 178, 184 })
        {
            clock.Advance(TimeSpan.FromSeconds(210));
            SetGrill(smoker, temp);
            fm.Tick();

            Assert.NotEqual(SmokerMode.Error, smoker.Mode);
            Assert.True(fm.IsReigniting);
        }

        // Finally climbs back above the check temp — fully recovered.
        SetGrill(smoker, 196);
        fm.Tick();

        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void StalledFire_NoProgress_StillErrors()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        SetGrill(smoker, 160);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        // Flat (no upward progress) for the whole fire timeout → give up.
        clock.Advance(TimeSpan.FromMinutes(11));
        fm.Tick();

        Assert.Equal(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void SharpDropDuringRecovery_StaysOnRecovery_NotReportedAsLid()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // Trip into recovery.
        SetGrill(smoker, 180);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);

        // Fill the lid window at the recovery temp, then a sharp further drop that
        // would latch the LidMonitor internally.
        for (int i = 0; i < LidMonitor.WindowSize; i++)
        {
            SetGrill(smoker, 180);
            fm.Tick();
        }
        SetGrill(smoker, 145); // 35F cliff while already recovering
        fm.Tick();

        // Recovery dominates: lid is NOT reported, and we stay reigniting so the
        // Smoker keeps the aggressive recovery feed (not the maintenance floor).
        Assert.False(fm.IsLidOpen);
        Assert.True(fm.IsReigniting);
        Assert.True(igniter.IsOn);
    }

    [Fact]
    public void LidOpen_SuppressesFireHealth_NoTripNoIgniter()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // Fill the lid window with a steady temp, then drop sharply (>=30F) to
        // simulate the lid opening.
        for (int i = 0; i < LidMonitor.WindowSize; i++)
        {
            SetGrill(smoker, 200);
            fm.Tick();
        }
        SetGrill(smoker, 165); // 35F cliff
        fm.Tick();
        Assert.True(fm.IsLidOpen);

        // Even though temp (165) is below the check temp (187), and time passes,
        // the fire is NOT declared unhealthy and the igniter stays off.
        clock.Advance(TimeSpan.FromSeconds(60));
        fm.Tick();

        Assert.True(fm.IsLidOpen);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.False(fm.IsReigniting);
    }

    [Fact]
    public void SensorFault_SustainedInvalidGrill_FailsSafeToError()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // The grill sensor drops out — the Smoker surfaces -1. A sustained fault must
        // fail safe to Error rather than driving the aggressive recovery feed off a
        // garbage temperature (the old behavior: -1 read as a dying fire → reignite).
        for (int i = 0; i < 5; i++) // SensorFaultTicks
        {
            Assert.NotEqual(SmokerMode.Error, smoker.Mode);
            SetGrill(smoker, -1);
            fm.Tick();
        }

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.False(igniter.IsOn);
        Assert.False(fm.IsReigniting);
    }

    [Fact]
    public void SensorFault_BriefInvalidBurst_DoesNotTrip()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();

        // A short burst of invalid readings (below the fault threshold) followed by a
        // good one: the counter resets and the cook continues untouched.
        SetGrill(smoker, -1);
        fm.Tick();
        SetGrill(smoker, -1);
        fm.Tick();
        SetGrill(smoker, 200);
        fm.Tick();

        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
    }

    // ---- INF-10: bounded igniter time and relights ----

    [Fact]
    public void SlowCreep_PastTheIgniterCap_Errors()
    {
        // A creep that keeps "making progress" used to hold the igniter on for hours.
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 250 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();
        SetGrill(smoker, 60);
        fm.Tick();
        Assert.True(igniter.IsOn);

        double temp = 60;
        for (int i = 0; i < 14; i++) // +6F every 90 s: progress every time, 21 minutes
        {
            clock.Advance(TimeSpan.FromSeconds(90));
            temp += 6;
            SetGrill(smoker, temp);
            fm.Tick();
        }

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.IgniterTimeout, smoker.LastFault);
        Assert.False(igniter.IsOn);
    }

    private static void TripRecovery(FireMinder fm, FakeSmoker smoker, FakeTimeProvider clock)
    {
        // A slow decline (2F a tick), so the lid detector doesn't read it as a lid.
        for (double t = smoker.Temps.GrillTemp; t > 160; t -= 2)
        {
            SetGrill(smoker, t);
            fm.Tick();
        }
        SetGrill(smoker, 160);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();
        Assert.True(fm.IsReigniting);
    }

    private static void Recover(FireMinder fm, FakeSmoker smoker)
    {
        SetGrill(smoker, 200);
        fm.Tick();
        Assert.True(fm.IsFireHealthy);
    }

    [Fact]
    public void FourthRelight_InOneCook_Errors()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        for (int i = 1; i <= SmokerTuning.MaxReignitionsPerCook; i++)
        {
            TripRecovery(fm, smoker, clock);
            Assert.Equal(i, fm.Reignitions);
            Recover(fm, smoker);
        }

        for (double t = 200; t > 160; t -= 2)
        {
            SetGrill(smoker, t);
            fm.Tick();
        }
        SetGrill(smoker, 160);
        fm.Tick();
        clock.Advance(TimeSpan.FromSeconds(46));
        fm.Tick();

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.ReignitionLimit, smoker.LastFault);
        Assert.False(igniter.IsOn);
    }

    [Fact]
    public void Recovery_ClimbingTooSlowly_Errors()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        TripRecovery(fm, smoker, clock); // at 160

        // +6F every 4 minutes: "progress" by the old rule, but 1.5F/min overall
        // would pass; 0.75F/min doesn't.
        double temp = 160;
        for (int i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(4));
            temp += 3;
            SetGrill(smoker, temp);
            fm.Tick();
        }

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.FireOut, smoker.LastFault);
    }

    [Fact]
    public void ResetFireStatus_ClearsTheRelightCount()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        TripRecovery(fm, smoker, clock);
        Assert.Equal(1, fm.Reignitions);
        fm.ResetFireStatus();
        Assert.Equal(0, fm.Reignitions);
    }

    // ---- INF-2: over-temperature and plausibility ----

    [Fact]
    public void AbsoluteOverTemp_ErrorsAfterAFewTicks_NotOnOneGlitch()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        SetGrill(smoker, 600);
        fm.Tick();
        SetGrill(smoker, 230);
        fm.Tick();
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);

        SetGrill(smoker, 600);
        for (int i = 0; i < SmokerTuning.AbsoluteOverTempTicks; i++) fm.Tick();
        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.OverTemperature, smoker.LastFault);
    }

    [Theory]
    [InlineData(SmokerMode.Hold, 225, 330, true)]   // limit 325
    [InlineData(SmokerMode.Hold, 225, 320, false)]
    [InlineData(SmokerMode.Hold, 300, 405, true)]   // limit 400
    [InlineData(SmokerMode.Sear, 400, 480, false)]  // limit 500
    [InlineData(SmokerMode.Sear, 400, 510, true)]
    [InlineData(SmokerMode.Smoke, 180, 300, false)] // limit 325 (floor)
    public void SustainedOverSetPoint_ErrorsAfterFiveMinutes(SmokerMode mode, int setPoint, double grill, bool trips)
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        smoker.Mode = mode;
        smoker.SetPoint = setPoint;
        SetGrill(smoker, grill);
        fm.Tick();
        clock.Advance(SmokerTuning.OverSetPointDuration - TimeSpan.FromSeconds(1));
        fm.Tick();
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);

        clock.Advance(TimeSpan.FromSeconds(2));
        fm.Tick();
        Assert.Equal(trips, smoker.Mode == SmokerMode.Error);
    }

    [Fact]
    public void SetpointDrop_GivesTheGrillTimeToCool()
    {
        // Sear at 450, then Hold 225: the new limit is 325 and a closed grill can't
        // shed 125F in five minutes. That's not an over-temperature.
        var (fm, smoker, igniter, clock) = EstablishedFire();
        smoker.Mode = SmokerMode.Sear;
        smoker.SetPoint = 400;
        SetGrill(smoker, 450);
        fm.Tick();

        smoker.Mode = SmokerMode.Hold;
        smoker.SetPoint = 225;
        for (int i = 0; i < 15; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            SetGrill(smoker, 450 - 8 * (i + 1)); // 8F a minute: under 325 at ~16 min
            fm.Tick();
        }
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void SetpointDrop_StillTripsIfItNeverCools()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        smoker.Mode = SmokerMode.Sear;
        smoker.SetPoint = 400;
        SetGrill(smoker, 450);
        fm.Tick();

        smoker.Mode = SmokerMode.Hold;
        smoker.SetPoint = 225;
        var giveUp = SmokerTuning.OverSetPointCooldownGrace + SmokerTuning.OverSetPointDuration + TimeSpan.FromMinutes(1);
        for (var t = TimeSpan.Zero; t < giveUp && smoker.Mode != SmokerMode.Error; t += TimeSpan.FromSeconds(30))
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            fm.Tick();
        }
        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.OverTemperature, smoker.LastFault);
    }

    [Fact]
    public void SetpointDrop_OnceCooled_TheNormalClockApplies()
    {
        var (fm, smoker, igniter, clock) = EstablishedFire();
        smoker.Mode = SmokerMode.Sear;
        smoker.SetPoint = 400;
        SetGrill(smoker, 450);
        fm.Tick();
        smoker.Mode = SmokerMode.Hold;
        smoker.SetPoint = 225;
        fm.Tick();

        SetGrill(smoker, 300); // under the new 325 limit: grace over
        clock.Advance(TimeSpan.FromMinutes(1));
        fm.Tick();

        SetGrill(smoker, 330); // climbs back over: five minutes, not twenty-five
        fm.Tick();
        clock.Advance(SmokerTuning.OverSetPointDuration + TimeSpan.FromSeconds(1));
        fm.Tick();
        Assert.Equal(SmokerMode.Error, smoker.Mode);
    }

    private static (FireMinder fm, FakeSmoker smoker, FakeRelay auger, FakeTimeProvider clock) EstablishedHoldWithAuger(int setPoint = 225)
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = setPoint };
        var igniter = new FakeRelay();
        var auger = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false, auger: auger);
        fm.ResetFireStatus();
        SetGrill(smoker, setPoint - 10);
        fm.Tick();
        fm.Tick();
        Assert.True(fm.IsFireStarted);
        return (fm, smoker, auger, clock);
    }

    [Fact]
    public void Runaway_FullFeedWithNoRise_Errors()
    {
        // The grease-on-the-probe case: it reads a steady 200F while the fire is far
        // hotter, so the PID asks for 100% duty forever.
        var (fm, smoker, auger, clock) = EstablishedHoldWithAuger();
        auger.On();
        SetGrill(smoker, 215);
        for (int i = 0; i < 16 * 60; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            fm.Tick();
            if (smoker.Mode == SmokerMode.Error) break;
        }

        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.Runaway, smoker.LastFault);
    }

    [Fact]
    public void Runaway_FullFeedAndClimbing_IsFine()
    {
        var (fm, smoker, auger, clock) = EstablishedHoldWithAuger(300);
        auger.On();
        double temp = 290;
        for (int i = 0; i < 16 * 60; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            temp += 0.02; // ~19F over 16 minutes
            SetGrill(smoker, temp);
            fm.Tick();
        }
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void Runaway_ModestDuty_IsFine()
    {
        var (fm, smoker, auger, clock) = EstablishedHoldWithAuger();
        SetGrill(smoker, 215);
        for (int i = 0; i < 16 * 60; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (i % 2 == 0) auger.On(); else auger.Off(); // 50%
            fm.Tick();
        }
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void Runaway_MaxSetPointIsExempt()
    {
        // Hold at the max setting feeds continuously by design and may plateau
        // below 400F on a cold day.
        var (fm, smoker, auger, clock) = EstablishedHoldWithAuger(SmokerTuning.MaxSetPoint);
        auger.On();
        SetGrill(smoker, 370);
        for (int i = 0; i < 16 * 60; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            fm.Tick();
        }
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    // ---- The climb: fire caught, grill not yet at the fire-check temp ----

    /// <summary>Lights a cold grill in Hold at 225 and lets it catch at 156F (check temp is 187).</summary>
    private static (FireMinder fm, FakeSmoker smoker, FakeRelay igniter, FakeRelay auger, FakeTimeProvider clock) JustCaughtFire(
        SmokerMode mode = SmokerMode.Hold, int setPoint = 225)
    {
        var smoker = new FakeSmoker { Mode = mode, SetPoint = setPoint };
        var igniter = new FakeRelay();
        var auger = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false, auger: auger);
        fm.ResetFireStatus();
        SetGrill(smoker, 75);
        fm.Tick();
        SetGrill(smoker, 156);
        fm.Tick();
        Assert.True(fm.IsFireStarted);
        Assert.False(igniter.IsOn);
        return (fm, smoker, igniter, auger, clock);
    }

    /// <summary>Moves the grill to a temperature a little each second, ticking as it goes.</summary>
    private static void Ramp(FireMinder fm, FakeSmoker smoker, FakeTimeProvider clock, double to, double perSecond = 0.2)
    {
        double temp = smoker.Temps.GrillTemp;
        while (Math.Abs(temp - to) > 0.001)
        {
            temp = temp < to ? Math.Min(to, temp + perSecond) : Math.Max(to, temp - perSecond);
            clock.Advance(TimeSpan.FromSeconds(1));
            SetGrill(smoker, temp);
            fm.Tick();
        }
    }

    [Fact]
    public void Climb_NormalColdStart_DoesNotRelight()
    {
        // The Dec 16 2026 test cook: caught at 156F, wobbled to 150F when the full
        // feed started, then climbed. It sat below 187F for minutes; that's normal.
        var (fm, smoker, igniter, _, clock) = JustCaughtFire();
        Ramp(fm, smoker, clock, 150);
        Assert.True(fm.IsFireHealthy);
        clock.Advance(TimeSpan.FromMinutes(1));
        fm.Tick();
        Ramp(fm, smoker, clock, 200);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.Equal(0, fm.Reignitions);
    }

    [Fact]
    public void Climb_FireDies_RelightsAndRecovers()
    {
        var (fm, smoker, igniter, _, clock) = JustCaughtFire();
        Ramp(fm, smoker, clock, 128); // 28F under its high point
        clock.Advance(SmokerTuning.FireCheckDebounce);
        fm.Tick();
        Assert.True(fm.IsReigniting);
        Assert.Equal(1, fm.Reignitions);

        // Healthy again once it's back where it was, not only at 187F.
        Ramp(fm, smoker, clock, 157);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Fact]
    public void Climb_FireDiesAndWontRelight_Errors()
    {
        var (fm, smoker, igniter, _, clock) = JustCaughtFire();
        Ramp(fm, smoker, clock, 100);
        Assert.True(fm.IsReigniting);
        for (int i = 0; i < 10 * 60 && smoker.Mode != SmokerMode.Error; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            fm.Tick();
        }
        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.FireOut, smoker.LastFault);
        Assert.False(igniter.IsOn);
    }

    [Fact]
    public void Climb_HighSetPoint_RelightDoesNotHaveToReachTheCheckTemp()
    {
        // Sear's check temp is 333F. A relight at 130F that had to get there would
        // run into the igniter cap with a perfectly good fire.
        var (fm, smoker, igniter, _, clock) = JustCaughtFire(SmokerMode.Sear, 400);
        Ramp(fm, smoker, clock, 128);
        clock.Advance(SmokerTuning.FireCheckDebounce);
        fm.Tick();
        Assert.True(igniter.IsOn);
        Ramp(fm, smoker, clock, 160);
        Assert.True(fm.IsFireHealthy);
        Assert.False(igniter.IsOn);
    }

    [Fact]
    public void Climb_FullFeedStuckBelowTheCheckTemp_IsARunaway()
    {
        // Buried fire: neither fading nor climbing while the auger runs flat out.
        var (fm, smoker, _, auger, clock) = JustCaughtFire();
        auger.On();
        for (int i = 0; i < 16 * 60 && smoker.Mode != SmokerMode.Error; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            fm.Tick();
        }
        Assert.Equal(SmokerMode.Error, smoker.Mode);
        Assert.Equal(FaultReason.Runaway, smoker.LastFault);
    }

    // ---- Extra igniter time on a cold start ----

    /// <summary>Climbs steadily from a cold start; returns minutes until it caught or errored.</summary>
    private static (FakeSmoker smoker, bool started, double minutes) ColdLight(double from, double perMinute)
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Hold, SetPoint = 225 };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        fm.ResetFireStatus();
        SetGrill(smoker, from);
        fm.Tick();
        int s = 0;
        while (smoker.Mode != SmokerMode.Error && !fm.IsFireStarted && s < 3600)
        {
            s++;
            clock.Advance(TimeSpan.FromSeconds(1));
            SetGrill(smoker, from + perMinute * s / 60.0);
            fm.Tick();
        }
        return (smoker, fm.IsFireStarted, s / 60.0);
    }

    [Fact]
    public void ColdStart_StillClimbingAt20Minutes_GetsExtraTime()
    {
        var (smoker, started, minutes) = ColdLight(from: 20, perMinute: 5); // catches at 26 min
        Assert.True(started);
        Assert.True(minutes > 20);
        Assert.NotEqual(SmokerMode.Error, smoker.Mode);
    }

    [Theory]
    [InlineData(60, 4, 20)]    // warm enough: no extension
    [InlineData(20, 1.5, 20)]  // cold, but barely climbing: no extension
    [InlineData(40, 3, 25)]    // 10F cold = 5 extra minutes
    [InlineData(-20, 3, 35)]   // the extension is capped at 15 minutes
    public void ColdStart_IgniterTimeIsStillBounded(double from, double perMinute, double expectedMinutes)
    {
        var (smoker, started, minutes) = ColdLight(from, perMinute);
        Assert.False(started);
        Assert.Equal(FaultReason.IgniterTimeout, smoker.LastFault);
        Assert.Equal(expectedMinutes, minutes, 0.1);
    }

    [Fact]
    public void NotCooking_DoesNothing()
    {
        var smoker = new FakeSmoker { Mode = SmokerMode.Shutdown };
        var igniter = new FakeRelay();
        var clock = new FakeTimeProvider();
        var fm = new FireMinder(smoker, igniter, clock, autoStart: false);
        SetGrill(smoker, 900);
        for (int i = 0; i < 30; i++) fm.Tick();
        Assert.Equal(SmokerMode.Shutdown, smoker.Mode);
        Assert.False(igniter.IsOn);
    }

    [Theory]
    [InlineData(SmokerMode.Shutdown)]
    [InlineData(SmokerMode.Ready)]
    public void LeavingTheCook_ClearsTheFireHealthAlarm(SmokerMode mode)
    {
        // #9: the alarm used to stay up through Shutdown until the next cook.
        var (fm, smoker, _, clock) = EstablishedFire();
        TripRecovery(fm, smoker, clock);
        Assert.False(fm.IsFireHealthy);

        smoker.Mode = mode;
        fm.Tick();

        Assert.True(fm.IsFireHealthy);
        Assert.False(fm.IsReigniting);
    }
}
