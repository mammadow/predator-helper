using System.Diagnostics;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.Services;

public sealed record LiveHardwareSnapshot(
    ThermalSnapshot? Thermal,
    CpuTelemetry? Cpu,
    GpuTelemetry? Gpu,
    BatteryTelemetry? Battery,
    IReadOnlyList<NvmeSmartSummary> NvmeDrives,
    double WorkingSetMb,
    bool EcAvailable,
    DateTimeOffset Timestamp,
    bool GpuAsleep = false);

/// <summary>
/// Readings a window needs beyond the always-on background set (mode, fans' safety, tray tooltip).
/// Windows hold a lease from <see cref="AppRuntimeHost.RequestTelemetryDetail"/> while they show them.
/// </summary>
[Flags]
public enum TelemetryDetail
{
    None = 0,

    /// <summary>BIOS temperatures and fan speeds on every tick instead of every 10 s.</summary>
    Thermals = 1,

    /// <summary>
    /// CPU load and clock, the NVIDIA GPU (only while it's already awake), battery capacity and rates, app memory.
    /// Includes <see cref="Thermals"/>.
    /// </summary>
    LiveSensors = 2 | Thermals,

    /// <summary>SSD health, read in full every 30 s, with the temperatures refreshed every 4 s in between.</summary>
    StorageHealth = 4,
}

public sealed class AppRuntimeHost : IDisposable
{
    private readonly AppConfigStore _configStore;
    private readonly IAcerGamingWmi _gamingWmi;
    private readonly IAcerBatteryWmi _batteryWmi;
    private readonly IIt5570EcClient _ecClient;
    private readonly INvApiController _nvApi;
    private readonly IDisplayController _display;
    private readonly IPowerPlanWatcher _powerWatcher;
    private readonly ISessionDisplayWatcher _sessionWatcher;
    private readonly IRawInputHotkeyListener _rawInputListener;
    private readonly IWindowsKeyFilter _windowsKeyFilter;
    private readonly IProcessSnapshotProvider _processProvider;
    private readonly Func<HardwareResult<BatteryTelemetry>> _readBatteryTelemetry;
    private readonly Func<CpuTelemetry> _readCpuTelemetry;
    private readonly Func<IReadOnlyList<NvmeSmartSummary>> _readNvmeSmart;
    private readonly Func<IReadOnlyList<NvmeSmartSummary>, IReadOnlyList<NvmeSmartSummary>> _refreshNvmeTemperatures;
    private readonly Func<HardwareResult<BatteryTelemetry>>? _readBatteryBasic;
    private readonly IGpuPowerStateReader _gpuPowerState;
    private readonly IAcerFirmwareSettings _firmwareSettings;
    private readonly ISystemRestarter _restarter;
    private readonly IModeKeySource? _modeKeySource;
    private readonly IAudioPresetController _audioPresets;
    private readonly Func<int, bool> _isKeyDown;
    private readonly Func<bool> _acerOpensOverlay;
    private readonly IFrameRateSource _frameRate;
    private readonly Func<bool> _isAcerModeKeyHandlerRunning;
    private readonly bool _ownsTelemetryResources;
    private readonly CpuTelemetryReader? _ownedCpuReader;
    private readonly BatterySmartMonitor? _ownedBatteryMonitor;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _configGate = new(1, 1);

    private AppConfig _currentConfig;
    private LiveHardwareSnapshot _currentTelemetry;
    private FirmwareSettingsSnapshot _firmwareSnapshot = FirmwareSettingsSnapshot.Unavailable();
    private HardwareResult<GpuOperatingMode> _activeGpuMode = HardwareResult<GpuOperatingMode>.Fail(HardwareStatus.Unavailable);
    private GpuOperatingMode? _requestedGpuMode;
    private ITimer? _pollTimer;
    private bool _calibrationStartedByApp;
    private int _pollInProgress;
    private int _disposed;

    // Telemetry leases held by open windows, and when the slower readings are next due (Environment.TickCount64).
    private int _thermalDemand;
    private int _liveSensorDemand;
    private int _storageDemand;
    private int _gpuModeRefreshDue = 1;
    private long _nextThermalReadTick;
    private long _nextStorageReadTick;
    private long _nextStorageTemperatureTick;
    private BatteryTelemetry? _lastFullBattery;

    /// <summary>The telemetry tick's clock in milliseconds; tests move it on instead of waiting.</summary>
    internal Func<long> TickClock { get; set; } = static () => Environment.TickCount64;

    private static readonly TimeSpan BackgroundPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SharedThermalMaxAge = TimeSpan.FromMilliseconds(2500);
    private const int IdleThermalIntervalMs = 10_000;
    private const int StorageHealthIntervalMs = 30_000;

    // Every other 2 s tick. SSD temperatures move several degrees within seconds of disk activity, and a health log
    // read is one request to the drive; reading much more often could keep the drive out of its low-power states.
    private const int StorageTemperatureIntervalMs = 3_500;

    /// <param name="laptopModel">
    /// Model read by the startup hardware check (<c>Win32_ComputerSystem.Model</c>). Picks the measured keyboard
    /// color profile; null or another model sends colors unchanged.
    /// </param>
    public AppRuntimeHost(string? laptopModel = null)
        : this(CreateLiveRuntimeParts(), KeyboardColorProfile.ForModel(laptopModel))
    {
    }

