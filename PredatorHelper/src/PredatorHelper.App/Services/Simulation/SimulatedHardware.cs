using System.IO;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.Services.Simulation;

/// <summary>
/// In-memory PHN16-71 hardware used by <c>--simulate</c> so the UI can be previewed, demoed, or
/// screenshotted on any machine without touching BIOS WMI, the EC, NVAPI, services, the display
/// gamma ramp, or the scheduled task. All state lives in this process and a sandbox folder.
/// </summary>
internal sealed class SimulatedHardware
{
    private readonly DateTime _startUtc = DateTime.UtcNow;

    public SimulatedHardware(string sandboxDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxDirectory);
        SandboxDirectory = sandboxDirectory;
        Directory.CreateDirectory(sandboxDirectory);

        GamingWmi = new SimGamingWmi(this);
        FirmwareSettings = new SimFirmwareSettings();
        NvApi = new SimNvApiController(this);
        ServiceBackend = new SimServiceControlBackend(sandboxDirectory);
        ServiceBackend.AddService("AASSvc", ServiceGroup.AcerBloatware);
        ServiceBackend.AddService("AcerLightingService", ServiceGroup.AcerBloatware);
        ServiceBackend.AddService("AcerCCAgentSvis", ServiceGroup.AcerBloatware, "Stopped", "demand");
        ServiceBackend.AddService("AcerQAAgentSvis", ServiceGroup.AcerBloatware);
        ServiceBackend.AddService("DtsApo4Service", ServiceGroup.OptionalThirdParty);
        ServiceBackend.AddService("Killer Network Service", ServiceGroup.OptionalThirdParty, "Stopped", "demand");
        ServiceBackend.AddService(AcerServiceManager.EcDriverServiceName, ServiceGroup.EcDriver);
    }

    public string SandboxDirectory { get; }
    public string ConfigPath => Path.Combine(SandboxDirectory, "config.json");
    public string ServiceBackupJsonPath => Path.Combine(SandboxDirectory, "service-backup.json");
    public string InpoutBackupPath => Path.Combine(SandboxDirectory, "drivers", "inpoutx64.sys");

    public SimGamingWmi GamingWmi { get; }
    public SimFirmwareSettings FirmwareSettings { get; }
    public NoOpSystemRestarter Restarter { get; } = new();
    public SimBatteryWmi BatteryWmi { get; } = new();
    public SimEcClient EcClient { get; } = new();
    public SimNvApiController NvApi { get; private set; } = null!;
    public SimDisplayController Display { get; } = new();
    public SimPowerPlanWatcher PowerWatcher { get; } = new();
    public SimSessionDisplayWatcher SessionWatcher { get; } = new();
    public SimRawInputListener RawInput { get; } = new();
    public SimWindowsKeyFilter WinKey { get; } = new();
    public SimProcessSnapshotProvider ProcessProvider { get; } = new();
    public SimServiceControlBackend ServiceBackend { get; }
    public SimTaskSchedulerBackend TaskSchedulerBackend { get; } = new();
    public SimAudioPresetController AudioPresets { get; } = new();

    /// <summary>Slow sine wobble (−1..1) so live readouts and sparklines visibly move.</summary>
    internal double Wobble(double periodSeconds, double phase = 0) =>
        Math.Sin(((DateTime.UtcNow - _startUtc).TotalSeconds * 2 * Math.PI / periodSeconds) + phase);

    internal int ModeHeat => GamingWmi.CurrentMode switch
    {
        ThermalMode.Eco => 0,
        ThermalMode.Quiet => 4,
        ThermalMode.Balanced => 10,
        ThermalMode.Performance => 17,
        ThermalMode.Turbo => 24,
        _ => 10,
    };

    public HardwareResult<BatteryTelemetry> ReadBatteryTelemetry() =>
        HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
            Percent: PowerWatcher.IsOnAcPower ? 82 : 64,
            OnAcPower: PowerWatcher.IsOnAcPower,
            DesignCapacityMwh: 90090,
            FullChargeCapacityMwh: 84210,
            WearPercent: 6.5,
            CycleCount: 143,
            ChargeRateMw: PowerWatcher.IsOnAcPower ? 18400 : 0,
            DischargeRateMw: PowerWatcher.IsOnAcPower ? 0 : 21800));

    public CpuTelemetry ReadCpuTelemetry() =>
        new(
            UsagePercent: Math.Round(Math.Clamp(18 + (ModeHeat * 0.8) + (Wobble(17) * 9), 1, 100), 1),
            EffectiveClockMhz: 2400 + (ModeHeat * 60) + (int)(Wobble(11, 1.3) * 350));

    public IReadOnlyList<NvmeSmartSummary> ReadNvmeSmart() =>
    [
        new NvmeSmartSummary("Micron 3400 1TB (simulated)", "0", true, 46 + (int)(Wobble(40) * 3), 2),
        new NvmeSmartSummary("Samsung SSD 990 PRO 2TB (simulated)", "1", true, 41 + (int)(Wobble(55, 0.7) * 2), 0),
    ];

    /// <summary>DTS:X Ultra as it is on the PHN16-71: present, on the speakers, starting in Custom Audio.</summary>
    internal sealed class SimAudioPresetController : IAudioPresetController
    {
        private readonly object _sync = new();
        private AudioPreset _preset = AudioPreset.CustomAudio;

        public HardwareResult<AudioPreset> GetPreset()
        {
            lock (_sync)
            {
                return HardwareResult<AudioPreset>.Ok(_preset);
            }
        }

        public HardwareResult SetPreset(AudioPreset preset)
        {
            lock (_sync)
            {
                _preset = preset;
                return HardwareResult.Ok();
            }
        }

        public HardwareResult<bool> IsOnDefaultOutput() => HardwareResult<bool>.Ok(true);
    }

    internal sealed class SimGamingWmi : IAcerGamingWmi
    {
        private readonly SimulatedHardware _owner;
        private readonly object _sync = new();
        private FanMode _cpuFanMode = FanMode.Auto;
        private FanMode _gpuFanMode = FanMode.Auto;
        private int _cpuManualPercent = 50;
        private int _gpuManualPercent = 50;

        public SimGamingWmi(SimulatedHardware owner) => _owner = owner;

        public ThermalMode CurrentMode { get; private set; } = ThermalMode.Balanced;

        public HardwareResult<ulong> GetSupportedProfilesRaw() => HardwareResult<ulong>.Ok(0x73);
        public HardwareResult<ThermalMode> GetThermalMode() => HardwareResult<ThermalMode>.Ok(CurrentMode);

        public HardwareResult SetThermalMode(ThermalMode mode)
        {
            CurrentMode = mode;
            _owner.EcClient.CurrentEcMode = mode;
            return HardwareResult.Ok();
        }

        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both)
        {
            lock (_sync)
            {
                return HardwareResult<FanBehaviorState>.Ok(new FanBehaviorState(_cpuFanMode, _gpuFanMode));
            }
        }

        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)
        {
            lock (_sync)
            {
                _cpuFanMode = cpuMode;
                _gpuFanMode = gpuMode;
            }

            return HardwareResult.Ok();
        }

        public HardwareResult SetFanSpeed(byte fanIndex, byte percent)
        {
            lock (_sync)
            {
                if (fanIndex == (byte)FanIndex.Cpu)
                {
                    _cpuManualPercent = percent;
                }
                else if (fanIndex == (byte)FanIndex.Gpu)
                {
                    _gpuManualPercent = percent;
                }
            }

            return HardwareResult.Ok();
        }

        public HardwareResult<ulong> GetSupportedSensorsMask() => HardwareResult<ulong>.Ok(0x2270000);
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => HardwareResult<ushort>.Ok(0);

        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot()
        {
            int heat = _owner.ModeHeat;
            int cpuTemp = 52 + heat + (int)(_owner.Wobble(23) * 6);
            int gpuTemp = 45 + heat + (int)(_owner.Wobble(31, 0.8) * 4);

            int cpuRpm;
            int gpuRpm;
            lock (_sync)
            {
                cpuRpm = RpmFor(_cpuFanMode, _cpuManualPercent, cpuTemp);
                gpuRpm = RpmFor(_gpuFanMode, _gpuManualPercent, gpuTemp);
            }

            return HardwareResult<ThermalSnapshot>.Ok(new ThermalSnapshot(cpuTemp, gpuTemp, 38, cpuRpm, gpuRpm));
        }

        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) => HardwareResult.Ok();
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => HardwareResult<RgbColor>.Ok(default);
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) => HardwareResult.Ok();
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => HardwareResult<byte[]>.Ok([]);

        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => settingId switch
        {
            AcerGamingMiscIds.GpuMode => HardwareResult<byte>.Ok((byte)GpuOperatingMode.AutomaticSelection),
            AcerGamingMiscIds.GpuModeSupported => HardwareResult<byte>.Ok(0x07),
            _ => HardwareResult<byte>.Ok(0),
        };

        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => HardwareResult.Ok();

        private static int RpmFor(FanMode mode, int manualPercent, int tempC) => mode switch
        {
            FanMode.Max => 6100,
            FanMode.Custom => 1500 + (manualPercent * 45),
            _ => Math.Clamp(1400 + ((tempC - 45) * 110), 0, 5800),
        };
    }

    /// <summary>In-memory firmware switches. GPU mode writes are kept as "next boot" and never change the active mode.</summary>
    internal sealed class SimFirmwareSettings : IAcerFirmwareSettings
    {
        private readonly object _sync = new();
        private UsbPowerOffChargingState _usb = new(false, 30);
        private bool _overdrive = true;
        private byte _keyboardTimeout;
        private bool _bootSound;

        public GpuOperatingMode ActiveGpuMode { get; } = GpuOperatingMode.AutomaticSelection;
        public GpuOperatingMode? NextBootGpuMode { get; private set; }

        public HardwareResult<UsbPowerOffChargingState> GetUsbPowerOffCharging() { lock (_sync) return HardwareResult<UsbPowerOffChargingState>.Ok(_usb); }
        public HardwareResult<bool> GetLcdOverdrive() { lock (_sync) return HardwareResult<bool>.Ok(_overdrive); }
        public HardwareResult<byte> GetKeyboardBacklightTimeout() { lock (_sync) return HardwareResult<byte>.Ok(_keyboardTimeout); }
        public HardwareResult<bool> GetBootAnimationSound() { lock (_sync) return HardwareResult<bool>.Ok(_bootSound); }

        public HardwareResult<GpuOperatingMode> GetGpuMode()
        {
            lock (_sync) return HardwareResult<GpuOperatingMode>.Ok(NextBootGpuMode ?? ActiveGpuMode);
        }

        public HardwareResult<IReadOnlyList<GpuOperatingMode>> GetSupportedGpuModes() =>
            HardwareResult<IReadOnlyList<GpuOperatingMode>>.Ok(AcerFirmwareSettings.DecodeSupportedGpuModes(0x07));

        public HardwareResult SetUsbPowerOffCharging(UsbPowerOffChargingState state)
        {
            if (!AcerFirmwareSettings.UsbCutoffPercents.Contains(state.BatteryCutoffPercent))
            {
                return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Unsupported battery cut-off.");
            }

            lock (_sync) _usb = state;
            return HardwareResult.Ok();
        }

        public HardwareResult SetLcdOverdrive(bool enabled) { lock (_sync) _overdrive = enabled; return HardwareResult.Ok(); }
        public HardwareResult SetKeyboardBacklightTimeout(byte seconds) { lock (_sync) _keyboardTimeout = seconds; return HardwareResult.Ok(); }
        public HardwareResult SetBootAnimationSound(bool enabled) { lock (_sync) _bootSound = enabled; return HardwareResult.Ok(); }

        public HardwareResult SetGpuMode(GpuOperatingMode mode)
        {
            lock (_sync) NextBootGpuMode = mode;
            return HardwareResult.Ok();
        }
    }

    internal sealed class SimBatteryWmi : IAcerBatteryWmi
    {
        private BatteryHealthState _health = new(true, false, true, false, 0x03, [0x00]);

        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) =>
            HardwareResult<BatteryHealthState>.Ok(_health);

        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)
        {
            _health = _health with { ChargeLimitEnabled = enabled };
            return HardwareResult.Ok();
        }

        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1)
        {
            _health = _health with { CalibrationActive = enabled };
            return HardwareResult.Ok();
        }

        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) =>
            HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.Unavailable, "Simulated battery has no raw function data.");
    }

    internal sealed class SimEcClient : IIt5570EcClient
    {
        public bool IsAvailable => true;
        public int ConsecutiveBusErrors => 0;
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;

        public HardwareResult Initialize() => HardwareResult.Ok();
        public byte ReadXram(ushort addr) => 0;
        public ThermalMode? ReadCurrentEcMode() => CurrentEcMode;
        public (byte FanA, byte FanB) ReadFanPwmDuty() => (60, 44);
        public void WriteSmbusDRegister(ushort addr, byte value) { }
        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true) => HardwareResult.Ok();
        public void Dispose() { }
    }

    internal sealed class SimNvApiController : INvApiController
    {
        private readonly SimulatedHardware _owner;
        private GpuClockOffset _offset = GpuClockOffset.Stock;

        public SimNvApiController(SimulatedHardware owner) => _owner = owner;

        public bool IsAvailable => true;

        public HardwareResult<GpuTelemetry> ReadTelemetry() =>
            HardwareResult<GpuTelemetry>.Ok(new GpuTelemetry(
                "NVIDIA GeForce RTX 4070 Laptop GPU (simulated)",
                45 + _owner.ModeHeat + (int)(_owner.Wobble(31, 0.8) * 4),
                Math.Clamp(8 + (_owner.ModeHeat * 2) + (int)(_owner.Wobble(13) * 6), 0, 100),
                1500 + (_owner.ModeHeat * 25) + _offset.CoreMhz,
                8000 + _offset.MemoryMhz,
                Math.Round(18 + (_owner.ModeHeat * 2.5) + (_owner.Wobble(19) * 4), 1)));

        public HardwareResult<GpuClockOffset> GetClockOffsets() => HardwareResult<GpuClockOffset>.Ok(_offset);

        public HardwareResult SetClockOffsets(GpuClockOffset offset)
        {
            _offset = offset;
            return HardwareResult.Ok();
        }

        public HardwareResult ResetClockOffsets() => SetClockOffsets(GpuClockOffset.Stock);
        public void Dispose() { }
    }

    internal sealed class SimDisplayController : IDisplayController
    {
        private int _currentHz = 165;

        public IReadOnlyList<int> GetSupportedRefreshRates() => [60, 120, 165];
        public int? GetCurrentRefreshRate() => _currentHz;

        public HardwareResult SetRefreshRate(int hz)
        {
            _currentHz = hz;
            return HardwareResult.Ok();
        }

        public HardwareResult SetBlueLightLevel(BlueLightLevel level) => HardwareResult.Ok();
        public HardwareResult RestoreGammaRamp() => HardwareResult.Ok();
        public void Dispose() { }
    }

    internal sealed class SimPowerPlanWatcher : IPowerPlanWatcher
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

    internal sealed class SimSessionDisplayWatcher : ISessionDisplayWatcher
    {
        public bool IsSessionLocked => false;
        public bool IsDisplayOff => false;
#pragma warning disable CS0067 // Events are part of the interface contract; the simulator never raises them.
        public event Action<bool>? SessionLockChanged;
        public event Action<bool>? DisplayPowerChanged;
#pragma warning restore CS0067
        public void Dispose() { }
    }

    internal sealed class SimRawInputListener : IRawInputHotkeyListener
    {
#pragma warning disable CS0067
        public event Action<RawInputKeyEvent>? InputReceived;
#pragma warning restore CS0067
        public HardwareResult Start() => HardwareResult.Ok();
        public void Dispose() { }
    }

    internal sealed class SimWindowsKeyFilter : IWindowsKeyFilter
    {
        public bool IsLocked { get; private set; }

        public HardwareResult SetLocked(bool locked)
        {
            IsLocked = locked;
            return HardwareResult.Ok();
        }

        public void Dispose() => IsLocked = false;
    }

    internal sealed class SimProcessSnapshotProvider : IProcessSnapshotProvider
    {
        public IReadOnlySet<string> GetRunningProcessNames() => new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class SimServiceControlBackend : IServiceControlBackend
    {
        private readonly string _sandboxDirectory;
        private readonly object _sync = new();
        private readonly Dictionary<string, (ServiceGroup Group, string State, string StartType)> _services =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _tasks = new(StringComparer.OrdinalIgnoreCase);

        public SimServiceControlBackend(string sandboxDirectory) => _sandboxDirectory = sandboxDirectory;

        public void AddService(string name, ServiceGroup group, string state = "Running", string startType = "auto")
        {
            lock (_sync)
            {
                _services[name] = (group, state, startType);
            }
        }

        public ServiceEntryStatus QueryService(string serviceName, ServiceGroup group)
        {
            lock (_sync)
            {
                return _services.TryGetValue(serviceName, out var s)
                    ? new ServiceEntryStatus(serviceName, group, true, s.State, s.StartType)
                    : new ServiceEntryStatus(serviceName, group, Exists: false, State: "NotInstalled", StartType: "unknown");
            }
        }

        public HardwareResult StopService(string serviceName) => Update(serviceName, state: "Stopped");
        public HardwareResult StartService(string serviceName) => Update(serviceName, state: "Running");
        public HardwareResult SetServiceStartType(string serviceName, string startType) => Update(serviceName, startType: startType);

        public bool IsScheduledTaskEnabled(string taskName)
        {
            lock (_sync)
            {
                return _tasks.TryGetValue(taskName, out bool enabled) && enabled;
            }
        }

        public HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled)
        {
            lock (_sync)
            {
                _tasks[taskName] = enabled;
            }

            return HardwareResult.Ok();
        }

        public int KillProcessesByName(string processName) => 0;

        public bool FileExists(string path) => File.Exists(Redirect(path));

        public HardwareResult CopyFile(string source, string destination)
        {
            try
            {
                string target = Redirect(destination);
                string? dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // Never read real system files in the simulator; write a recognizable placeholder instead.
                File.WriteAllBytes(target, [0x4D, 0x5A, 0x53, 0x49, 0x4D]);
                return HardwareResult.Ok();
            }
            catch (Exception ex)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, ex.Message);
            }
        }

        public HardwareResult RegisterKernelDriverService(string serviceName, string driverPath)
        {
            AddService(serviceName, ServiceGroup.EcDriver);
            return HardwareResult.Ok();
        }

        /// <summary>Paths outside the sandbox (e.g. C:\Windows\System32\drivers) are mapped into it.</summary>
        private string Redirect(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            string full = Path.GetFullPath(path);
            string sandbox = Path.GetFullPath(_sandboxDirectory);
            if (full.StartsWith(sandbox, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }

            return Path.Combine(sandbox, "system", Path.GetFileName(full));
        }

        private HardwareResult Update(string serviceName, string? state = null, string? startType = null)
        {
            lock (_sync)
            {
                if (_services.TryGetValue(serviceName, out var s))
                {
                    _services[serviceName] = (s.Group, state ?? s.State, startType ?? s.StartType);
                }
            }

            return HardwareResult.Ok();
        }
    }

    internal sealed class SimTaskSchedulerBackend : ITaskSchedulerBackend
    {
        private LogonTaskAction? _registered;

        public HardwareResult<bool> TaskExists(string taskPath) => HardwareResult<bool>.Ok(_registered is not null);

        public HardwareResult<LogonTaskAction?> GetTaskAction(string taskPath) => HardwareResult<LogonTaskAction?>.Ok(_registered);

        public HardwareResult RegisterLogonTask(LogonTaskDefinition definition)
        {
            _registered = new LogonTaskAction(definition.ExecutablePath, definition.Arguments);
            return HardwareResult.Ok();
        }

        public HardwareResult DeleteTask(string taskPath)
        {
            _registered = null;
            return HardwareResult.Ok();
        }
    }
}
