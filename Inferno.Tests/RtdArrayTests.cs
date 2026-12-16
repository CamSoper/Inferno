using System.Device.Spi;
using Inferno.Api.Devices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Inferno.Tests;

public class RtdArrayTests
{
    [Theory]
    [InlineData(512, 1000.0)]    // Half scale → exactly the 1000Ω reference
    [InlineData(1, 1023000.0)]   // Near-zero ADC → very high resistance
    public void CalculateResistanceFromAdc_ReturnsExpectedResistance(int adcValue, double expectedApprox)
    {
        double resistance = RtdArray.CalculateResistanceFromAdc(adcValue);

        Assert.True(resistance > 0, $"Resistance should be positive, got {resistance}");
        Assert.Equal(expectedApprox, resistance, precision: 0);
    }

    [Fact]
    public void CalculateResistanceFromAdc_Zero_ReturnsInfinity()
    {
        double resistance = RtdArray.CalculateResistanceFromAdc(0);
        Assert.True(Double.IsInfinity(resistance));
    }

    [Fact]
    public void RtdTempFahrenheit_KnownResistance_ReturnsExpectedTemp()
    {
        // PT100 with 1000Ω reference: 1000Ω at 0°C = 32°F
        double tempF = RtdArray.RtdTempFahrenheitFromResistance(1000);
        Assert.Equal(32, tempF, precision: 0);
    }

    [Fact]
    public void RtdTempFahrenheit_HigherResistance_ReturnsHigherTemp()
    {
        double tempLow = RtdArray.RtdTempFahrenheitFromResistance(1000);
        double tempHigh = RtdArray.RtdTempFahrenheitFromResistance(1100);
        Assert.True(tempHigh > tempLow);
    }

    [Fact]
    public void RtdTempFahrenheit_TypicalGrillTemp()
    {
        // ~1385Ω should be in the 200-250°F range for this RTD configuration
        double tempF = RtdArray.RtdTempFahrenheitFromResistance(1385);
        Assert.InRange(tempF, 200, 250);
    }

    [Theory]
    [InlineData(0)]    // Division by zero → Infinity resistance
    [InlineData(1023)] // Max ADC → near-zero resistance
    public void AdcToTemp_BoundaryValues_DoNotCrash(int adcValue)
    {
        double resistance = RtdArray.CalculateResistanceFromAdc(adcValue);
        double tempF = RtdArray.RtdTempFahrenheitFromResistance(resistance);
        // Should not throw — result may be NaN/Infinity, handled by validation layer
    }

    private static RtdChannel Channel(FakeTimeProvider? clock = null) =>
        new("Test", clock ?? new FakeTimeProvider(), NullLogger.Instance);

    [Fact]
    public void Channel_ValidReading_IsAveraged()
    {
        var ch = Channel();
        ch.Add(512); // ~998Ω, valid
        Assert.Equal(1, ch.Count);
        Assert.False(double.IsNaN(ch.Temperature));
    }

    [Fact]
    public void Channel_EmptyReadsNaN()
    {
        Assert.True(double.IsNaN(Channel().Temperature));
    }

    [Fact]
    public void Channel_WindowIsBoundedAndRolls()
    {
        var ch = Channel();
        for (int i = 0; i < RtdChannel.WindowSize * 3; i++) ch.Add(512);
        Assert.Equal(RtdChannel.WindowSize, ch.Count);
        double cool = ch.Temperature;

        // A full window of a different value replaces the old one entirely.
        for (int i = 0; i < RtdChannel.WindowSize; i++) ch.Add(480);
        Assert.NotEqual(cool, ch.Temperature);
        double expected = Math.Round(RtdArray.RtdTempFahrenheitFromResistance(RtdArray.CalculateResistanceFromAdc(480)), 0);
        Assert.Equal(expected, ch.Temperature);
    }

    [Fact]
    public void Channel_BriefInvalidBurst_KeepsStaleData()
    {
        var ch = Channel();
        // A good reading, then a short burst of bad ones (noise) — the good sample
        // is retained so the average rides through the spike.
        ch.Add(512);
        for (int i = 0; i < 10; i++) ch.Add(0); // open circuit
        Assert.False(double.IsNaN(ch.Temperature));
    }

