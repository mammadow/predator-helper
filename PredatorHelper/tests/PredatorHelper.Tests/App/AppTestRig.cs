using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

internal sealed class AppTestRig : IDisposable
{
    public string TempDir { get; }
    public string ConfigPath { get; }
    public string FakeExePath { get; }
    public AppConfigStore ConfigStore { get; }
    public StubGamingWmi GamingWmi { get; } = new();
    public StubFirmwareSettings FirmwareSettings { get; } = new();
    public NoOpSystemRestarter Restarter { get; } = new();
    public StubBatteryWmi BatteryWmi { get; } = new();
    public StubEcClient EcClient { get; } = new();
    public StubNvApiController NvApi { get; } = new();
    public StubDisplayController Display { get; } = new();
    public StubPowerPlanWatcher PowerWatcher { get; } = new();
    public StubSessionDisplayWatcher SessionWatcher { get; } = new();
    public StubRawInputListener RawInput { get; } = new();
    public StubWindowsKeyFilter WinKey { get; } = new();
    public StubProcessSnapshotProvider ProcessProvider { get; } = new();
    public StubServiceControlBackend ServiceBackend { get; } = new();
    public StubTaskSchedulerBackend TaskSchedulerBackend { get; } = new();
    public StubModeKeySource ModeKey { get; } = new();
    public StubAudioPresets Audio { get; } = new();
    public StubFrameRate FrameRate { get; } = new();

    /// <summary>Virtual-key codes held down, as GetAsyncKeyState would report them.</summary>
    public HashSet<int> HeldKeys { get; } = [];

    /// <summary>Stands in for PredatorSense's own overlay opening on Ctrl + Predator key.</summary>
    public bool AcerOpensOverlay { get; set; }

    /// <summary>Stands in for Acer's AcerHardwareService + AcerAgentService running (they then own the Mode key).</summary>
    public bool AcerHandlesModeKey { get; set; }

    public BatteryTelemetry BatteryTelemetryValue { get; set; } = new(82, true, 90090, 78109, 13.30, 207, 0, 0);
    public CpuTelemetry CpuTelemetryValue { get; set; } = new(14.5, 3420);
    public List<NvmeSmartSummary> NvmeDrivesValue { get; set; } =
    [
        new("Micron 3400 1TB", "0", true, 54, 1),
        new("Samsung SSD 990 PRO 1TB", "1", true, 49, 0),
    ];

    public StubGpuPowerStateReader GpuPower { get; } = new();
    public int CpuReads { get; private set; }
    public int NvmeReads { get; private set; }

    /// <summary>Temperature-only refreshes from the drives' health logs, between full reads.</summary>
    public int NvmeTemperatureReads { get; private set; }

    /// <summary>What a temperature-only refresh reads; null keeps the drives as they are.</summary>
    public int? NvmeRefreshedTemperatureC { get; set; }
    public int BatteryFullReads { get; private set; }
    public int BatteryBasicReads { get; private set; }

    public AppRuntimeHost Host { get; }

