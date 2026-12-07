using System.Device.Gpio;
using Inferno.Api.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Inferno.Api.Devices
{
    /// <summary>An active-low relay on one GPIO pin: Low = energized.</summary>
    public abstract class RelayDevice : IRelayDevice, IDisposable
    {
        GpioController _gpio;
        int _pin;
        readonly string _relayDescription;
        readonly ILogger _logger;

        public bool IsOn => _gpio.IsPinOpen(_pin) && _gpio.Read(_pin) == PinValue.Low;

        protected RelayDevice(GpioController gpio, int pin, string description, ILogger? logger, bool startOn = false)
        {
            _gpio = gpio;
            _pin = pin;
            _relayDescription = description;
            _logger = logger ?? NullLogger.Instance;

            // Open straight into the starting level. Opening as an output and then
            // writing it left a window where the pin could drive the other way (INF-11).
            _gpio.OpenPin(_pin, PinMode.Output, startOn ? PinValue.Low : PinValue.High);
        }

        public void On()
        {
            if (!IsOn)
            {
                _logger.LogDebug("{Relay} ON.", _relayDescription);
                _gpio.Write(_pin, PinValue.Low);
            }
        }

        public void Off()
        {
            if (IsOn)
            {
                _logger.LogDebug("{Relay} OFF.", _relayDescription);
                _gpio.Write(_pin, PinValue.High);
            }
        }


        private bool disposedValue;

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    if(_gpio.IsPinOpen(_pin))
                    {
                        _gpio.Write(_pin, PinValue.High);
                        _gpio.ClosePin(_pin);
                    }
                }
                disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }

    public class Auger(GpioController gpio, int pin, ILogger<Auger>? logger = null)
        : RelayDevice(gpio, pin, "Auger", logger);

    /// <summary>
    /// Starts ON: if the last process stopped on a hot grill it left the blower
    /// running, and opening into off would stop it before the smoker's startup
    /// check knows whether the grill is hot. Ready turns it off once it's sure.
    /// </summary>
    public class Blower(GpioController gpio, int pin, ILogger<Blower>? logger = null)
        : RelayDevice(gpio, pin, "Blower", logger, startOn: true);

    public class Igniter(GpioController gpio, int pin, ILogger<Igniter>? logger = null)
        : RelayDevice(gpio, pin, "Igniter", logger);
}
