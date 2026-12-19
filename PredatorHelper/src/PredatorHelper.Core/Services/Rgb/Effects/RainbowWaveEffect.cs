using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class RainbowWaveEffect : IRgbEffect
{
    // The keyboard shows about 10 frames a second, so the top speed (4×) turns 24° a frame: a wave, not a strobe.
    private const double BaseDegreesPerSecond = 60.0;
    private const double ZoneHueStepDegrees = 90.0;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "rainbow-wave",
        DisplayName: "Rainbow Wave");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);

        double baseHue = elapsedSeconds * BaseDegreesPerSecond * speed;

        return new KeyboardZones(
            ComputeZone(0, baseHue, parameters.Reversed),
            ComputeZone(1, baseHue, parameters.Reversed),
            ComputeZone(2, baseHue, parameters.Reversed),
            ComputeZone(3, baseHue, parameters.Reversed),
            brightness);
    }

    private static RgbColor ComputeZone(int zoneIndex, double baseHue, bool reversed)
    {
        double offset = zoneIndex * ZoneHueStepDegrees;
        double hue = reversed ? baseHue + offset : baseHue - offset;
        return RgbColorMath.FromHsv(hue, 1.0, 1.0);
    }
}
