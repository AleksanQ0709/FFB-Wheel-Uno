# DIY FFB Steering Wheel (Logitech Formula EX Rebuild) — v2.0.3

[![Release](https://img.shields.io/github/v/release/AleksanQ0709/FFB-Wheel-Uno?label=release)](https://github.com/AleksanQ0709/FFB-Wheel-Uno/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-lightgrey)

Rebuild an old Logitech Formula EX (or any custom base) into a **900° force feedback steering wheel** driven by a plain **Arduino Uno / Nano (ATmega328P)**.

Ready-to-use files are on the [Releases](../../releases/latest) page: `FFBWheelLauncher.exe` (launcher + engine + firmware sources in one file) and `FFBWheel-firmware-2.0.3.zip` (sketch for Arduino IDE / arduino-cli).

Version 2.0.3 is a full rewrite: complete USB HID PID force-feedback engine (all PID reports, plus a stream mode for games that only send `Set Constant Force` with EBI=0), new binary firmware protocol and a settings launcher. See [CHANGELOG.md](CHANGELOG.md).

```
firmware/FFBWheel/           Arduino firmware (FFBWheel.ino + protocol.h)
engine/                      C# engine sources (PID model, serial link, telemetry, self-tests)
launcher/                    Python/customtkinter launcher sources + version_info.txt
build.ps1                    build: engine -> self-tests -> firmware check -> launcher exe
```

## Features

- **Complete HID PID FFB**: Set Effect (type, duration, start delay, per-effect gain, axes/direction), Envelope (attack/fade level & time), Condition (spring, damper, inertia, friction with CP offset, ±coefficients, ±saturation, dead band), Periodic (square, sine, triangle, saw up/down with magnitude, offset, period, phase), Constant Force, Ramp Force, Effect Operation (start/start solo/stop, loops), Block Free, Device Control (enable/disable actuators, stop all, reset, pause/continue), Device Gain.
- **Stream mode**: games that never create an effect block and only stream `Set Constant Force` with EBI=0 are handled exactly like the original v1 engine did. A real effect block, when present, has priority.
- **Extra user effects**: center spring, damping, friction, master gain 0–150 %, force dead zone, force smoothing, motor power limit (PWM).
- **FFB inversion** flips only the force sign (games disagree on direction) and never touches the steering axis; steering-axis inversion and motor-direction inversion are separate switches.
- **Firmware**: CRC8-protected binary protocol at 500000 baud, 500 Hz state telemetry, force commands up to 1 kHz, 300 ms failsafe watchdog, silent 31.4 kHz PWM, configurable soft end stops, runtime configuration, center command.
- **Launcher GUI**: start/stop engine, live telemetry (angle, FFB force, pedals, effects, PID report counters), all settings saved instantly to `wheel_settings.json` (the engine reloads live), built-in and custom game profiles, pedal calibration, centering, motor test slider, raw PID logger for diagnostics, live engine log.
- **One exe**: `FFBWheelLauncher.exe` (~45 MB) contains the Python launcher, the self-contained .NET engine and the firmware sources.

## Quick start

1. Flash `firmware/FFBWheel/FFBWheel.ino` with Arduino IDE (Arduino Uno / Nano).
2. Connect the Arduino over USB.
3. Run `FFBWheelLauncher.exe` from Releases as administrator (needed to install the HIDMaestro virtual HID driver).
4. Press **ЗАПУСТИТЬ** (Start).
5. In the game select **DIY Formula EX FFB**: Steering = X, Throttle = Z, Brake = Rz.
6. If forces push the wheel the wrong way — enable **Инверсия FFB**. If the steering axis is reversed — use the steering inversion switch.

## Wiring

| Component | Connection |
|---|---|
| Quadrature encoder (channel A on interrupt) | A → D2, B → D4, VCC → 5V, GND → GND |
| BTS7960 / HW-039 driver | RPWM → D9, LPWM → D10, R_EN → 5V, L_EN → 5V, B+ → +24V, B- → GND, M+/M- → motor |
| Gas potentiometer | 5V, GND, wiper → A0 |
| Brake potentiometer | 5V, GND, wiper → A1 |
| Status LED | D13 (built-in) |

Motor: any brushed DC motor with a suitable gearbox. Use "Максимальная мощность мотора" and "Инвертировать направление мотора" to match your setup.

## Settings

All settings live in `wheel_settings.json` next to the launcher and are hot-reloaded by the engine every 0.4 s. Key options: `ffb_invert`, `ffb_gain_pct`, `ffb_max_power_pct`, `ffb_smoothing_ms`, `ffb_force_deadzone_pct`, `pid_log_enabled`, `extra_spring_pct`, `extra_damping_pct`, `extra_friction_pct`, `rotation_deg`, `counts_per_rev`, `steering_invert`, `steering_deadzone_pct`, `steering_smoothing_ms`, `pedal_*`, `motor_invert`, `motor_min_pwm`, `soft_stop_kp`, `auto_center_on_start`, `port`, `profiles`.

## Build

Requires .NET SDK 10 and Python 3.11+ with `customtkinter`, `pyserial`, `pyinstaller` (see `launcher/requirements.txt`); optional `arduino-cli`.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Manual steps:

```powershell
cd engine
dotnet publish FFBWheel.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ..\build\engine
..\build\engine\FFBWheel.exe --selftest
cd ..
python -m PyInstaller --noconfirm --clean --onefile --windowed --uac-admin --name FFBWheelLauncher --distpath dist --workpath build\pyinstaller --specpath build --version-file launcher\version_info.txt --add-data "build\engine\FFBWheel.exe;engine" --add-data "firmware;firmware" --collect-all customtkinter launcher\launcher.py
```

Firmware: `arduino-cli compile --fqbn arduino:avr:uno firmware/FFBWheel` (~5.4 KB flash, 240 B RAM).
Engine self-tests: `FFBWheel.exe --selftest` (113 checks).

## Safety

Clamp the wheel base to the desk, keep your thumbs outside the rim, start with low motor power, keep wires clear of rotating parts. The firmware disables the motor after 300 ms without a valid force frame and the engine sends zero force + disable on shutdown. Add a 0.1 µF ceramic capacitor across the motor terminals to suppress brush sparks.

## License

MIT. Copyright (c) 2026 AleksanQ0709.
