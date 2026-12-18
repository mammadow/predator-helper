using System.Text.Json.Serialization;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Core.Config;

public enum KeyboardLightingLayer
{
    HardwareStatic,
    HardwarePulsar,
    SoftwareEffect,
}

/// <summary>What a press of the laptop's Mode key does (PredatorSense's "Mode switch key behavior").</summary>
public enum ModeKeyBehavior
{
    /// <summary>Each press goes to the next mode: Quiet, Balanced, Performance, Turbo on AC; Eco to Performance on battery.</summary>
    CycleModes,

    /// <summary>
    /// A press switches to Turbo, the next one back to the mode used before. Turbo needs AC power, so on battery
    /// Performance takes its place.
    /// </summary>
    TurboToggle,
}

/// <summary>Where the in-game overlay sits on the screen the game is on.</summary>
public enum OverlayCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>How much the in-game overlay shows.</summary>
public enum OverlayLayout
{
    /// <summary>A card with the mode, frame rate and frame times, CPU, GPU, memory, fans and (on battery) the battery.</summary>
    Full,

    /// <summary>One line: the frame rate and the CPU and GPU temperatures.</summary>
    Compact,
}

/// <summary>How big the in-game overlay is drawn, for high-resolution screens or a smaller footprint.</summary>
public enum OverlaySize
{
    Small,
    Normal,
    Large,
}

public sealed record FanCurvePoint(int TempC, int SpeedPercent);

public sealed record FanCurveConfig(
    List<FanCurvePoint> CpuPoints,
    List<FanCurvePoint> GpuPoints,
    int HysteresisC = 2,
    int MinStepPercent = 2,
    int CpuEmergencyTempC = 95,
    int GpuEmergencyTempC = 86);

/// <summary>Where the Mode button LED's colour comes from in one performance mode.</summary>
public enum ModeLedSource
{
    /// <summary>One of the firmware's 128 presets, set with opcode 0xCD (which flashes).</summary>
    Preset,

    /// <summary>Any colour at a brightness, written to the button's own colour store with no flash.</summary>
    CustomColor,

    /// <summary>2–8 colours the app cycles through in software, one frame at a time.</summary>
    ColorCycle,
}

/// <summary>
/// What the Mode button LED shows in one performance mode. <see cref="Source"/> picks which of the settings
/// apply; the others are kept, so switching back restores what was picked before. <see cref="CustomBrightness"/>
/// (0–100) applies to the custom colour and the cycle; presets always show at full brightness.
/// <see cref="Effect"/> and <see cref="EffectSpeed"/> apply to presets and the custom colour.
/// </summary>
public sealed record ModeLedRule(
    byte PresetCode,
    ModeLedEffect Effect = ModeLedEffect.Static,
    byte EffectSpeed = 0,
    RgbColor? CustomColor = null,
    byte CustomBrightness = ModeLedRule.DefaultCustomBrightness,
    ModeLedSource Source = ModeLedSource.Preset,
    IReadOnlyList<RgbColor>? CycleColors = null,
    int CycleTimePerColorMs = ModeLedRule.DefaultCycleTimePerColorMs,
    bool CycleFade = true)
{
    public const byte DefaultCustomBrightness = 100;
    public const int DefaultCycleTimePerColorMs = 2000;

    /// <summary>True when the custom colour is the one in use (and there is one).</summary>
    [JsonIgnore]
    public bool IsCustomColor => Source == ModeLedSource.CustomColor && CustomColor.HasValue;

    /// <summary>True when the software colour cycle is the one in use (and it has enough colours).</summary>
    [JsonIgnore]
    public bool IsColorCycle => Source == ModeLedSource.ColorCycle && CycleColors is { Count: >= ModeLedCycle.MinColors };

    /// <summary>The cycle to run, or null when this rule doesn't use one.</summary>
    public ModeLedCycle? ToCycle() =>
        IsColorCycle
            ? new ModeLedCycle(CycleColors!, TimeSpan.FromMilliseconds(CycleTimePerColorMs), CycleFade)
            : null;

    public bool Equals(ModeLedRule? other) =>
        other is not null &&
        PresetCode == other.PresetCode &&
        Effect == other.Effect &&
        EffectSpeed == other.EffectSpeed &&
        CustomColor == other.CustomColor &&
        CustomBrightness == other.CustomBrightness &&
        Source == other.Source &&
        CycleTimePerColorMs == other.CycleTimePerColorMs &&
        CycleFade == other.CycleFade &&
        (ReferenceEquals(CycleColors, other.CycleColors) ||
            (CycleColors is not null && other.CycleColors is not null && CycleColors.SequenceEqual(other.CycleColors)));

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PresetCode);
        hash.Add(Effect);
        hash.Add(EffectSpeed);
        hash.Add(CustomColor);
        hash.Add(CustomBrightness);
        hash.Add(Source);
        hash.Add(CycleTimePerColorMs);
        hash.Add(CycleFade);
        if (CycleColors is not null)
        {
            foreach (RgbColor c in CycleColors)
            {
                hash.Add(c);
            }
        }

        return hash.ToHashCode();
    }
}

