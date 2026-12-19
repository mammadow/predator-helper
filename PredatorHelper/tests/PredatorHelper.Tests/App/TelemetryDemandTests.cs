using PredatorHelper.App.Services;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.App;

/// <summary>
/// Background ticks with no window open must stay cheap: no NVAPI (it wakes the GPU), no SSD or battery WMI,
/// and BIOS sensors only every 10 s. Windows ask for more with a lease while they show it.
/// </summary>
public class TelemetryDemandTests
{
    [Fact]
    public void BackgroundTick_WithNoWindowOpen_TakesOnlyTheCheapReadings()
    {
        using var rig = new AppTestRig();

        _ = rig.Host.RefreshTelemetry(readEverything: false);
        _ = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal(0, rig.NvApi.TelemetryReads);
        Assert.Equal(0, rig.NvmeReads);
        Assert.Equal(0, rig.CpuReads);
        Assert.Equal(0, rig.BatteryFullReads);
        Assert.Equal(2, rig.BatteryBasicReads);
        // The tray tooltip's temperatures are refreshed every 10 s, not every tick.
        Assert.Equal(1, rig.GamingWmi.ThermalReads);
    }

    [Fact]
    public void LiveSensorsLease_ReadsAnAwakeGpu_ButNeverWakesASleepingOne()
    {
        using var rig = new AppTestRig();
        IDisposable lease = rig.Host.RequestTelemetryDetail(TelemetryDetail.LiveSensors);

        LiveHardwareSnapshot awake = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(1, rig.NvApi.TelemetryReads);
        Assert.NotNull(awake.Gpu);
        Assert.False(awake.GpuAsleep);
        Assert.Equal(1, rig.CpuReads);
        Assert.Equal(1, rig.BatteryFullReads);

        rig.GpuPower.State = GpuPowerState.Asleep;
        LiveHardwareSnapshot asleep = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(1, rig.NvApi.TelemetryReads);
        Assert.Null(asleep.Gpu);
        Assert.True(asleep.GpuAsleep);
        // The BIOS still reports the GPU temperature without waking it.
        Assert.Equal(rig.GamingWmi.Snapshot.GpuTempC, asleep.Thermal?.GpuTempC);

        lease.Dispose();
        rig.GpuPower.State = GpuPowerState.Active;
        LiveHardwareSnapshot closed = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(1, rig.NvApi.TelemetryReads);
        Assert.Null(closed.Gpu);
        Assert.False(closed.GpuAsleep);
    }

    [Fact]
    public void UnknownGpuPowerState_StillReadsNvapiWhileShown()
    {
        using var rig = new AppTestRig();
        rig.GpuPower.State = GpuPowerState.Unknown;
        using IDisposable lease = rig.Host.RequestTelemetryDetail(TelemetryDetail.LiveSensors);

        LiveHardwareSnapshot snap = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal(1, rig.NvApi.TelemetryReads);
        Assert.NotNull(snap.Gpu);
    }

    [Fact]
    public void StorageHealthLease_ReadsOnOpen_ThenAtMostEvery30Seconds()
    {
        using var rig = new AppTestRig();

        using (rig.Host.RequestTelemetryDetail(TelemetryDetail.StorageHealth))
        {
            LiveHardwareSnapshot first = rig.Host.RefreshTelemetry(readEverything: false);
            LiveHardwareSnapshot second = rig.Host.RefreshTelemetry(readEverything: false);
            Assert.Equal(1, rig.NvmeReads);
            Assert.Equal(2, first.NvmeDrives.Count);
            Assert.Equal(2, second.NvmeDrives.Count);
        }

        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(1, rig.NvmeReads);

        // Opening the Monitor again reads straight away.
        using (rig.Host.RequestTelemetryDetail(TelemetryDetail.StorageHealth))
        {
            _ = rig.Host.RefreshTelemetry(readEverything: false);
        }

        Assert.Equal(2, rig.NvmeReads);
    }