    private AppRuntimeHost((
        AppConfigStore ConfigStore,
        IAcerGamingWmi GamingWmi,
        IAcerFirmwareSettings FirmwareSettings,
        IAcerBatteryWmi BatteryWmi,
        IIt5570EcClient EcClient,
        INvApiController NvApi,
        IDisplayController Display,
        IPowerPlanWatcher PowerWatcher,
        ISessionDisplayWatcher SessionWatcher,
        IRawInputHotkeyListener RawInput,
        IWindowsKeyFilter WinKey,
        IProcessSnapshotProvider ProcessProvider,
        IServiceControlBackend ServiceBackend,
        ITaskSchedulerBackend SchedulerBackend,
        CpuTelemetryReader CpuReader,
        BatterySmartMonitor BatteryMonitor,
        IModeKeySource ModeKey) live,
        KeyboardColorProfile? keyboardColorProfile)
        : this(
            live.ConfigStore,
            live.GamingWmi,
            live.BatteryWmi,
            live.EcClient,
            live.NvApi,
            live.Display,
            live.PowerWatcher,
            live.SessionWatcher,
            live.RawInput,
            live.WinKey,
            live.ProcessProvider,
            live.ServiceBackend,
            live.SchedulerBackend,
            live.BatteryMonitor.ReadBatteryTelemetry,
            live.CpuReader.Read,
            () =>
            {
                HardwareResult<IReadOnlyList<NvmeSmartSummary>> res = live.BatteryMonitor.ReadNvmeHealth();
                return res.IsOk && res.Value is not null ? res.Value : [];
            },
            ownsTelemetryResources: true,
            ownedCpuReader: live.CpuReader,
            ownedBatteryMonitor: live.BatteryMonitor,
            readBatteryBasic: live.BatteryMonitor.ReadBatteryBasic,
            gpuPowerState: new PnpGpuPowerStateReader(),
            firmwareSettings: live.FirmwareSettings,
            restarter: new WindowsSystemRestarter(),
            modeKeySource: live.ModeKey,
            audioPresets: new DtsAudioPresetController(),
            quickCleanup: QuickCleanup.CreateForCurrentUser(live.ProcessProvider),
            isKeyDown: OverlayHotkey.IsKeyDownNow,
            frameRate: new EtwFrameRateMonitor(),
            firmwareInfo: WmiFirmwareInfoReader.Instance,
            keyboardColorProfile: keyboardColorProfile,
            refreshNvmeTemperatures: BatterySmartMonitor.RefreshNvmeTemperatures)
    {
    }

    internal AppRuntimeHost(
        AppConfigStore configStore,
        IAcerGamingWmi gamingWmi,
        IAcerBatteryWmi batteryWmi,
        IIt5570EcClient ecClient,
        INvApiController nvApi,
        IDisplayController display,
        IPowerPlanWatcher powerWatcher,
        ISessionDisplayWatcher sessionWatcher,
        IRawInputHotkeyListener rawInputListener,
        IWindowsKeyFilter windowsKeyFilter,
        IProcessSnapshotProvider processProvider,
        IServiceControlBackend serviceBackend,
        ITaskSchedulerBackend taskSchedulerBackend,
        Func<HardwareResult<BatteryTelemetry>>? readBatteryTelemetry = null,
        Func<CpuTelemetry>? readCpuTelemetry = null,
        Func<IReadOnlyList<NvmeSmartSummary>>? readNvmeSmart = null,
        bool ownsTelemetryResources = false,
        CpuTelemetryReader? ownedCpuReader = null,
        BatterySmartMonitor? ownedBatteryMonitor = null,
        IAudioSpectrumProvider? audioProvider = null,
        ITypingActivitySource? typingSource = null,
        IScreenAmbientSampler? screenSampler = null,
        Func<HardwareResult<BatteryTelemetry>>? readBatteryBasic = null,
        IGpuPowerStateReader? gpuPowerState = null,
        IAcerFirmwareSettings? firmwareSettings = null,
        ISystemRestarter? restarter = null,
        IModeKeySource? modeKeySource = null,
        Func<bool>? isAcerModeKeyHandlerRunning = null,
        IAudioPresetController? audioPresets = null,
        QuickCleanup? quickCleanup = null,
        Func<int, bool>? isKeyDown = null,
        Func<bool>? acerOpensOverlay = null,
        IFrameRateSource? frameRate = null,
        IFirmwareInfoReader? firmwareInfo = null,
        KeyboardColorProfile? keyboardColorProfile = null,
        Func<IReadOnlyList<NvmeSmartSummary>, IReadOnlyList<NvmeSmartSummary>>? refreshNvmeTemperatures = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _gamingWmi = gamingWmi ?? throw new ArgumentNullException(nameof(gamingWmi));
        _batteryWmi = batteryWmi ?? throw new ArgumentNullException(nameof(batteryWmi));
        _ecClient = ecClient ?? throw new ArgumentNullException(nameof(ecClient));
        _nvApi = nvApi ?? throw new ArgumentNullException(nameof(nvApi));
        _display = display ?? throw new ArgumentNullException(nameof(display));
        _powerWatcher = powerWatcher ?? throw new ArgumentNullException(nameof(powerWatcher));
        _sessionWatcher = sessionWatcher ?? throw new ArgumentNullException(nameof(sessionWatcher));
        _rawInputListener = rawInputListener ?? throw new ArgumentNullException(nameof(rawInputListener));
        _windowsKeyFilter = windowsKeyFilter ?? throw new ArgumentNullException(nameof(windowsKeyFilter));
        _processProvider = processProvider ?? throw new ArgumentNullException(nameof(processProvider));

        _ownsTelemetryResources = ownsTelemetryResources;
        _ownedCpuReader = ownedCpuReader;
        _ownedBatteryMonitor = ownedBatteryMonitor;
        _readBatteryTelemetry = readBatteryTelemetry ?? (() => HardwareResult<BatteryTelemetry>.Fail(HardwareStatus.Unavailable));
        _readCpuTelemetry = readCpuTelemetry ?? (() => new CpuTelemetry(null, null));
        _readNvmeSmart = readNvmeSmart ?? (() => []);
        _refreshNvmeTemperatures = refreshNvmeTemperatures ?? (drives => drives);
        _readBatteryBasic = readBatteryBasic;
        _gpuPowerState = gpuPowerState ?? UnknownGpuPowerStateReader.Instance;
        _firmwareSettings = firmwareSettings ?? UnavailableFirmwareSettings.Instance;

        // Never restart the machine unless the live runtime asked for the real restarter.
        _restarter = restarter ?? new NoOpSystemRestarter();
        _modeKeySource = modeKeySource;
        _audioPresets = audioPresets ?? UnavailableAudioPresetController.Instance;

        // Only the live runtime cleans the real user's folders.
        QuickCleanup = quickCleanup ?? QuickCleanup.CreateEmpty(processProvider);

        // Without a key reader no modifier counts as held, so the Predator key keeps opening the popup.
        _isKeyDown = isKeyDown ?? (static _ => false);
        _acerOpensOverlay = acerOpensOverlay ??
            (modeKeySource is null ? static () => false : AcerOverlay.OpensOnHotkey);
        _frameRate = frameRate ?? new NoFrameRateSource();
        FirmwareInfo = firmwareInfo ?? UnavailableFirmwareInfoReader.Instance;
        // Only a host that listens to the real key looks at the real Acer processes (not tests or --simulate).
        _isAcerModeKeyHandlerRunning = isAcerModeKeyHandlerRunning ??
            (modeKeySource is null ? static () => false : AcerModeKeyHandler.IsRunning);

        _currentConfig = AppConfig.CreateDefault();
        _currentTelemetry = new LiveHardwareSnapshot(null, null, null, null, [], 0, false, DateTimeOffset.UtcNow);

        FanCurveEngine = new FanCurveEngine(gamingWmi);
        // One gate for the two kinds of lighting write: the Mode LED's go straight to the EC, the keyboard's over WMI.
        var lightingGate = new LightingBusGate();
        ModeLedDaemon = new ModeLedDaemon(ecClient, lightingGate: lightingGate);
        BatteryCalibration = new BatteryCalibrationController(batteryWmi, _readBatteryTelemetry);
        ServiceManager = new AcerServiceManager(serviceBackend);
        TaskScheduler = new TaskSchedulerHelper(taskSchedulerBackend);

        RgbAnimationEngine = new RgbAnimationEngine(
            gamingWmi,
            modeLedDaemon: ModeLedDaemon,
            modeKeySource: modeKeySource,
            sessionDisplayWatcher: sessionWatcher,
            audioProvider: audioProvider,
            typingSource: typingSource,
            screenSampler: screenSampler,
            colorProfile: keyboardColorProfile,
            lightingGate: lightingGate);

        var calibrationGuardedBattery = new CalibrationGuardedBatteryWmi(_batteryWmi, () =>
            BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware);

        ScenarioEngine = new ScenarioEngine(
            gamingWmi,
            nvApi,
            display,
            FanCurveEngine,
            ModeLedDaemon,
            powerWatcher,
            processProvider,
            windowsKeyFilter,
            calibrationGuardedBattery,
            RgbAnimationEngine,
            _audioPresets);

        _rawInputListener.InputReceived += OnRawInputReceived;
        ModeLedDaemon.ExternalModeObserved += OnExternalEcModeObserved;
        if (_modeKeySource is not null)
        {
            _modeKeySource.ModeKeyPressed += OnModeKeyPressed;
        }
    }

