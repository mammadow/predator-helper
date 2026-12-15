using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

public sealed class FansGpuViewModel : EditorViewModelBase, IDisposable
{
    private static readonly string[] Tracked =
    [
        nameof(SelectedFanChoice),
        nameof(ManualCpuPercent),
        nameof(ManualGpuPercent),
        nameof(HysteresisC),
        nameof(OcCoreOffsetMhz),
        nameof(OcMemoryOffsetMhz),
    ];

    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly Dictionary<ThermalMode, GpuClockOffset> _workingOc = [];
    private bool _disposed;
    private readonly IDisposable _telemetryLease;

    private FanChoice _selectedFanChoice = FanChoice.Auto;
    private int _manualCpuPercent = 50;
    private int _manualGpuPercent = 50;
    private int _hysteresisC = 2;
    private int _cpuEmergencyTempC = 95;
    private int _gpuEmergencyTempC = 86;
    private List<FanCurvePoint> _cpuPoints = [.. AppConfig.CreateDefaultFanCurve().CpuPoints];
    private List<FanCurvePoint> _gpuPoints = [.. AppConfig.CreateDefaultFanCurve().GpuPoints];
    private string _editingScenarioName = string.Empty;
    private string _editingScenarioId = string.Empty;

    private int? _liveCpuTempC;
    private int? _liveGpuTempC;
    private int? _liveCpuFanRpm;
    private int? _liveGpuFanRpm;
    private bool _emergencyOverrideActive;
    private string _appliedOcText = "Stock clocks";

    private ThermalMode _selectedOcMode = ThermalMode.Turbo;
    private int _ocCoreOffsetMhz;
    private int _ocMemoryOffsetMhz;
    private bool _nvApiAvailable = true;

