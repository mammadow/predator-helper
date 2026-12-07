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

1. Launch `PredatorHelper.exe` elevated (Administrator UAC) and open **Acer Services**.
2. Click **Backup inpoutx64.sys** first. This copies `C:\Windows\System32\drivers\inpoutx64.sys` to `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`.
3. Click **Disable Conflicting Services (Backup First)**. This saves original service startup types to `%LocalAppData%\PredatorHelper\service-backup.json` and stops/disables Acer control services (`AASSvc`, `ASMSvc`, `AcerLightingService`, `AcerCCAgentSvis`, `AcerQAAgentSvis`, `AcerDIAgentSvis`, `AcerServiceSvc`, `AcerDeviceEnablingServiceV2`), leaving Purified Voice/View, DTS:X Ultra, and Killer Network in the separate **Optional Audio / AI / Network Services** section.
4. Reboot and confirm Predator key, modes, fan curves, and keyboard RGB work as expected. Use **Restore Original State** anytime if needed.
5. Only after confirming parity should you uninstall PredatorSense. If the uninstaller removes `inpoutx64.sys`, click **Recover & Register inpoutx64** in **Acer Services** to restore and re-register the kernel driver service (`AUTO_START`).

## Paths

- Config & Acer service backup: `%LocalAppData%\PredatorHelper\config.json`, `%LocalAppData%\PredatorHelper\service-backup.json`
- Optional backed-up EC driver: `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`
