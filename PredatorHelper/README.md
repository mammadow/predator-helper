# PredatorHelper

Lightweight `.NET 10` WPF system-tray utility built for the **Acer Predator Helios Neo 16 (PHN16-71)** (BIOS V1.20, Intel Core i9-13900HX, NVIDIA RTX 4070 Laptop GPU + Intel UHD, ITE `IT5570E` EC `0x5570`). It replaces Acer's background stack (PredatorSense, Care Center, Quick Access) with direct BIOS WMI, NVAPI, Windows APIs, and `inpoutx64` SMBus-D EC control derived from `predator_i2ec.c` (GPL-2.0).

> Note: Root [README.md](../README.md) documents the original Linux/Windows EC reverse-engineering notes and `predator_i2ec` CLI tool.

## Features & PHN16-71 Parity

- **Performance Modes & Physical Mode Key Sync:** Supports Eco, Quiet, Balanced, Performance, and Turbo via `AcerGamingFunction` WMI (`0x0B`), separates saved AC/DC defaults, disables Turbo on battery, and syncs physical Mode-button transitions (via EC `0x0554` polling with WMI fallback) to GPU OC, tray icon color, and a 1.5 s click-through OSD toast.
- **Per-Mode NVIDIA GPU OC:** Applies NVAPI core/VRAM clock offsets (`+100 / +200 MHz` default on Turbo, `0 / 0` stock, clamped safely to `-200..+250` / `-500..+500 MHz`).
- **Fans & Custom Curves:** Supports Auto, Max, manual CPU/GPU sliders, and 5–8 point custom curves (`30..100 °C`, `0..100%`) with hysteresis and emergency auto-restore at `95 °C` CPU / `86 °C` GPU, sleep, exit, or unhandled crash.
- **4-Zone Keyboard RGB & Mode-Button LED:**
  - **Hardware (WMI):** Static 4-zone colors, brightness `0..100%`, and Static + 5 dynamic Pulsar effects (`Breathing`, `Neon`, `Wave`, `Shifting`, `Zoom`). (Keyboard timeout config field `KeyboardTimeout30s` is persisted in `config.json` without an unverified WMI write.)
  - **Software (EC SMBus-D Page `F2` / `0xC2`, 5–30 FPS):** Gradient Wave, Rainbow Wave, Breathing, Sparkle, Custom Keyframe Timeline, Audio Visualizer (WASAPI loopback), Typing Reactive (`WH_KEYBOARD_LL` timing only), Temp Reactive, Battery Bar, and Screen Ambient Sync (DXGI Desktop Duplication). Automatically pauses on battery (configurable), lock screen, display sleep, or SMBus backoff.
  - **Mode-Button LED (`0xCD`):** Full 128-entry hardware palette + named presets and flash-free Static / Breathing / Color Cycle effects per thermal mode.
- **Monitoring, Battery & Storage Health:** Live CPU/GPU/fan telemetry (`N/A (user-mode)` for CPU package watts—never installs `WinRing0`), 60-sample rolling sparklines, 80% charge limit, firmware Battery Calibration start/poll/cancel, and NVMe SMART drive status.
- **Scenarios & Hotkeys:** Priority-ordered profiles triggered by running `.exe` names, per-scenario display refresh override (dynamically queried from the display driver, e.g. `60` / `165 Hz` + auto-60 Hz on battery), Blue Light gamma warmth (`Off`/`Low`/`Medium`/`High`), Windows Key Lock, and Predator key trigger (`MakeCode 0x0075`, `Flags 0x0002`).

## Using PredatorHelper

Left-click the tray icon (its color matches the active mode) to open the quick panel. Everything you use daily lives there; the five tiles at the bottom open the detailed editors.

- **Quick panel:** live CPU/GPU/fan/battery tiles, the five performance modes (press **1–5** while the panel is open), fan presets, keyboard lighting on/off with brightness and quick colors, refresh rate, blue light, 80% charge limit, and Start with Windows. **Esc** hides it.
- **Fans & GPU:** pick **Auto**, **Max**, **Curve** (drag points on the temperature → speed charts) or **Fixed** (constant CPU/GPU speeds, 20% minimum), plus per-mode GPU clock offsets (the editor opens on the active mode). The overheat safety (fans to 100% at 95 °C CPU / 86 °C GPU) covers both Curve and Fixed.
- **RGB Studio:** hardware static zones (with set-all colors and *Copy zone 1 to all*), firmware effects, software effects, a live preview that shows unsaved colors as you edit, and Mode button LED colors per mode. Edits to several modes are saved together.
- **Scenarios:** per-game profiles. Pick a game from **running apps** or **Browse…** for its `.exe`; the list order is the priority when several games run. **Use now** activates a scenario immediately.
- **Monitor:** sensors with 60 s history, battery health and calibration, SSD health.
- **Services:** the three-step PredatorSense migration described below.

