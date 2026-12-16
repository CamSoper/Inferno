using System.Text.Json;
using Inferno.Mqtt.Services;

namespace Inferno.Tests;

/// <summary>
/// Pins the Home Assistant discovery contract: topics and unique_ids are what
/// dashboards and automations hang on, so changing one is a breaking change.
/// </summary>
public class DiscoveryTests
{
    private static readonly List<(string Topic, string Payload)> Messages = SmokerBridge.DiscoveryMessages();

    private static JsonElement Config(string topic) =>
        JsonDocument.Parse(Messages.Single(m => m.Topic == topic).Payload).RootElement;

    [Fact]
    public void TopicsAndUniqueIdsAreStable()
    {
        var actual = Messages
            .Select(m => $"{m.Topic} {JsonDocument.Parse(m.Payload).RootElement.GetProperty("unique_id").GetString()}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        string[] expected =
        [
            "homeassistant/binary_sensor/inferno/api/config inferno_api",
            "homeassistant/binary_sensor/inferno/auger/config inferno_auger",
            "homeassistant/binary_sensor/inferno/blower/config inferno_blower",
            "homeassistant/binary_sensor/inferno/fire_healthy/config inferno_fire_healthy",
            "homeassistant/binary_sensor/inferno/igniter/config inferno_igniter",
            "homeassistant/binary_sensor/inferno/preheated/config inferno_preheated",
            "homeassistant/binary_sensor/inferno/self_test/config inferno_self_test",
            "homeassistant/binary_sensor/inferno/throttled/config inferno_throttled",
            "homeassistant/binary_sensor/inferno/undervoltage/config inferno_undervoltage",
            "homeassistant/binary_sensor/inferno/undervoltage_since_boot/config inferno_undervoltage_since_boot",
            "homeassistant/number/inferno/p_value/config inferno_p_value",
            "homeassistant/number/inferno/set_point/config inferno_set_point",
            "homeassistant/select/inferno/mode/config inferno_mode",
            "homeassistant/sensor/inferno/auger_duty/config inferno_auger_duty",
            "homeassistant/sensor/inferno/cpu_temp/config inferno_cpu_temp",
            "homeassistant/sensor/inferno/disk_free/config inferno_disk_free",
            "homeassistant/sensor/inferno/fault/config inferno_fault",
            "homeassistant/sensor/inferno/grill_temp/config inferno_grill_temp",
            "homeassistant/sensor/inferno/last_boot/config inferno_last_boot",
            "homeassistant/sensor/inferno/load/config inferno_load",
            "homeassistant/sensor/inferno/mem_available/config inferno_mem_available",
            "homeassistant/sensor/inferno/mode_sensor/config inferno_mode_sensor",
            "homeassistant/sensor/inferno/p_value_sensor/config inferno_p_value_sensor",
            "homeassistant/sensor/inferno/pid_error/config inferno_pid_error",
            "homeassistant/sensor/inferno/probe_temp/config inferno_probe_temp",
            "homeassistant/sensor/inferno/set_point_sensor/config inferno_set_point_sensor",
            "homeassistant/sensor/inferno/throttled_raw/config inferno_throttled_raw",
            "homeassistant/sensor/inferno/undervoltage_pct/config inferno_undervoltage_pct",
            "homeassistant/sensor/inferno/wifi_signal/config inferno_wifi_signal",
        ];
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ModeSelect_OffersEveryPublishedMode()
    {
        // HA's MQTT select rejects a state that isn't one of its options, and the
        // bridge publishes "Error" on the mode state topic during a fault.
        var options = Config("homeassistant/select/inferno/mode/config").GetProperty("options")
            .EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(Enum.GetNames<Inferno.Common.Models.SmokerMode>(), options);
        Assert.Contains("Hold", options);
        Assert.Contains("Shutdown", options);
    }

    [Fact]
    public void FireSensor_IsNamedForWhatOnMeans()
    {
        var c = Config("homeassistant/binary_sensor/inferno/fire_healthy/config");
        Assert.Equal("Fire Problem", c.GetProperty("name").GetString());
        Assert.Equal("problem", c.GetProperty("device_class").GetString());
        Assert.Equal("inferno_fire_healthy", c.GetProperty("unique_id").GetString());
    }
}
