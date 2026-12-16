using Inferno.Common.Models;

namespace Inferno.Common.Interfaces
{
    public interface ISmoker
    {
        SmokerMode Mode { get; }
        SmokerStatus Status { get; }
        int SetPoint { get; set; }
        int PValue { get; set; }
        Temps Temps { get; }
        bool SetMode(SmokerMode mode);

        /// <summary>Why the smoker is in Error; <see cref="FaultReason.None"/> otherwise.</summary>
        FaultReason Fault => FaultReason.None;

        /// <summary>Goes to Error and records why. Error stays until someone acknowledges it by selecting Ready on a cool grill.</summary>
        bool SetError(FaultReason reason) => SetMode(SmokerMode.Error);
    }
}
