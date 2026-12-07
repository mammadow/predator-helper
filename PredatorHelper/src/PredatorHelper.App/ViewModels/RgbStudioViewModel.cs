using System.Collections.ObjectModel;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.App.ViewModels;

public sealed record ModeLedPresetItem(string Name, byte Code);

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

public sealed class RgbStudioViewModel : ViewModelBase, IDisposable
{
    private readonly AppRuntimeHost _host;
    private readonly Action<Action> _marshalToUi;
    private bool _isSyncing;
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
    private bool _restoreStockModeLedOnExit = true;

    private KeyboardZones _previewZones;
    private bool _isEcAvailable;
    private string _statusMessage = string.Empty;

    public RgbStudioViewModel(AppRuntimeHost host, Action<Action>? marshalToUi = null)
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

        SaveLightingCommand = new RelayCommand(() => _ = SaveLightingAsync());
        SaveModeLedRulesCommand = new RelayCommand(() => _ = SaveModeLedRulesAsync());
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
            }
        });

        _host.RgbAnimationEngine.FrameRendered += OnEngineFrameRendered;
        _host.RgbAnimationEngine.StateChanged += OnEngineStateChanged;
        _host.ConfigChanged += OnHostConfigChanged;

        LoadFromRuntime();
    }

    public IReadOnlyList<PulsarEffect> PulsarEffects { get; }
    public IReadOnlyList<SoftwareEffectOption> SoftwareEffects { get; }
    public IReadOnlyList<ThermalMode> ModeLedTargets { get; }
    public IReadOnlyList<ModeLedEffect> ModeLedEffects { get; }
    public IReadOnlyList<byte> PaletteCodes { get; }
    public IReadOnlyList<ModeLedPresetItem> NamedModeLedPresets { get; }
    public ObservableCollection<TimelineKeyframeItem> TimelineKeyframes { get; } = [];

    public RelayCommand SaveLightingCommand { get; }
    public RelayCommand SaveModeLedRulesCommand { get; }
    public RelayCommand AddTimelineKeyframeCommand { get; }
    public RelayCommand RemoveTimelineKeyframeCommand { get; }
    public RelayCommand MoveKeyframeUpCommand { get; }
    public RelayCommand MoveKeyframeDownCommand { get; }
    public RelayCommand ApplyNamedPresetCommand { get; }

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
            }
        }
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
    public byte PulsarDirection { get => _pulsarDirection; set => SetProperty(ref _pulsarDirection, Math.Clamp(value, (byte)1, (byte)2)); }
    public string PulsarColorHex { get => _pulsarColorHex; set => SetProperty(ref _pulsarColorHex, value); }

    public string SelectedSoftwareEffectId
    {
        get => _selectedSoftwareEffectId;
        set
        {
            if (SetProperty(ref _selectedSoftwareEffectId, value))
            {
                OnPropertyChanged(nameof(IsCustomTimelineSelected));
            }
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
            if (SetProperty(ref _selectedModeLedTarget, value) && !_isSyncing)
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
                OnPropertyChanged(nameof(ModeLedPreviewColor));
            }
        }
    }

    public string ModeLedPresetName => ModeLedPalette.GetName(_modeLedCode) ?? $"Palette #{_modeLedCode}";
    public ModeLedEffect SelectedModeLedEffect { get => _selectedModeLedEffect; set => SetProperty(ref _selectedModeLedEffect, value); }
    public byte ModeLedEffectSpeed { get => _modeLedEffectSpeed; set => SetProperty(ref _modeLedEffectSpeed, Math.Clamp(value, (byte)0, (byte)9)); }
    public bool RestoreStockModeLedOnExit { get => _restoreStockModeLedOnExit; set => SetProperty(ref _restoreStockModeLedOnExit, value); }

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

    public Color PreviewZone1Color => ToMediaColor(_previewZones.Zone1);
    public Color PreviewZone2Color => ToMediaColor(_previewZones.Zone2);
    public Color PreviewZone3Color => ToMediaColor(_previewZones.Zone3);
    public Color PreviewZone4Color => ToMediaColor(_previewZones.Zone4);
    public Color ModeLedPreviewColor => ResolveModeLedColor(_modeLedCode);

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
        ? "IT5570E EC Active (Software 30 Hz + Mode LED enabled)"
        : "EC Unavailable — Hardware WMI lighting active; Software RGB & Mode-LED paused";

    public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }

    public void ApplyNamedModeLedPreset(string presetName)
    {
        if (ModeLedPalette.TryParse(presetName, out byte code))
        {
            ModeLedCode = code;
        }
    }

    public async Task<HardwareResult> SaveLightingAsync(CancellationToken ct = default)
    {
        AppConfig current = _host.CurrentConfig;
        ScenarioProfile active = ResolveActiveScenario(current);

        var staticZones = new KeyboardZones(
            ParseOrDefault(StaticZone1Hex, active.Lighting.StaticZones.Zone1),
            ParseOrDefault(StaticZone2Hex, active.Lighting.StaticZones.Zone2),
            ParseOrDefault(StaticZone3Hex, active.Lighting.StaticZones.Zone3),
            ParseOrDefault(StaticZone4Hex, active.Lighting.StaticZones.Zone4),
            StaticBrightness);

        var pulsar = new PulsarEffectConfig(
            SelectedPulsarEffect,
            PulsarSpeed,
            PulsarBrightness,
            PulsarDirection,
            ParseOrDefault(PulsarColorHex, active.Lighting.Pulsar.Color));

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

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            ScenarioProfile active = ResolveActiveScenario(cfg);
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
                swParams);

            List<ScenarioProfile> nextScenarios = cfg.Scenarios
                .Select(s => string.Equals(s.Id, active.Id, StringComparison.OrdinalIgnoreCase)
                    ? s with { Lighting = nextLighting }
                    : s)
                .ToList();

            return cfg with { Scenarios = nextScenarios };
        }, ct);

        _marshalToUi(() => StatusMessage = res.IsOk ? $"Keyboard lighting saved ({layer})." : (res.Message ?? "Failed saving lighting."));
        return res;
    }

    public async Task<HardwareResult> SaveModeLedRulesAsync(CancellationToken ct = default)
    {
        ThermalMode targetMode = SelectedModeLedTarget;
        var rule = new ModeLedRule(ModeLedCode, SelectedModeLedEffect, ModeLedEffectSpeed);
        bool restoreOnExit = RestoreStockModeLedOnExit;

        HardwareResult res = await _host.UpdateAndApplyConfigAsync(cfg =>
        {
            var nextRules = new Dictionary<ThermalMode, ModeLedRule>(cfg.Global.ModeLedRules)
            {
                [targetMode] = rule,
            };

            return cfg with
            {
                Global = cfg.Global with
                {
                    ModeLedRules = nextRules,
                    RestoreStockModeLedOnExit = restoreOnExit,
                },
            };
        }, ct);

        _marshalToUi(() => StatusMessage = res.IsOk ? $"Mode LED saved for {targetMode}." : (res.Message ?? "Failed saving Mode LED."));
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
        _host.ConfigChanged -= OnHostConfigChanged;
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
    }

    private void RemoveSelectedKeyframe()
    {
        if (SelectedKeyframeIndex >= 0 && SelectedKeyframeIndex < TimelineKeyframes.Count)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.RemoveAt(idx);
            SelectedKeyframeIndex = TimelineKeyframes.Count == 0 ? -1 : Math.Clamp(idx, 0, TimelineKeyframes.Count - 1);
        }
    }

    private void MoveSelectedKeyframeUp()
    {
        if (SelectedKeyframeIndex > 0 && SelectedKeyframeIndex < TimelineKeyframes.Count)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.Move(idx, idx - 1);
            SelectedKeyframeIndex = idx - 1;
        }
    }

    private void MoveSelectedKeyframeDown()
    {
        if (SelectedKeyframeIndex >= 0 && SelectedKeyframeIndex < TimelineKeyframes.Count - 1)
        {
            int idx = SelectedKeyframeIndex;
            TimelineKeyframes.Move(idx, idx + 1);
            SelectedKeyframeIndex = idx + 1;
        }
    }

    private void OnEngineFrameRendered(KeyboardZones zones) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            PreviewZones = zones;
        }
    });

    private void OnEngineStateChanged(RgbEngineState state) => _marshalToUi(() =>
    {
        if (!_disposed)
        {
            IsEcAvailable = _host.EcClient.IsAvailable;
            PreviewZones = state.CurrentZones;
        }
    });

    private void OnHostConfigChanged(AppConfig _) => _marshalToUi(LoadFromRuntime);

    private void LoadFromRuntime()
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
            KeyboardLightingConfig l = active.Lighting;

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
            LoadModeLedForTarget();

            RgbEngineState state = _host.RgbAnimationEngine.CurrentState;
            PreviewZones = state.CurrentZones.Brightness > 0 ? state.CurrentZones : l.StaticZones;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void LoadModeLedForTarget()
    {
        AppConfig cfg = _host.CurrentConfig;
        if (cfg.Global.ModeLedRules.TryGetValue(SelectedModeLedTarget, out ModeLedRule? rule))
        {
            ModeLedCode = rule.PresetCode;
            SelectedModeLedEffect = rule.Effect;
            ModeLedEffectSpeed = rule.EffectSpeed;
        }
        else
        {
            ModeLedCode = 3;
            SelectedModeLedEffect = ModeLedEffect.Static;
            ModeLedEffectSpeed = 0;
        }
    }

    private ScenarioProfile ResolveActiveScenario(AppConfig cfg)
    {
        string id = _host.ScenarioEngine.State.ActiveScenarioId;
        return cfg.Scenarios.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? cfg.Scenarios.FirstOrDefault(s => string.Equals(s.Id, cfg.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
            ?? cfg.Scenarios[0];
    }

    private static string ToHex(RgbColor c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static RgbColor ParseOrDefault(string hex, RgbColor fallback) =>
        RgbColor.TryParseHex(hex, out RgbColor parsed) ? parsed : fallback;

    private static Color ToMediaColor(RgbColor c) => Color.FromRgb(c.R, c.G, c.B);

    private static Color ResolveModeLedColor(byte code) => (code & 0x7F) switch
    {
        0 => Color.FromRgb(0x1E, 0x29, 0x3B),
        1 => Color.FromRgb(0x22, 0xC5, 0x5E),
        2 or 9 => Color.FromRgb(0xF8, 0xFA, 0xFC),
        3 or 8 => Color.FromRgb(0x00, 0xAE, 0xC7),
        4 or 50 => Color.FromRgb(0xA8, 0x55, 0xF7),
        5 => Color.FromRgb(0xEC, 0x48, 0x99),
        6 or 27 or 83 => Color.FromRgb(0xF9, 0x73, 0x16),
        7 => Color.FromRgb(0xEF, 0x44, 0x44),
        37 or 46 => Color.FromRgb(0xEA, 0xB3, 0x08),
        39 => Color.FromRgb(0xFB, 0x71, 0x85),
        43 or 86 or 123 => Color.FromRgb(0x3B, 0x82, 0xF6),
        80 => Color.FromRgb(0xF4, 0x3F, 0x5E),
        81 => Color.FromRgb(0xD9, 0x46, 0xEF),
        _ => Color.FromRgb((byte)((code * 37) & 0xFF), (byte)((code * 73 + 64) & 0xFF), (byte)((code * 113 + 96) & 0xFF)),
    };
}
