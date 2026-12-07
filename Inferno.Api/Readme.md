# Inferno.Api

The core of the smoker: the mode state machine, PID loop, fire minder and hardware drivers, exposed as a small web API on `http://localhost:5000`. It only listens on the Pi itself; day to day it's driven from Home Assistant through Inferno.Mqtt, or over SSH with Inferno.Cli. See the repo's `CLAUDE.md` for the endpoints and the safety model.
