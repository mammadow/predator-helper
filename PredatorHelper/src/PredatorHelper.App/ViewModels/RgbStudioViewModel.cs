using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.App.ViewModels;

public sealed record ModeLedPresetItem(string Name, byte Code);

/// <summary>One colour of the Mode LED's software colour cycle, editable as hex.</summary>
public sealed class ModeLedCycleColorItem : INotifyPropertyChanged
{
    private readonly Action _changed;
    private string _hex;

    public ModeLedCycleColorItem(string hex, Action changed)
    {
        _hex = hex;
        _changed = changed;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Hex
    {
        get => _hex;
        set
        {
            if (!string.Equals(_hex, value, StringComparison.Ordinal))
            {
                _hex = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Hex)));
                _changed();
            }
        }
    }

    /// <summary>The colour, or null while the hex is incomplete (it is then left out of the cycle).</summary>
    public RgbColor? Color => RgbColor.TryParseHex(_hex, out RgbColor c) ? c : null;
}

public sealed record SoftwareEffectOption(string Id, string DisplayName, bool RequiresAudio, bool RequiresTypingHook, bool RequiresScreenCapture);

public sealed class TimelineKeyframeItem
{
    public int DurationMs { get; init; }
    public string Zone1Hex { get; init; } = "#00AEC7";
    public string Zone2Hex { get; init; } = "#00AEC7";
    public string Zone3Hex { get; init; } = "#00AEC7";
    public string Zone4Hex { get; init; } = "#00AEC7";
    public bool SmoothTransition { get; init; } = true;

    public string Summary => $"{DurationMs} ms · [{Zone1Hex}, {Zone2Hex}, {Zone3Hex}, {Zone4Hex}]" + (SmoothTransition ? " (Smooth)" : " (Step)");

    public RgbTimelineKeyframe ToCore() =>
        new(
            Math.Clamp(DurationMs, 50, 30000),
            RgbColor.TryParseHex(Zone1Hex, out var c1) ? c1 : new RgbColor(0, 0xAE, 0xC7),
            RgbColor.TryParseHex(Zone2Hex, out var c2) ? c2 : new RgbColor(0, 0xAE, 0xC7),
            RgbColor.TryParseHex(Zone3Hex, out var c3) ? c3 : new RgbColor(0, 0xAE, 0xC7),
            RgbColor.TryParseHex(Zone4Hex, out var c4) ? c4 : new RgbColor(0, 0xAE, 0xC7),
            SmoothTransition);

    public static TimelineKeyframeItem FromCore(RgbTimelineKeyframe kf) =>
        new()
        {
            DurationMs = kf.DurationMs,
            Zone1Hex = ToHex(kf.Zone1),
            Zone2Hex = ToHex(kf.Zone2),
            Zone3Hex = ToHex(kf.Zone3),
            Zone4Hex = ToHex(kf.Zone4),
            SmoothTransition = kf.SmoothTransition,
        };

    private static string ToHex(RgbColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}

public sealed class RgbStudioViewModel : EditorViewModelBase, IDisposable
{
    private static readonly string[] Tracked =
    [
        nameof(SelectedLayer),
        nameof(StaticZone1Hex),
        nameof(StaticZone2Hex),
        nameof(StaticZone3Hex),
        nameof(StaticZone4Hex),
        nameof(StaticBrightness),
        nameof(SelectedPulsarEffect),
        nameof(PulsarSpeed),
        nameof(PulsarBrightness),
        nameof(PulsarDirection),
        nameof(PulsarColorHex),
        nameof(SelectedSoftwareEffectId),
        nameof(SoftwareBrightness),
        nameof(SoftwareFpsCap),
        nameof(PauseSoftwareOnBattery),
        nameof(SoftwareSpeed),
        nameof(SoftwareReversed),
        nameof(SoftwarePrimaryHex),
        nameof(SoftwareSecondaryHex),
        nameof(ModeLedCode),
        nameof(SelectedModeLedEffect),
        nameof(ModeLedEffectSpeed),
        nameof(SelectedModeLedSource),
        nameof(ModeLedCustomHex),
        nameof(ModeLedCustomBrightness),
        nameof(ModeLedCycleSeconds),
        nameof(ModeLedCycleFade),
        nameof(RestoreStockModeLedOnExit),
        nameof(ColorCorrection),
    ];

    private const string DefaultModeLedCustomHex = "#00AEC7";
    private static readonly string[] DefaultModeLedCycleHex = ["#00AEC7", "#FF2060"];

    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private readonly Dictionary<ThermalMode, ModeLedRule> _workingModeLedRules = [];
    private bool _disposed;

    private KeyboardLightingLayer _selectedLayer = KeyboardLightingLayer.HardwareStatic;
    private string _staticZone1Hex = "#00AEC7";
    private string _staticZone2Hex = "#00AEC7";
    private string _staticZone3Hex = "#00AEC7";
    private string _staticZone4Hex = "#00AEC7";
    private byte _staticBrightness = 100;

    private PulsarEffect _selectedPulsarEffect = PulsarEffect.Static;
    private byte _pulsarSpeed = 5;
    private byte _pulsarBrightness = 100;
    private byte _pulsarDirection = 1;
    private string _pulsarColorHex = "#00AEC7";

    private string _selectedSoftwareEffectId = RgbEffectRegistry.DefaultEffectId;
    private byte _softwareBrightness = 100;
    private int _softwareFpsCap = 24;
    private bool _pauseSoftwareOnBattery = true;
    private double _softwareSpeed = 1.0;
    private bool _softwareReversed;
    private string _softwarePrimaryHex = "#00AEC7";
    private string _softwareSecondaryHex = "#FF2060";
    private int _selectedKeyframeIndex = -1;
    private int _newKeyframeDurationMs = 500;
    private string _newKeyframeColorHex = "#00AEC7";
    private bool _newKeyframeSmooth = true;

