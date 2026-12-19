using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services.Rgb;
using PredatorHelper.Core.Services.Rgb.Effects;
using Xunit;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class ChristmasTreeEffectTests
{
    private const double StepSeconds = 0.8;

    private static KeyboardZones Render(double seconds, double speed = 1.0, byte brightness = 100) =>
        new ChristmasTreeEffect().RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.FromSeconds(seconds),
            ElapsedStopwatchTicks: TimeSpan.FromSeconds(seconds).Ticks,
            StopwatchFrequency: TimeSpan.TicksPerSecond,
            Brightness: brightness,
            Parameters: SoftwareEffectParameters.CreateDefault() with { Speed = speed },
            Thermal: null,
            BatteryPercent: null,
            IsOnAcPower: true,
            Audio: default,
            Typing: default,
            Screen: default));

    private static RgbColor[] Zones(KeyboardZones z) => [z.Zone1, z.Zone2, z.Zone3, z.Zone4];

    [Fact]
    public void IsListedAsASoftwareEffect()
    {
        IRgbEffect effect = RgbEffectRegistry.CreateBuiltIn().GetOrFallback(ChristmasTreeEffect.EffectId);

        Assert.Equal(ChristmasTreeEffect.EffectId, effect.Metadata.Id);
        Assert.Equal("Christmas Tree", effect.Metadata.DisplayName);
        Assert.False(effect.Metadata.RequiresAudio || effect.Metadata.RequiresTypingHook || effect.Metadata.RequiresScreenCapture);
    }

    [Fact]
    public void EveryZoneShowsADifferentFestiveColor()
    {
        for (long step = 0; step < 200; step++)
        {
            RgbColor[] colors = Enumerable.Range(0, 4).Select(z => ChristmasTreeEffect.ColorFor(step, z)).ToArray();
            Assert.Equal(4, colors.Distinct().Count());
            Assert.All(colors, c => Assert.Contains(c, ChristmasTreeEffect.Palette));
        }
    }

    [Fact]
    public void AtLeastThreeZonesChangeColorEveryStep()
    {
        for (long step = 1; step < 200; step++)
        {
            int changed = Enumerable.Range(0, 4).Count(z => ChristmasTreeEffect.ColorFor(step, z) != ChristmasTreeEffect.ColorFor(step - 1, z));
            Assert.InRange(changed, 3, 4);
        }
    }

    [Fact]
    public void ChangedZonesFlashDarkFirst_ThenOneZoneTwinkles()
    {
        for (int step = 1; step < 50; step++)
        {
            double start = step * StepSeconds;
            RgbColor[] flash = Zones(Render(start + (0.05 * StepSeconds)));
            RgbColor[] lit = Zones(Render(start + (0.3 * StepSeconds)));
            RgbColor[] twinkle = Zones(Render(start + (0.6 * StepSeconds)));

            for (int z = 0; z < 4; z++)
            {
                bool changed = ChristmasTreeEffect.ColorFor(step, z) != ChristmasTreeEffect.ColorFor(step - 1, z);
                Assert.Equal(changed ? default : ChristmasTreeEffect.ColorFor(step, z), flash[z]);
                Assert.Equal(ChristmasTreeEffect.ColorFor(step, z), lit[z]);
            }

            Assert.Single(twinkle, c => c == default);
        }
    }

    [Fact]
    public void SpeedShortensTheStep_AndBrightnessPassesThrough()
    {
        Assert.Equal(Render(3 * StepSeconds + 0.3), Render((3 * StepSeconds + 0.3) / 2, speed: 2.0));
        Assert.Equal((byte)40, Render(1.0, brightness: 40).Brightness);
    }
}
