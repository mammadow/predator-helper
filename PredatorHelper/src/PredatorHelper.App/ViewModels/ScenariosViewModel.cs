using System.Collections.ObjectModel;
using System.IO;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

public sealed record GpuModeOption(GpuOperatingMode Mode, string Label)
{
    public override string ToString() => Label;
}

public sealed record ModeKeyBehaviorOption(ModeKeyBehavior Behavior, string Label)
{
    public override string ToString() => Label;
}

public sealed record OverlayCornerOption(OverlayCorner Corner, string Label)
{
    public override string ToString() => Label;
}

public sealed record OverlayLayoutOption(OverlayLayout Layout, string Label)
{
    public override string ToString() => Label;
}

public sealed record OverlaySizeOption(OverlaySize Size, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A DTS:X Ultra sound mode for a scenario; a null preset leaves the sound mode alone.</summary>
public sealed record AudioPresetOption(AudioPreset? Preset, string Label)
{
    public override string ToString() => Label;
}

public sealed class ScenariosViewModel : EditorViewModelBase, IDisposable, IConfirmingViewModel
{
    private static readonly string[] Tracked =
    [
        nameof(ScenarioName),
        nameof(AcMode),
        nameof(DcMode),
        nameof(RefreshRateOverrideHz),
        nameof(LockWindowsKey),
        nameof(SelectedAudioPresetOption),
        nameof(ShowModeOsd),
        nameof(Auto60HzOnBattery),
        nameof(UsbPowerOffCharging),
        nameof(BootAnimationSound),
        nameof(KeyboardTimeout30s),
        nameof(LcdOverdrive),
        nameof(UsbChargingCutoffPercent),
        nameof(SelectedGpuModeOption),
        nameof(ModeKeyBehavior),
        nameof(OverlayHotkeyEnabled),
        nameof(OverlayShowFps),
        nameof(OverlayShowSsd),
        nameof(OverlayCorner),
        nameof(OverlayOpacityPercent),
        nameof(OverlayLayout),
        nameof(OverlaySize),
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

    private const int DefaultUsbCutoffPercent = 30;
    private const byte KeyboardTimeoutSeconds = 30;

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
    private AudioPreset? _audioPreset;
    private bool _isAudioPresetAvailable;
    private string _audioPresetNote = "Checking DTS:X Ultra…";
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
    private int _usbChargingCutoffPercent = DefaultUsbCutoffPercent;
    private GpuOperatingMode? _gpuMode;
    private bool _isUsbChargingAvailable;
    private bool _isLcdOverdriveAvailable;
    private bool _isKeyboardTimeoutAvailable;
    private bool _isBootSoundAvailable;
    private bool _isGpuModeAvailable;
    private string _gpuModeNote = string.Empty;
    private string _firmwareNote = string.Empty;
    private ModeKeyBehavior _modeKeyBehavior = ModeKeyBehavior.CycleModes;
    private string _modeKeyNote = string.Empty;
    private bool _overlayHotkeyEnabled = true;
    private bool _overlayShowFps = true;
    private bool _overlayShowSsd;
    private OverlayCorner _overlayCorner = OverlayCorner.TopLeft;
    private int _overlayOpacityPercent = GlobalHardwareConfig.DefaultOverlayOpacityPercent;
    private OverlayLayout _overlayLayout = OverlayLayout.Full;
    private OverlaySize _overlaySize = OverlaySize.Normal;
    private string _overlayNote = string.Empty;
    private string _predatorKeyReadout = "MakeCode 0x0075 · E0 Flag (0x0002)";

    public ScenariosViewModel(
        AppRuntimeHost host,
        Action<Action>? marshalToUi = null,
        Action? checkForUpdates = null,
        Action? toggleOverlay = null)
        : base(Tracked)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);
        CheckForUpdatesCommand = new RelayCommand(() => checkForUpdates?.Invoke(), () => checkForUpdates is not null);
        ToggleOverlayCommand = new RelayCommand(() => toggleOverlay?.Invoke(), () => toggleOverlay is not null);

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
        _host.FirmwareSettingsChanged += OnFirmwareSettingsChanged;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;
        ReloadFromRuntime();
        UpdateActiveScenario();
        _ = RefreshAudioStatusAsync();
    }

    public Func<ConfirmationRequest, bool>? Confirm { get; set; }

    public IReadOnlyList<ThermalMode> ThermalModes { get; }
    public IReadOnlyList<ThermalMode> DcThermalModes { get; }
    public ObservableCollection<ScenarioProfile> Scenarios { get; } = [];
    public ObservableCollection<string> LinkedExecutables { get; } = [];
    public ObservableCollection<RefreshRateOption> RefreshRateOptions { get; } = [];
    public ObservableCollection<string> RunningApps { get; } = [];
    public ObservableCollection<GpuModeOption> GpuModeOptions { get; } = [];

    public IReadOnlyList<AudioPresetOption> AudioPresetOptions { get; } =
    [
        new(null, "Don't change"),
        .. AudioPresetExtensions.All.Select(p => new AudioPresetOption(p, p.ToDisplayName())),
    ];
    public IReadOnlyList<int> UsbCutoffOptions { get; } = [.. AcerFirmwareSettings.UsbCutoffPercents.Select(p => (int)p)];

    /// <summary>The same two choices as PredatorSense's "Mode switch key behavior".</summary>
    public IReadOnlyList<ModeKeyBehaviorOption> ModeKeyBehaviorOptions { get; } =
    [
        new(ModeKeyBehavior.CycleModes, "Mode Cycle Switching"),
        new(ModeKeyBehavior.TurboToggle, "Turbo On/Off"),
    ];

    public IReadOnlyList<OverlayCornerOption> OverlayCornerOptions { get; } =
    [
        new(OverlayCorner.TopLeft, "Top left"),
        new(OverlayCorner.TopRight, "Top right"),
        new(OverlayCorner.BottomLeft, "Bottom left"),
        new(OverlayCorner.BottomRight, "Bottom right"),
    ];

    public IReadOnlyList<OverlayLayoutOption> OverlayLayoutOptions { get; } =
    [
        new(OverlayLayout.Full, "Full card"),
        new(OverlayLayout.Compact, "Compact strip"),
    ];

    public IReadOnlyList<OverlaySizeOption> OverlaySizeOptions { get; } =
    [
        new(OverlaySize.Small, "Small"),
        new(OverlaySize.Normal, "Normal"),
        new(OverlaySize.Large, "Large"),
    ];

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

    /// <summary>Shows or hides the overlay so its saved look can be checked without a game.</summary>
    public RelayCommand ToggleOverlayCommand { get; }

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

    public AudioPresetOption SelectedAudioPresetOption
    {
        get => AudioPresetOptions.FirstOrDefault(o => o.Preset == _audioPreset) ?? AudioPresetOptions[0];
        set
        {
            if (value is null || value.Preset == _audioPreset)
            {
                return;
            }

            _audioPreset = value.Preset;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAudioPresetEditable));
            if (!IsLoading)
            {
                UpdateCurrentScenario(s => s with { AudioPreset = value.Preset });
            }
        }
    }

    /// <summary>True when DTS:X Ultra answered, so a sound mode can be switched.</summary>
    public bool IsAudioPresetAvailable
    {
        get => _isAudioPresetAvailable;
        private set
        {
            if (SetProperty(ref _isAudioPresetAvailable, value))
            {
                OnPropertyChanged(nameof(IsAudioPresetEditable));
            }
        }
    }

    /// <summary>Greyed out without DTS, unless a preset is set and the user may want to clear it.</summary>
    public bool IsAudioPresetEditable => _isAudioPresetAvailable || _audioPreset is not null;

    /// <summary>The current DTS sound mode and where presets apply, or why they can't be used.</summary>
    public string AudioPresetNote { get => _audioPresetNote; private set => SetProperty(ref _audioPresetNote, value); }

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
    public bool UsbPowerOffCharging
    {
        get => _usbPowerOffCharging;
        set
        {
            if (SetProperty(ref _usbPowerOffCharging, value))
            {
                OnPropertyChanged(nameof(IsUsbCutoffEnabled));
            }
        }
    }

    /// <summary>Battery level (10/20/30 %) at which the firmware stops charging USB devices while off.</summary>
    public int UsbChargingCutoffPercent { get => _usbChargingCutoffPercent; set => SetProperty(ref _usbChargingCutoffPercent, value); }

    public GpuModeOption? SelectedGpuModeOption
    {
        get => GpuModeOptions.FirstOrDefault(o => o.Mode == _gpuMode);
        set
        {
            if (value is not null && value.Mode != _gpuMode)
            {
                _gpuMode = value.Mode;
                OnPropertyChanged();
            }
        }
    }

    // Each firmware switch is greyed out when the laptop doesn't answer for it (not an Acer gaming laptop,
    // no admin rights, or a BIOS that lacks the feature).
    public bool IsUsbChargingAvailable { get => _isUsbChargingAvailable; private set { if (SetProperty(ref _isUsbChargingAvailable, value)) OnPropertyChanged(nameof(IsUsbCutoffEnabled)); } }
    public bool IsUsbCutoffEnabled => _isUsbChargingAvailable && _usbPowerOffCharging;
    public bool IsLcdOverdriveAvailable { get => _isLcdOverdriveAvailable; private set => SetProperty(ref _isLcdOverdriveAvailable, value); }
    public bool IsKeyboardTimeoutAvailable { get => _isKeyboardTimeoutAvailable; private set => SetProperty(ref _isKeyboardTimeoutAvailable, value); }
    public bool IsBootSoundAvailable { get => _isBootSoundAvailable; private set => SetProperty(ref _isBootSoundAvailable, value); }
    public bool IsGpuModeAvailable { get => _isGpuModeAvailable; private set => SetProperty(ref _isGpuModeAvailable, value); }

    /// <summary>Explains that GPU mode changes need a restart, and shows a change that is waiting for one.</summary>
    public string GpuModeNote { get => _gpuModeNote; private set => SetProperty(ref _gpuModeNote, value); }

    /// <summary>Non-empty when some firmware switches could not be read.</summary>
    public string FirmwareNote { get => _firmwareNote; private set => SetProperty(ref _firmwareNote, value); }
    public bool BootAnimationSound { get => _bootAnimationSound; set => SetProperty(ref _bootAnimationSound, value); }

    /// <summary>What a press of the laptop's Mode key does.</summary>
    public ModeKeyBehavior ModeKeyBehavior { get => _modeKeyBehavior; set => SetProperty(ref _modeKeyBehavior, value); }

    /// <summary>Non-empty while Acer's services handle the Mode key, so this setting isn't used.</summary>
    public string ModeKeyNote { get => _modeKeyNote; private set => SetProperty(ref _modeKeyNote, value); }

    /// <summary>Whether Ctrl + Predator key opens the in-game overlay (the tray menu always can).</summary>
    public bool OverlayHotkeyEnabled { get => _overlayHotkeyEnabled; set => SetProperty(ref _overlayHotkeyEnabled, value); }

    /// <summary>Whether the overlay counts the frame rate of the game in front (needs administrator rights).</summary>
    public bool OverlayShowFps { get => _overlayShowFps; set => SetProperty(ref _overlayShowFps, value); }

    /// <summary>Whether the overlay shows the NVMe drives' temperatures.</summary>
    public bool OverlayShowSsd { get => _overlayShowSsd; set => SetProperty(ref _overlayShowSsd, value); }

    public OverlayCorner OverlayCorner { get => _overlayCorner; set => SetProperty(ref _overlayCorner, value); }

    public int OverlayOpacityPercent
    {
        get => _overlayOpacityPercent;
        set => SetProperty(ref _overlayOpacityPercent, Math.Clamp(value, GlobalHardwareConfig.MinOverlayOpacityPercent, 100));
    }

    /// <summary>The full card with every reading, or one line with the frame rate and temperatures.</summary>
    public OverlayLayout OverlayLayout { get => _overlayLayout; set => SetProperty(ref _overlayLayout, value); }

    public OverlaySize OverlaySize { get => _overlaySize; set => SetProperty(ref _overlaySize, value); }

    /// <summary>Non-empty while PredatorSense's own overlay opens on Ctrl + Predator key instead.</summary>
    public string OverlayNote { get => _overlayNote; private set => SetProperty(ref _overlayNote, value); }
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
        ModeKeyBehavior modeKey = ModeKeyBehavior;
        bool overlayHotkey = OverlayHotkeyEnabled, overlayFps = OverlayShowFps, overlaySsd = OverlayShowSsd;
        OverlayCorner overlayCorner = OverlayCorner;
        int overlayOpacity = OverlayOpacityPercent;
        OverlayLayout overlayLayout = OverlayLayout;
        OverlaySize overlaySize = OverlaySize;
        FirmwareSettingsChange firmwareChange = BuildFirmwareChange(_host.CurrentFirmwareSettings);

        MarkClean();

        // The firmware keeps these switches itself; write only the ones that differ from what it reported.
        HardwareResult firmwareRes = firmwareChange.IsEmpty
            ? HardwareResult.Ok()
            : await _host.ApplyFirmwareSettingsAsync(firmwareChange, ct);
        bool gpuModeChanged = firmwareChange.GpuMode is { } requested && _host.PendingGpuMode == requested;

        // Mirror what the firmware now reports into config (it is only a record; the firmware is authoritative).
        FirmwareSettingsSnapshot fw = _host.CurrentFirmwareSettings;
        usbOff = fw.UsbPowerOffCharging.IsOk ? fw.UsbPowerOffCharging.Value.Enabled : usbOff;
        overdrive = fw.LcdOverdrive.IsOk ? fw.LcdOverdrive.Value : overdrive;
        kbTimeout = fw.KeyboardBacklightTimeoutSeconds.IsOk ? fw.KeyboardBacklightTimeoutSeconds.Value > 0 : kbTimeout;
        bootSound = fw.BootAnimationSound.IsOk ? fw.BootAnimationSound.Value : bootSound;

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
                            AudioPreset = edited.AudioPreset,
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
                    ModeKeyBehavior = modeKey,
                    OverlayHotkeyEnabled = overlayHotkey,
                    OverlayShowFps = overlayFps,
                    OverlayShowSsd = overlaySsd,
                    OverlayCorner = overlayCorner,
                    OverlayOpacityPercent = overlayOpacity,
                    OverlayLayout = overlayLayout,
                    OverlaySize = overlaySize,
                },
                Scenarios = merged,
            };
        }, ct);

        _marshalToUi(() =>
        {
            if (!res.IsOk)
            {
                MarkDirty();
                SetStatus(res, string.Empty, "Failed saving scenarios.");
                return;
            }

            if (!firmwareRes.IsOk)
            {
                SetStatus($"Saved, but the laptop didn't accept a switch. {firmwareRes.Message}", StatusKind.Warning);
                return;
            }

            _ = RefreshAudioStatusAsync();

            SetStatus(gpuModeChanged
                ? "Saved. The new GPU mode starts after the next restart."
                : "Scenarios and settings saved and applied.", StatusKind.Success);

            if (gpuModeChanged && firmwareChange.GpuMode is { } mode)
            {
                OfferRestartForGpuMode(mode);
            }
        });
        return res.IsOk ? firmwareRes : res;
    }

    private FirmwareSettingsChange BuildFirmwareChange(FirmwareSettingsSnapshot fw)
    {
        UsbPowerOffChargingState? usb = null;
        if (fw.UsbPowerOffCharging.IsOk)
        {
            UsbPowerOffChargingState current = fw.UsbPowerOffCharging.Value;
            var wanted = new UsbPowerOffChargingState(UsbPowerOffCharging, (byte)UsbChargingCutoffPercent);
            if (current.Enabled != wanted.Enabled || (wanted.Enabled && current.BatteryCutoffPercent != wanted.BatteryCutoffPercent))
            {
                usb = wanted;
            }
        }

        return new FirmwareSettingsChange(
            UsbPowerOffCharging: usb,
            LcdOverdrive: fw.LcdOverdrive.IsOk && fw.LcdOverdrive.Value != LcdOverdrive ? LcdOverdrive : null,
            KeyboardBacklightTimeoutSeconds: fw.KeyboardBacklightTimeoutSeconds.IsOk && (fw.KeyboardBacklightTimeoutSeconds.Value > 0) != KeyboardTimeout30s
                ? (KeyboardTimeout30s ? KeyboardTimeoutSeconds : (byte)0)
                : null,
            BootAnimationSound: fw.BootAnimationSound.IsOk && fw.BootAnimationSound.Value != BootAnimationSound ? BootAnimationSound : null,
            GpuMode: fw.GpuMode.IsOk && _gpuMode is { } mode && mode != fw.GpuMode.Value ? mode : null);
    }

    private void OfferRestartForGpuMode(GpuOperatingMode mode)
    {
        string typeCWarning = mode == GpuOperatingMode.AutomaticSelection
            ? string.Empty
            : "\n\nA display connected to the Type-C port may not work in this mode.";

        // Only restart when a real dialog asked and the user agreed; headless callers never restart.
        bool restart = Confirm is not null && Confirm(new ConfirmationRequest(
            "Restart to switch GPU mode?",
            $"The laptop switches to {mode.ToDisplayName()} at the next restart.{typeCWarning}\n\nSave your work and close other programs before restarting now.",
            "Restart now",
            IsDestructive: true,
            CancelLabel: "Later"));
        if (!restart)
        {
            return;
        }

        HardwareResult res = _host.RestartWindows();
        if (!res.IsOk)
        {
            SetStatus($"Couldn't restart Windows: {res.Message}", StatusKind.Error);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _host.ConfigChanged -= OnConfigChanged;
        _host.FirmwareSettingsChanged -= OnFirmwareSettingsChanged;
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
    }

    /// <summary>
    /// Asks DTS for its current sound mode off the UI thread (the DTS service is a separate process and may be
    /// slow or stopped) and shows the answer next to the preset choice.
    /// </summary>
    internal async Task RefreshAudioStatusAsync()
    {
        IAudioPresetController dts = _host.AudioPresets;
        (HardwareResult<AudioPreset> current, HardwareResult<bool> onOutput) = await Task.Run(() =>
        {
            HardwareResult<AudioPreset> preset = dts.GetPreset();
            return (preset, preset.IsOk ? dts.IsOnDefaultOutput() : HardwareResult<bool>.Fail(preset.Status, preset.Message));
        }).ConfigureAwait(false);

        _marshalToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsAudioPresetAvailable = current.IsOk;
            AudioPresetNote = DescribeAudioStatus(current, onOutput);
        });
    }

    internal static string DescribeAudioStatus(HardwareResult<AudioPreset> current, HardwareResult<bool> onOutput)
    {
        if (!current.IsOk)
        {
            return string.IsNullOrWhiteSpace(current.Message)
                ? "DTS:X Ultra didn't answer, so the sound mode can't be changed."
                : current.Message;
        }

        string now = $"DTS:X Ultra is on {current.Value.ToDisplayName()} now.";
        return onOutput.IsOk && !onOutput.Value
            ? $"{now} The sound output in use (HDMI, USB or Bluetooth) doesn't go through DTS, so presets only change the built-in speakers and headphone jack."
            : $"{now} Presets change the built-in speakers and headphone jack, not HDMI, USB or Bluetooth audio.";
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

    private void OnFirmwareSettingsChanged(FirmwareSettingsSnapshot _) => _marshalToUi(() =>
    {
        // Keep the user's unsaved switch edits; otherwise show what the firmware now reports.
        if (_disposed || HasUnsavedChanges)
        {
            return;
        }

        using (BeginLoad())
        {
            LoadFirmwareFields(_host.CurrentConfig);
        }
    });

    /// <summary>
    /// Shows the firmware's own state for each switch. A switch the firmware didn't answer for keeps the
    /// value last saved in config and is greyed out.
    /// </summary>
    private void LoadFirmwareFields(AppConfig cfg)
    {
        FirmwareSettingsSnapshot fw = _host.CurrentFirmwareSettings;

        IsUsbChargingAvailable = fw.UsbPowerOffCharging.IsOk;
        UsbPowerOffCharging = fw.UsbPowerOffCharging.IsOk ? fw.UsbPowerOffCharging.Value.Enabled : cfg.Global.UsbPowerOffCharging;
        UsbChargingCutoffPercent = fw.UsbPowerOffCharging.IsOk && UsbCutoffOptions.Contains(fw.UsbPowerOffCharging.Value.BatteryCutoffPercent)
            ? fw.UsbPowerOffCharging.Value.BatteryCutoffPercent
            : DefaultUsbCutoffPercent;

        IsLcdOverdriveAvailable = fw.LcdOverdrive.IsOk;
        LcdOverdrive = fw.LcdOverdrive.IsOk ? fw.LcdOverdrive.Value : cfg.Global.LcdOverdrive;

        IsKeyboardTimeoutAvailable = fw.KeyboardBacklightTimeoutSeconds.IsOk;
        KeyboardTimeout30s = fw.KeyboardBacklightTimeoutSeconds.IsOk
            ? fw.KeyboardBacklightTimeoutSeconds.Value > 0
            : cfg.Global.KeyboardTimeout30s;

        IsBootSoundAvailable = fw.BootAnimationSound.IsOk;
        BootAnimationSound = fw.BootAnimationSound.IsOk ? fw.BootAnimationSound.Value : cfg.Global.BootAnimationSound;

        IReadOnlyList<GpuOperatingMode> modes = fw.SupportedGpuModes.IsOk && fw.SupportedGpuModes.Value!.Count > 0
            ? fw.SupportedGpuModes.Value
            : Enum.GetValues<GpuOperatingMode>();
        GpuModeOptions.Clear();
        foreach (GpuOperatingMode mode in modes)
        {
            GpuModeOptions.Add(new GpuModeOption(mode, mode.ToDisplayName()));
        }

        IsGpuModeAvailable = fw.GpuMode.IsOk;
        _gpuMode = fw.GpuMode.IsOk ? fw.GpuMode.Value : null;
        OnPropertyChanged(nameof(SelectedGpuModeOption));

        HardwareResult<GpuOperatingMode> active = _host.ActiveGpuMode;
        GpuModeNote = _host.PendingGpuMode is { } pending && active.IsOk
            ? $"Running in {active.Value.ToDisplayName()} now; {pending.ToDisplayName()} starts after a restart."
            : "Changes take effect after a restart.";

        bool allAvailable = fw.UsbPowerOffCharging.IsOk && fw.LcdOverdrive.IsOk && fw.KeyboardBacklightTimeoutSeconds.IsOk &&
            fw.BootAnimationSound.IsOk && fw.GpuMode.IsOk;
        FirmwareNote = allAvailable
            ? string.Empty
            : "Greyed-out switches couldn't be read from the laptop's firmware.";
    }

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
            ModeKeyBehavior = cfg.Global.ModeKeyBehavior;
            ModeKeyNote = _host.AcerHandlesModeKey
                ? "Acer's services are running, so they handle the Mode key with PredatorSense's own setting."
                : string.Empty;
            OverlayHotkeyEnabled = cfg.Global.OverlayHotkeyEnabled;
            OverlayShowFps = cfg.Global.OverlayShowFps;
            OverlayShowSsd = cfg.Global.OverlayShowSsd;
            OverlayCorner = cfg.Global.OverlayCorner;
            OverlayOpacityPercent = cfg.Global.OverlayOpacityPercent;
            OverlayLayout = cfg.Global.OverlayLayout;
            OverlaySize = cfg.Global.OverlaySize;
            OverlayNote = _host.AcerOpensOverlay
                ? "PredatorSense's overlay opens on Ctrl + Predator key while Acer's services run; open this one from the tray menu."
                : string.Empty;
            LoadFirmwareFields(cfg);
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
            _audioPreset = s.AudioPreset;
            OnPropertyChanged(nameof(SelectedAudioPresetOption));
            OnPropertyChanged(nameof(IsAudioPresetEditable));

            LinkedExecutables.Clear();
            foreach (string exe in s.LinkedExecutables)
            {
                LinkedExecutables.Add(exe);
            }

            SelectedExecutableIndex = -1;
        }
    }
}
