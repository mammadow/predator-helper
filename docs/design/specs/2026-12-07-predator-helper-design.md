# PredatorHelper design specification

Date: 2026-12-07
Target hardware: Acer Predator Helios Neo 16 (PHN16-71), BIOS V1.20, Intel Core i9-13900HX, NVIDIA RTX 4070 Laptop GPU + Intel UHD Graphics, 2560x1600 @ 60/165 Hz, ITE IT5570E EC (`0x5570`)
Repository: `c:\projects\predatormodebutton` (app placed under `PredatorHelper/`, existing `predator_i2ec.c` and scripts untouched)
License: GPL-2.0 (matching the repository, as EC SMBus-D control derives from `predator_i2ec.c`)

## 1. Intent and why

On this PHN16-71, Acer's preinstalled stack runs roughly 18 background and UI processes across PredatorSense, Acer Care Center, Quick Access, System Monitor, Lighting/OpenRGB, and Device Info, consuming around 550 MB of RAM while idle. The user wants to replace all of that Acer bloatware with a single lightweight, low-resource G-Helper-style tray application without losing any hardware control, and to go further than PredatorSense on fan curves, Mode-button LED customization, and 4-zone keyboard RGB effects.

Once every control is verified live on the laptop, the app must let the user stop, disable, and safely uninstall Acer's software while keeping a reversible backup path until parity is confirmed.

## 2. Goals, non-goals, and anti-goals

### Goals

1. Full PHN16-71 hardware parity without Acer services: replace PredatorSense, Acer Care Center, and Acer Quick Access using direct BIOS WMI (`AcerGamingFunction`, `BatteryControl`, `APGeAction`/`APGeEvent`, `AcerGenericMethod`, `AcerGenericEvent`), NVAPI (`nvapi64.dll`), Windows display/power/storage APIs, and `inpoutx64` EC port I/O.
2. Performance modes and Turbo GPU OC: support Eco, Quiet, Balanced, Performance, and Turbo via `AcerGamingFunction.SetGamingMiscSetting(0x0B, ...)`, separate saved AC and battery modes with automatic switching on plug/unplug, and Turbo's +100 MHz GPU core / +200 MHz VRAM clock offset (matching Acer's `Predator PHN16-71.ini`) applied through NVAPI, with optional user adjustment.
3. Fans and real custom curves: support Auto, Max, independent manual CPU/GPU fan percentages (0-100%), and software temp-to-speed fan curves (5-8 editable points per fan, hysteresis, smoothing, and automatic return to BIOS Auto on high-temp emergency, suspend, exit, or crash).
4. Live monitoring and hardware health: display live CPU, GPU, and system temperatures, CPU/GPU fan RPMs, CPU/GPU utilization, clocks, power draw, RAM usage, battery wear/capacity/cycle count/charge rate, and NVMe SMART health status (replacing Care Center checkups).
5. Custom Mode-button LED control: port the proven `predator_i2ec.c` SMBus-D (`0x67`) control so each thermal mode can map to any preset in the 128-entry palette (named presets plus raw 0-127 indices) and run flash-free Static (`0xA0`), Breathing (`0xA1`), or Color Cycle (`0xA2`, speed 0-9) button effects.
6. Richer 4-zone keyboard RGB engine:
   - Hardware / boot-persistent layer (BIOS WMI): per-zone static colors, brightness (0-100%), 30-second auto-timeout toggle, and all 5 hardware Pulsar effects (Breathing, Neon, Wave, Shifting, Zoom, with speed 1-9 and direction) stored in BIOS across reboots.
   - Real-time software layer (EC SMBus-D page `F2` + opcode `0xC2`, instant and flash-free): multi-zone Gradient/Rainbow Waves, Breathing/Pulse, Sparkle/Strobe, Custom Keyframe Timeline editor, System Audio Visualizer (WASAPI loopback FFT across the 4 zones), Typing-Reactive Ripple/Flash (timing/zone pulse only, no key logging), CPU/GPU Temperature-Reactive gradient, Battery-Level 4-zone bar, and Screen Ambient Sync (DXGI Desktop Duplication 4-column dominant color).
