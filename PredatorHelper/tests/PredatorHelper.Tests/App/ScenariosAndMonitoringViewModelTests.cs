using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

public sealed class ScenariosAndMonitoringViewModelTests
{
    // Opening the Monitor asks the host for a fresh reading on its timer thread. These tests check the first
    // render, so later updates are dropped instead of racing the asserts.
    private static void IgnoreBackgroundUpdates(Action update)
    {
    }

    [Fact]
    public async Task ScenariosViewModel_CrudMinOneGuard_PriorityReorder_LinkedExesAndOsdHotkeyPersistence()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);
        Assert.True(vm.Scenarios.Count >= 3);
        Assert.Contains("0x0075", vm.PredatorKeyReadout, StringComparison.OrdinalIgnoreCase);

        // Add custom scenario + executable triggers
        vm.AddScenarioCommand.Execute(null);
        int addedIdx = vm.Scenarios.Count - 1;
        vm.SelectedScenarioIndex = addedIdx;
        vm.ScenarioName = "Cyberpunk";
        vm.AcMode = ThermalMode.Turbo;
        vm.DcMode = ThermalMode.Balanced;
        vm.RefreshRateOverrideHz = 165;
        vm.LockWindowsKey = true;

        vm.NewExecutableName = @"C:\Games\Cyberpunk2077.exe";
        vm.AddExecutableCommand.Execute(null);
        vm.NewExecutableName = "cyberpunk2077.exe"; // duplicate ignored
        vm.AddExecutableCommand.Execute(null);
        Assert.Single(vm.LinkedExecutables);
        Assert.Equal("cyberpunk2077.exe", vm.LinkedExecutables[0]);

        // Reorder priority up
        string movedId = vm.Scenarios[addedIdx].Id;
        vm.MoveScenarioUpCommand.Execute(null);
        Assert.Equal(movedId, vm.Scenarios[addedIdx - 1].Id);

        vm.ShowModeOsd = false;
        vm.Auto60HzOnBattery = false;
        Assert.True((await vm.SaveAsync()).IsOk);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        Assert.False(reloaded.Config.Global.ShowModeOsd);
        Assert.False(reloaded.Config.Global.Auto60HzOnBattery);
        ScenarioProfile saved = reloaded.Config.Scenarios.First(s => s.Id == movedId);
        Assert.Equal("Cyberpunk", saved.Name);
        Assert.True(saved.LockWindowsKey);
        Assert.Equal(165, saved.RefreshRateOverrideHz);
        Assert.Contains("cyberpunk2077.exe", saved.LinkedExecutables);

        // Deleting all down to 1 leaves 1 scenario and rejects deleting the last one.
        while (vm.Scenarios.Count > 1)
        {
            vm.SelectedScenarioIndex = vm.Scenarios.Count - 1;
            Assert.True(vm.DeleteSelectedScenario().IsOk);
        }

        Assert.Single(vm.Scenarios);
        HardwareResult deleteLast = vm.DeleteSelectedScenario();
        Assert.False(deleteLast.IsOk);
        Assert.Single(vm.Scenarios);
    }

    [Fact]
    public async Task MonitoringViewModel_ShowsUserModeCpuWatts_SparklineMath_NvmeAndBatteryCalibration()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new MonitoringViewModel(rig.Host, marshalToUi: IgnoreBackgroundUpdates);

        Assert.Equal("Not available", vm.CpuWattsText);
        Assert.Equal(2, vm.NvmeDrives.Count);
        Assert.Contains("Micron 3400 1TB", vm.NvmeDrives[0].Model);
        Assert.Equal("99% health", vm.NvmeDrives[0].LifeText);
        Assert.Equal("100% health", vm.NvmeDrives[1].LifeText);
        Assert.Contains("13.3%", vm.BatteryWearText);
        Assert.Contains("207", vm.BatteryCycleCountText);

        // Sparkline coordinates stay strictly bounded within canvas height and monotonically advance in X.
        var coords = MonitoringViewModel.ComputeSparklineCoordinates([40, 60, 80], width: 200, height: 60, minVal: 30, maxVal: 100);
        Assert.Equal(3, coords.Count);
        Assert.Equal(0, coords[0].X, precision: 3);
        Assert.Equal(200, coords[^1].X, precision: 3);
        Assert.True(coords[2].Y < coords[0].Y);

        // Calibration start -> observe firmware bit -> complete -> restart & cancel updates phase cleanly.
        Assert.True(vm.StartCalibration().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, vm.CalibrationPhase);

        vm.PollCalibrationCommand.Execute(null); // Observe active firmware bit
        rig.BatteryWmi.Health = rig.BatteryWmi.Health with { CalibrationActive = false };
        vm.PollCalibrationCommand.Execute(null);
        Assert.Equal(BatteryCalibrationPhase.Completed, vm.CalibrationPhase);

        Assert.True(vm.StartCalibration().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, vm.CalibrationPhase);
        Assert.True(vm.CancelCalibration().IsOk);
        Assert.Equal(BatteryCalibrationPhase.Cancelled, vm.CalibrationPhase);
    }

    [Fact]
    public async Task AppRuntimeHost_DisposeCancelsAppInitiatedCalibration_AndConcurrentUpdatesDoNotLoseEdits()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        // Concurrent atomic updates both survive.
        Task<HardwareResult> t1 = rig.Host.UpdateAndApplyConfigAsync(cfg =>
            cfg with { Global = cfg.Global with { ShowModeOsd = false } });
        Task<HardwareResult> t2 = rig.Host.UpdateAndApplyConfigAsync(cfg =>
            cfg with { Global = cfg.Global with { LcdOverdrive = false } });

        HardwareResult[] results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.True(r.IsOk));

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        Assert.False(reloaded.Config.Global.ShowModeOsd);
        Assert.False(reloaded.Config.Global.LcdOverdrive);

        // App-initiated calibration gets cancelled cleanly on Host.Dispose().
        Assert.True(rig.Host.StartBatteryCalibration().IsOk);
        rig.Host.Dispose();
        Assert.Contains(false, rig.BatteryWmi.CalibrationWrites);
    }

    [Fact]
    public async Task ScenariosViewModel_SoundMode_IsSavedWithTheScenario_AndAppliedWhenItTurnsOn()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a());
        await vm.RefreshAudioStatusAsync();

        Assert.True(vm.IsAudioPresetAvailable);
        Assert.True(vm.IsAudioPresetEditable);
        Assert.Contains("Custom Audio", vm.AudioPresetNote);
        Assert.Equal("Don't change", vm.SelectedAudioPresetOption.Label);
        Assert.Equal(9, vm.AudioPresetOptions.Count);

        int gaming = vm.Scenarios.Select((s, i) => (s, i)).First(t => t.s.Id == "gaming").i;
        vm.SelectedScenarioIndex = gaming;
        vm.SelectedAudioPresetOption = vm.AudioPresetOptions.First(o => o.Preset == AudioPreset.Shooter);
        Assert.True(vm.HasUnsavedChanges);
        Assert.Equal(AudioPreset.Shooter, vm.Scenarios[gaming].AudioPreset);

        Assert.True((await vm.SaveAsync()).IsOk);
        Assert.Equal(AudioPreset.Shooter, rig.ConfigStore.Load().Config.Scenarios.First(s => s.Id == "gaming").AudioPreset);
        Assert.Empty(rig.Audio.SetCalls);

        Assert.True((await vm.UseSelectedScenarioNowAsync()).IsOk);
        Assert.Equal([AudioPreset.Shooter], rig.Audio.SetCalls);

        // Picking another scenario shows its own choice.
        vm.SelectedScenarioIndex = vm.Scenarios.Select((s, i) => (s, i)).First(t => t.s.Id == "quiet").i;
        Assert.Null(vm.SelectedAudioPresetOption.Preset);
    }

    [Fact]
    public async Task ScenariosViewModel_WithoutDts_GreysTheChoiceOut_ButAStoredPresetCanBeCleared()
    {
        AppConfig cfg = AppConfig.CreateDefault();
        cfg = cfg with { Scenarios = [cfg.Scenarios[0] with { AudioPreset = AudioPreset.Music }, .. cfg.Scenarios.Skip(1)] };
        using var rig = new AppTestRig(cfg);
        rig.Audio.Missing = true;
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a());
        await vm.RefreshAudioStatusAsync();

        Assert.False(vm.IsAudioPresetAvailable);
        Assert.Contains("isn't installed", vm.AudioPresetNote);

        vm.SelectedScenarioIndex = 0;
        Assert.True(vm.IsAudioPresetEditable);
        vm.SelectedAudioPresetOption = vm.AudioPresetOptions[0];
        Assert.False(vm.IsAudioPresetEditable);

        vm.SelectedScenarioIndex = 1;
        Assert.False(vm.IsAudioPresetEditable);
    }

    [Fact]
    public async Task ScenariosViewModel_SavesTheOverlaySettings()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a());

        Assert.True(vm.OverlayHotkeyEnabled);
        Assert.True(vm.OverlayShowFps);
        Assert.False(vm.OverlayShowSsd);
        Assert.Equal(OverlayCorner.TopLeft, vm.OverlayCorner);
        Assert.Equal(85, vm.OverlayOpacityPercent);
        Assert.Equal(string.Empty, vm.OverlayNote);
        Assert.Equal(4, vm.OverlayCornerOptions.Count);
        Assert.Equal(OverlayLayout.Full, vm.OverlayLayout);
        Assert.Equal(OverlaySize.Normal, vm.OverlaySize);
        Assert.Equal([OverlayLayout.Full, OverlayLayout.Compact], vm.OverlayLayoutOptions.Select(o => o.Layout));
        Assert.Equal([OverlaySize.Small, OverlaySize.Normal, OverlaySize.Large], vm.OverlaySizeOptions.Select(o => o.Size));
        Assert.False(vm.ToggleOverlayCommand.CanExecute(null));

        vm.OverlayHotkeyEnabled = false;
        vm.OverlayShowFps = false;
        vm.OverlayShowSsd = true;
        vm.OverlayCorner = OverlayCorner.BottomRight;
        vm.OverlayOpacityPercent = 20;
        Assert.Equal(40, vm.OverlayOpacityPercent);
        vm.OverlayLayout = OverlayLayout.Compact;
        vm.OverlaySize = OverlaySize.Large;
        Assert.True(vm.HasUnsavedChanges);

        Assert.True((await vm.SaveAsync()).IsOk);
        GlobalHardwareConfig saved = rig.ConfigStore.Load().Config.Global;
        Assert.False(saved.OverlayHotkeyEnabled);
        Assert.False(saved.OverlayShowFps);
        Assert.True(saved.OverlayShowSsd);
        Assert.Equal(OverlayCorner.BottomRight, saved.OverlayCorner);
        Assert.Equal(40, saved.OverlayOpacityPercent);
        Assert.Equal(OverlayLayout.Compact, saved.OverlayLayout);
        Assert.Equal(OverlaySize.Large, saved.OverlaySize);
    }

    [Fact]
    public async Task ScenariosViewModel_ShowsTheOverlay_ForAPreview()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        int toggles = 0;
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a(), toggleOverlay: () => toggles++);

        Assert.True(vm.ToggleOverlayCommand.CanExecute(null));
        vm.ToggleOverlayCommand.Execute(null);

        Assert.Equal(1, toggles);
        Assert.False(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task ScenariosViewModel_TracksLayoutAndSizeAsUnsavedChanges()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a());

        vm.OverlaySize = OverlaySize.Small;
        Assert.True(vm.HasUnsavedChanges);
        vm.RevertChanges();
        Assert.Equal(OverlaySize.Normal, vm.OverlaySize);
        Assert.False(vm.HasUnsavedChanges);
        vm.OverlayLayout = OverlayLayout.Compact;
        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task ScenariosViewModel_SaysWhenPredatorSensesOverlayHasTheKey()
    {
        using var rig = new AppTestRig();
        rig.AcerOpensOverlay = true;
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host, marshalToUi: a => a());

        Assert.Contains("PredatorSense's overlay", vm.OverlayNote);
    }

    [Fact]
    public void ScenariosViewModel_AudioNote_ExplainsOutputsThatDontUseDts()
    {
        string onSpeakers = ScenariosViewModel.DescribeAudioStatus(
            HardwareResult<AudioPreset>.Ok(AudioPreset.Movie), HardwareResult<bool>.Ok(true));
        string onHdmi = ScenariosViewModel.DescribeAudioStatus(
            HardwareResult<AudioPreset>.Ok(AudioPreset.Movie), HardwareResult<bool>.Ok(false));
        string stopped = ScenariosViewModel.DescribeAudioStatus(
            HardwareResult<AudioPreset>.Fail(HardwareStatus.Unavailable, "The DTS audio service (DtsApo4Service) isn't running."),
            HardwareResult<bool>.Fail(HardwareStatus.Unavailable));

        Assert.StartsWith("DTS:X Ultra is on Movie now.", onSpeakers);
        Assert.Contains("built-in speakers and headphone jack", onSpeakers);
        Assert.Contains("doesn't go through DTS", onHdmi);
        Assert.Contains("DtsApo4Service", stopped);
    }
}