    [Fact]
    public void StorageHealthLease_RefreshesTemperaturesEvery4Seconds_BetweenFullReads()
    {
        using var rig = new AppTestRig();
        long clock = 1_000_000;
        rig.Host.TickClock = () => clock;
        rig.NvmeRefreshedTemperatureC = 61;
        using IDisposable lease = rig.Host.RequestTelemetryDetail(TelemetryDetail.StorageHealth);

        LiveHardwareSnapshot first = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((1, 0), (rig.NvmeReads, rig.NvmeTemperatureReads));
        Assert.Equal(54, first.NvmeDrives[0].TemperatureC);

        clock += 2_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(0, rig.NvmeTemperatureReads);

        clock += 2_000;
        LiveHardwareSnapshot refreshed = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((1, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));
        Assert.All(refreshed.NvmeDrives, d => Assert.Equal(61, d.TemperatureC));
        Assert.Equal("Samsung SSD 990 PRO 1TB", refreshed.NvmeDrives[1].Model);

        // The full read comes back every 30 s and puts the temperature refresh off again.
        clock += 26_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((2, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));
        clock += 2_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((2, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));
    }

    [Fact]
    public void TemperatureRefresh_WaitsForAStorageLease()
    {
        using var rig = new AppTestRig();
        long clock = 1_000_000;
        rig.Host.TickClock = () => clock;
        using (rig.Host.RequestTelemetryDetail(TelemetryDetail.StorageHealth))
        {
            _ = rig.Host.RefreshTelemetry(readEverything: false);
        }

        clock += 10_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal((1, 0), (rig.NvmeReads, rig.NvmeTemperatureReads));
    }

    [Fact]
    public void ThermalsLease_ReadsBiosSensorsEveryTick()
    {
        using var rig = new AppTestRig();
        using IDisposable lease = rig.Host.RequestTelemetryDetail(TelemetryDetail.Thermals);

        _ = rig.Host.RefreshTelemetry(readEverything: false);
        _ = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal(2, rig.GamingWmi.ThermalReads);
        Assert.Equal(0, rig.NvApi.TelemetryReads);
        Assert.Equal(0, rig.CpuReads);
    }

    [Fact]
    public void FanEngineReading_IsReused_InsteadOfAskingTheBiosAgain()
    {
        using var rig = new AppTestRig();
        Assert.True(rig.Host.FanCurveEngine.SetManual(50, 50).IsOk);
        Assert.True(rig.Host.FanCurveEngine.TickOnce().IsOk);
        int readsByFanEngine = rig.GamingWmi.ThermalReads;
        Assert.True(readsByFanEngine >= 1);

        using IDisposable lease = rig.Host.RequestTelemetryDetail(TelemetryDetail.Thermals);
        LiveHardwareSnapshot snap = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal(readsByFanEngine, rig.GamingWmi.ThermalReads);
        Assert.Equal(rig.GamingWmi.Snapshot, snap.Thermal);
    }

    [Fact]
    public void StartupRead_IsComplete_AndBackgroundTicksKeepTheBatteryDetails()
    {
        using var rig = new AppTestRig();

        LiveHardwareSnapshot startup = rig.Host.RefreshTelemetryOnce();
        Assert.Equal(1, rig.NvmeReads);
        Assert.Equal(1, rig.BatteryFullReads);
        Assert.Equal(1, rig.NvApi.TelemetryReads);
        Assert.Equal(2, startup.NvmeDrives.Count);

        rig.BatteryTelemetryValue = rig.BatteryTelemetryValue with { Percent = 70 };
        LiveHardwareSnapshot tick = rig.Host.RefreshTelemetry(readEverything: false);

        Assert.Equal(1, rig.BatteryFullReads);
        Assert.Equal(70, tick.Battery?.Percent);
        Assert.Equal(startup.Battery?.WearPercent, tick.Battery?.WearPercent);
        Assert.Equal(startup.Battery?.CycleCount, tick.Battery?.CycleCount);
        Assert.Equal(2, tick.NvmeDrives.Count);
    }

    [Fact]
    public void StartupRead_LeavesASleepingGpuAlone()
    {
        using var rig = new AppTestRig();
        rig.GpuPower.State = GpuPowerState.Asleep;

        LiveHardwareSnapshot startup = rig.Host.RefreshTelemetryOnce();

        Assert.Equal(0, rig.NvApi.TelemetryReads);
        Assert.True(startup.GpuAsleep);
    }

