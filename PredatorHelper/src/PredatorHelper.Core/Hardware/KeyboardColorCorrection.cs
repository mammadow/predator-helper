namespace PredatorHelper.Core.Hardware;

/// <summary>
/// Pure color math for the keyboard backlight: corrects requested sRGB colors into the bytes that make the
/// keys show them, and predicts what the keys show so previews can match. All functions take the measured
/// <see cref="KeyboardColorProfile"/>; callers skip them entirely when there is none.
/// </summary>
public static class KeyboardColorCorrection
{
    /// <summary>
    /// Bytes to send so the keys show <paramref name="requested"/> (an sRGB color): each channel is decoded to
    /// linear light, scaled to the profile's neutral white and pushed through the inverse tone curve.
    /// Black stays black, white becomes the neutral white.
    /// </summary>
    public static RgbColor Correct(RgbColor requested, KeyboardColorProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        RgbColor white = profile.NeutralWhite;
        return new RgbColor(
            CorrectChannel(requested.R, white.R, profile),
            CorrectChannel(requested.G, white.G, profile),
            CorrectChannel(requested.B, white.B, profile));
    }

    /// <summary><see cref="Correct(RgbColor, KeyboardColorProfile)"/> for all four zones; brightness is kept.</summary>
    public static KeyboardZones Correct(KeyboardZones zones, KeyboardColorProfile profile) =>
        new(
            Correct(zones.Zone1, profile),
            Correct(zones.Zone2, profile),
            Correct(zones.Zone3, profile),
            Correct(zones.Zone4, profile),
            zones.Brightness);

    /// <summary>
    /// What the keys look like (as an sRGB color for the screen) when <paramref name="requested"/> is sent with
    /// correction on at <paramref name="brightness"/> percent. At 100 % this is the requested color itself;
    /// lower brightness dims it along the measured curve (the keyboard's brightness scales the bytes it gets).
    /// </summary>
    public static RgbColor PreviewCorrected(RgbColor requested, byte brightness, KeyboardColorProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        double level = Math.Clamp((int)brightness, 0, 100) / 100.0;
        return new RgbColor(
            ToByte(LinearToSrgb(profile.ToneLight(profile.ToneDrive(SrgbToLinear(requested.R)) * level))),
            ToByte(LinearToSrgb(profile.ToneLight(profile.ToneDrive(SrgbToLinear(requested.G)) * level))),
            ToByte(LinearToSrgb(profile.ToneLight(profile.ToneDrive(SrgbToLinear(requested.B)) * level))));
    }

    /// <summary>
    /// What the keys look like (as an sRGB color for the screen) when <paramref name="sent"/> goes to the keyboard
    /// unchanged at <paramref name="brightness"/> percent: #FFFFFF shows light blue and greys come out bluish.
    /// Bytes up to the neutral white follow the same curve as <see cref="PreviewCorrected"/>, so the same bytes
    /// preview the same with correction on or off. Green and blue above the neutral white climb (along the raw grey
    /// ramp) to the light they give in uncorrected #FFFFFF; light past the screen's white keeps its hue and is
    /// shown at full lightness.
    /// </summary>
    public static RgbColor PreviewRaw(RgbColor sent, byte brightness, KeyboardColorProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        double level = Math.Clamp((int)brightness, 0, 100) / 100.0;
        (double rawR, double rawG, double rawB) = profile.RawWhiteLight;
        double floor = Math.Min(rawR, Math.Min(rawG, rawB));
        RgbColor white = profile.NeutralWhite;

        double r = RawChannelLight(sent.R / 255.0 * level, white.R / 255.0, rawR / floor, profile);
        double g = RawChannelLight(sent.G / 255.0 * level, white.G / 255.0, rawG / floor, profile);
        double b = RawChannelLight(sent.B / 255.0 * level, white.B / 255.0, rawB / floor, profile);
        double peak = Math.Max(1.0, Math.Max(r, Math.Max(g, b)));
        return new RgbColor(
            ToByte(LinearToSrgb(r / peak)),
            ToByte(LinearToSrgb(g / peak)),
            ToByte(LinearToSrgb(b / peak)));
    }

    /// <summary>sRGB byte to linear light (0–1).</summary>
    public static double SrgbToLinear(byte value)
    {
        double v = value / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    /// <summary>Linear light (0–1, clamped) to an sRGB value in 0–1.</summary>
    public static double LinearToSrgb(double linear)
    {
        double v = Math.Clamp(linear, 0.0, 1.0);
        return v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055;
    }

    private static byte CorrectChannel(byte requested, byte white, KeyboardColorProfile profile)
    {
        if (requested == 0)
        {
            return 0;
        }

        double fraction = profile.ToneDrive(SrgbToLinear(requested));
        return (byte)Math.Clamp((int)Math.Round(white * fraction, MidpointRounding.AwayFromZero), 0, 255);
    }

    /// <summary>
    /// Light of one channel driven at <paramref name="drive"/> (0–1), in units of that channel's light in the
    /// neutral white (whose drive is <paramref name="whiteDrive"/>); full drive gives <paramref name="fullLight"/>.
    /// </summary>
    private static double RawChannelLight(double drive, double whiteDrive, double fullLight, KeyboardColorProfile profile)
    {
        if (drive <= 0 || whiteDrive <= 0)
        {
            return 0;
        }

        if (drive <= whiteDrive)
        {
            return profile.ToneLight(drive / whiteDrive);
        }

        double start = profile.RawGreyLight(whiteDrive);
        double t = (profile.RawGreyLight(drive) - start) / (1.0 - start);
        return 1.0 + (Math.Max(fullLight, 1.0) - 1.0) * t;
    }

    private static byte ToByte(double unit) =>
        (byte)Math.Clamp((int)Math.Round(unit * 255.0, MidpointRounding.AwayFromZero), 0, 255);
}
