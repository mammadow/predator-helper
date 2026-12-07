using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.App;

public sealed class AcerServicesViewModelTests
{
    [Fact]
    public async Task DisableAndRestoreBloatware_LeavesOptionalThirdPartyUntouched_AndRecoversInpoutDriver()
    {
        using var rig = new AppTestRig();
        rig.ServiceBackend.AddService("AASSvc", ServiceGroup.AcerBloatware, state: "Running", startType: "auto");
        rig.ServiceBackend.AddService("AcerLightingService", ServiceGroup.AcerBloatware, state: "Running", startType: "auto");
        rig.ServiceBackend.AddService("DtsApo4Service", ServiceGroup.OptionalThirdParty, state: "Running", startType: "auto");
        rig.ServiceBackend.Files[AcerServiceManager.InpoutDriverPath] = [0x4D, 0x5A, 0x01];
        await rig.InitializeAsync();

        string backupJson = Path.Combine(rig.TempDir, "acer-backup.json");
        string inpoutBackup = Path.Combine(rig.TempDir, "inpoutx64.sys.bak");

        using var vm = new AcerServicesViewModel(rig.Host, backupJson, inpoutBackup);

        // 1. Backup inpoutx64 first
        Assert.True(vm.BackupInpoutDriver().IsOk);
        Assert.True(vm.HasInpoutBackup);
        Assert.True(File.Exists(inpoutBackup));

        // 2. Disable Acer bloatware -> stops/disables bloatware + creates JSON backup; optional third-party untouched
        Assert.True(vm.DisableBloatware().IsOk);
        Assert.True(vm.HasServiceBackup);
        Assert.Equal("Stopped", rig.ServiceBackend.Services["AASSvc"].State);
        Assert.Equal("disabled", rig.ServiceBackend.Services["AASSvc"].StartType);
        Assert.Equal("Running", rig.ServiceBackend.Services["DtsApo4Service"].State);
        Assert.Equal("auto", rig.ServiceBackend.Services["DtsApo4Service"].StartType);

        // 3. Independent optional third-party toggle
        Assert.True(vm.SetOptionalServiceEnabled("DtsApo4Service", enabled: false).IsOk);
        Assert.Equal("Stopped", rig.ServiceBackend.Services["DtsApo4Service"].State);
        Assert.Equal("disabled", rig.ServiceBackend.Services["DtsApo4Service"].StartType);

        Assert.True(vm.SetOptionalServiceEnabled("DtsApo4Service", enabled: true).IsOk);
        Assert.Equal("Running", rig.ServiceBackend.Services["DtsApo4Service"].State);
        Assert.Equal("auto", rig.ServiceBackend.Services["DtsApo4Service"].StartType);

        // 4. Restore Acer bloatware from backup
        Assert.True(vm.RestoreBloatware().IsOk);
        Assert.Equal("auto", rig.ServiceBackend.Services["AASSvc"].StartType);
        Assert.Equal("Running", rig.ServiceBackend.Services["AASSvc"].State);

        // 5. Simulate uninstalled EC driver and recover from backup + reinitialize EC
        rig.EcClient.IsAvailable = false;
        vm.RefreshStatuses();
        Assert.False(vm.IsEcAvailable);

        rig.EcClient.IsAvailable = true; // Now RestoreAndRegister re-registers SCM and initializes EC
        Assert.True(vm.RecoverInpoutDriver().IsOk);
        Assert.Single(rig.ServiceBackend.RegisteredKernelDrivers);
        Assert.True(vm.IsEcAvailable);
    }
}
