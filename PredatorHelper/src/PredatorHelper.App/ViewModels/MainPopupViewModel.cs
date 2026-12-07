using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

public sealed record ScenarioOption(string Id, string Name);

public sealed record RefreshRateOption(int? Hz, string Label);

public sealed class MainPopupViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly Func<string?> _executablePathProvider;
    private readonly string _inpoutBackupPath;
    private readonly Action _openFansGpu;
    private readonly Action _openRgbStudio;
    private readonly Action _openScenarios;
    private readonly Action _openMonitoring;
    private readonly Action _openAcerServices;

    private bool _isSyncing;
    private bool _disposed;
    private KeyboardLightingConfig? _lastEnabledLighting;

    private string _activeScenarioId = "default";
    private string _activeScenarioName = "Default";
    private bool _isAutoMatchedScenario;
    private ScenarioOption? _selectedBaseScenario;
    private bool _isOnAcPower = true;
    private ThermalMode _selectedMode = ThermalMode.Balanced;
    private FanMode _selectedFanMode = FanMode.Auto;
    private int? _selectedRefreshHz;
    private BlueLightLevel _selectedBlueLight = BlueLightLevel.Off;
    private bool _batteryChargeLimit80;
    private bool _isBatteryCalibrationActive;
    private bool _keyboardLightingEnabled = true;
    private bool _autoStartEnabled;
    private bool _hasConflictingAcerServices;
    private bool _showInpoutRecoveryNotice;
    private string _cpuSummaryText = "CPU -- °C · -- MHz";
    private string _gpuSummaryText = "GPU -- °C · -- MHz";
    private string _fanRpmSummaryText = "Fans -- / -- RPM";
    private string _powerBatteryText = "Battery --%";
    private string _statusMessage = string.Empty;

    public MainPopupViewModel(
        AppRuntimeHost host,
        Action? openFansGpu = null,
        Action? openRgbStudio = null,
        Action? openScenarios = null,
        Action? openMonitoring = null,
        Action? openAcerServices = null,
        Func<string?>? executablePathProvider = null,
        string? inpoutBackupPath = null,
        Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        _openFansGpu = openFansGpu ?? (() => { });
        _openRgbStudio = openRgbStudio ?? (() => { });
        _openScenarios = openScenarios ?? (() => { });
        _openMonitoring = openMonitoring ?? (() => { });
        _openAcerServices = openAcerServices ?? (() => { });
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
        _inpoutBackupPath = inpoutBackupPath ?? AcerServiceManager.DefaultInpoutBackupPath;

        BlueLightLevels = [BlueLightLevel.Off, BlueLightLevel.Low, BlueLightLevel.Medium, BlueLightLevel.High];

        SelectModeCommand = new RelayCommand(p =>
        {
            if (TryParseThermalMode(p, out ThermalMode mode))
            {
                _ = SetThermalModeAsync(mode);
            }
        });

        SelectFanModeCommand = new RelayCommand(p =>
        {
            if (TryParseFanMode(p, out FanMode fanMode))
            {
                _ = SetFanModeAsync(fanMode);
            }
        });

        OpenFansGpuCommand = new RelayCommand(() => _openFansGpu());
        OpenRgbStudioCommand = new RelayCommand(() => _openRgbStudio());
        OpenScenariosCommand = new RelayCommand(() => _openScenarios());
        OpenMonitoringCommand = new RelayCommand(() => _openMonitoring());
        OpenAcerServicesCommand = new RelayCommand(() => _openAcerServices());

        _host.ConfigChanged += OnHostConfigChanged;
        _host.TelemetryUpdated += OnHostTelemetryUpdated;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;

        SyncFromRuntime();
    }

    public ObservableCollection<ScenarioOption> Scenarios { get; } = [];
    public ObservableCollection<RefreshRateOption> RefreshRateOptions { get; } = [];
    public IReadOnlyList<BlueLightLevel> BlueLightLevels { get; }

    public RelayCommand SelectModeCommand { get; }
    public RelayCommand SelectFanModeCommand { get; }
    public RelayCommand OpenFansGpuCommand { get; }
    public RelayCommand OpenRgbStudioCommand { get; }
    public RelayCommand OpenScenariosCommand { get; }
    public RelayCommand OpenMonitoringCommand { get; }
    public RelayCommand OpenAcerServicesCommand { get; }

    public string ActiveScenarioId
    {
        get => _activeScenarioId;
        private set => SetProperty(ref _activeScenarioId, value);
    }

    public string ActiveScenarioName
    {
        get => _activeScenarioName;
        private set => SetProperty(ref _activeScenarioName, value);
    }

    public bool IsAutoMatchedScenario
    {
        get => _isAutoMatchedScenario;
        private set => SetProperty(ref _isAutoMatchedScenario, value);
    }

    public ScenarioOption? SelectedBaseScenario
    {
        get => _selectedBaseScenario;
        set
        {
            if (SetProperty(ref _selectedBaseScenario, value) && !_isSyncing && value is not null)
            {
                _ = SelectBaseScenarioAsync(value.Id);
            }
        }
    }

    public bool IsOnAcPower
    {
        get => _isOnAcPower;
        private set
        {
            if (SetProperty(ref _isOnAcPower, value))
            {
                OnPropertyChanged(nameof(IsTurboAllowed));
                OnPropertyChanged(nameof(PowerBadgeText));
            }
        }
    }

    public bool IsTurboAllowed => _isOnAcPower;
    public string PowerBadgeText => _isOnAcPower ? "AC Power" : "Battery (Turbo disabled)";

    public ThermalMode SelectedMode
    {
        get => _selectedMode;
        private set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
                OnPropertyChanged(nameof(IsTurboMode));
            }
        }
    }

    public bool IsQuietMode => _selectedMode == ThermalMode.Quiet;
    public bool IsBalancedMode => _selectedMode == ThermalMode.Balanced;
    public bool IsPerformanceMode => _selectedMode == ThermalMode.Performance;
    public bool IsTurboMode => _selectedMode == ThermalMode.Turbo;

    public FanMode SelectedFanMode
    {
        get => _selectedFanMode;
        private set
        {
            if (SetProperty(ref _selectedFanMode, value))
            {
                OnPropertyChanged(nameof(IsAutoFanMode));
                OnPropertyChanged(nameof(IsMaxFanMode));
                OnPropertyChanged(nameof(IsCustomFanMode));
            }
        }
    }

    public bool IsAutoFanMode => _selectedFanMode == FanMode.Auto;
    public bool IsMaxFanMode => _selectedFanMode == FanMode.Max;
    public bool IsCustomFanMode => _selectedFanMode == FanMode.Custom;

    public int? SelectedRefreshHz
    {
        get => _selectedRefreshHz;
        set
        {
            if (SetProperty(ref _selectedRefreshHz, value))
            {
                OnPropertyChanged(nameof(SelectedRefreshOption));
                if (!_isSyncing)
                {
                    _ = SetRefreshRateAsync(value);
                }
            }
        }
    }

    public RefreshRateOption? SelectedRefreshOption
    {
        get => RefreshRateOptions.FirstOrDefault(o => o.Hz == _selectedRefreshHz) ?? RefreshRateOptions.FirstOrDefault();
        set
        {
            int? hz = value?.Hz;
            if (_selectedRefreshHz != hz)
            {
                SelectedRefreshHz = hz;
            }
        }
    }

    public BlueLightLevel SelectedBlueLight
    {
        get => _selectedBlueLight;
        set
        {
            if (SetProperty(ref _selectedBlueLight, value) && !_isSyncing)
            {
                _ = SetBlueLightLevelAsync(value);
            }
        }
    }

    public bool BatteryChargeLimit80
    {
        get => _batteryChargeLimit80;
        set
        {
            if (SetProperty(ref _batteryChargeLimit80, value) && !_isSyncing)
            {
                _ = SetBatteryChargeLimitAsync(value);
            }
        }
    }

    public bool IsBatteryCalibrationActive
    {
        get => _isBatteryCalibrationActive;
        private set
        {
            if (SetProperty(ref _isBatteryCalibrationActive, value))
            {
                OnPropertyChanged(nameof(CanToggleChargeLimit));
            }
        }
    }

    public bool CanToggleChargeLimit => !_isBatteryCalibrationActive;

    public bool KeyboardLightingEnabled
    {
        get => _keyboardLightingEnabled;
        set
        {
            if (SetProperty(ref _keyboardLightingEnabled, value) && !_isSyncing)
            {
                _ = SetKeyboardLightingEnabledAsync(value);
            }
        }
    }

    public bool AutoStartEnabled
    {
        get => _autoStartEnabled;
        set
        {
            if (SetProperty(ref _autoStartEnabled, value) && !_isSyncing)
            {
                _ = SetAutoStartEnabled(value);
            }
        }
    }

    public bool HasConflictingAcerServices
    {
        get => _hasConflictingAcerServices;
        private set => SetProperty(ref _hasConflictingAcerServices, value);
    }

    public bool ShowInpoutRecoveryNotice
    {
        get => _showInpoutRecoveryNotice;
        private set => SetProperty(ref _showInpoutRecoveryNotice, value);
    }

    public string CpuSummaryText
    {
        get => _cpuSummaryText;
        private set => SetProperty(ref _cpuSummaryText, value);
    }

    public string GpuSummaryText
    {
        get => _gpuSummaryText;
        private set => SetProperty(ref _gpuSummaryText, value);
    }

    public string FanRpmSummaryText
    {
        get => _fanRpmSummaryText;
        private set => SetProperty(ref _fanRpmSummaryText, value);
    }

    public string PowerBatteryText
    {
        get => _powerBatteryText;
        private set => SetProperty(ref _powerBatteryText, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public void RefreshServiceConflictBanner()
    {
        HasConflictingAcerServices = _host.ServiceManager.HasConflictingAcerServicesRunning();
        ShowInpoutRecoveryNotice = !_host.EcClient.IsAvailable && File.Exists(_inpoutBackupPath);
    }

    public async Task<HardwareResult> SelectBaseScenarioAsync(string scenarioId, CancellationToken ct = default)
    {
        AppConfig current = _host.CurrentConfig;
        ScenarioProfile? target = current.Scenarios.FirstOrDefault(s =>
            string.Equals(s.Id, scenarioId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown scenario '{scenarioId}'.");
        }

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => cfg with { ActiveBaseScenarioId = target.Id },
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, $"Scenario switched to {target.Name}.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetThermalModeAsync(ThermalMode mode, CancellationToken ct = default)
    {
        if (mode == ThermalMode.Turbo && !_host.PowerWatcher.IsOnAcPower)
        {
            _marshalToUi(() =>
            {
                StatusMessage = "Turbo thermal mode requires AC power.";
                SyncFromRuntime();
            });
            return HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "Turbo thermal mode requires AC power.");
        }

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, scenario =>
                _host.PowerWatcher.IsOnAcPower
                    ? scenario with { AcMode = mode }
                    : scenario with { DcMode = mode }),
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, $"Mode set to {mode}.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetFanModeAsync(FanMode fanMode, CancellationToken ct = default)
    {
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, scenario => scenario with { FanMode = fanMode }),
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, $"Fans set to {fanMode}.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetRefreshRateAsync(int? hz, CancellationToken ct = default)
    {
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, scenario => scenario with { RefreshRateOverrideHz = hz }),
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, hz is int rate ? $"Refresh rate set to {rate} Hz." : "Refresh rate set to Auto.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetBlueLightLevelAsync(BlueLightLevel level, CancellationToken ct = default)
    {
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => cfg with { Global = cfg.Global with { BlueLight = level } },
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, $"Blue light filter: {level}.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetBatteryChargeLimitAsync(bool enabled, CancellationToken ct = default)
    {
        if (_host.BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware)
        {
            const string msg = "Cannot toggle 80% charge limit while battery calibration is active.";
            _marshalToUi(() =>
            {
                StatusMessage = msg;
                SyncFromRuntime();
            });
            return HardwareResult.Fail(HardwareStatus.RejectedByFirmware, msg);
        }

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => cfg with { Global = cfg.Global with { BatteryChargeLimit80 = enabled } },
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, enabled ? "80% charge limit enabled." : "100% battery charge allowed.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> SetKeyboardLightingEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, target =>
            {
                KeyboardLightingConfig nextLighting;
                if (!enabled)
                {
                    if (IsLightingActive(target.Lighting))
                    {
                        _lastEnabledLighting = target.Lighting;
                    }

                    nextLighting = target.Lighting with
                    {
                        ActiveLayer = KeyboardLightingLayer.HardwareStatic,
                        StaticZones = target.Lighting.StaticZones with { Brightness = 0 },
                    };
                }
                else if (IsLightingActive(target.Lighting))
                {
                    nextLighting = target.Lighting;
                }
                else if (_lastEnabledLighting is { } saved && IsLightingActive(saved))
                {
                    nextLighting = saved;
                }
                else
                {
                    KeyboardLightingConfig fallback = AppConfig.CreateDefault().Scenarios[0].Lighting;
                    nextLighting = target.Lighting with
                    {
                        ActiveLayer = KeyboardLightingLayer.HardwareStatic,
                        StaticZones = target.Lighting.StaticZones with { Brightness = fallback.StaticZones.Brightness },
                    };
                }

                return target with { Lighting = nextLighting };
            }),
            ct);

        _marshalToUi(() =>
        {
            SetStatus(res, enabled ? "Keyboard lighting enabled." : "Keyboard lighting turned off.");
            SyncFromRuntime();
        });
        return res;
    }

    public HardwareResult SetAutoStartEnabled(bool enabled)
    {
        HardwareResult res;
        if (enabled)
        {
            string? exePath = _executablePathProvider();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                res = HardwareResult.Fail(HardwareStatus.Unavailable, "Cannot determine PredatorHelper executable path.");
            }
            else
            {
                res = _host.TaskScheduler.EnableAutoStart(exePath, "--minimized");
            }
        }
        else
        {
            res = _host.TaskScheduler.DisableAutoStart();
        }

        _isSyncing = true;
        try
        {
            HardwareResult<bool> check = _host.TaskScheduler.IsAutoStartEnabled();
            AutoStartEnabled = check.IsOk ? check.Value : res.IsOk && enabled;
        }
        finally
        {
            _isSyncing = false;
        }

        SetStatus(res, enabled ? "Auto-start scheduled task enabled." : "Auto-start scheduled task disabled.");
        return res;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.ConfigChanged -= OnHostConfigChanged;
        _host.TelemetryUpdated -= OnHostTelemetryUpdated;
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
    }

    private void OnHostConfigChanged(AppConfig _) => _marshalToUi(SyncFromRuntime);
    private void OnScenarioStateChanged(ActiveRuntimeState _) => _marshalToUi(SyncFromRuntime);
    private void OnHostTelemetryUpdated(LiveHardwareSnapshot snapshot) => _marshalToUi(() => SyncTelemetry(snapshot));

    private void SyncFromRuntime()
    {
        if (_disposed)
        {
            return;
        }

        _isSyncing = true;
        try
        {
            AppConfig cfg = _host.CurrentConfig;
            ActiveRuntimeState state = _host.ScenarioEngine.State;

            Scenarios.Clear();
            foreach (ScenarioProfile s in cfg.Scenarios)
            {
                Scenarios.Add(new ScenarioOption(s.Id, s.Name));
            }

            ScenarioProfile active = ResolveEditableScenario(cfg);
            ActiveScenarioId = active.Id;
            ActiveScenarioName = active.Name;
            IsAutoMatchedScenario = state.IsAutoMatchedScenario;
            SelectedBaseScenario = Scenarios.FirstOrDefault(s =>
                string.Equals(s.Id, cfg.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
                ?? Scenarios.FirstOrDefault();

            if (IsLightingActive(active.Lighting))
            {
                _lastEnabledLighting = active.Lighting;
            }

            IsOnAcPower = _host.PowerWatcher.IsOnAcPower;
            SelectedMode = state.ActiveMode;
            SelectedFanMode = active.FanMode;
            KeyboardLightingEnabled = IsLightingActive(active.Lighting);

            RebuildRefreshRates();
            SelectedRefreshHz = active.RefreshRateOverrideHz;
            OnPropertyChanged(nameof(SelectedRefreshOption));
            SelectedBlueLight = cfg.Global.BlueLight;
            BatteryChargeLimit80 = cfg.Global.BatteryChargeLimit80;
            IsBatteryCalibrationActive = _host.BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware;

            HardwareResult<bool> autoStartRes = _host.TaskScheduler.IsAutoStartEnabled();
            AutoStartEnabled = autoStartRes.IsOk && autoStartRes.Value;

            RefreshServiceConflictBanner();
            SyncTelemetry(_host.CurrentTelemetry);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void RebuildRefreshRates()
    {
        IReadOnlyList<int> rates = _host.DisplayController.GetSupportedRefreshRates();
        if (RefreshRateOptions.Count == rates.Count + 1)
        {
            bool same = true;
            for (int i = 0; i < rates.Count; i++)
            {
                if (RefreshRateOptions[i + 1].Hz != rates[i])
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        RefreshRateOptions.Clear();
        RefreshRateOptions.Add(new RefreshRateOption(null, "Auto (Follow Scenario)"));
        foreach (int hz in rates.OrderBy(x => x))
        {
            RefreshRateOptions.Add(new RefreshRateOption(hz, $"{hz} Hz"));
        }
    }

    private void SyncTelemetry(LiveHardwareSnapshot snap)
    {
        if (_disposed)
        {
            return;
        }

        string cpuTemp = snap.Thermal is { CpuTempC: int ct } ? $"{ct} °C" : "-- °C";
        string cpuClk = snap.Cpu is { EffectiveClockMhz: int mhz } ? $"{mhz} MHz" : "-- MHz";
        string cpuLoad = snap.Cpu is { UsagePercent: double pct } ? $"{pct:0}%" : "--%";
        CpuSummaryText = $"CPU {cpuTemp} · {cpuClk} ({cpuLoad})";

        string gpuTemp = snap.Gpu is { TemperatureC: int gt }
            ? $"{gt} °C"
            : snap.Thermal is { GpuTempC: int gt2 } ? $"{gt2} °C" : "-- °C";
        string gpuClk = snap.Gpu is { CoreClockMhz: int gmhz } ? $"{gmhz} MHz" : "-- MHz";
        GpuSummaryText = $"GPU {gpuTemp} · {gpuClk}";

        FanRpmSummaryText = snap.Thermal is { CpuFanRpm: int cf, GpuFanRpm: int gf }
            ? $"Fans: CPU {cf} · GPU {gf} RPM"
            : "Fans: -- / -- RPM";

        string batt = snap.Battery is { Percent: int bp } ? $"Battery {bp}%" : "Battery --%";
        string ram = snap.WorkingSetMb > 0 ? $"App {snap.WorkingSetMb:0.0} MB" : "App -- MB";
        PowerBatteryText = $"{batt} · {ram}";
    }

    private static bool IsLightingActive(KeyboardLightingConfig lighting) =>
        lighting.ActiveLayer switch
        {
            KeyboardLightingLayer.HardwareStatic => lighting.StaticZones.Brightness > 0,
            KeyboardLightingLayer.HardwarePulsar => lighting.Pulsar.Brightness > 0,
            KeyboardLightingLayer.SoftwareEffect => lighting.SoftwareBrightness > 0,
            _ => false,
        };

    private ScenarioProfile ResolveEditableScenario(AppConfig cfg)
    {
        string targetId = _host.ScenarioEngine.State.ActiveScenarioId;
        if (!string.IsNullOrWhiteSpace(targetId))
        {
            ScenarioProfile? activeMatch = cfg.Scenarios.FirstOrDefault(s =>
                string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (activeMatch is not null)
            {
                return activeMatch;
            }
        }

        return cfg.Scenarios.FirstOrDefault(s =>
                string.Equals(s.Id, cfg.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
            ?? cfg.Scenarios[0];
    }

    private AppConfig TransformEditableScenario(AppConfig cfg, Func<ScenarioProfile, ScenarioProfile> transform)
    {
        string targetId = ResolveEditableScenario(cfg).Id;
        List<ScenarioProfile> nextScenarios = cfg.Scenarios
            .Select(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase) ? transform(s) : s)
            .ToList();

        return cfg with { Scenarios = nextScenarios };
    }

    private void SetStatus(HardwareResult result, string okMessage)
    {
        StatusMessage = result.IsOk ? okMessage : (result.Message ?? "Operation failed.");
    }

    private static bool TryParseThermalMode(object? parameter, out ThermalMode mode)
    {
        if (parameter is ThermalMode tm)
        {
            mode = tm;
            return true;
        }

        if (parameter is string s && Enum.TryParse(s, ignoreCase: true, out mode))
        {
            return true;
        }

        mode = default;
        return false;
    }

    private static bool TryParseFanMode(object? parameter, out FanMode fanMode)
    {
        if (parameter is FanMode fm)
        {
            fanMode = fm;
            return true;
        }

        if (parameter is string s && Enum.TryParse(s, ignoreCase: true, out fanMode))
        {
            return true;
        }

        fanMode = default;
        return false;
    }
}