public sealed record RgbTimelineKeyframe(
    int DurationMs,
    RgbColor Zone1,
    RgbColor Zone2,
    RgbColor Zone3,
    RgbColor Zone4,
    bool SmoothTransition = true);

public sealed record SoftwareEffectParameters(
    double Speed = 1.0,
    bool Reversed = false,
    RgbColor PrimaryColor = default,
    RgbColor SecondaryColor = default,
    List<RgbTimelineKeyframe>? CustomKeyframes = null)
{
    public static readonly RgbColor DefaultPrimaryColor = new(0x00, 0xAE, 0xC7);
    public static readonly RgbColor DefaultSecondaryColor = new(0xFF, 0x20, 0x60);

    /// <summary>
    /// Parameterless JSON deserialization constructor so omitted fields in partial JSON
    /// retain Predator Cyan primary and vivid magenta-red secondary defaults.
    /// </summary>
    [JsonConstructor]
    public SoftwareEffectParameters()
        : this(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: DefaultPrimaryColor,
            SecondaryColor: DefaultSecondaryColor,
            CustomKeyframes: null)
    {
    }

    public static SoftwareEffectParameters CreateDefault() => new();

    public bool Equals(SoftwareEffectParameters? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (!EqualityComparer<double>.Default.Equals(Speed, other.Speed) ||
            Reversed != other.Reversed ||
            PrimaryColor != other.PrimaryColor ||
            SecondaryColor != other.SecondaryColor)
        {
            return false;
        }

        if (ReferenceEquals(CustomKeyframes, other.CustomKeyframes))
        {
            return true;
        }

        if (CustomKeyframes is null || other.CustomKeyframes is null)
        {
            return false;
        }

        return CustomKeyframes.SequenceEqual(other.CustomKeyframes);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Speed);
        hash.Add(Reversed);
        hash.Add(PrimaryColor);
        hash.Add(SecondaryColor);

        if (CustomKeyframes is not null)
        {
            hash.Add(CustomKeyframes.Count);
            foreach (RgbTimelineKeyframe frame in CustomKeyframes)
            {
                hash.Add(frame);
            }
        }

        return hash.ToHashCode();
    }
}

/// <param name="ColorCorrection">
/// Correct colors for the measured keyboard so the keys show the picked sRGB color (white looks white).
/// False sends the picked bytes unchanged. Has no effect on keyboards without a measured profile.
/// </param>
public sealed record KeyboardLightingConfig(
    KeyboardLightingLayer ActiveLayer,
    KeyboardZones StaticZones,
    PulsarEffectConfig Pulsar,
    string SoftwareEffectId,
    byte SoftwareBrightness,
    int SoftwareFpsCap = 24,
    bool PauseSoftwareOnBattery = true,
    SoftwareEffectParameters? SoftwareParameters = null,
    bool ColorCorrection = true);

/// <param name="AudioPreset">
/// DTS:X Ultra sound mode (PredatorSense's TrueHarmony preset) to switch to with this scenario; null leaves the
/// sound mode alone.
/// </param>
public sealed record ScenarioProfile(
    string Id,
    string Name,
    ThermalMode AcMode,
    ThermalMode DcMode,
    FanMode FanMode,
    int ManualCpuFanPercent,
    int ManualGpuFanPercent,
    FanCurveConfig? CustomFanCurve,
    GpuClockOffset? GpuOcOverride,
    KeyboardLightingConfig Lighting,
    int? RefreshRateOverrideHz,
    bool LockWindowsKey,
    List<string> LinkedExecutables,
    bool UseFixedFanSpeed = false,
    AudioPreset? AudioPreset = null);

