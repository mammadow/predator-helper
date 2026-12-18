# Contributing

Thanks for helping. Bug reports, results from other BIOS versions or Predator models, and pull
requests are all welcome. This project writes to firmware interfaces on real laptops, so please
read the [hardware-safety rules](#hardware-safety-rules) before changing anything that talks to
the hardware.

## Reporting problems

Open an [issue](https://github.com/mammadow/predator-helper/issues/new/choose) and include:

- the laptop model (for example PHN16-71) and BIOS version (`msinfo32` → *BIOS Version/Date*)
- the PredatorHelper version (tray menu, or the first line of each run in the log)
- what you did, what you expected and what happened
- the log, `%LocalAppData%\PredatorHelper\logs\PredatorHelper.log`

Security problems go through a private report instead; see [SECURITY.md](SECURITY.md).

## Repository layout

| Path | What it is |
|---|---|
| `PredatorHelper/src/PredatorHelper.Core` | Hardware access (BIOS WMI, EC over `inpoutx64`, NVAPI, Windows APIs), config, and the engines for modes, fans, lighting and scenarios. No UI. |
| `PredatorHelper/src/PredatorHelper.App` | WPF tray app: views, view models, tray icon, and the simulated hardware behind `--simulate` (`Services/Simulation`). |
| `PredatorHelper/src/PredatorHelper.Probe` | Console tool for checking hardware paths on a real PHN16-71 (`readonly` by default; write tests need `--yes`). |
| `PredatorHelper/src/PredatorHelper.Launcher` | `PredatorHelperLauncher.exe`, the small C program the *Start with Windows* task runs. It clears .NET environment variables before starting the app. Has its own C tests. |
| `PredatorHelper/tests/PredatorHelper.Tests` | xUnit tests for the three .NET projects. |
| `PredatorHelper/art` | Source art for the app icon, the tray fan and the repository's social preview. After changing it, `python PredatorHelper/art/make-icons.py` rebuilds `PredatorHelper.ico`, the tray fan's outline (`FanGlyph.cs`) and the images in `docs/images` (needs numpy, opencv-python and Pillow). |
| `predator_i2ec.c`, `Makefile` | The C command-line tool for Linux and Windows. |
| `windows/`, `acer_gkbd/` | The experiment scripts and Linux kernel module used for the research. |
| `docs/` | [EC research notes](docs/ec-research.md), the [firmware switch map](docs/firmware-switches.md), [how PredatorSense's remaining features work](docs/predatorsense-remaining-features.md), the [predator_i2ec guide](docs/predator_i2ec.md), the [keyboard colour calibration](docs/keyboard-color-calibration.md), screenshots, and design notes. |

## Building and testing

### PredatorHelper

You need Windows x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
dotnet build PredatorHelper/PredatorHelper.sln -c Release -warnaserror
dotnet test PredatorHelper/PredatorHelper.sln -c Release --no-build --blame-hang-timeout 60s
dotnet run --project PredatorHelper/src/PredatorHelper.App -- --simulate
```

- `--simulate` runs the whole UI on simulated hardware on any PC, so you can work on the UI
  without the laptop. Its config and logs live in `%TEMP%\PredatorHelper-Simulated`.
- The tests use fakes and simulated hardware only. They never touch WMI, the EC, NVAPI, Windows
  services or scheduled tasks, and they must stay that way.

### predator_i2ec and the launcher

```bash
make            # predator_i2ec on Linux, gcc
mingw32-make    # predator_i2ec on Windows, MinGW-w64
mingw32-make -C PredatorHelper/src/PredatorHelper.Launcher test   # build and test the launcher
```

## Pull requests

- Keep each pull request to one topic and describe how you tested it. Say whether you ran it on a
  real laptop (model and BIOS version) or only in `--simulate`.
- CI must pass: the C tool builds on Linux and Windows, the launcher builds and passes its tests,
  and the .NET solution builds in Release with **zero warnings** (`-warnaserror`) and passes every
  test. CodeQL also scans each pull request; fix or explain any alert it raises.
- Add or update tests for changes to engines, config handling and view models.
- Update the docs when behaviour changes: [PredatorHelper/README.md](PredatorHelper/README.md)
  for the app, [docs/predator_i2ec.md](docs/predator_i2ec.md) for the C tool, and
  [docs/ec-research.md](docs/ec-research.md) for new hardware findings.
- Commit messages follow the style already in the history: `feat:`, `fix:`, `docs:`, `ci:`,
  `chore:`, `test:` or `refactor:`, then a short summary in the imperative.
- Match the existing code style: nullable reference types on, file-scoped namespaces, and
  `async` all the way for anything that touches hardware.

## Hardware-safety rules

These protect people's laptops. Pull requests that break them won't be merged.

1. **No new firmware writes without evidence.** Every new EC register, SMBus transaction, WMI
   method or setting ID must come with how it was verified on real hardware, recorded in
   [docs/ec-research.md](docs/ec-research.md) or the pull request. Reads first, then writes.
2. **Keep the write paths narrow.** EC writes stay limited to the SMBus channel D host registers
   already documented. No arbitrary EC RAM writes.
3. **Fans fail safe.** Any fan mode must keep the overheat watchdog (full speed at 95 °C CPU /
   86 °C GPU) and must hand the fans back to firmware Auto on exit, sleep and crash.
4. **Everything reversible.** Changes to services, drivers, scheduled tasks or system settings
   must back up the previous state and offer a way to restore it.
5. **Nothing destructive by surprise.** Ask for confirmation before anything that's hard to undo.
6. **No new kernel drivers.** PredatorHelper uses the `inpoutx64` driver that PredatorSense
   already installs and never installs `WinRing0` or similar.

## Releases

Maintainers bump `<VersionPrefix>` in `PredatorHelper/Directory.Build.props`, then push a tag such
as `v1.2.0`. The release workflow builds, tests and publishes the app and the C tool binaries
to a GitHub release with generated notes. Tags with a suffix (`v1.2.0-beta.1`) become pre-releases.

## License

By contributing you agree that your contributions are licensed under the
[GPL-2.0](LICENSE), the same as the rest of the project.
