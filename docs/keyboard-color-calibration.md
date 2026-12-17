# Keyboard colour calibration (PHN16-71)

The keyboard backlight on the Predator Helios Neo 16 (PHN16-71) does not show the colours it is sent.
`#FFFFFF` comes out light blue, mid greys come out bluish and too bright, and oranges lean yellow.
PredatorHelper corrects for this. RGB Studio's **Color correction** switch (on by default) turns
the picked colour into the bytes that make the keys show it, and the live preview shows how the keys
really look. With the switch off, the exact bytes you pick are sent, and the preview shows what those
bytes look like on the keys.

This page describes how the keyboard was measured, what the correction does, how well it works,
and where it stops working. The code is in
[`KeyboardColorProfile.cs`](../PredatorHelper/src/PredatorHelper.Core/Hardware/KeyboardColorProfile.cs)
(measured numbers) and
[`KeyboardColorCorrection.cs`](../PredatorHelper/src/PredatorHelper.Core/Hardware/KeyboardColorCorrection.cs)
(the maths, with unit tests in `KeyboardColorCorrectionTests`).

## Setup

* **Camera:** an iPhone used as a webcam through Camo Studio, on a fixed stand, looking at the
  keyboard and the bottom edge of the laptop screen. Frames were read with OpenCV (DirectShow,
  1280×720). The room was dark with the curtains closed.
* **Locked settings:** manual exposure at ISO 352 and 1/125 s (1/1000 s for the Mode LED), manual
  white balance at 6500 K with tint 0. HDR, night mode, flash, and Camo's brightness, saturation and
  vibrance adjustments were neutral or off.
* **Settling:** the camera still adapts its tone curve for about 2 s after a large change in
  brightness, even with everything locked. Every reading was taken 2.5 s after a change, as the mean
  of 8–10 frames. Earlier readings taken after 0.9 s depended on the order of the states.
* **Pixels:** each zone was read through a mask of key pixels that only that zone lights. Clipped
  pixels and the screen's reflection were left out. The camera's view moved once (by 4.4 px); after that,
  every capture was checked against a baseline before it was used.
* **Linear light:** the camera's tone curve was measured with an exposure ladder: the same
  keyboard states at 9 shutter speeds from 1/1000 to 1/30 s. All three channels share one curve.
  Separate per-channel curves made the screen's greys look yellow, while the shared curve reads them
  as neutral at every level.
* **White reference:** the laptop screen's own white (D65). Through the camera, the screen's greys
  read the same colour at every level, so "neutral" on the keys means "the same colour as the screen's
  white".
* Frames and analysis scripts were kept outside the repository.

## What the keyboard does

| Measurement | Result |
|---|---|
| Uncorrected `#FFFFFF` | Light blue: per channel 1.22 × red, 1.91 × green and 2.62 × blue of the neutral white below, which previews as about `#B5DEFF` |
| Neutral white | `#FFB770`, from a grid search against the screen's white. Scaling all three bytes together keeps it neutral down to 1/16 |
| Tone curve of the neutral white | Light at a fraction of `#FFB770`: 1/8 → 0.11, 1/4 → 0.23, 1/2 → 0.42, 3/4 → 0.62. Close to linear, unlike sRGB |
| Uncorrected greys | Grey 128 gives about 0.32 of the light of grey 255. The full ramp is in `KeyboardColorProfile.Phn1671` |
| Single channels | Red and blue are close to linear in their byte value. Green is not (128 gives about 0.43 of 255) |
| Brightness (WMI 0–100) | Works like scaling the bytes: `#FFB770` at 50 % gives 0.45 of full light, and half of `#FFB770` at 100 % gives 0.42 (0.25 vs 0.22 at a quarter). The colour stays neutral |
| Zone order | Zones 1–4 run left to right, as RGB Studio shows them |
| Firmware Wave / Shifting direction | Direction 1 runs left → right and direction 2 right → left, matching the *Right* and *Left* buttons |
| Software effects | Gradient wave and rainbow wave: zone delays and periods on the keys match the rendered frames (2.00 s vs 2.00 s, 2.97 s vs 2.93 s), and *Reversed* reverses the direction. The preview uses the same frames |

No zone order, direction or speed fix was needed.

## The correction

For each channel of the picked sRGB colour:

1. Decode the sRGB value to linear light.
2. Find the fraction of the neutral white that gives this much light (the inverse of the tone curve,
   interpolated piecewise-linearly).
3. Send that fraction of the neutral white's byte for this channel. 0 stays 0.

So `#FFFFFF` becomes `#FFB770`, grey `#808080` becomes `#3D2C1B`, and orange `#FF8000` becomes
`#FF2C00`. The keyboard's brightness setting is left alone, because it already scales light the
way the correction assumes.

The correction is applied where the bytes leave the app: WMI static zones, the firmware effects'
colour, and every software-effect frame written over the EC. Saved settings, published frames and
the preview keep the colours you picked. A 3×3 colour matrix fitted on top of this was tried. On the
measured colours it would only have moved the mean error from 8.2 to 7.6, because most of what is left
comes from colours the keys can't reach and from the camera. It was dropped.

The profile is used only when the laptop reports PHN16-71. On other models the switch is hidden
and the bytes are sent unchanged. Both previews use the same model of the keys, so the same bytes
preview the same with the switch on or off.

## Results

36 test colours were sent at 100 % brightness, raw and corrected, using the exact bytes the
C# code produces. The camera image was made linear and balanced to the screen's white, and each
colour was scored by CIEDE2000 against its ideal sRGB value, averaged over the four zones. Lower is
better; about 2 is a just-visible difference.

