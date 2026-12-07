using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;

namespace PredatorHelper.App.ViewModels;

public sealed class FansGpuViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private bool _isSyncing;
    private bool _disposed;

    private FanMode _selectedFanMode = FanMode.Auto;
    private int _manualCpuPercent = 50;
    private int _manualGpuPercent = 50;
    private int _hysteresisC = 2;
    private int _cpuEmergencyTempC = 95;
    private int _gpuEmergencyTempC = 86;
    private List<FanCurvePoint> _cpuPoints = [.. AppConfig.CreateDefaultFanCurve().CpuPoints];
    private List<FanCurvePoint> _gpuPoints = [.. AppConfig.CreateDefaultFanCurve().GpuPoints];

    private int? _liveCpuTempC;
    private int? _liveGpuTempC;
    private int? _liveCpuFanRpm;
    private int? _liveGpuFanRpm;
    private bool _emergencyOverrideActive;

    private ThermalMode _selectedOcMode = ThermalMode.Turbo;
    private int _ocCoreOffsetMhz;
    private int _ocMemoryOffsetMhz;
    private bool _nvApiAvailable = true;
    private string _statusMessage = string.Empty;

    public FansGpuViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        OcEditableModes = [ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];

        SaveFansCommand = new RelayCommand(() => _ = SaveFansAsync());
        ResetCurvesDefaultCommand = new RelayCommand(ResetCurvesToDefault);
        AddCpuPointCommand = new RelayCommand(() => AddPoint(isCpu: true));
        RemoveCpuPointCommand = new RelayCommand(() => RemoveLastInteriorPoint(isCpu: true));
        AddGpuPointCommand = new RelayCommand(() => AddPoint(isCpu: false));
        RemoveGpuPointCommand = new RelayCommand(() => RemoveLastInteriorPoint(isCpu: false));

        SaveGpuOcCommand = new RelayCommand(() => _ = SaveGpuOcAsync());
        ApplyPredatorTurboPresetCommand = new RelayCommand(ApplyPredatorTurboPreset);
        ResetOcStockCommand = new RelayCommand(ResetOcToStock);

        _host.TelemetryUpdated += OnTelemetryUpdated;
        _host.ConfigChanged += OnConfigChanged;

        LoadFromConfig();
        SyncTelemetry(_host.CurrentTelemetry);
    }

    public IReadOnlyList<ThermalMode> OcEditableModes { get; }
    public event Action? CurvesChanged;

    public RelayCommand SaveFansCommand { get; }
    public RelayCommand ResetCurvesDefaultCommand { get; }
    public RelayCommand AddCpuPointCommand { get; }
    public RelayCommand RemoveCpuPointCommand { get; }
    public RelayCommand AddGpuPointCommand { get; }
    public RelayCommand RemoveGpuPointCommand { get; }
    public RelayCommand SaveGpuOcCommand { get; }
    public RelayCommand ApplyPredatorTurboPresetCommand { get; }
    public RelayCommand ResetOcStockCommand { get; }

    public FanMode SelectedFanMode
    {
        get => _selectedFanMode;
        set
        {
            if (SetProperty(ref _selectedFanMode, value))
            {
                OnPropertyChanged(nameof(IsAutoMode));
                OnPropertyChanged(nameof(IsMaxMode));
                OnPropertyChanged(nameof(IsCustomMode));
            }
        }
    }

    public bool IsAutoMode
    {
        get => _selectedFanMode == FanMode.Auto;
        set { if (value) SelectedFanMode = FanMode.Auto; }
    }

    public bool IsMaxMode
    {
        get => _selectedFanMode == FanMode.Max;
        set { if (value) SelectedFanMode = FanMode.Max; }
    }

    public bool IsCustomMode
    {
        get => _selectedFanMode == FanMode.Custom;
        set { if (value) SelectedFanMode = FanMode.Custom; }
    }

    public int ManualCpuPercent
    {
        get => _manualCpuPercent;
        set => SetProperty(ref _manualCpuPercent, Math.Clamp(value, 0, 100));
    }

    public int ManualGpuPercent
    {
        get => _manualGpuPercent;
        set => SetProperty(ref _manualGpuPercent, Math.Clamp(value, 0, 100));
    }

    public int HysteresisC
    {
        get => _hysteresisC;
        set => SetProperty(ref _hysteresisC, Math.Clamp(value, 0, 10));
    }

    public int CpuEmergencyTempC => _cpuEmergencyTempC;
    public int GpuEmergencyTempC => _gpuEmergencyTempC;

    public IReadOnlyList<FanCurvePoint> CpuPoints => _cpuPoints;
    public IReadOnlyList<FanCurvePoint> GpuPoints => _gpuPoints;

    public bool CanAddCpuPoint => _cpuPoints.Count < FanCurveEditorLogic.MaxPoints;
    public bool CanRemoveCpuPoint => _cpuPoints.Count > FanCurveEditorLogic.MinPoints;
    public bool CanAddGpuPoint => _gpuPoints.Count < FanCurveEditorLogic.MaxPoints;
    public bool CanRemoveGpuPoint => _gpuPoints.Count > FanCurveEditorLogic.MinPoints;

    public int? LiveCpuTempC { get => _liveCpuTempC; private set => SetProperty(ref _liveCpuTempC, value); }
    public int? LiveGpuTempC { get => _liveGpuTempC; private set => SetProperty(ref _liveGpuTempC, value); }
    public int? LiveCpuFanRpm { get => _liveCpuFanRpm; private set => SetProperty(ref _liveCpuFanRpm, value); }
    public int? LiveGpuFanRpm { get => _liveGpuFanRpm; private set => SetProperty(ref _liveGpuFanRpm, value); }
    public bool EmergencyOverrideActive { get => _emergencyOverrideActive; private set => SetProperty(ref _emergencyOverrideActive, value); }

    public string SafetyBannerText =>
        $"Safety floor active: firmware/loop forces 100% fans whenever CPU >= {CpuEmergencyTempC} °C or GPU >= {GpuEmergencyTempC} °C.";

    public ThermalMode SelectedOcMode
    {
        get => _selectedOcMode;
        set
        {
            if (SetProperty(ref _selectedOcMode, value) && !_isSyncing)
            {
                LoadOcForSelectedMode();
            }
        }
    }

    public int OcCoreOffsetMhz
    {
        get => _ocCoreOffsetMhz;
        set => SetProperty(ref _ocCoreOffsetMhz, Math.Clamp(value, INvApiController.MinCoreOffsetMhz, INvApiController.MaxCoreOffsetMhz));
    }

    public int OcMemoryOffsetMhz
    {
        get => _ocMemoryOffsetMhz;
        set => SetProperty(ref _ocMemoryOffsetMhz, Math.Clamp(value, INvApiController.MinMemOffsetMhz, INvApiController.MaxMemOffsetMhz));
    }

    public bool NvApiAvailable
    {
        get => _nvApiAvailable;
        private set => SetProperty(ref _nvApiAvailable, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public void MoveCpuPoint(int index, int tempC, int speedPercent)
    {
        _cpuPoints = FanCurveEditorLogic.MovePoint(_cpuPoints, index, tempC, speedPercent);
        OnPropertyChanged(nameof(CpuPoints));
        CurvesChanged?.Invoke();
    }

    public void MoveGpuPoint(int index, int tempC, int speedPercent)
    {
        _gpuPoints = FanCurveEditorLogic.MovePoint(_gpuPoints, index, tempC, speedPercent);
        OnPropertyChanged(nameof(GpuPoints));
        CurvesChanged?.Invoke();
    }

    public async Task<HardwareResult> SaveFansAsync(CancellationToken ct = default)
    {
        FanMode mode = _selectedFanMode;
        int manualCpu = _manualCpuPercent;
        int manualGpu = _manualGpuPercent;
        int hyst = _hysteresisC;
        int cpuEmerg = _cpuEmergencyTempC;
        int gpuEmerg = _gpuEmergencyTempC;
        List<FanCurvePoint> cpuPts = [.. _cpuPoints];
        List<FanCurvePoint> gpuPts = [.. _gpuPoints];

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            ScenarioProfile active = ResolveActiveScenario(cfg);
            var nextCurve = new FanCurveConfig(
                CpuPoints: cpuPts,
                GpuPoints: gpuPts,
                HysteresisC: hyst,
                MinStepPercent: active.CustomFanCurve?.MinStepPercent ?? 2,
                CpuEmergencyTempC: cpuEmerg,
                GpuEmergencyTempC: gpuEmerg);

            List<ScenarioProfile> nextScenarios = cfg.Scenarios
                .Select(s => string.Equals(s.Id, active.Id, StringComparison.OrdinalIgnoreCase)
                    ? s with
                    {
                        FanMode = mode,
                        ManualCpuFanPercent = manualCpu,
                        ManualGpuFanPercent = manualGpu,
                        CustomFanCurve = nextCurve,
                    }
                    : s)
                .ToList();
            return cfg with { Scenarios = nextScenarios };
        }, ct);

        _marshalToUi(() => StatusMessage = res.IsOk ? $"Fan settings saved ({mode})." : (res.Message ?? "Failed saving fan settings."));
        return res;
    }

    public async Task<HardwareResult> SaveGpuOcAsync(CancellationToken ct = default)
    {
        ThermalMode targetMode = _selectedOcMode;
        var offset = new GpuClockOffset(OcCoreOffsetMhz, OcMemoryOffsetMhz);

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            var nextDefaults = new Dictionary<ThermalMode, GpuClockOffset>(cfg.ModeGpuOcDefaults)
            {
                [targetMode] = offset,
            };
            return cfg with { ModeGpuOcDefaults = nextDefaults };
        }, ct);

        _marshalToUi(() => StatusMessage = res.IsOk
            ? $"GPU OC saved for {targetMode}: {offset.CoreMhz:+#;-#;0} / {offset.MemoryMhz:+#;-#;0} MHz."
            : (res.Message ?? "Failed saving GPU OC."));
        return res;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.TelemetryUpdated -= OnTelemetryUpdated;
        _host.ConfigChanged -= OnConfigChanged;
    }

    private void AddPoint(bool isCpu)
    {
        List<FanCurvePoint> src = isCpu ? _cpuPoints : _gpuPoints;
        int midTemp = src.Count >= 2 ? (src[^2].TempC + src[^1].TempC) / 2 : 70;
        int midSpeed = src.Count >= 2 ? (src[^2].SpeedPercent + src[^1].SpeedPercent) / 2 : 60;
        if (!FanCurveEditorLogic.TryAddPoint(src, midTemp, midSpeed, out List<FanCurvePoint> updated))
        {
            StatusMessage = $"Maximum {FanCurveEditorLogic.MaxPoints} curve points reached.";
            return;
        }

        if (isCpu)
        {
            _cpuPoints = updated;
            OnPropertyChanged(nameof(CpuPoints));
            OnPropertyChanged(nameof(CanAddCpuPoint));
            OnPropertyChanged(nameof(CanRemoveCpuPoint));
        }
        else
        {
            _gpuPoints = updated;
            OnPropertyChanged(nameof(GpuPoints));
            OnPropertyChanged(nameof(CanAddGpuPoint));
            OnPropertyChanged(nameof(CanRemoveGpuPoint));
        }

        CurvesChanged?.Invoke();
    }

    private void RemoveLastInteriorPoint(bool isCpu)
    {
        List<FanCurvePoint> src = isCpu ? _cpuPoints : _gpuPoints;
        int removeIdx = Math.Max(0, src.Count - 2);
        if (!FanCurveEditorLogic.TryRemovePoint(src, removeIdx, out List<FanCurvePoint> updated))
        {
            StatusMessage = $"Minimum {FanCurveEditorLogic.MinPoints} curve points required.";
            return;
        }

        if (isCpu)
        {
            _cpuPoints = updated;
            OnPropertyChanged(nameof(CpuPoints));
            OnPropertyChanged(nameof(CanAddCpuPoint));
            OnPropertyChanged(nameof(CanRemoveCpuPoint));
        }
        else
        {
            _gpuPoints = updated;
            OnPropertyChanged(nameof(GpuPoints));
            OnPropertyChanged(nameof(CanAddGpuPoint));
            OnPropertyChanged(nameof(CanRemoveGpuPoint));
        }

        CurvesChanged?.Invoke();
    }

    private void ResetCurvesToDefault()
    {
        FanCurveConfig def = AppConfig.CreateDefaultFanCurve();
        _cpuPoints = FanCurveEditorLogic.NormalizeAndSort(def.CpuPoints);
        _gpuPoints = FanCurveEditorLogic.NormalizeAndSort(def.GpuPoints);
        HysteresisC = def.HysteresisC;
        OnPropertyChanged(nameof(CpuPoints));
        OnPropertyChanged(nameof(GpuPoints));
        OnPropertyChanged(nameof(CanAddCpuPoint));
        OnPropertyChanged(nameof(CanRemoveCpuPoint));
        OnPropertyChanged(nameof(CanAddGpuPoint));
        OnPropertyChanged(nameof(CanRemoveGpuPoint));
        CurvesChanged?.Invoke();
        StatusMessage = "Curves reset to PHN16-71 balanced defaults (click Apply to save).";
    }

    private void ApplyPredatorTurboPreset()
    {
        OcCoreOffsetMhz = GpuClockOffset.PredatorTurbo.CoreMhz;
        OcMemoryOffsetMhz = GpuClockOffset.PredatorTurbo.MemoryMhz;
    }

    private void ResetOcToStock()
    {
        OcCoreOffsetMhz = 0;
        OcMemoryOffsetMhz = 0;
    }

    private void OnTelemetryUpdated(LiveHardwareSnapshot snapshot) => _marshalToUi(() => SyncTelemetry(snapshot));
    private void OnConfigChanged(AppConfig _) => _marshalToUi(LoadFromConfig);

    private void LoadFromConfig()
    {
        if (_disposed)
        {
            return;
        }

        _isSyncing = true;
        try
        {
            AppConfig cfg = _host.CurrentConfig;
            ScenarioProfile active = ResolveActiveScenario(cfg);
            SelectedFanMode = active.FanMode;
            ManualCpuPercent = active.ManualCpuFanPercent;
            ManualGpuPercent = active.ManualGpuFanPercent;

            FanCurveConfig curve = active.CustomFanCurve ?? AppConfig.CreateDefaultFanCurve();
            _cpuPoints = FanCurveEditorLogic.NormalizeAndSort(curve.CpuPoints);
            _gpuPoints = FanCurveEditorLogic.NormalizeAndSort(curve.GpuPoints);
            _hysteresisC = curve.HysteresisC;
            _cpuEmergencyTempC = curve.CpuEmergencyTempC;
            _gpuEmergencyTempC = curve.GpuEmergencyTempC;

            NvApiAvailable = _host.NvApiController.IsAvailable;
            LoadOcForSelectedMode();

            OnPropertyChanged(nameof(HysteresisC));
            OnPropertyChanged(nameof(CpuPoints));
            OnPropertyChanged(nameof(GpuPoints));
            OnPropertyChanged(nameof(CanAddCpuPoint));
            OnPropertyChanged(nameof(CanRemoveCpuPoint));
            OnPropertyChanged(nameof(CanAddGpuPoint));
            OnPropertyChanged(nameof(CanRemoveGpuPoint));
            OnPropertyChanged(nameof(SafetyBannerText));
            CurvesChanged?.Invoke();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void LoadOcForSelectedMode()
    {
        GpuClockOffset oc = _host.CurrentConfig.ModeGpuOcDefaults.TryGetValue(_selectedOcMode, out GpuClockOffset found)
            ? found
            : GpuClockOffset.Stock;
        OcCoreOffsetMhz = oc.CoreMhz;
        OcMemoryOffsetMhz = oc.MemoryMhz;
    }

    private void SyncTelemetry(LiveHardwareSnapshot snap)
    {
        if (_disposed)
        {
            return;
        }

        LiveCpuTempC = snap.Thermal?.CpuTempC;
        LiveGpuTempC = snap.Gpu?.TemperatureC ?? snap.Thermal?.GpuTempC;
        LiveCpuFanRpm = snap.Thermal?.CpuFanRpm;
        LiveGpuFanRpm = snap.Thermal?.GpuFanRpm;
        EmergencyOverrideActive = _host.FanCurveEngine.CurrentState.EmergencyOverrideActive;
        CurvesChanged?.Invoke();
    }

    private ScenarioProfile ResolveActiveScenario(AppConfig cfg)
    {
        string id = _host.ScenarioEngine.State.ActiveScenarioId;
        return cfg.Scenarios.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? cfg.Scenarios.FirstOrDefault(s => string.Equals(s.Id, cfg.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
            ?? cfg.Scenarios[0];
    }
}
