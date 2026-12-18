namespace PredatorHelper.Core.Hardware.Ec;

/// <summary>
/// The flash the EC plays on the Mode button and the keyboard whenever the thermal mode is set (even to the mode it
/// already has) and whenever a Mode LED preset is written (opcode <c>0xCD</c>). Measured on camera on the PHN16-71:
/// it starts about 0.1 s after the call, blinks dark at about 0.5, 1.0 and 1.5 s, and ends at about 1.5 s.
/// <para>
/// Software lighting stays off the EC for the whole flash. On 2026-12-18 a 30 fps keyboard effect that kept writing
/// through a mode set hung the lighting controller about 0.2 s into the flash: from then on every lighting write was
/// acknowledged and ignored (the EC's own flash and key presses included) until a full shutdown; a restart and
/// sleep/wake didn't bring it back. It happened once and wasn't narrowed down.
/// </para>
/// </summary>
public static class PresetFlash
{
    /// <summary>
    /// How long software lighting stays off the EC after the thermal mode is set or a preset is written, counted from
    /// when that call returned: the ~1.5 s flash plus a margin.
    /// </summary>
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long software lighting stays off the EC after a Mode key press. With Acer's services running, its agent sets
    /// the next mode about 450 ms after the press and the flash follows; this leaves room for a slow agent. When the EC
    /// poll then sees the change, the hold runs on for <see cref="Duration"/> from there.
    /// </summary>
    public static readonly TimeSpan AfterModeKeyPress = TimeSpan.FromSeconds(3);
}