| Group | Raw | Corrected |
|---|---|---|
| All 36 colours, mean (median, max) | 16.3 (15.3, 26.7) | **10.0** (9.4, 19.3) |
| Neutrals and whites (white, 3000–10000 K, four greys) | 17.4 | **7.0** |
| Pastels and mid-tones | 17.3 | **10.9** |
| Saturated primaries and secondaries | 13.2 | **11.2** |
| Against the screen showing the same colour, through the camera: mean (max) | 15.2 (24.7) | **7.0** (16.1) |

| Colour | Raw | Corrected | Colour | Raw | Corrected |
|---|---|---|---|---|---|
| white `#FFFFFF` | 16.5 | 6.7 | pink `#FFC0CB` | 22.4 | 6.5 |
| grey `#C0C0C0` | 15.1 | 5.8 | UI red `#EF4444` | 22.7 | 10.9 |
| grey `#808080` | 14.3 | 5.3 | UI blue `#3B82F6` | 12.6 | 6.6 |
| grey `#404040` | 20.0 | 3.4 | teal `#008080` | 14.6 | 8.3 |
| warm white 4000 K `#FFD1A3` | 26.7 | 9.6 | orange `#FF8000` | 20.8 | 19.3 |
| cool white 8000 K `#E3E9FF` | 12.5 | 7.6 | cyan `#00FFFF` | 6.8 | 13.3 |

Corrected white reads L\*a\*b\* (100, 2, 0), which is neutral. Raw white reads (100, −4, −25),
which is blue. Raw greys read 5–23 L\* too light. Corrected greys land within 1 L\*, except the darkest
(`#202020`, 4 L\* dark). A run
with an earlier prototype of the correction (bytes within 1 of these) scored 16.5 → 10.2, so the
result repeats.

**Preview.** With correction on, the preview shows the picked colour, which is now what the keys
show (10.0 instead of the raw 16.3). With correction off, the old preview showed the bytes
themselves. Measured against the camera's view of the keys, it was off by 18.9 on average. The new
raw preview is off by 8.0. For example, raw white previews as `#B5DEFF`, 2.5 from what the camera
sees.

## Limits

* **Gamut.** Saturated oranges, ambers and yellows are made by mixing red and green LEDs. On these
  keys that mixture comes out more yellow than the screen's version, and no byte value fixes it.
  Orange and amber improve only a little.
* **Camera.** The camera handles saturated colours differently from mixed light. It pushes down the
  weaker channels of a saturated colour, on the screen as well as on the keys. Against the camera's
  view of the screen, cyan improves (8.6 → 4.4). Against ideal sRGB numbers it looks worse. Comparing
  the keys with the screen through the same camera is the fairer test, and it is the one the
  correction was tuned for.
* **One laptop.** The numbers come from one PHN16-71. Other units should be close, but LED batches
  differ.
* **Very dark colours.** Greys up to `#050505` are sent as black, and below about `#0C0C0C` there
  are too few byte steps left to keep the hue.
* **WMI brightness glitch.** When the colour and the brightness changed in the same WMI call
  sequence, the new brightness was sometimes not applied (4 times during these measurements). This happens
  with or without correction and is tracked separately.

## Mode button LED

All 128 palette codes were measured at 1/1000 s (the LED clips at 1/125 s), with the keyboard on
`#FFB770` at 30 % so the camera kept the same view. An off reading was taken every 16 codes; it
read zero. For each code the LED region's pixels were made linear with the same camera curve,
summed, and balanced against the screen's white.

`ModeLedPalette.ApproximateColor` now returns these colours. The hue is measured. Brightness is
relative to the brightest code, compressed by a square root so dim codes stay visible in a swatch.

* Codes 42, 85 and 93 (and 0) are off.
* The codes the eye calls white (9–26, 51–69, 94–112 and the brighter 28–35, 71–77, 114–120) are a
  **warm white**, close to a 3000 K bulb. The camera reads warm colours on the screen slightly cooler
  than they are, so these whites are, if anything, warmer still. Code 2 (Quiet) is a yellowish white.
* The **cyan** codes (3 for Balanced, 47, 48, 124) read green-teal: mostly green with some blue.
  A phone camera sees narrow-band LED light differently from the eye, so these may look bluer in
  person than in the swatch.
* Green (1, 38, 84, 92), red (7, 127), pink (5, 41, 44, 88) and purple (4, 49) match their names.
* Codes 128–255 repeat 0–127 (bit 7 is ignored); a camera pass over all of them found no new colours.

The button also takes **any RGB colour** through its own colour store (page `F281`, see
[EC research](ec-research.md#mode-button-rgb-page-f281)). Measured the same way:

| Bytes sent | Camera |
|---|---|
| `FF0000` | `F12F25` |
| `00FF00` | `2BFF49` |
| `0000FF` | `1E38A7` |
| `FFFFFF` | `F2CF7D` |
| `FF8000` | `FF9D41` |
| `808080` | `EDAE5D` |
| `400000` | `DA1529` |
| `FFB770` | `FFB268` |

So the button has its own white point. `FFFFFF` is already a warm white, close to the preset
whites, and the keyboard's neutral `#FFB770` looks orange on it. The response is far from linear:
`400000` gives about half the light of `FF0000`, and `808080` is almost as bright as `FFFFFF`. A
correction for custom button colours would need its own measured profile, like the keyboard's;
none has been made yet.
