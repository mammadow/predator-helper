using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.App;

public sealed class FirmwareSwitchesTests
{
    [Fact]
    public async Task Startup_ReadsTheFirmware_AndNeverWritesConfigDefaultsToIt()
    {
        using var rig = new AppTestRig();

        // Config defaults say overdrive on and the 30 s timeout on; the laptop says otherwise.
        rig.FirmwareSettings.Overdrive = false;
        rig.FirmwareSettings.KeyboardTimeoutSeconds = 0;
        await rig.InitializeAsync();

        Assert.Empty(rig.FirmwareSettings.Writes);
        Assert.False(rig.Host.CurrentFirmwareSettings.LcdOverdrive.Value);
        Assert.Equal(GpuOperatingMode.AutomaticSelection, rig.Host.ActiveGpuMode.Value);
        Assert.Null(rig.Host.PendingGpuMode);

        using var vm = new ScenariosViewModel(rig.Host);
        Assert.False(vm.LcdOverdrive);
        Assert.False(vm.KeyboardTimeout30s);
        Assert.True(vm.IsLcdOverdriveAvailable);
        Assert.Equal(string.Empty, vm.FirmwareNote);
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(GpuOperatingMode.AutomaticSelection, vm.SelectedGpuModeOption?.Mode);
        Assert.Equal(3, vm.GpuModeOptions.Count);
    }

    [Fact]
    public async Task Save_WritesOnlyTheSwitchesThatChanged_AndMirrorsThemIntoConfig()
    {
        using var rig = new AppTestRig();
        rig.FirmwareSettings.Overdrive = false;
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);
        vm.LcdOverdrive = true;
        vm.UsbPowerOffCharging = true;
        vm.UsbChargingCutoffPercent = 20;
        Assert.True(vm.HasUnsavedChanges);

        HardwareResult res = await vm.SaveAsync();

        Assert.True(res.IsOk, res.Message);
        Assert.Equal(["usb=True/20", "overdrive=True"], rig.FirmwareSettings.Writes);
        Assert.True(rig.Host.CurrentFirmwareSettings.LcdOverdrive.Value);
        Assert.True(rig.Host.CurrentConfig.Global.LcdOverdrive);
        Assert.True(rig.Host.CurrentConfig.Global.UsbPowerOffCharging);

        // The keyboard timeout was left alone, so config now records the firmware's "off".
        Assert.False(rig.Host.CurrentConfig.Global.KeyboardTimeout30s);
        Assert.False(vm.HasUnsavedChanges);

