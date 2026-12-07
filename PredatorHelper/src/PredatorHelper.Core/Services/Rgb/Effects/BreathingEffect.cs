using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class BreathingEffect : IRgbEffect
{
    private const double BasePeriodSeconds = 4.0;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "breathing",
        DisplayName: "Breathing");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);

        double phase = RgbEffectFrameHelper.WrapUnit((elapsedSeconds * speed) / BasePeriodSeconds);
        double intensity = 0.5 * (1.0 - double.CosPi(2.0 * phase));
        RgbColor color = RgbColorMath.Scale(parameters.PrimaryColor, intensity);

        return new KeyboardZones(color, color, color, color, brightness);
    }
}
