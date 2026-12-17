<img src="docs/images/app-icon.png" width="72" align="right" alt="PredatorHelper icon: a cyan fan in a ring on a dark rounded square">

# Predator Helper

[![CI](https://github.com/mammadow/predator-helper/actions/workflows/ci.yml/badge.svg)](https://github.com/mammadow/predator-helper/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/mammadow/predator-helper?include_prereleases&sort=semver)](https://github.com/mammadow/predator-helper/releases)
[![License: GPL v2](https://img.shields.io/badge/License-GPL_v2-blue.svg)](LICENSE)
[![Windows 11 x64](https://img.shields.io/badge/Windows%2011-x64-0078D6)](PredatorHelper/README.md)

An open-source replacement for PredatorSense on the **Acer Predator Helios Neo 16 (PHN16-71)**.
One small tray app covers performance modes, fan curves, GPU overclock, 4-zone keyboard RGB,
Mode-button LED colours, per-game profiles and an in-game overlay. It talks to the BIOS and the embedded controller
directly, so Acer's background services can be switched off.

The repo also holds the reverse-engineering notes and the Linux/Windows command-line tool the
app grew out of.

<p align="center">
  <img src="docs/images/quick-panel.png" width="340" alt="PredatorHelper quick panel: live CPU, GPU, fan and battery readings, performance modes, fan presets, keyboard lighting and display settings">
</p>

> [!WARNING]
> **Use at your own risk.** Everything here was built and tested on one PHN16-71 (BIOS V1.20),
> and nothing here is supported by Acer. On other models or BIOS versions the EC layout may differ,
> so don't run it there. PredatorHelper checks the model and BIOS at startup and asks before it
> changes anything on other hardware; predator_i2ec does not check.

## What's in this repo

| Part | What it is | Runs on |
|---|---|---|
| [**PredatorHelper**](PredatorHelper/README.md) | Tray app: modes, fans, GPU overclock, keyboard RGB, Mode LED, scenarios, in-game overlay, monitoring, PredatorSense migration | Windows 11 x64 |
| [**predator_i2ec**](docs/predator_i2ec.md) | Single-file C tool: read and switch modes, Mode-LED presets and effects, keyboard RGB | Linux, Windows |
| [**EC research notes**](docs/ec-research.md) | Where the EC keeps the mode, how the Mode-button LED is driven, and what didn't work | – |
| [**Keyboard colour calibration**](docs/keyboard-color-calibration.md) | How the keyboard and Mode-LED colours were measured on camera, and what the correction does | – |

## PredatorHelper

### Features

- **Performance modes:** Eco, Quiet, Balanced, Performance and Turbo, with separate defaults on
  AC and battery. Pressing the physical Mode key updates the app, the tray icon and the GPU overclock.
- **Fans:** Auto, Max, custom curves you drag on a chart, or fixed speeds. Whatever you pick, the
  fans go to full speed if the CPU reaches 95 °C or the GPU 86 °C.
- **GPU overclock** per performance mode (NVIDIA core and memory clock offsets).
- **Keyboard lighting:** 4-zone static colours, the firmware effects, and software effects such as
  rainbow wave, audio visualizer, screen ambient sync, temperature colours and a battery bar.
  On the PHN16-71, colour correction (calibrated on camera, can be turned off) makes white look white
  and the keys match the colours you pick; see [keyboard colour calibration](docs/keyboard-color-calibration.md).
- **Mode-button LED:** any of its 128 palette colours per mode, plus breathing and colour cycle.
- **Scenarios:** per-game profiles that switch on while a linked `.exe` is running, including the
  DTS:X Ultra sound mode (PredatorSense's TrueHarmony presets).
- **In-game overlay:** Ctrl + Predator key shows the game's frame rate (coloured by how smooth it
  is), frame time and 1% low, temperatures, loads, clocks, GPU power, memory, fan speeds and, on
  battery, the charge and drain, in a corner of the screen. Pick a full card or a one-line compact
  strip in three sizes. It's a separate window that reads frame timing through Windows event
  tracing; nothing is injected into the game.
- **Monitoring:** CPU, GPU and fan sensors with history, battery health and calibration, SSD
  health, an 80 % charge limit, a quick cleanup of temporary files, browser caches and the
  Recycle Bin, and the BIOS version with links to driver and BIOS updates.
- **PredatorSense migration:** backs up and disables Acer's services in reversible steps.

| Fans & GPU | RGB Studio |
|---|---|
| ![Fans & GPU window with draggable CPU and GPU fan curves](docs/images/fans-gpu.png) | ![RGB Studio with four keyboard zones and Mode LED colours](docs/images/rgb-studio.png) |
| **Scenarios** | **Monitoring** |
| ![Scenarios window with per-game profiles, the DTS:X Ultra sound mode and global preferences including the in-game overlay](docs/images/scenarios.png) | ![Monitoring window with CPU and GPU sensors, battery and SSD health, and the In-game overlay button](docs/images/monitoring.png) |

<p align="center">
  <img src="docs/images/overlay.png" width="240" alt="In-game overlay, full card: Balanced mode at 145 FPS, a 6.9 ms frame time with a 1% low of 119, CPU and GPU temperature, load and clock, GPU power, memory use and fan speeds">
  &nbsp;&nbsp;
  <img src="docs/images/overlay-compact.png" width="200" alt="In-game overlay, compact strip: 139 FPS, CPU 57 degrees, GPU 55 degrees">
  <br><sub>The in-game overlay (Ctrl + Predator key): full card and compact strip</sub>
</p>

### Install

1. Download the latest release from [Releases](https://github.com/mammadow/predator-helper/releases):
   - `PredatorHelper-<version>-win-x64.zip` is small but needs the
     [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0).
   - `PredatorHelper-<version>-win-x64-self-contained.zip` is larger and needs nothing else. Keep
     `PredatorHelper.exe` and the `*_cor3.dll` files from the zip in the same folder.
2. Extract it to `C:\Program Files\PredatorHelper` (Windows asks for admin permission to create
   the folder) and run `PredatorHelper.exe`. It asks for Administrator rights because BIOS WMI and
   the EC need them.
3. Left-click the tray icon to open the quick panel. Turn on **Start with Windows** there.
   Later, **Check for Updates…** in the tray menu downloads and installs new releases for you.

   Start with Windows runs PredatorHelper as administrator at sign-in without a UAC prompt. In
   `C:\Program Files` only administrators can change its files. In a folder such as Downloads or
   `C:\Tools`, any program running under your account could swap them and get admin rights, so the
   app warns you before turning Start with Windows on from there. The task starts
   `PredatorHelperLauncher.exe` from the same folder, which keeps .NET settings that any program can
   put in your user environment out of the elevated app.
4. If PredatorSense is installed, follow the
   [migration steps](PredatorHelper/README.md#safe-reversible-migration-from-predatorsense) so its
   services stop overriding your mode, fans and LED.

Builds of every commit on `main` are also available as the `PredatorHelper-win-x64` artifact
of the [CI runs](https://github.com/mammadow/predator-helper/actions/workflows/ci.yml).

### Try it without the laptop

```powershell
.\PredatorHelper.exe --simulate
```

`--simulate` runs the full UI on simulated hardware on any Windows PC. It makes no WMI, EC,
NVAPI, display, service or scheduled-task changes, and it keeps its config and logs in
`%TEMP%\PredatorHelper-Simulated`. The screenshots above were taken this way.

The [PredatorHelper guide](PredatorHelper/README.md) covers every window, the migration steps,
file locations and troubleshooting.

### Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows x64.

```powershell
dotnet build PredatorHelper/PredatorHelper.sln
dotnet test PredatorHelper/PredatorHelper.sln
dotnet run --project PredatorHelper/src/PredatorHelper.App -- --simulate
```

## predator_i2ec (Linux and Windows)

A single C file that works without PredatorSense or PredatorHelper. It reads the mode from the EC,
switches modes, sets Mode-LED presets and effects, and sets keyboard RGB.

```bash
make                                   # Windows: mingw32-make
sudo ./predator_i2ec --probe           # current mode, cross-checked from 5 sources
sudo ./predator_i2ec --mode turbo      # eco | quiet | balanced | performance | turbo
sudo ./predator_i2ec --led-daemon turbo=red,performance=orange --yes   # custom Mode-LED colour per mode
```

The [predator_i2ec guide](docs/predator_i2ec.md) lists every command and explains running the
daemon at boot on Linux and at logon on Windows. Prebuilt binaries are attached to each release.

## Compatibility

| | Tested |
|---|---|
| Laptop | Acer Predator Helios Neo 16 PHN16-71 (Quanta "Compass_RTX" board) |
| BIOS | V1.20 |
| EC | ITE IT5570E, chip ID `0x5570` |
| OS | Windows 11 (PredatorHelper and predator_i2ec), Linux 6.17 with `acer_wmi` (predator_i2ec) |

Results from other Predator or Nitro models are welcome as issues, but please read the warning
above first. Mode switching goes through the same BIOS WMI call on many Acer gaming laptops; the
EC addresses and the LED controller may not.

## Contributing

Bug reports, test results from other BIOS versions and pull requests are welcome.
See [CONTRIBUTING.md](CONTRIBUTING.md) for building, testing and the hardware-safety rules,
and [SECURITY.md](SECURITY.md) for reporting a vulnerability privately.

## License

GPL-2.0 (see [LICENSE](LICENSE)). That covers PredatorHelper, `predator_i2ec`, the scripts and
`acer_gkbd/`, which as a Linux kernel module is GPL-2.0 anyway.

PredatorHelper is not affiliated with or endorsed by Acer. Acer, Predator, Helios and
PredatorSense are trademarks of Acer Inc.