Editor windows share the same behavior: changes are held until **Save & Apply** (or **Ctrl+S**), an *Unsaved* badge and **Revert** show pending edits, **Esc** closes, and closing with pending edits asks to save, discard or keep editing. Changes made elsewhere (tray, Mode key) never overwrite edits in progress, and saving only writes what that window edits. Edits stay with the scenario shown in the window even if a game switches scenarios meanwhile. Exiting from the tray with unsaved edits asks whether to save them first. Destructive actions such as deleting a scenario, disabling services or starting calibration ask for confirmation first.

### Try it without the laptop

```powershell
.\PredatorHelper.exe --simulate
```

`--simulate` (alias `--preview`) runs the full UI on simulated hardware: no WMI, EC, NVAPI, display, service or scheduled-task changes. Config, backups and logs go to `%TEMP%\PredatorHelper-Simulated`, never to your real settings. The quick panel shows a *SIMULATED* badge and the tray tooltip says *Simulated*. To skip the UAC prompt in simulation, set `$env:__COMPAT_LAYER = "RunAsInvoker"` in that PowerShell session first.

## Build, Test & Publish

Requires `.NET 10` SDK (`net10.0-windows`) on Windows x64:

```powershell
# Debug / Release build
dotnet build .\PredatorHelper\PredatorHelper.sln --no-incremental
# Build and test Release configuration (no live hardware or OS mutations)
dotnet build .\PredatorHelper\PredatorHelper.sln -c Release --no-incremental
dotnet test .\PredatorHelper\PredatorHelper.sln -c Release --no-build --blame-hang-timeout 30s

# Framework-dependent Release publish
dotnet publish .\PredatorHelper\src\PredatorHelper.App\PredatorHelper.App.csproj -c Release -r win-x64 --no-self-contained
```

Published binaries land under `PredatorHelper\src\PredatorHelper.App\bin\Release\net10.0-windows\win-x64\publish\PredatorHelper.exe` (and `...\net10.0-windows\PredatorHelper.exe` for standard Release builds). Launching with `--minimized` starts directly in the system tray (used by the elevated `ONLOGON` scheduled task).

## Safe Reversible Migration from PredatorSense

1. Launch `PredatorHelper.exe` elevated (Administrator UAC) and open **Services** from the quick panel.
2. **Step 1, Keep the EC driver:** click **Back up driver**. This copies `C:\Windows\System32\drivers\inpoutx64.sys` to `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`.
3. **Step 2, Stop conflicting Acer services:** click **Back up & disable…** and confirm. This saves original service startup types to `%LocalAppData%\PredatorHelper\service-backup.json` and stops/disables Acer control services (`AASSvc`, `ASMSvc`, `AcerLightingService`, `AcerCCAgentSvis`, `AcerQAAgentSvis`, `AcerDIAgentSvis`, `AcerServiceSvc`, `AcerDeviceEnablingServiceV2`). Each row shows what the service does and its state. Purified Voice/View, DTS:X Ultra, and Killer Network stay untouched under **Step 3, Optional extras**, where each can be switched on or off on its own.
4. Reboot and confirm Predator key, modes, fan curves, and keyboard RGB work as expected. Use **Restore Acer services…** anytime if needed.
5. Only after confirming parity should you uninstall PredatorSense. If the uninstaller removes `inpoutx64.sys`, click **Recover driver…** in Step 1 to restore and re-register the kernel driver service (`AUTO_START`).

## Paths

- Config & Acer service backup: `%LocalAppData%\PredatorHelper\config.json`, `%LocalAppData%\PredatorHelper\service-backup.json`
- Optional backed-up EC driver: `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`
- Diagnostic and crash log: `%LocalAppData%\PredatorHelper\logs\PredatorHelper.log` (rotated to `PredatorHelper.previous.log` when it grows large). Attach it when reporting a problem.
- Simulation sandbox: `%TEMP%\PredatorHelper-Simulated` (config, backups, and `logs\`)