    public AppConfigStore ConfigStore => _configStore;
    public AppConfig CurrentConfig { get { lock (_sync) return _currentConfig; } }
    public LiveHardwareSnapshot CurrentTelemetry { get { lock (_sync) return _currentTelemetry; } }

    /// <summary>The PredatorSense-style switches as the firmware last reported them.</summary>
    public FirmwareSettingsSnapshot CurrentFirmwareSettings { get { lock (_sync) return _firmwareSnapshot; } }

    /// <summary>The GPU mode Windows is running with (read at startup; changes only across a restart).</summary>
    public HardwareResult<GpuOperatingMode> ActiveGpuMode { get { lock (_sync) return _activeGpuMode; } }

    /// <summary>The GPU mode the BIOS will switch to at the next restart, or null when nothing is pending.</summary>
    public GpuOperatingMode? PendingGpuMode
    {
        get
        {
            lock (_sync)
            {
                GpuOperatingMode? next = _requestedGpuMode ??
                    (_firmwareSnapshot.GpuMode.IsOk ? _firmwareSnapshot.GpuMode.Value : null);
                return next is { } mode && _activeGpuMode.IsOk && mode != _activeGpuMode.Value ? mode : null;
            }
        }
    }

    public IAcerGamingWmi GamingWmi => _gamingWmi;
    public IAcerFirmwareSettings FirmwareSettings => _firmwareSettings;
    public IAcerBatteryWmi BatteryWmi => _batteryWmi;
    public IIt5570EcClient EcClient => _ecClient;
    public INvApiController NvApiController => _nvApi;
    public IDisplayController DisplayController => _display;
    public IPowerPlanWatcher PowerWatcher => _powerWatcher;
    public ISessionDisplayWatcher SessionDisplayWatcher => _sessionWatcher;
    public IProcessSnapshotProvider ProcessProvider => _processProvider;
    public IWindowsKeyFilter WindowsKeyFilter => _windowsKeyFilter;

    /// <summary>DTS:X Ultra sound modes (PredatorSense's TrueHarmony presets).</summary>
    public IAudioPresetController AudioPresets => _audioPresets;

    /// <summary>PredatorSense's Quick Cleanup: temporary files, browser caches and the Recycle Bin.</summary>
    public QuickCleanup QuickCleanup { get; }