    private ThermalMode _selectedModeLedTarget = ThermalMode.Balanced;
    private byte _modeLedCode = 3;
    private ModeLedEffect _selectedModeLedEffect = ModeLedEffect.Static;
    private byte _modeLedEffectSpeed;
    private ModeLedSource _modeLedSource = ModeLedSource.Preset;
    private string _modeLedCustomHex = DefaultModeLedCustomHex;
    private RgbColor _modeLedCustomColor = ParseOrDefault(DefaultModeLedCustomHex, default);
    private byte _modeLedCustomBrightness = ModeLedRule.DefaultCustomBrightness;
    private int _modeLedCycleTimeMs = ModeLedRule.DefaultCycleTimePerColorMs;
    private bool _modeLedCycleFade = true;
    private bool _restoreStockModeLedOnExit = true;
    private bool _colorCorrection = true;

    private KeyboardZones _previewZones;
    private bool _isEcAvailable;
    private string _editingScenarioName = string.Empty;
    private string _editingScenarioId = string.Empty;

    public RgbStudioViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null)
        : base(Tracked)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _marshalToUi = UiMarshal.Resolve(marshalToUi);

        PulsarEffects = [PulsarEffect.Static, PulsarEffect.Breathing, PulsarEffect.Neon, PulsarEffect.Wave, PulsarEffect.Shifting, PulsarEffect.Zoom];
        ModeLedTargets = [ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo];
        ModeLedEffects = [ModeLedEffect.Static, ModeLedEffect.Breathing, ModeLedEffect.Cycle];
        SoftwareEffects = RgbEffectRegistry.CreateBuiltIn()
            .Effects
            .Select(e => new SoftwareEffectOption(
                e.Metadata.Id,
                e.Metadata.DisplayName,
                e.Metadata.RequiresAudio,
                e.Metadata.RequiresTypingHook,
                e.Metadata.RequiresScreenCapture))
            .ToArray();

        PaletteCodes = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        NamedModeLedPresets = ModeLedPalette.NamedPresets
            .OrderBy(kv => kv.Value)
            .Select(kv => new ModeLedPresetItem(kv.Key, kv.Value))
            .ToArray();

        SaveAllCommand = new RelayCommand(() => _ = SaveAllAsync());
        SaveLightingCommand = new RelayCommand(() => _ = SaveLightingAsync());
        SaveModeLedRulesCommand = new RelayCommand(() => _ = SaveModeLedRulesAsync());
        SetAllStaticZonesCommand = new RelayCommand(p =>
        {
            if (p is string hex && RgbColor.TryParseHex(hex, out _))
            {
                StaticZone1Hex = hex;
                StaticZone2Hex = hex;
                StaticZone3Hex = hex;
                StaticZone4Hex = hex;
            }
        });
        CopyZone1ToAllCommand = new RelayCommand(() =>
        {
            StaticZone2Hex = StaticZone1Hex;
            StaticZone3Hex = StaticZone1Hex;
            StaticZone4Hex = StaticZone1Hex;
        });
        AddTimelineKeyframeCommand = new RelayCommand(AddTimelineKeyframe);
        RemoveTimelineKeyframeCommand = new RelayCommand(RemoveSelectedKeyframe);
        MoveKeyframeUpCommand = new RelayCommand(MoveSelectedKeyframeUp);
        MoveKeyframeDownCommand = new RelayCommand(MoveSelectedKeyframeDown);
        ApplyNamedPresetCommand = new RelayCommand(p =>
        {
            if (p is string name)
            {
                ApplyNamedModeLedPreset(name);
            }
            else if (p is ModeLedPresetItem item)
            {
                ModeLedCode = item.Code;
                IsModeLedPreset = true;
            }
        });
        AddModeLedCycleColorCommand = new RelayCommand(
            p => AddModeLedCycleColor(p as string),
            _ => ModeLedCycleColors.Count < ModeLedCycle.MaxColors);
        RemoveModeLedCycleColorCommand = new RelayCommand(
            p => RemoveModeLedCycleColor(p as ModeLedCycleColorItem),
            _ => ModeLedCycleColors.Count > ModeLedCycle.MinColors);
        SetModeLedCustomColorCommand = new RelayCommand(p =>
        {
            if (p is string hex && RgbColor.TryParseHex(hex, out _))
            {
                ModeLedCustomHex = hex;
                IsModeLedCustomColor = true;
            }
        });

        _host.RgbAnimationEngine.FrameRendered += OnEngineFrameRendered;
        _host.RgbAnimationEngine.StateChanged += OnEngineStateChanged;
        _host.ScenarioEngine.StateChanged += OnScenarioStateChanged;
        _host.ConfigChanged += OnHostConfigChanged;

        // Open the Mode LED editor on the mode the laptop is in right now; that's the color the user can see.
        ThermalMode activeMode = _host.ScenarioEngine.State.ActiveMode;
        if (ModeLedTargets.Contains(activeMode))
        {
            _selectedModeLedTarget = activeMode;
        }

