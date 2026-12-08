# predator_i2ec: command-line tool for Linux and Windows

`predator_i2ec.c` is a single-file C tool for the PHN16-71. It reads the current thermal
mode from the EC, switches modes, gives the Mode button any of its 128 preset colours per
mode (`--led-daemon`), switches the button between static, breathing and colour cycle without
a flash (`--led-effect`), and sets any RGB colour on the 4-zone keyboard (`--kbd-rgb`).
The same source builds on Linux (gcc) and Windows (MinGW-w64).

How it works, and what was measured to get there, is in [EC research](ec-research.md).

> **Use at your own risk.** The tool reads EC memory and writes to the EC's SMBus
> host registers to talk to the lighting controller. Its write path is limited to
> those registers and every command was tested on one PHN16-71, but nothing here is
> supported by Acer. Other models or BIOS versions may differ.

Prebuilt binaries for Linux and Windows are attached to each
[release](https://github.com/mammadow/predator-helper/releases).

## Build and basic use (Linux)

```bash
make            # or: gcc -O2 -Wall -Wextra predator_i2ec.c -o predator_i2ec

sudo ./predator_i2ec --probe            # current mode, cross-checked from 5 sources
sudo ./predator_i2ec --watch            # live log of every mode change (button or software)
sudo ./predator_i2ec --mode turbo       # eco | quiet | balanced | performance | turbo
sudo ./predator_i2ec --cycle 5          # 5 s in each mode (watch the LED), then restore
sudo ./predator_i2ec --sniff 10         # log SMBus-D transactions while you press the button
sudo ./predator_i2ec --dump 0500 0600   # read-only XRAM hex dump
```

`--mode` writes `/sys/firmware/acpi/platform_profile`. That makes acer-wmi call
WMI → BIOS SMI → EC, so the EC runs its full mode-switch routine: fan tables,
GPU/CPU power limits, and the LED. Writing the mode byte straight into EC RAM
does **not** do this. Plain shell works too:

```bash
echo balanced-performance | sudo tee /sys/firmware/acpi/platform_profile
```

With `acer_wmi` loaded (`cycle_gaming_thermal_profile=Y`, the default), the
physical Mode button is handled by the kernel and cycles the same profiles.

## Experimental: custom LED code

```bash
sudo ./predator_i2ec --led-restore --yes          # re-send the current mode's stock code
sudo ./predator_i2ec --kbd-rgb FF0000 00FF00 0000FF FFFFFF 100 --yes   # keyboard, 4 zones, any RGB
sudo ./predator_i2ec --kbd-rgb ff8800 60 --yes    # whole keyboard orange, 60 %
sudo ./predator_i2ec --led-raw red --yes          # button preset by name (or number: --led-raw 7)
sudo ./predator_i2ec --led-raw cyan 0x30 --yes    # 2nd arg = execute opcode (0x30 looked dimmer)
sudo ./predator_i2ec --lt w00:FC81 b03:07 w00:E080 c01:CD --yes   # raw transactions
sudo ./predator_i2ec --led-raw off --yes          # LED off
sudo ./predator_i2ec --led-scan 21 40 4 --yes     # explore more codes, 4 s each

# keep custom colours: re-applies your colour whenever the EC changes mode
sudo ./predator_i2ec --led-daemon turbo=red,performance=orange,quiet=white:0x40 --yes

# button effects, no flash (colour = the last preset; cycle has its own colours)
sudo ./predator_i2ec --led-effect breathing --yes # pulse in the current colour
sudo ./predator_i2ec --led-effect cycle 9 --yes   # colour cycle, speed 0 (~8 s/round) to 9 (~2.5 s)
sudo ./predator_i2ec --led-effect static --yes    # back to steady
```

`--led-effect` doesn't change the colour; set that first with `--led-raw` (one flash).
A mode change sends the EC's own preset, which returns the button to static.

These replay the EC's own 4-transaction sequence (see
[What actually drives the LED](ec-research.md#2-what-actually-drives-the-led)) with your
code/brightness, timed right after the EC's temperature poll. A plain
`--led-raw` lasts until the next mode change; `--led-daemon` re-applies your
choice within ~0.2 s of each change and restores stock colours on Ctrl+C.
While the daemon runs, other `predator_i2ec` commands are locked out (they
share the I/O ports); use `cat /sys/firmware/acpi/platform_profile` to check the mode.

If the LED or EC ever acts strangely, switch modes once (`--mode balanced`).
If that doesn't help, shut down fully and power on again.

Run the daemon at boot (installed system only, not the live USB) with
`/etc/systemd/system/predator-led.service`:

```ini
[Unit]
Description=Predator Mode-LED custom colours
After=multi-user.target

[Service]
ExecStart=/usr/local/bin/predator_i2ec --led-daemon turbo=red,performance=orange --yes
Restart=on-failure

[Install]
WantedBy=multi-user.target
```

## Windows

The same source builds on Windows with MinGW-w64. No extra driver is needed:

```bash
mingw32-make    # or: gcc -O2 -Wall -Wextra predator_i2ec.c -o predator_i2ec.exe -lole32 -loleaut32 -lwbemuuid
```

Run it from an Administrator terminal. The commands are the same as above, without `sudo`
(PowerShell needs the `.\` prefix):

```powershell
.\predator_i2ec.exe --probe
.\predator_i2ec.exe --led-raw red --yes
.\predator_i2ec.exe --led-daemon turbo=red,performance=orange --yes
```

* **Port I/O** goes through `inpoutx64.sys` (`\\.\inpoutx64`), which PredatorSense
  installs and starts at boot. Around each EC access the tool takes the
  `Global\Access_ISABUS.HTP.Method` mutex, the one HWiNFO and LibreHardwareMonitor-based
  tools use, so their Super I/O probing can't interleave with the I2EC sequence.
* **Mode** (`--mode`, `--cycle`, and the profile line of `--probe`) uses BIOS WMI
  `ROOT\WMI:AcerGamingFunction`, `SetGamingMiscSetting` / `GetGamingMiscSetting` with
  setting `0x0B`. That is the same call acer-wmi makes on Linux, so the EC runs its full
  mode switch. WMI needs Administrator. PredatorSense may not show the new mode until it is reopened.
* **Tested on Windows 11** (BIOS V1.20): `--probe` (including the WMI profile line),
  `--dump`, `--mode` (WMI, confirmed by EC `0x54`), `--led-raw`, `--led-restore`,
  `--led-effect` (sequences confirmed by eye in the probe scripts), and `--led-daemon`
  applying and restoring its colour. Not tested yet: the daemon following
  a press of the physical Mode button (PredatorSense handles the button on Windows).
* The `inpoutx64` device opens without elevation, so EC reads and LED writes also work
  from a normal terminal. That is how Acer's driver is set up: any program can do raw port I/O.
* Closing the console window or ending the process skips the restore. The custom
  colour then stays until the next mode change. Stop the daemon with Ctrl+C instead.

Start the daemon at logon (Task Scheduler, highest privileges):

```bash
schtasks /create /tn "Predator LED" /sc onlogon /rl highest /tr "\"C:\path\to\predator_i2ec.exe\" --led-daemon turbo=red --yes"
```

`windows/PredatorLights.ps1` is a WMI-only alternative (mode, keyboard RGB and effects,
no Mode-button presets).
