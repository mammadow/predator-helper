# PredatorHelper

Lightweight `.NET 10` WPF system-tray utility built for the **Acer Predator Helios Neo 16 (PHN16-71)** (BIOS V1.20, Intel Core i9-13900HX, NVIDIA RTX 4070 Laptop GPU + Intel UHD, ITE `IT5570E` EC `0x5570`). It replaces Acer's background stack (PredatorSense, Care Center, Quick Access) with direct BIOS WMI, NVAPI, Windows APIs, and `inpoutx64` SMBus-D EC control derived from `predator_i2ec.c` (GPL-2.0).

> Downloads, screenshots and the compatibility table are in the [repo README](../README.md). The EC findings this app is built on are in [docs/ec-research.md](../docs/ec-research.md), and the Linux/Windows command-line tool is documented in [docs/predator_i2ec.md](../docs/predator_i2ec.md).

## Features & PHN16-71 Parity

- **Performance Modes & Physical Mode Key Sync:** Supports Eco, Quiet, Balanced, Performance, and Turbo via `AcerGamingFunction` WMI (`0x0B`), separates saved AC/DC defaults, disables Turbo on battery, and syncs physical Mode-button transitions (via EC `0x0554` polling with WMI fallback) to GPU OC, tray icon color, and a 1.5 s click-through OSD toast.
- **Mode key behavior:** the same choice as PredatorSense's *Mode switch key behavior*, under *Scenarios & settings → Global preferences → Mode key*. **Mode Cycle Switching** (the default) moves to the next mode on each press: Quiet → Balanced → Performance → Turbo on AC, as PredatorSense does, and Eco → Quiet → Balanced → Performance on battery. **Turbo On/Off** switches to Turbo, and the next press goes back to the mode you were in before. Turbo needs AC power, so on battery Performance takes its place, the same way scenarios fall back to Performance. The firmware only reports the key press (Acer's `APGeEvent`, `07 05 …`) and doesn't change the mode itself. While Acer's services are running (`AcerHardwareService` and `AcerAgentService`), they switch the mode by PredatorSense's own setting and PredatorHelper only follows the change. Once they're stopped, PredatorHelper handles the key itself, so it keeps working.
- **Per-Mode NVIDIA GPU OC:** Applies NVAPI core/VRAM clock offsets (`+100 / +200 MHz` default on Turbo, `0 / 0` stock, clamped safely to `-200..+250` / `-500..+500 MHz`).
- **Fans & Custom Curves:** Supports Auto, Max, manual CPU/GPU sliders, and 5–8 point custom curves (`30..100 °C`, `0..100%`) with hysteresis and emergency auto-restore at `95 °C` CPU / `86 °C` GPU, sleep, exit, or unhandled crash.
- **4-Zone Keyboard RGB & Mode-Button LED:**
  - **Hardware (WMI):** Static 4-zone colors, brightness `0..100%`, and Static + 5 dynamic Pulsar effects (`Breathing`, `Neon`, `Wave`, `Shifting`, `Zoom`).
  - **Color correction (PHN16-71):** On by default. Picked colors are converted to the bytes that make the keys show them (raw `#FFFFFF` shows light blue; the keyboard's white is `#FFB770`), and the preview shows how the keys really look. Turn it off in RGB Studio to send the exact bytes you pick. Other models always get the raw bytes. Measurements: [`docs/keyboard-color-calibration.md`](../docs/keyboard-color-calibration.md).
  - **Software (WMI `SetGamingRgbKb`, 1–10 FPS):** Gradient Wave, Rainbow Wave, Breathing, Sparkle, Custom Keyframe Timeline, Audio Visualizer (WASAPI loopback), Typing Reactive (`WH_KEYBOARD_LL` timing only), Temp Reactive, Battery Bar, and Screen Ambient Sync (DXGI Desktop Duplication). Automatically pauses on battery (configurable), lock screen or display sleep. Each frame sends only the zones that changed (about 10 ms a zone). The firmware shows about 10 zone colour changes a second, so 10 FPS is the cap. Frames used to go straight to the EC's SMBus-D host, which the EC firmware drives too; those writes raced the firmware and left the numpad zone without its blue until a full shutdown, so they go over WMI now and the firmware does the bus work.
  - **Mode-Button LED:** per thermal mode, one of the 128 firmware presets (named presets included) or any **custom RGB colour** with brightness `0..100%`. Presets and the custom colour take the flash-free Static / Breathing / Color Cycle effects; breathing uses the custom colour, while the chip's own Color Cycle always plays its fixed colours. A custom colour goes straight to the button's own colour store (SMBus-D page `F281`, brightness `F881`) and shows with no flash. The button has no WMI call, so its writes still go to the EC directly; they wait for a quiet bus, and keyboard frames are held while one is on its way, so the two never overlap. Whenever the thermal mode is set, even to the mode it already has, the EC plays its preset flash, which ends about 1.5 s later by putting its stock preset back. PredatorHelper writes the custom colour again 2 s after the change (it shows within about a second of that, once the bus is quiet). A non-stock preset can only be set with the firmware's preset command (`0xCD`), which flashes the button and keyboard once each time it's applied; stock colours are left to the firmware, so they add no flash. The button isn't colour-matched yet: it shows colours warmer than the screen, and white comes out as a warm white.
- **Monitoring, Battery & Storage Health:** Live CPU/GPU/fan telemetry (CPU package power shows *Not available*: reading it needs a kernel driver such as `WinRing0`, which PredatorHelper never installs), 60-sample rolling sparklines, 80% charge limit, firmware Battery Calibration start/poll/cancel, and NVMe SMART drive status. With no window open, temperatures are read every 10 s for the tray tooltip (every 2 s while a fan curve, fixed fan speeds or the temperature lighting effect needs them), and the battery level is read without WMI. CPU load, GPU clocks, battery details and SSD health are read only while the quick panel or Monitor shows them. A sleeping NVIDIA GPU shows as *Asleep* and is never woken to read it.
- **PredatorSense switches:** Power-off USB charging (stops at 10, 20 or 30 % battery), LCD overdrive, keyboard backlight off after 30 s, boot animation and sound, and GPU mode (Optimus, Discrete only, Automatic Selection; applied at the next restart, with a *Restart now / Later* prompt). The firmware stores these, so PredatorHelper shows what the laptop reports, writes only the switches you change, and never pushes its own defaults at startup. The WMI calls are listed in [`docs/firmware-switches.md`](../docs/firmware-switches.md).
- **Scenarios & Hotkeys:** Priority-ordered profiles triggered by running `.exe` names, per-scenario display refresh override (dynamically queried from the display driver, e.g. `60` / `165 Hz` + auto-60 Hz on battery), Blue Light gamma warmth (`Off`/`Low`/`Medium`/`High`), Windows Key Lock, and Predator key trigger (`MakeCode 0x0075`, `Flags 0x0002`).
- **Sound mode (TrueHarmony):** each scenario can switch DTS:X Ultra to Music, Movies, Voice, Strategy, RPG, Shooter, Custom Audio or Automatic, as PredatorSense's *Scenario → Advanced* does. PredatorHelper calls the same DTS client library Acer's service uses (`DtsApoAppWin32DLL.dll`, from the `predatorservice` driver package), loads it only from that admin-only DriverStore folder after checking its Microsoft catalog signature, and reads the mode back after each change. DTS processes the laptop's speakers and 3.5 mm jack; HDMI and USB outputs ignore it, and the editor says so. Without the DTS service the choice is greyed out.
- **In-game overlay:** **Ctrl + Predator key** shows a small click-through card over your game with the mode, the game's frame rate (green from 60 FPS, amber from 30, red below), its frame time and 1% low (once about 50 frames have been seen), CPU and GPU temperature, load and clock, GPU power, memory, fan speeds and, on battery, the charge level and drain. The *Compact strip* layout shrinks it to one line with the frame rate and both temperatures, and it comes in *Small*, *Normal* and *Large* sizes. The plain Predator key still opens the quick panel. The card is an ordinary window on top, and the frame rate comes from a Windows event-tracing session on the DXGI and Direct3D 9 *Present* events (as PresentMon counts them), so nothing is injected into or hooked inside the game. The session runs only while the overlay shows the frame rate. DirectX games show a number within about a second of the overlay opening; Vulkan and OpenGL games may show `--` unless the graphics driver presents them through DXGI. The card shows over borderless and windowed games; a game in exclusive fullscreen draws over it. Layout, size, corner, opacity, the FPS counter and the hotkey are under *Scenarios & settings → Global preferences → In-game overlay*, where **Show / hide overlay** previews the saved look. While PredatorSense's own overlay takes that key (Acer's services running), PredatorHelper leaves it alone; the quick panel's **Overlay** tile, the tray menu and the Monitor window open the overlay either way.
- **Quick cleanup:** the Monitor window measures and clears temporary files older than a day, the caches of Edge, Chrome, Brave and Firefox (web caches and shader caches only; sign-ins, history and bookmarks stay), and the Recycle Bin, after a confirmation that lists the sizes. A running browser is skipped, files in use are left alone, and links and junctions are never followed: every file is opened and checked to be inside its folder before it's deleted.
- **BIOS & updates:** the Monitor window shows the model and the BIOS version, vendor and date, and links to Acer's support site and to Windows Update's optional updates. PredatorHelper itself never downloads, flashes or installs drivers or firmware. PredatorSense's *Boot logo* isn't offered: the firmware parses that file before Windows starts, so a bad image could stop the laptop from booting ([details](../docs/predatorsense-remaining-features.md#5-boot-logo-customization)).

## Using PredatorHelper

Left-click the tray icon, a fan in the active mode's color, to open the quick panel. The modes use PredatorSense's colors: white Quiet, blue Balanced, purple Performance, magenta Turbo and mint Eco. On a light taskbar the fan gets a dark edge so white and mint stay visible. Everything you use daily lives there; the tiles at the bottom open the detailed editors and show or hide the in-game overlay.

- **Quick panel:** live CPU/GPU/fan/battery tiles, the five performance modes (press **1–5** while the panel is open), fan presets, keyboard lighting on/off with brightness and quick colors, refresh rate, blue light, 80% charge limit, and Start with Windows. **Esc** hides it.
- **Fans & GPU:** pick **Auto**, **Max**, **Curve** (drag points on the temperature → speed charts) or **Fixed** (constant CPU/GPU speeds, 20% minimum), plus per-mode GPU clock offsets (the editor opens on the active mode). The overheat safety (fans to 100% at 95 °C CPU / 86 °C GPU) covers both Curve and Fixed.
- **RGB Studio:** hardware static zones (with set-all colors and *Copy zone 1 to all*), firmware effects, software effects, a live preview that shows unsaved colors as you edit, and Mode button LED colors per mode (a preset or a custom color, with brightness for the custom color). Edits to several modes are saved together.
- **Scenarios & settings:** per-game profiles. Pick a game from **running apps** or **Browse…** for its `.exe`; the list order is the priority when several games run. **Use now** activates a scenario immediately. Each scenario can also set the DTS:X Ultra sound mode. The *Global preferences* card in that window holds the PredatorSense switches, GPU mode, Mode key and in-game overlay settings; a switch the firmware doesn't answer for is greyed out.
- **Monitor:** sensors with 60 s history, battery health and calibration, SSD health, Quick cleanup, the BIOS version with update links, and an **In-game overlay** button.
- **In-game overlay:** **Ctrl + Predator key**, the **Overlay** tile, **In-game overlay** in the tray menu, or the button in Monitor or Scenarios shows or hides it.
- **Services:** the three-step PredatorSense migration described below.
- **Updates:** **Check for Updates…** in the tray menu (or **Check for updates** under *Scenarios & settings → Global preferences*) asks GitHub for the latest release. If there's a newer one, **Update now** downloads the zip that matches your copy, checks it against the release's `SHA256SUMS.txt`, swaps the files in place and restarts PredatorHelper. Settings live in `%LocalAppData%\PredatorHelper`, so they're kept. A failed download or checksum changes nothing, and if a file can't be replaced the old ones are put back. Development builds and `--simulate` only link to the release page. PredatorHelper only contacts GitHub when you click it; the request carries nothing but the app version.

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

# Self-contained single-file publish (no .NET runtime needed on the target PC).
# WPF's native *_cor3.dll files stay next to PredatorHelper.exe; don't add
# -p:IncludeNativeLibrariesForSelfExtract=true, which unpacks them to a user-writable %TEMP% folder.
dotnet publish .\PredatorHelper\src\PredatorHelper.App\PredatorHelper.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true

# The Start with Windows launcher (MinGW-w64). Copy PredatorHelperLauncher.exe next to PredatorHelper.exe;
# without it, Start with Windows runs PredatorHelper.exe directly.
mingw32-make -C .\PredatorHelper\src\PredatorHelper.Launcher test
```

The version comes from `PredatorHelper/Directory.Build.props`; local builds are tagged `-dev`. Pass `-p:Version=1.2.3` to override it. Pushing a `v*` tag runs the release workflow, which builds, tests and publishes both packages plus the `predator_i2ec` binaries to a GitHub release.

Published binaries land under `PredatorHelper\src\PredatorHelper.App\bin\Release\net10.0-windows\win-x64\publish\PredatorHelper.exe` (and `...\net10.0-windows\PredatorHelper.exe` for standard Release builds). Launching with `--minimized` starts directly in the system tray. The elevated `ONLOGON` scheduled task runs `PredatorHelperLauncher.exe --minimized` from the same folder: a small native program that starts `PredatorHelper.exe` with the user's `DOTNET_*`, `COMPlus_*` and `CORECLR_*` variables removed and `PATH` and the `ProgramFiles` variables taken from the system environment, then waits for it. Those variables would otherwise let any program running as the user load code into the elevated app. Tasks registered by older versions are moved to the launcher the next time PredatorHelper starts.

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

## Troubleshooting

- **It warns that this laptop isn't supported, or that the BIOS is untested.** At startup PredatorHelper reads the model and BIOS version (`Win32_ComputerSystem`, `Win32_BIOS`; the same values `msinfo32` shows) before it touches the firmware. An Acer PHN16-71 with BIOS V1.20 starts without a prompt. A PHN16-71 with another BIOS gets a short notice with **Continue** as the default. Any other model, or a model it can't read, gets a warning that the EC layout may differ, with **Exit** as the default and **Continue at my own risk** as the alternative. Continuing is remembered for that model and BIOS (`Global.AcknowledgedHardwareId` in `config.json`), so you're asked again only after a BIOS update or on another laptop; choosing **Exit** isn't remembered. To be asked again, set that value to `null`. `--simulate` skips the check.
- **Nothing happens when I start it.** The small `win-x64` package needs the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0); the `self-contained` package doesn't. Only one copy runs at a time: starting it again opens the quick panel of the copy already in the tray.
- **The mode, fans or Mode LED change back on their own.** PredatorSense's services are still running and override PredatorHelper. The quick panel then shows *Acer services are fighting for control*; click **Fix…** and follow the [migration steps](#safe-reversible-migration-from-predatorsense).
- **The keyboard or Mode LED shows the wrong colour.** Switch the performance mode once; the firmware re-sends its preset. If the keyboard stays dark, pick a static colour in **RGB Studio**.
- **My settings were reset.** If `config.json` can't be read, PredatorHelper renames it to `config.json.corrupt` (same folder) and starts with defaults, so the old file is still there to compare.
- **Anything else.** The log at `%LocalAppData%\PredatorHelper\logs\PredatorHelper.log` records crashes and startup errors, and each run starts with a line giving the app version, the laptop model and BIOS version, and the Windows build. Attach it to a [bug report](https://github.com/mammadow/predator-helper/issues/new/choose).

## Uninstall

1. In the quick panel, turn off **Start with Windows**. This removes the `\PredatorHelper\PredatorHelperAutoStart` scheduled task.
2. If you disabled Acer's services, open **Services** and click **Restore Acer services…**.
3. Exit from the tray menu. The fans return to firmware Auto.
4. Delete the app folder (`C:\Program Files\PredatorHelper` if you followed the install steps), `%LocalAppData%\PredatorHelper` (settings and logs) and `%ProgramData%\PredatorHelper` (driver backup).
