namespace Inferno.Common.Tuning
{
    /// <summary>
    /// Every number that shapes the fire, in one place. The API's controller and the
    /// MQTT bridge's Home Assistant limits both read from here, so they can't drift.
    /// Change these with care: most of them are fire-safety limits.
    /// </summary>
    public static class SmokerTuning
    {
        // ---- Setpoint and P-value ----

        /// <summary>Lowest setpoint the controller accepts (also Smoke's setpoint).</summary>
        public const int MinSetPoint = 180;
        /// <summary>Highest setpoint (also Sear's). At this setting Hold feeds continuously until it's close.</summary>
        public const int MaxSetPoint = 400;
        /// <summary>Traeger-style P-value range for Smoke mode. Higher P = longer pauses = less fuel.</summary>
        public const int MinPValue = 0;
        public const int MaxPValue = 5;
        public const int DefaultPValue = 2;

        // ---- PID (Hold) ----

        public const double PidProportionalBand = 60.0;
        public const double PidIntegralTime = 180.0;
        public const double PidDerivativeTime = 45.0;
        /// <summary>Length of one Hold cycle; the PID's output is a fraction of it.</summary>
        public static readonly TimeSpan HoldCycle = TimeSpan.FromSeconds(20);
        /// <summary>Lowest auger duty in Hold. Below this the fire can go out.</summary>
        public const double MinDuty = 0.175;
        public const double MaxDuty = 1.0;
        /// <summary>
        /// At the max setpoint Hold skips the PID and feeds continuously, but only
        /// until the grill is within this many degrees of the setpoint; then the PID
        /// takes over so it can't overshoot on a continuous feed.
        /// </summary>
        public const int MaxSetPointPidMargin = 15;

        // ---- Smoke ----

        /// <summary>Smoke mode: auger on-time per cycle.</summary>
        public static readonly TimeSpan SmokeAugerOn = TimeSpan.FromSeconds(15);
        /// <summary>Smoke mode: wait after each feed = base + P-value x step.</summary>
        public static readonly TimeSpan SmokeWaitBase = TimeSpan.FromSeconds(45);
        public static readonly TimeSpan SmokeWaitPerP = TimeSpan.FromSeconds(10);
        /// <summary>FireMinder's "is the fire still alive" temperature in Smoke mode.</summary>
        public const int SmokeFireCheckTemp = 140;

        // ---- Startup feed ----
        /// <summary>
        /// Startup begins on the Smoke feed (~19% duty at P=2). Once the grill has risen
        /// this far there's clearly a fire, and it gets the building feed until it
        /// reaches the lit temperature. On a 40 F night the Smoke feed alone stalled
        /// around 140 F for ten minutes, just short of the 150 F that unlocks full feed.
        /// </summary>
        public const double FireBuildingRiseF = 50.0;
        /// <summary>No <see cref="ProgressStepF"/> gain in this long drops startup back to the Smoke feed.</summary>
        public static readonly TimeSpan FireBuildingStall = TimeSpan.FromMinutes(5);
        /// <summary>Building feed (35% duty): also Sear's feed until its fire is established.</summary>
        public static readonly TimeSpan BuildingFeedOn = TimeSpan.FromSeconds(7);
        public static readonly TimeSpan BuildingFeedOff = TimeSpan.FromSeconds(13);

        // ---- Sear ----

        /// <summary>In Sear, above this grill temp the auger drops to the minimum duty.</summary>
        public const int SearMaxGrillTemp = 425;
        /// <summary>
        /// Sear switches from the establishing feed to a continuous feed once the grill
        /// is this far above where the fire first caught.
        /// </summary>
        public const int SearEstablishMargin = 25;

        // ---- Feeds that ride out trouble ----

        /// <summary>Lid-open floor feed (~17% duty): keeps the fire alive without flaring it.</summary>
        public static readonly TimeSpan MaintenanceFeedOn = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan MaintenanceFeedOff = TimeSpan.FromSeconds(25);
        /// <summary>Recovery feed (~75% duty) while the igniter relights a struggling fire.</summary>
        public static readonly TimeSpan RecoveryFeedOn = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan RecoveryFeedOff = TimeSpan.FromSeconds(5);

        // ---- Shutdown and cool-down ----

        /// <summary>
        /// The grill counts as hot at or above this. A hot grill keeps its blower
        /// running: Shutdown won't end, Ready is refused, and a restart starts in
        /// Shutdown instead of Ready.
        /// </summary>
        public const int HotGrillTemp = 150;
        /// <summary>Shutdown always runs the blower at least this long.</summary>
        public static readonly TimeSpan ShutdownMinimum = TimeSpan.FromMinutes(10);
        /// <summary>
        /// If the grill is still hot after this long in Shutdown, something is wrong
        /// (fuel still burning, or a bad sensor): go to Error.
        /// </summary>
        public static readonly TimeSpan ShutdownMaximum = TimeSpan.FromMinutes(30);
        /// <summary>
        /// With no valid grill reading, Ready is allowed from Shutdown or Error only
        /// after this long, since there's no way to check the grill is cool.
        /// </summary>
        public static readonly TimeSpan BlindCooldown = TimeSpan.FromMinutes(30);

