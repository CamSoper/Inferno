using System;

namespace Inferno.Common.Models
{
    public class SmokerStatus
    {
        public bool AugerOn { get; set; }
        public bool BlowerOn { get; set; }
        public bool IgniterOn { get; set; }
        public Temps? Temps { get; set; }
        public bool FireHealthy { get; set; }
        public bool Preheated { get; set; }
        public string Mode { get; set; } = "";
        public int SetPoint { get; set; }
        public int PValue { get; set; }
        public DateTime ModeTime { get; set; }
        public DateTime CurrentTime { get; set; }
        /// <summary>Last PID decision while in Hold; null outside a PID-driven hold.</summary>
        public PidState? Pid { get; set; }
        /// <summary>Why the smoker is in Error ("None" otherwise). A <see cref="FaultReason"/> name.</summary>
        public string Fault { get; set; } = nameof(FaultReason.None);
    }
}