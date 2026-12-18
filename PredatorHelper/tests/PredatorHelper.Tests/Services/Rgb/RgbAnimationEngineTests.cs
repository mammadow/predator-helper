using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class RgbAnimationEngineTests
{
    [Fact]
    public void BuiltInRegistry_ContainsAllTenMilestoneThreeEffects()
    {
        RgbEffectRegistry registry = RgbEffectRegistry.CreateBuiltIn();
        string[] allTen =
        [
            "gradient-wave",
            "rainbow-wave",
            "breathing",
            "sparkle",
            "custom-timeline",
            "temp-reactive",
            "battery-bar",
            "audio-visualizer",
            "typing-reactive",
            "screen-ambient",
        ];

        Assert.Equal(10, registry.Effects.Count);
        foreach (string id in allTen)
        {
            Assert.True(registry.TryGetEffect(id, out _), $"Missing built-in effect '{id}'.");
        }
    }

    [Fact]
    public void ApplyLighting_HardwareStaticAndPulsar_UseWmiAndStopSoftwareCapture()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        var audio = new FakeAudioProvider();
        var typing = new FakeTypingSource();
        var screen = new FakeScreenSampler();

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            audioProvider: audio,
            typingSource: typing,
            screenSampler: screen,
            timeProvider: time);

        // First activate software audio visualizer so audio capture starts.
        var swConfig = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer");
        Assert.True(engine.ApplyLighting(swConfig, isOnAcPower: true).IsOk);
        Assert.True(audio.IsActive);

        // Switching to HardwareStatic must stop audio capture and call WMI SetKeyboardZoneColors.
        var staticConfig = CreateLightingConfig(KeyboardLightingLayer.HardwareStatic, "gradient-wave");
        Assert.True(engine.ApplyLighting(staticConfig, isOnAcPower: true).IsOk);
        Assert.False(audio.IsActive);
        Assert.Equal(1, audio.StopCount);
        Assert.Equal(1, wmi.SetZonesCount);
        Assert.Equal(staticConfig.StaticZones, wmi.LastStaticZones);
        Assert.Equal(KeyboardLightingLayer.HardwareStatic, engine.CurrentState.ActiveLayer);
        Assert.False(engine.CurrentState.IsStreaming);
        Assert.True(engine.CurrentState.HardwareLayerApplied);

        // Switching to HardwarePulsar calls WMI SetKeyboardPulsarEffect cleanly.
        var pulsarConfig = CreateLightingConfig(KeyboardLightingLayer.HardwarePulsar, "gradient-wave");
        Assert.True(engine.ApplyLighting(pulsarConfig, isOnAcPower: true).IsOk);
        Assert.Equal(1, wmi.SetPulsarCount);
        Assert.Equal(pulsarConfig.Pulsar, wmi.LastPulsar);
        Assert.Equal(KeyboardLightingLayer.HardwarePulsar, engine.CurrentState.ActiveLayer);
    }

    [Fact]
    public void ApplyLighting_FirmwareStaticEffect_StoresThePickedColourInEveryZone()
    {
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(wmi, new FastKeyboardRgbDriver(ec), ec, timeProvider: new FakeTimeProvider());
        var color = new RgbColor(0xFF, 0x20, 0x60);
        KeyboardLightingConfig config = CreateLightingConfig(KeyboardLightingLayer.HardwarePulsar, "gradient-wave") with
        {
            Pulsar = new PulsarEffectConfig(PulsarEffect.Static, 5, 70, 1, color),
        };

        Assert.True(engine.ApplyLighting(config, isOnAcPower: true).IsOk);

        // The firmware's Static effect shows the stored zone colours, not the colour in the effect call.
        Assert.Equal(0, wmi.SetPulsarCount);
        Assert.Equal(1, wmi.SetZonesCount);
        Assert.Equal(new KeyboardZones(color, color, color, color, 70), wmi.LastStaticZones);
        Assert.Equal(new KeyboardZones(color, color, color, color, 70), engine.CurrentState.CurrentZones);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // the toggle is off: the exact picked bytes go out
    [InlineData(false, true, false)] // unknown keyboard: no profile, nothing to correct with
    public void ApplyLighting_HardwareStatic_CorrectsColorsOnlyWithProfileAndToggle(bool withProfile, bool toggle, bool expectCorrected)
    {
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        KeyboardColorProfile? profile = withProfile ? KeyboardColorProfile.Phn1671 : null;
        using var engine = new RgbAnimationEngine(
            wmi, new FastKeyboardRgbDriver(ec), ec, timeProvider: new FakeTimeProvider(), colorProfile: profile);
        KeyboardLightingConfig config = CreateLightingConfig(KeyboardLightingLayer.HardwareStatic, "gradient-wave") with
        {
            StaticZones = new KeyboardZones(
                new RgbColor(0xFF, 0xFF, 0xFF),
                new RgbColor(0x80, 0x80, 0x80),
                new RgbColor(0xFF, 0x00, 0x00),
                new RgbColor(0x00, 0x00, 0x00),
                60),
            ColorCorrection = toggle,
        };

        Assert.True(engine.ApplyLighting(config, isOnAcPower: true).IsOk);

        KeyboardZones expected = expectCorrected
            ? new KeyboardZones(
                new RgbColor(0xFF, 0xB7, 0x70),
                new RgbColor(0x3D, 0x2C, 0x1B),
                new RgbColor(0xFF, 0x00, 0x00),
                new RgbColor(0x00, 0x00, 0x00),
                60)
            : config.StaticZones;
        Assert.Equal(expected, wmi.LastStaticZones);
        Assert.Equal(config.StaticZones, engine.CurrentState.CurrentZones);
        Assert.Same(profile, engine.ColorProfile);
    }

    [Fact]
    public void ApplyLighting_FirmwareEffects_SendTheCorrectedColor()
    {
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(
            wmi, new FastKeyboardRgbDriver(ec), ec, timeProvider: new FakeTimeProvider(), colorProfile: KeyboardColorProfile.Phn1671);
        var white = new RgbColor(0xFF, 0xFF, 0xFF);
        var neutral = new RgbColor(0xFF, 0xB7, 0x70);
        KeyboardLightingConfig wave = CreateLightingConfig(KeyboardLightingLayer.HardwarePulsar, "gradient-wave") with
        {
            Pulsar = new PulsarEffectConfig(PulsarEffect.Wave, 5, 70, 1, white),
        };

        Assert.True(engine.ApplyLighting(wave, isOnAcPower: true).IsOk);
        Assert.Equal(wave.Pulsar with { Color = neutral }, wmi.LastPulsar);
        Assert.Equal(white, engine.CurrentState.CurrentZones.Zone1);

        KeyboardLightingConfig staticEffect = wave with { Pulsar = wave.Pulsar with { Effect = PulsarEffect.Static } };
        Assert.True(engine.ApplyLighting(staticEffect, isOnAcPower: true).IsOk);
        Assert.Equal(new KeyboardZones(neutral, neutral, neutral, neutral, 70), wmi.LastStaticZones);
        Assert.Equal(new KeyboardZones(white, white, white, white, 70), engine.CurrentState.CurrentZones);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SoftwareEffect_CorrectsTheFramesItWritesButPublishesTheRequestedColors(bool toggle)
    {
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(
            wmi, new FastKeyboardRgbDriver(ec), ec, timeProvider: new FakeTimeProvider(), colorProfile: KeyboardColorProfile.Phn1671);
        var picked = new RgbColor(0xFF, 0xFF, 0xFF);
        var steadyParams = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: picked,
            SecondaryColor: picked,
            CustomKeyframes: [new RgbTimelineKeyframe(1000, picked, picked, picked, picked, SmoothTransition: false)]);
        KeyboardLightingConfig config =
            CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "custom-timeline", parameters: steadyParams) with
            {
                ColorCorrection = toggle,
            };
        var rendered = new List<KeyboardZones>();
        engine.FrameRendered += rendered.Add;

        Assert.True(engine.ApplyLighting(config, isOnAcPower: true).IsOk);

        KeyboardZones published = engine.CurrentState.CurrentZones;
        Assert.Equal(picked, published.Zone1);
        Assert.All(rendered, frame => Assert.Equal(picked, frame.Zone1));
        Assert.Equal(
            toggle ? KeyboardColorCorrection.Correct(published, KeyboardColorProfile.Phn1671) : published,
            ec.LastWrittenZones);
    }

    [Fact]
    public async Task SoftwareEffect_ModeLedFlashYield_HoldsFramesFor600MsAndForcesRepaintEvenIfFrameUnchanged()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        using var modeLed = new ModeLedDaemon(ec, time, settleDelay: TimeSpan.Zero, rgbYieldDuration: TimeSpan.FromMilliseconds(600));
        // Custom colours for the target modes: only a custom preset makes the daemon send 0xCD (the flash).
        Dictionary<ThermalMode, ModeLedRule> flashingRules = AppConfig.CreateDefaultModeLedRules();
        flashingRules[ThermalMode.Turbo] = new ModeLedRule(7, ModeLedEffect.Static, 0);
        flashingRules[ThermalMode.Performance] = new ModeLedRule(7, ModeLedEffect.Static, 0);
        modeLed.UpdateRules(flashingRules, restoreStockOnExit: false);

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            modeLedDaemon: modeLed,
            timeProvider: time);

        // Use custom-timeline with a steady single color so subsequent frames would otherwise match the pre-flash frame!
        var steadyColor = new RgbColor(0, 180, 255);
        var steadyParams = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: steadyColor,
            SecondaryColor: steadyColor,
            CustomKeyframes: [new RgbTimelineKeyframe(1000, steadyColor, steadyColor, steadyColor, steadyColor, SmoothTransition: false)]);
        var config = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "custom-timeline", parameters: steadyParams);

        Assert.True(engine.ApplyLighting(config, isOnAcPower: true).IsOk);
        int writesAfterInitial = ec.LightingSequenceCount;
        Assert.Equal(1, writesAfterInitial);

        // Trigger Mode-LED hardware flash (emits HardwareFlashTriggered(600ms)).
        Assert.True((await modeLed.ApplyForModeAsync(ThermalMode.Turbo, waitSettleDelay: false)).IsOk);
        ec.LightingSequenceCount = 0;

        // Ticks within 600 ms yield window must not emit software frames.
        time.Advance(TimeSpan.FromMilliseconds(200));
        time.Advance(TimeSpan.FromMilliseconds(350));
        Assert.Equal(0, ec.LightingSequenceCount);

        // Crossing 600 ms must force a repaint EVEN THOUGH computed KeyboardZones equals pre-flash frame!
        time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.True(ec.LightingSequenceCount >= 1, "Expected forced repaint immediately after 600ms yield.");
    }

    [Fact]
    public void SoftwareEffect_LazyCaptureLifecycle_StartsAndStopsOnlyMatchingProviderAcrossSwitchesAndPauses()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        var session = new FakeSessionDisplayWatcher();
        var audio = new FakeAudioProvider();
        var typing = new FakeTypingSource();
        var screen = new FakeScreenSampler();

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            sessionDisplayWatcher: session,
            audioProvider: audio,
            typingSource: typing,
            screenSampler: screen,
            timeProvider: time);

        // 1. Audio Visualizer -> only Audio starts.
        Assert.True(engine.ApplyLighting(CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer"), isOnAcPower: true).IsOk);
        Assert.True(audio.IsActive);
        Assert.False(typing.IsActive);
        Assert.False(screen.IsActive);

        // 2. Typing Reactive -> stops Audio, starts Typing.
        Assert.True(engine.ApplyLighting(CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "typing-reactive"), isOnAcPower: true).IsOk);
        Assert.False(audio.IsActive);
        Assert.True(typing.IsActive);
        Assert.False(screen.IsActive);

        // 3. Screen Ambient -> stops Typing, starts Screen.
        Assert.True(engine.ApplyLighting(CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "screen-ambient"), isOnAcPower: true).IsOk);
        Assert.False(audio.IsActive);
        Assert.False(typing.IsActive);
        Assert.True(screen.IsActive);

        // 4. Session lock pauses & stops Screen; unlock resumes & restarts Screen.
        session.SetSessionLocked(true);
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(screen.IsActive);

        session.SetSessionLocked(false);
        Assert.False(engine.CurrentState.IsPaused);
        Assert.True(screen.IsActive);

        // 5. Display off pauses & stops Screen; display on resumes.
        session.SetDisplayOff(true);
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(screen.IsActive);

        session.SetDisplayOff(false);
        Assert.False(engine.CurrentState.IsPaused);
        Assert.True(screen.IsActive);

        // 6. Battery pause stops capture; AC restores.
        Assert.True(engine.OnPowerSourceChanged(isOnAcPower: false).IsOk);
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(screen.IsActive);

        Assert.True(engine.OnPowerSourceChanged(isOnAcPower: true).IsOk);
        Assert.False(engine.CurrentState.IsPaused);
        Assert.True(screen.IsActive);

        // 7. System suspend stops capture; resume restarts.
        engine.OnSystemSuspending();
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(screen.IsActive);

        engine.OnSystemResumed(isOnAcPower: true);
        Assert.False(engine.CurrentState.IsPaused);
        Assert.True(screen.IsActive);

        // 8. Brightness == 0 emits zero-brightness frame once then pauses & stops capture.
        ec.LastWrittenZones = null;
        var zeroBright = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "screen-ambient", softwareBrightness: 0);
        Assert.True(engine.ApplyLighting(zeroBright, isOnAcPower: true).IsOk);
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(screen.IsActive);
        Assert.NotNull(ec.LastWrittenZones);
        Assert.Equal((byte)0, ec.LastWrittenZones!.Value.Brightness);

        // 9. Restore active and verify Dispose stops capture cleanly.
        Assert.True(engine.ApplyLighting(CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer"), isOnAcPower: true).IsOk);
        Assert.True(audio.IsActive);
        engine.Dispose();
        Assert.False(audio.IsActive);
    }

    [Fact]
    public void SoftwareEffect_EcUnavailableAndBusErrors_PausesGracefullyAndHonorsExponentialBackoff()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient { IsAvailable = false };
        var driver = new FastKeyboardRgbDriver(ec);
        var audio = new FakeAudioProvider();

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            audioProvider: audio,
            timeProvider: time);

        // EC unavailable: software pauses cleanly without erroring, audio stays stopped.
        var swConfig = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer");
        HardwareResult swRes = engine.ApplyLighting(swConfig, isOnAcPower: true);
        Assert.True(swRes.IsOk);
        Assert.True(engine.CurrentState.IsPaused);
        Assert.False(audio.IsActive);
        Assert.Equal(0, ec.LightingSequenceCount);

        // Hardware WMI static still works when EC is unavailable.
        var staticConfig = CreateLightingConfig(KeyboardLightingLayer.HardwareStatic, "gradient-wave");
        Assert.True(engine.ApplyLighting(staticConfig, isOnAcPower: true).IsOk);
        Assert.Equal(1, wmi.SetZonesCount);

        // Re-enable EC and simulate 2 consecutive bus errors -> RecommendedBackoffDelay == 100 ms.
        ec.IsAvailable = true;
        ec.NextLightingResult = HardwareResult.Fail(HardwareStatus.BusError, "SMBus busy");
        ec.ConsecutiveBusErrors = 2; // 100 ms backoff

        var waveConfig = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "rainbow-wave", fpsCap: 25); // 40 ms period
        _ = engine.ApplyLighting(waveConfig, isOnAcPower: true);
        Assert.Equal(1, ec.LightingSequenceCount);

        // Advancing 40 ms and 40 ms (total 80 ms < 100 ms backoff) must skip EC retries.
        time.Advance(TimeSpan.FromMilliseconds(40));
        time.Advance(TimeSpan.FromMilliseconds(40));
        Assert.Equal(1, ec.LightingSequenceCount);

        // Recover bus errors and advance past 100 ms -> resumes cleanly.
        ec.NextLightingResult = HardwareResult.Ok();
        ec.ConsecutiveBusErrors = 0;
        time.Advance(TimeSpan.FromMilliseconds(40)); // total 120 ms >= 100 ms
        Assert.True(ec.LightingSequenceCount >= 2);
    }

    [Fact]
    public async Task ScenarioEngine_WithRgbEngine_PreservesLightingOnManualModeOverride_AndSyncsOnGameSwitchAndBattery()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        var audio = new FakeAudioProvider();
        var modeLed = new ModeLedDaemon(ec, time, settleDelay: TimeSpan.Zero);
        var power = new FakePowerPlanWatcher { IsOnAcPower = true };
        var procs = new FakeProcessSnapshotProvider();
        var winKey = new FakeWindowsKeyFilter();
        var fanEngine = new FakeFanCurveEngine();
        var display = new FakeDisplayController();
        var nvApi = new FakeNvApiController();
        var batteryWmi = new FakeBatteryWmi();

        using var rgb = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            modeLedDaemon: modeLed,
            audioProvider: audio,
            timeProvider: time);

        using var scenarioEngine = new ScenarioEngine(
            wmi,
            nvApi,
            display,
            fanEngine,
            modeLed,
            power,
            procs,
            winKey,
            batteryWmi,
            rgb);

        AppConfig defaults = AppConfig.CreateDefault();
        ScenarioProfile daily = defaults.Scenarios[0];
        ScenarioProfile gaming = defaults.Scenarios[1] with
        {
            Lighting = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer"),
            LinkedExecutables = ["cyberpunk2077.exe"],
        };
        AppConfig config = defaults with { Scenarios = [daily, gaming] };

        Assert.True((await scenarioEngine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(KeyboardLightingLayer.HardwareStatic, rgb.CurrentState.ActiveLayer);
        Assert.False(audio.IsActive);

        // Game launches -> switches lighting to Software audio-visualizer.
        procs.Running.Add("cyberpunk2077.exe");
        Assert.True((await scenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(KeyboardLightingLayer.SoftwareEffect, rgb.CurrentState.ActiveLayer);
        Assert.Equal("audio-visualizer", rgb.CurrentState.ActiveEffectId);
        Assert.True(audio.IsActive);

        // Manual thermal mode override preserves active scenario lighting (audio-visualizer stays active!).
        int zonesWritesBefore = wmi.SetZonesCount;
        Assert.True((await scenarioEngine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance)).IsOk);
        Assert.Equal(KeyboardLightingLayer.SoftwareEffect, rgb.CurrentState.ActiveLayer);
        Assert.Equal("audio-visualizer", rgb.CurrentState.ActiveEffectId);
        Assert.Equal(zonesWritesBefore, wmi.SetZonesCount);

        // Battery unplug -> pauses software RGB (PauseSoftwareOnBattery == true) & stops audio capture.
        Assert.True((await scenarioEngine.HandlePowerSourceChangedAsync(false)).IsOk);
        Assert.True(rgb.CurrentState.IsPaused);
        Assert.False(audio.IsActive);

        // Suspend & resume forwards cleanly.
        Assert.True(scenarioEngine.HandleSystemSuspending().IsOk);
        Assert.True(rgb.CurrentState.IsPaused);
        Assert.True((await scenarioEngine.HandleSystemResumedAsync()).IsOk);
    }

    [Fact]
    public async Task SoftwareEffect_ConcurrentLockAndDispose_NeverLeaksCaptureOrStaleStreamingState()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        var session = new FakeSessionDisplayWatcher();
        var enteredStart = new ManualResetEventSlim(false);
        var releaseStart = new ManualResetEventSlim(false);
        var audio = new BlockingStartAudioProvider(enteredStart, releaseStart);

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            sessionDisplayWatcher: session,
            audioProvider: audio,
            timeProvider: time);

        var swConfig = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "audio-visualizer");
        Task<HardwareResult> applyTask = Task.Run(() => engine.ApplyLighting(swConfig, isOnAcPower: true));
        Assert.True(enteredStart.Wait(TimeSpan.FromSeconds(2)));

        // Trigger Dispose while ApplyLighting is blocked inside capture Start; once unblocked,
        // serialized Dispose stops capture and keeps final state strictly Disposed/non-streaming.
        Task disposeTask = Task.Run(() => engine.Dispose());
        await Task.Delay(30);
        releaseStart.Set();

        await Task.WhenAll(applyTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(audio.IsActive);
        Assert.Equal("Disposed", engine.CurrentState.PauseReason);
        Assert.False(engine.CurrentState.IsStreaming);
    }

    [Fact]
    public async Task SoftwareEffect_FlashTriggeredMidFrame_PreservesForcedRepaintOnNextTick()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        var driver = new FastKeyboardRgbDriver(ec);
        using var modeLed = new ModeLedDaemon(ec, time, settleDelay: TimeSpan.Zero, rgbYieldDuration: TimeSpan.FromMilliseconds(600));
        // Custom colours for the target modes: only a custom preset makes the daemon send 0xCD (the flash).
        Dictionary<ThermalMode, ModeLedRule> flashingRules = AppConfig.CreateDefaultModeLedRules();
        flashingRules[ThermalMode.Turbo] = new ModeLedRule(7, ModeLedEffect.Static, 0);
        flashingRules[ThermalMode.Performance] = new ModeLedRule(7, ModeLedEffect.Static, 0);
        modeLed.UpdateRules(flashingRules, restoreStockOnExit: false);

        using var engine = new RgbAnimationEngine(
            wmi,
            driver,
            ec,
            modeLedDaemon: modeLed,
            timeProvider: time);

        var steadyColor = new RgbColor(10, 190, 220);
        var steadyParams = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: steadyColor,
            SecondaryColor: steadyColor,
            CustomKeyframes: [new RgbTimelineKeyframe(1000, steadyColor, steadyColor, steadyColor, steadyColor, SmoothTransition: false)]);
        var config = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "custom-timeline", parameters: steadyParams);

        // Fire Mode-LED flash synchronously mid-write during frame 1 inside ApplyLighting.
        bool flashFiredInsideWrite = false;
        ec.BeforeSequenceAction = () =>
        {
            if (!flashFiredInsideWrite)
            {
                flashFiredInsideWrite = true;
                modeLed.ApplyForModeAsync(ThermalMode.Performance, waitSettleDelay: false).GetAwaiter().GetResult();
            }
        };

        Assert.True(engine.ApplyLighting(config, isOnAcPower: true).IsOk);
        Assert.True(flashFiredInsideWrite);
        ec.LightingSequenceCount = 0;

        // While inside 600ms yield, ticks stay silent; once 600ms passes, forced repaint STILL runs despite unchanged color!
        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(450));
        Assert.True(ec.LightingSequenceCount >= 1);
    }

    [Fact]
    public void HoldForPresetFlash_KeepsFramesOffTheEcForTheWholeHold_ThenRepaintsTheUnchangedFrame()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(new FakeGamingWmi(), new FastKeyboardRgbDriver(ec), ec, timeProvider: time);
        Assert.True(engine.ApplyLighting(CreateSteadySoftwareConfig(), isOnAcPower: true).IsOk);
        Assert.Equal(1, ec.LightingSequenceCount);

        engine.HoldForPresetFlash(PresetFlash.Duration);
        ec.LightingSequenceCount = 0;

        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        // The frame hasn't changed, but the flash painted over it, so it's sent again as soon as the hold ends.
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    [Fact]
    public void HoldForPresetFlash_AShorterHoldKeepsTheLongerOne_AndALaterHoldExtendsIt()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(new FakeGamingWmi(), new FastKeyboardRgbDriver(ec), ec, timeProvider: time);
        Assert.True(engine.ApplyLighting(CreateSteadySoftwareConfig(), isOnAcPower: true).IsOk);

        engine.HoldForPresetFlash(PresetFlash.Duration);
        ec.LightingSequenceCount = 0;

        time.Advance(TimeSpan.FromMilliseconds(1000));
        engine.HoldForPresetFlash(TimeSpan.FromMilliseconds(500));
        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.Equal(0, ec.LightingSequenceCount);

        // 1.9 s in: a new flash starts, so the hold now ends at 3.9 s.
        engine.HoldForPresetFlash(PresetFlash.Duration);
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    [Fact]
    public async Task HoldForPresetFlash_ReturnsOnlyOnceTheFrameBeingWrittenIsDone()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(new FakeGamingWmi(), new FastKeyboardRgbDriver(ec), ec, timeProvider: time);
        using var writing = new ManualResetEventSlim(false);
        using var finishWrite = new ManualResetEventSlim(false);
        ec.BeforeSequenceAction = () =>
        {
            writing.Set();
            finishWrite.Wait(TimeSpan.FromSeconds(5));
        };

        Task<HardwareResult> applyTask = Task.Run(() => engine.ApplyLighting(CreateSteadySoftwareConfig(), isOnAcPower: true));
        Assert.True(writing.Wait(TimeSpan.FromSeconds(5)));

        Task holdTask = Task.Run(() => engine.HoldForPresetFlash(PresetFlash.Duration));
        await Task.Delay(100);
        Assert.False(holdTask.IsCompleted, "The hold returned while a frame was still on its way to the EC.");

        finishWrite.Set();
        await holdTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((await applyTask.WaitAsync(TimeSpan.FromSeconds(5))).IsOk);
        ec.BeforeSequenceAction = null;
        ec.LightingSequenceCount = 0;

        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        // The frame written as the hold began may have landed in the flash: it's repainted afterwards.
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    [Fact]
    public void HoldForPresetFlash_StartingWhileAFrameIsRendered_KeepsThatFrameOffTheEc()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        var effect = new CallbackEffect();
        using var engine = new RgbAnimationEngine(
            new FakeGamingWmi(),
            new FastKeyboardRgbDriver(ec),
            ec,
            effectRegistry: new RgbEffectRegistry([effect]),
            timeProvider: time);

        // The first frame checks for a hold before rendering, and the hold starts while it renders.
        bool holdNextRender = true;
        effect.OnRender = () =>
        {
            if (holdNextRender)
            {
                holdNextRender = false;
                engine.HoldForPresetFlash(PresetFlash.Duration);
            }
        };

        Assert.True(engine.ApplyLighting(CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, CallbackEffect.Id), isOnAcPower: true).IsOk);
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    [Fact]
    public void HoldForPresetFlash_ZeroBrightnessFrameWaitsForTheHoldToEnd()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        using var engine = new RgbAnimationEngine(new FakeGamingWmi(), new FastKeyboardRgbDriver(ec), ec, timeProvider: time);

        engine.HoldForPresetFlash(PresetFlash.Duration);
        KeyboardLightingConfig zeroBrightness = CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "breathing", softwareBrightness: 0);
        Assert.True(engine.ApplyLighting(zeroBrightness, isOnAcPower: true).IsOk);
        Assert.Equal("BrightnessZero", engine.CurrentState.PauseReason);
        Assert.Equal(0, ec.LightingSequenceCount);

        // No frame loop runs at brightness 0; the end of the hold sends the dark frame itself.
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
        Assert.Equal((byte)0, ec.LastWrittenZones!.Value.Brightness);
    }

    [Fact]
    public void ModeKeyPress_HoldsFramesUntilAcersAgentHasSetTheModeAndTheFlashIsOver()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient();
        var modeKey = new FakeModeKeySource();
        using var engine = new RgbAnimationEngine(
            new FakeGamingWmi(),
            new FastKeyboardRgbDriver(ec),
            ec,
            modeKeySource: modeKey,
            timeProvider: time);
        Assert.True(engine.ApplyLighting(CreateSteadySoftwareConfig(), isOnAcPower: true).IsOk);
        ec.LightingSequenceCount = 0;

        // APGeEvent comes about 450 ms before Acer's agent sets the next mode.
        modeKey.Press();
        time.Advance(PresetFlash.AfterModeKeyPress - TimeSpan.FromMilliseconds(1));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);

        engine.Dispose();
        Assert.False(modeKey.HasSubscribers);
    }

    [Fact]
    public async Task ExternalModeChange_HoldsFramesFromWhenThePollSeesIt_EvenWithoutAModeLedRule()
    {
        var time = new FakeTimeProvider();
        var ec = new FakeEcClient { CurrentEcMode = ThermalMode.Balanced };
        using var modeLed = new ModeLedDaemon(ec, time);
        modeLed.UpdateRules(new Dictionary<ThermalMode, ModeLedRule>(), restoreStockOnExit: false);
        int flashSignals = 0;
        modeLed.HardwareFlashTriggered += _ => flashSignals++;

        using var engine = new RgbAnimationEngine(
            new FakeGamingWmi(),
            new FastKeyboardRgbDriver(ec),
            ec,
            modeLedDaemon: modeLed,
            timeProvider: time);
        Assert.True(engine.ApplyLighting(CreateSteadySoftwareConfig(), isOnAcPower: true).IsOk);
        Assert.True((await modeLed.PollOnceAsync()).IsOk);
        ec.LightingSequenceCount = 0;

        // Another program (or the Mode button through Acer's agent) sets Turbo; the EC is already flashing.
        ec.CurrentEcMode = ThermalMode.Turbo;
        Assert.True((await modeLed.PollOnceAsync()).IsOk);
        Assert.Equal(0, flashSignals);

        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    [Fact]
    public async Task ScenarioEngine_SettingTheMode_HoldsFramesFromBeforeTheWmiCallUntilTheFlashAfterItIsOver()
    {
        var time = new FakeTimeProvider();
        var wmi = new FakeGamingWmi();
        var ec = new FakeEcClient();
        using var modeLed = new ModeLedDaemon(ec, time, settleDelay: TimeSpan.Zero);
        using var rgb = new RgbAnimationEngine(wmi, new FastKeyboardRgbDriver(ec), ec, modeLedDaemon: modeLed, timeProvider: time);
        using var scenarioEngine = new ScenarioEngine(
            wmi,
            new FakeNvApiController(),
            new FakeDisplayController(),
            new FakeFanCurveEngine(),
            modeLed,
            new FakePowerPlanWatcher { IsOnAcPower = true },
            new FakeProcessSnapshotProvider(),
            new FakeWindowsKeyFilter(),
            new FakeBatteryWmi(),
            rgb);

        // No Mode LED rules, so the mode set's own flash is the only one.
        AppConfig defaults = AppConfig.CreateDefault();
        AppConfig config = defaults with
        {
            Scenarios = [defaults.Scenarios[0] with { Lighting = CreateSteadySoftwareConfig() }],
            Global = defaults.Global with { ModeLedRules = new Dictionary<ThermalMode, ModeLedRule>() },
        };

        // Startup sets the mode too: the effect's first frame waits for that flash to end.
        Assert.True((await scenarioEngine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(0, ec.LightingSequenceCount);
        time.Advance(PresetFlash.Duration);
        Assert.Equal(1, ec.LightingSequenceCount);

        // A slow WMI call (500 ms). Frames due during it stay off the EC.
        int framesSentDuringCall = -1;
        wmi.OnSetThermalMode = mode =>
        {
            int before = ec.LightingSequenceCount;
            _ = rgb.TickOnce();
            time.Advance(TimeSpan.FromMilliseconds(500));
            framesSentDuringCall = ec.LightingSequenceCount - before;
        };

        Assert.True((await scenarioEngine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance)).IsOk);
        Assert.Equal(0, framesSentDuringCall);
        wmi.OnSetThermalMode = null;
        ec.LightingSequenceCount = 0;

        // The flash starts after the call returns, so the hold runs 2 s from then, not from before the call.
        time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, ec.LightingSequenceCount);

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, ec.LightingSequenceCount);
    }

    private static KeyboardLightingConfig CreateSteadySoftwareConfig()
    {
        // One steady colour, so a frame is only sent again when a repaint is forced.
        var steadyColor = new RgbColor(0, 180, 255);
        var steadyParams = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: steadyColor,
            SecondaryColor: steadyColor,
            CustomKeyframes: [new RgbTimelineKeyframe(1000, steadyColor, steadyColor, steadyColor, steadyColor, SmoothTransition: false)]);
        return CreateLightingConfig(KeyboardLightingLayer.SoftwareEffect, "custom-timeline", parameters: steadyParams);
    }

    private static KeyboardLightingConfig CreateLightingConfig(
        KeyboardLightingLayer layer,
        string effectId,
        byte softwareBrightness = 80,
        int fpsCap = 20,
        bool pauseOnBattery = true,
        SoftwareEffectParameters? parameters = null) =>
        new(
            ActiveLayer: layer,
            StaticZones: new KeyboardZones(
                new RgbColor(10, 20, 30),
                new RgbColor(40, 50, 60),
                new RgbColor(70, 80, 90),
                new RgbColor(100, 110, 120),
                90),
            Pulsar: new PulsarEffectConfig(PulsarEffect.Wave, 5, 85, 1, new RgbColor(0, 174, 199)),
            SoftwareEffectId: effectId,
            SoftwareBrightness: softwareBrightness,
            SoftwareFpsCap: fpsCap,
            PauseSoftwareOnBattery: pauseOnBattery,
            SoftwareParameters: parameters ?? SoftwareEffectParameters.CreateDefault());

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private long _ticks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var timer = new FakeTimer(this, callback, state, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
        }

        public void Advance(TimeSpan delta)
        {
            long target = Volatile.Read(ref _ticks) + delta.Ticks;
            while (true)
            {
                FakeTimer? nextDue = null;
                long earliest = long.MaxValue;
                lock (_lock)
                {
                    foreach (FakeTimer t in _timers)
                    {
                        if (!t.Disposed && t.NextFireTicks >= 0 && t.NextFireTicks <= target && t.NextFireTicks < earliest)
                        {
                            earliest = t.NextFireTicks;
                            nextDue = t;
                        }
                    }

                    if (nextDue is null)
                    {
                        Volatile.Write(ref _ticks, target);
                        return;
                    }

                    Volatile.Write(ref _ticks, Math.Max(Volatile.Read(ref _ticks), earliest));
                    nextDue.ScheduleNext();
                }

                nextDue.Fire();
            }
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _period = period;
                NextFireTicks = dueTime == Timeout.InfiniteTimeSpan ? -1 : owner.GetTimestamp() + dueTime.Ticks;
            }

            public long NextFireTicks { get; private set; }
            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    _period = period;
                    NextFireTicks = dueTime == Timeout.InfiniteTimeSpan ? -1 : _owner.GetTimestamp() + dueTime.Ticks;
                    return true;
                }
            }

            public void ScheduleNext()
            {
                NextFireTicks = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? -1
                    : _owner.GetTimestamp() + _period.Ticks;
            }

            public void Fire() => _callback(_state);

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeEcClient : IIt5570EcClient
    {
        public bool IsAvailable { get; set; } = true;
        public int ConsecutiveBusErrors { get; set; }
        public HardwareResult NextLightingResult { get; set; } = HardwareResult.Ok();
        public int LightingSequenceCount { get; set; }
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public KeyboardZones? LastWrittenZones { get; set; }
        public Action? BeforeSequenceAction { get; set; }

        public HardwareResult Initialize() => HardwareResult.Ok();
        public byte ReadXram(ushort addr) => 0;
        public ThermalMode? ReadCurrentEcMode() => CurrentEcMode;
        public (byte FanA, byte FanB) ReadFanPwmDuty() => (50, 50);
        public void WriteSmbusDRegister(ushort addr, byte value) { }

        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            BeforeSequenceAction?.Invoke();
            LightingSequenceCount++;
            foreach (SmbusStep step in steps)
            {
                if (step.Kind == SmbusStepKind.BlockWrite && step.BlockData is { Length: 13 } data)
                {
                    LastWrittenZones = new KeyboardZones(
                        new RgbColor(data[0], data[1], data[2]),
                        new RgbColor(data[3], data[4], data[5]),
                        new RgbColor(data[6], data[7], data[8]),
                        new RgbColor(data[9], data[10], data[11]),
                        data[12]);
                }
            }

            return NextLightingResult;
        }

        public void Dispose() { }
    }

    private sealed class FakeGamingWmi : IAcerGamingWmi
    {
        public int SetZonesCount { get; private set; }
        public int SetPulsarCount { get; private set; }
        public KeyboardZones LastStaticZones { get; private set; }
        public PulsarEffectConfig LastPulsar { get; private set; }
        public ThermalMode CurrentMode { get; private set; } = ThermalMode.Balanced;
        public Action<ThermalMode>? OnSetThermalMode { get; set; }

        public HardwareResult<ThermalMode> GetThermalMode() => HardwareResult<ThermalMode>.Ok(CurrentMode);

        public HardwareResult SetThermalMode(ThermalMode mode)
        {
            OnSetThermalMode?.Invoke(mode);
            CurrentMode = mode;
            return HardwareResult.Ok();
        }

        public HardwareResult<ulong> GetSupportedProfilesRaw() => HardwareResult<ulong>.Ok(0x73);
        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both) =>
            HardwareResult<FanBehaviorState>.Ok(new FanBehaviorState(FanMode.Auto, FanMode.Auto));
        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode) => HardwareResult.Ok();
        public HardwareResult SetFanSpeed(byte fanIndex, byte percent) => HardwareResult.Ok();
        public HardwareResult<ulong> GetSupportedSensorsMask() => HardwareResult<ulong>.Ok(0);
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => HardwareResult<ushort>.Ok(0);
        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot() =>
            HardwareResult<ThermalSnapshot>.Ok(new ThermalSnapshot(50, 45, 40, 2000, 1800));
        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) { SetZonesCount++; LastStaticZones = zones; return HardwareResult.Ok(); }
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => HardwareResult<RgbColor>.Ok(default);
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) { SetPulsarCount++; LastPulsar = config; return HardwareResult.Ok(); }
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => HardwareResult<byte[]>.Ok([]);
        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => HardwareResult<byte>.Ok(0);
        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => HardwareResult.Ok();
    }

    private sealed class FakeSessionDisplayWatcher : ISessionDisplayWatcher
    {
        public bool IsSessionLocked { get; private set; }
        public bool IsDisplayOff { get; private set; }
        public event Action<bool>? SessionLockChanged;
        public event Action<bool>? DisplayPowerChanged;

        public void SetSessionLocked(bool locked) { IsSessionLocked = locked; SessionLockChanged?.Invoke(locked); }
        public void SetDisplayOff(bool off) { IsDisplayOff = off; DisplayPowerChanged?.Invoke(off); }
        public void Dispose() { }
    }

    private sealed class FakeAudioProvider : IAudioSpectrumProvider
    {
        public bool IsActive { get; private set; }
        public int StopCount { get; private set; }
        public HardwareResult Start() { IsActive = true; return HardwareResult.Ok(); }
        public void Stop() { IsActive = false; StopCount++; }
        public AudioBands GetLatestBands() => new(0.8, 0.5, 0.3, 0.1, 0.8);
        public void Dispose() => Stop();
    }

    private sealed class BlockingStartAudioProvider : IAudioSpectrumProvider
    {
        private readonly ManualResetEventSlim _enteredStart;
        private readonly ManualResetEventSlim _releaseStart;

        public BlockingStartAudioProvider(ManualResetEventSlim enteredStart, ManualResetEventSlim releaseStart)
        {
            _enteredStart = enteredStart;
            _releaseStart = releaseStart;
        }

        public bool IsActive { get; private set; }

        public HardwareResult Start()
        {
            _enteredStart.Set();
            _releaseStart.Wait(TimeSpan.FromSeconds(2));
            IsActive = true;
            return HardwareResult.Ok();
        }

        public void Stop() => IsActive = false;
        public AudioBands GetLatestBands() => default;
        public void Dispose() => Stop();
    }

    private sealed class FakeTypingSource : ITypingActivitySource
    {
        public bool IsActive { get; private set; }
        public HardwareResult Start() { IsActive = true; return HardwareResult.Ok(); }
        public void Stop() { IsActive = false; }
        public TypingPulseSnapshot GetSnapshot() => default;
        public void Dispose() => Stop();
    }

    private sealed class FakeScreenSampler : IScreenAmbientSampler
    {
        public bool IsActive { get; private set; }
        public HardwareResult Start() { IsActive = true; return HardwareResult.Ok(); }
        public void Stop() { IsActive = false; }
        public ScreenColumnColors GetLatestColors() => new(
            new RgbColor(200, 20, 20),
            new RgbColor(20, 200, 20),
            new RgbColor(20, 20, 200),
            new RgbColor(200, 200, 20));
        public void Dispose() => Stop();
    }

    private sealed class FakePowerPlanWatcher : IPowerPlanWatcher
    {
        public bool IsOnAcPower { get; set; }
        public event Action<bool>? PowerSourceChanged;
        public event Action? SystemSuspending;
        public event Action? SystemResumed;
        public void Dispose() { }
        public void Unused() { PowerSourceChanged?.Invoke(IsOnAcPower); SystemSuspending?.Invoke(); SystemResumed?.Invoke(); }
    }

    private sealed class FakeProcessSnapshotProvider : IProcessSnapshotProvider
    {
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlySet<string> GetRunningProcessNames() => Running;
    }

    private sealed class FakeWindowsKeyFilter : IWindowsKeyFilter
    {
        public bool IsLocked { get; private set; }
        public HardwareResult SetLocked(bool locked) { IsLocked = locked; return HardwareResult.Ok(); }
        public void Dispose() { }
    }

    private sealed class FakeFanCurveEngine : IFanCurveEngine
    {
        public FanControlState CurrentState { get; private set; } = new(FanMode.Auto, null, null, false);
        public HardwareResult SetAuto() { CurrentState = new(FanMode.Auto, null, null, false); return HardwareResult.Ok(); }
        public HardwareResult SetMax() { CurrentState = new(FanMode.Max, null, null, false); return HardwareResult.Ok(); }
        public HardwareResult SetManual(int cpuPercent, int gpuPercent) { CurrentState = new(FanMode.Custom, cpuPercent, gpuPercent, false); return HardwareResult.Ok(); }
        public HardwareResult SetCustomCurve(FanCurveConfig curve) { CurrentState = new(FanMode.Custom, 40, 40, false); return HardwareResult.Ok(); }
        public HardwareResult TickOnce() => HardwareResult.Ok();
        public HardwareResult OnSystemSuspending() { CurrentState = new(FanMode.Auto, null, null, false); return HardwareResult.Ok(); }
        public HardwareResult OnSystemResumed() => HardwareResult.Ok();
        public HardwareResult EmergencyRestoreAuto() => HardwareResult.Ok();
        public void Dispose() { }
    }

    private sealed class FakeDisplayController : IDisplayController
    {
        public IReadOnlyList<int> GetSupportedRefreshRates() => [60, 165];
        public int? GetCurrentRefreshRate() => 165;
        public HardwareResult SetRefreshRate(int refreshRateHz) => HardwareResult.Ok();
        public HardwareResult SetBlueLightLevel(BlueLightLevel level) => HardwareResult.Ok();
        public HardwareResult RestoreGammaRamp() => HardwareResult.Ok();
        public void Dispose() { }
    }

    private sealed class FakeNvApiController : INvApiController
    {
        public bool IsAvailable => true;
        public HardwareResult<GpuTelemetry> ReadTelemetry() => HardwareResult<GpuTelemetry>.Fail(HardwareStatus.Unavailable);
        public HardwareResult<GpuClockOffset> GetClockOffsets() => HardwareResult<GpuClockOffset>.Ok(GpuClockOffset.Stock);
        public HardwareResult SetClockOffsets(GpuClockOffset offset) => HardwareResult.Ok();
        public HardwareResult ResetClockOffsets() => HardwareResult.Ok();
        public void Dispose() { }
    }

    private sealed class FakeBatteryWmi : IAcerBatteryWmi
    {
        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) =>
            HardwareResult<BatteryHealthState>.Ok(new BatteryHealthState(true, false, true, false, 0x03, [0x01]));
        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1) => HardwareResult.Ok();
        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1) => HardwareResult.Ok();
        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) =>
            HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.Unavailable);
    }

    private sealed class FakeModeKeySource : IModeKeySource
    {
        public event Action? ModeKeyPressed;
        public bool HasSubscribers => ModeKeyPressed is not null;
        public HardwareResult Start() => HardwareResult.Ok();
        public void Press() => ModeKeyPressed?.Invoke();
        public void Dispose() { }
    }

    private sealed class CallbackEffect : IRgbEffect
    {
        public const string Id = "test-callback";
        private static readonly RgbColor Color = new(200, 40, 90);

        public Action? OnRender { get; set; }
        public RgbEffectMetadata Metadata { get; } = new(Id, "Test callback");

        public KeyboardZones RenderFrame(RgbFrameContext context)
        {
            OnRender?.Invoke();
            return new KeyboardZones(Color, Color, Color, Color, context.Brightness);
        }
    }
}
