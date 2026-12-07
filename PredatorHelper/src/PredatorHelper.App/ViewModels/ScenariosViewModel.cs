using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.ViewModels;

public sealed class ScenariosViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private bool _isSyncing;
    private bool _disposed;

    private int _selectedScenarioIndex;
    private string _scenarioName = string.Empty;
    private ThermalMode _acMode = ThermalMode.Balanced;
    private ThermalMode _dcMode = ThermalMode.Balanced;
    private int? _refreshRateOverrideHz;
    private bool _lockWindowsKey;
    private string _newExecutableName = string.Empty;
    private int _selectedExecutableIndex = -1;

    private bool _showModeOsd = true;
    private bool _auto60HzOnBattery = true;
    private bool _usbPowerOffCharging;
    private bool _bootAnimationSound = true;
    private bool _keyboardTimeout30s = true;
    private bool _lcdOverdrive = true;
    private string _predatorKeyReadout = "MakeCode 0x0075 · E0 Flag (0x0002)";
    private string _statusMessage = string.Empty;

    public ScenariosViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        ThermalModes = [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];
        DcThermalModes = [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance];

        AddScenarioCommand = new RelayCommand(AddScenario);
        DuplicateScenarioCommand = new RelayCommand(DuplicateSelectedScenario);
        DeleteSelectedScenarioCommand = new RelayCommand(() => _ = DeleteSelectedScenario());
        MoveScenarioUpCommand = new RelayCommand(() => MoveSelectedScenario(-1));
        MoveScenarioDownCommand = new RelayCommand(() => MoveSelectedScenario(1));
        AddExecutableCommand = new RelayCommand(AddExecutable);
        RemoveExecutableCommand = new RelayCommand(RemoveSelectedExecutable);
        SaveScenariosCommand = new RelayCommand(() => _ = SaveAsync());

        _host.ConfigChanged += OnConfigChanged;
        LoadFromConfig(_host.CurrentConfig);
    }

    public IReadOnlyList<ThermalMode> ThermalModes { get; }
    public IReadOnlyList<ThermalMode> DcThermalModes { get; }
    public ObservableCollection<ScenarioProfile> Scenarios { get; } = [];
    public ObservableCollection<string> LinkedExecutables { get; } = [];
    public ObservableCollection<RefreshRateOption> RefreshRateOptions { get; } = [];

    public RelayCommand AddScenarioCommand { get; }
    public RelayCommand DuplicateScenarioCommand { get; }
    public RelayCommand DeleteSelectedScenarioCommand { get; }
    public RelayCommand MoveScenarioUpCommand { get; }
    public RelayCommand MoveScenarioDownCommand { get; }
    public RelayCommand AddExecutableCommand { get; }
    public RelayCommand RemoveExecutableCommand { get; }
    public RelayCommand SaveScenariosCommand { get; }

    public int SelectedScenarioIndex
    {
        get => _selectedScenarioIndex;
        set
        {
            int clamped = Scenarios.Count == 0 ? -1 : Math.Clamp(value, 0, Scenarios.Count - 1);
            if (SetProperty(ref _selectedScenarioIndex, clamped) && !_isSyncing)
            {
                LoadSelectedScenarioFields();
            }
        }
    }

    public string ScenarioName
    {
        get => _scenarioName;
        set
        {
            if (SetProperty(ref _scenarioName, value) && !_isSyncing)
            {
                UpdateCurrentScenario(s => s with { Name = string.IsNullOrWhiteSpace(value) ? "Unnamed" : value.Trim() });
            }
        }
    }

    public ThermalMode AcMode
    {
        get => _acMode;
        set
        {
            if (SetProperty(ref _acMode, value) && !_isSyncing)
            {
                UpdateCurrentScenario(s => s with { AcMode = value });
            }
        }
    }

    public ThermalMode DcMode
    {
        get => _dcMode;
        set
        {
            if (SetProperty(ref _dcMode, value) && !_isSyncing)
            {
                UpdateCurrentScenario(s => s with { DcMode = value });
            }
        }
    }

    public int? RefreshRateOverrideHz
    {
        get => _refreshRateOverrideHz;
        set
        {
            if (SetProperty(ref _refreshRateOverrideHz, value))
            {
                OnPropertyChanged(nameof(SelectedRefreshOption));
                if (!_isSyncing)
                {
                    UpdateCurrentScenario(s => s with { RefreshRateOverrideHz = value });
                }
            }
        }
    }

    public RefreshRateOption? SelectedRefreshOption
    {
        get => RefreshRateOptions.FirstOrDefault(o => o.Hz == _refreshRateOverrideHz) ?? RefreshRateOptions.FirstOrDefault();
        set
        {
            int? hz = value?.Hz;
            if (_refreshRateOverrideHz != hz)
            {
                RefreshRateOverrideHz = hz;
            }
        }
    }

    public bool LockWindowsKey
    {
        get => _lockWindowsKey;
        set
        {
            if (SetProperty(ref _lockWindowsKey, value) && !_isSyncing)
            {
                UpdateCurrentScenario(s => s with { LockWindowsKey = value });
            }
        }
    }

    public string NewExecutableName { get => _newExecutableName; set => SetProperty(ref _newExecutableName, value); }
    public int SelectedExecutableIndex { get => _selectedExecutableIndex; set => SetProperty(ref _selectedExecutableIndex, value); }

    public bool ShowModeOsd { get => _showModeOsd; set => SetProperty(ref _showModeOsd, value); }
    public bool Auto60HzOnBattery { get => _auto60HzOnBattery; set => SetProperty(ref _auto60HzOnBattery, value); }
    public bool UsbPowerOffCharging { get => _usbPowerOffCharging; set => SetProperty(ref _usbPowerOffCharging, value); }
    public bool BootAnimationSound { get => _bootAnimationSound; set => SetProperty(ref _bootAnimationSound, value); }
    public bool KeyboardTimeout30s { get => _keyboardTimeout30s; set => SetProperty(ref _keyboardTimeout30s, value); }
    public bool LcdOverdrive { get => _lcdOverdrive; set => SetProperty(ref _lcdOverdrive, value); }

    public string PredatorKeyReadout
    {
        get => _predatorKeyReadout;
        private set => SetProperty(ref _predatorKeyReadout, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public HardwareResult DeleteSelectedScenario()
    {
        if (Scenarios.Count <= 1)
        {
            StatusMessage = "Cannot delete the last scenario — at least one scenario is required.";
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, StatusMessage);
        }

        if (_selectedScenarioIndex < 0 || _selectedScenarioIndex >= Scenarios.Count)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "No scenario selected.");
        }

        int removed = _selectedScenarioIndex;
        Scenarios.RemoveAt(removed);
        SelectedScenarioIndex = Math.Clamp(removed, 0, Scenarios.Count - 1);
        StatusMessage = "Scenario removed (click Save & Apply to persist).";
        return HardwareResult.Ok();
    }

    public async Task<HardwareResult> SaveAsync(CancellationToken ct = default)
    {
        if (Scenarios.Count == 0)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "At least one scenario must exist.");
        }

        AppConfig current = _host.CurrentConfig;
        string activeBaseId = Scenarios.Any(s => string.Equals(s.Id, current.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
            ? current.ActiveBaseScenarioId
            : Scenarios[0].Id;

        GlobalHardwareConfig nextGlobal = current.Global with
        {
            ShowModeOsd = ShowModeOsd,
            Auto60HzOnBattery = Auto60HzOnBattery,
            UsbPowerOffCharging = UsbPowerOffCharging,
            BootAnimationSound = BootAnimationSound,
            KeyboardTimeout30s = KeyboardTimeout30s,
            LcdOverdrive = LcdOverdrive,
        };

        AppConfig updated = current with
        {
            ActiveBaseScenarioId = activeBaseId,
            Global = nextGlobal,
            Scenarios = [.. Scenarios],
        };

        HardwareResult res = await _host.SaveAndApplyConfigAsync(updated, ct);
        _marshalToUi(() => StatusMessage = res.IsOk ? "Scenarios and hotkey settings saved." : (res.Message ?? "Failed saving scenarios."));
        return res;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.ConfigChanged -= OnConfigChanged;
    }

    private void AddScenario()
    {
        ScenarioProfile template = _selectedScenarioIndex >= 0 && _selectedScenarioIndex < Scenarios.Count
            ? Scenarios[_selectedScenarioIndex]
            : AppConfig.CreateDefault().Scenarios[0];

        string uniqueId = $"custom-{Guid.NewGuid():N}"[..15];
        ScenarioProfile created = template with
        {
            Id = uniqueId,
            Name = $"Custom {Scenarios.Count + 1}",
            LinkedExecutables = [],
        };

        Scenarios.Add(created);
        SelectedScenarioIndex = Scenarios.Count - 1;
        StatusMessage = $"Added scenario '{created.Name}'.";
    }

    private void DuplicateSelectedScenario()
    {
        if (_selectedScenarioIndex < 0 || _selectedScenarioIndex >= Scenarios.Count)
        {
            return;
        }

        ScenarioProfile src = Scenarios[_selectedScenarioIndex];
        string uniqueId = $"copy-{Guid.NewGuid():N}"[..13];
        ScenarioProfile copy = src with
        {
            Id = uniqueId,
            Name = $"{src.Name} Copy",
            LinkedExecutables = [.. src.LinkedExecutables],
        };

        Scenarios.Insert(_selectedScenarioIndex + 1, copy);
        SelectedScenarioIndex = _selectedScenarioIndex + 1;
    }

    private void MoveSelectedScenario(int delta)
    {
        int oldIndex = _selectedScenarioIndex;
        int newIndex = oldIndex + delta;
        if (oldIndex < 0 || oldIndex >= Scenarios.Count || newIndex < 0 || newIndex >= Scenarios.Count)
        {
            return;
        }

        Scenarios.Move(oldIndex, newIndex);
        SelectedScenarioIndex = newIndex;
    }

    private void AddExecutable()
    {
        string raw = (NewExecutableName ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        string fileName = Path.GetFileName(raw).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return;
        }

        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            fileName += ".exe";
        }

        if (!LinkedExecutables.Any(x => string.Equals(x, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            LinkedExecutables.Add(fileName);
            SyncLinkedExecutablesToCurrentScenario();
        }

        NewExecutableName = string.Empty;
    }

    private void RemoveSelectedExecutable()
    {
        if (SelectedExecutableIndex >= 0 && SelectedExecutableIndex < LinkedExecutables.Count)
        {
            int idx = SelectedExecutableIndex;
            LinkedExecutables.RemoveAt(idx);
            SelectedExecutableIndex = LinkedExecutables.Count == 0 ? -1 : Math.Clamp(idx, 0, LinkedExecutables.Count - 1);
            SyncLinkedExecutablesToCurrentScenario();
        }
    }

    private void SyncLinkedExecutablesToCurrentScenario()
    {
        List<string> snapshot = [.. LinkedExecutables];
        UpdateCurrentScenario(s => s with { LinkedExecutables = snapshot });
    }

    private void UpdateCurrentScenario(Func<ScenarioProfile, ScenarioProfile> transform)
    {
        if (_selectedScenarioIndex < 0 || _selectedScenarioIndex >= Scenarios.Count)
        {
            return;
        }

        int idx = _selectedScenarioIndex;
        Scenarios[idx] = transform(Scenarios[idx]);
    }

    private void OnConfigChanged(AppConfig cfg) => _marshalToUi(() => LoadFromConfig(cfg));

    private void LoadFromConfig(AppConfig cfg)
    {
        if (_disposed)
        {
            return;
        }

        _isSyncing = true;
        try
        {
            Scenarios.Clear();
            foreach (ScenarioProfile s in cfg.Scenarios)
            {
                Scenarios.Add(s with { LinkedExecutables = [.. s.LinkedExecutables] });
            }

            RefreshRateOptions.Clear();
            RefreshRateOptions.Add(new RefreshRateOption(null, "Default (Follow Global/Windows)"));
            foreach (int hz in _host.DisplayController.GetSupportedRefreshRates().OrderBy(x => x))
            {
                RefreshRateOptions.Add(new RefreshRateOption(hz, $"{hz} Hz"));
            }

            ShowModeOsd = cfg.Global.ShowModeOsd;
            Auto60HzOnBattery = cfg.Global.Auto60HzOnBattery;
            UsbPowerOffCharging = cfg.Global.UsbPowerOffCharging;
            BootAnimationSound = cfg.Global.BootAnimationSound;
            KeyboardTimeout30s = cfg.Global.KeyboardTimeout30s;
            LcdOverdrive = cfg.Global.LcdOverdrive;
            PredatorKeyReadout = $"MakeCode 0x{cfg.Global.PredatorKeyMakeCode:X4} · Flags 0x{cfg.Global.PredatorKeyFlags:X4} (E0 Hardware Trigger)";

            _selectedScenarioIndex = Scenarios.Count > 0 ? Math.Clamp(_selectedScenarioIndex, 0, Scenarios.Count - 1) : -1;
            OnPropertyChanged(nameof(SelectedScenarioIndex));
            LoadSelectedScenarioFields();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void LoadSelectedScenarioFields()
    {
        _isSyncing = true;
        try
        {
            if (_selectedScenarioIndex < 0 || _selectedScenarioIndex >= Scenarios.Count)
            {
                ScenarioName = string.Empty;
                LinkedExecutables.Clear();
                return;
            }

            ScenarioProfile s = Scenarios[_selectedScenarioIndex];
            ScenarioName = s.Name;
            AcMode = s.AcMode;
            DcMode = s.DcMode;
            RefreshRateOverrideHz = s.RefreshRateOverrideHz;
            OnPropertyChanged(nameof(SelectedRefreshOption));
            LockWindowsKey = s.LockWindowsKey;

            LinkedExecutables.Clear();
            foreach (string exe in s.LinkedExecutables)
            {
                LinkedExecutables.Add(exe);
            }
        }
        finally
        {
            _isSyncing = false;
        }
    }
}
