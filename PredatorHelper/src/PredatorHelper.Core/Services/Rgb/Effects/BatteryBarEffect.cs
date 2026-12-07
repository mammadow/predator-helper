using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class BatteryBarEffect : IRgbEffect
{
    private const double UnknownBatteryDimScale = 0.25;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: "battery-bar",
        DisplayName: "Battery Bar");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, _, byte brightness, _) =
            RgbEffectFrameHelper.Normalize(context);

        (RgbColor fullColor, RgbColor lowColor) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        if (!context.BatteryPercent.HasValue)
        {
            RgbColor fallback = RgbColorMath.Scale(fullColor, UnknownBatteryDimScale);
            return new KeyboardZones(fallback, fallback, fallback, fallback, brightness);
        }

        int percent = Math.Clamp(context.BatteryPercent.Value, 0, 100);
        RgbColor activeColor = RgbColorMath.Lerp(lowColor, fullColor, percent / 100.0);

        RgbColor z0 = ComputeZone(0, percent, activeColor);
        RgbColor z1 = ComputeZone(1, percent, activeColor);
        RgbColor z2 = ComputeZone(2, percent, activeColor);
        RgbColor z3 = ComputeZone(3, percent, activeColor);

        return parameters.Reversed
            ? new KeyboardZones(z3, z2, z1, z0, brightness)
            : new KeyboardZones(z0, z1, z2, z3, brightness);
    }

    private static RgbColor ComputeZone(int zoneIndex, int percent, RgbColor activeColor)
    {
        double fill = Math.Clamp((percent / 25.0) - zoneIndex, 0.0, 1.0);
        return RgbColorMath.Scale(activeColor, fill);
    }
}