/// <param name="AcknowledgedHardwareId">
/// Model and BIOS (<see cref="SystemIdentity.Id"/>) the user chose to run on despite the startup
/// hardware warning; null until then. Another model or BIOS version is asked about again.
/// </param>
public sealed record GlobalHardwareConfig(
    bool BatteryChargeLimit80,
    bool UsbPowerOffCharging,
    bool BootAnimationSound,
    bool KeyboardTimeout30s,
    bool LcdOverdrive,
    BlueLightLevel BlueLight,
    bool Auto60HzOnBattery,
    bool ShowModeOsd,
    bool RestoreStockModeLedOnExit,
    ushort PredatorKeyMakeCode,
    ushort PredatorKeyFlags,
    Dictionary<ThermalMode, ModeLedRule> ModeLedRules,
    string? AcknowledgedHardwareId = null,
    ModeKeyBehavior ModeKeyBehavior = ModeKeyBehavior.CycleModes,
    bool OverlayHotkeyEnabled = true,
    OverlayCorner OverlayCorner = OverlayCorner.TopLeft,
    int OverlayOpacityPercent = GlobalHardwareConfig.DefaultOverlayOpacityPercent,
    bool OverlayShowFps = true,
    OverlayLayout OverlayLayout = OverlayLayout.Full,
    OverlaySize OverlaySize = OverlaySize.Normal)
{
    public const int DefaultOverlayOpacityPercent = 85;
    public const int MinOverlayOpacityPercent = 40;

    /// <summary>
    /// Parameterless JSON deserialization constructor so omitted scalar fields in partial JSON
    /// retain PHN16-71 defaults instead of falling back to CLR zero/false defaults.
    /// </summary>
    [JsonConstructor]
    public GlobalHardwareConfig()
        : this(
            BatteryChargeLimit80: false,
            UsbPowerOffCharging: false,
            BootAnimationSound: true,
            KeyboardTimeout30s: true,
            LcdOverdrive: true,
            BlueLight: BlueLightLevel.Off,
            Auto60HzOnBattery: true,
            ShowModeOsd: true,
            RestoreStockModeLedOnExit: true,
            PredatorKeyMakeCode: 0x75,
            PredatorKeyFlags: RawInputParser.RiKeyE0,
            ModeLedRules: [],
            AcknowledgedHardwareId: null,
            ModeKeyBehavior: ModeKeyBehavior.CycleModes,
            OverlayHotkeyEnabled: true,
            OverlayCorner: OverlayCorner.TopLeft,
            OverlayOpacityPercent: DefaultOverlayOpacityPercent,
            OverlayShowFps: true,
            OverlayLayout: OverlayLayout.Full,
            OverlaySize: OverlaySize.Normal)
    {
    }
}

