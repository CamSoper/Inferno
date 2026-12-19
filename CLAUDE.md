# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Inferno is a smart wood pellet smoker controller for a Traeger Junior Elite 20, running on a Raspberry Pi 3 with .NET. It manages fire control (auger, blower, igniter) via GPIO relays, reads temperatures via RTD sensors through an MCP3008 ADC over SPI, and displays status on a 20x4 I2C LCD.

## Build & Deploy

```bash
# Build entire solution
dotnet build Inferno.sln

# Build individual project
dotnet build Inferno.Api/Inferno.Api.csproj

# Run tests (CI fails if Inferno.Api line coverage drops below 70%)
dotnet test Inferno.Tests
```

App projects target **net10.0**; `Inferno.Deploy` stays on **net8.0** because the Pulumi Deployments runner ships .NET 8. All projects build with `TreatWarningsAsErrors`.

### Deploying

A `v*` tag runs `.github/workflows/deploy.yml`: the test suite, then a Pulumi Deployments `update` of `inferno-deploy/main` pinned to the tagged commit. `Inferno.Deploy` SSHes to the Pi (`inferno`, user `pi`) and:

- writes `dtoverlay=disable-wifi` to `config.txt` so the USB Wi-Fi adapter is the only radio (the on-board one has a poor signal under the smoker). Not tied to a MAC, so any spare adapter works. The deploy fails if no USB Wi-Fi adapter is plugged in;
- installs .NET to `/opt/dotnet` (checksum-verified) and publishes framework-dependent `linux-arm64` builds (`piRuntime` config);
- runs the apps as the unprivileged `inferno` user (groups gpio/spi/i2c/video) under systemd sandboxing; MQTT credentials live in `/etc/inferno/mqtt.env` (0600), not in the unit;
- copies each build to `/opt/inferno/releases/<svc>-<hash>` and swaps the `/opt/inferno/<svc>` symlink atomically, keeping the previous release for rollback;
- writes `gpio=21,22,23=op,dh` to `config.txt` so the relays boot OFF before .NET starts, plus SD-card hardening (no swap, `noatime`, tmpfs `/tmp`, persistent journal), and points timesyncd at the house NTP server (`ntpServer`, default `192.168.15.10`; public pool as fallback).

**Don't deploy mid-cook.** The API restart waits while `/api/mode` reports Smoke, Hold, Sear, Shutdown or Error, polling every 30 s for up to `deployGuardMaxWaitMinutes` (default 60), then **fails** the deployment rather than cutting off a cook. A stopped API skips the wait; a running one that misses 3 polls in a row is treated as wedged and restarted (safe: a restart on a hot grill goes to Shutdown). Unit files are written by that same step, after the guard, so a new unit never goes live under the old build. Bump `deployToken` in the ESC environment to force a full reprovision (a fresh SD card).

## Architecture

Six projects in `Inferno.sln`:

- **Inferno.Api** — ASP.NET Core Web API on `http://localhost:5000` only (not reachable off the Pi; MQTT is the real control plane). Core controller logic, PID algorithm, fire management, hardware device abstractions. This is the main application that runs on the Pi.
- **Inferno.Cli** — Command-line client, run on the Pi itself over SSH (`SmokerProxy` is hardcoded to `127.0.0.1:5000`).
- **Inferno.Common** — Shared models (`SmokerMode`, `SmokerStatus`, `Temps`), interfaces (`ISmoker`), and `SmokerProxy` HTTP client.
- **Inferno.Mqtt** — MQTT bridge service (a Generic Host `BackgroundService`) that exposes smoker state to Home Assistant. It connects over TLS to `mqtt.lan.soper.ninja:8883` (Deploy config `mqttTlsHost`; `""` goes back to plain 1883 at `mqttBrokerAddress`), with normal cert checks, so the Pi needs working DNS and a correct clock. Subscribes/publishes on `inferno/{topic}/{command|state}` topics. **Retained commands are ignored** and the command topics are cleared on connect, so a stale `Hold` sitting on the broker can't relight the grill after a reboot (INF-9). Discovery configs are built by static `DiscoveryMessages()`; `DiscoveryTests` pins every topic and `unique_id` (changing one breaks HA dashboards and automations).
  Also ships Pi telemetry (`Services/HealthMonitor.cs`): MQTT last will on `inferno/availability`, API health on `inferno/api/availability`, a retained JSON snapshot on `inferno/diag/state` every 30s (throttle/undervoltage flags, CPU temp, load, memory, disk, Wi-Fi dBm, boot time, SPI/I2C presence, boot-config and FSCK checks), and non-retained `inferno/alert` events (`throttled`, `self_test_failed`, `api_down`, `power_degraded`) carrying the snapshot. A single undervoltage dip is deliberately not an alert (the PSU is marginal); `power_degraded` fires only when more than `INFERNO_UV_ALERT_PCT` (default 50%) of samples over 10 minutes were undervolted, at most hourly. All of it is exposed to HA as diagnostic entities via discovery. In Hold, each PID cycle is published retained to `inferno/pid/state` (setpoint, grill, error, P/I/D terms, raw u, applied duty %) and surfaced as the Auger Duty and PID Error sensors, so HA history is the tuning journal.
- **Inferno.Deploy** — Pulumi infrastructure-as-code project for deploying to the Pi.
- **Inferno.Tests** — xUnit tests covering Smoker (the state machine, driven step by step on a `FakeTimeProvider`), FireMinder, LidMonitor, PID, RTD, PreheatMonitor, HealthMonitor, HA discovery and extensions.

### Core Control Flow (Inferno.Api)

