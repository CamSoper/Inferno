using System.Device.Gpio;
using System.Device.Gpio.Drivers;
using System.Device.Spi;
using Inferno.Api.Services;
using Inferno.Api.Devices;
using Inferno.Common.Interfaces;

GpioController _gpio = new GpioController(new RaspberryPi3Driver());

SpiConnectionSettings _spiConnSettings = new SpiConnectionSettings(0, 0)
{
    ClockFrequency = 1000000,
    Mode = SpiMode.Mode0
};
SpiDevice _spi = SpiDevice.Create(_spiConnSettings);

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();

// Monotonic + wall clock, injectable so time-based logic can be driven in tests.
builder.Services.AddSingleton(TimeProvider.System);

// Build the smoker from the DI container so its collaborators get real loggers
// (and journald output) instead of Debug traces that vanish in a Release build.
builder.Services.AddSingleton<ISmoker>(sp =>
{
    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var timeProvider = sp.GetRequiredService<TimeProvider>();
    return new Smoker(new Auger(_gpio, 22, loggerFactory.CreateLogger<Auger>()),
                      new Blower(_gpio, 21, loggerFactory.CreateLogger<Blower>()),
                      new Igniter(_gpio, 23, loggerFactory.CreateLogger<Igniter>()),
                      new RtdArray(_spi, loggerFactory.CreateLogger<RtdArray>(), timeProvider),
                      new Inferno.Api.Devices.Display(loggerFactory.CreateLogger<Inferno.Api.Devices.Display>()),
                      loggerFactory,
                      timeProvider);
});

var app = builder.Build();

app.MapControllers();

// Build the smoker now, not on the first HTTP request. Building it opens the relay
// pins in their off state and starts the mode loop and fire watchdog; waiting for a
// request meant a crash-restart with the MQTT bridge also down left the relays in
// whatever state they were in and nothing minding the fire (INF-11).
var smoker = app.Services.GetRequiredService<ISmoker>();

// On a clean stop (systemctl stop / SIGTERM / Ctrl-C), tear the smoker down so the
// auger and igniter relays are de-energized instead of being left in their last
// commanded state. Smoker.Dispose() cuts fuel and spark and releases the devices;
// the shared GPIO controller is disposed afterward.
app.Lifetime.ApplicationStopping.Register(() =>
{
    (smoker as IDisposable)?.Dispose();
    // A smoker stopped on a hot grill leaves its blower running (see
    // Smoker.Dispose). Closing the controller would release that pin, so leave it
    // open: the process is exiting and the pin keeps its state.
    if (smoker is not Smoker { LeftBlowerRunning: true })
    {
        _gpio.Dispose();
    }
});

app.Run();
