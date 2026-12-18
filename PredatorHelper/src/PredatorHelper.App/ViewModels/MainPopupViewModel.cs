using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

public sealed record ScenarioOption(string Id, string Name)
{
    // The combo box selection area falls back to ToString(); show the name, not the record dump.
    public override string ToString() => Name;
}

public sealed record RefreshRateOption(int? Hz, string Label)
{
    public override string ToString() => Label;
}

public sealed record QuickColorSwatch(string Name, string Hex);

public sealed class MainPopupViewModel : ViewModelBase, IConfirmingViewModel, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly Func<string?> _executablePathProvider;
    private readonly Func<string, InstallLocationAssessment> _assessInstallLocation;
    private readonly string _inpoutBackupPath;
    private readonly Action _openFansGpu;
    private readonly Action _openRgbStudio;
    private readonly Action _openScenarios;
    private readonly Action _openMonitoring;
    private readonly Action _openAcerServices;
    private readonly Action _toggleOverlay;

    private bool _isSyncing;
    private bool _disposed;
    private KeyboardLightingConfig? _lastEnabledLighting;

    private string _activeScenarioId = "default";
    private string _activeScenarioName = "Default";
    private bool _isAutoMatchedScenario;
    private ScenarioOption? _selectedBaseScenario;
    private bool _isOnAcPower = true;
    private ThermalMode _selectedMode = ThermalMode.Balanced;
    private FanChoice _selectedFanChoice = FanChoice.Auto;
    private int? _selectedRefreshHz;
    private BlueLightLevel _selectedBlueLight = BlueLightLevel.Off;
    private bool _batteryChargeLimit80;
    private bool _isBatteryCalibrationActive;
    private bool _keyboardLightingEnabled = true;
    private bool _autoStartEnabled;
    private bool _hasConflictingAcerServices;
    private bool _showInpoutRecoveryNotice;
    private byte _lightingBrightness = 100;
    private string _appliedGpuOcBadgeText = "Stock Clocks";
    private bool _hasActiveGpuOc;
    private string _gpuModeText = "Unavailable";
    private string _modeLedStatusText = "Mode LED: cyan · Static";
    private int? _cpuTempC;
    private int? _gpuTempC;
    private string _cpuTempText = "--";
    private string _gpuTempText = "--";
    private string _cpuDetailText = "-- GHz · --%";
    private string _gpuDetailText = "-- MHz · --%";
    private string _cpuFanRpmText = "--";
    private string _gpuFanRpmText = "--";
    private string _batteryPercentText = "--%";
    private string _batteryDetailText = "Battery";
    private string _autoMatchedTooltip = string.Empty;

    public MainPopupViewModel(
        AppRuntimeHost host,
        Action? openFansGpu = null,
        Action? openRgbStudio = null,
        Action? openScenarios = null,
        Action? openMonitoring = null,
        Action? openAcerServices = null,
        Func<string?>? executablePathProvider = null,
        string? inpoutBackupPath = null,
        Action<Action>? marshalToUi = null,
        Func<string, InstallLocationAssessment>? assessInstallLocation = null,
        Action? toggleOverlay = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        _openFansGpu = openFansGpu ?? (() => { });
        _openRgbStudio = openRgbStudio ?? (() => { });
        _openScenarios = openScenarios ?? (() => { });
        _openMonitoring = openMonitoring ?? (() => { });
        _openAcerServices = openAcerServices ?? (() => { });
        _toggleOverlay = toggleOverlay ?? (() => { });
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
        _assessInstallLocation = assessInstallLocation ?? new InstallLocationSecurity().Assess;
        _inpoutBackupPath = inpoutBackupPath ?? AcerServiceManager.DefaultInpoutBackupPath;

        BlueLightLevels = [BlueLightLevel.Off, BlueLightLevel.Low, BlueLightLevel.Medium, BlueLightLevel.High];
        QuickColorSwatches =
        [
            new("Predator Cyan", "#00AEC7"),
            new("Racing Red", "#FF2020"),
            new("Cool Blue", "#3060FF"),
            new("Eco Green", "#22C55E"),
            new("Deep Purple", "#A855F7"),
            new("Crisp White", "#F8FAFC"),
        ];

        SelectModeCommand = new RelayCommand(p =>
        {
            if (TryParseThermalMode(p, out ThermalMode mode))
            {
                _ = SetThermalModeAsync(mode);
            }
        });

        SelectFanModeCommand = new RelayCommand(p =>
        {
            if (FanChoiceMap.TryParse(p, out FanChoice choice))
            {
                _ = SetFanChoiceAsync(choice);
            }
        });

        ApplyQuickColorCommand = new RelayCommand(p =>
        {
            string? hex = p switch
            {
                QuickColorSwatch swatch => swatch.Hex,
                string str => str,
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(hex))
            {
                _ = ApplyQuickColorSwatchAsync(hex);
            }
        });
        ApplyLightingBrightnessCommand = new RelayCommand(() => _ = SetLightingBrightnessAsync(_lightingBrightness));
        CommitLightingBrightnessCommand = new RelayCommand(_ => CommitLightingBrightness());

        OpenFansGpuCommand = new RelayCommand(() => _openFansGpu());
        OpenRgbStudioCommand = new RelayCommand(() => _openRgbStudio());
        OpenScenariosCommand = new RelayCommand(() => _openScenarios());
        OpenMonitoringCommand = new RelayCommand(() => _openMonitoring());
        OpenAcerServicesCommand = new RelayCommand(() => _openAcerServices());
        ToggleOverlayCommand = new RelayCommand(() => _toggleOverlay());

        _host.ConfigChanged += OnHostConfigChanged;
        _host.TelemetryUpdated += OnHostTelemetryUpdated;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;

        SyncFromRuntime();
        RefreshSystemState();
    }

    public ObservableCollection<ScenarioOption> Scenarios { get; } = [];
    public ObservableCollection<RefreshRateOption> RefreshRateOptions { get; } = [];
    public IReadOnlyList<BlueLightLevel> BlueLightLevels { get; }
    public IReadOnlyList<QuickColorSwatch> QuickColorSwatches { get; }

    public RelayCommand SelectModeCommand { get; }
    public RelayCommand SelectFanModeCommand { get; }
    public RelayCommand ApplyQuickColorCommand { get; }
    public RelayCommand ApplyLightingBrightnessCommand { get; }
    public RelayCommand CommitLightingBrightnessCommand { get; }
    public RelayCommand OpenFansGpuCommand { get; }
    public RelayCommand OpenRgbStudioCommand { get; }
    public RelayCommand OpenScenariosCommand { get; }
    public RelayCommand OpenMonitoringCommand { get; }
    public RelayCommand OpenAcerServicesCommand { get; }

    /// <summary>Shows or hides the in-game overlay, like Ctrl + Predator key.</summary>
    public RelayCommand ToggleOverlayCommand { get; }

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

    /// <summary>Explains why the scenario picker is locked while a linked game/app is running.</summary>
    public string AutoMatchedTooltip
    {
        get => _autoMatchedTooltip;
        private set => SetProperty(ref _autoMatchedTooltip, value);
    }

    /// <summary>True when running on simulated hardware (<c>--simulate</c>).</summary>
    public bool IsSimulated => _host.IsSimulated;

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
                OnPropertyChanged(nameof(TurboTooltip));
            }
        }
    }

    public bool IsTurboAllowed => _isOnAcPower;
    public string PowerBadgeText => _isOnAcPower ? "AC Power" : "On Battery";
    public string TurboTooltip => _isOnAcPower
        ? "Turbo (5): maximum power limits, fans and GPU overclock."
        : "Turbo needs AC power. Plug in the charger to enable it.";

    public ThermalMode SelectedMode
    {
        get => _selectedMode;
        private set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                OnPropertyChanged(nameof(IsEcoMode));
                OnPropertyChanged(nameof(IsQuietMode));
                OnPropertyChanged(nameof(IsBalancedMode));
                OnPropertyChanged(nameof(IsPerformanceMode));
                OnPropertyChanged(nameof(IsTurboMode));
                OnPropertyChanged(nameof(ActiveModeTitle));
                OnPropertyChanged(nameof(ActiveModeDescription));
            }
        }
    }

    public string ActiveModeTitle => $"{ModeVisuals.GetDisplayName(_selectedMode)} mode";
    public string ActiveModeDescription => ModeVisuals.GetDescription(_selectedMode);

    public bool IsEcoMode => _selectedMode == ThermalMode.Eco;
    public bool IsQuietMode => _selectedMode == ThermalMode.Quiet;
    public bool IsBalancedMode => _selectedMode == ThermalMode.Balanced;
    public bool IsPerformanceMode => _selectedMode == ThermalMode.Performance;
    public bool IsTurboMode => _selectedMode == ThermalMode.Turbo;

    public bool HasActiveGpuOc
    {
        get => _hasActiveGpuOc;
        private set => SetProperty(ref _hasActiveGpuOc, value);
    }

    public string AppliedGpuOcBadgeText
    {
        get => _appliedGpuOcBadgeText;
        private set => SetProperty(ref _appliedGpuOcBadgeText, value);
    }

    public string GpuModeText
    {
        get => _gpuModeText;
        private set => SetProperty(ref _gpuModeText, value);
    }

    public string ModeLedStatusText
    {
        get => _modeLedStatusText;
        private set => SetProperty(ref _modeLedStatusText, value);
    }

    public byte LightingBrightness
    {
        get => _lightingBrightness;
        set => SetProperty(ref _lightingBrightness, Math.Clamp(value, (byte)0, (byte)100));
    }

    public FanChoice SelectedFanChoice
    {
        get => _selectedFanChoice;
        private set
        {
            if (SetProperty(ref _selectedFanChoice, value))
            {
                OnPropertyChanged(nameof(SelectedFanMode));
                OnPropertyChanged(nameof(IsAutoFanMode));
                OnPropertyChanged(nameof(IsMaxFanMode));
                OnPropertyChanged(nameof(IsCustomFanMode));
                OnPropertyChanged(nameof(IsFixedFanMode));
                OnPropertyChanged(nameof(FanChoiceDescription));
            }
        }
    }

    public FanMode SelectedFanMode => FanChoiceMap.ToFanMode(_selectedFanChoice);
    public bool IsAutoFanMode => _selectedFanChoice == FanChoice.Auto;
    public bool IsMaxFanMode => _selectedFanChoice == FanChoice.Max;
    public bool IsCustomFanMode => _selectedFanChoice == FanChoice.Curve;
    public bool IsFixedFanMode => _selectedFanChoice == FanChoice.Fixed;
    public string FanChoiceDescription => FanChoiceMap.Describe(_selectedFanChoice);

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

    /// <summary>Asks before turning on Start with Windows from a folder that non-admin programs can change.</summary>
    public Func<ConfirmationRequest, bool>? Confirm { get; set; }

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

    public int? CpuTempC { get => _cpuTempC; private set => SetProperty(ref _cpuTempC, value); }
    public int? GpuTempC { get => _gpuTempC; private set => SetProperty(ref _gpuTempC, value); }
    public string CpuTempText { get => _cpuTempText; private set => SetProperty(ref _cpuTempText, value); }
    public string GpuTempText { get => _gpuTempText; private set => SetProperty(ref _gpuTempText, value); }
    public string CpuDetailText { get => _cpuDetailText; private set => SetProperty(ref _cpuDetailText, value); }
    public string GpuDetailText { get => _gpuDetailText; private set => SetProperty(ref _gpuDetailText, value); }
    public string CpuFanRpmText { get => _cpuFanRpmText; private set => SetProperty(ref _cpuFanRpmText, value); }
    public string GpuFanRpmText { get => _gpuFanRpmText; private set => SetProperty(ref _gpuFanRpmText, value); }
    public string BatteryPercentText { get => _batteryPercentText; private set => SetProperty(ref _batteryPercentText, value); }
    public string BatteryDetailText { get => _batteryDetailText; private set => SetProperty(ref _batteryDetailText, value); }

    public void RefreshServiceConflictBanner()
    {
        HasConflictingAcerServices = _host.ServiceManager.HasConflictingAcerServicesRunning();
        ShowInpoutRecoveryNotice = !_host.EcClient.IsAvailable && File.Exists(_inpoutBackupPath);
    }

    /// <summary>
    /// Refreshes state that needs service-control / Task Scheduler COM queries. Runs when the popup
    /// opens instead of on every mode/config change so the UI thread stays responsive.
    /// </summary>
    public void RefreshSystemState()
    {
        if (_disposed)
        {
            return;
        }

        ApplySystemState(QuerySystemState());
    }

    /// <summary>
    /// Same as <see cref="RefreshSystemState"/>, but the Task Scheduler (COM) and service manager
    /// queries run off the UI thread so opening the panel never stutters.
    /// </summary>
    public Task RefreshSystemStateInBackgroundAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            try
            {
                SystemStateSnapshot snapshot = QuerySystemState();
                _marshalToUi(() => ApplySystemState(snapshot));
            }
            catch (Exception ex)
            {
                CrashLog.Write("Popup", ex, "Refreshing system state failed");
            }
        });
    }

    private SystemStateSnapshot QuerySystemState()
    {
        HardwareResult<bool> autoStartRes = _host.TaskScheduler.IsAutoStartEnabled();
        return new SystemStateSnapshot(
            _host.ServiceManager.HasConflictingAcerServicesRunning(),
            !_host.EcClient.IsAvailable && File.Exists(_inpoutBackupPath),
            autoStartRes.IsOk && autoStartRes.Value);
    }

    private void ApplySystemState(SystemStateSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        HasConflictingAcerServices = snapshot.ConflictingServices;
        ShowInpoutRecoveryNotice = snapshot.ShowInpoutRecovery;

        _isSyncing = true;
        try
        {
            AutoStartEnabled = snapshot.AutoStartEnabled;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private readonly record struct SystemStateSnapshot(bool ConflictingServices, bool ShowInpoutRecovery, bool AutoStartEnabled);

    /// <summary>Popup keyboard shortcut: digits 1..5 pick Eco..Turbo.</summary>
    public bool TrySelectModeByShortcut(int digit)
    {
        if (ModeVisuals.FromShortcutDigit(digit) is not ThermalMode mode)
        {
            return false;
        }

        _ = SetThermalModeAsync(mode);
        return true;
    }

    /// <summary>"Optimus", or "Optimus (Automatic Selection after restart)" while a change waits for a restart.</summary>
    public static string FormatGpuMode(HardwareResult<GpuOperatingMode> active, GpuOperatingMode? pending = null)
    {
        if (!active.IsOk)
        {
            return pending is { } next ? $"{next.ToDisplayName()} after restart" : "Unavailable";
        }

        return pending is { } after && after != active.Value
            ? $"{active.Value.ToDisplayName()} ({after.ToDisplayName()} after restart)"
            : active.Value.ToDisplayName();
    }

    public void CommitLightingBrightness()
    {
        ScenarioProfile active = ResolveEditableScenario(_host.CurrentConfig);
        if (GetActiveBrightness(active.Lighting) == _lightingBrightness)
        {
            return;
        }

        _ = SetLightingBrightnessAsync(_lightingBrightness);
    }

    public async Task<HardwareResult> SetLightingBrightnessAsync(byte brightness, CancellationToken ct = default)
    {
        byte clamped = Math.Clamp(brightness, (byte)0, (byte)100);
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, target =>
            {
                KeyboardLightingConfig next = target.Lighting.ActiveLayer switch
                {
                    KeyboardLightingLayer.HardwarePulsar => target.Lighting with
                    {
                        Pulsar = target.Lighting.Pulsar with { Brightness = clamped },
                    },
                    KeyboardLightingLayer.SoftwareEffect => target.Lighting with
                    {
                        SoftwareBrightness = clamped,
                    },
                    _ => target.Lighting with
                    {
                        StaticZones = target.Lighting.StaticZones with { Brightness = clamped },
                    },
                };

                if (clamped > 0 && IsLightingActive(next))
                {
                    _lastEnabledLighting = next;
                }

                return target with { Lighting = next };
            }),
            ct);

        _marshalToUi(() =>
        {
            SetStatus(res, $"Keyboard brightness set to {clamped}%.");
            SyncFromRuntime();
        });
        return res;
    }

    public async Task<HardwareResult> ApplyQuickColorSwatchAsync(string hex, CancellationToken ct = default)
    {
        if (!RgbColor.TryParseHex(hex, out RgbColor color))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Invalid color '{hex}'.");
        }

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, target =>
            {
                byte brightness = GetActiveBrightness(target.Lighting);
                if (brightness == 0)
                {
                    brightness = 100;
                }

                KeyboardLightingConfig next = target.Lighting.ActiveLayer switch
                {
                    KeyboardLightingLayer.HardwarePulsar => target.Lighting with
                    {
                        Pulsar = target.Lighting.Pulsar with { Brightness = brightness, Color = color },
                    },
                    KeyboardLightingLayer.SoftwareEffect => target.Lighting with
                    {
                        SoftwareBrightness = brightness,
                        SoftwareParameters = (target.Lighting.SoftwareParameters ?? SoftwareEffectParameters.CreateDefault()) with
                        {
                            PrimaryColor = color,
                        },
                    },
                    _ => target.Lighting with
                    {
                        StaticZones = new KeyboardZones(color, color, color, color, brightness),
                    },
                };

                _lastEnabledLighting = next;
                return target with { Lighting = next };
            }),
            ct);

        _marshalToUi(() =>
        {
            SetStatus(res, $"Keyboard color set to {hex.ToUpperInvariant()}.");
            SyncFromRuntime();
        });
        return res;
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
                SetStatus("Turbo needs AC power. Plug in the charger first.", StatusKind.Warning);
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
            SetStatus(res, $"{ModeVisuals.GetDisplayName(mode)} mode applied.");
            SyncFromRuntime();
        });
        return res;
    }

    public Task<HardwareResult> SetFanModeAsync(FanMode fanMode, CancellationToken ct = default) =>
        SetFanChoiceAsync(FanChoiceMap.FromFanMode(fanMode), ct);

    public async Task<HardwareResult> SetFanChoiceAsync(FanChoice choice, CancellationToken ct = default)
    {
        HardwareResult res = await _host.UpdateAndApplyConfigAsync(
            cfg => TransformEditableScenario(cfg, scenario => FanChoiceMap.Apply(scenario, choice)),
            ct);
        _marshalToUi(() =>
        {
            SetStatus(res, choice switch
            {
                FanChoice.Curve => "Fans now follow your custom curve.",
                FanChoice.Fixed => "Fans set to your fixed speeds.",
                _ => $"Fans set to {choice}.",
            });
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
                SetStatus(msg, StatusKind.Warning);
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
        bool declined = false;
        if (enabled)
        {
            string? exePath = _executablePathProvider();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                res = HardwareResult.Fail(HardwareStatus.Unavailable, "Cannot determine PredatorHelper executable path.");
            }
            else if (!ConfirmAutoStartLocation(exePath))
            {
                declined = true;
                res = HardwareResult.Fail(
                    HardwareStatus.AccessDenied,
                    "Start with Windows was not turned on: programs without admin rights can change PredatorHelper's folder.");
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

        if (declined)
        {
            SetStatus(@"Start with Windows is still off. Move PredatorHelper to C:\Program Files\PredatorHelper first.", StatusKind.Info);
            return res;
        }

        SetStatus(res, enabled ? "PredatorHelper will start with Windows." : "PredatorHelper will no longer start with Windows.");
        return res;
    }

    /// <summary>
    /// The logon task runs PredatorHelper as administrator without a UAC prompt, so anyone who can change
    /// its files gets admin rights at the next sign-in. Returns true when the folder is safe or the user
    /// chooses to go ahead anyway.
    /// </summary>
    private bool ConfirmAutoStartLocation(string exePath)
    {
        InstallLocationAssessment assessment = _assessInstallLocation(exePath);
        CrashLog.Write("AutoStart", null, assessment.Describe());
        if (assessment.IsProtected)
        {
            return true;
        }

        string reason = assessment.Error is null
            ? $"But {assessment.ExposedTo} can change {assessment.ExposedPath} without admin permission."
            : $"PredatorHelper couldn't check who can change {assessment.InstallDirectory} ({assessment.Error}).";
        string nl = Environment.NewLine;
        return UserPrompt.Ask(Confirm, new ConfirmationRequest(
            Title: "Turn on Start with Windows from this folder?",
            Message:
                $"Start with Windows runs PredatorHelper as administrator when you sign in, without asking first. {reason}"
                + $" A program running under your account could swap PredatorHelper's files and get admin rights at your next sign-in."
                + $"{nl}{nl}Safer: move the PredatorHelper folder to C:\\Program Files\\PredatorHelper, start it from there, and turn this on again.",
            ConfirmLabel: "Turn on anyway",
            IsDestructive: true,
            CancelIsDefault: true));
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

            SyncScenarioOptions(cfg.Scenarios);

            ScenarioProfile active = ResolveEditableScenario(cfg);
            ActiveScenarioId = active.Id;
            ActiveScenarioName = active.Name;
            IsAutoMatchedScenario = state.IsAutoMatchedScenario;
            AutoMatchedTooltip = state.IsAutoMatchedScenario
                ? $"'{active.Name}' was switched on automatically because one of its linked apps is running. Close the app to pick a scenario manually."
                : "Pick the scenario whose modes, fans, lighting and display settings you want to use.";
            SelectedBaseScenario = Scenarios.FirstOrDefault(s =>
                string.Equals(s.Id, cfg.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
                ?? Scenarios.FirstOrDefault();

            if (IsLightingActive(active.Lighting))
            {
                _lastEnabledLighting = active.Lighting;
            }

            IsOnAcPower = _host.PowerWatcher.IsOnAcPower;
            SelectedMode = state.ActiveMode;

            // One-way IsChecked bindings on the segmented buttons can be overwritten by a click the engine
            // then rejected (e.g. Turbo on battery); re-raise so the visuals always match reality.
            OnPropertyChanged(nameof(IsEcoMode));
            OnPropertyChanged(nameof(IsQuietMode));
            OnPropertyChanged(nameof(IsBalancedMode));
            OnPropertyChanged(nameof(IsPerformanceMode));
            OnPropertyChanged(nameof(IsTurboMode));
            SelectedFanChoice = FanChoiceMap.FromScenario(active);
            OnPropertyChanged(nameof(IsAutoFanMode));
            OnPropertyChanged(nameof(IsMaxFanMode));
            OnPropertyChanged(nameof(IsCustomFanMode));
            OnPropertyChanged(nameof(IsFixedFanMode));
            KeyboardLightingEnabled = IsLightingActive(active.Lighting);
            LightingBrightness = GetActiveBrightness(active.Lighting);

            HasActiveGpuOc = state.AppliedGpuOc != GpuClockOffset.Stock;
            AppliedGpuOcBadgeText = HasActiveGpuOc
                ? $"{state.AppliedGpuOc.CoreMhz:+#;-#;0} / {state.AppliedGpuOc.MemoryMhz:+#;-#;0} MHz"
                : "Stock Clocks";

            GpuModeText = FormatGpuMode(_host.ActiveGpuMode, _host.PendingGpuMode);

            if (cfg.Global.ModeLedRules.TryGetValue(state.ActiveMode, out ModeLedRule? ledRule))
            {
                ModeLedStatusText = ledRule switch
                {
                    { IsColorCycle: true } => $"Mode LED: color cycle, {ledRule.CycleColors!.Count} colors at {ledRule.CustomBrightness}%",
                    { IsCustomColor: true, CustomColor: RgbColor c } =>
                        $"Mode LED: #{c.R:X2}{c.G:X2}{c.B:X2} at {ledRule.CustomBrightness}% · {ledRule.Effect}",
                    _ => $"Mode LED: {ModeLedPalette.GetName(ledRule.PresetCode) ?? $"#{ledRule.PresetCode}"} · {ledRule.Effect}",
                };
            }
            else
            {
                ModeLedStatusText = $"Mode LED: Stock ({state.ActiveMode})";
            }

            RebuildRefreshRates();
            SelectedRefreshHz = active.RefreshRateOverrideHz;
            OnPropertyChanged(nameof(SelectedRefreshOption));
            SelectedBlueLight = cfg.Global.BlueLight;
            BatteryChargeLimit80 = cfg.Global.BatteryChargeLimit80;
            IsBatteryCalibrationActive = _host.BatteryCalibration.CurrentStatus.Phase == BatteryCalibrationPhase.ActiveInFirmware;

            SyncTelemetry(_host.CurrentTelemetry);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    /// <summary>Updates the scenario picker in place so the ComboBox doesn't flicker or lose focus.</summary>
    private void SyncScenarioOptions(IReadOnlyList<ScenarioProfile> scenarios)
    {
        bool same = Scenarios.Count == scenarios.Count;
        for (int i = 0; same && i < scenarios.Count; i++)
        {
            same = string.Equals(Scenarios[i].Id, scenarios[i].Id, StringComparison.Ordinal) &&
                   string.Equals(Scenarios[i].Name, scenarios[i].Name, StringComparison.Ordinal);
        }

        if (same)
        {
            return;
        }

        Scenarios.Clear();
        foreach (ScenarioProfile s in scenarios)
        {
            Scenarios.Add(new ScenarioOption(s.Id, s.Name));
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
        RefreshRateOptions.Add(new RefreshRateOption(null, "Auto (Windows default)"));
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

        CpuTempC = snap.Thermal?.CpuTempC;
        CpuTempText = CpuTempC is int ct ? $"{ct}°" : "--";
        string cpuClk = snap.Cpu is { EffectiveClockMhz: int mhz } ? $"{mhz / 1000.0:0.0} GHz" : "-- GHz";
        string cpuLoad = snap.Cpu is { UsagePercent: double pct } ? $"{pct:0}%" : "--%";
        CpuDetailText = $"{cpuClk} · {cpuLoad}";

        GpuTempC = snap.Gpu?.TemperatureC ?? snap.Thermal?.GpuTempC;
        GpuTempText = GpuTempC is int gt ? $"{gt}°" : "--";
        string gpuClk = snap.Gpu is { CoreClockMhz: int gmhz } ? $"{gmhz / 1000.0:0.00} GHz" : "-- GHz";
        string gpuLoad = snap.Gpu is { UtilizationPercent: int gu } ? $"{gu}%" : "--%";
        GpuDetailText = snap.Gpu is null && snap.GpuAsleep ? "Asleep" : $"{gpuClk} · {gpuLoad}";

        CpuFanRpmText = snap.Thermal?.CpuFanRpm is int cf ? $"{cf:N0}" : "--";
        GpuFanRpmText = snap.Thermal?.GpuFanRpm is int gf ? $"{gf:N0}" : "--";

        BatteryPercentText = snap.Battery is { Percent: int bp } ? $"{bp}%" : "--%";
        BatteryDetailText = snap.Battery switch
        {
            { OnAcPower: true, ChargeRateMw: > 0 } => "Charging",
            { OnAcPower: true } => _batteryChargeLimit80 ? "Plugged in · 80% cap" : "Plugged in",
            { OnAcPower: false } => "On battery",
            _ => _isOnAcPower ? "Plugged in" : "On battery",
        };
    }

    private static byte GetActiveBrightness(KeyboardLightingConfig lighting) =>
        lighting.ActiveLayer switch
        {
            KeyboardLightingLayer.HardwareStatic => lighting.StaticZones.Brightness,
            KeyboardLightingLayer.HardwarePulsar => lighting.Pulsar.Brightness,
            KeyboardLightingLayer.SoftwareEffect => lighting.SoftwareBrightness,
            _ => 0,
        };

    private static bool IsLightingActive(KeyboardLightingConfig lighting) =>
        GetActiveBrightness(lighting) > 0;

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
}
