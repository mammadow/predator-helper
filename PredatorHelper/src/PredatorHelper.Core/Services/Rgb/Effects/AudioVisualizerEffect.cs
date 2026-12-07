using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class AudioVisualizerEffect : IRgbEffect
{
    public RgbEffectMetadata Metadata { get; } = new(
        Id: "audio-visualizer",
        DisplayName: "Audio Visualizer",
        RequiresAudio: true);

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, _, byte brightness, _) = RgbEffectFrameHelper.Normalize(context);
        (RgbColor primary, RgbColor secondary) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        AudioBands bands = context.Audio;
        RgbColor z1 = RenderBand(bands.Bass, primary, secondary);
        RgbColor z2 = RenderBand(bands.LowMid, primary, secondary);
        RgbColor z3 = RenderBand(bands.HighMid, primary, secondary);
        RgbColor z4 = RenderBand(bands.Treble, primary, secondary);

        return parameters.Reversed
            ? new KeyboardZones(z4, z3, z2, z1, brightness)
            : new KeyboardZones(z1, z2, z3, z4, brightness);
    }

    private static RgbColor RenderBand(double bandLevel, RgbColor primary, RgbColor secondary)
    {
        double clamped = double.IsFinite(bandLevel) ? Math.Clamp(bandLevel, 0.0, 1.0) : 0.0;
        RgbColor tint = RgbColorMath.Lerp(primary, secondary, clamped);
        return RgbColorMath.Scale(tint, clamped);
    }
}
