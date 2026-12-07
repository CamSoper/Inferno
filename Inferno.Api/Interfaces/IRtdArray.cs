namespace Inferno.Api.Interfaces
{
    public interface IRtdArray
    {
        /// <summary>Grill temperature in F, or NaN when there's no valid reading.</summary>
        double GrillTemp { get; }
        /// <summary>Probe temperature in F, or NaN when unplugged.</summary>
        double ProbeTemp { get; }
        /// <summary>How long the grill's raw ADC code has gone without changing. A live fire always moves it.</summary>
        TimeSpan GrillUnchangedFor => TimeSpan.Zero;
    }
}
