using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class TempReactiveEffect : IRgbEffect
{
    private const double CoolTempC = 40.0;
    private const double HotTempC = 90.0;

    public const string EffectId = "temp-reactive";

    public RgbEffectMetadata Metadata { get; } = new(
        Id: EffectId,
        DisplayName: "Temperature Reactive");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, _, byte brightness, _) =
            RgbEffectFrameHelper.Normalize(context);

        (RgbColor coolColor, RgbColor hotColor) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        ThermalSnapshot? thermal = context.Thermal;
        int? cpuSideTemp = thermal?.CpuTempC ?? thermal?.GpuTempC ?? thermal?.SystemTempC;
        int? gpuSideTemp = thermal?.GpuTempC ?? thermal?.CpuTempC ?? thermal?.SystemTempC;

        if (!cpuSideTemp.HasValue || !gpuSideTemp.HasValue)
        {
            return new KeyboardZones(coolColor, coolColor, coolColor, coolColor, brightness);
        }

        RgbColor cpuColor = MapTempToColor(cpuSideTemp.Value, coolColor, hotColor);
        RgbColor gpuColor = MapTempToColor(gpuSideTemp.Value, coolColor, hotColor);

        return parameters.Reversed
            ? new KeyboardZones(gpuColor, gpuColor, cpuColor, cpuColor, brightness)
            : new KeyboardZones(cpuColor, cpuColor, gpuColor, gpuColor, brightness);
    }

    private static RgbColor MapTempToColor(int tempC, RgbColor coolColor, RgbColor hotColor)
    {
        double t = Math.Clamp((tempC - CoolTempC) / (HotTempC - CoolTempC), 0.0, 1.0);
        return RgbColorMath.Lerp(coolColor, hotColor, t);
    }
}