    [Fact]
    public void Channel_SustainedInvalid_ReadsNaN()
    {
        var ch = Channel();
        ch.Add(512); // seed a good sample

        // A sustained run of open-circuit readings = sensor unplugged → drain so the
        // temperature reads NaN (surfaced downstream as "Unplugged").
        for (int i = 0; i < RtdChannel.MaxConsecutiveInvalidReadings; i++) ch.Add(0);

        Assert.True(double.IsNaN(ch.Temperature));
    }

    [Fact]
    public void Channel_Flapping_ReadsNaNUntilSteadyAgain()
    {
        // INF-20: a connection that's open most of the time but never long enough in
        // a row to trip the consecutive check.
        var ch = Channel();
        for (int i = 0; i < RtdChannel.FlapBlockSize; i++)
        {
            ch.Add(i % 3 == 0 ? 512 : 0); // two of every three reads invalid
        }
        Assert.True(ch.IsFlapping);
        Assert.True(double.IsNaN(ch.Temperature));

        // A whole block of good reads clears it.
        for (int i = 0; i < RtdChannel.FlapBlockSize; i++) ch.Add(512);
        Assert.False(ch.IsFlapping);
        Assert.False(double.IsNaN(ch.Temperature));
    }

    [Fact]
    public void Channel_MostlyGood_IsNotFlapping()
    {
        var ch = Channel();
        for (int i = 0; i < RtdChannel.FlapBlockSize * 2; i++)
        {
            ch.Add(i % 4 == 0 ? 0 : 512); // a quarter invalid: noisy but usable
        }
        Assert.False(ch.IsFlapping);
        Assert.False(double.IsNaN(ch.Temperature));
    }

    [Fact]
    public void Channel_TracksHowLongTheRawCodeHasBeenUnchanged()
    {
        var clock = new FakeTimeProvider();
        var ch = Channel(clock);
        ch.Add(512);
        clock.Advance(TimeSpan.FromMinutes(3));
        ch.Add(512);
        Assert.Equal(TimeSpan.FromMinutes(3), ch.UnchangedFor);
        ch.Add(513);
        Assert.Equal(TimeSpan.Zero, ch.UnchangedFor);
    }

    /// <summary>An SPI device that answers like an MCP3008 at mid-scale until told to fail.</summary>
    private sealed class FakeSpi : SpiDevice
    {
        public bool Fail;
        public override SpiConnectionSettings ConnectionSettings { get; } = new(0, 0);
        public override void TransferFullDuplex(ReadOnlySpan<byte> writeBuffer, Span<byte> readBuffer)
        {
            if (Fail) throw new IOException("SPI gone");
            // 10-bit result 512: the MCP3008 returns it in the low bits of the last two bytes.
            readBuffer.Clear();
            readBuffer[readBuffer.Length - 2] = 0x02;
            readBuffer[readBuffer.Length - 1] = 0x00;
        }
        public override byte ReadByte() => throw new NotSupportedException();
        public override void Read(Span<byte> buffer) => throw new NotSupportedException();
        public override void WriteByte(byte value) => throw new NotSupportedException();
        public override void Write(ReadOnlySpan<byte> buffer) => throw new NotSupportedException();
    }

    [Fact]
    public void DeadAdc_ClearsTheLastGoodReading()
    {
        // INF-3: a dead SPI bus used to leave the last good average in place
        // forever, so Hold kept feeding against a frozen number.
        var spi = new FakeSpi();
        using var rtd = new RtdArray(spi, timeProvider: new FakeTimeProvider(), autoStart: false);
        for (int i = 0; i < 10; i++) Assert.True(rtd.ReadOnce());
        Assert.False(double.IsNaN(rtd.GrillTemp));

        spi.Fail = true;
        for (int i = 0; i < RtdArray.AdcFailuresBeforeClear - 1; i++) Assert.False(rtd.ReadOnce());
        Assert.False(double.IsNaN(rtd.GrillTemp)); // a blip rides through

        Assert.False(rtd.ReadOnce());
        Assert.True(double.IsNaN(rtd.GrillTemp));
        Assert.True(double.IsNaN(rtd.ProbeTemp));

        // And it comes back when the ADC does.
        spi.Fail = false;
        Assert.True(rtd.ReadOnce());
        Assert.False(double.IsNaN(rtd.GrillTemp));
    }
}