    public FansGpuViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null)
        : base(Tracked)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        OcEditableModes = [ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];

        // Open on the mode the laptop is running now, so edits affect what the user is looking at.
        ThermalMode activeMode = _host.ScenarioEngine.State.ActiveMode;
        if (OcEditableModes.Contains(activeMode))
        {
            _selectedOcMode = activeMode;
        }

        SaveAllCommand = new RelayCommand(() => _ = SaveAllAsync());
        SaveFansCommand = new RelayCommand(() => _ = SaveFansAsync());
        SelectFanChoiceCommand = new RelayCommand(p =>
        {
            if (FanChoiceMap.TryParse(p, out FanChoice choice))
            {
                SelectedFanChoice = choice;
            }
        });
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
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;

        // The curve charts mark the current temperatures, so keep the BIOS sensors on every tick while open.
        _telemetryLease = _host.RequestTelemetryDetail(TelemetryDetail.Thermals);

        ReloadFromRuntime();
        SyncTelemetry(_host.CurrentTelemetry);
    }

    public IReadOnlyList<ThermalMode> OcEditableModes { get; }
    public event Action? CurvesChanged;

    public RelayCommand SaveAllCommand { get; }
    public RelayCommand SaveFansCommand { get; }
    public RelayCommand SelectFanChoiceCommand { get; }
    public RelayCommand ResetCurvesDefaultCommand { get; }
    public RelayCommand AddCpuPointCommand { get; }
    public RelayCommand RemoveCpuPointCommand { get; }
    public RelayCommand AddGpuPointCommand { get; }
    public RelayCommand RemoveGpuPointCommand { get; }
    public RelayCommand SaveGpuOcCommand { get; }
    public RelayCommand ApplyPredatorTurboPresetCommand { get; }
    public RelayCommand ResetOcStockCommand { get; }

    public string EditingScenarioName
    {
        get => _editingScenarioName;
        private set => SetProperty(ref _editingScenarioName, value);
    }

    public FanChoice SelectedFanChoice
    {
        get => _selectedFanChoice;
        set
        {
            if (SetProperty(ref _selectedFanChoice, value))
            {
                OnPropertyChanged(nameof(SelectedFanMode));
                OnPropertyChanged(nameof(IsAutoMode));
                OnPropertyChanged(nameof(IsMaxMode));
                OnPropertyChanged(nameof(IsCustomMode));
                OnPropertyChanged(nameof(IsFixedMode));
                OnPropertyChanged(nameof(FanChoiceDescription));
            }
        }
    }

    /// <summary>Firmware-level mode; setting Custom selects the curve editor.</summary>
    public FanMode SelectedFanMode
    {
        get => FanChoiceMap.ToFanMode(_selectedFanChoice);
        set => SelectedFanChoice = FanChoiceMap.FromFanMode(value);
    }

    public bool IsAutoMode
    {
        get => _selectedFanChoice == FanChoice.Auto;
        set { if (value) SelectedFanChoice = FanChoice.Auto; }
    }

    public bool IsMaxMode
    {
        get => _selectedFanChoice == FanChoice.Max;
        set { if (value) SelectedFanChoice = FanChoice.Max; }
    }

    public bool IsCustomMode
    {
        get => _selectedFanChoice == FanChoice.Curve;
        set { if (value) SelectedFanChoice = FanChoice.Curve; }
    }

    public bool IsFixedMode
    {
        get => _selectedFanChoice == FanChoice.Fixed;
        set { if (value) SelectedFanChoice = FanChoice.Fixed; }
    }

    public string FanChoiceDescription => FanChoiceMap.Describe(_selectedFanChoice);

    public int ManualCpuPercent
    {
        get => _manualCpuPercent;
        set => SetProperty(ref _manualCpuPercent, Math.Clamp(value, FanCurveEngine.MinFixedFanPercent, 100));
    }

    public int ManualGpuPercent
    {
        get => _manualGpuPercent;
        set => SetProperty(ref _manualGpuPercent, Math.Clamp(value, FanCurveEngine.MinFixedFanPercent, 100));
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

    public string LiveCpuText => $"{FormatTemp(_liveCpuTempC)} · {FormatRpm(_liveCpuFanRpm)}";
    public string LiveGpuText => $"{FormatTemp(_liveGpuTempC)} · {FormatRpm(_liveGpuFanRpm)}";

    public string SafetyBannerText =>
        $"Safety floor: fans are forced to 100% whenever the CPU reaches {CpuEmergencyTempC} °C or the GPU reaches {GpuEmergencyTempC} °C, and return to firmware Auto on sleep, exit or crash.";

    public ThermalMode SelectedOcMode
    {
        get => _selectedOcMode;
        set
        {
            if (SetProperty(ref _selectedOcMode, value))
            {
                LoadOcForSelectedMode();
                OnPropertyChanged(nameof(OcTargetDescription));
            }
        }
    }

    public string OcTargetDescription =>
        $"These offsets are applied automatically whenever {ModeVisuals.GetDisplayName(_selectedOcMode)} mode is active; other modes run at stock clocks unless set.";

    public int OcCoreOffsetMhz
    {
        get => _ocCoreOffsetMhz;
        set
        {
            if (SetProperty(ref _ocCoreOffsetMhz, Math.Clamp(value, INvApiController.MinCoreOffsetMhz, INvApiController.MaxCoreOffsetMhz)) && !IsLoading)
            {
                StoreWorkingOc();
            }
        }
    }

    public int OcMemoryOffsetMhz
    {
        get => _ocMemoryOffsetMhz;
        set
        {
            if (SetProperty(ref _ocMemoryOffsetMhz, Math.Clamp(value, INvApiController.MinMemOffsetMhz, INvApiController.MaxMemOffsetMhz)) && !IsLoading)
            {
                StoreWorkingOc();
            }
        }
    }

    public string AppliedOcText
    {
        get => _appliedOcText;
        private set => SetProperty(ref _appliedOcText, value);
    }

    public bool NvApiAvailable
    {
        get => _nvApiAvailable;
        private set => SetProperty(ref _nvApiAvailable, value);
    }

    public void MoveCpuPoint(int index, int tempC, int speedPercent)
    {
        _cpuPoints = FanCurveEditorLogic.MovePoint(_cpuPoints, index, tempC, speedPercent);
        OnPropertyChanged(nameof(CpuPoints));
        MarkDirty();
        CurvesChanged?.Invoke();
    }

    public void MoveGpuPoint(int index, int tempC, int speedPercent)
    {
        _gpuPoints = FanCurveEditorLogic.MovePoint(_gpuPoints, index, tempC, speedPercent);
        OnPropertyChanged(nameof(GpuPoints));
        MarkDirty();
        CurvesChanged?.Invoke();
    }

    public override async Task<bool> SaveAllAsync() => (await SaveCoreAsync(statusOverride: null)).IsOk;

    public Task<HardwareResult> SaveFansAsync(CancellationToken ct = default) =>
        SaveCoreAsync($"Fan settings saved ({_selectedFanChoice}).", ct);

    public Task<HardwareResult> SaveGpuOcAsync(CancellationToken ct = default)
    {
        GpuClockOffset offset = new(OcCoreOffsetMhz, OcMemoryOffsetMhz);
        return SaveCoreAsync(
            $"GPU overclock saved for {ModeVisuals.GetDisplayName(_selectedOcMode)}: {offset.CoreMhz:+#;-#;0} / {offset.MemoryMhz:+#;-#;0} MHz.",
            ct);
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
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
        _telemetryLease.Dispose();
    }

    protected override void ReloadFromRuntime()
    {
        if (_disposed)
        {
            return;
        }

        using (BeginLoad())
        {
            AppConfig cfg = _host.CurrentConfig;
            ScenarioProfile active = ResolveActiveScenario(cfg);
            EditingScenarioName = active.Name;
            _editingScenarioId = active.Id;
            SelectedFanChoice = FanChoiceMap.FromScenario(active);
            ManualCpuPercent = active.ManualCpuFanPercent;
            ManualGpuPercent = active.ManualGpuFanPercent;

            FanCurveConfig curve = active.CustomFanCurve ?? AppConfig.CreateDefaultFanCurve();
            _cpuPoints = FanCurveEditorLogic.NormalizeAndSort(curve.CpuPoints);
            _gpuPoints = FanCurveEditorLogic.NormalizeAndSort(curve.GpuPoints);
            HysteresisC = curve.HysteresisC;
            _cpuEmergencyTempC = curve.CpuEmergencyTempC;
            _gpuEmergencyTempC = curve.GpuEmergencyTempC;

            _workingOc.Clear();
            foreach ((ThermalMode mode, GpuClockOffset offset) in cfg.ModeGpuOcDefaults)
            {
                _workingOc[mode] = offset;
            }

            NvApiAvailable = _host.NvApiController.IsAvailable;
            LoadOcForSelectedMode();

            OnPropertyChanged(nameof(CpuPoints));
            OnPropertyChanged(nameof(GpuPoints));
            OnPropertyChanged(nameof(CanAddCpuPoint));
            OnPropertyChanged(nameof(CanRemoveCpuPoint));
            OnPropertyChanged(nameof(CanAddGpuPoint));
            OnPropertyChanged(nameof(CanRemoveGpuPoint));
            OnPropertyChanged(nameof(SafetyBannerText));
        }

        MarkClean();
        UpdateAppliedOcText();
        CurvesChanged?.Invoke();
    }

    private async Task<HardwareResult> SaveCoreAsync(string? statusOverride, CancellationToken ct = default)
    {
        FanChoice choice = _selectedFanChoice;
        int manualCpu = _manualCpuPercent;
        int manualGpu = _manualGpuPercent;
        int hyst = _hysteresisC;
        int cpuEmerg = _cpuEmergencyTempC;
        int gpuEmerg = _gpuEmergencyTempC;
        List<FanCurvePoint> cpuPts = [.. _cpuPoints];
        List<FanCurvePoint> gpuPts = [.. _gpuPoints];
        Dictionary<ThermalMode, GpuClockOffset> ocSnapshot = new(_workingOc);

        // Clear the dirty flag up front so the ConfigChanged raised by this save reloads normally;
        // edits made while the save is in flight re-mark the editor dirty.
        MarkClean();

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            ScenarioProfile active = ResolveEditingScenario(cfg);
            var nextCurve = new FanCurveConfig(
                CpuPoints: cpuPts,
                GpuPoints: gpuPts,
                HysteresisC: hyst,
                MinStepPercent: active.CustomFanCurve?.MinStepPercent ?? 2,
                CpuEmergencyTempC: cpuEmerg,
                GpuEmergencyTempC: gpuEmerg);

            List<ScenarioProfile> nextScenarios = cfg.Scenarios
                .Select(s => string.Equals(s.Id, active.Id, StringComparison.OrdinalIgnoreCase)
                    ? FanChoiceMap.Apply(
                        s with
                        {
                            ManualCpuFanPercent = manualCpu,
                            ManualGpuFanPercent = manualGpu,
                            CustomFanCurve = nextCurve,
                        },
                        choice)
                    : s)
                .ToList();

            var nextOc = new Dictionary<ThermalMode, GpuClockOffset>(cfg.ModeGpuOcDefaults);
            foreach ((ThermalMode mode, GpuClockOffset offset) in ocSnapshot)
            {
                nextOc[mode] = offset;
            }

            return cfg with { Scenarios = nextScenarios, ModeGpuOcDefaults = nextOc };
        }, ct);

        _marshalToUi(() =>
        {
            if (!res.IsOk)
            {
                MarkDirty();
            }

            SetStatus(res, statusOverride ?? "Fan and GPU settings saved and applied.", "Failed saving fan/GPU settings.");
            UpdateAppliedOcText();
        });
        return res;
    }

    private void StoreWorkingOc() => _workingOc[_selectedOcMode] = new GpuClockOffset(_ocCoreOffsetMhz, _ocMemoryOffsetMhz);

    private void AddPoint(bool isCpu)
    {
        List<FanCurvePoint> src = isCpu ? _cpuPoints : _gpuPoints;
        int midTemp = src.Count >= 2 ? (src[^2].TempC + src[^1].TempC) / 2 : 70;
        int midSpeed = src.Count >= 2 ? (src[^2].SpeedPercent + src[^1].SpeedPercent) / 2 : 60;
        if (!FanCurveEditorLogic.TryAddPoint(src, midTemp, midSpeed, out List<FanCurvePoint> updated))
        {
            SetStatus($"Maximum {FanCurveEditorLogic.MaxPoints} curve points reached.", StatusKind.Warning);
            return;
        }

        ReplacePoints(isCpu, updated);
    }

    private void RemoveLastInteriorPoint(bool isCpu)
    {
        List<FanCurvePoint> src = isCpu ? _cpuPoints : _gpuPoints;
        int removeIdx = Math.Max(0, src.Count - 2);
        if (!FanCurveEditorLogic.TryRemovePoint(src, removeIdx, out List<FanCurvePoint> updated))
        {
            SetStatus($"Minimum {FanCurveEditorLogic.MinPoints} curve points required.", StatusKind.Warning);
            return;
        }

        ReplacePoints(isCpu, updated);
    }

    private void ReplacePoints(bool isCpu, List<FanCurvePoint> updated)
    {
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

        MarkDirty();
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
        MarkDirty();
        CurvesChanged?.Invoke();
        SetStatus("Curves reset to PHN16-71 balanced defaults. Click Save & Apply to use them.", StatusKind.Info);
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
    private void OnConfigChanged(AppConfig _) => _marshalToUi(OnExternalConfigChanged);
    private void OnScenarioStateChanged(ActiveRuntimeState _) => _marshalToUi(() =>
    {
        UpdateAppliedOcText();
        OnActiveScenarioMaybeChanged();
    });

    private void LoadOcForSelectedMode()
    {
        GpuClockOffset oc = _workingOc.TryGetValue(_selectedOcMode, out GpuClockOffset found)
            ? found
            : GpuClockOffset.Stock;

        using (BeginLoad())
        {
            OcCoreOffsetMhz = oc.CoreMhz;
            OcMemoryOffsetMhz = oc.MemoryMhz;
        }
    }

    private void UpdateAppliedOcText()
    {
        if (_disposed)
        {
            return;
        }

        ActiveRuntimeState state = _host.ScenarioEngine.State;
        AppliedOcText = state.AppliedGpuOc == GpuClockOffset.Stock
            ? $"Now running: stock clocks ({ModeVisuals.GetDisplayName(state.ActiveMode)} mode)"
            : $"Now running: {state.AppliedGpuOc.CoreMhz:+#;-#;0} / {state.AppliedGpuOc.MemoryMhz:+#;-#;0} MHz ({ModeVisuals.GetDisplayName(state.ActiveMode)} mode)";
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
        OnPropertyChanged(nameof(LiveCpuText));
        OnPropertyChanged(nameof(LiveGpuText));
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

    /// <summary>
    /// The scenario shown in the editor. Saves go to it even if a game switches the active scenario
    /// while edits are pending; only if it was deleted meanwhile do they fall back to the active one.
    /// </summary>
    private ScenarioProfile ResolveEditingScenario(AppConfig cfg) =>
        cfg.Scenarios.FirstOrDefault(s => string.Equals(s.Id, _editingScenarioId, StringComparison.OrdinalIgnoreCase))
            ?? ResolveActiveScenario(cfg);

    private void OnActiveScenarioMaybeChanged()
    {
        // Follow the active scenario while there is nothing to lose; keep pending edits on their scenario.
        if (!_disposed && !HasUnsavedChanges &&
            !string.Equals(_host.ScenarioEngine.State.ActiveScenarioId, _editingScenarioId, StringComparison.OrdinalIgnoreCase))
        {
            ReloadFromRuntime();
        }
    }

    private static string FormatTemp(int? tempC) => tempC is int t ? $"{t} °C" : "-- °C";
    private static string FormatRpm(int? rpm) => rpm is int r ? $"{r:N0} RPM" : "-- RPM";
}
