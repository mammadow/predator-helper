# EC research: thermal modes and the Mode-button LED

Reverse-engineering notes for the Mode-button LED on the Acer Predator Helios Neo 16
PHN16-71 (Quanta "Compass_RTX" board, BIOS V1.20, ITE **IT5570E** EC, chip ID `0x5570`).
[`predator_i2ec`](predator_i2ec.md) and [PredatorHelper](../PredatorHelper/README.md) are
built on these findings.

In short: the current mode lives at ACPI EC offset `0x54`, and the Mode-button LED is driven
by the keyboard lighting controller on the EC's SMBus channel D (address `0x67`). The button
takes any of 128 preset colours (with a flash) and can switch between static, breathing and
colour cycle without a flash. It also takes **any RGB colour without a flash**: three bytes in
page `F281`, a commit and opcode `0xA0` ([Mode button RGB](#mode-button-rgb-page-f281)).
Section 2 lists everything that was tried.

Everything below was measured on the live machine: first on Linux 6.17 (`acer_wmi`
loaded), then on Windows 11. An earlier version of these notes and tool got several
things wrong; section 3 lists the corrections.

> **Use at your own risk.** The tool reads EC memory and writes to the EC's SMBus
> host registers to talk to the lighting controller. Its write path is limited to
> those registers and every command was tested on one PHN16-71, but nothing here is
> supported by Acer. Other models or BIOS versions may differ.

| Path | What it is |
|---|---|
| [`windows/*_probe.ps1`, `page_sweep.ps1`, `palette_scan.ps1`](../windows) | the Windows experiments behind section 2 (they write their logs next to themselves) |
| [`windows/kbd_restore.ps1`](../windows/kbd_restore.ps1) | puts the keyboard effect back after the method-20 device test |
| [`acer_gkbd/`](../acer_gkbd) | small Linux debugfs module for calling the BIOS WMI methods |

**Contents:** [1. Where the current mode is stored](#1-where-the-current-mode-is-stored) ·
[2. What actually drives the LED](#2-what-actually-drives-the-led) ·
[3. Corrections to the old notes / tool](#3-corrections-to-the-old-notes--tool)

## 1. Where the current mode is stored

The ACPI EC address space (what the kernel reads through ports 0x62/0x66) is
mirrored at EC XRAM `0x0500–0x05FF`, so ACPI EC offset `xx` = XRAM `0x05xx`.

| Location | Meaning | Eco | Quiet | Balanced | Performance | Turbo |
|---|---|---|---|---|---|---|
| **ACPI EC `0x54`** = XRAM `0x0554` | current thermal mode (acer-wmi reads this) | `04` | `01` | `00` | `02` | `03` |
| XRAM `0x016F` | EC firmware's internal copy | `04` | `01` | `00` | `02` | `03` |
| XRAM `0x0AF4` | last WMI `SetGamingMiscSetting(0x0B, …)` value | `06` | `00` | `01` | `04` | `05` |
| SMBus-D `HOBDB` (`0x1C3B`) | last code sent to the LED controller | `01` | `02` | `03` | `04` | `05` |
| `platform_profile` (sysfs) | kernel name | `low-power` | `quiet` | `balanced` | `balanced-performance` | `performance` |

**Why the old tool showed the wrong mode:** it read `0x0555`/`0x054F`. Those
are a two-level power-tier flag (`01` for eco/quiet/balanced, `02` for
performance/turbo), not the mode.

## 2. What actually drives the LED

* **No EC GPIO drives it.** The three pins in the old notes are:
  * `GPA6`: PWM6 output (GPCR `0x1616` = `0x00`, alt function), a **fan PWM**. Its duty rises with the mode.
  * `GPD7`: alt function, ~50 % square wave, a **fan tachometer** input.
  * `GPM1`: an **eSPI/LPC bus** pin (random ~35 % activity).

  Sampled 4000× per mode: no EC GPIO and no PCH GPIO pad holds a steady value that changes with the mode.
* **The LED sits on the EC's SMBus channel D at 7-bit address `0x67`.** Channel D's
  only idle traffic is a temperature sensor at `0x4D`, read twice (3 ms apart) once per second.
  On every mode change the EC sends exactly this to `0x67`:

  | # | Protocol (HOCTL) | Cmd | Data |
  |---|---|---|---|
  | 1 | write word (`0x0C`) | `0x00` | `0xFC81` |
  | 2 | block write (`0x14`) | `0x03` | len 1, **[code 1–5]** |
  | 3 | write word (`0x0C`) | `0x00` | `0xE080` |
  | 4 | write byte (`0x08`) | `0x01` | `0xCD` (execute opcode) |

  The EC sends nothing to `0x67` between mode changes, so a code sent by hand
  should stay on the LED until the next mode change.

* **`0x67` is the keyboard lighting controller.** The Mode button is driven by the
  same chip. BIOS WMI method 20 (keyboard backlight) makes the EC send:

  | # | Cmd | Data | Meaning |
  |---|---|---|---|
  | 1 | `0x00` word | `0xF280` | select page F2 (keyboard zones) |
  | 2 | `0x03` block | 13 bytes: `R G B` ×4 zones, brightness 0–100 | zone colours |
  | 3 | `0x00` word | `0xFD81` | select page FD |
  | 4 | `0x03` block | `01 00` | effect = static (probably) |
  | 5 | `0x00` word | `0xE080` | commit |
  | 6 | `0x01` byte | `0xC2` | execute: apply keyboard |

  General pattern: `cmd 0x00` selects a page, `cmd 0x03` writes data into it,
  `0x00 = E080` commits, and **`cmd 0x01` is an execute opcode**. Without it nothing
  happens. `0xCD` = play Mode-indicator preset (this is what does the
  button + keyboard flash), `0xC2` = apply keyboard colours.

Channel D registers (ITE layout): `0x1C35` HOSTA, `0x1C36` HOCTL, `0x1C37` HOCMD,
`0x1C38` TRASLA, `0x1C39` D0, `0x1C3A` D1, `0x1C3B` HOBDB, `0x1C3D` pin control, `0x1C3E` HOCTL2.

### Mode-LED colours (observed)

| Code | Name in tool | Colour | Used by stock firmware for |
|---|---|---|---|
| 0 | `off` | LED off | – |
| 1 | `green` | green | Eco |
| 2 | `white` | white (slightly yellowish) | Quiet |
| 3 | `cyan` | cyan | Balanced |
| 4 | `purple` | purple | Performance |
| 5 | `pink` | pink | Turbo |
| 6 | `orange` | orange | – |
| 7 | `red` | red | – |
| 8 | `dim-cyan` | dim cyan | – |
| 9 | `dim-white` | dim white | – |
| 10–20 | (number) | white, getting brighter as the code rises | – |
| 27 | `dim-orange` | dim orange | – |
| 37 | `yellow` | yellow (also 45, 90, 126) | – |
| 39 | `salmon` | light salmon pink | – |
| 43 | `dim-blue` | dim blue | – |
| 46 | `lemon` | lemon yellow | – |
| 50 | `dim-purple` | dim purple (also 70) | – |
| 80 | `rose` | pinky red | – |
| 81 | `magenta` | pink with some purple | – |
| 83 | `light-orange` | light orange | – |
| 86 | `blue` | blue | – |
| 123 | `light-blue` | light blue | – |

The colours above are what the eye saw. All 128 codes were later measured on camera against the laptop
screen's white ([keyboard colour calibration](keyboard-color-calibration.md#mode-button-led)); the codes
called white there are a warm white, and the cyan codes lean green. PredatorHelper's previews use the
camera values.

Full scan of 21–255 by eye (`windows/palette_scan.ps1`). The palette has **128 entries**:
bit 7 is ignored, so 128–255 repeat 0–127 (128–135 = off, green, white, cyan, purple,
pink, orange, red). Most other codes are white or yellowish/bluish white at different
brightness; 42, 85 and 93 are off. More repeats: green 38/84/92, pink 41/44/88,
cyan 47/48/87/124, purple 49, orange 89, red 127, dim cyan 113. Any code 0–127 can
be given as a number. A camera pass over 128–255 confirmed that bit 7 is ignored: 0–15 and
128–143, measured interleaved in both orders, match within camera noise.

### LED controller behaviour (tested)

* All writes are ACKed. Hand-sent codes stay on the LED until the next mode change.
* **Keyboard: any RGB, instant, no flash** with `--kbd-rgb` (page F2 + opcode `0xC2`). Confirmed visually.
  It goes straight to the chip, so the BIOS doesn't remember it: after a reboot or resume
  the keyboard returns to the colour the BIOS stored.
* **Mode button presets:** page FC reads only the first data byte, as a preset number
  (`00 FF 00` → code 0 → off). The button is not a hidden 5th entry in page `F280`
  (tested: 16-byte F2 block, button unchanged). Its RGB colour lives in the other bank,
  `F281`; see [Mode button RGB](#mode-button-rgb-page-f281).
* The flash is part of opcode `0xCD`. Page FC + data, with or without commit but
  without the `cmd 0x01` byte, does nothing. `0xCD` always plays the flash with the
  last-written preset number. Changing the page low byte (`FC80`), adding extra
  bytes, skipping the commit, or using pages FB/FE made no difference; it still flashed.
  Both the button and the keyboard flash. Sending the keyboard static-apply (`0xC2`)
  straight after `0xCD` does not cut the animation short. Neither does the button
  static effect `0xA0` (once, three times, or `0xA0` + `0xC2`), tested on Windows with
  `windows/reg_probe.ps1`: same flash, same final colour.
* Execute opcodes tested (preset in page FC, user watching):

  | Opcodes | Effect |
  |---|---|
  | `0xC0–0xCF` except `0xCD` | keyboard effects (static, flashing, breathing, some off); `0xC2` = static zones; `0xCF` = zone-by-zone boot animation. Button unchanged. |
  | `0xCD` | Mode-indicator preset **with flash** (button + keyboard) |
  | `0xD0–0xDF` | button never changed |
  | `0x30–0x33` | nothing visible with a new preset (`0x30` once looked dimmer) |
  | `0xFF` | looked like `0xCD` |
  | `0x00–0x93`, `0xB4–0xBF`, `0xE0–0xFE` | grouped sweep (16 at a time): no button change |
  | `0xA0–0xA3` | button **effects**, not colour (see below): `0xA1`/`0xA3` alone = breathing in the current colour; `0xA2` = **automatic colour cycle** (brighter/dimmer while drifting through colours, no flash), which keeps running with nothing sent. This is what made groups 12–14 of the first sweep look like flash-free colour changes. `--led-restore` stops it. |

  Keyboard effects decoded from WMI method 20: the colours go in page F2, page FD =
  `[01, speed]`, and the opcode is `0xC2 + mode` (`0xC2` static, `0xC3` breathing, …).
  The button family is `0xA0 + mode`, always sent after FD `[01, speed]` + commit `E080`.
  Effects switch **without a flash** (Windows tests, `windows/cycle_probe*.ps1`, `static_probe.ps1`):

  | Sequence | Button |
  |---|---|
  | FD + `E080` + `0xA0` | static in the latched colour; stops breathing or the cycle, no flash. Bare `0xA0` (no FD/commit) does nothing |
  | FD + `E080` + `0xA1` | breathing in the latched colour |
  | FD + `E080` + `0xA2` | colour cycle: fades orange → dim pink → white → orange → dim purple → dim cyan, brightness varies. Speed byte `00` ≈ 8 s per round, `09` ≈ 2.5 s, `20`/`80`/`FF` same as `09`. A new speed only applies when `0xA2` is re-sent; first FD byte `00`/`01`/`02` looks the same |

  The cycle runs inside the LED controller: 4 snapshots static vs 4 while cycling showed
  no EC change beyond normal sensor noise (XRAM `0x0000–0x0FFF`, PWM `0x1800–0x184F`,
  SMBus `0x1C00–0x1C4F`; only HOBDB held the speed byte).

  A preset number alone doesn't change the latched colour: FC preset + FD + `E080` + `0xA0`
  or `0xA1` keeps the old colour, also when sent while cycling. RGB data in page FC
  (`00 FF 00 00`) or 3 extra bytes after the F2 zones does nothing either. Page FD values
  have no effect on the `0xCD` flash (A/B tested `00 00` vs `01 00`). The latched colour is
  set by `0xCD` (with the flash) or written directly through page `F281` (no flash, below).

  The BIOS LED-group WMI methods don't reach the button. Acer's `AcerECLightbarController.dll`
  drives logo/lightbar RGB with `SetGamingLEDColor` (method 12, u64 `[group, R, G, B,
  brightness, speed]`) and `SetGamingLEDBehavior` (method 10, `[group, 0, effect]`,
  `0x10001` = group 1 static). On the PHN16-71, groups 1, 2 and 4 changed nothing
  visible and made the EC send nothing on SMBus-D (`windows/led_probe.ps1`). Acer's
  software does have an RGB `AcerHIDModeKeyLED` device, but only for models whose EC
  exposes a HID lighting interface, which this one doesn't.

  Keyboard-effect method 20 (`[effect, speed, brightness, 0, direction, R, G, B, 3, device]`,
  layout from the PHN16-72 project) with other device bytes (`windows/device_probe.ps1`):
  device 2 (light bar) is rejected (status 1, `GetGamingKBBacklight(2)` also 1); device 3
  (global) is just the keyboard again. Neither reaches the Mode button. **Warning:** a static
  effect through method 20 ignores its RGB bytes and uses the stored zone colours, which were
  black here, so the keyboard went dark. `windows/kbd_restore.ps1` (Administrator) puts back
  the effect that was read before the test.

  Page sweep (`windows/page_sweep.ps1`): RGB pattern `FF0000`×4 + `64` written to the
  untried pages `F0 F1 F3–FB FE FF` (low byte `80`, then `81`), then FD `01 00`, commit
  `E080` and one opcode. All writes ACKed. `0xA0`: no change. `0xA1`: slow breathing in
  the stock cyan, i.e. the colour store isn't in these pages. `0xC2` with low byte `80`:
  **some keyboard zones changed**, so one of these pages also feeds the keyboard static
  apply (not narrowed down).

  **Full sweep on camera** (2026-12, Mode LED and keyboard measured on a locked phone camera
  after every step, so small changes the eye misses still count):

  | What | Result |
  |---|---|
  | Every page `0080–EF81` except the commit page `E080` (479 slots), RGB pattern `FF0000`×4 + `64`, then FD + `E080` + `0xA0`, then FC preset + `0xCD` | All ACKed. **Button:** only `EE81` (off) and `EF81` (red) changed; both are 13-byte writes that run into `F2` (below). **Keyboard:** pages `0780–1A80` (low byte `80`) shift the keyboard colours, rotating R→G→B by one byte per page, so they write into the keyboard's colour buffer; the next `0xCD` puts it back. `0E81` gave one small keyboard reading that didn't repeat. |
  | The 28 opcodes never sent before (`0x94–0x9F`, `0xA4–0xB3`), each after an FC preset + FD and after `F280` red zones + FD | All ACKed. Nothing changed on the button or the keyboard, and the controller behaved the same afterwards. |
  | Every opcode except `0xA0–0xA3` and `0xC0–0xCF` (236), one at a time, each after a static custom red + FD `[01, 05]` + `E080`, with a 2 s trace | All ACKed. None changed the button's level (±4 %), colour or steadiness (no blinking), or the keyboard. That includes `0xFF` and `0x30`, which the by-eye sweep had flagged. The button's only effects are `0xA0–0xA2` and the `0xCD` preset. |
  | Effects | Breathing (`0xA1`) fades fully off and back. One breath takes 3.3 s at speed `00`/`01`, 3.85 s at `03`, 1.86 s at `05` and 1.11 s at `07`. At `09` and above it's a **fast flash**, 0.28 s per blink (about 3.5 a second); `0A`, `10`, `20` and `FF` are no faster. Colour cycle (`0xA2`) per round: about 7.3 s at `00`, 5.5 s at `03`, 3.9 s at `06`, 2.8 s at `09`. On camera the cycle reads red → dark red → teal-green → dim warm pink → dim purple → dim teal; the first round starts on orange. The `0xCD` preset flash is three short dark blinks (30–100 ms each, about 0.5 s apart), then steady from about 1.4 s. |

  Pages `F0–FF` were mostly covered by the earlier sweep, but `F281` itself had not been tried.

  The rest can be swept by hand with
  `sudo ./predator_i2ec --op-sweep <from> <to> [sec] --yes` (Ctrl+C when the button
  changes; it restores the keyboard and button on exit).
* Reads mostly return `0xFFFF` or NAK, so the controller is effectively write-only.
  cmd `0x06`/`0x08` return some internal buffer byte, **not** the colour index: on Windows
  they read `03` right after a preset write, then `21`, `7F`, `E0` after further read sweeps
  while the button stayed unchanged. There is no readable palette.
* BIOS WMI (GUID `7A4DDFE7-…`, ACPI `WMBH`): method 7 = get zone colour
  (`[zone mask]` → `[status, R, G, B]`, zones `01 02 04 08`), method 21 = get effect,
  method 20 = set effect `[mode, speed, brightness, 0, direction, R, G, B, 0, 1, 0…]`
  (16 bytes). Method 6 (`[mask, R, G, B]`) returns OK but sends nothing by itself.
  `acer_gkbd/` is a small debugfs kernel module for calling these
  (`insmod acer_gkbd.ko`, then `echo "21 01" > /sys/kernel/debug/acer_gkbd/call`).

### Mode button RGB (page F281)

In the `81` bank the page byte works as a start address, and the Mode button's own colour
lives at addresses `F2–F4` (R, G, B) with its brightness at `F8`. Writing them and starting the
button's static effect shows the colour straight away, **without the `0xCD` flash** and without
touching the keyboard:

| # | Cmd | Data | Meaning |
|---|---|---|---|
| 1 | `0x00` word | `0xF281` | start at address F2 |
| 2 | `0x03` block | `R G B` | button colour |
| 3 | `0x00` word | `0xF881` | start at address F8 |
| 4 | `0x03` block | brightness | `00` = off, full from about `0x50–0x64`; higher looks the same (probably 0–100 like the keyboard) |
| 5 | `0x00` word | `0xE080` | commit (required) |
| 6 | `0x01` byte | `0xA0` | button static (`0xA1` = breathing in the new colour) |

Tested on camera (the minimum was narrowed down step by step):

* The commit and the `0xA0`/`0xA1` opcode are both required; FD `[01, speed]` is not. Without
  the opcode, or with `0xC2` instead, nothing changes. Steps 3–4 are optional, but a `0xCD` preset
  resets the brightness to full, so write both every time.
* Any colour works, including `R = 0`: e.g. `FF0000` read F12F25, `00FF00` 2BFF49, `0000FF`
  1E38A7, `FF8000` FF9D41, `FFB770` FFB268, `400000` DA1529 (camera colours, see the
  [palette notes](keyboard-color-calibration.md#mode-button-led) for how they were measured).
* The colour and the brightness stay latched: a bare commit + `0xA0` keeps them, and so does
  breathing. The next `0xCD` (a preset, which the EC sends on every mode change) overrides both,
  so software has to re-apply the colour after a mode change, and **not before the flash has
  ended**. The flash shows the preset colour from about 0.1 s after `0xCD`, blinks dark at about
  0.37, 0.9 and 1.43 s, and ends at about 1.5 s. When it ends, it restores the preset colour. A
  custom colour written up to 1.42 s after `0xCD` was lost this way, while one written at
  1.62 s or later stayed (timed from the `0xCD` acknowledgement, no quiet-window waits). Wait
  about 2 s after a mode change before writing the colour.
* The other bytes near it (`F5–F7`, `F9–FB`) changed nothing in static. A 3-byte write that
  starts at `EF81` doesn't reach F2. Longer writes from `EF81`/`EE81` do reach it (F2 at offset
  3/4), which is what the page sweep saw; when those writes put `00` into F8, the button went dark.
* The same writes with low byte `80` (`F280`) are the keyboard zones, not the button.
* **Effects with a custom colour:** breathing (`0xA1`) runs in any custom colour, but only one;
  a second colour in `F5–F7` is ignored. At speed `09` it becomes a fast blink (0.28 s), which
  works as an alert in any colour. The colour cycle (`0xA2`) keeps its fixed sequence. It
  starts by fading from the current colour, so a custom colour only changes its first second.
  Writing `F5–F7`, `F9–FB`, `E0–F1` (zeros or `FF`), or a third byte in page FD changed nothing
  measurable in the cycle. `F8` does scale it (`10` → about 36 % of the light), and FD sets the
  speed as before. With speed `09`, `0xA3` showed the preset colour steady, ignoring `F281`.
* **Custom cycles in software:** because a colour write doesn't flash, software can play any
  sequence by writing `F281` + commit + `0xA0` once per frame. Timed inside the elevated process,
  each write took about 8 ms (4 SMBus transactions, no quiet-window wait). At 15 and 30 frames
  per second the camera saw a smooth hue rotation, and the keyboard didn't change. At 30 fps,
  3 of 600 writes failed (0.5 %; one took 83 ms), most likely by colliding with the EC's own
  once-a-second sensor read on the same channel. The next frame covers a lost one. Waiting for a
  quiet window instead makes each write take about 1 s, so it's no use for animation. PredatorHelper
  doesn't do this: see the next point.
* **Direct writes race the firmware.** Filmed on 2026-12-18: keyboard breathing written straight to
  the EC at 30 fps (page `F280` + `0xC2`) next to a software cycle on the button at 15 fps, with no
  mode change, and at 89 s the numpad zone lost its blue (white turned yellowish) and stayed that
  way through a restart. Only a full shutdown cleared it. Every write in the second before it was
  acknowledged. About 2 % of the keyboard writes and under 1 % of the button's failed, at roughly
  one-second intervals: bus busy, error states in `HOSTA`, and block writes that ended after 1 of
  13 bytes. The EC firmware drives the same SMBus-D host (about once a second), and nothing
  arbitrates between it and a host driven over XRAM: the busy check comes once, then address,
  command, data and start are separate writes, so a transaction can go out mixed with the
  firmware's and still read back as done. The keyboard's WMI call (`SetGamingRgbKb`) makes the
  firmware do the bus work itself. With the WMI connection kept open a zone call takes about
  10–12 ms (14 ms when it reconnects each time); one call with all four zone bits set changes
  nothing visible, so a frame is one call per zone. The firmware shows zone colours about every
  80–100 ms and the latest write wins: at 10 writes a second the camera saw 39 of 40 colours, at
  15 a second 39 of 60, at 20 a second 37 of 80. There were no failures in about 1,900 calls. So
  PredatorHelper runs software keyboard effects over WMI at up to 10 fps, dropped the button's
  software cycle, and holds keyboard frames while a button write (which still goes to the EC,
  after a quiet-bus wait) is on its way.
* **Keyboard writes over WMI during the preset flash stick.** Tested on 2026-12-19 (WMI only, checked by eye and by
  reading the zones and effect back): a static colour or a firmware effect sent right after the thermal mode was set
  showed once the flash was over, just as one sent 2.5 s later did, and a flash during a firmware effect brought that
  effect back afterwards. So hardware layers need no hold; software frames are still held, as the flash paints over them.
  A firmware effect call (`SetGamingKBBacklight`) other than Static also stores its colour in all four zones (read
  back with `GetGamingRgbKb`). The Static call keeps the zones as they are, whatever colour it carries.

## 3. Corrections to the old notes / tool

| Old claim / behaviour | Reality |
|---|---|
| `0x0555` = mode (1 Quiet, 2 Eco, 3 Bal, 4 Perf, 5 Turbo) | Mode is EC `0x54` (`0x0554`), encoded 0 Bal, 1 Quiet, 2 Perf, 3 Turbo, 4 Eco. `0x0555` is a power-tier flag. |
| GPA6/GPD7/GPM1 are the LED's R/G/B | Fan PWM, fan tach, eSPI bus. Writing GPDR on alt-function pins does nothing. |
| `--mode` writes `0x054F`/`0x0555` | Doesn't run the EC's mode-switch routine, so the LED and fans don't follow. Removed. |
| `--restore` writes `0x1823`, `0x0A07`, `0x1610`, `0x1612`, `0x0500` | Arbitrary writes (`0x1610`/`0x1612` are GPIO-config registers for GPA0/GPA2, and `0x0500` is ACPI EC byte 0, currently `0x04`). Removed. |
| `0x1520`/`0x1522` = SMBus channel C | The IT5570 SMBus controllers are at `0x1C00+`. |
| The Mode button only takes the 128 presets, and only `0xCD` (with its flash) sets its colour | Page `F281` takes any RGB and `F881` the brightness; commit + `0xA0` shows it with no flash ([Mode button RGB](#mode-button-rgb-page-f281)). |