        // ---- FireMinder: ignition and recovery ----

        /// <summary>Igniter give-up time with no temperature progress.</summary>
        public static readonly TimeSpan IgniterNoProgressTimeout = TimeSpan.FromMinutes(10);
        /// <summary>Hard cap on one igniter attempt, progress or not (see the cold-start extension).</summary>
        public static readonly TimeSpan IgniterMaxOnTime = TimeSpan.FromMinutes(20);
        /// <summary>
        /// A first light that begins below this grill temp gets extra igniter time:
        /// <see cref="ColdStartExtraPerDegree"/> for each degree below it, up to
        /// <see cref="ColdStartExtraMax"/>. A 43 F start took 17 of the 20 minutes.
        /// </summary>
        public const int ColdStartTemp = 50;
        public static readonly TimeSpan ColdStartExtraPerDegree = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan ColdStartExtraMax = TimeSpan.FromMinutes(15);
        /// <summary>The extra time only lasts while the grill has averaged at least this climb since lighting.</summary>
        public const double ColdStartMinClimbFPerMinute = 2.0;
        /// <summary>Recovery give-up time with no temperature progress.</summary>
        public static readonly TimeSpan FireNoProgressTimeout = TimeSpan.FromMinutes(10);
        /// <summary>A grill rise smaller than this doesn't count as progress.</summary>
        public const double ProgressStepF = 5.0;
        /// <summary>
        /// After this long in recovery the grill must be climbing at least
        /// <see cref="RecoveryMinClimbFPerMinute"/> on average, or the fire is called out.
        /// </summary>
        public static readonly TimeSpan RecoveryClimbGrace = TimeSpan.FromMinutes(5);
        public const double RecoveryMinClimbFPerMinute = 1.0;
        /// <summary>
        /// Between the fire catching and the grill first passing the fire-check temp,
        /// falling this far from its high point means the fire is dying. Normal wobble
        /// on a cold start is about 10 F.
        /// </summary>
        public const double ClimbFadeF = 25.0;
        /// <summary>Most relights in one cook; one more is an Error.</summary>
        public const int MaxReignitionsPerCook = 3;
        /// <summary>The grill must stay below the fire-check temp this long before recovery starts.</summary>
        public static readonly TimeSpan FireCheckDebounce = TimeSpan.FromSeconds(45);

        // ---- FireMinder: over-temperature and plausibility ----

        /// <summary>Absolute over-temperature: past this the auger stops and the smoker goes to Error.</summary>
        public const int AbsoluteMaxGrillTemp = 550;
        /// <summary>Consecutive 1 s ticks above the absolute limit before tripping (debounces a glitch).</summary>
        public const int AbsoluteOverTempTicks = 10;
        /// <summary>Sustained over-temperature: this far above the setpoint...</summary>
        public const int OverSetPointMargin = 100;
        /// <summary>...but never a threshold lower than this (Smoke's setpoint is 180)...</summary>
        public const int OverSetPointFloor = 325;
        /// <summary>...for this long, is an Error.</summary>
        public static readonly TimeSpan OverSetPointDuration = TimeSpan.FromMinutes(5);
        /// <summary>
        /// After the limit drops (Sear to Hold 225, a big setpoint cut) the grill gets
        /// this long to come down under the new limit before the over-setpoint clock
        /// starts. The 550 F absolute limit still applies throughout.
        /// </summary>
        public static readonly TimeSpan OverSetPointCooldownGrace = TimeSpan.FromMinutes(20);
        /// <summary>
        /// Plausibility: the auger has run at least this share of the time...
        /// </summary>
        public const double RunawayDutyThreshold = 0.9;
        /// <summary>...over this long, with the grill rising less than (from its low point in the window) <see cref="RunawayMinRiseF"/>.
        /// That's a sensor reading cold while the fire is hot, or a choked firepot.</summary>
        public static readonly TimeSpan RunawayWindow = TimeSpan.FromMinutes(15);
        public const double RunawayMinRiseF = 5.0;

        // ---- Sensors ----

        /// <summary>
        /// A grill reading whose raw ADC code hasn't changed in this long during a cook
        /// is a stuck sensor (a live fire always moves it).
        /// </summary>
        public static readonly TimeSpan StuckSensorDuration = TimeSpan.FromMinutes(5);
        /// <summary>Consecutive invalid FireMinder ticks (1 s each) before a sensor-fault Error.</summary>
        public const int SensorFaultTicks = 5;
    }
}
