using Inferno.Mqtt.Services;

namespace Inferno.Tests
{
    public class BridgeOptionsTests
    {
        private static BridgeOptions Parse(params (string Key, string Value)[] vars)
        {
            var d = vars.ToDictionary(v => v.Key, v => v.Value);
            return BridgeOptions.Parse(k => d.TryGetValue(k, out var v) ? v : null);
        }

        [Fact]
        public void Defaults_ArePlainOn1883()
        {
            var o = Parse();

            Assert.Equal("localhost", o.BrokerAddress);
            Assert.False(o.UseTls);
            Assert.Equal(1883, o.EffectivePort);
        }

        [Fact]
        public void Tls_DefaultsTo8883()
        {
            var o = Parse(("MQTT_BROKER_ADDRESS", "mqtt.lan.soper.ninja"), ("MQTT_TLS", "true"));

            Assert.True(o.UseTls);
            Assert.Equal(8883, o.EffectivePort);
            Assert.Equal("mqtt.lan.soper.ninja", o.BrokerAddress);
        }

        [Theory]
        [InlineData("True")]
        [InlineData(" true ")]
        public void Tls_IsCaseAndSpaceTolerant(string value)
        {
            Assert.True(Parse(("MQTT_TLS", value)).UseTls);
        }

        [Theory]
        [InlineData("false")]
        [InlineData("")]
        [InlineData("yes")]
        public void Tls_OffUnlessExplicitlyTrue(string value)
        {
            Assert.False(Parse(("MQTT_TLS", value)).UseTls);
        }

        [Fact]
        public void ExplicitPort_Wins()
        {
            var o = Parse(("MQTT_TLS", "true"), ("MQTT_BROKER_PORT", "18883"));

            Assert.Equal(18883, o.EffectivePort);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("0")]
        [InlineData("70000")]
        public void BadPort_Throws(string value)
        {
            Assert.Throws<ArgumentException>(() => Parse(("MQTT_BROKER_PORT", value)));
        }
    }
}
