using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class SparkleEffect : IRgbEffect
{
    // At the top speed (4×) a step lasts one of the keyboard's frames (10 a second), so no sparkle is skipped.
    private const double BaseStepSeconds = 0.4;
    private const double SparkleThreshold = 0.45;
    private const double AmbientBaseScale = 0.15;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "sparkle",
        DisplayName: "Sparkle");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);
        (RgbColor primary, RgbColor secondary) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        double stepSeconds = BaseStepSeconds / speed;
        double totalSteps = elapsedSeconds / stepSeconds;
        long stepIndex = (long)Math.Floor(totalSteps);
        double stepFrac = totalSteps - stepIndex;

        RgbColor ambientBase = RgbColorMath.Scale(primary, AmbientBaseScale);

        return new KeyboardZones(
            ComputeZone(0, stepIndex, stepFrac, ambientBase, parameters.Reversed, primary, secondary),
            ComputeZone(1, stepIndex, stepFrac, ambientBase, parameters.Reversed, primary, secondary),
            ComputeZone(2, stepIndex, stepFrac, ambientBase, parameters.Reversed, primary, secondary),
            ComputeZone(3, stepIndex, stepFrac, ambientBase, parameters.Reversed, primary, secondary),
            brightness);
    }

    private static RgbColor ComputeZone(
        int zoneIndex,
        long stepIndex,
        double stepFrac,
        RgbColor ambientBase,
        bool reversed,
        RgbColor primary,
        RgbColor secondary)
    {
        int effectiveZone = reversed ? 3 - zoneIndex : zoneIndex;

        (double currentIntensity, RgbColor currentColor) = EvaluateStep(
            stepIndex,
            effectiveZone,
            decay: 1.0 - (0.5 * stepFrac),
            primary,
            secondary);

        (double prevIntensity, RgbColor prevColor) = stepIndex > 0
            ? EvaluateStep(
                stepIndex - 1,
                effectiveZone,
                decay: 0.5 * (1.0 - stepFrac),
                primary,
                secondary)
            : (0.0, ambientBase);

        if (currentIntensity <= 0.0 && prevIntensity <= 0.0)
        {
            return ambientBase;
        }

        RgbColor c1 = RgbColorMath.Lerp(ambientBase, currentColor, currentIntensity);
        RgbColor c2 = RgbColorMath.Lerp(ambientBase, prevColor, prevIntensity);
        return RgbColorMath.MaxBlend(c1, c2);
    }

    private static (double Intensity, RgbColor Color) EvaluateStep(
        long stepIndex,
        int zoneIndex,
        double decay,
        RgbColor primary,
        RgbColor secondary)
    {
        double trigger = HashToUnit(stepIndex, zoneIndex, salt: 0);
        if (trigger >= SparkleThreshold)
        {
            return (0.0, primary);
        }

        double colorMix = HashToUnit(stepIndex, zoneIndex, salt: 1);
        RgbColor peakColor = RgbColorMath.Lerp(primary, secondary, colorMix);
        double strength = Math.Clamp(decay, 0.0, 1.0);
        return (strength, peakColor);
    }

    private static double HashToUnit(long stepIndex, int zoneIndex, uint salt)
    {
        ulong x = unchecked((ulong)stepIndex * 0x9E3779B97F4A7C15UL)
            ^ unchecked((ulong)(zoneIndex + 1) * 0xBF58476D1CE4E5B9UL)
            ^ unchecked((ulong)(salt + 1) * 0x94D049BB133111EBUL);

        x ^= x >> 30;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27;
        x *= 0x94D049BB133111EBUL;
        x ^= x >> 31;

        return (x >> 11) * (1.0 / (1UL << 53));
    }
}
