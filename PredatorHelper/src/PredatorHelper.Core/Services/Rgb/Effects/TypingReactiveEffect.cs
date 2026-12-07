using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class TypingReactiveEffect : IRgbEffect
{
    private const double BaseDecaySeconds = 0.65;
    private const double RippleNeighborWeight = 0.35;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "typing-reactive",
        DisplayName: "Typing Reactive",
        RequiresTypingHook: true);

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, _) = RgbEffectFrameHelper.Normalize(context);
        (RgbColor baseColor, RgbColor pulseColor) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        double decayTau = BaseDecaySeconds / speed;
        long freq = context.StopwatchFrequency > 0 ? context.StopwatchFrequency : TimeSpan.TicksPerSecond;
        long now = context.ElapsedStopwatchTicks;

        double p0 = ComputePulseIntensity(now, context.Typing.LastZone1Ticks, freq, decayTau);
        double p1 = ComputePulseIntensity(now, context.Typing.LastZone2Ticks, freq, decayTau);
        double p2 = ComputePulseIntensity(now, context.Typing.LastZone3Ticks, freq, decayTau);
        double p3 = ComputePulseIntensity(now, context.Typing.LastZone4Ticks, freq, decayTau);

        double e0 = Math.Max(p0, p1 * RippleNeighborWeight);
        double e1 = Math.Max(p1, Math.Max(p0, p2) * RippleNeighborWeight);
        double e2 = Math.Max(p2, Math.Max(p1, p3) * RippleNeighborWeight);
        double e3 = Math.Max(p3, p2 * RippleNeighborWeight);

        return new KeyboardZones(
            RgbColorMath.Lerp(baseColor, pulseColor, e0),
            RgbColorMath.Lerp(baseColor, pulseColor, e1),
            RgbColorMath.Lerp(baseColor, pulseColor, e2),
            RgbColorMath.Lerp(baseColor, pulseColor, e3),
            brightness);
    }

    private static double ComputePulseIntensity(long nowTicks, long pulseTicks, long frequency, double tauSeconds)
    {
        if (pulseTicks <= 0 || nowTicks < pulseTicks || frequency <= 0 || tauSeconds <= 0.0)
        {
            return 0.0;
        }

        double ageSeconds = (double)(nowTicks - pulseTicks) / frequency;
        double intensity = Math.Exp(-ageSeconds / (tauSeconds * 0.45));
        return intensity < 0.01 ? 0.0 : Math.Clamp(intensity, 0.0, 1.0);
    }
}
