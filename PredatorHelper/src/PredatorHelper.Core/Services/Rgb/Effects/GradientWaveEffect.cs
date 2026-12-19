using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class GradientWaveEffect : IRgbEffect
{
    // At the keyboard's 10 frames a second the top speed (4×) still takes 10 frames per cycle.
    private const double BaseCyclesPerSecond = 0.25;
    private const double ZonePhaseStep = 0.25;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "gradient-wave",
        DisplayName: "Gradient Wave");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);
        (RgbColor primary, RgbColor secondary) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        double basePhase = elapsedSeconds * BaseCyclesPerSecond * speed;

        return new KeyboardZones(
            ComputeZone(0, basePhase, parameters.Reversed, primary, secondary),
            ComputeZone(1, basePhase, parameters.Reversed, primary, secondary),
            ComputeZone(2, basePhase, parameters.Reversed, primary, secondary),
            ComputeZone(3, basePhase, parameters.Reversed, primary, secondary),
            brightness);
    }

    private static RgbColor ComputeZone(
        int zoneIndex,
        double basePhase,
        bool reversed,
        RgbColor primary,
        RgbColor secondary)
    {
        double offset = zoneIndex * ZonePhaseStep;
        double phase = RgbEffectFrameHelper.WrapUnit(
            reversed ? basePhase + offset : basePhase - offset);
        double t = 0.5 * (1.0 - double.CosPi(2.0 * phase));
        return RgbColorMath.Lerp(primary, secondary, t);
    }
}
