using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

public sealed class RgbStudioViewModelTests
{
    [Fact]
    public async Task LivePreviewUpdatesOnFrameRendered_AndReflectsEcUnavailableBadge()
    {
        using var ecOffRig = new AppTestRig();
        ecOffRig.EcClient.IsAvailable = false;
        await ecOffRig.InitializeAsync();

        using var ecOffVm = new RgbStudioViewModel(ecOffRig.Host);
        Assert.False(ecOffVm.IsEcAvailable);
        Assert.True(ecOffVm.ShowEcUnavailableBadge);

        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        Assert.True(vm.IsEcAvailable);
        Assert.False(vm.ShowEcUnavailableBadge);

        // Switch to Software Effect and tick engine -> FrameRendered updates live 4-zone preview colors.
        vm.SelectedLayer = KeyboardLightingLayer.SoftwareEffect;
        vm.SelectedSoftwareEffectId = "rainbow-wave";
        vm.SoftwareBrightness = 100;
        Assert.True((await vm.SaveLightingAsync()).IsOk);

        _ = rig.Host.RgbAnimationEngine.TickOnce();
        Assert.Equal((byte)100, vm.PreviewZones.Brightness);
    }

    [Fact]
    public async Task HardwareStaticPulsar_AllTenSoftwareEffects_TimelineAndModeLedPalette_PersistCleanly()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        Assert.True(vm.IsEcAvailable);
        Assert.False(vm.ShowEcUnavailableBadge);
        Assert.Equal(10, vm.SoftwareEffects.Count);
        Assert.True(vm.NamedModeLedPresets.Count >= 14);
        Assert.Equal(128, vm.PaletteCodes.Count);

        // 1. Hardware Static zone edit + save
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.StaticZone1Hex = "#FF1020";
        vm.StaticZone2Hex = "#10FF20";
        vm.StaticZone3Hex = "#1020FF";
        vm.StaticZone4Hex = "#FFFFFF";
        vm.StaticBrightness = 85;
        Assert.True((await vm.SaveLightingAsync()).IsOk);

        // 2. Custom Timeline keyframes (add/remove/reorder)
        vm.SelectedLayer = KeyboardLightingLayer.SoftwareEffect;
        vm.SelectedSoftwareEffectId = "custom-timeline";
        vm.AddTimelineKeyframeCommand.Execute(null);
        vm.AddTimelineKeyframeCommand.Execute(null);
        Assert.True(vm.TimelineKeyframes.Count >= 2);
        vm.SelectedKeyframeIndex = 1;
        vm.MoveKeyframeUpCommand.Execute(null);
        vm.RemoveTimelineKeyframeCommand.Execute(null);
        Assert.True(vm.TimelineKeyframes.Count >= 1);
        Assert.True((await vm.SaveLightingAsync()).IsOk);

        // 3. Mode-LED 128-entry palette + named preset + RestoreStockModeLedOnExit
        vm.SelectedModeLedTarget = ThermalMode.Performance;
        vm.ApplyNamedModeLedPreset("magenta");
        vm.SelectedModeLedEffect = ModeLedEffect.Breathing;
        vm.ModeLedEffectSpeed = 3;
        vm.RestoreStockModeLedOnExit = false;
        Assert.True((await vm.SaveModeLedRulesAsync()).IsOk);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        ScenarioProfile active = reloaded.Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.Equal(new RgbColor(0xFF, 0x10, 0x20), active.Lighting.StaticZones.Zone1);
        Assert.Equal((byte)85, active.Lighting.StaticZones.Brightness);
        Assert.Equal("custom-timeline", active.Lighting.SoftwareEffectId);
        Assert.NotEmpty(active.Lighting.SoftwareParameters!.CustomKeyframes!);