    [Fact]
    public void MergeBasicBattery_DropsRatesOnceTheChargerStateChanges()
    {
        var full = new BatteryTelemetry(80, true, 90000, 85000, 5.6, 120, 25000, 0);

        BatteryTelemetry stillPluggedIn = AppRuntimeHost.MergeBasicBattery(
            new BatteryTelemetry(81, true, null, null, null, null, null, null), full);
        Assert.Equal(81, stillPluggedIn.Percent);
        Assert.Equal(25000, stillPluggedIn.ChargeRateMw);
        Assert.Equal(120, stillPluggedIn.CycleCount);

        BatteryTelemetry unplugged = AppRuntimeHost.MergeBasicBattery(
            new BatteryTelemetry(81, false, null, null, null, null, null, null), full);
        Assert.Null(unplugged.ChargeRateMw);
        Assert.Null(unplugged.DischargeRateMw);
        Assert.Equal(5.6, unplugged.WearPercent);

        BatteryTelemetry neverReadFully = AppRuntimeHost.MergeBasicBattery(
            new BatteryTelemetry(50, false, null, null, null, null, null, null), lastFull: null);
        Assert.Equal(50, neverReadFully.Percent);
        Assert.Null(neverReadFully.CycleCount);
    }

    [Fact]
    public void MonitoringWindow_ShowsASleepingGpuAsAsleep_AndReleasesItsLeaseOnClose()
    {
        using var rig = new AppTestRig();
        rig.GpuPower.State = GpuPowerState.Asleep;

        var vm = new MonitoringViewModel(rig.Host);
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal("Asleep", vm.GpuClockText);
        Assert.Equal("0%", vm.GpuUtilText);
        Assert.Equal(1, rig.NvmeReads);

        vm.Dispose();
        rig.GpuPower.State = GpuPowerState.Active;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(0, rig.NvApi.TelemetryReads);
        Assert.Equal(1, rig.NvmeReads);
    }

    [Fact]
    public async Task ScenarioCheck_ListsProcessesOnlyWhenAScenarioLinksAGame()
    {
        // The scenario engine is driven directly so the host's 2 s background timer doesn't run alongside.
        using var rig = new AppTestRig();
        AppConfig config = AppConfig.CreateDefault();
        Assert.True((await rig.Host.ScenarioEngine.ApplyConfigAsync(config)).IsOk);
        int before = rig.ProcessProvider.Snapshots;

        _ = await rig.Host.ScenarioEngine.EvaluateRunningProcessesAsync();
        Assert.Equal(before, rig.ProcessProvider.Snapshots);

        List<ScenarioProfile> scenarios = [.. config.Scenarios];
        scenarios[1] = scenarios[1] with { LinkedExecutables = ["game.exe"] };
        Assert.True((await rig.Host.ScenarioEngine.ApplyConfigAsync(config with { Scenarios = scenarios })).IsOk);
        int afterApply = rig.ProcessProvider.Snapshots;

        _ = await rig.Host.ScenarioEngine.EvaluateRunningProcessesAsync();
        Assert.Equal(afterApply + 1, rig.ProcessProvider.Snapshots);
    }

    [Theory]
    [InlineData(1u, GpuPowerState.Active)]
    [InlineData(2u, GpuPowerState.Asleep)]
    [InlineData(4u, GpuPowerState.Asleep)]
    [InlineData(0u, GpuPowerState.Unknown)]
    [InlineData(5u, GpuPowerState.Unknown)]
    public void PnpGpuPowerState_MapsDevicePowerStates(uint devicePowerState, GpuPowerState expected)
    {
        Assert.Equal(expected, PnpGpuPowerStateReader.MapDevicePowerState(devicePowerState));
    }

    [Fact]
    public void PnpGpuPowerState_ReadsWithoutThrowing_OnAnyMachine()
    {
        var reader = new PnpGpuPowerStateReader();
        GpuPowerState first = reader.Read();
        GpuPowerState second = reader.Read();
        Assert.True(Enum.IsDefined(first));
        Assert.True(Enum.IsDefined(second));
    }
}
