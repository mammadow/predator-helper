# Firmware switches: PredatorSense "Personal settings" over WMI

These are the calls PredatorHelper uses for the switches PredatorSense keeps in the firmware. They were mapped
on a PHN16-71 (BIOS V1.20) by flipping each switch in PredatorSense 5.0.1463 and reading Acer's WMI before and
after. The write layouts were taken from Acer's own hardware-service debug log. All of them live in the
`root\wmi` namespace and need administrator rights.

In every output, the low byte is the firmware status (0 = OK). Getters take a `UInt32`, setters a `UInt64`.

| Switch | Read | Write |
|---|---|---|
| Power-off USB charging | `APGeAction.GetFunction(0x04)`: byte 1 is the state (`0x0F` on, `0x1F` off), byte 2 the battery cut-off % (10/20/30). Example: `0x1E1F00` = off, 30 %. | `APGeAction.SetFunction(0x04 \| state << 8 \| cutoff << 16)`, e.g. `0x140F04` = on, stop at 20 %. |
| Keyboard backlight off after 30 s | `APGeAction.GetFunction(0x088401)`: byte 5 is the timeout in seconds (0 = never). Example: `0x1E0000080000` = 30 s. | `APGeAction.SetFunction(0x088402 \| seconds << 40)`: `0x1E0000088402` on, `0x088402` off. The firmware runs the timer. |
| LCD overdrive | `AcerGamingFunction.GetGamingProfile(0)`: byte 6 is the state. Example: `0x1000001000000` = on. | `AcerGamingFunction.SetGamingProfile(0x10 \| on << 48)`: `0x1000000000010` on, `0x10` off. `0x10` selects the overdrive field. |
| Boot animation and sound | `GetGamingMiscSetting(0x06)`: byte 1 is 0 (off) or 1 (on). | `SetGamingMiscSetting(0x06 \| value << 8)`. |
| GPU mode | `GetGamingMiscSetting(0x02)`: 1 Optimus, 2 Discrete only, 3 Automatic Selection. `GetGamingMiscSetting(0x09)` is the supported mask, bit (mode - 1); `0x07` = all three. | `SetGamingMiscSetting(0x02 \| mode << 8)`, e.g. `0x102` for Optimus. It takes effect at the next boot. |

Notes:

- `AcerGenericMethod` has the same `GetFunction`/`SetFunction` signature, but on this laptop it answers `0xE1` to
  every input. Use `APGeAction`.
- Misc setting `0x08` reads 1 in every GPU mode, so it is not the GPU mode (older PredatorHelper builds read it as
  such).
- PredatorSense shows the GPU mode as value - 1 in its own UI and log (`GPU_MODE=2` is Automatic Selection).
- GPU mode 2 (Discrete only) follows from the supported mask and PredatorSense's list, but was not switched to on
  this laptop.
- The Mode key's "Mode Cycle Switching" vs "Turbo On/Off" choice changes nothing in the firmware or the registry;
  Acer's agent handles the key in software. Each press raises `APGeEvent` with EventDetail `07 05 01 00 00 00 00 00`
  (no Raw Input) and leaves the mode alone. `AcerHardwareService` subscribes to `APGeEvent`, passes the press to
  `AcerAgentService` (`kAgtTurboKeyPressed`), and the agent sets the next mode about 450 ms later. With Acer's services
  stopped the event still arrives but nothing changes, so PredatorHelper handles it then. Recorded on 2026-12-15:
  Cycle went Performance → Turbo → Quiet → Balanced → Performance on AC (no Eco); Turbo On/Off went
  Balanced → Turbo → Balanced.
- Setting the thermal mode, even to the mode it already has, makes the EC play its preset flash on the Mode button and
  the keyboard (the same flash as a Mode LED preset write, opcode `0xCD`). Filmed on 2026-12-18: it starts about 0.1 s
  after the WMI call, blinks dark at about 0.5, 1.0 and 1.5 s, and ends at about 1.5 s. The same day a 30 fps keyboard
  effect written straight to the EC kept running through a mode set, and about 0.2 s into the flash the button and most
  of the keyboard went dark. From then on every lighting write was acknowledged and ignored (presets, colours,
  keyboard zones over the EC and over WMI, the EC's own flash on the next mode set, key presses). A restart and
  sleep/wake didn't help; only a full shutdown did. The same kind of damage (the numpad zone losing its blue) came back
  on 2026-12-18 with no mode change at all: frames written straight to the EC race the firmware on its SMBus-D host (see
  [EC research](ec-research.md)). Software keyboard effects now go over WMI, and PredatorHelper still holds their frames
  for the whole flash: from before it sets the mode until 2 s after the call, for
  3 s after a Mode key press (before Acer's agent sets the mode), and for 2 s from when its EC poll (every 250 ms)
  sees a mode change made by anything else.
- PredatorHelper reads every switch back after writing it and reports a mismatch, so a wrong layout on another
  model shows up as an error instead of silently doing nothing.
