using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

public sealed class MainPopupViewModelTests
{
    [Fact]
    public async Task ConflictBanner_ReflectsRunningAcerBloatwareServices_AndCommandOpensCleanup()
    {
        using var rig = new AppTestRig();
        rig.ServiceBackend.AddService("AASSvc", ServiceGroup.AcerBloatware, state: "Running", startType: "auto");
        await rig.InitializeAsync();

        bool openedAcerServices = false;
        using var vm = new MainPopupViewModel(
            rig.Host,
            openAcerServices: () => openedAcerServices = true,
            executablePathProvider: () => rig.FakeExePath);

        Assert.True(vm.HasConflictingAcerServices);
        vm.OpenAcerServicesCommand.Execute(null);
        Assert.True(openedAcerServices);

        rig.ServiceBackend.StopService("AASSvc");
        vm.RefreshServiceConflictBanner();
        Assert.False(vm.HasConflictingAcerServices);
    }

    [Fact]
    public async Task DisablesTurboOnDcPower_AndReEnablesOnAcPower()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new MainPopupViewModel(rig.Host, executablePathProvider: () => rig.FakeExePath);
        Assert.True(vm.IsOnAcPower);
        Assert.True(vm.IsTurboAllowed);

        rig.PowerWatcher.SimulateAcChanged(false);
        await Task.Delay(50);

        Assert.False(vm.IsOnAcPower);
        Assert.False(vm.IsTurboAllowed);

        HardwareResult dcTurboResult = await vm.SetThermalModeAsync(ThermalMode.Turbo);
        Assert.False(dcTurboResult.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, dcTurboResult.Status);

        rig.PowerWatcher.SimulateAcChanged(true);
        await Task.Delay(50);

        Assert.True(vm.IsOnAcPower);
        Assert.True(vm.IsTurboAllowed);
    }

    [Fact]
    public async Task ModeFanRefreshBlueLightBatteryLimitLightingAndAutoStart_PersistToConfigStoreAndHardware()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new MainPopupViewModel(rig.Host, executablePathProvider: () => rig.FakeExePath);

        Assert.True((await vm.SetThermalModeAsync(ThermalMode.Performance)).IsOk);
        Assert.Equal(ThermalMode.Performance, vm.SelectedMode);
        Assert.Equal(ThermalMode.Performance, rig.GamingWmi.CurrentMode);

        Assert.True((await vm.SetFanModeAsync(FanMode.Max)).IsOk);
        Assert.Equal(FanMode.Max, vm.SelectedFanMode);
        Assert.Equal(FanMode.Max, rig.GamingWmi.CpuFanMode);

        Assert.True((await vm.SetRefreshRateAsync(60)).IsOk);
        Assert.Equal(60, vm.SelectedRefreshHz);
        Assert.Equal(60, rig.Display.CurrentRefreshHz);

        Assert.True((await vm.SetBlueLightLevelAsync(BlueLightLevel.Medium)).IsOk);
        Assert.Equal(BlueLightLevel.Medium, vm.SelectedBlueLight);
        Assert.Equal(BlueLightLevel.Medium, rig.Display.CurrentBlueLight);

        Assert.True((await vm.SetBatteryChargeLimitAsync(true)).IsOk);
        Assert.True(vm.BatteryChargeLimit80);
        Assert.True(rig.BatteryWmi.Health.ChargeLimitEnabled);

        Assert.True((await vm.SetKeyboardLightingEnabledAsync(false)).IsOk);
        Assert.False(vm.KeyboardLightingEnabled);

        Assert.True(vm.SetAutoStartEnabled(true).IsOk);
        Assert.True(vm.AutoStartEnabled);
        Assert.True(rig.TaskSchedulerBackend.Registered);

        // Reload persisted JSON from disk to verify all settings survived.
        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        ScenarioProfile active = reloaded.Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.Equal(ThermalMode.Performance, active.AcMode);
        Assert.Equal(FanMode.Max, active.FanMode);
        Assert.Equal(60, active.RefreshRateOverrideHz);
        Assert.Equal((byte)0, active.Lighting.StaticZones.Brightness);
        Assert.Equal(BlueLightLevel.Medium, reloaded.Config.Global.BlueLight);
        Assert.True(reloaded.Config.Global.BatteryChargeLimit80);

        // Turning lighting back on restores the previously active non-zero brightness lighting layer.
        Assert.True((await vm.SetKeyboardLightingEnabledAsync(true)).IsOk);
        Assert.True(vm.KeyboardLightingEnabled);
        ScenarioProfile restored = rig.ConfigStore.Load().Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.True(restored.Lighting.StaticZones.Brightness > 0 || restored.Lighting.ActiveLayer != KeyboardLightingLayer.HardwareStatic);
    }
}
