namespace Inferno.Common.Models
{
    /// <summary>Why the smoker went to Error. Shown on the LCD and published to MQTT.</summary>
    public enum FaultReason
    {
        None,
        IgniterTimeout,
        FireOut,
        ReignitionLimit,
        GrillSensorFault,
        GrillSensorStuck,
        OverTemperature,
        Runaway,
        CooldownTimeout,
        InvalidMode,
        /// <summary>Someone selected Error by hand (an emergency stop).</summary>
        Manual,
    }

    public static class FaultReasonExtensions
    {
        /// <summary>Short label that fits the LCD's status line (10 chars max).</summary>
        public static string ShortLabel(this FaultReason reason) => reason switch
        {
            FaultReason.IgniterTimeout => "No ignite",
            FaultReason.FireOut => "Fire out",
            FaultReason.ReignitionLimit => "Relights",
            FaultReason.GrillSensorFault => "Sensor",
            FaultReason.GrillSensorStuck => "Sensor stk",
            FaultReason.OverTemperature => "Over temp",
            FaultReason.Runaway => "Runaway",
            FaultReason.CooldownTimeout => "Cooldown",
            FaultReason.InvalidMode => "Bad mode",
            FaultReason.Manual => "Stopped",
            _ => "Fault",
        };
    }
}