7. Battery, display, system toggles, and physical hotkeys: 80% battery charge limit and battery calibration (`BatteryControl`), power-off USB charging, LCD overdrive, boot animation and sound, GPU/MUX mode control (Optimus / Automatic Select / NVIDIA GPU Only where supported by BIOS/NVAPI), 60 Hz / 165 Hz display switcher with optional auto-60Hz on battery, BlueLight Shield color-temperature filter, per-scenario Windows Key Lock, and physical Predator + Mode button handling with a minimal OSD toast.
8. Scenario profiles and automatic app switching: named scenarios (defaults: Daily Use, Gaming, Quiet, plus custom) combining AC/DC modes, fan mode/curve, GPU OC offset, keyboard lighting, Mode-button LED mapping, display refresh rate, and Windows Key Lock, with automatic switching when linked game or app executables are running.
9. Safe Acer bloatware manager: built-in panel to stop and disable Acer's services and scheduled tasks after saving their original startup types, one-click restore, and a helper to preserve `inpoutx64.sys` before uninstalling PredatorSense.

### Non-goals

- Re-implementing Acer Purified Voice (AI mic noise suppression), Acer Purified View (webcam blur/eye-contact/auto-framing), DTS:X Ultra / TrueHarmony spatial audio DSP, or Intel Killer Network packet shaping. Those three third-party/audio/network layers stay untouched by default and sit in a separate optional toggle section so mic, audio, and Wi-Fi are never broken silently.
- Multi-model support beyond PHN16-71 BIOS V1.20 in v1. Clean interfaces allow adding models later, without carrying unverified multi-model workarounds.
- Lightbar, rear-bar, or lid-logo lighting (confirmed absent on PHN16-71 in Acer's `Models\Predator PHN16-71\Settings.json`).
- Cloud sync, telemetry, Planet9 feeds, driver updaters, or DirectX in-game overlays (which risk anti-cheat conflicts).
- Linux GUI support (Linux already has `predator_i2ec` and kernel `acer_wmi`).

### Anti-goals

- Exceeding roughly 30-35 MB working set idle in the system tray, or consuming more than ~0.5% CPU when no live software RGB animation is running.
- Leaving fans pinned at a low manual duty cycle after a crash, sleep/hibernate transition, or normal app exit.
- Writing EC XRAM outside the verified SMBus-D host register range (`0x1C35-0x1C3C`), or touching Super I/O ports `0x2E/0x2F` without holding `Global\Access_ISABUS.HTP.Method`.
- Advising the user to uninstall PredatorSense before every WMI, NVAPI, and EC control has been live-verified on this exact machine.

## 3. Hardware and environment constraints

- Verified WMI classes in `root\wmi`:
  - `AcerGamingFunction` (`{7A4DDFE7-5B5D-40B4-8595-4408E0CC7F56}`): 25 methods including `GetGamingSysInfo` (5), `Set/GetGamingRgbKb` (6/7), `Set/GetGamingFanBehavior` (14/15), `Set/GetGamingFanSpeed` (16/17), `Set/GetGamingFanTable` (18/19), `Set/GetGamingKBBacklight` (20/21), `Set/GetGamingMiscSetting` (22/23), `Set/GetCPUOverclockingProfile` (24/25).
  - `BatteryControl` (`{79772EC5-04B1-4bfd-843C-61E7F77B6CC9}`): `GetBattInfoInterface` (19), `GetBatteryHealthControlStatus` (20), `SetBatteryHealthControl` (21), `GetBatteryFunctionData` (22), `SetBatteryFunctionData` (23).
  - `APGeAction` (`{61EF69EA-865C-4BC3-A502-A0DEBA0CB531}`), `APGeEvent` (`{676AA15E-6A47-4D9F-A2CC-1E6D18D14026}`), `AcerGenericMethod` (`{1EA0BC57-521E-461B-A7A9-5D36F141A82A}`), `AcerGenericEvent` (`{2E6B3CE2-6A58-4AF2-8767-4640CA8A38E3}`).
- Installed runtime: `.NET 10.0.302 SDK` and `Microsoft.WindowsDesktop.App 10.0.15` are already present on the machine. Framework-dependent builds stay small and launch fast.
- GPU driver interface: `C:\Windows\System32\nvapi64.dll` is present.
- EC port I/O driver: `C:\Windows\System32\drivers\inpoutx64.sys` is currently installed and running (installed by PredatorSense). Direct EC access opens `\\.\inpoutx64`, validates IT5570E chip ID (`0x2000 == 0x55`, `0x2001 == 0x70`), acquires `Global\Access_ISABUS.HTP.Method` around every `0x2E/0x2F` I2EC access, and restricts writes strictly to `0x1C35-0x1C3C`.
- Elevation: calling `root\wmi` Acer methods and stopping Windows services requires Administrator privileges. To avoid UAC prompts at login, the app installs an optional Windows Task Scheduler `ONLOGON` task with `HighestAvailable` privileges (the same mechanism G-Helper uses), with `requireAdministrator` manifest fallback for manual launches.
- Hardware verification gate: `SetGamingMiscSetting(0x0B)` and keyboard methods `6/7/20/21` are already proven on this laptop. Remaining WMI sub-IDs (`GetGamingSysInfo` sensor indices, `SetGamingFanBehavior`/`SetGamingFanSpeed` bitmasks, misc IDs for LCD overdrive, boot sound, USB charging, 30s keyboard timeout, MUX switch, `BatteryControl` masks, and hotkey event byte payloads) must be verified on the live PHN16-71 in Milestone 1 using a small probe CLI before wiring destructive controls or disabling Acer software.

## 4. Approaches considered

Three architectures were evaluated. Electron and WebView2 were dropped upfront because their idle browser overhead of 100+ MB directly defeats the low-resource goal.

| Approach | Summary | Trade-offs |
|---|---|---|
| 1. Single-process C# / .NET 10 tray app (G-Helper architecture) — Selected | One lightweight elevated tray application launched via an `ONLOGON` scheduled task. Directly integrates BIOS WMI, NVAPI, Windows APIs, and the ported `predator_i2ec` SMBus-D bridge in one modular codebase. | Smallest memory footprint (~15-30 MB idle in tray), instant popup on the Predator key, zero Windows service or IPC maintenance, 100% tailored to PHN16-71 BIOS V1.20. Trade-off: runs UI elevated (same as G-Helper), so fan curves and custom RGB start at user logon rather than the lock screen. |
| 2. Split Windows Service + unprivileged tray UI (OpenSense architecture) | A `LOCAL SYSTEM` background service owns WMI, NVAPI, fan curves, hotkeys, and RGB streaming; a standard-user tray UI connects over a Named Pipe. | Proper privilege separation and lock-screen execution. Trade-off: two binaries, service install/uninstall lifecycle, IPC plumbing, and ~30-50 MB combined RAM when open. |
| 3. Fork OpenSense and graft on PHN16-71 features + RaptorSense RGB + `predator_i2ec` | Start from OpenSense's C# / WinUI 3 service codebase, patch WMI payloads for PHN16-71, and port Turbo OC, Care Center calibration, EC Mode-LED, and RaptorSense-style RGB effects. | Reuses an existing UI shell and basic scaffolding. Trade-off: inherits WinUI 3's heavier footprint (~60-100 MB open) and Nitro 5 multi-model abstractions while still requiring verification or rewrites across lighting, EC I/O, OC, and PHN16-71 WMI methods. |

The user selected Approach 1. Hardware and domain logic will live in a UI-free `PredatorHelper.Core` library so a future service split remains straightforward if ever wanted.

## 5. System design

### Decisions from the user

- Full parity with PredatorSense, Acer Care Center, and Quick Access so all Acer bloatware can be removed without losing features.
- Single-process C# / .NET 10 G-Helper-style architecture (Approach 1).
- Include custom Mode-button LED control from `predator_i2ec.c` (keeping `inpoutx64` support).
- Include richer custom 4-zone keyboard RGB animations beyond PredatorSense.

### Calls made in this design (for user review)

- Repository location: place the new solution at `c:\projects\predatormodebutton\PredatorHelper\` so existing `predator_i2ec.c`, `acer_gkbd/`, and `windows/` scripts stay intact.
- UI framework: use WPF on .NET 10 with custom dark styling. On a 2560x1600 HiDPI screen, WPF gives crisp vector rendering for the live 4-zone keyboard preview and draggable fan-curve editor while keeping tray memory low by creating secondary windows on demand and releasing them when closed.
- Non-WMI third-party layers: leave Purified Voice/View (`AcerARTAIMMXService`, `AcerARTAIMMXDriverService`, `AcerPixyService`), DTS:X Ultra (`DtsApo4Service`), and Intel Killer (`KillerNetworkService`, `KAPSService`, `KNDBWM`) untouched by the primary Acer bloatware kill-switch, and expose them in a separate optional section.
- Scenario app-matching rule: match linked apps/games while the process is running (rather than strictly foreground-only), so alt-tabbing out of a game does not drop Turbo mode, GPU OC, or fans mid-session. Manual overrides in the popup stay active until the matched app exits or the user re-enables Auto.
- Fan emergency fail-safe: in Custom Curve mode, force BIOS Auto/Max automatically if CPU hits 95 C or GPU hits 86 C, and always restore BIOS Auto on sleep, hibernate, shutdown, normal exit, or unhandled exception.
- Config and driver backup paths: store settings and Acer service startup backups in `%LocalAppData%\PredatorHelper\` (`config.json`, `service-backup.json`) and optional backed-up `inpoutx64.sys` in `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`.
- Ownership and precedence across Scenarios and Thermal Modes:
  - Global hardware settings: `80% Limit`, `USB Charge`, `Boot Sound`, `30s KB Timeout`, `LCD Overdrive`, `BlueLight Shield`, `Auto-60Hz on battery`, and the `Mode-Button LED` per-mode preset table (`Eco`/`Quiet`/`Balanced`/`Performance`/`Turbo` -> preset code + flash-free effect) live globally in `config.json`.
  - Per-thermal-mode defaults: `GPU OC` clock offsets (defaulting to `+100 MHz core / +200 MHz VRAM` on Turbo, `0 / 0` on others) live per thermal mode as the baseline.
  - Per-Scenario overrides: each Scenario (`Daily Use`, `Gaming`, `Quiet`, or custom) stores its AC thermal mode, DC thermal mode, fan mode (`Auto | Max | Custom` plus optional custom CPU/GPU curve), optional GPU OC override, keyboard lighting preset (Hardware or Software), optional display refresh override, Windows Key Lock, and linked `.exe` list.
  - Auto-switching and ties: Scenarios are ordered by priority in the Scenarios window; the first Scenario with a matching running process wins while that process stays alive, and when all linked processes exit the app restores the user's last manually selected base Scenario (defaulting to `Daily Use`). Pressing the physical Mode button or picking a mode in the popup applies a temporary thermal-mode override inside the active Scenario (keeping Scenario lighting, refresh rate, and WinLock intact) until AC/DC state changes, a new Scenario activates, or the user resets it.
- Keyboard lighting ownership (BIOS WMI vs. EC `F2`/`0xC2`): Hardware mode (BIOS WMI static 4-zone colors or the 5 Pulsar effects) and Software mode (EC `F2` + `0xC2` live animations) are mutually exclusive active modes. Quick color swatches and Pulsar effect choices in the popup or Scenarios write via BIOS WMI so they survive reboot and still work if `inpoutx64` is disabled; choosing any live Software animation switches the engine to EC `F2`/`0xC2` streaming, which automatically re-applies on startup, unlock, display wake, and mode changes. The brightness slider scales whichever layer is active.
- User-mode CPU telemetry (no `WinRing0` / extra MSR driver): keep monitoring strictly user-mode (`GetGamingSysInfo`, PDH/Performance Counters, NVAPI, Windows Battery/WMI) and never ship a `WinRing0`-style MSR kernel driver (which triggers anti-cheat blocks and Windows Defender / vulnerable driver blocklists). CPU clocks come from PDH processor performance counters, and Milestone 1 verifies whether `GetGamingSysInfo` exposes CPU package watts; if BIOS WMI does not report CPU watts, the Monitoring window displays `N/A (user-mode)` rather than adding a second kernel driver.
- BlueLight Shield mechanism: Milestone 1 checks whether Acer Quick Access (`AcerQAAgent`) relies on a BIOS/WMI call or Windows APIs. Absent a dedicated BIOS WMI hook, `DisplayController` toggles a warm color-temperature curve via Windows Night Light or `SetDeviceGammaRamp` with a 3-step warmth selector (Low / Medium / High) and restores the original ramp on sleep, display change, exit, or crash.
- Physical Mode button and Battery Calibration discovery in Milestone 1: Milestone 1 tests both while `AASSvc` is stopped. For the Mode button, if the EC switches modes autonomously, `AcerHotkeyWatcher` observes `EC 0x54` / WMI and syncs OSD, Mode-LED, fan curve, and GPU OC; if the EC only fires an `APGeEvent` / `AcerGenericEvent` notification without changing `EC 0x54`, `AcerHotkeyWatcher` cycles the thermal mode (`Eco -> Quiet -> Balanced -> Performance -> Turbo` on AC, omitting `Turbo` on battery) to match stock behavior. For Battery Calibration, if `BatteryControl` executes the cycle inside EC/BIOS autonomously, PredatorHelper triggers and polls it; if Care Center orchestrates stages in user space, `BatterySmartMonitor` runs the multi-stage state machine (temporarily lifting the 80% cap, restoring it when done or cancelled).

### Module layout

```
PredatorHelper/
  PredatorHelper.sln
  src/
    PredatorHelper.Core/          # UI-free hardware backends, engines, config, interfaces
      Hardware/
        Wmi/                      # AcerWmiTransport, AcerGamingWmi, AcerBatteryWmi, AcerHotkeyWatcher
        Ec/                       # InpoutPortIo, It5570EcClient, ModeLedController, FastKeyboardRgbDriver
        Gpu/                      # NvApiController (Turbo +100/+200 OC, GPU telemetry, Optimus info)
        System/                   # DisplayController, PowerPlanWatcher, BatterySmartMonitor,
                                  # AcerServiceManager, TaskSchedulerHelper, WindowsKeyFilter
      Services/                   # FanCurveEngine, RgbAnimationEngine (+ IRgbEffect plugins),
                                  # ScenarioEngine, AppConfigStore
    PredatorHelper.Probe/         # Elevated CLI for Milestone 1 live WMI/EC/NVAPI verification
    PredatorHelper.App/           # WPF .NET 10 tray app, compact main popup, on-demand sub-windows, OSD
  tests/
    PredatorHelper.Tests/         # xUnit tests for WMI bit-packing, EC write whitelist, fan curves,
                                  # scenarios, RGB frame math, and service backup/restore
```

### UI structure and workflow

The app starts minimized to the system tray (single-instance mutex `Local\PredatorHelper_SingleInstance`; re-launching or pressing the Predator key brings the popup forward).

#### 1. Compact main tray popup (~420x620 logical px, anchored above the tray, closes on Esc or focus loss)

- Header: live compact stats (`CPU temp / RPM | GPU temp / RPM | Battery %`), active Scenario dropdown, Settings button.
- Performance Mode: 5-button segmented control (`Eco | Quiet | Balanced | Performance | Turbo`), showing AC/DC indicator and Turbo OC badge. Turbo is disabled with an "AC required" tooltip on battery.
- Fans: quick `Auto | Max | Custom` toggle plus a button opening Fans & GPU OC.
- Display & GPU: refresh rate quick switch (`60 Hz | 165 Hz | Auto`), GPU/MUX mode selector, LCD Overdrive toggle, BlueLight Shield toggle.
- Lighting: brightness slider (0-100%), active effect selector, quick color swatches, Mode-LED status chip, plus a button opening RGB Studio.
- Battery & Hardware: `80% Limit`, `USB Charge`, `Boot Sound`, and `30s KB Timeout` toggles.
- Footer: direct buttons for `Monitoring & Health`, `Scenarios`, and `Acer Services`.
- Conflict banner: appears only when conflicting Acer services (`AASSvc`, `AcerLightingService`, `AcerCCAgentSvis`) are detected running, linking straight to the Acer Services panel.

#### 2. On-demand secondary windows (disposed on close so idle tray RAM stays minimal)

- Fans & GPU OC: dual interactive CPU/GPU fan-curve graphs (5-8 draggable points, hysteresis slider, emergency temp display, apply/test), fixed manual speed sliders, and per-mode GPU core/VRAM clock offset inputs (defaulting to +100 / +200 MHz on Turbo, 0 / 0 otherwise).
- RGB Studio: live 4-zone keyboard + Mode-button visual preview with three tabs:
  - Hardware (Boot-Persistent): per-zone color pickers + 5 BIOS Pulsar effects (Breathing, Neon, Wave, Shifting, Zoom, speed 1-9, direction) saved via WMI.
  - Software Effects: effect gallery and controls for Gradient/Rainbow Wave, Breathing/Pulse, Sparkle/Strobe, Custom Keyframe Timeline editor, Audio Visualizer (WASAPI loopback), Typing Reactive (WH_KEYBOARD_LL timing pulse only), Temp Reactive, Battery Bar, and Screen Ambient Sync (DXGI Desktop Duplication), plus FPS cap (15-30 FPS) and auto-pause-on-battery option.
  - Mode-Button LED: per-mode preset selector across the 128-entry palette (with named swatches matching `predator_i2ec.c`), flash-free effect selector (Static / Breathing / Cycle + speed 0-9), and restore-stock-on-exit option.
- Scenarios & Hotkeys: add/edit/delete Scenarios, bind `.exe` triggers, configure AC/DC default modes, toggle OSD toast on Mode-key press, toggle Windows Key Lock per scenario.
- Monitoring & System Health: live sensor readouts and rolling mini-charts, battery design vs. full-charge capacity, wear %, cycle count, Battery Calibration trigger (with clear explanation of how Acer's calibration cycle behaves), and NVMe SMART health readout.
- Acer Services & Bloatware Cleanup:
  - Acer Bloatware group: lists `AASSvc`, `ASMSvc`, `AcerLightingService`, `AcerCCAgentSvis`, `AcerQAAgentSvis`, `AcerDIAgentSvis`, `AcerServiceSvc`, `AcerDeviceEnablingServiceV2`, `PredatorSenseLauncher` task, and running PredatorSense/Care Center/Quick Access user processes, with Stop & Disable All (backing up original startup types first) and Restore Original State.
  - EC Driver Safety (`inpoutx64.sys`): shows live driver status, lets the user back up the signed `inpoutx64.sys` before uninstalling PredatorSense, and provides one-click service re-registration if PredatorSense's uninstaller removes it.
  - Optional Third-Party / Audio & Network group: separately lists Purified Voice/View, DTS:X Ultra, and Killer Network services (untouched by the Acer kill-switch) with individual toggles.

### Key behavioral details

- SMBus-D coordination and fast RGB streaming: `It5570EcClient` reuses `predator_i2ec.c`'s SMBus-D synchronization (acquire `Global\Access_ISABUS.HTP.Method`, wait for quiet window / non-busy `HOSTA`, never interleave with the EC's 1 Hz `0x4D` temp sensor poll). Consecutive bus errors trigger exponential backoff and pause software streaming instead of stalling the bus. Software RGB automatically pauses on lock screen (`SessionSwitch`), display sleep, or brightness = 0%, and resumes on unlock.
- Mode-button LED + Software RGB interaction: setting a custom Mode-button preset (`0xCD`) triggers the hardware flash across the button and keyboard. After a mode change, `ModeLedController` waits ~200 ms to apply the custom button preset, and `RgbAnimationEngine` yields for ~600 ms before resuming keyboard frames so the keyboard immediately returns to the active animation.
- Graceful EC fallback: if `inpoutx64` is absent or disabled (for example, to satisfy a strict kernel anti-cheat), `It5570EcClient` reports unavailable; all WMI hardware controls, fan curves, GPU OC, 80% battery limit, and BIOS WMI keyboard lighting keep working normally while EC-only controls show a status badge.
- OSD toast: a tiny borderless click-through popup (bottom-center or top-right) briefly displays the new mode/scenario when triggered by the physical Mode button, then closes itself after 1.5 seconds.

### Verification steps

1. Milestone 1 — Live Hardware Probe (`PredatorHelper.Probe`): before building the UI or disabling Acer software, run elevated read/write probes on this PHN16-71 to confirm exact WMI payloads and responses for every hardware control: thermal modes, fan behavior/speed/RPMs, `GetGamingSysInfo` temperatures and whether CPU package watts are exposed, misc toggles (overdrive, boot sound, USB charging, 30s KB timeout, MUX, BlueLight Shield), `BatteryControl` 80% limit and calibration execution model, `AcerGenericEvent`/`APGeEvent` key codes and Mode-button behavior while `AASSvc` is stopped, NVAPI +100/+200 OC apply/reset, and EC SMBus-D keyboard + Mode-LED throughput.
2. Automated unit tests (`PredatorHelper.Tests`): cover WMI bit-packing/unpacking, EC register write whitelist enforcement, fan-curve interpolation/hysteresis/emergency-override, scenario switching precedence, RGB frame math, and Acer service backup/restore state transitions.
3. Full migration validation: use the built-in Stop & Disable All Acer Services button (without uninstalling yet), reboot, confirm every feature works with zero Acer processes running, verify idle working set (~15-30 MB) and idle CPU (<0.5%), and only then proceed with uninstalling PredatorSense and Care Center.

## 6. Left to the builder

- Choice of minimal libraries vs. direct Win32/COM interop for WASAPI loopback audio capture, DXGI Desktop Duplication, and WMI COM calls (bias toward minimal dependencies and low RAM).
- Visual polish details (exact colors, spacing, icons, animations) within the compact dark G-Helper tray aesthetic.
- Exact WMI sub-command byte constants confirmed during Milestone 1's live probe run.
- Milestone breakdown and task sequencing inside the implementation plan.
