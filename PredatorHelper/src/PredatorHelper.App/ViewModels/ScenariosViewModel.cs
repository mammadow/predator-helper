using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

public sealed class ScenariosViewModel : EditorViewModelBase, IDisposable, IConfirmingViewModel
{
    private static readonly string[] Tracked =
    [
        nameof(ScenarioName),
        nameof(AcMode),
        nameof(DcMode),
        nameof(RefreshRateOverrideHz),
        nameof(LockWindowsKey),
        nameof(ShowModeOsd),
        nameof(Auto60HzOnBattery),
        nameof(UsbPowerOffCharging),
        nameof(BootAnimationSound),
        nameof(KeyboardTimeout30s),
        nameof(LcdOverdrive),
    ];

    // Background/system processes that are never useful as scenario triggers.
    private static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system.exe", "idle.exe", "registry.exe", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe",
        "services.exe", "lsass.exe", "svchost.exe", "fontdrvhost.exe", "dwm.exe", "explorer.exe",
        "sihost.exe", "taskhostw.exe", "ctfmon.exe", "conhost.exe", "runtimebroker.exe", "dllhost.exe",
        "searchhost.exe", "startmenuexperiencehost.exe", "shellexperiencehost.exe", "textinputhost.exe",
        "audiodg.exe", "spoolsv.exe", "wudfhost.exe", "memory compression.exe", "securityhealthservice.exe",
        "smartscreen.exe", "lsaiso.exe", "msmpeng.exe", "nissrv.exe", "searchindexer.exe", "wmiprvse.exe",
        "applicationframehost.exe", "systemsettings.exe", "predatorhelper.exe",
    };

    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private bool _disposed;
    private bool _replacingItem;

    private int _selectedScenarioIndex;
    private string _scenarioName = string.Empty;
    private ThermalMode _acMode = ThermalMode.Balanced;
    private ThermalMode _dcMode = ThermalMode.Balanced;
    private int? _refreshRateOverrideHz;
    private bool _lockWindowsKey;
    private string _newExecutableName = string.Empty;
    private int _selectedExecutableIndex = -1;
    private string _activeScenarioId = string.Empty;
    private string _activeScenarioSummary = string.Empty;

    private bool _showModeOsd = true;
    private bool _auto60HzOnBattery = true;
    private bool _usbPowerOffCharging;
    private bool _bootAnimationSound = true;
    private bool _keyboardTimeout30s = true;
    private bool _lcdOverdrive = true;
    private string _predatorKeyReadout = "MakeCode 0x0075 · E0 Flag (0x0002)";

    public ScenariosViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null, Action? checkForUpdates = null)
        : base(Tracked)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        CheckForUpdatesCommand = new RelayCommand(() => checkForUpdates?.Invoke(), () => checkForUpdates is not null);

        ThermalModes = [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];
        DcThermalModes = [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance];

        AddScenarioCommand = new RelayCommand(AddScenario);
        DuplicateScenarioCommand = new RelayCommand(DuplicateSelectedScenario, () => HasSelection);
        DeleteSelectedScenarioCommand = new RelayCommand(() => _ = DeleteSelectedScenario(), () => Scenarios.Count > 1 && HasSelection);
        MoveScenarioUpCommand = new RelayCommand(() => MoveSelectedScenario(-1), () => HasSelection && _selectedScenarioIndex > 0);
        MoveScenarioDownCommand = new RelayCommand(() => MoveSelectedScenario(1), () => HasSelection && _selectedScenarioIndex < Scenarios.Count - 1);
        AddExecutableCommand = new RelayCommand(AddExecutable);
        RemoveExecutableCommand = new RelayCommand(RemoveSelectedExecutable, () => _selectedExecutableIndex >= 0);
        RefreshRunningAppsCommand = new RelayCommand(RefreshRunningApps);
        SaveScenariosCommand = new RelayCommand(() => _ = SaveAsync());
        SaveAllCommand = SaveScenariosCommand;
        UseSelectedNowCommand = new RelayCommand(() => _ = UseSelectedScenarioNowAsync(), () => HasSelection);

        Scenarios.CollectionChanged += (_, _) => RaiseListCommands();

        _host.ConfigChanged += OnConfigChanged;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;
        ReloadFromRuntime();
        UpdateActiveScenario();
    }

    public Func<ConfirmationRequest, bool>? Confirm { get; set; }

    public IReadOnlyList<ThermalMode> ThermalModes { get; }
    public IReadOnlyList<ThermalMode> DcThermalModes { get; }
    public ObservableCollection<ScenarioProfile> Scenarios { get; } = [];
    public ObservableCollection<string> LinkedExecutables { get; } = [];
    public ObservableCollection<RefreshRateOption> RefreshRateOptions { get; } = [];
    public ObservableCollection<string> RunningApps { get; } = [];

    public RelayCommand AddScenarioCommand { get; }
    public RelayCommand DuplicateScenarioCommand { get; }
    public RelayCommand DeleteSelectedScenarioCommand { get; }
    public RelayCommand MoveScenarioUpCommand { get; }
    public RelayCommand MoveScenarioDownCommand { get; }
    public RelayCommand AddExecutableCommand { get; }
    public RelayCommand RemoveExecutableCommand { get; }
    public RelayCommand RefreshRunningAppsCommand { get; }
    public RelayCommand SaveScenariosCommand { get; }
    public RelayCommand SaveAllCommand { get; }
    public RelayCommand UseSelectedNowCommand { get; }
    public RelayCommand CheckForUpdatesCommand { get; }

    public string AppVersionText { get; } = $"PredatorHelper {AppInfo.DisplayVersion}";

    public bool HasSelection => _selectedScenarioIndex >= 0 && _selectedScenarioIndex < Scenarios.Count;

    public int SelectedScenarioIndex
    {
        get => _selectedScenarioIndex;
        set
        {
            // While an edited scenario record is being swapped in place, the ListBox briefly reports
            // "no selection". Ignore that so the editor doesn't jump back to the first scenario.
            if (_replacingItem || (value < 0 && Scenarios.Count > 0))
            {
                return;
            }

            int clamped = Scenarios.Count == 0 ? -1 : Math.Clamp(value, 0, Scenarios.Count - 1);
            if (SetProperty(ref _selectedScenarioIndex, clamped))
            {
                LoadSelectedScenarioFields();
                RaiseListCommands();
            }
        }
    }

    /// <summary>Id of the scenario the engine is running right now (base or auto-matched by an app).</summary>
    public string ActiveScenarioId
    {
        get => _activeScenarioId;
        private set => SetProperty(ref _activeScenarioId, value);
    }

    public string ActiveScenarioSummary
    {
        get => _activeScenarioSummary;
        private set => SetProperty(ref _activeScenarioSummary, value);
    }

    public string ScenarioName
    {
        get => _scenarioName;
        set
        {
            if (SetProperty(ref _scenarioName, value) && !IsLoading)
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
            if (SetProperty(ref _acMode, value) && !IsLoading)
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
            if (SetProperty(ref _dcMode, value) && !IsLoading)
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
                if (!IsLoading)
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
            if (value is null)
            {
                return;
            }

            if (_refreshRateOverrideHz != value.Hz)
            {
                RefreshRateOverrideHz = value.Hz;
            }
        }
    }

    public bool LockWindowsKey
    {
        get => _lockWindowsKey;
        set
        {
            if (SetProperty(ref _lockWindowsKey, value) && !IsLoading)
            {
                UpdateCurrentScenario(s => s with { LockWindowsKey = value });
            }
        }
    }

    public string NewExecutableName { get => _newExecutableName; set => SetProperty(ref _newExecutableName, value); }

    public int SelectedExecutableIndex
    {
        get => _selectedExecutableIndex;
        set
        {
            if (SetProperty(ref _selectedExecutableIndex, value))
            {
                RemoveExecutableCommand.RaiseCanExecuteChanged();
            }
        }
    }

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

    public HardwareResult DeleteSelectedScenario()
    {
        if (Scenarios.Count <= 1)
        {
            const string msg = "You can't delete the last scenario. At least one is required.";
            SetStatus(msg, StatusKind.Warning);
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, msg);
        }

        if (!HasSelection)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "No scenario selected.");
        }

        ScenarioProfile target = Scenarios[_selectedScenarioIndex];
        bool confirmed = UserPrompt.Ask(Confirm, new ConfirmationRequest(
            "Delete scenario?",
            $"Delete \"{target.Name}\"? Its mode, lighting, fan and app-trigger settings will be removed when you save.",
            "Delete",
            IsDestructive: true));
        if (!confirmed)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "Cancelled.");
        }

        int removed = _selectedScenarioIndex;
        Scenarios.RemoveAt(removed);
        _selectedScenarioIndex = -1;
        SelectedScenarioIndex = Math.Clamp(removed, 0, Scenarios.Count - 1);
        MarkDirty();
        SetStatus($"Removed \"{target.Name}\". Click Save & Apply to keep this change.", StatusKind.Info);
        return HardwareResult.Ok();
    }

    public override async Task<bool> SaveAllAsync() => (await SaveAsync()).IsOk;

    public async Task<HardwareResult> SaveAsync(CancellationToken ct = default)
    {
        if (Scenarios.Count == 0)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "At least one scenario must exist.");
        }

        List<ScenarioProfile> scenarios = [.. Scenarios];
        bool showOsd = ShowModeOsd, auto60 = Auto60HzOnBattery, usbOff = UsbPowerOffCharging;
        bool bootSound = BootAnimationSound, kbTimeout = KeyboardTimeout30s, overdrive = LcdOverdrive;

        MarkClean();

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(current =>
        {
            string activeBaseId = scenarios.Any(s => string.Equals(s.Id, current.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
                ? current.ActiveBaseScenarioId
                : scenarios[0].Id;

            // Only merge the fields this editor owns into the latest records, so fan, lighting and OC
            // changes made in other windows (or the popup) while this editor was dirty survive the save.
            List<ScenarioProfile> merged = scenarios
                .Select(edited =>
                {
                    ScenarioProfile? latest = current.Scenarios.FirstOrDefault(s => string.Equals(s.Id, edited.Id, StringComparison.OrdinalIgnoreCase));
                    return latest is null
                        ? edited
                        : latest with
                        {
                            Name = edited.Name,
                            AcMode = edited.AcMode,
                            DcMode = edited.DcMode,
                            RefreshRateOverrideHz = edited.RefreshRateOverrideHz,
                            LockWindowsKey = edited.LockWindowsKey,
                            LinkedExecutables = [.. edited.LinkedExecutables],
                        };
                })
                .ToList();

            return current with
            {
                ActiveBaseScenarioId = activeBaseId,
                Global = current.Global with
                {
                    ShowModeOsd = showOsd,
                    Auto60HzOnBattery = auto60,
                    UsbPowerOffCharging = usbOff,
                    BootAnimationSound = bootSound,
                    KeyboardTimeout30s = kbTimeout,
                    LcdOverdrive = overdrive,
                },
                Scenarios = merged,
            };
        }, ct);

        _marshalToUi(() =>
        {
            if (!res.IsOk)
            {
                MarkDirty();
            }

            SetStatus(res, "Scenarios and settings saved and applied.", "Failed saving scenarios.");
        });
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
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
    }

    /// <summary>Adds an executable chosen from a file dialog (full path or bare name).</summary>
    public void AddExecutableFromPath(string path) => AddExecutableByName(path);

    internal async Task<HardwareResult> UseSelectedScenarioNowAsync()
    {
        if (!HasSelection)
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, "No scenario selected.");
        }

        ScenarioProfile target = Scenarios[_selectedScenarioIndex];
        if (HasUnsavedChanges)
        {
            HardwareResult saved = await SaveAsync();
            if (!saved.IsOk)
            {
                return saved;
            }
        }

        HardwareResult res = await _host.ScenarioEngine.SelectBaseScenarioAsync(target.Id);
        if (res.IsOk)
        {
            AppConfig cfg = _host.CurrentConfig;
            if (!string.Equals(cfg.ActiveBaseScenarioId, target.Id, StringComparison.OrdinalIgnoreCase))
            {
                res = await _host.UpdateAndApplyConfigAsync(c => c with { ActiveBaseScenarioId = target.Id });
            }
        }

        ActiveRuntimeState state = _host.ScenarioEngine.State;
        bool overriddenByApp = res.IsOk && state.IsAutoMatchedScenario &&
            !string.Equals(state.ActiveScenarioId, target.Id, StringComparison.OrdinalIgnoreCase);
        _marshalToUi(() =>
        {
            if (overriddenByApp)
            {
                // A running linked app keeps its own scenario active; the new base applies once it closes.
                string appScenario = Scenarios.FirstOrDefault(s => string.Equals(s.Id, state.ActiveScenarioId, StringComparison.OrdinalIgnoreCase))?.Name
                    ?? state.ActiveScenarioId;
                SetStatus($"\"{target.Name}\" is now the default. \"{appScenario}\" stays active while its linked app is running.", StatusKind.Warning);
            }
            else
            {
                SetStatus(res, $"\"{target.Name}\" is now the active scenario.");
            }
        });
        return res;
    }

    private void AddScenario()
    {
        ScenarioProfile template = HasSelection
            ? Scenarios[_selectedScenarioIndex]
            : AppConfig.CreateDefault().Scenarios[0];

        string uniqueId = $"custom-{Guid.NewGuid():N}"[..15];
        ScenarioProfile created = template with
        {
            Id = uniqueId,
            Name = UniqueName("New scenario"),
            LinkedExecutables = [],
        };

        Scenarios.Add(created);
        SelectedScenarioIndex = Scenarios.Count - 1;
        MarkDirty();
        SetStatus($"Added \"{created.Name}\" (copied from the selected scenario). Rename it, then Save & Apply.", StatusKind.Info);
    }

    private void DuplicateSelectedScenario()
    {
        if (!HasSelection)
        {
            return;
        }

        ScenarioProfile src = Scenarios[_selectedScenarioIndex];
        string uniqueId = $"copy-{Guid.NewGuid():N}"[..13];
        ScenarioProfile copy = src with
        {
            Id = uniqueId,
            Name = UniqueName($"{src.Name} copy"),
            LinkedExecutables = [],
        };

        Scenarios.Insert(_selectedScenarioIndex + 1, copy);
        SelectedScenarioIndex = _selectedScenarioIndex + 1;
        MarkDirty();
        SetStatus($"Duplicated \"{src.Name}\". App triggers aren't copied, so the two don't compete.", StatusKind.Info);
    }

    private string UniqueName(string baseName)
    {
        string candidate = baseName;
        int n = 2;
        while (Scenarios.Any(s => string.Equals(s.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseName} {n++}";
        }

        return candidate;
    }

    private void MoveSelectedScenario(int delta)
    {
        int oldIndex = _selectedScenarioIndex;
        int newIndex = oldIndex + delta;
        if (oldIndex < 0 || oldIndex >= Scenarios.Count || newIndex < 0 || newIndex >= Scenarios.Count)
        {
            return;
        }

        _replacingItem = true;
        try
        {
            Scenarios.Move(oldIndex, newIndex);
        }
        finally
        {
            _replacingItem = false;
        }

        _selectedScenarioIndex = newIndex;
        OnPropertyChanged(nameof(SelectedScenarioIndex));
        RaiseListCommands();
        MarkDirty();
    }

    private void AddExecutable() => AddExecutableByName(NewExecutableName);

    private void AddExecutableByName(string? input)
    {
        string raw = (input ?? string.Empty).Trim().Trim('"');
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

        if (LinkedExecutables.Any(x => string.Equals(x, fileName, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"{fileName} is already linked to this scenario.", StatusKind.Info);
        }
        else
        {
            string? owner = Scenarios
                .Where((s, i) => i != _selectedScenarioIndex)
                .FirstOrDefault(s => s.LinkedExecutables.Any(e => string.Equals(e, fileName, StringComparison.OrdinalIgnoreCase)))
                ?.Name;

            LinkedExecutables.Add(fileName);
            SyncLinkedExecutablesToCurrentScenario();
            SetStatus(
                owner is null
                    ? $"Linked {fileName}. This scenario turns on while it runs."
                    : $"Linked {fileName}. It's also linked to \"{owner}\"; the one higher in the list wins.",
                owner is null ? StatusKind.Info : StatusKind.Warning);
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

    private void RefreshRunningApps()
    {
        IReadOnlySet<string> names;
        try
        {
            names = _host.ProcessProvider.GetRunningProcessNames();
        }
        catch (Exception ex)
        {
            SetStatus($"Couldn't list running apps: {ex.Message}", StatusKind.Error);
            return;
        }

        RunningApps.Clear();
        // The provider reports bare process names ("explorer"); list them the way linked apps are
        // stored ("explorer.exe") so the ignore list matches and picking one links the right file.
        foreach (string name in names
                     .Select(n => WindowsProcessSnapshotProvider.NormalizeExecutableName(n))
                     .Where(n => !string.IsNullOrWhiteSpace(n))
                     .Select(n => n.ToLowerInvariant() + ".exe")
                     .Where(n => !IgnoredProcesses.Contains(n))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            RunningApps.Add(name);
        }
    }

    private void SyncLinkedExecutablesToCurrentScenario()
    {
        List<string> snapshot = [.. LinkedExecutables];
        UpdateCurrentScenario(s => s with { LinkedExecutables = snapshot });
    }

    private void UpdateCurrentScenario(Func<ScenarioProfile, ScenarioProfile> transform)
    {
        if (!HasSelection)
        {
            return;
        }

        int idx = _selectedScenarioIndex;
        _replacingItem = true;
        try
        {
            Scenarios[idx] = transform(Scenarios[idx]);
        }
        finally
        {
            _replacingItem = false;
        }

        // Re-assert the selection the ListBox dropped while the item was replaced.
        OnPropertyChanged(nameof(SelectedScenarioIndex));
        MarkDirty();
    }

    private void RaiseListCommands()
    {
        OnPropertyChanged(nameof(HasSelection));
        DuplicateScenarioCommand.RaiseCanExecuteChanged();
        DeleteSelectedScenarioCommand.RaiseCanExecuteChanged();
        MoveScenarioUpCommand.RaiseCanExecuteChanged();
        MoveScenarioDownCommand.RaiseCanExecuteChanged();
        UseSelectedNowCommand.RaiseCanExecuteChanged();
    }

    private void OnConfigChanged(AppConfig _) => _marshalToUi(() =>
    {
        OnExternalConfigChanged();
        UpdateActiveScenario();
    });

    private void OnScenarioStateChanged(ActiveRuntimeState _) => _marshalToUi(UpdateActiveScenario);

    private void UpdateActiveScenario()
    {
        if (_disposed)
        {
            return;
        }

        ActiveRuntimeState state = _host.ScenarioEngine.State;
        ActiveScenarioId = state.ActiveScenarioId;
        string name = _host.CurrentConfig.Scenarios
            .FirstOrDefault(s => string.Equals(s.Id, state.ActiveScenarioId, StringComparison.OrdinalIgnoreCase))?.Name
            ?? state.ActiveScenarioId;
        ActiveScenarioSummary = state.IsAutoMatchedScenario
            ? $"Active now: {name} (turned on automatically by a running app)"
            : $"Active now: {name}";
    }

    protected override void ReloadFromRuntime()
    {
        if (_disposed)
        {
            return;
        }

        AppConfig cfg = _host.CurrentConfig;
        string? selectedId = HasSelection ? Scenarios[_selectedScenarioIndex].Id : null;

        using (BeginLoad())
        {
            _replacingItem = true;
            try
            {
                Scenarios.Clear();
                foreach (ScenarioProfile s in cfg.Scenarios)
                {
                    Scenarios.Add(s with { LinkedExecutables = [.. s.LinkedExecutables] });
                }
            }
            finally
            {
                _replacingItem = false;
            }

            RefreshRateOptions.Clear();
            RefreshRateOptions.Add(new RefreshRateOption(null, "Don't change"));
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

            int byId = selectedId is null
                ? -1
                : Scenarios.Select((s, i) => (s, i)).FirstOrDefault(t => string.Equals(t.s.Id, selectedId, StringComparison.OrdinalIgnoreCase), (null!, -1)).Item2;
            _selectedScenarioIndex = Scenarios.Count == 0
                ? -1
                : byId >= 0 ? byId : Math.Clamp(_selectedScenarioIndex, 0, Scenarios.Count - 1);
            OnPropertyChanged(nameof(SelectedScenarioIndex));
            LoadSelectedScenarioFields();
        }

        RaiseListCommands();
        MarkClean();
    }

    private void LoadSelectedScenarioFields()
    {
        using (BeginLoad())
        {
            if (!HasSelection)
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

            SelectedExecutableIndex = -1;
        }
    }
}
