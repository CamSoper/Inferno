using Inferno.Mqtt.Services;
using MQTTnet.Client;
using System.Net;
using Xunit;

namespace Inferno.Tests;

// MQTT transport settings: plain 1883 unless MQTT_TLS says otherwise (LAN HTTPS phase 4).
public class BridgeOptionsTests
{
    [Fact]
    public void Plain_by_default()
    {
        var o = new BridgeOptions("192.168.15.10", "u", "p").ToClientOptions().Build();
        var tcp = Assert.IsType<MqttClientTcpOptions>(o.ChannelOptions);
        Assert.Equal(1883, Assert.IsType<DnsEndPoint>(tcp.RemoteEndpoint).Port);
        Assert.False(tcp.TlsOptions?.UseTls ?? false);
    }

    [Fact]
    public void Tls_uses_the_name_and_port_with_normal_cert_checks()
    {
        var o = new BridgeOptions("mqtt.lan.soper.ninja", "u", "p", 8883, Tls: true).ToClientOptions().Build();
        var tcp = Assert.IsType<MqttClientTcpOptions>(o.ChannelOptions);
        var ep = Assert.IsType<DnsEndPoint>(tcp.RemoteEndpoint);
        Assert.Equal("mqtt.lan.soper.ninja", ep.Host);
        Assert.Equal(8883, ep.Port);
        Assert.True(tcp.TlsOptions.UseTls);
        Assert.False(tcp.TlsOptions.AllowUntrustedCertificates);
        Assert.False(tcp.TlsOptions.IgnoreCertificateChainErrors);
        Assert.Null(tcp.TlsOptions.CertificateValidationHandler);
    }

    [Fact]
    public void Environment_tls_defaults_to_8883()
    {
        Environment.SetEnvironmentVariable("MQTT_TLS", "true");
        Environment.SetEnvironmentVariable("MQTT_PORT", null);
        try
        {
            var o = BridgeOptions.FromEnvironment();
            Assert.True(o.Tls);
            Assert.Equal(8883, o.Port);
        }
        finally { Environment.SetEnvironmentVariable("MQTT_TLS", null); }
        Assert.Equal(1883, BridgeOptions.FromEnvironment().Port);
    }
}