        // Saving again with nothing changed writes nothing.
        rig.FirmwareSettings.Writes.Clear();
        Assert.True((await vm.SaveAsync()).IsOk);
        Assert.Empty(rig.FirmwareSettings.Writes);
    }

    [Fact]
    public async Task KeyboardTimeoutSwitch_WritesThirtySecondsOrZero()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host);

        vm.KeyboardTimeout30s = true;
        Assert.True((await vm.SaveAsync()).IsOk);
        vm.KeyboardTimeout30s = false;
        Assert.True((await vm.SaveAsync()).IsOk);

        Assert.Equal(["kbTimeout=30", "kbTimeout=0"], rig.FirmwareSettings.Writes);
    }

    [Fact]
    public async Task GpuModeChange_IsPendingUntilRestart_AndRestartsOnlyWhenTheUserAgrees()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host);

        var prompts = new List<ConfirmationRequest>();
        vm.Confirm = request =>
        {
            prompts.Add(request);
            return false;
        };

        vm.SelectedGpuModeOption = vm.GpuModeOptions.Single(o => o.Mode == GpuOperatingMode.Optimus);
        Assert.True((await vm.SaveAsync()).IsOk);

        Assert.Equal(["gpu=Optimus"], rig.FirmwareSettings.Writes);
        Assert.Equal(GpuOperatingMode.AutomaticSelection, rig.Host.ActiveGpuMode.Value);
        Assert.Equal(GpuOperatingMode.Optimus, rig.Host.PendingGpuMode);
        ConfirmationRequest prompt = Assert.Single(prompts);
        Assert.Equal("Restart now", prompt.ConfirmLabel);
        Assert.Equal("Later", prompt.CancelLabel);
        Assert.Contains("Type-C", prompt.Message, StringComparison.Ordinal);
        Assert.Equal(0, rig.Restarter.RestartRequests);
        Assert.Contains("Optimus starts after a restart", vm.GpuModeNote, StringComparison.Ordinal);
        Assert.Equal(GpuOperatingMode.Optimus, vm.SelectedGpuModeOption?.Mode);

        // Choosing the running mode again cancels the pending change.
        vm.SelectedGpuModeOption = vm.GpuModeOptions.Single(o => o.Mode == GpuOperatingMode.AutomaticSelection);
        Assert.True((await vm.SaveAsync()).IsOk);
        Assert.Null(rig.Host.PendingGpuMode);
        Assert.Single(prompts);

        vm.Confirm = _ => true;
        vm.SelectedGpuModeOption = vm.GpuModeOptions.Single(o => o.Mode == GpuOperatingMode.Optimus);
        Assert.True((await vm.SaveAsync()).IsOk);
        Assert.Equal(1, rig.Restarter.RestartRequests);
    }

    [Fact]
    public async Task GpuModeChange_WithoutADialog_NeverRestarts()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host);

        vm.SelectedGpuModeOption = vm.GpuModeOptions.Single(o => o.Mode == GpuOperatingMode.Optimus);
        Assert.True((await vm.SaveAsync()).IsOk);

        Assert.Equal(GpuOperatingMode.Optimus, rig.Host.PendingGpuMode);
        Assert.Equal(0, rig.Restarter.RestartRequests);
    }

    [Fact]
    public async Task UnreadableFirmware_GreysOutTheSwitches_AndSaveWritesNothing()
    {
        using var rig = new AppTestRig();
        rig.FirmwareSettings.ReadStatus = HardwareStatus.AccessDenied;
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host);

        Assert.False(vm.IsLcdOverdriveAvailable);
        Assert.False(vm.IsUsbChargingAvailable);
        Assert.False(vm.IsUsbCutoffEnabled);
        Assert.False(vm.IsGpuModeAvailable);
        Assert.NotEqual(string.Empty, vm.FirmwareNote);
        Assert.Equal(rig.Host.CurrentConfig.Global.LcdOverdrive, vm.LcdOverdrive);

        vm.ShowModeOsd = !vm.ShowModeOsd;
        Assert.True((await vm.SaveAsync()).IsOk);
        Assert.Empty(rig.FirmwareSettings.Writes);
        Assert.False(rig.Host.ActiveGpuMode.IsOk);
    }

    [Fact]
    public async Task RejectedWrite_WarnsAndShowsWhatTheFirmwareKept()
    {
        using var rig = new AppTestRig();
        rig.FirmwareSettings.Overdrive = false;
        await rig.InitializeAsync();
        using var vm = new ScenariosViewModel(rig.Host);

        rig.FirmwareSettings.FailNextWrite = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "nope");
        vm.LcdOverdrive = true;
        HardwareResult res = await vm.SaveAsync();

        Assert.False(res.IsOk);
        Assert.Equal(StatusKind.Warning, vm.StatusKind);
        Assert.Contains("nope", vm.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.LcdOverdrive);
        Assert.False(rig.Host.CurrentConfig.Global.LcdOverdrive);
    }

    [Fact]
    public async Task ApplyFirmwareSettings_WritesRequestedFields_AndRaisesTheNewSnapshot()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        FirmwareSettingsSnapshot? raised = null;
        rig.Host.FirmwareSettingsChanged += s => raised = s;

        HardwareResult res = await rig.Host.ApplyFirmwareSettingsAsync(new FirmwareSettingsChange(BootAnimationSound: true));

        Assert.True(res.IsOk);
        Assert.Equal(["bootSound=True"], rig.FirmwareSettings.Writes);
        Assert.NotNull(raised);
        Assert.True(raised!.BootAnimationSound.Value);
        Assert.True(new FirmwareSettingsChange().IsEmpty);
    }
}
