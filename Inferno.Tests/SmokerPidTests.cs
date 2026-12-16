using Inferno.Api.Pid;
using Microsoft.Extensions.Time.Testing;

namespace Inferno.Tests;

public class SmokerPidTests
{
    [Fact]
    public void LastTerms_SumToReturnedU()
    {
        var time = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, time);
        pid.SetPoint = 225;

        pid.GetControlVariable(200);
        time.Advance(TimeSpan.FromSeconds(10));
        double u = pid.GetControlVariable(205);

        var t = pid.LastTerms;
        Assert.Equal(-20, t.Error, 6);
        Assert.Equal(u, t.U, 9);
        Assert.Equal(u, t.P + t.I + t.D, 9);
        Assert.True(t.P > 0);
    }

    [Fact]
    public void LastTerms_ZeroOnDropout()
    {
        var pid = new SmokerPid(60.0, 180.0, 45.0) { SetPoint = 225 };
        pid.GetControlVariable(double.NaN);
        Assert.Equal((0.0, 0.0, 0.0, 0.0, 0.0), pid.LastTerms);
    }

    [Fact]
    public void GetControlVariable_BelowSetPoint_ReturnsPositive()
    {
        var time = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, time);
        pid.SetPoint = 225;
        pid.GetControlVariable(225);
        time.Advance(TimeSpan.FromMilliseconds(100));

        double u = pid.GetControlVariable(200);
        Assert.True(u > 0, $"Expected positive control variable when below setpoint, got {u}");
    }

    [Fact]
    public void GetControlVariable_AboveSetPoint_ReturnsNegative()
    {
        var time = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, time);
        pid.SetPoint = 225;
        pid.GetControlVariable(225);
        time.Advance(TimeSpan.FromMilliseconds(100));

        double u = pid.GetControlVariable(250);
        Assert.True(u < 0, $"Expected negative control variable when above setpoint, got {u}");
    }

    [Fact]
    public void GetControlVariable_AtSetPoint_ReturnsNearZero()
    {
        var time = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, time);
        pid.SetPoint = 225;
        pid.GetControlVariable(225);
        time.Advance(TimeSpan.FromMilliseconds(100));

        double u = pid.GetControlVariable(225);
        Assert.InRange(u, -0.1, 0.1);
    }

    [Fact]
    public void GetControlVariable_NaN_ReturnsZero()
    {
        var pid = new SmokerPid(60.0, 180.0, 45.0);
        pid.SetPoint = 225;
        double u = pid.GetControlVariable(double.NaN);
        Assert.Equal(0, u);
    }

    [Fact]
    public void GetControlVariable_NaN_DoesNotCorruptState()
    {
        var time = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, time);
        pid.SetPoint = 225;
        pid.GetControlVariable(225);
        time.Advance(TimeSpan.FromMilliseconds(100));

        // Inject NaN — should not corrupt internal state
        pid.GetControlVariable(double.NaN);
        time.Advance(TimeSpan.FromMilliseconds(100));

        // Next valid call should still behave reasonably
        double u = pid.GetControlVariable(200);
        Assert.True(u > 0, $"Expected positive control variable after NaN recovery, got {u}");
        Assert.False(double.IsNaN(u), "Control variable should not be NaN after NaN recovery");
        Assert.False(double.IsInfinity(u), "Control variable should not be Infinity after NaN recovery");
    }

    [Fact]
    public void GetControlVariable_TwoCallsSameInstant_ReturnsFinite()
    {
        // A frozen clock makes "same instant" exact instead of merely likely.
        var pid = new SmokerPid(60.0, 180.0, 45.0, new FakeTimeProvider());
        pid.SetPoint = 225;

        // Back-to-back calls with effectively zero elapsed time must not divide by
        // zero in the derivative term and produce NaN/Infinity.
        pid.GetControlVariable(200); // seed
        double u = pid.GetControlVariable(200);

        Assert.False(double.IsNaN(u), $"Control variable should not be NaN, got {u}");
        Assert.False(double.IsInfinity(u), $"Control variable should not be Infinity, got {u}");
    }

    [Fact]
    public void SetPoint_CanBeUpdated()
    {
        var pid = new SmokerPid(60.0, 180.0, 45.0);
        pid.SetPoint = 300;
        Assert.Equal(300, pid.SetPoint);
    }

    // Gains for PB=60, Ti=180: Kp = -1/60, Ki = Kp/180.
    const double Kp = -1.0 / 60.0;
    const double Ki = Kp / 180.0;
    static readonly TimeSpan HoldInterval = TimeSpan.FromSeconds(20);

    [Fact]
    public void Pause_LongLidOpenGap_FirstUpdateAfterResumeDoesNotIntegrateTheGap()
    {
        var clock = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, clock);
        pid.SetPoint = 225;

        // Steady at 215 (10 below setpoint) for a few normal Hold intervals. A
        // constant temp keeps the derivative at zero, so u - P is exactly the
        // integral term.
        pid.GetControlVariable(215); // seed
        double uBefore = 0;
        for (int i = 0; i < 5; i++)
        {
            clock.Advance(HoldInterval);
            uBefore = pid.GetControlVariable(215);
        }
        double iBefore = uBefore - Kp * (215 - 225);
        Assert.True(iBefore > 0, $"Expected a positive integral term below setpoint, got {iBefore}");

        // Lid opens: Hold stops calling the PID for the full LidMonitor latch.
        pid.Pause();
        clock.Advance(TimeSpan.FromSeconds(180));

        // Lid closes, temp has recovered to within the recover band (20 below).
        double uFirst = pid.GetControlVariable(205);
        double iFirst = uFirst - Kp * (205 - 225);

        // Without the fix this pass integrates -20F over the 180s gap: an integral
        // jump of Ki * -20 * 180 = +0.33 duty on top of the normal output.
        Assert.Equal(iBefore, iFirst, 9);

        // The next normal pass integrates exactly one interval, not the gap.
        clock.Advance(HoldInterval);
        double uSecond = pid.GetControlVariable(205);
        double iSecond = uSecond - Kp * (205 - 225);
        double oneInterval = Ki * (205 - 225) * HoldInterval.TotalSeconds;
        Assert.Equal(iBefore + oneInterval, iSecond, 9);
    }

    [Fact]
    public void Pause_KeepsIntegralAcrossReseed()
    {
        var clock = new FakeTimeProvider();
        var pid = new SmokerPid(60.0, 180.0, 45.0, clock);
        pid.SetPoint = 225;

        pid.GetControlVariable(225); // seed at setpoint: P = 0
        clock.Advance(HoldInterval);
        double u = pid.GetControlVariable(215);
        Assert.True(u > 0);

        pid.Pause();
        clock.Advance(TimeSpan.FromMinutes(10));

        // Back at setpoint after the pause: P = 0, no derivative on the seed pass,
        // so the output is just the integral held from before the pause.
        double heldIntegral = Ki * (215 - 225) * HoldInterval.TotalSeconds;
        Assert.Equal(heldIntegral, pid.GetControlVariable(225), 9);
    }
}
