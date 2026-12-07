using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class ScreenAmbientEffect : IRgbEffect
{
    public RgbEffectMetadata Metadata { get; } = new(
        Id: "screen-ambient",
        DisplayName: "Screen Ambient Sync",
        RequiresScreenCapture: true);

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, _, byte brightness, _) = RgbEffectFrameHelper.Normalize(context);
        ScreenColumnColors screen = context.Screen;

        return parameters.Reversed
            ? new KeyboardZones(screen.Zone4, screen.Zone3, screen.Zone2, screen.Zone1, brightness)
            : new KeyboardZones(screen.Zone1, screen.Zone2, screen.Zone3, screen.Zone4, brightness);
    }
}