        ReloadFromRuntime();
    }

    public IReadOnlyList<PulsarEffect> PulsarEffects { get; }
    public IReadOnlyList<SoftwareEffectOption> SoftwareEffects { get; }
    public IReadOnlyList<ThermalMode> ModeLedTargets { get; }
    public IReadOnlyList<ModeLedEffect> ModeLedEffects { get; }
    public IReadOnlyList<byte> PaletteCodes { get; }
    public IReadOnlyList<ModeLedPresetItem> NamedModeLedPresets { get; }
    public ObservableCollection<TimelineKeyframeItem> TimelineKeyframes { get; } = [];

    public RelayCommand SaveAllCommand { get; }
    public RelayCommand SetAllStaticZonesCommand { get; }
    public RelayCommand CopyZone1ToAllCommand { get; }
    public RelayCommand SaveLightingCommand { get; }
    public RelayCommand SaveModeLedRulesCommand { get; }
    public RelayCommand AddTimelineKeyframeCommand { get; }
    public RelayCommand RemoveTimelineKeyframeCommand { get; }
    public RelayCommand MoveKeyframeUpCommand { get; }
    public RelayCommand MoveKeyframeDownCommand { get; }
    public RelayCommand ApplyNamedPresetCommand { get; }
    public RelayCommand SetModeLedCustomColorCommand { get; }
    public RelayCommand AddModeLedCycleColorCommand { get; }
    public RelayCommand RemoveModeLedCycleColorCommand { get; }

    /// <summary>The colours of the software colour cycle, in order.</summary>
    public ObservableCollection<ModeLedCycleColorItem> ModeLedCycleColors { get; } = [];

    public int SelectedTabIndex
    {
        get => _selectedLayer switch
        {
            KeyboardLightingLayer.HardwareStatic or KeyboardLightingLayer.HardwarePulsar => 0,
            KeyboardLightingLayer.SoftwareEffect => 1,
            _ => 0,
        };
        set
        {
            if (value == 0 && _selectedLayer == KeyboardLightingLayer.SoftwareEffect)
            {
                SelectedLayer = KeyboardLightingLayer.HardwareStatic;
            }
            else if (value == 1)
            {
                SelectedLayer = KeyboardLightingLayer.SoftwareEffect;
            }
            OnPropertyChanged();
        }
    }

    public KeyboardLightingLayer SelectedLayer
    {
        get => _selectedLayer;
        set
        {
            if (SetProperty(ref _selectedLayer, value))
            {
                OnPropertyChanged(nameof(IsHardwareStatic));
                OnPropertyChanged(nameof(IsHardwarePulsar));
                OnPropertyChanged(nameof(IsSoftwareEffect));
                OnPropertyChanged(nameof(SelectedTabIndex));
                OnPropertyChanged(nameof(SelectedLayerDescription));
            }
        }
    }

    public string SelectedLayerDescription => _selectedLayer switch
    {
        KeyboardLightingLayer.HardwareStatic => "Fixed colors per zone, stored by the keyboard firmware. Zero CPU cost.",
        KeyboardLightingLayer.HardwarePulsar => "Built-in firmware animations (breathing, wave, neon...). Zero CPU cost.",
        KeyboardLightingLayer.SoftwareEffect => "Animated by PredatorHelper through the EC at up to 30 FPS. Uses a little CPU.",
        _ => string.Empty,
    };

    /// <summary>Who is being edited, so it's clear lighting is saved per scenario.</summary>
    public string EditingScenarioName
    {
        get => _editingScenarioName;
        private set => SetProperty(ref _editingScenarioName, value);
    }

    public bool IsHardwareStatic { get => _selectedLayer == KeyboardLightingLayer.HardwareStatic; set { if (value) SelectedLayer = KeyboardLightingLayer.HardwareStatic; } }
    public bool IsHardwarePulsar { get => _selectedLayer == KeyboardLightingLayer.HardwarePulsar; set { if (value) SelectedLayer = KeyboardLightingLayer.HardwarePulsar; } }
    public bool IsSoftwareEffect { get => _selectedLayer == KeyboardLightingLayer.SoftwareEffect; set { if (value) SelectedLayer = KeyboardLightingLayer.SoftwareEffect; } }

    public string StaticZone1Hex { get => _staticZone1Hex; set => SetProperty(ref _staticZone1Hex, value); }
    public string StaticZone2Hex { get => _staticZone2Hex; set => SetProperty(ref _staticZone2Hex, value); }
    public string StaticZone3Hex { get => _staticZone3Hex; set => SetProperty(ref _staticZone3Hex, value); }
    public string StaticZone4Hex { get => _staticZone4Hex; set => SetProperty(ref _staticZone4Hex, value); }
    public byte StaticBrightness { get => _staticBrightness; set => SetProperty(ref _staticBrightness, Math.Clamp(value, (byte)0, (byte)100)); }

    public PulsarEffect SelectedPulsarEffect { get => _selectedPulsarEffect; set => SetProperty(ref _selectedPulsarEffect, value); }
    public byte PulsarSpeed { get => _pulsarSpeed; set => SetProperty(ref _pulsarSpeed, Math.Clamp(value, (byte)1, (byte)9)); }
    public byte PulsarBrightness { get => _pulsarBrightness; set => SetProperty(ref _pulsarBrightness, Math.Clamp(value, (byte)0, (byte)100)); }
    public byte PulsarDirection
    {
        get => _pulsarDirection;
        set
        {
            if (SetProperty(ref _pulsarDirection, Math.Clamp(value, (byte)1, (byte)2)))
            {
                OnPropertyChanged(nameof(IsPulsarDirectionRight));
                OnPropertyChanged(nameof(IsPulsarDirectionLeft));
            }
        }
    }

    public bool IsPulsarDirectionRight { get => _pulsarDirection == 1; set { if (value) PulsarDirection = 1; } }
    public bool IsPulsarDirectionLeft { get => _pulsarDirection == 2; set { if (value) PulsarDirection = 2; } }
    public string PulsarColorHex { get => _pulsarColorHex; set => SetProperty(ref _pulsarColorHex, value); }

    public string SelectedSoftwareEffectId
    {
        get => _selectedSoftwareEffectId;
        set
        {
            if (SetProperty(ref _selectedSoftwareEffectId, value))
            {
                OnPropertyChanged(nameof(IsCustomTimelineSelected));
                OnPropertyChanged(nameof(SelectedSoftwareEffectNote));
            }
        }
    }

    /// <summary>Plain-language note about what the selected software effect needs/reads.</summary>
    public string SelectedSoftwareEffectNote
    {
        get
        {
            SoftwareEffectOption? opt = SoftwareEffects.FirstOrDefault(e =>
                string.Equals(e.Id, _selectedSoftwareEffectId, StringComparison.OrdinalIgnoreCase));
            if (opt is null)
            {
                return string.Empty;
            }

            if (opt.RequiresAudio)
            {
                return "Reacts to whatever is playing through your speakers (WASAPI loopback, nothing is recorded).";
            }

            if (opt.RequiresTypingHook)
            {
                return "Reacts to typing rhythm only. Key identities are never read or stored.";
            }

            if (opt.RequiresScreenCapture)
            {
                return "Samples average screen colors locally via DXGI desktop duplication.";
            }

            return opt.Id switch
            {
                "custom-timeline" => "Plays your own keyframes in a loop. Add frames below.",
                _ => string.Empty,
            };
        }
    }

    public bool IsCustomTimelineSelected => string.Equals(_selectedSoftwareEffectId, "custom-timeline", StringComparison.OrdinalIgnoreCase);
    public byte SoftwareBrightness { get => _softwareBrightness; set => SetProperty(ref _softwareBrightness, Math.Clamp(value, (byte)0, (byte)100)); }
    public int SoftwareFpsCap { get => _softwareFpsCap; set => SetProperty(ref _softwareFpsCap, Math.Clamp(value, 5, 30)); }
    public bool PauseSoftwareOnBattery { get => _pauseSoftwareOnBattery; set => SetProperty(ref _pauseSoftwareOnBattery, value); }
    public double SoftwareSpeed { get => _softwareSpeed; set => SetProperty(ref _softwareSpeed, Math.Clamp(value, 0.2, 4.0)); }
    public bool SoftwareReversed { get => _softwareReversed; set => SetProperty(ref _softwareReversed, value); }
    public string SoftwarePrimaryHex { get => _softwarePrimaryHex; set => SetProperty(ref _softwarePrimaryHex, value); }
    public string SoftwareSecondaryHex { get => _softwareSecondaryHex; set => SetProperty(ref _softwareSecondaryHex, value); }

    public int SelectedKeyframeIndex { get => _selectedKeyframeIndex; set => SetProperty(ref _selectedKeyframeIndex, value); }
    public int NewKeyframeDurationMs { get => _newKeyframeDurationMs; set => SetProperty(ref _newKeyframeDurationMs, Math.Clamp(value, 50, 30000)); }
    public string NewKeyframeColorHex { get => _newKeyframeColorHex; set => SetProperty(ref _newKeyframeColorHex, value); }
    public bool NewKeyframeSmooth { get => _newKeyframeSmooth; set => SetProperty(ref _newKeyframeSmooth, value); }

    public ThermalMode SelectedModeLedTarget
    {
        get => _selectedModeLedTarget;
        set
        {
            if (SetProperty(ref _selectedModeLedTarget, value))
            {
                LoadModeLedForTarget();
            }
        }
    }

    public byte ModeLedCode
    {
        get => _modeLedCode;
        set
        {
            byte clamped = (byte)Math.Clamp((int)value, 0, 127);
            if (SetProperty(ref _modeLedCode, clamped))
            {
                OnPropertyChanged(nameof(ModeLedPresetName));
                RaiseModeLedPreview();
                StoreWorkingModeLedRule();
            }
        }
    }

    public string ModeLedPresetName => ModeLedPalette.GetName(_modeLedCode) ?? $"Palette #{_modeLedCode}";
    public ModeLedEffect SelectedModeLedEffect
    {
        get => _selectedModeLedEffect;
        set
        {
            if (SetProperty(ref _selectedModeLedEffect, value))
            {
                StoreWorkingModeLedRule();
            }
        }
    }

    public byte ModeLedEffectSpeed
    {
        get => _modeLedEffectSpeed;
        set
        {
            if (SetProperty(ref _modeLedEffectSpeed, Math.Clamp(value, (byte)0, (byte)9)))
            {
                StoreWorkingModeLedRule();
            }
        }
    }

    /// <summary>Whether the selected mode uses a preset, a custom color or the software color cycle.</summary>
    public ModeLedSource SelectedModeLedSource
    {
        get => _modeLedSource;
        set
        {
            if (!Enum.IsDefined(value))
            {
                return;
            }

            if (SetProperty(ref _modeLedSource, value))
            {
                OnPropertyChanged(nameof(IsModeLedPreset));
                OnPropertyChanged(nameof(IsModeLedCustomColor));
                OnPropertyChanged(nameof(IsModeLedColorCycle));
                OnPropertyChanged(nameof(ShowModeLedBrightness));
                OnPropertyChanged(nameof(ShowModeLedEffect));
                RaiseModeLedPreview();
                StoreWorkingModeLedRule();
            }
        }
    }

    public bool IsModeLedPreset { get => _modeLedSource == ModeLedSource.Preset; set { if (value) SelectedModeLedSource = ModeLedSource.Preset; } }
    public bool IsModeLedCustomColor { get => _modeLedSource == ModeLedSource.CustomColor; set { if (value) SelectedModeLedSource = ModeLedSource.CustomColor; } }
    public bool IsModeLedColorCycle { get => _modeLedSource == ModeLedSource.ColorCycle; set { if (value) SelectedModeLedSource = ModeLedSource.ColorCycle; } }

    /// <summary>Presets always show at full brightness; the custom color and the cycle have their own.</summary>
    public bool ShowModeLedBrightness => _modeLedSource != ModeLedSource.Preset;

    /// <summary>The firmware effects apply to presets and the custom color, not to the software cycle.</summary>
    public bool ShowModeLedEffect => _modeLedSource != ModeLedSource.ColorCycle;

    /// <summary>How long each color of the cycle lasts, 0.2–10 s in 0.1 s steps.</summary>
    public double ModeLedCycleSeconds
    {
        get => _modeLedCycleTimeMs / 1000.0;
        set
        {
            int ms = (int)Math.Round(Math.Clamp(value, 0.2, 10.0) * 10) * 100;
            if (ms != _modeLedCycleTimeMs)
            {
                _modeLedCycleTimeMs = ms;
                OnPropertyChanged();
                StoreWorkingModeLedRule();
            }
        }
    }

    /// <summary>Blend from each color into the next, instead of holding it and jumping.</summary>
    public bool ModeLedCycleFade
    {
        get => _modeLedCycleFade;
        set
        {
            if (SetProperty(ref _modeLedCycleFade, value))
            {
                RaiseModeLedPreview();
                StoreWorkingModeLedRule();
            }
        }
    }

    /// <summary>The custom color as typed; the last valid value is what gets saved.</summary>
    public string ModeLedCustomHex
    {
        get => _modeLedCustomHex;
        set
        {
            if (SetProperty(ref _modeLedCustomHex, value) && RgbColor.TryParseHex(value, out RgbColor parsed))
            {
                _modeLedCustomColor = parsed;
                RaiseModeLedPreview();
                StoreWorkingModeLedRule();
            }
        }
    }

    public byte ModeLedCustomBrightness
    {
        get => _modeLedCustomBrightness;
        set
        {
            if (SetProperty(ref _modeLedCustomBrightness, Math.Min(value, (byte)100)))
            {
                RaiseModeLedPreview();
                StoreWorkingModeLedRule();
            }
        }
    }
    public bool RestoreStockModeLedOnExit { get => _restoreStockModeLedOnExit; set => SetProperty(ref _restoreStockModeLedOnExit, value); }

    /// <summary>
    /// Send colors corrected for this keyboard (the keys show the picked color) instead of the raw bytes.
    /// Saved with the scenario's lighting.
    /// </summary>
    public bool ColorCorrection
    {
        get => _colorCorrection;
        set
        {
            if (SetProperty(ref _colorCorrection, value))
            {
                OnPropertyChanged(nameof(PreviewZone1Color));
                OnPropertyChanged(nameof(PreviewZone2Color));
                OnPropertyChanged(nameof(PreviewZone3Color));
                OnPropertyChanged(nameof(PreviewZone4Color));
            }
        }
    }

    /// <summary>True when this keyboard has a measured color profile, so the correction switch does something.</summary>
    public bool IsColorCorrectionAvailable => _host.RgbAnimationEngine.ColorProfile is not null;

    public KeyboardZones PreviewZones
    {
        get => _previewZones;
        private set
        {
            if (SetProperty(ref _previewZones, value))
            {
                OnPropertyChanged(nameof(PreviewZone1Color));
                OnPropertyChanged(nameof(PreviewZone2Color));
                OnPropertyChanged(nameof(PreviewZone3Color));
                OnPropertyChanged(nameof(PreviewZone4Color));
            }
        }
    }

    public Color PreviewZone1Color => ToPreviewColor(_previewZones.Zone1, _previewZones.Brightness);
    public Color PreviewZone2Color => ToPreviewColor(_previewZones.Zone2, _previewZones.Brightness);
    public Color PreviewZone3Color => ToPreviewColor(_previewZones.Zone3, _previewZones.Brightness);
    public Color PreviewZone4Color => ToPreviewColor(_previewZones.Zone4, _previewZones.Brightness);
    public Color ModeLedPreviewColor => _modeLedSource switch
    {
        ModeLedSource.CustomColor => ResolveModeLedCustomColor(_modeLedCustomColor, _modeLedCustomBrightness),
        ModeLedSource.ColorCycle when ValidCycleColors() is [RgbColor first, ..] => ResolveModeLedCustomColor(first, _modeLedCustomBrightness),
        _ => ResolveModeLedColor(_modeLedCode),
    };

    /// <summary>
    /// The Mode LED swatch: one color, or for the cycle its colors side by side (blended when it fades),
    /// dimmed by the brightness.
    /// </summary>
    public Brush ModeLedPreviewBrush
    {
        get
        {
            List<RgbColor> cycle = ValidCycleColors();
            if (_modeLedSource != ModeLedSource.ColorCycle || cycle.Count < ModeLedCycle.MinColors)
            {
                return Frozen(new SolidColorBrush(ModeLedPreviewColor));
            }

            var stops = new GradientStopCollection();
            for (int i = 0; i < cycle.Count; i++)
            {
                Color c = ResolveModeLedCustomColor(cycle[i], _modeLedCustomBrightness);
                double start = (double)i / cycle.Count;
                double end = (double)(i + 1) / cycle.Count;
                if (_modeLedCycleFade)
                {
                    stops.Add(new GradientStop(c, start));
                }
                else
                {
                    stops.Add(new GradientStop(c, start));
                    stops.Add(new GradientStop(c, end));
                }
            }

            if (_modeLedCycleFade)
            {
                stops.Add(new GradientStop(ResolveModeLedCustomColor(cycle[0], _modeLedCustomBrightness), 1.0));
            }

            return Frozen(new LinearGradientBrush(stops, new System.Windows.Point(0, 0.5), new System.Windows.Point(1, 0.5)));
        }
    }

    public bool IsEcAvailable
    {
        get => _isEcAvailable;
        private set
        {
            if (SetProperty(ref _isEcAvailable, value))
            {
                OnPropertyChanged(nameof(ShowEcUnavailableBadge));
                OnPropertyChanged(nameof(EcStatusText));
            }
        }
    }

    public bool ShowEcUnavailableBadge => !_isEcAvailable;
    public string EcStatusText => _isEcAvailable
        ? "EC connected: software effects and Mode LED available"
        : "EC unavailable: hardware lighting only (software effects and Mode LED paused)";

    public void ApplyNamedModeLedPreset(string presetName)
    {
        if (ModeLedPalette.TryParse(presetName, out byte code))
        {
            ModeLedCode = code;
            IsModeLedPreset = true;
        }
    }

    public override async Task<bool> SaveAllAsync() => (await SaveCoreAsync(statusOverride: null)).IsOk;

    public Task<HardwareResult> SaveLightingAsync(CancellationToken ct = default) =>
        SaveCoreAsync($"Keyboard lighting saved ({_selectedLayer}).", ct);

    public Task<HardwareResult> SaveModeLedRulesAsync(CancellationToken ct = default) =>
        SaveCoreAsync($"Mode LED saved for {ModeVisuals.GetDisplayName(_selectedModeLedTarget)}.", ct);

    /// <summary>Saves keyboard lighting (active scenario) and all five Mode-LED rules in one config write.</summary>
    private async Task<HardwareResult> SaveCoreAsync(string? statusOverride, CancellationToken ct = default)
    {
        List<RgbTimelineKeyframe> keyframes = TimelineKeyframes.Select(k => k.ToCore()).ToList();
        var swParams = new SoftwareEffectParameters(
            SoftwareSpeed,
            SoftwareReversed,
            ParseOrDefault(SoftwarePrimaryHex, SoftwareEffectParameters.DefaultPrimaryColor),
            ParseOrDefault(SoftwareSecondaryHex, SoftwareEffectParameters.DefaultSecondaryColor),
            keyframes);

        KeyboardLightingLayer layer = SelectedLayer;
        string z1 = StaticZone1Hex, z2 = StaticZone2Hex, z3 = StaticZone3Hex, z4 = StaticZone4Hex;
        byte staticBri = StaticBrightness;
        PulsarEffect pulsarEff = SelectedPulsarEffect;
        byte pulsarSpd = PulsarSpeed, pulsarBri = PulsarBrightness, pulsarDir = PulsarDirection;
        string pulsarHex = PulsarColorHex;
        string swEffId = SelectedSoftwareEffectId;
        byte swBri = SoftwareBrightness;
        int swFps = SoftwareFpsCap;
        bool pauseOnBat = PauseSoftwareOnBattery;
        bool restoreOnExit = RestoreStockModeLedOnExit;
        bool correctColors = ColorCorrection;
        StoreWorkingModeLedRule();
        Dictionary<ThermalMode, ModeLedRule> ledRules = new(_workingModeLedRules);

        MarkClean();

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            ScenarioProfile active = ResolveEditingScenario(cfg);
            var staticZones = new KeyboardZones(
                ParseOrDefault(z1, active.Lighting.StaticZones.Zone1),
                ParseOrDefault(z2, active.Lighting.StaticZones.Zone2),
                ParseOrDefault(z3, active.Lighting.StaticZones.Zone3),
                ParseOrDefault(z4, active.Lighting.StaticZones.Zone4),
                staticBri);

            var pulsar = new PulsarEffectConfig(
                pulsarEff,
                pulsarSpd,
                pulsarBri,
                pulsarDir,
                ParseOrDefault(pulsarHex, active.Lighting.Pulsar.Color));

            var nextLighting = new KeyboardLightingConfig(
                layer,
                staticZones,
                pulsar,
                swEffId,
                swBri,
                swFps,
                pauseOnBat,
                swParams,
                correctColors);

            List<ScenarioProfile> nextScenarios = cfg.Scenarios
                .Select(s => string.Equals(s.Id, active.Id, StringComparison.OrdinalIgnoreCase)
                    ? s with { Lighting = nextLighting }
                    : s)
                .ToList();

            var nextRules = new Dictionary<ThermalMode, ModeLedRule>(cfg.Global.ModeLedRules);
            foreach ((ThermalMode mode, ModeLedRule rule) in ledRules)
            {
                nextRules[mode] = rule;
            }

            return cfg with
            {
                Scenarios = nextScenarios,
                Global = cfg.Global with
                {
                    ModeLedRules = nextRules,
                    RestoreStockModeLedOnExit = restoreOnExit,
                },
            };
        }, ct);

        _marshalToUi(() =>
        {
            if (!res.IsOk)
            {
                MarkDirty();
            }

            SetStatus(res, statusOverride ?? "Lighting and Mode LED saved and applied.", "Failed saving lighting.");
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
        _host.RgbAnimationEngine.FrameRendered -= OnEngineFrameRendered;
        _host.RgbAnimationEngine.StateChanged -= OnEngineStateChanged;
        _host.ScenarioEngine.StateChanged -= OnScenarioStateChanged;
        _host.ConfigChanged -= OnHostConfigChanged;
    }

    private void StoreWorkingModeLedRule()
    {
        if (!IsLoading)
        {
            _workingModeLedRules[_selectedModeLedTarget] = new ModeLedRule(
                _modeLedCode,
                _selectedModeLedEffect,
                _modeLedEffectSpeed,
                _modeLedCustomColor,
                _modeLedCustomBrightness,
                _modeLedSource,
                ValidCycleColors(),
                _modeLedCycleTimeMs,
                _modeLedCycleFade);
        }
    }

    private List<RgbColor> ValidCycleColors() =>
        ModeLedCycleColors.Select(i => i.Color).Where(c => c.HasValue).Select(c => c!.Value).ToList();

    private void SetModeLedCycleColors(IEnumerable<string> hexes)
    {
        ModeLedCycleColors.Clear();
        foreach (string hex in hexes.Take(ModeLedCycle.MaxColors))
        {
            ModeLedCycleColors.Add(new ModeLedCycleColorItem(hex, OnModeLedCycleColorsEdited));
        }

        AddModeLedCycleColorCommand.RaiseCanExecuteChanged();
        RemoveModeLedCycleColorCommand.RaiseCanExecuteChanged();
        RaiseModeLedPreview();
    }

    private void AddModeLedCycleColor(string? hex)
    {
        if (ModeLedCycleColors.Count >= ModeLedCycle.MaxColors)
        {
            return;
        }

        string next = hex is not null && RgbColor.TryParseHex(hex, out _)
            ? hex
            : ModeLedCycleColors.LastOrDefault()?.Hex ?? DefaultModeLedCycleHex[0];
        ModeLedCycleColors.Add(new ModeLedCycleColorItem(next, OnModeLedCycleColorsEdited));
        OnModeLedCycleColorsEdited();
    }

    private void RemoveModeLedCycleColor(ModeLedCycleColorItem? item)
    {
        if (item is not null && ModeLedCycleColors.Count > ModeLedCycle.MinColors && ModeLedCycleColors.Remove(item))
        {
            OnModeLedCycleColorsEdited();
        }
    }

    private void OnModeLedCycleColorsEdited()
    {
        AddModeLedCycleColorCommand.RaiseCanExecuteChanged();
        RemoveModeLedCycleColorCommand.RaiseCanExecuteChanged();
        RaiseModeLedPreview();
        MarkDirty();
        StoreWorkingModeLedRule();
    }

    private void RaiseModeLedPreview()
    {
        OnPropertyChanged(nameof(ModeLedPreviewColor));
        OnPropertyChanged(nameof(ModeLedPreviewBrush));
    }

    private static T Frozen<T>(T freezable)
        where T : System.Windows.Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private void AddTimelineKeyframe()
    {
        string hex = RgbColor.TryParseHex(NewKeyframeColorHex, out _) ? NewKeyframeColorHex : "#00AEC7";
        TimelineKeyframes.Add(new TimelineKeyframeItem
        {
            DurationMs = NewKeyframeDurationMs,
            Zone1Hex = hex,
            Zone2Hex = hex,
            Zone3Hex = hex,
            Zone4Hex = hex,
            SmoothTransition = NewKeyframeSmooth,
        });
        SelectedKeyframeIndex = TimelineKeyframes.Count - 1;
        MarkDirty();
    }

    private void RemoveSelectedKeyframe()
    {
        if (SelectedKeyframeIndex >= 0 && SelectedKeyframeIndex < TimelineKeyframes.Count)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.RemoveAt(idx);
            SelectedKeyframeIndex = TimelineKeyframes.Count == 0 ? -1 : Math.Clamp(idx, 0, TimelineKeyframes.Count - 1);
            MarkDirty();
        }
    }

    private void MoveSelectedKeyframeUp()
    {
        if (SelectedKeyframeIndex > 0 && SelectedKeyframeIndex < TimelineKeyframes.Count)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.Move(idx, idx - 1);
            SelectedKeyframeIndex = idx - 1;
            MarkDirty();
        }
    }

    private void MoveSelectedKeyframeDown()
    {
        if (SelectedKeyframeIndex >= 0 && SelectedKeyframeIndex < TimelineKeyframes.Count - 1)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.Move(idx, idx + 1);
            SelectedKeyframeIndex = idx + 1;
            MarkDirty();
        }
    }

    private void OnEngineFrameRendered(KeyboardZones zones) => _marshalToUi(() =>
    {
        if (!_disposed && !IsPreviewingEdits)
        {
            PreviewZones = zones;
        }
    });

    private void OnEngineStateChanged(RgbEngineState state) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            IsEcAvailable = _host.EcClient.IsAvailable;
            if (!IsPreviewingEdits)
            {
                PreviewZones = state.CurrentZones;
            }
        }
    });

    /// <summary>
    /// True while the preview shows unsaved hardware-layer edits instead of what the keyboard is showing.
    /// Software effects always preview live from the engine.
    /// </summary>
    public bool IsPreviewingEdits => HasUnsavedChanges && SelectedLayer != KeyboardLightingLayer.SoftwareEffect;

    private static readonly HashSet<string> EditPreviewSources =
    [
        nameof(SelectedLayer),
        nameof(StaticZone1Hex),
        nameof(StaticZone2Hex),
        nameof(StaticZone3Hex),
        nameof(StaticZone4Hex),
        nameof(StaticBrightness),
        nameof(PulsarColorHex),
        nameof(PulsarBrightness),
        nameof(HasUnsavedChanges),
    ];

    protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName is not null && !IsLoading && EditPreviewSources.Contains(propertyName))
        {
            if (propertyName is nameof(HasUnsavedChanges) or nameof(SelectedLayer))
            {
                base.OnPropertyChanged(nameof(IsPreviewingEdits));
            }

            UpdateEditPreview();
        }
    }

    /// <summary>Shows the colors being edited so changes are visible before Save &amp; Apply.</summary>
    private void UpdateEditPreview()
    {
        if (!IsPreviewingEdits)
        {
            return;
        }

        PreviewZones = SelectedLayer switch
        {
            KeyboardLightingLayer.HardwareStatic => new KeyboardZones(
                ParseOrDefault(StaticZone1Hex, _previewZones.Zone1),
                ParseOrDefault(StaticZone2Hex, _previewZones.Zone2),
                ParseOrDefault(StaticZone3Hex, _previewZones.Zone3),
                ParseOrDefault(StaticZone4Hex, _previewZones.Zone4),
                StaticBrightness),
            KeyboardLightingLayer.HardwarePulsar when ParseOrDefault(PulsarColorHex, _previewZones.Zone1) is RgbColor c =>
                new KeyboardZones(c, c, c, c, PulsarBrightness),
            _ => _previewZones,
        };
    }

    private void OnHostConfigChanged(AppConfig _) => _marshalToUi(OnExternalConfigChanged);

    private void OnScenarioStateChanged(ActiveRuntimeState _) => _marshalToUi(OnActiveScenarioMaybeChanged);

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
            KeyboardLightingConfig l = active.Lighting;
            EditingScenarioName = active.Name;
            _editingScenarioId = active.Id;

            IsEcAvailable = _host.EcClient.IsAvailable;
            SelectedLayer = l.ActiveLayer;
            StaticZone1Hex = ToHex(l.StaticZones.Zone1);
            StaticZone2Hex = ToHex(l.StaticZones.Zone2);
            StaticZone3Hex = ToHex(l.StaticZones.Zone3);
            StaticZone4Hex = ToHex(l.StaticZones.Zone4);
            StaticBrightness = l.StaticZones.Brightness;

            SelectedPulsarEffect = l.Pulsar.Effect;
            PulsarSpeed = l.Pulsar.Speed;
            PulsarBrightness = l.Pulsar.Brightness;
            PulsarDirection = l.Pulsar.Direction;
            PulsarColorHex = ToHex(l.Pulsar.Color);

            SelectedSoftwareEffectId = l.SoftwareEffectId;
            SoftwareBrightness = l.SoftwareBrightness;
            SoftwareFpsCap = l.SoftwareFpsCap;
            PauseSoftwareOnBattery = l.PauseSoftwareOnBattery;
            ColorCorrection = l.ColorCorrection;

            SoftwareEffectParameters sw = l.SoftwareParameters ?? SoftwareEffectParameters.CreateDefault();
            SoftwareSpeed = sw.Speed;
            SoftwareReversed = sw.Reversed;
            SoftwarePrimaryHex = ToHex(sw.PrimaryColor);
            SoftwareSecondaryHex = ToHex(sw.SecondaryColor);

            TimelineKeyframes.Clear();
            if (sw.CustomKeyframes is not null)
            {
                foreach (RgbTimelineKeyframe kf in sw.CustomKeyframes)
                {
                    TimelineKeyframes.Add(TimelineKeyframeItem.FromCore(kf));
                }
            }

            RestoreStockModeLedOnExit = cfg.Global.RestoreStockModeLedOnExit;
            _workingModeLedRules.Clear();
            foreach ((ThermalMode mode, ModeLedRule rule) in cfg.Global.ModeLedRules)
            {
                _workingModeLedRules[mode] = rule;
            }

            LoadModeLedForTarget();

            RgbEngineState state = _host.RgbAnimationEngine.CurrentState;
            PreviewZones = state.CurrentZones.Brightness > 0 ? state.CurrentZones : l.StaticZones;
        }

        MarkClean();
    }

    private void LoadModeLedForTarget()
    {
        using (BeginLoad())
        {
            if (_workingModeLedRules.TryGetValue(SelectedModeLedTarget, out ModeLedRule? rule))
            {
                ModeLedCode = rule.PresetCode;
                SelectedModeLedEffect = rule.Effect;
                ModeLedEffectSpeed = rule.EffectSpeed;
                SelectedModeLedSource = rule.Source;
                ModeLedCustomBrightness = rule.CustomBrightness;

                // With no custom color saved, the field keeps what it shows, ready if the user switches over.
                if (rule.CustomColor is RgbColor custom)
                {
                    ModeLedCustomHex = ToHex(custom);
                }

                SetModeLedCycleColors(rule.CycleColors is { Count: >= ModeLedCycle.MinColors } colors
                    ? colors.Select(ToHex)
                    : DefaultModeLedCycleHex);
                ModeLedCycleSeconds = rule.CycleTimePerColorMs / 1000.0;
                ModeLedCycleFade = rule.CycleFade;
            }
            else
            {
                ModeLedCode = ThermalModeMap.ToStockLedCode(SelectedModeLedTarget);
                SelectedModeLedEffect = ModeLedEffect.Static;
                ModeLedEffectSpeed = 0;
                SelectedModeLedSource = ModeLedSource.Preset;
                ModeLedCustomBrightness = ModeLedRule.DefaultCustomBrightness;
                SetModeLedCycleColors(DefaultModeLedCycleHex);
                ModeLedCycleSeconds = ModeLedRule.DefaultCycleTimePerColorMs / 1000.0;
                ModeLedCycleFade = true;
            }
        }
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

    private static string ToHex(RgbColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static RgbColor ParseOrDefault(string hex, RgbColor fallback) =>
        RgbColor.TryParseHex(hex, out RgbColor parsed) ? parsed : fallback;

    private static Color ToMediaColor(RgbColor c) => Color.FromRgb(c.R, c.G, c.B);

    private static Color ResolveModeLedColor(byte code)
    {
        RgbColor c = ModeLedPalette.ApproximateColor(code);

        // An unlit LED as dark slate, so the swatch stays visible on the dark card.
        return c == default ? Color.FromRgb(0x1E, 0x29, 0x3B) : ToMediaColor(c);
    }

    /// <summary>
    /// How the keys look with this color at this brightness (0 % is off). With a measured profile this follows
    /// the camera measurements: the picked color when correction is on, the raw bytes' real look when it is off.
    /// </summary>
    private Color ToPreviewColor(RgbColor c, byte brightness)
    {
        if (_host.RgbAnimationEngine.ColorProfile is { } profile)
        {
            return ToMediaColor(_colorCorrection
                ? KeyboardColorCorrection.PreviewCorrected(c, brightness, profile)
                : KeyboardColorCorrection.PreviewRaw(c, brightness, profile));
        }

        return Dim(c, brightness);
    }

    /// <summary>
    /// The custom color as picked, dimmed by its brightness. The button's own color response isn't profiled,
    /// so it gets no correction, unlike the keys.
    /// </summary>
    private static Color ResolveModeLedCustomColor(RgbColor color, byte brightness)
    {
        Color c = Dim(color, brightness);
        return c == Colors.Black ? Color.FromRgb(0x1E, 0x29, 0x3B) : c;
    }

    /// <summary>The color scaled by a brightness of 0..100 %, with no correction.</summary>
    private static Color Dim(RgbColor c, byte brightness)
    {
        int level = Math.Clamp((int)brightness, 0, 100);
        return Color.FromRgb((byte)(c.R * level / 100), (byte)(c.G * level / 100), (byte)(c.B * level / 100));
    }
}