    public AppTestRig(AppConfig? initialConfig = null, KeyboardColorProfile? keyboardColorProfile = null)
    {
        TempDir = Path.Combine(Path.GetTempPath(), "PredatorHelperRig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDir);
        ConfigPath = Path.Combine(TempDir, "config.json");
        FakeExePath = Path.Combine(TempDir, "PredatorHelper.App.exe");
        File.WriteAllBytes(FakeExePath, [0x4D, 0x5A]);

        ConfigStore = new AppConfigStore(ConfigPath);
        if (initialConfig is not null)
        {
            ConfigStore.Save(initialConfig);
        }

        Host = new AppRuntimeHost(
            ConfigStore,
            GamingWmi,
            BatteryWmi,
            EcClient,
            NvApi,
            Display,
            PowerWatcher,
            SessionWatcher,
            RawInput,
            WinKey,
            ProcessProvider,
            ServiceBackend,
            TaskSchedulerBackend,
            () =>
            {
                BatteryFullReads++;
                return HardwareResult<BatteryTelemetry>.Ok(BatteryTelemetryValue);
            },
            () =>
            {
                CpuReads++;
                return CpuTelemetryValue;
            },
            () =>
            {
                NvmeReads++;
                return NvmeDrivesValue;
            },
            readBatteryBasic: () =>
            {
                BatteryBasicReads++;
                return HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
                    BatteryTelemetryValue.Percent, BatteryTelemetryValue.OnAcPower, null, null, null, null, null, null));
            },
            gpuPowerState: GpuPower,
            firmwareSettings: FirmwareSettings,
            restarter: Restarter,
            modeKeySource: ModeKey,
            isAcerModeKeyHandlerRunning: () => AcerHandlesModeKey,
            audioPresets: Audio,
            isKeyDown: vk => HeldKeys.Contains(vk),
            acerOpensOverlay: () => AcerOpensOverlay,
            frameRate: FrameRate,
            keyboardColorProfile: keyboardColorProfile,
            refreshNvmeTemperatures: drives =>
            {
                NvmeTemperatureReads++;
                return NvmeRefreshedTemperatureC is int t ? [.. drives.Select(d => d with { TemperatureC = t })] : drives;
            });
    }

    /// <summary>Frame counting in memory: rates per process id, and whether starting fails like it does without admin.</summary>
    internal sealed class StubFrameRate : IFrameRateSource
    {
        public Dictionary<int, double> Rates { get; } = [];

        /// <summary>1% lows per process id; a process without one reports no low yet.</summary>
        public Dictionary<int, double> Lows { get; } = [];
        public bool FailStart { get; set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public bool IsRunning { get; private set; }
        public bool Disposed { get; private set; }

        public HardwareResult Start()
        {
            StartCalls++;
            if (FailStart)
            {
                return HardwareResult.Fail(HardwareStatus.AccessDenied, "Windows didn't start frame counting (error 5).");
            }

            IsRunning = true;
            return HardwareResult.Ok();
        }

        public void Stop()
        {
            StopCalls++;
            IsRunning = false;
        }

        public double? GetFramesPerSecond(int processId) =>
            IsRunning && Rates.TryGetValue(processId, out double fps) ? fps : null;

        public FrameStats? GetFrameStats(int processId) =>
            GetFramesPerSecond(processId) is double fps
                ? new FrameStats(fps, Lows.TryGetValue(processId, out double low) ? low : null)
                : null;

        public void Dispose()
        {
            Disposed = true;
            IsRunning = false;
        }
    }

    public Task<HardwareResult> InitializeAsync() => Host.InitializeAsync();

    public void Dispose()
    {
        Host.Dispose();
        try
        {
            if (Directory.Exists(TempDir))
            {
                Directory.Delete(TempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp directory cleanup errors.
        }
    }

    /// <summary>DTS:X Ultra in memory. Set <see cref="Missing"/> to act like a PC without DTS.</summary>
    internal sealed class StubAudioPresets : IAudioPresetController
    {
        public AudioPreset Current { get; set; } = AudioPreset.CustomAudio;
        public bool Missing { get; set; }
        public bool OnDefaultOutput { get; set; } = true;
        public List<AudioPreset> SetCalls { get; } = [];

        public HardwareResult<AudioPreset> GetPreset() => Missing
            ? HardwareResult<AudioPreset>.Fail(HardwareStatus.Unavailable, "DTS:X Ultra audio isn't installed on this PC.")
            : HardwareResult<AudioPreset>.Ok(Current);

        public HardwareResult SetPreset(AudioPreset preset)
        {
            SetCalls.Add(preset);
            if (Missing)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "DTS:X Ultra audio isn't installed on this PC.");
            }

            Current = preset;
            return HardwareResult.Ok();
        }

        public HardwareResult<bool> IsOnDefaultOutput() => Missing
            ? HardwareResult<bool>.Fail(HardwareStatus.Unavailable, "DTS:X Ultra audio isn't installed on this PC.")
            : HardwareResult<bool>.Ok(OnDefaultOutput);
    }

    /// <summary>In-memory firmware switches; GPU mode writes are recorded but the active mode stays put.</summary>
    internal sealed class StubFirmwareSettings : IAcerFirmwareSettings
    {
        public UsbPowerOffChargingState Usb { get; set; } = new(false, 30);
        public bool Overdrive { get; set; } = true;
        public byte KeyboardTimeoutSeconds { get; set; }
        public bool BootSound { get; set; }
        public GpuOperatingMode GpuMode { get; set; } = GpuOperatingMode.AutomaticSelection;
        public byte SupportedGpuMask { get; set; } = 0x07;
        public HardwareStatus ReadStatus { get; set; } = HardwareStatus.Ok;
        public HardwareResult FailNextWrite { get; set; } = HardwareResult.Ok();
        public List<string> Writes { get; } = [];

        public HardwareResult<UsbPowerOffChargingState> GetUsbPowerOffCharging() => Read(Usb);
        public HardwareResult<bool> GetLcdOverdrive() => Read(Overdrive);
        public HardwareResult<byte> GetKeyboardBacklightTimeout() => Read(KeyboardTimeoutSeconds);
        public HardwareResult<bool> GetBootAnimationSound() => Read(BootSound);
        public HardwareResult<GpuOperatingMode> GetGpuMode() => Read(GpuMode);
        public HardwareResult<IReadOnlyList<GpuOperatingMode>> GetSupportedGpuModes() =>
            Read(AcerFirmwareSettings.DecodeSupportedGpuModes(SupportedGpuMask));

        public HardwareResult SetUsbPowerOffCharging(UsbPowerOffChargingState state) => Write($"usb={state.Enabled}/{state.BatteryCutoffPercent}", () => Usb = state);
        public HardwareResult SetLcdOverdrive(bool enabled) => Write($"overdrive={enabled}", () => Overdrive = enabled);
        public HardwareResult SetKeyboardBacklightTimeout(byte seconds) => Write($"kbTimeout={seconds}", () => KeyboardTimeoutSeconds = seconds);
        public HardwareResult SetBootAnimationSound(bool enabled) => Write($"bootSound={enabled}", () => BootSound = enabled);
        public HardwareResult SetGpuMode(GpuOperatingMode mode) => Write($"gpu={mode}", () => GpuMode = mode);

        private HardwareResult<T> Read<T>(T value) =>
            ReadStatus == HardwareStatus.Ok ? HardwareResult<T>.Ok(value) : HardwareResult<T>.Fail(ReadStatus, "stub read failure");

        private HardwareResult Write(string what, Action apply)
        {
            Writes.Add(what);
            if (!FailNextWrite.IsOk)
            {
                HardwareResult fail = FailNextWrite;
                FailNextWrite = HardwareResult.Ok();
                return fail;
            }

            apply();
            return HardwareResult.Ok();
        }
    }

    internal sealed class StubGamingWmi : IAcerGamingWmi
    {
        public ThermalMode CurrentMode { get; private set; } = ThermalMode.Balanced;
        public List<ThermalMode> SetModeCalls { get; } = [];
        public FanMode CpuFanMode { get; private set; } = FanMode.Auto;
        public FanMode GpuFanMode { get; private set; } = FanMode.Auto;
        public int CpuManualPercent { get; private set; }
        public int GpuManualPercent { get; private set; }
        public ThermalSnapshot Snapshot { get; set; } = new(56, 48, 39, 2200, 1950);
        public List<KeyboardZones> ZoneWrites { get; } = [];
        public List<PulsarEffectConfig> PulsarWrites { get; } = [];

        public HardwareResult<ulong> GetSupportedProfilesRaw() => HardwareResult<ulong>.Ok(0x73);
        public HardwareResult<ThermalMode> GetThermalMode() => HardwareResult<ThermalMode>.Ok(CurrentMode);
        public HardwareResult SetThermalMode(ThermalMode mode)
        {
            CurrentMode = mode;
            SetModeCalls.Add(mode);
            return HardwareResult.Ok();
        }
        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both) =>
            HardwareResult<FanBehaviorState>.Ok(new FanBehaviorState(CpuFanMode, GpuFanMode));
        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)
        {
            CpuFanMode = cpuMode;
            GpuFanMode = gpuMode;
            return HardwareResult.Ok();
        }
        public HardwareResult SetFanSpeed(byte fanIndex, byte percent)
        {
            if (fanIndex == 1)
            {
                CpuManualPercent = percent;
            }
            else if (fanIndex == 4)
            {
                GpuManualPercent = percent;
            }
            return HardwareResult.Ok();
        }
        public HardwareResult<ulong> GetSupportedSensorsMask() => HardwareResult<ulong>.Ok(0x2270000);
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => HardwareResult<ushort>.Ok(0);
        public int ThermalReads { get; private set; }
        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot()
        {
            ThermalReads++;
            return HardwareResult<ThermalSnapshot>.Ok(Snapshot);
        }
        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) { ZoneWrites.Add(zones); return HardwareResult.Ok(); }
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => HardwareResult<RgbColor>.Ok(default);
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) { PulsarWrites.Add(config); return HardwareResult.Ok(); }
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => HardwareResult<byte[]>.Ok([]);
        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => HardwareResult<byte>.Ok(0);
        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => HardwareResult.Ok();
    }

    internal sealed class StubBatteryWmi : IAcerBatteryWmi
    {
        public BatteryHealthState Health { get; set; } = new(true, false, true, false, 0x03, [0x00]);
        public List<bool> ChargeLimitWrites { get; } = [];
        public List<bool> CalibrationWrites { get; } = [];

        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) => HardwareResult<BatteryHealthState>.Ok(Health);
        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)
        {
            ChargeLimitWrites.Add(enabled);
            Health = Health with { ChargeLimitEnabled = enabled };
            return HardwareResult.Ok();
        }
        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1)
        {
            CalibrationWrites.Add(enabled);
            Health = Health with { CalibrationActive = enabled };
            return HardwareResult.Ok();
        }
        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) => HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.Unavailable);
    }

    internal sealed class StubEcClient : IIt5570EcClient
    {
        public bool IsAvailable { get; set; } = true;
        public int ConsecutiveBusErrors => 0;
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public List<IReadOnlyList<SmbusStep>> LightingSequences { get; } = [];

        public HardwareResult Initialize() => IsAvailable ? HardwareResult.Ok() : HardwareResult.Fail(HardwareStatus.Unavailable, "EC unavailable");
        public byte ReadXram(ushort addr) => 0;
        public ThermalMode? ReadCurrentEcMode() => CurrentEcMode;
        public (byte FanA, byte FanB) ReadFanPwmDuty() => (60, 44);
        public void WriteSmbusDRegister(ushort addr, byte value) { }
        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            if (!IsAvailable)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "EC unavailable");
            }
            // Deferred Mode LED writes come from a timer thread.
            lock (LightingSequences)
            {
                LightingSequences.Add(steps.ToArray());
            }

            return HardwareResult.Ok();
        }
        public void Dispose() { }
    }

    internal sealed class StubGpuPowerStateReader : IGpuPowerStateReader
    {
        public GpuPowerState State { get; set; } = GpuPowerState.Active;
        public GpuPowerState Read() => State;
    }

    internal sealed class StubNvApiController : INvApiController
    {
        public bool IsAvailable { get; set; } = true;
        public GpuClockOffset CurrentOffset { get; private set; } = GpuClockOffset.Stock;
        public GpuTelemetry Telemetry { get; set; } = new("NVIDIA GeForce RTX 4070 Laptop GPU", 46, 12, 1980, 8000, 34.5);
        public List<GpuClockOffset> OffsetWrites { get; } = [];

        public int TelemetryReads { get; private set; }
        public HardwareResult<GpuTelemetry> ReadTelemetry()
        {
            TelemetryReads++;
            return HardwareResult<GpuTelemetry>.Ok(Telemetry);
        }
        public HardwareResult<GpuClockOffset> GetClockOffsets() => HardwareResult<GpuClockOffset>.Ok(CurrentOffset);
        public HardwareResult SetClockOffsets(GpuClockOffset offset)
        {
            CurrentOffset = offset;
            OffsetWrites.Add(offset);
            return HardwareResult.Ok();
        }
        public HardwareResult ResetClockOffsets() => SetClockOffsets(GpuClockOffset.Stock);
        public void Dispose() { }
    }

    internal sealed class StubDisplayController : IDisplayController
    {
        public IReadOnlyList<int> SupportedRates { get; set; } = [60, 75, 100, 120, 165];
        public int CurrentRefreshHz { get; private set; } = 165;
        public BlueLightLevel CurrentBlueLight { get; private set; } = BlueLightLevel.Off;
        public List<int> RefreshWrites { get; } = [];
        public List<BlueLightLevel> BlueLightWrites { get; } = [];

        public IReadOnlyList<int> GetSupportedRefreshRates() => SupportedRates;
        public int? GetCurrentRefreshRate() => CurrentRefreshHz;
        public HardwareResult SetRefreshRate(int hz) { CurrentRefreshHz = hz; RefreshWrites.Add(hz); return HardwareResult.Ok(); }
        public HardwareResult SetBlueLightLevel(BlueLightLevel level) { CurrentBlueLight = level; BlueLightWrites.Add(level); return HardwareResult.Ok(); }
        public HardwareResult RestoreGammaRamp() => HardwareResult.Ok();
        public void Dispose() { }
    }

    internal sealed class StubPowerPlanWatcher : IPowerPlanWatcher
    {
        public bool IsOnAcPower { get; private set; } = true;
        public event Action<bool>? PowerSourceChanged;
        public event Action? SystemSuspending;
        public event Action? SystemResumed;

        public void SimulateAcChanged(bool isOnAc)
        {
            IsOnAcPower = isOnAc;
            PowerSourceChanged?.Invoke(isOnAc);
        }

        public void SimulateSuspend() => SystemSuspending?.Invoke();
        public void SimulateResume() => SystemResumed?.Invoke();
        public void Dispose() { }
    }

    internal sealed class StubSessionDisplayWatcher : ISessionDisplayWatcher
    {
        public bool IsSessionLocked => false;
        public bool IsDisplayOff => false;
        public event Action<bool>? SessionLockChanged;
        public event Action<bool>? DisplayPowerChanged;
        public void SimulateLock(bool locked) => SessionLockChanged?.Invoke(locked);
        public void SimulateDisplayOff(bool off) => DisplayPowerChanged?.Invoke(off);
        public void Dispose() { }
    }

    internal sealed class StubRawInputListener : IRawInputHotkeyListener
    {
        public event Action<RawInputKeyEvent>? InputReceived;
        public HardwareResult Start() => HardwareResult.Ok();
        public void RaiseKey(ushort makeCode, ushort flags, ushort vKey) =>
            InputReceived?.Invoke(new RawInputKeyEvent(RawInputEventKind.Keyboard, makeCode, flags, vKey, null, DateTimeOffset.UtcNow));
        public void Dispose() { }
    }

    internal sealed class StubModeKeySource : IModeKeySource
    {
        public int StartCalls { get; private set; }
        public bool Disposed { get; private set; }
        public event Action? ModeKeyPressed;
        public HardwareResult Start()
        {
            StartCalls++;
            return HardwareResult.Ok();
        }
        public void Press() => ModeKeyPressed?.Invoke();
        public void Dispose() => Disposed = true;
    }

    internal sealed class StubWindowsKeyFilter : IWindowsKeyFilter
    {
        public bool IsLocked { get; private set; }
        public HardwareResult SetLocked(bool locked) { IsLocked = locked; return HardwareResult.Ok(); }
        public void Dispose() => IsLocked = false;
    }

    internal sealed class StubProcessSnapshotProvider : IProcessSnapshotProvider
    {
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Snapshots { get; private set; }
        public IReadOnlySet<string> GetRunningProcessNames()
        {
            Snapshots++;
            return Running;
        }
    }

    internal sealed class StubServiceControlBackend : IServiceControlBackend
    {
        public Dictionary<string, (ServiceGroup Group, bool Exists, string State, string StartType)> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> ScheduledTasks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RegisteredKernelDrivers { get; } = [];
        public List<string> KilledProcesses { get; } = [];

        public void AddService(string name, ServiceGroup group, string state = "Running", string startType = "auto") =>
            Services[name] = (group, true, state, startType);

        public ServiceEntryStatus QueryService(string serviceName, ServiceGroup group) =>
            Services.TryGetValue(serviceName, out var s)
                ? new ServiceEntryStatus(serviceName, group, s.Exists, s.State, s.StartType)
                : new ServiceEntryStatus(serviceName, group, Exists: false, State: "NotInstalled", StartType: "unknown");

        public HardwareResult StopService(string serviceName)
        {
            if (Services.TryGetValue(serviceName, out var s))
            {
                Services[serviceName] = (s.Group, s.Exists, "Stopped", s.StartType);
            }
            return HardwareResult.Ok();
        }

        public HardwareResult StartService(string serviceName)
        {
            if (Services.TryGetValue(serviceName, out var s))
            {
                Services[serviceName] = (s.Group, s.Exists, "Running", s.StartType);
            }
            return HardwareResult.Ok();
        }

        public HardwareResult SetServiceStartType(string serviceName, string startType)
        {
            if (Services.TryGetValue(serviceName, out var s))
            {
                Services[serviceName] = (s.Group, s.Exists, s.State, startType);
            }
            return HardwareResult.Ok();
        }

        public bool IsScheduledTaskEnabled(string taskName) =>
            ScheduledTasks.TryGetValue(taskName, out bool enabled) && enabled;

        public HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled)
        {
            ScheduledTasks[taskName] = enabled;
            return HardwareResult.Ok();
        }

        public int KillProcessesByName(string processName)
        {
            KilledProcesses.Add(processName);
            return 1;
        }

        public bool FileExists(string path) => Files.ContainsKey(path) || File.Exists(path);

        public HardwareResult CopyFile(string source, string destination)
        {
            byte[]? data = Files.TryGetValue(source, out byte[]? mem)
                ? mem
                : (File.Exists(source) ? File.ReadAllBytes(source) : null);

            if (data is null)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Missing source {source}");
            }

            Files[destination] = data;
            if (!destination.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase))
            {
                string? dir = Path.GetDirectoryName(destination);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllBytes(destination, data);
            }

            return HardwareResult.Ok();
        }

        public HardwareResult RegisterKernelDriverService(string serviceName, string driverPath)
        {
            RegisteredKernelDrivers.Add($"{serviceName}:{driverPath}");
            Services[serviceName] = (ServiceGroup.EcDriver, true, "Running", "auto");
            return HardwareResult.Ok();
        }
    }

    internal sealed class StubTaskSchedulerBackend : ITaskSchedulerBackend
    {
        public bool Registered { get; private set; }
        public LogonTaskDefinition? LastDefinition { get; private set; }

        public HardwareResult<bool> TaskExists(string taskPath) => HardwareResult<bool>.Ok(Registered);
        public HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath) =>
            HardwareResult<LogonTaskAction?>.Ok(Registered && LastDefinition is { } d ? new LogonTaskAction(d.ExecutablePath, d.Arguments) : null);
        public HardwareResult RegisterLogonTask(LogonTaskDefinition definition)
        {
            Registered = true;
            LastDefinition = definition;
            return HardwareResult.Ok();
        }
        public HardwareResult DeleteTask(string taskPath)
        {
            Registered = false;
            return HardwareResult.Ok();
        }
    }
}
