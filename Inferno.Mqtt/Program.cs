using Inferno.Mqtt.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// Generic Host (INF-21): ILogger (journald-friendly under systemd), Ctrl-C/SIGTERM shutdown that
// cancels the bridge's loops, and sd_notify when run as a systemd Type=notify unit.
// A crash in the bridge stops the host with a non-zero exit, and systemd restarts it.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSystemd();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => BridgeOptions.FromEnvironment());
builder.Services.AddHostedService<SmokerBridge>();

await builder.Build().RunAsync();