    /// <summary>The laptop model and BIOS version, for the Live Update card. Read only when that card opens.</summary>
    public IFirmwareInfoReader FirmwareInfo { get; }

    /// <summary>Counts games' frames for the in-game overlay; runs only while the overlay shows them.</summary>
    public IFrameRateSource FrameRate => _frameRate;

    /// <summary>
    /// True when Ctrl + Predator key already opens PredatorSense's own overlay (Acer's service is running and
    /// PredatorSense is installed). PredatorHelper's overlay then stays closed on that key so two don't open.
    /// </summary>
    public bool AcerOpensOverlay
    {
        get
        {
            try
            {
                return _acerOpensOverlay();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[AppRuntimeHost] Couldn't check for PredatorSense's overlay: {ex.Message}");
                return false;
            }
        }
    }
    public FanCurveEngine FanCurveEngine { get; }
    public ModeLedDaemon ModeLedDaemon { get; }
    public RgbAnimationEngine RgbAnimationEngine { get; }
    public ScenarioEngine ScenarioEngine { get; }
    public BatteryCalibrationController BatteryCalibration { get; }
    public AcerServiceManager ServiceManager { get; }
    public TaskSchedulerHelper TaskScheduler { get; }

    /// <summary>True when running with in-memory simulated hardware (<c>--simulate</c>).</summary>
    public bool IsSimulated { get; private init; }

    /// <summary>Where Acer service startup types are backed up before the kill-switch runs.</summary>
    public string ServiceBackupJsonPath { get; private init; } = AcerServiceManager.DefaultBackupJsonPath;

    /// <summary>Where the inpoutx64.sys EC driver backup lives.</summary>
    public string InpoutBackupPath { get; private init; } = AcerServiceManager.DefaultInpoutBackupPath;

    /// <summary>
    /// Builds a runtime backed entirely by <see cref="Simulation.SimulatedHardware"/> with config and
    /// backups redirected into <paramref name="sandboxDirectory"/>. Never touches real hardware or services.
    /// </summary>
    public static AppRuntimeHost CreateSimulated(string sandboxDirectory)
    {
        var sim = new Simulation.SimulatedHardware(sandboxDirectory);
        return new AppRuntimeHost(
            new AppConfigStore(sim.ConfigPath),
            sim.GamingWmi,
            sim.BatteryWmi,
            sim.EcClient,
            sim.NvApi,
            sim.Display,
            sim.PowerWatcher,
            sim.SessionWatcher,
            sim.RawInput,
            sim.WinKey,
            sim.ProcessProvider,
            sim.ServiceBackend,
            sim.TaskSchedulerBackend,
            sim.ReadBatteryTelemetry,
            sim.ReadCpuTelemetry,
            sim.ReadNvmeSmart,
            firmwareSettings: sim.FirmwareSettings,
            restarter: sim.Restarter,
            audioPresets: sim.AudioPresets,
            quickCleanup: sim.CreateQuickCleanup(),
            isKeyDown: OverlayHotkey.IsKeyDownNow,
            frameRate: sim.FrameRate,
            firmwareInfo: sim.FirmwareInfo,
            keyboardColorProfile: KeyboardColorProfile.ForModel(sim.FirmwareInfo.Read().Value?.Model),
            refreshNvmeTemperatures: _ => sim.ReadNvmeSmart())
        {
            IsSimulated = true,
            ServiceBackupJsonPath = sim.ServiceBackupJsonPath,
            InpoutBackupPath = sim.InpoutBackupPath,
        };
    }

    public event Action<LiveHardwareSnapshot>? TelemetryUpdated;
    public event Action<AppConfig>? ConfigChanged;
    public event Action<FirmwareSettingsSnapshot>? FirmwareSettingsChanged;
    public event Action? PopupToggleRequested;

    /// <summary>Ctrl + Predator key: show or hide the in-game overlay.</summary>
    public event Action? OverlayToggleRequested;

    public async Task<HardwareResult> InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        ConfigLoadResult loaded = _configStore.Load();
        lock (_sync)
        {
            _currentConfig = loaded.Config;
        }

        _ = _ecClient.Initialize();

        if (_powerWatcher is WindowsPowerPlanWatcher winPower)
        {
            _ = winPower.Start();
        }

        if (_sessionWatcher is WindowsSessionDisplayWatcher winSession)
        {
            _ = winSession.Start();
        }

        _ = _rawInputListener.Start();

        // Review Focus #2: query calibration status BEFORE applying startup config so we never clobber an active cycle.
        _ = BatteryCalibration.PollStatus();

        HardwareResult applyRes = await ScenarioEngine.ApplyConfigAsync(loaded.Config, ct).ConfigureAwait(false);
        FanCurveEngine.StartBackgroundLoop();
        ModeLedDaemon.StartBackgroundLoop();
        StartModeKeySource();

        // Read the firmware switches, never write them: the config defaults would overwrite the user's choices.
        _ = RefreshFirmwareSettings();
        RefreshTelemetryOnce();
        StartBackgroundPollTimer();

