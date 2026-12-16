using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Tests.App;

public sealed class AppBootstrapAndServiceRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public AppBootstrapAndServiceRecoveryTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PredatorHelperM4T1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }

    [Fact]
    public void SingleInstanceGuard_BlocksSecondInstance_AndSignalsWakeupEvent()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string mutexName = @"Local\PredatorHelperTest_Mutex_" + suffix;
        string eventName = @"Local\PredatorHelperTest_Wake_" + suffix;

        using var primary = new SingleInstanceGuard(mutexName, eventName);
        Assert.True(primary.IsPrimaryInstance);

        bool woke = false;
        using var signaled = new ManualResetEventSlim(false);
        primary.WakeupRequested += () =>
        {
            woke = true;
            signaled.Set();
        };
        primary.StartListeningForWakeups();

        using var secondary = new SingleInstanceGuard(mutexName, eventName);
        Assert.False(secondary.IsPrimaryInstance);
        secondary.SignalPrimaryWakeup();

        Assert.True(signaled.Wait(TimeSpan.FromSeconds(2)));
        Assert.True(woke);
    }

    [Fact]
    public async Task AppRuntimeHost_SkipsBatteryLimitOverwriteDuringActiveCalibration_AndRestoresSafetyOnDispose()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig config = AppConfig.CreateDefault();
        config = config with
        {
            Global = config.Global with { BatteryChargeLimit80 = true, RestoreStockModeLedOnExit = true },
        };
        Assert.True(store.Save(config).IsOk);

        var wmi = new FakeGamingWmi();
        var batteryWmi = new FakeBatteryWmi
        {
            Health = new BatteryHealthState(true, ChargeLimitEnabled: false, true, CalibrationActive: true, 0x03, [0x02]),
        };
        var ec = new FakeEcClient { CurrentEcMode = ThermalMode.Performance };
        var nvApi = new FakeNvApi();
        var display = new FakeDisplay();
        var power = new FakePowerWatcher { IsOnAcPower = true };
        var session = new FakeSessionWatcher();
        var rawInput = new FakeRawInput();
        var winKey = new FakeWinKey();
        var procs = new FakeProcs();
        var services = new FakeServiceBackend();
        var scheduler = new FakeTaskSchedulerBackend();

        using var host = new AppRuntimeHost(
            store,
            wmi,
            batteryWmi,
            ec,
            nvApi,
            display,
            power,
            session,
            rawInput,
            winKey,
            procs,
            services,
            scheduler,
            readBatteryTelemetry: () => HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(85, true, 90000, 86000, 4.4, 20, 0, 0)),
            readCpuTelemetry: () => new CpuTelemetry(12.5, 3400),
            readNvmeSmart: () => []);

        HardwareResult init = await host.InitializeAsync();
        Assert.True(init.IsOk, init.Message);

        // Because battery calibration is active in firmware, startup must NOT force 80% charge limit over WMI.
        Assert.Empty(batteryWmi.ChargeLimitWrites);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, host.BatteryCalibration.CurrentStatus.Phase);

        // Verify physical Predator key event (MakeCode=0x0075 Flags=0x0002) triggers PopupToggleRequested.
        bool toggleFired = false;
        host.PopupToggleRequested += () => toggleFired = true;
        rawInput.RaiseKey(makeCode: 0x0075, flags: RawInputParser.RiKeyE0, vKey: 0x00FF);
        Assert.True(toggleFired);

        // Put fans & gamma into active state, then Dispose -> Review Focus #1 safety restores Auto fans, gamma, stock LED, unhooks keys.
        Assert.True(host.FanCurveEngine.SetManual(80, 80).IsOk);
        ec.AppliedPresets.Clear();
        host.Dispose();

        Assert.Equal(FanMode.Auto, wmi.LastCpuFanMode);
        Assert.Equal(FanMode.Auto, wmi.LastGpuFanMode);
        Assert.True(display.RestoreGammaCount >= 1);
        Assert.False(winKey.IsLocked);
        Assert.True(ec.AppliedPresets.Count >= 1);
    }

    [Fact]
    public async Task AppRuntimeHost_SyncsExternalEcModeAndWmiFallbackToScenarioEngineGpuOcAndOsd()
    {
        using var ecRig = new AppTestRig();
        await ecRig.InitializeAsync();

        var osdTcs = new TaskCompletionSource<(ThermalMode Mode, string Name)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ecRig.Host.ScenarioEngine.ModeNotificationRequested += (m, name) => osdTcs.TrySetResult((m, name));

        // Establish PollOnce baseline then simulate physical Mode button shift to Turbo.
        Assert.True((await ecRig.Host.ModeLedDaemon.PollOnceAsync()).IsOk);
        ecRig.EcClient.CurrentEcMode = ThermalMode.Turbo;
        Assert.True((await ecRig.Host.ModeLedDaemon.PollOnceAsync()).IsOk);

        (ThermalMode mode, _) = await osdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ThermalMode.Turbo, mode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, ecRig.NvApi.CurrentOffset);
        Assert.Equal(ThermalMode.Turbo, ecRig.Host.ScenarioEngine.State.ActiveMode);

        // Verify WMI fallback path when EC is unavailable.
        using var wmiRig = new AppTestRig();
        wmiRig.EcClient.IsAvailable = false;
        await wmiRig.InitializeAsync();
        Assert.Equal(ThermalMode.Balanced, wmiRig.Host.ScenarioEngine.State.ActiveMode);

        wmiRig.GamingWmi.SetThermalMode(ThermalMode.Turbo);
        await wmiRig.Host.SyncWmiFallbackModeIfNeededAsync();
        Assert.Equal(ThermalMode.Turbo, wmiRig.Host.ScenarioEngine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, wmiRig.NvApi.CurrentOffset);
    }

    private sealed class FakeGamingWmi : IAcerGamingWmi
    {
        public FanMode LastCpuFanMode { get; private set; } = FanMode.Auto;
        public FanMode LastGpuFanMode { get; private set; } = FanMode.Auto;
        public ThermalMode CurrentMode { get; private set; } = ThermalMode.Balanced;

        public HardwareResult<ThermalMode> GetThermalMode() => HardwareResult<ThermalMode>.Ok(CurrentMode);
        public HardwareResult SetThermalMode(ThermalMode mode) { CurrentMode = mode; return HardwareResult.Ok(); }
        public HardwareResult<ulong> GetSupportedProfilesRaw() => HardwareResult<ulong>.Ok(0x73);
        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both) =>
            HardwareResult<FanBehaviorState>.Ok(new FanBehaviorState(LastCpuFanMode, LastGpuFanMode));
        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)
        {
            LastCpuFanMode = cpuMode;
            LastGpuFanMode = gpuMode;
            return HardwareResult.Ok();
        }
        public HardwareResult SetFanSpeed(byte fanIndex, byte percent) => HardwareResult.Ok();
        public HardwareResult<ulong> GetSupportedSensorsMask() => HardwareResult<ulong>.Ok(0x2270000);
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => HardwareResult<ushort>.Ok(0);
        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot() =>
            HardwareResult<ThermalSnapshot>.Ok(new ThermalSnapshot(52, 46, 40, 2100, 1900));
        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) => HardwareResult.Ok();
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => HardwareResult<RgbColor>.Ok(default);
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) => HardwareResult.Ok();
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => HardwareResult<byte[]>.Ok([]);
        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => HardwareResult<byte>.Ok(0);
        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => HardwareResult.Ok();
    }

    private sealed class FakeBatteryWmi : IAcerBatteryWmi
    {
        public BatteryHealthState Health { get; set; } = new(true, false, true, false, 0x03, [0x00]);
        public List<bool> ChargeLimitWrites { get; } = [];
        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) => HardwareResult<BatteryHealthState>.Ok(Health);
        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)
        {
            ChargeLimitWrites.Add(enabled);
            return HardwareResult.Ok();
        }
        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1) => HardwareResult.Ok();
        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) => HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.Unavailable);
    }

    private sealed class FakeEcClient : IIt5570EcClient
    {
        public bool IsAvailable => true;
        public int ConsecutiveBusErrors => 0;
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public List<byte> AppliedPresets { get; } = [];
        public HardwareResult Initialize() => HardwareResult.Ok();
        public byte ReadXram(ushort addr) => 0;
        public ThermalMode? ReadCurrentEcMode() => CurrentEcMode;
        public (byte FanA, byte FanB) ReadFanPwmDuty() => (60, 44);
        public void WriteSmbusDRegister(ushort addr, byte value) { }
        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            foreach (SmbusStep step in steps)
            {
                if (step.Kind == SmbusStepKind.WriteByte && step.Command == 0x01 && step.WordOrByte == 0xCD)
                {
                    // Record that a preset sequence executed
                    AppliedPresets.Add(1);
                }
            }

            return HardwareResult.Ok();
        }
        public void Dispose() { }
    }

    private sealed class FakeNvApi : INvApiController
    {
        public bool IsAvailable => true;
        public HardwareResult<GpuTelemetry> ReadTelemetry() => HardwareResult<GpuTelemetry>.Ok(new GpuTelemetry("RTX 4070", 45, 5, 1980, 8000, 18.0));
        public HardwareResult<GpuClockOffset> GetClockOffsets() => HardwareResult<GpuClockOffset>.Ok(GpuClockOffset.Stock);
        public HardwareResult SetClockOffsets(GpuClockOffset offset) => HardwareResult.Ok();
        public HardwareResult ResetClockOffsets() => HardwareResult.Ok();
        public void Dispose() { }
    }

    private sealed class FakeDisplay : IDisplayController
    {
        public int RestoreGammaCount { get; private set; }
        public IReadOnlyList<int> GetSupportedRefreshRates() => [60, 165];
        public int? GetCurrentRefreshRate() => 165;
        public HardwareResult SetRefreshRate(int hz) => HardwareResult.Ok();
        public HardwareResult SetBlueLightLevel(BlueLightLevel level) => HardwareResult.Ok();
        public HardwareResult RestoreGammaRamp() { RestoreGammaCount++; return HardwareResult.Ok(); }
        public void Dispose() { }
    }

    private sealed class FakePowerWatcher : IPowerPlanWatcher
    {
        public bool IsOnAcPower { get; set; } = true;
        public event Action<bool>? PowerSourceChanged;
        public event Action? SystemSuspending;
        public event Action? SystemResumed;
        public void Dispose() { }
        public void Unused() { PowerSourceChanged?.Invoke(true); SystemSuspending?.Invoke(); SystemResumed?.Invoke(); }
    }

    private sealed class FakeSessionWatcher : ISessionDisplayWatcher
    {
        public bool IsSessionLocked => false;
        public bool IsDisplayOff => false;
        public event Action<bool>? SessionLockChanged;
        public event Action<bool>? DisplayPowerChanged;
        public void Dispose() { }
        public void Unused() { SessionLockChanged?.Invoke(false); DisplayPowerChanged?.Invoke(false); }
    }

    private sealed class FakeRawInput : IRawInputHotkeyListener
    {
        public event Action<RawInputKeyEvent>? InputReceived;
        public HardwareResult Start() => HardwareResult.Ok();
        public void RaiseKey(ushort makeCode, ushort flags, ushort vKey) =>
            InputReceived?.Invoke(new RawInputKeyEvent(RawInputEventKind.Keyboard, makeCode, flags, vKey, null, DateTimeOffset.UtcNow));
        public void Dispose() { }
    }

    private sealed class FakeWinKey : IWindowsKeyFilter
    {
        public bool IsLocked { get; private set; }
        public HardwareResult SetLocked(bool locked) { IsLocked = locked; return HardwareResult.Ok(); }
        public void Dispose() { IsLocked = false; }
    }

    private sealed class FakeProcs : IProcessSnapshotProvider
    {
        public IReadOnlySet<string> GetRunningProcessNames() => new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeServiceBackend : IServiceControlBackend
    {
        public ServiceEntryStatus QueryService(string serviceName, ServiceGroup group) =>
            new(serviceName, group, Exists: false, State: "NotInstalled", StartType: "unknown");
        public HardwareResult StopService(string serviceName) => HardwareResult.Ok();
        public HardwareResult StartService(string serviceName) => HardwareResult.Ok();
        public HardwareResult SetServiceStartType(string serviceName, string startType) => HardwareResult.Ok();
        public bool IsScheduledTaskEnabled(string taskName) => false;
        public HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled) => HardwareResult.Ok();
        public int KillProcessesByName(string processName) => 0;
        public bool FileExists(string path) => false;
        public HardwareResult CopyFile(string source, string destination) => HardwareResult.Ok();
    }

    private sealed class FakeTaskSchedulerBackend : ITaskSchedulerBackend
    {
        public HardwareResult<bool> TaskExists(string taskPath) => HardwareResult<bool>.Ok(false);
        public HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath) => HardwareResult<LogonTaskAction?>.Ok(null);
        public HardwareResult RegisterLogonTask(LogonTaskDefinition definition) => HardwareResult.Ok();
        public HardwareResult DeleteTask(string taskPath) => HardwareResult.Ok();
    }
}