        ModeLedRule perfRule = reloaded.Config.Global.ModeLedRules[ThermalMode.Performance];
        Assert.Equal(ModeLedPalette.NamedPresets["magenta"], perfRule.PresetCode);
        Assert.Equal(ModeLedEffect.Breathing, perfRule.Effect);
        Assert.Equal((byte)3, perfRule.EffectSpeed);
        Assert.False(reloaded.Config.Global.RestoreStockModeLedOnExit);
    }

    [Fact]
    public async Task SavingKeyboardColours_WithStockModeLedColours_DoesNotFlashTheModeButton()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.EcClient.LightingSequences.Clear();

        using var vm = new RgbStudioViewModel(rig.Host);
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.StaticZone1Hex = "#FF0000";
        Assert.True((await vm.SaveLightingAsync()).IsOk);
        vm.StaticBrightness = 40;
        Assert.True((await vm.SaveLightingAsync()).IsOk);

        // 0xCD is the preset opcode that flashes the button and the keyboard.
        Assert.DoesNotContain(
            rig.EcClient.LightingSequences,
            seq => seq.Any(s => s.Kind == SmbusStepKind.WriteByte && s.WordOrByte == 0xCD));
    }

    [Fact]
    public async Task ColorCorrectionToggle_SwitchesPreviewAndBytesAndIsSaved()
    {
        using var rig = new AppTestRig(keyboardColorProfile: KeyboardColorProfile.Phn1671);
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        Assert.True(vm.IsColorCorrectionAvailable);
        Assert.True(vm.ColorCorrection);
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.StaticZone1Hex = "#FFFFFF";
        vm.StaticBrightness = 100;

        // Corrected: the keys show the picked white, so the preview does too.
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF), vm.PreviewZone1Color);
        Assert.True((await vm.SaveLightingAsync()).IsOk);
        Assert.Equal(new RgbColor(0xFF, 0xB7, 0x70), rig.GamingWmi.ZoneWrites[^1].Zone1);

        // Raw: the exact bytes go out and the preview shows the light blue the keys really show.
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.ColorCorrection = false;
        Assert.Contains(nameof(RgbStudioViewModel.PreviewZone1Color), changed);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xB5, 0xDE, 0xFF), vm.PreviewZone1Color);
        Assert.True((await vm.SaveLightingAsync()).IsOk);
        Assert.Equal(new RgbColor(0xFF, 0xFF, 0xFF), rig.GamingWmi.ZoneWrites[^1].Zone1);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        ScenarioProfile active = reloaded.Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.False(active.Lighting.ColorCorrection);
        Assert.Equal(new RgbColor(0xFF, 0xFF, 0xFF), active.Lighting.StaticZones.Zone1);

        using var reopened = new RgbStudioViewModel(rig.Host);
        Assert.False(reopened.ColorCorrection);
    }

    [Fact]
    public async Task ColorCorrectionToggle_IsHiddenWithoutAMeasuredKeyboard()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        Assert.False(vm.IsColorCorrectionAvailable);
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.StaticZone1Hex = "#FFFFFF";
        vm.StaticBrightness = 100;
        Assert.True((await vm.SaveLightingAsync()).IsOk);

        Assert.Equal(new RgbColor(0xFF, 0xFF, 0xFF), rig.GamingWmi.ZoneWrites[^1].Zone1);
        Assert.Equal(System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF), vm.PreviewZone1Color);
    }

    [Fact]
    public async Task Preview_ShowsBrightness_AndResearchedModeLedColours()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.StaticZone1Hex = "#FF8040";
        vm.StaticBrightness = 50;
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x7F, 0x40, 0x20), vm.PreviewZone1Color);

        vm.StaticBrightness = 0;
        Assert.Equal(System.Windows.Media.Color.FromRgb(0, 0, 0), vm.PreviewZone1Color);

        // The preview shows the colour measured for the code: code 15 is a warm white on camera.
        vm.ModeLedCode = 15;
        RgbColor measured = ModeLedPalette.ApproximateColor(15);
        System.Windows.Media.Color led = vm.ModeLedPreviewColor;
        Assert.Equal(System.Windows.Media.Color.FromRgb(measured.R, measured.G, measured.B), led);
        Assert.True(led.R > led.G && led.G > led.B);
    }
}
