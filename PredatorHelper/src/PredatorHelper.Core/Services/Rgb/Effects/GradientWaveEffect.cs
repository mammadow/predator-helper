using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class GradientWaveEffect : IRgbEffect
{
    private const double BaseCyclesPerSecond = 0.5;
    private const double ZonePhaseStep = 0.25;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "gradient-wave",
        DisplayName: "Gradient Wave");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);

        double basePhase = elapsedSeconds * BaseCyclesPerSecond * speed;

        return new KeyboardZones(
            ComputeZone(0, basePhase, parameters),
            ComputeZone(1, basePhase, parameters),
            ComputeZone(2, basePhase, parameters),
            ComputeZone(3, basePhase, parameters),
            brightness);
    }

    private static RgbColor ComputeZone(int zoneIndex, double basePhase, SoftwareEffectParameters parameters)
    {
        double offset = zoneIndex * ZonePhaseStep;
        double phase = RgbEffectFrameHelper.WrapUnit(
            parameters.Reversed ? basePhase + offset : basePhase - offset);
        double t = 0.5 * (1.0 - double.CosPi(2.0 * phase));
        return RgbColorMath.Lerp(parameters.PrimaryColor, parameters.SecondaryColor, t);
    }
}