public sealed record AppConfig(
    int SchemaVersion,
    string ActiveBaseScenarioId,
    GlobalHardwareConfig Global,
    Dictionary<ThermalMode, GpuClockOffset> ModeGpuOcDefaults,
    List<ScenarioProfile> Scenarios)
{
    public const int CurrentSchemaVersion = 1;

    public static Dictionary<ThermalMode, ModeLedRule> CreateDefaultModeLedRules() => new()
    {
        [ThermalMode.Eco] = new(ThermalModeMap.ToStockLedCode(ThermalMode.Eco), ModeLedEffect.Static, 0),
        [ThermalMode.Quiet] = new(ThermalModeMap.ToStockLedCode(ThermalMode.Quiet), ModeLedEffect.Static, 0),
        [ThermalMode.Balanced] = new(ThermalModeMap.ToStockLedCode(ThermalMode.Balanced), ModeLedEffect.Static, 0),
        [ThermalMode.Performance] = new(ThermalModeMap.ToStockLedCode(ThermalMode.Performance), ModeLedEffect.Static, 0),
        [ThermalMode.Turbo] = new(ThermalModeMap.ToStockLedCode(ThermalMode.Turbo), ModeLedEffect.Static, 0),
    };

    public static Dictionary<ThermalMode, GpuClockOffset> CreateDefaultModeGpuOcDefaults() => new()
    {
        [ThermalMode.Eco] = GpuClockOffset.Stock,
        [ThermalMode.Quiet] = GpuClockOffset.Stock,
        [ThermalMode.Balanced] = GpuClockOffset.Stock,
        [ThermalMode.Performance] = GpuClockOffset.Stock,
        [ThermalMode.Turbo] = GpuClockOffset.PredatorTurbo,
    };

    public static FanCurveConfig CreateDefaultFanCurve() => new(
        CpuPoints:
        [
            new FanCurvePoint(40, 20),
            new FanCurvePoint(55, 35),
            new FanCurvePoint(65, 50),
            new FanCurvePoint(75, 68),
            new FanCurvePoint(85, 85),
            new FanCurvePoint(93, 100),
        ],
        GpuPoints:
        [
            new FanCurvePoint(40, 20),
            new FanCurvePoint(50, 32),
            new FanCurvePoint(60, 48),
            new FanCurvePoint(70, 65),
            new FanCurvePoint(78, 82),
            new FanCurvePoint(85, 100),
        ],
        HysteresisC: 2,
        MinStepPercent: 2,
        CpuEmergencyTempC: 95,
        GpuEmergencyTempC: 86);

    public static AppConfig CreateDefault()
    {
        var predatorCyan = new RgbColor(0x00, 0xAE, 0xC7);
        var gamingRed = new RgbColor(0xFF, 0x20, 0x20);
        var quietBlue = new RgbColor(0x30, 0x60, 0xFF);

        var global = new GlobalHardwareConfig() with
        {
            ModeLedRules = CreateDefaultModeLedRules(),
        };

        var dailyUse = new ScenarioProfile(
            Id: "daily-use",
            Name: "Daily Use",
            AcMode: ThermalMode.Balanced,
            DcMode: ThermalMode.Balanced,
            FanMode: FanMode.Auto,
            ManualCpuFanPercent: 50,
            ManualGpuFanPercent: 50,
            CustomFanCurve: CreateDefaultFanCurve(),
            GpuOcOverride: null,
            Lighting: new KeyboardLightingConfig(
                ActiveLayer: KeyboardLightingLayer.HardwareStatic,
                StaticZones: new KeyboardZones(predatorCyan, predatorCyan, predatorCyan, predatorCyan, 100),
                Pulsar: new PulsarEffectConfig(PulsarEffect.Static, 5, 100, 1, predatorCyan),
                SoftwareEffectId: "gradient-wave",
                SoftwareBrightness: 100,
                SoftwareFpsCap: 24,
                PauseSoftwareOnBattery: true,
                SoftwareParameters: SoftwareEffectParameters.CreateDefault()),
            RefreshRateOverrideHz: null,
            LockWindowsKey: false,
            LinkedExecutables: []);

        var gaming = new ScenarioProfile(
            Id: "gaming",
            Name: "Gaming",
            AcMode: ThermalMode.Turbo,
            DcMode: ThermalMode.Performance,
            FanMode: FanMode.Auto,
            ManualCpuFanPercent: 75,
            ManualGpuFanPercent: 75,
            CustomFanCurve: CreateDefaultFanCurve(),
            GpuOcOverride: null,
            Lighting: new KeyboardLightingConfig(
                ActiveLayer: KeyboardLightingLayer.HardwareStatic,
                StaticZones: new KeyboardZones(gamingRed, gamingRed, gamingRed, gamingRed, 100),
                Pulsar: new PulsarEffectConfig(PulsarEffect.Wave, 5, 100, 1, gamingRed),
                SoftwareEffectId: "gradient-wave",
                SoftwareBrightness: 100,
                SoftwareFpsCap: 24,
                PauseSoftwareOnBattery: true,
                SoftwareParameters: SoftwareEffectParameters.CreateDefault()),
            RefreshRateOverrideHz: null,
            LockWindowsKey: false,
            LinkedExecutables: []);

        var quiet = new ScenarioProfile(
            Id: "quiet",
            Name: "Quiet",
            AcMode: ThermalMode.Quiet,
            DcMode: ThermalMode.Eco,
            FanMode: FanMode.Auto,
            ManualCpuFanPercent: 30,
            ManualGpuFanPercent: 30,
            CustomFanCurve: CreateDefaultFanCurve(),
            GpuOcOverride: null,
            Lighting: new KeyboardLightingConfig(
                ActiveLayer: KeyboardLightingLayer.HardwareStatic,
                StaticZones: new KeyboardZones(quietBlue, quietBlue, quietBlue, quietBlue, 60),
                Pulsar: new PulsarEffectConfig(PulsarEffect.Breathing, 3, 60, 1, quietBlue),
                SoftwareEffectId: "breathing",
                SoftwareBrightness: 60,
                SoftwareFpsCap: 24,
                PauseSoftwareOnBattery: true,
                SoftwareParameters: SoftwareEffectParameters.CreateDefault()),
            RefreshRateOverrideHz: null,
            LockWindowsKey: false,
            LinkedExecutables: []);

        return new AppConfig(
            SchemaVersion: CurrentSchemaVersion,
            ActiveBaseScenarioId: dailyUse.Id,
            Global: global,
            ModeGpuOcDefaults: CreateDefaultModeGpuOcDefaults(),
            Scenarios: [dailyUse, gaming, quiet]);
    }
}
