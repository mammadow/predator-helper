using PredatorHelper.App.Infrastructure;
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
    public async Task OverlayTile_TogglesTheInGameOverlay()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        int toggles = 0;
        using var vm = new MainPopupViewModel(rig.Host, executablePathProvider: () => rig.FakeExePath, toggleOverlay: () => toggles++);

        vm.ToggleOverlayCommand.Execute(null);
        vm.ToggleOverlayCommand.Execute(null);

        Assert.Equal(2, toggles);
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

        using var vm = new MainPopupViewModel(
            rig.Host,
            executablePathProvider: () => rig.FakeExePath,
            assessInstallLocation: ProtectedLocation);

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

    [Fact]
    public async Task FiveModeSelector_QuickLightingSwatchesBrightness_ModeLedChipAndGpuModeReadout_WorkCleanly()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new MainPopupViewModel(rig.Host, executablePathProvider: () => rig.FakeExePath);

        // GPU mode readout uses PredatorSense's names (misc setting 0x02), plus a mode waiting for a restart.
        Assert.Equal("Optimus", MainPopupViewModel.FormatGpuMode(HardwareResult<GpuOperatingMode>.Ok(GpuOperatingMode.Optimus)));
        Assert.Equal("Discrete only", MainPopupViewModel.FormatGpuMode(HardwareResult<GpuOperatingMode>.Ok(GpuOperatingMode.DiscreteOnly)));
        Assert.Equal("Automatic Selection", MainPopupViewModel.FormatGpuMode(HardwareResult<GpuOperatingMode>.Ok(GpuOperatingMode.AutomaticSelection)));
        Assert.Equal(
            "Automatic Selection (Optimus after restart)",
            MainPopupViewModel.FormatGpuMode(HardwareResult<GpuOperatingMode>.Ok(GpuOperatingMode.AutomaticSelection), GpuOperatingMode.Optimus));
        Assert.Equal("Unavailable", MainPopupViewModel.FormatGpuMode(HardwareResult<GpuOperatingMode>.Fail(HardwareStatus.Unavailable)));
        Assert.Equal("Automatic Selection", vm.GpuModeText);

        // Eco mode + Turbo OC badge
        Assert.True((await vm.SetThermalModeAsync(ThermalMode.Eco)).IsOk);
        Assert.True(vm.IsEcoMode);
        Assert.False(vm.HasActiveGpuOc);
        Assert.Equal("Stock Clocks", vm.AppliedGpuOcBadgeText);

        Assert.True((await vm.SetThermalModeAsync(ThermalMode.Turbo)).IsOk);
        Assert.True(vm.IsTurboMode);
        Assert.True(vm.HasActiveGpuOc);
        Assert.Contains("+100", vm.AppliedGpuOcBadgeText);
        Assert.Contains("Mode LED:", vm.ModeLedStatusText);

        // Quick swatches + brightness across active layer
        Assert.Equal(6, vm.QuickColorSwatches.Count);
        Assert.True((await vm.ApplyQuickColorSwatchAsync("#FF2020")).IsOk);
        Assert.True((await vm.SetLightingBrightnessAsync(65)).IsOk);
        Assert.Equal((byte)65, vm.LightingBrightness);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        ScenarioProfile active = reloaded.Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.Equal(new RgbColor(0xFF, 0x20, 0x20), active.Lighting.StaticZones.Zone1);
        Assert.Equal((byte)65, active.Lighting.StaticZones.Brightness);

        // Brightness scales SoftwareEffect layer too when active
        AppConfig swConfig = reloaded.Config with
        {
            Scenarios = reloaded.Config.Scenarios
                .Select(s => s.Id == active.Id
                    ? s with { Lighting = s.Lighting with { ActiveLayer = KeyboardLightingLayer.SoftwareEffect, SoftwareBrightness = 90 } }
                    : s)
                .ToList(),
        };
        Assert.True((await rig.Host.SaveAndApplyConfigAsync(swConfig)).IsOk);
        Assert.True((await vm.SetLightingBrightnessAsync(40)).IsOk);
        ScenarioProfile swAfter = rig.ConfigStore.Load().Config.Scenarios.First(s => s.Id == active.Id);
        Assert.Equal((byte)40, swAfter.Lighting.SoftwareBrightness);
    }

    [Fact]
    public async Task AutoStart_FromAFolderOthersCanChange_AsksFirst_AndStaysOffWhenCancelled()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        var requests = new List<ConfirmationRequest>();
        bool answer = false;
        using var vm = new MainPopupViewModel(
            rig.Host,
            executablePathProvider: () => rig.FakeExePath,
            assessInstallLocation: path => new InstallLocationAssessment(
                IsProtected: false,
                Path.GetDirectoryName(path)!,
                ExposedPath: Path.GetDirectoryName(path),
                ExposedTo: @"NT AUTHORITY\Authenticated Users"));
        vm.Confirm = request =>
        {
            requests.Add(request);
            return answer;
        };

        // The toggle in the quick panel goes through the property setter.
        vm.AutoStartEnabled = true;

        Assert.False(vm.AutoStartEnabled);
        Assert.False(rig.TaskSchedulerBackend.Registered);
        ConfirmationRequest asked = Assert.Single(requests);
        Assert.True(asked.IsDestructive);
        Assert.True(asked.CancelIsDefault);
        Assert.Contains(@"NT AUTHORITY\Authenticated Users can change", asked.Message, StringComparison.Ordinal);
        Assert.Contains(@"C:\Program Files\PredatorHelper", asked.Message, StringComparison.Ordinal);
        Assert.Equal(StatusKind.Info, vm.StatusKind);

        answer = true;
        Assert.True(vm.SetAutoStartEnabled(true).IsOk);
        Assert.True(vm.AutoStartEnabled);
        Assert.True(rig.TaskSchedulerBackend.Registered);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task AutoStart_FromAProtectedFolder_DoesNotAsk_AndTurningOffSkipsTheCheck()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        int checks = 0;
        using var vm = new MainPopupViewModel(
            rig.Host,
            executablePathProvider: () => rig.FakeExePath,
            assessInstallLocation: path =>
            {
                checks++;
                return ProtectedLocation(path);
            });
        vm.Confirm = _ => throw new InvalidOperationException("Should not ask for a protected folder.");

        Assert.True(vm.SetAutoStartEnabled(true).IsOk);
        Assert.True(rig.TaskSchedulerBackend.Registered);
        Assert.Equal(rig.FakeExePath, rig.TaskSchedulerBackend.LastDefinition?.ExecutablePath);

        Assert.True(vm.SetAutoStartEnabled(false).IsOk);
        Assert.False(rig.TaskSchedulerBackend.Registered);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task AutoStart_WhenTheFolderCannotBeChecked_AsksFirst()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        ConfirmationRequest? asked = null;
        using var vm = new MainPopupViewModel(
            rig.Host,
            executablePathProvider: () => rig.FakeExePath,
            assessInstallLocation: path => new InstallLocationAssessment(
                IsProtected: false,
                Path.GetDirectoryName(path)!,
                Error: "Access is denied."));
        vm.Confirm = request =>
        {
            asked = request;
            return false;
        };

        Assert.False(vm.SetAutoStartEnabled(true).IsOk);
        Assert.False(rig.TaskSchedulerBackend.Registered);
        Assert.NotNull(asked);
        Assert.Contains("couldn't check", asked.Message, StringComparison.Ordinal);
        Assert.Contains("Access is denied.", asked.Message, StringComparison.Ordinal);
    }

    private static InstallLocationAssessment ProtectedLocation(string exePath) =>
        new(IsProtected: true, Path.GetDirectoryName(exePath)!);
}