        return applyRes;
    }

    public async Task<HardwareResult> SaveAndApplyConfigAsync(AppConfig updated, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _configGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return await SaveAndApplyLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _configGate.Release();
        }
    }

    public async Task<HardwareResult> UpdateAndApplyConfigAsync(
        Func<AppConfig, AppConfig> transform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transform);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _configGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            AppConfig current;
            lock (_sync)
            {
                current = _currentConfig;
            }

            AppConfig updated = transform(current);
            return await SaveAndApplyLockedAsync(updated, ct).ConfigureAwait(false);
        }
        finally
        {
            _configGate.Release();
        }
    }

    public HardwareResult StartBatteryCalibration()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        HardwareResult res = BatteryCalibration.StartCalibration();
        if (res.IsOk)
        {
            Volatile.Write(ref _calibrationStartedByApp, true);
        }

        return res;
    }

    public HardwareResult CancelBatteryCalibration()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        HardwareResult res = BatteryCalibration.CancelCalibration();
        if (BatteryCalibration.CurrentStatus.Phase != BatteryCalibrationPhase.ActiveInFirmware)
        {
            Volatile.Write(ref _calibrationStartedByApp, false);
        }

        return res;
    }

    public HardwareResult<BatteryCalibrationStatus> PollBatteryCalibration()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        HardwareResult<BatteryCalibrationStatus> res = BatteryCalibration.PollStatus();
        if (res.IsOk && res.Value is not null && res.Value.Phase != BatteryCalibrationPhase.ActiveInFirmware)
        {
            Volatile.Write(ref _calibrationStartedByApp, false);
        }

        return res;
    }

    private async Task<HardwareResult> SaveAndApplyLockedAsync(AppConfig updated, CancellationToken ct)
    {
        HardwareResult saveRes = _configStore.Save(updated);
        if (!saveRes.IsOk)
        {
            return saveRes;
        }

        AppConfig previous;
        lock (_sync)
        {
            previous = _currentConfig;
            _currentConfig = updated;
        }

        ConfigChanged?.Invoke(updated);

        // A lighting or Mode LED change (RGB Studio, the quick panel's colours and brightness) leaves the thermal mode
        // alone: setting it again would flash the Mode button and the keyboard and hold software effects for 2 s.
        return AppConfigChanges.OnlyLightingChanged(previous, updated)
            ? await ScenarioEngine.ApplyLightingAsync(updated, ct).ConfigureAwait(false)
            : await ScenarioEngine.ApplyConfigAsync(updated, ct).ConfigureAwait(false);
    }

    /// <summary>Re-reads every firmware switch and raises <see cref="FirmwareSettingsChanged"/>.</summary>
    public FirmwareSettingsSnapshot RefreshFirmwareSettings()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        FirmwareSettingsSnapshot snapshot;
        try
        {
            snapshot = _firmwareSettings.ReadAll();
        }
        catch (Exception ex)
        {
            snapshot = FirmwareSettingsSnapshot.Unavailable(ex.Message);
        }

        lock (_sync)
        {
            _firmwareSnapshot = snapshot;
            if (!_activeGpuMode.IsOk && _requestedGpuMode is null && snapshot.GpuMode.IsOk)
            {
                _activeGpuMode = snapshot.GpuMode;
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            FirmwareSettingsChanged?.Invoke(snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// Writes the switches that are set in <paramref name="change"/> (null fields are left alone), then re-reads
    /// all of them. Every requested write is attempted; the first failure is returned.
    /// </summary>
    public Task<HardwareResult> ApplyFirmwareSettingsAsync(FirmwareSettingsChange change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        return Task.Run(() =>
        {
            HardwareResult first = HardwareResult.Ok();
            void Track(string name, Func<HardwareResult> write)
            {
                HardwareResult res;
                try
                {
                    res = write();
                }
                catch (Exception ex)
                {
                    res = HardwareResult.Fail(HardwareStatus.TransportError, ex.Message);
                }

                if (!res.IsOk)
                {
                    Trace.WriteLine($"[AppRuntimeHost] {name} write failed: {res.Status} {res.Message}");
                    if (first.IsOk)
                    {
                        first = HardwareResult.Fail(res.Status, $"{name}: {res.Message}", res.FirmwareCode);
                    }
                }
            }

            if (change.UsbPowerOffCharging is { } usb)
            {
                Track("Power-off USB charging", () => _firmwareSettings.SetUsbPowerOffCharging(usb));
            }

            if (change.LcdOverdrive is { } overdrive)
            {
                Track("LCD overdrive", () => _firmwareSettings.SetLcdOverdrive(overdrive));
            }

            if (change.KeyboardBacklightTimeoutSeconds is { } seconds)
            {
                Track("Keyboard backlight timeout", () => _firmwareSettings.SetKeyboardBacklightTimeout(seconds));
            }

            if (change.BootAnimationSound is { } bootSound)
            {
                Track("Boot animation and sound", () => _firmwareSettings.SetBootAnimationSound(bootSound));
            }

            if (change.GpuMode is { } gpuMode)
            {
                Track("GPU mode", () =>
                {
                    HardwareResult res = _firmwareSettings.SetGpuMode(gpuMode);
                    if (res.IsOk)
                    {
                        lock (_sync)
                        {
                            _requestedGpuMode = gpuMode;
                        }
                    }

                    return res;
                });
            }

            // Re-read even if some writes failed, so the UI shows what the firmware really kept.
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = RefreshFirmwareSettings();
            }

            return first;
        }, ct);
    }

    /// <summary>Restarts Windows (used after a GPU mode change). A no-op in tests and <c>--simulate</c>.</summary>
    public HardwareResult RestartWindows() => _restarter.RestartNow();

    private bool NeedsGpuModeRetry()
    {
        lock (_sync)
        {
            return !_activeGpuMode.IsOk && _requestedGpuMode is null;
        }
    }

    /// <summary>
    /// Takes a full reading of every sensor (used at startup so the first snapshot is complete). It still
    /// leaves a sleeping NVIDIA GPU alone.
    /// </summary>
    public LiveHardwareSnapshot RefreshTelemetryOnce() => RefreshTelemetry(readEverything: true);

    /// <summary>
    /// Asks for readings beyond the background set while a window shows them. Dispose the lease when the
    /// window hides or closes. A fresh reading is taken straight away.
    /// </summary>
    public IDisposable RequestTelemetryDetail(TelemetryDetail detail)
    {
        if ((detail & TelemetryDetail.Thermals) != 0)
        {
            Interlocked.Increment(ref _thermalDemand);
        }

        if ((detail & TelemetryDetail.LiveSensors & ~TelemetryDetail.Thermals) != 0)
        {
            Interlocked.Increment(ref _liveSensorDemand);
            Volatile.Write(ref _gpuModeRefreshDue, 1);
        }

        if ((detail & TelemetryDetail.StorageHealth) != 0)
        {
            Interlocked.Increment(ref _storageDemand);
            Volatile.Write(ref _nextStorageReadTick, 0);
        }

        // CPU, GPU, battery details and SSD health may be minutes old, so refresh them now. Temperatures are
        // at most 10 s old and catch up on the next tick.
        if ((detail & (TelemetryDetail.LiveSensors | TelemetryDetail.StorageHealth) & ~TelemetryDetail.Thermals) != 0)
        {
            lock (_sync)
            {
                if (_disposed == 0)
                {
                    _ = _pollTimer?.Change(TimeSpan.Zero, BackgroundPollInterval);
                }
            }
        }

        return new TelemetryLease(this, detail);
    }

    private void ReleaseTelemetryDetail(TelemetryDetail detail)
    {
        if ((detail & TelemetryDetail.Thermals) != 0)
        {
            Interlocked.Decrement(ref _thermalDemand);
        }

        if ((detail & TelemetryDetail.LiveSensors & ~TelemetryDetail.Thermals) != 0)
        {
            Interlocked.Decrement(ref _liveSensorDemand);
        }

        if ((detail & TelemetryDetail.StorageHealth) != 0)
        {
            Interlocked.Decrement(ref _storageDemand);
        }
    }

    private GpuPowerState ReadGpuPowerState()
    {
        try
        {
            return _gpuPowerState.Read();
        }
        catch
        {
            return GpuPowerState.Unknown;
        }
    }

    /// <summary>
    /// Full WMI battery read while a window shows battery details; otherwise only the cheap level/AC read,
    /// with capacity, wear and cycle count carried over from the last full read.
    /// </summary>
    private BatteryTelemetry? ReadBattery(bool live)
    {
        if (!live && _readBatteryBasic is not null)
        {
            HardwareResult<BatteryTelemetry> basic = _readBatteryBasic();
            if (basic.IsOk)
            {
                return MergeBasicBattery(basic.Value, _lastFullBattery);
            }
        }

        HardwareResult<BatteryTelemetry> full = _readBatteryTelemetry();
        if (!full.IsOk)
        {
            return null;
        }

        _lastFullBattery = full.Value;
        return full.Value;
    }

    internal static BatteryTelemetry MergeBasicBattery(BatteryTelemetry basic, BatteryTelemetry? lastFull)
    {
        if (lastFull is not { } full)
        {
            return basic;
        }

        // Charge and discharge rates are only kept while the charger state is unchanged.
        bool sameSource = basic.OnAcPower == full.OnAcPower;
        return basic with
        {
            DesignCapacityMwh = full.DesignCapacityMwh,
            FullChargeCapacityMwh = full.FullChargeCapacityMwh,
            WearPercent = full.WearPercent,
            CycleCount = full.CycleCount,
            ChargeRateMw = sameSource ? full.ChargeRateMw : null,
            DischargeRateMw = sameSource ? full.DischargeRateMw : null,
        };
    }

    private sealed class TelemetryLease(AppRuntimeHost host, TelemetryDetail detail) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                host.ReleaseTelemetryDetail(detail);
            }
        }
    }

    /// <summary>
    /// One telemetry tick. With no window open only cheap readings are taken: BIOS sensors every 10 s for the
    /// tray tooltip (or reused from the fan engine), and battery level and AC state without WMI. Everything else
    /// waits for a <see cref="RequestTelemetryDetail"/> lease, and the NVIDIA GPU is never read while it is asleep,
    /// because NVAPI calls wake it.
    /// </summary>
    internal LiveHardwareSnapshot RefreshTelemetry(bool readEverything)
    {
        bool live = readEverything || Volatile.Read(ref _liveSensorDemand) > 0;
        bool storage = readEverything || Volatile.Read(ref _storageDemand) > 0;
        long now = TickClock();
        LiveHardwareSnapshot previous;
        lock (_sync)
        {
            previous = _currentTelemetry;
        }

        ThermalSnapshot? thermal = previous.Thermal;
        if (FanCurveEngine.TryGetRecentThermalSnapshot(SharedThermalMaxAge, out ThermalSnapshot shared))
        {
            thermal = shared;
            _nextThermalReadTick = now + IdleThermalIntervalMs;
        }
        else if (readEverything ||
                 Volatile.Read(ref _thermalDemand) > 0 ||
                 RgbAnimationEngine.WantsLiveThermals ||
                 now >= _nextThermalReadTick)
        {
            HardwareResult<ThermalSnapshot> thermRes = _gamingWmi.ReadThermalSnapshot();
            thermal = thermRes.IsOk ? thermRes.Value : null;
            _nextThermalReadTick = now + IdleThermalIntervalMs;
        }

        CpuTelemetry? cpu = previous.Cpu;
        if (live)
        {
            cpu = null;
            try
            {
                cpu = _readCpuTelemetry();
            }
            catch
            {
                // Ignore transient PDH errors.
            }
        }

        GpuTelemetry? gpu = null;
        bool gpuAsleep = false;
        if (live && _nvApi.IsAvailable)
        {
            if (ReadGpuPowerState() == GpuPowerState.Asleep)
            {
                gpuAsleep = true;
            }
            else
            {
                HardwareResult<GpuTelemetry> gpuRes = _nvApi.ReadTelemetry();
                if (gpuRes.IsOk)
                {
                    gpu = gpuRes.Value;
                }
            }
        }

        BatteryTelemetry? battery = ReadBattery(live);

        IReadOnlyList<NvmeSmartSummary> nvme = previous.NvmeDrives;
        if (storage && now >= Volatile.Read(ref _nextStorageReadTick))
        {
            Volatile.Write(ref _nextStorageReadTick, now + StorageHealthIntervalMs);
            Volatile.Write(ref _nextStorageTemperatureTick, now + StorageTemperatureIntervalMs);
            try
            {
                nvme = _readNvmeSmart();
            }
            catch
            {
                // Ignore transient storage WMI errors.
            }
        }
        else if (storage && nvme.Count > 0 && now >= Volatile.Read(ref _nextStorageTemperatureTick))
        {
            // Between the full reads, only the drives' health logs, for fresh temperatures.
            Volatile.Write(ref _nextStorageTemperatureTick, now + StorageTemperatureIntervalMs);
            try
            {
                nvme = _refreshNvmeTemperatures(nvme);
            }
            catch
            {
                // Keep the last readings.
            }
        }

        double workingSetMb = previous.WorkingSetMb;
        if (live)
        {
            try
            {
                using Process proc = Process.GetCurrentProcess();
                workingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
            }
            catch
            {
                // Best-effort memory telemetry.
            }
        }

        RgbAnimationEngine.UpdateLiveTelemetry(thermal, battery?.Percent);

        var snapshot = new LiveHardwareSnapshot(
            thermal,
            cpu,
            gpu,
            battery,
            nvme,
            workingSetMb,
            _ecClient.IsAvailable,
            DateTimeOffset.UtcNow,
            gpuAsleep);

        lock (_sync)
        {
            _currentTelemetry = snapshot;
        }

        // The GPU mode only changes across a restart. It is read with the other firmware switches at startup;
        // retry when the quick panel opens if that failed. After a mode change the firmware may already report
        // the next boot's mode, so stop retrying then.
        if ((Interlocked.Exchange(ref _gpuModeRefreshDue, 0) == 1 || readEverything) && NeedsGpuModeRetry())
        {
            try
            {
                HardwareResult<GpuOperatingMode> gpuMode = _firmwareSettings.GetGpuMode();
                lock (_sync)
                {
                    if (!_activeGpuMode.IsOk && _requestedGpuMode is null)
                    {
                        _activeGpuMode = gpuMode;
                    }
                }
            }
            catch
            {
                // Ignore transient WMI MUX query errors.
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            TelemetryUpdated?.Invoke(snapshot);
        }

        return snapshot;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _rawInputListener.InputReceived -= OnRawInputReceived;
        ModeLedDaemon.ExternalModeObserved -= OnExternalEcModeObserved;
        if (_modeKeySource is not null)
        {
            _modeKeySource.ModeKeyPressed -= OnModeKeyPressed;
            SafeRun(() => _modeKeySource.Dispose());
        }

        ITimer? timerToDispose;
        lock (_sync)
        {
            timerToDispose = _pollTimer;
            _pollTimer = null;
        }

        timerToDispose?.Dispose();

        // Stop background engines first so no software frame or curve tick races shutdown hardware restore.
        SafeRun(() => ScenarioEngine.Dispose());
        SafeRun(() => RgbAnimationEngine.Dispose());
        SafeRun(() => _ = FanCurveEngine.EmergencyRestoreAuto());
        SafeRun(() => FanCurveEngine.Dispose());
        SafeRun(() => _ = _display.RestoreGammaRamp());
        // ModeLedDaemon.Dispose() handles single stock Mode-LED restore after halting its timer.
        SafeRun(() => ModeLedDaemon.Dispose());
        if (Volatile.Read(ref _calibrationStartedByApp) &&
            BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware)
        {
            SafeRun(() => _ = BatteryCalibration.CancelCalibration());
            Volatile.Write(ref _calibrationStartedByApp, false);
        }

        SafeRun(() => BatteryCalibration.Dispose());
        SafeRun(() => _windowsKeyFilter.Dispose());
        SafeRun(() => _rawInputListener.Dispose());
        SafeRun(() => _sessionWatcher.Dispose());
        SafeRun(() => _powerWatcher.Dispose());
        SafeRun(() => _nvApi.Dispose());
        SafeRun(() => _display.Dispose());
        SafeRun(() => _ecClient.Dispose());
        SafeRun(() => _frameRate.Dispose());
        SafeRun(() => _configGate.Dispose());

        if (_ownsTelemetryResources)
        {
            SafeRun(() => _ownedCpuReader?.Dispose());
        }
    }

    private void StartBackgroundPollTimer()
    {
        lock (_sync)
        {
            if (_disposed != 0 || _pollTimer is not null)
            {
                return;
            }

            _pollTimer = TimeProvider.System.CreateTimer(
                _ => _ = PollBackgroundAsync(),
                null,
                BackgroundPollInterval,
                BackgroundPollInterval);
        }
    }

    private async Task PollBackgroundAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.CompareExchange(ref _pollInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _ = RefreshTelemetry(readEverything: false);

            if (!_ecClient.IsAvailable)
            {
                await SyncWmiFallbackModeIfNeededAsync().ConfigureAwait(false);
            }

            if (BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware)
            {
                _ = BatteryCalibration.PollStatus();
            }

            _ = await ScenarioEngine.EvaluateRunningProcessesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AppRuntimeHost] Background poll error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollInProgress, 0);
        }
    }

    private void OnRawInputReceived(RawInputKeyEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0 || evt.Kind != RawInputEventKind.Keyboard)
        {
            return;
        }

        GlobalHardwareConfig global;
        lock (_sync)
        {
            global = _currentConfig.Global;
        }

        if (!RawInputParser.TryMatchPredatorKey(evt, global.PredatorKeyMakeCode, global.PredatorKeyFlags))
        {
            return;
        }

        if (global.OverlayHotkeyEnabled && OverlayHotkey.IsOverlayChord(_isKeyDown))
        {
            // With Ctrl held this is the overlay key, never the popup. Acer's service may open its own overlay.
            if (!AcerOpensOverlay)
            {
                OverlayToggleRequested?.Invoke();
            }

            return;
        }

        PopupToggleRequested?.Invoke();
    }

    /// <summary>
    /// True when Acer's own software is running and switches the mode on a Mode key press itself (following
    /// PredatorSense's setting). PredatorHelper then leaves the key to it and only follows the change.
    /// </summary>
    public bool AcerHandlesModeKey
    {
        get
        {
            try
            {
                return _isAcerModeKeyHandlerRunning();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[AppRuntimeHost] Couldn't check for Acer's Mode key handler: {ex.Message}");
                return false;
            }
        }
    }

    private void StartModeKeySource()
    {
        if (_modeKeySource is null)
        {
            return;
        }

        try
        {
            HardwareResult res = _modeKeySource.Start();
            if (!res.IsOk)
            {
                Trace.WriteLine($"[AppRuntimeHost] Mode key events unavailable: {res.Message}");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.WriteLine($"[AppRuntimeHost] Mode key events unavailable: {ex.Message}");
        }
    }

    private void OnModeKeyPressed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Drop a Mode LED colour still waiting for an earlier flash before the flash the press leads to.
        SafeRun(ModeLedDaemon.OnModeKeyPressed);
        _ = HandleModeKeyPressAsync();
    }

    /// <summary>
    /// Acts on a Mode key press as the Global preferences say, unless Acer's software handles the key: it switches the
    /// mode itself, and the EC poll then follows that change, so acting too would move two steps. Returns true when
    /// PredatorHelper switched the mode.
    /// </summary>
    internal async Task<bool> HandleModeKeyPressAsync()
    {
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || AcerHandlesModeKey)
            {
                return false;
            }

            HardwareResult res = await ScenarioEngine.HandleModeKeyPressAsync().ConfigureAwait(false);
            if (!res.IsOk)
            {
                Trace.WriteLine($"[AppRuntimeHost] Mode key: {res.Message}");
            }

            return res.IsOk;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AppRuntimeHost] Mode key error: {ex.Message}");
            return false;
        }
    }

    internal async Task SyncWmiFallbackModeIfNeededAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = await ScenarioEngine.SyncExternalWmiModeIfChangedAsync(ct).ConfigureAwait(false);
    }

    private void OnExternalEcModeObserved(ThermalMode mode)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = SyncExternalModeSafeAsync(mode);
    }

    private async Task SyncExternalModeSafeAsync(ThermalMode mode)
    {
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = await ScenarioEngine.SyncExternalThermalModeAsync(mode).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AppRuntimeHost] External mode sync error: {ex.Message}");
        }
    }

    private static void SafeRun(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[AppRuntimeHost] Shutdown cleanup warning: {ex.Message}");
        }
    }

    private static (
        AppConfigStore ConfigStore,
        IAcerGamingWmi GamingWmi,
        IAcerFirmwareSettings FirmwareSettings,
        IAcerBatteryWmi BatteryWmi,
        IIt5570EcClient EcClient,
        INvApiController NvApi,
        IDisplayController Display,
        IPowerPlanWatcher PowerWatcher,
        ISessionDisplayWatcher SessionWatcher,
        IRawInputHotkeyListener RawInput,
        IWindowsKeyFilter WinKey,
        IProcessSnapshotProvider ProcessProvider,
        IServiceControlBackend ServiceBackend,
        ITaskSchedulerBackend SchedulerBackend,
        CpuTelemetryReader CpuReader,
        BatterySmartMonitor BatteryMonitor,
        IModeKeySource ModeKey) CreateLiveRuntimeParts()
    {
        var wmiTransport = new SystemManagementWmiTransport();
        var gamingWmi = new AcerGamingWmi(wmiTransport);
        return (
            new AppConfigStore(),
            gamingWmi,
            new AcerFirmwareSettings(wmiTransport, gamingWmi),
            new AcerBatteryWmi(wmiTransport),
            new It5570EcClient(new InpoutPortIo()),
            new NvApiController(),
            new DisplayController(),
            new WindowsPowerPlanWatcher(),
            new WindowsSessionDisplayWatcher(),
            new RawInputHotkeyListener(),
            new WindowsKeyFilter(),
            new WindowsProcessSnapshotProvider(),
            new WindowsServiceControlBackend(),
            new ComTaskSchedulerBackend(),
            new CpuTelemetryReader(),
            new BatterySmartMonitor(),
            new AcerModeKeyWatcher(wmiTransport));
    }

    private sealed class CalibrationGuardedBatteryWmi : IAcerBatteryWmi
    {
        private readonly IAcerBatteryWmi _inner;
        private readonly Func<bool> _isCalibrationActive;

        public CalibrationGuardedBatteryWmi(IAcerBatteryWmi inner, Func<bool> isCalibrationActive)
        {
            _inner = inner;
            _isCalibrationActive = isCalibrationActive;
        }

        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) =>
            _inner.GetBatteryHealthStatus(batteryNo);

        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1) =>
            _isCalibrationActive()
                ? HardwareResult.Ok()
                : _inner.SetChargeLimit(enabled, batteryNo);

        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1) =>
            _inner.SetCalibrationMode(enabled, batteryNo);

        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) =>
            _inner.GetBatteryFunctionDataRaw(functionMask);
    }
}
