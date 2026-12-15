using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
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

        Assert.Equal("N/A (user-mode)", vm.CpuWattsText);
        Assert.Equal(2, vm.NvmeDrives.Count);
        Assert.Contains("Micron 3400 1TB", vm.NvmeDrives[0].Model);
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
}
