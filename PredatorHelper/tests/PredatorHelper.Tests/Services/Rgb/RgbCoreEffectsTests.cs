using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services.Rgb;
using PredatorHelper.Core.Services.Rgb.Effects;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class RgbCoreEffectsTests
{
    private static RgbFrameContext CreateContext(
        TimeSpan? elapsed = null,
        byte brightness = 100,
        SoftwareEffectParameters? parameters = null,
        ThermalSnapshot? thermal = null,
        int? batteryPercent = null,
        bool? isOnAcPower = null)
    {
        TimeSpan actualElapsed = elapsed ?? TimeSpan.Zero;
        return new RgbFrameContext(
            Elapsed: actualElapsed,
            ElapsedStopwatchTicks: actualElapsed.Ticks,
            StopwatchFrequency: TimeSpan.TicksPerSecond,
            Brightness: brightness,
            Parameters: parameters ?? SoftwareEffectParameters.CreateDefault(),
            Thermal: thermal,
            BatteryPercent: batteryPercent,
            IsOnAcPower: isOnAcPower);
    }

    [Fact]
    public void RgbColorMath_Lerp_InterpolatesAndClampsOutOfRangeT()
    {
        var a = new RgbColor(0, 100, 200);
        var b = new RgbColor(200, 200, 0);

        Assert.Equal(a, RgbColorMath.Lerp(a, b, -0.5));
        Assert.Equal(a, RgbColorMath.Lerp(a, b, 0.0));
        Assert.Equal(a, RgbColorMath.Lerp(a, b, double.NaN));
        Assert.Equal(new RgbColor(100, 150, 100), RgbColorMath.Lerp(a, b, 0.5));
        Assert.Equal(b, RgbColorMath.Lerp(a, b, 1.0));
        Assert.Equal(b, RgbColorMath.Lerp(a, b, 2.5));
    }

    [Fact]
    public void RgbColorMath_Scale_ScalesAndClampsFactor()
    {
        var color = new RgbColor(100, 200, 50);

        Assert.Equal(new RgbColor(0, 0, 0), RgbColorMath.Scale(color, -0.5));
        Assert.Equal(new RgbColor(0, 0, 0), RgbColorMath.Scale(color, 0.0));
        Assert.Equal(new RgbColor(0, 0, 0), RgbColorMath.Scale(color, double.NaN));
        Assert.Equal(new RgbColor(50, 100, 25), RgbColorMath.Scale(color, 0.5));
        Assert.Equal(color, RgbColorMath.Scale(color, 1.0));
        Assert.Equal(color, RgbColorMath.Scale(color, 3.0));
    }

    [Fact]
    public void RgbColorMath_FromHsv_MapsPrimaryWrappedAndEdgeColors()
    {
        Assert.Equal(new RgbColor(255, 0, 0), RgbColorMath.FromHsv(0.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(0, 255, 0), RgbColorMath.FromHsv(120.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(0, 0, 255), RgbColorMath.FromHsv(240.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(255, 0, 0), RgbColorMath.FromHsv(360.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(0, 0, 255), RgbColorMath.FromHsv(-120.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(255, 255, 0), RgbColorMath.FromHsv(60.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(0, 255, 255), RgbColorMath.FromHsv(180.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(255, 0, 255), RgbColorMath.FromHsv(300.0, 1.0, 1.0));
        Assert.Equal(new RgbColor(128, 128, 128), RgbColorMath.FromHsv(45.0, 0.0, 0.5));
        Assert.Equal(new RgbColor(0, 0, 0), RgbColorMath.FromHsv(45.0, 1.0, 0.0));
        Assert.Equal(new RgbColor(255, 0, 0), RgbColorMath.FromHsv(double.NaN, 1.0, 1.0));
        Assert.Equal(new RgbColor(255, 0, 0), RgbColorMath.FromHsv(double.PositiveInfinity, 1.0, 1.0));
    }

    [Fact]
    public void Effects_HandleInvalidSpeedNegativeElapsedAndDefaultColorPairConsistently()
    {
        var invalidSpeed = new SoftwareEffectParameters(Speed: double.NaN);
        var zeroSpeed = new SoftwareEffectParameters(Speed: -2.0);
        var effects = new IRgbEffect[]
        {
            new GradientWaveEffect(),
            new RainbowWaveEffect(),
            new BreathingEffect(),
            new SparkleEffect(),
            new CustomTimelineEffect(),
            new TempReactiveEffect(),
            new BatteryBarEffect(),
        };

        foreach (IRgbEffect effect in effects)
        {
            KeyboardZones zNan = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(-5), 80, invalidSpeed));
            KeyboardZones zNeg = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(-1), 80, zeroSpeed));
            Assert.Equal((byte)80, zNan.Brightness);
            Assert.Equal((byte)80, zNeg.Brightness);
        }

        // Passing default primary/secondary resolves Predator Cyan / Secondary fallback identically.
        var defaultPair = new SoftwareEffectParameters(Speed: 2.0);
        KeyboardZones customFallback = new CustomTimelineEffect().RenderFrame(CreateContext(TimeSpan.Zero, 100, defaultPair));
        Assert.Equal(SoftwareEffectParameters.DefaultPrimaryColor, customFallback.Zone1);
    }

    [Fact]
    public void RgbColorMath_MaxBlend_TakesChannelMaximum()
    {
        var a = new RgbColor(10, 220, 80);
        var b = new RgbColor(180, 40, 250);

        Assert.Equal(new RgbColor(180, 220, 250), RgbColorMath.MaxBlend(a, b));
    }

    [Fact]
    public void GradientWaveEffect_RendersGradientAndRespondsToTimeSpeedAndDirection()
    {
        var effect = new GradientWaveEffect();
        Assert.Equal("gradient-wave", effect.Metadata.Id);
        Assert.False(effect.Metadata.RequiresAudio);
        Assert.False(effect.Metadata.RequiresTypingHook);
        Assert.False(effect.Metadata.RequiresScreenCapture);

        var primary = new RgbColor(0, 100, 200);
        var secondary = new RgbColor(200, 20, 40);
        var parameters = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: primary,
            SecondaryColor: secondary);

        KeyboardZones frame0 = effect.RenderFrame(CreateContext(TimeSpan.Zero, brightness: 150, parameters: parameters));
        Assert.Equal((byte)100, frame0.Brightness);
        Assert.Equal(primary, frame0.Zone1);
        Assert.Equal(secondary, frame0.Zone3);
        Assert.NotEqual(frame0.Zone1, frame0.Zone2);

        KeyboardZones frameLater = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(500), brightness: 80, parameters: parameters));
        Assert.Equal((byte)80, frameLater.Brightness);
        Assert.NotEqual(frame0, frameLater);

        KeyboardZones reversed = effect.RenderFrame(CreateContext(
            TimeSpan.FromMilliseconds(500),
            brightness: 80,
            parameters: parameters with { Reversed = true }));
        Assert.NotEqual(frameLater, reversed);

        KeyboardZones doubleSpeedHalfTime = effect.RenderFrame(CreateContext(
            TimeSpan.FromMilliseconds(250),
            brightness: 80,
            parameters: parameters with { Speed = 2.0 }));
        Assert.Equal(frameLater, doubleSpeedHalfTime);
    }

    [Fact]
    public void RainbowWaveEffect_DistributesSpectrumAcrossZonesAndAnimates()
    {
        var effect = new RainbowWaveEffect();
        Assert.Equal("rainbow-wave", effect.Metadata.Id);

        var parameters = SoftwareEffectParameters.CreateDefault() with { Speed = 1.0, Reversed = false };
        KeyboardZones z0 = effect.RenderFrame(CreateContext(TimeSpan.Zero, brightness: 90, parameters: parameters));

        Assert.Equal((byte)90, z0.Brightness);
        var distinct = new HashSet<RgbColor> { z0.Zone1, z0.Zone2, z0.Zone3, z0.Zone4 };
        Assert.Equal(4, distinct.Count);

        KeyboardZones zLater = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(750), brightness: 90, parameters: parameters));
        Assert.NotEqual(z0, zLater);

        KeyboardZones zReversed = effect.RenderFrame(CreateContext(
            TimeSpan.FromMilliseconds(750),
            brightness: 90,
            parameters: parameters with { Reversed = true }));
        Assert.NotEqual(zLater, zReversed);
    }

    [Fact]
    public void BreathingEffect_PulsesSmoothlyBetweenZeroTroughAndPeak()
    {
        var effect = new BreathingEffect();
        Assert.Equal("breathing", effect.Metadata.Id);

        var primary = new RgbColor(0x00, 0xAE, 0xC7);
        var parameters = SoftwareEffectParameters.CreateDefault() with { Speed = 1.0, PrimaryColor = primary };

        KeyboardZones troughStart = effect.RenderFrame(CreateContext(TimeSpan.Zero, brightness: 100, parameters: parameters));
        KeyboardZones rising = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(1.0), brightness: 100, parameters: parameters));
        KeyboardZones peak = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(2.0), brightness: 100, parameters: parameters));
        KeyboardZones falling = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(3.0), brightness: 100, parameters: parameters));
        KeyboardZones troughEnd = effect.RenderFrame(CreateContext(TimeSpan.FromSeconds(4.0), brightness: 100, parameters: parameters));

        var black = new RgbColor(0, 0, 0);
        Assert.Equal(black, troughStart.Zone1);
        Assert.Equal(black, troughStart.Zone4);
        Assert.Equal(primary, peak.Zone1);
        Assert.Equal(primary, peak.Zone4);
        Assert.Equal(black, troughEnd.Zone1);
        Assert.InRange(rising.Zone1.B, (byte)1, (byte)(primary.B - 1));
        Assert.Equal(rising.Zone1, falling.Zone1);

        // Speed = 2.0 halves the period, so peak occurs at 1.0s.
        KeyboardZones fastPeak = effect.RenderFrame(CreateContext(
            TimeSpan.FromSeconds(1.0),
            brightness: 75,
            parameters: parameters with { Speed = 2.0 }));
        Assert.Equal((byte)75, fastPeak.Brightness);
        Assert.Equal(primary, fastPeak.Zone1);
    }

    [Fact]
    public void SparkleEffect_IsDeterministicForElapsedAndBrightness_AndTwinklesAcrossTime()
    {
        var effect = new SparkleEffect();
        Assert.Equal("sparkle", effect.Metadata.Id);

        var parameters = SoftwareEffectParameters.CreateDefault();
        RgbFrameContext ctx1 = CreateContext(TimeSpan.FromMilliseconds(1234), brightness: 85, parameters: parameters);
        RgbFrameContext ctx2 = CreateContext(TimeSpan.FromMilliseconds(5678), brightness: 85, parameters: parameters);

        KeyboardZones firstA = effect.RenderFrame(ctx1);
        KeyboardZones second = effect.RenderFrame(ctx2);
        KeyboardZones firstB = effect.RenderFrame(ctx1);

        Assert.Equal(firstA, firstB);
        Assert.Equal((byte)85, firstA.Brightness);
        Assert.NotEqual(firstA, second);

        KeyboardZones brighter = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(1234), brightness: 40, parameters: parameters));
        Assert.Equal((byte)40, brighter.Brightness);
        Assert.Equal(firstA.Zone1, brighter.Zone1);
    }

    [Fact]
    public void CustomTimelineEffect_HandlesStepSmoothWrapAndEmptyFallback()
    {
        var effect = new CustomTimelineEffect();
        Assert.Equal("custom-timeline", effect.Metadata.Id);

        // Empty / null keyframes fall back cleanly to PrimaryColor.
        var fallbackColor = new RgbColor(0x12, 0x34, 0x56);
        KeyboardZones emptyResult = effect.RenderFrame(CreateContext(
            TimeSpan.FromSeconds(1),
            brightness: 70,
            parameters: SoftwareEffectParameters.CreateDefault() with
            {
                PrimaryColor = fallbackColor,
                CustomKeyframes = [],
            }));
        Assert.Equal(new KeyboardZones(fallbackColor, fallbackColor, fallbackColor, fallbackColor, 70), emptyResult);

        KeyboardZones nullResult = effect.RenderFrame(CreateContext(
            TimeSpan.FromSeconds(1),
            brightness: 70,
            parameters: SoftwareEffectParameters.CreateDefault() with
            {
                PrimaryColor = fallbackColor,
                CustomKeyframes = null,
            }));
        Assert.Equal(emptyResult, nullResult);

        var red = new RgbColor(200, 0, 0);
        var green = new RgbColor(0, 200, 0);
        var blue = new RgbColor(0, 0, 200);
        var keyframes = new List<RgbTimelineKeyframe>
        {
            new(DurationMs: 100, Zone1: red, Zone2: red, Zone3: red, Zone4: red, SmoothTransition: false),
            new(DurationMs: 100, Zone1: green, Zone2: green, Zone3: green, Zone4: green, SmoothTransition: true),
            new(DurationMs: 100, Zone1: blue, Zone2: blue, Zone3: blue, Zone4: blue, SmoothTransition: true),
        };
        var timelineParams = SoftwareEffectParameters.CreateDefault() with
        {
            Speed = 1.0,
            CustomKeyframes = keyframes,
        };

        // Segment 0 (0..100ms) has SmoothTransition = false -> holds exact red mid-segment.
        KeyboardZones stepMid = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(75), parameters: timelineParams));
        Assert.Equal(red, stepMid.Zone1);

        // Segment 1 (100..200ms) has SmoothTransition = true -> midpoint between green and blue.
        KeyboardZones smoothMid = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(150), parameters: timelineParams));
        Assert.Equal(new RgbColor(0, 100, 100), smoothMid.Zone1);

        // Segment 2 (200..300ms) wraps smoothly back to keyframe 0 (red).
        KeyboardZones wrapMid = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(250), parameters: timelineParams));
        Assert.Equal(new RgbColor(100, 0, 100), wrapMid.Zone1);

        // Elapsed past total loop duration (300ms) wraps cleanly.
        KeyboardZones looped = effect.RenderFrame(CreateContext(TimeSpan.FromMilliseconds(450), parameters: timelineParams));
        Assert.Equal(smoothMid, looped);

        // Single valid keyframe + null/zero-duration resilience.
        KeyboardZones singleFrame = effect.RenderFrame(CreateContext(
            TimeSpan.FromMilliseconds(123),
            parameters: timelineParams with
            {
                CustomKeyframes =
                [
                    null!,
                    new RgbTimelineKeyframe(0, red, green, blue, red, SmoothTransition: true),
                ],
            }));
        Assert.Equal(new KeyboardZones(red, green, blue, red, 100), singleFrame);

        // Reversed timeline reverses segment traversal cleanly.
        KeyboardZones reversedMid = effect.RenderFrame(CreateContext(
            TimeSpan.FromMilliseconds(50),
            parameters: timelineParams with { Reversed = true }));
        Assert.Equal(wrapMid, reversedMid);
    }

    [Fact]
    public void TempReactiveEffect_ShiftsFromCoolAt40CToHotAt90C_AndHandlesNullTelemetry()
    {
        var effect = new TempReactiveEffect();
        Assert.Equal("temp-reactive", effect.Metadata.Id);

        var coolColor = new RgbColor(0x00, 0xAE, 0xC7);
        var hotColor = new RgbColor(0xFF, 0x20, 0x60);
        var parameters = SoftwareEffectParameters.CreateDefault() with
        {
            PrimaryColor = coolColor,
            SecondaryColor = hotColor,
        };

        KeyboardZones nullThermal = effect.RenderFrame(CreateContext(brightness: 95, parameters: parameters, thermal: null));
        Assert.Equal(new KeyboardZones(coolColor, coolColor, coolColor, coolColor, 95), nullThermal);

        KeyboardZones allNullSensors = effect.RenderFrame(CreateContext(
            brightness: 95,
            parameters: parameters,
            thermal: new ThermalSnapshot(null, null, null, null, null)));
        Assert.Equal(nullThermal, allNullSensors);

        KeyboardZones cool = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(40, 40, 35, 2000, 2000)));
        Assert.Equal(coolColor, cool.Zone1);
        Assert.Equal(coolColor, cool.Zone4);

        KeyboardZones hot = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(90, 90, 60, 5000, 5000)));
        Assert.Equal(hotColor, hot.Zone1);
        Assert.Equal(hotColor, hot.Zone4);

        KeyboardZones split = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(90, 40, 50, 4500, 2000)));
        Assert.Equal(hotColor, split.Zone1);
        Assert.Equal(hotColor, split.Zone2);
        Assert.Equal(coolColor, split.Zone3);
        Assert.Equal(coolColor, split.Zone4);

        // Single-sensor telemetry populates all four zones; Reversed swaps CPU/GPU sides.
        KeyboardZones cpuOnly = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(90, null, null, null, null)));
        Assert.Equal(hotColor, cpuOnly.Zone1);
        Assert.Equal(hotColor, cpuOnly.Zone4);

        KeyboardZones splitReversed = effect.RenderFrame(CreateContext(
            parameters: parameters with { Reversed = true },
            thermal: new ThermalSnapshot(90, 40, 50, 4500, 2000)));
        Assert.Equal(coolColor, splitReversed.Zone1);
        Assert.Equal(hotColor, splitReversed.Zone4);

        // Out-of-range temps clamp safely to cool/hot ends.
        KeyboardZones freezing = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(15, 20, null, null, null)));
        Assert.Equal(coolColor, freezing.Zone1);
        KeyboardZones overheating = effect.RenderFrame(CreateContext(
            parameters: parameters,
            thermal: new ThermalSnapshot(105, 102, null, null, null)));
        Assert.Equal(hotColor, overheating.Zone1);
    }

    [Fact]
    public void BatteryBarEffect_FillsZonesProportionally_AndHandlesNullBattery()
    {
        var effect = new BatteryBarEffect();
        Assert.Equal("battery-bar", effect.Metadata.Id);

        var parameters = SoftwareEffectParameters.CreateDefault();
        var off = new RgbColor(0, 0, 0);

        KeyboardZones empty = effect.RenderFrame(CreateContext(brightness: 100, parameters: parameters, batteryPercent: 0));
        Assert.Equal(off, empty.Zone1);
        Assert.Equal(off, empty.Zone2);
        Assert.Equal(off, empty.Zone3);
        Assert.Equal(off, empty.Zone4);

        KeyboardZones half = effect.RenderFrame(CreateContext(brightness: 100, parameters: parameters, batteryPercent: 50));
        Assert.NotEqual(off, half.Zone1);
        Assert.NotEqual(off, half.Zone2);
        Assert.Equal(off, half.Zone3);
        Assert.Equal(off, half.Zone4);

        KeyboardZones full = effect.RenderFrame(CreateContext(brightness: 80, parameters: parameters, batteryPercent: 100));
        Assert.Equal((byte)80, full.Brightness);
        Assert.NotEqual(off, full.Zone1);
        Assert.NotEqual(off, full.Zone2);
        Assert.NotEqual(off, full.Zone3);
        Assert.NotEqual(off, full.Zone4);

        KeyboardZones nullBattery = effect.RenderFrame(CreateContext(brightness: 60, parameters: parameters, batteryPercent: null));
        Assert.Equal((byte)60, nullBattery.Brightness);
        Assert.NotEqual(off, nullBattery.Zone1);

        KeyboardZones quarterReversed = effect.RenderFrame(CreateContext(
            brightness: 100,
            parameters: parameters with { Reversed = true },
            batteryPercent: 25));
        Assert.Equal(off, quarterReversed.Zone1);
        Assert.Equal(off, quarterReversed.Zone2);
        Assert.Equal(off, quarterReversed.Zone3);
        Assert.NotEqual(off, quarterReversed.Zone4);
    }

    [Fact]
    public void RgbEffectRegistry_CreateBuiltIn_ExposesAllSevenEffectsAndFallback()
    {
        RgbEffectRegistry registry = RgbEffectRegistry.CreateBuiltIn();

        string[] expectedIds =
        [
            "gradient-wave",
            "rainbow-wave",
            "breathing",
            "sparkle",
            "custom-timeline",
            "temp-reactive",
            "battery-bar",
        ];

        Assert.True(registry.Effects.Count >= expectedIds.Length);
        foreach (string id in expectedIds)
        {
            Assert.True(registry.TryGetEffect(id, out IRgbEffect? effect), $"Missing effect '{id}'.");
            Assert.Equal(id, effect.Metadata.Id);
            Assert.False(string.IsNullOrWhiteSpace(effect.Metadata.DisplayName));
            Assert.False(effect.Metadata.RequiresAudio);
            Assert.False(effect.Metadata.RequiresTypingHook);
            Assert.False(effect.Metadata.RequiresScreenCapture);
        }

        Assert.True(registry.TryGetEffect("RAINBOW-WAVE", out IRgbEffect? caseMatched));
        Assert.Equal("rainbow-wave", caseMatched.Metadata.Id);

        Assert.False(registry.TryGetEffect(null, out _));
        Assert.False(registry.TryGetEffect("   ", out _));
        Assert.False(registry.TryGetEffect("non-existent", out _));

        Assert.Equal("gradient-wave", registry.GetOrFallback(null).Metadata.Id);
        Assert.Equal("gradient-wave", registry.GetOrFallback("non-existent").Metadata.Id);
        Assert.Equal("breathing", registry.GetOrFallback("breathing").Metadata.Id);

        var customOnly = new RgbEffectRegistry([new BreathingEffect()]);
        Assert.Equal("breathing", customOnly.GetOrFallback("missing").Metadata.Id);
        Assert.Throws<ArgumentException>(() => new RgbEffectRegistry([]));
        Assert.Throws<ArgumentException>(() => new RgbEffectRegistry([new BreathingEffect(), new BreathingEffect()]));
    }
}