`Program.cs` sets up GPIO, SPI, I2C hardware and DI. The `ISmoker` singleton (`Smoker.cs`) runs an async `ModeLoop()` state machine with modes: **Ready, Smoke, Hold, Sear, Shutdown, Error**.

- **Smoker.cs** — Main state machine. Controls auger feed cycles, blower, igniter. In Hold mode, uses PID output to modulate auger duty cycle. Every cooking mode first runs one shared safety check (`TryRunSafetyFeed`: lid open, reigniting, fire not yet lit), so a new mode can't skip it.
- **FireMinder.cs** — Background fire health monitor: auto-reignition plus the cutoffs that put the smoker in Error (see below). Shares `Smoker`'s state lock.
- **LidMonitor.cs** — Spots a lid opening (a sharp temp drop) and pauses PID/fire checks for up to ~3 minutes so the drop isn't read as a dying fire.
- **PreheatMonitor.cs** — Stability-based preheat detection using a rolling temperature window with latch behavior.
- **SmokerPid.cs** — PID controller (PB=60, Ti=180, Td=45) with integral windup protection. Returns the control variable, which `Smoker.cs` clamps to a 17.5-100% duty of a 20-second hold cycle.
- **DisplayUpdater.cs** — Refreshes the LCD every second with mode, temps, and hardware status.

### Hardware Layer (Inferno.Api/Devices/)

- **RelayDevice.cs** — Abstract GPIO relay base (active-low). Inherited by Auger, Blower, Igniter.
- **RtdArray.cs** — Reads grill (ch0) and probe (ch1) temps from MCP3008 ADC every 25 ms into a 40-sample ring buffer (~1 s average). A dead ADC or a flapping channel reads NaN (shown as `-1` over the API, "No sensor" on the LCD), never a frozen last value. Converts ADC → resistance → temperature via Callendar-Van Dusen equation.
- **Display.cs** — 20x4 LCD via Pcf8574 I2C expander at address 0x27.

### API Endpoints

All under `/api/`: `status` (GET), `mode` (GET/POST), `temps` (GET), `setpoint` (GET/POST, 180-400°F), `pvalue` (GET/POST, 0-5). Out-of-range setpoint/P-value and unknown or numeric modes get **400**; a mode change the smoker refuses (see below) gets **403**.

### Safety model (INF-1, 2, 3, 5)

- **Error is sticky.** It is entered by FireMinder (igniter timeout, fire out, reignition limit, grill sensor missing or stuck, over-temperature, runaway feed) or by hand, and records a `FaultReason` (shown on the LCD and published to HA's Fault sensor). Error turns the auger and igniter off and the blower on; only a move to Ready clears it, and only after the blower has run 10 minutes AND the grill is below 150 F (or, with no reading, after a 30-minute blind cooldown). The same rule gates Ready from Shutdown.
- **Cutoffs:** grill at 550 F for 10 ticks, or more than 100 F over setpoint (floor 325 F) for 5 minutes (after a setpoint drop, e.g. Sear to Hold 225, the grill gets 20 minutes to come under the new limit first); Hold at 90%+ duty for 15 minutes without a 5 F rise (runaway, Hold below 400 F only, from the moment the fire catches); igniter on for 20 minutes total (a first light that starts below 50 F gets 30 s more per degree, up to 15 minutes, while the grill averages a 2 F/min climb); more than 3 relights per cook. All constants live in `Inferno.Common/Tuning/SmokerTuning.cs`, shared with the bridge's HA limits.
- **Startup feed:** the Smoke feed (~19%) until the grill has risen 50 F, then the building feed (35%, igniter still on) until 150 F; 5 minutes without a 5 F gain drops back to the Smoke feed. Sear also uses the building feed until its fire is established.
- **The climb** from the fire catching (150 F) to the fire-check temp (5/6 of setpoint) has its own check: falling 25 F below its high point for 45 s is a dying fire and relights it. The normal check can't be used there because a healthy fire starts out below it.
- **Shutdown** runs the blower at least 10 minutes and until the grill is below 150 F, then goes to Ready; still hot after 30 minutes is a `CooldownTimeout` Error.
- **The blower outlives the app.** If the API stops while the blower is on or the grill is hot, it leaves the blower pin driven on instead of releasing GPIO. The `Blower` relay opens ON at startup and stays on until a reading shows a cold grill (a hot one sends Ready straight to Shutdown; no reading at all keeps it on for the 30-minute blind cooldown).

### P-Value System

The P-value (0-5, default 2) is a Traeger-style pellet feed rate that controls auger on/off timing in Smoke mode: 15 s on, then 45 s + 10 s × P off. Higher values = less fuel. In Hold mode, the PID controller overrides this.

## Key Dependencies

- `IoT.Device.Bindings` — .NET IoT library for Pcf8574, Lcd2004, Mcp3008, GPIO
- `MQTTnet.Extensions.ManagedClient` 4.3.x — MQTT client for Home Assistant bridge. The managed client is gone in MQTTnet v5; moving means rewriting the reconnect handling, so plan it as its own change.
- `System.Text.Json` — JSON serialization in Common project

## Hardware Pin Assignments

- GPIO 22: Auger, GPIO 21: Blower, GPIO 23: Igniter (relays are active-low; `config.txt` drives all three high = OFF from boot)
- SPI 0,0 @ 1MHz: MCP3008 ADC
- I2C 0x27: LCD expander

## Related config elsewhere

- **MQTT per-client users and ACLs (INF-14)** belong to mosquitto in `camsoper/home-lab-iac`, not here. The bridge only needs `inferno/#` and `homeassistant/+/inferno/#`.
- **INF-4** (a hardware high-limit thermostat) was declined; the over-temperature cutoff is software only.
