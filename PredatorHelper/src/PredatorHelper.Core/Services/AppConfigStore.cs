using System.Text.Json;
using System.Text.Json.Serialization;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;

namespace PredatorHelper.Core.Services;

public sealed record ConfigLoadResult(
    AppConfig Config,
    bool RecoveredFromCorruption,
    string? CorruptBackupPath);

public sealed class AppConfigStore
{
    private const double MinSoftwareSpeed = 0.1;
    private const double MaxSoftwareSpeed = 5.0;
    private const int MinKeyframeDurationMs = 50;
    private const int MaxKeyframeDurationMs = 60_000;
    private const int MaxCustomKeyframes = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _configPath;
    private readonly object _sync = new();

    public AppConfigStore()
        : this(DefaultConfigPath)
    {
    }

    public AppConfigStore(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        _configPath = Path.GetFullPath(configPath);
    }

    public static string DefaultConfigPath
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = AppContext.BaseDirectory;
            }

            return Path.Combine(localAppData, "PredatorHelper", "config.json");
        }
    }

    public string ConfigPath => _configPath;

    public ConfigLoadResult Load()
    {
        lock (_sync)
        {
            if (!File.Exists(_configPath))
            {
                return new ConfigLoadResult(
                    AppConfig.CreateDefault(),
                    RecoveredFromCorruption: false,
                    CorruptBackupPath: null);
            }

            AppConfig? loaded;
            try
            {
                using var stream = new FileStream(
                    _configPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                loaded = JsonSerializer.Deserialize<AppConfig>(stream, JsonOptions);
            }
            catch (JsonException)
            {
                return RecoverCorruptFile();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new ConfigLoadResult(
                    AppConfig.CreateDefault(),
                    RecoveredFromCorruption: false,
                    CorruptBackupPath: null);
            }

            if (!TryValidateStructure(loaded, out _))
            {
                return RecoverCorruptFile();
            }

            return new ConfigLoadResult(
                Normalize(loaded!),
                RecoveredFromCorruption: false,
                CorruptBackupPath: null);
        }
    }

    public HardwareResult Save(AppConfig config)
    {
        if (!TryValidateStructure(config, out string validationError))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, validationError);
        }

        AppConfig normalized = Normalize(config);

        lock (_sync)
        {
            string? directory = Path.GetDirectoryName(_configPath);
            string tempPath = _configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool committed = false;

            try
            {
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, normalized, JsonOptions);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, _configPath, overwrite: true);
                committed = true;
                return HardwareResult.Ok();
            }
            catch (UnauthorizedAccessException ex)
            {
                return HardwareResult.Fail(
                    HardwareStatus.AccessDenied,
                    $"Access denied saving configuration '{_configPath}': {ex.Message}");
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or JsonException)
            {
                return HardwareResult.Fail(
                    HardwareStatus.TransportError,
                    $"Failed to save configuration '{_configPath}': {ex.Message}");
            }
            finally
            {
                if (!committed)
                {
                    TryDeleteFile(tempPath);
                }
            }
        }
    }

    private ConfigLoadResult RecoverCorruptFile()
    {
        string corruptPath = _configPath + ".corrupt";
        string? actualBackupPath = null;

        try
        {
            File.Move(_configPath, corruptPath, overwrite: true);
            actualBackupPath = corruptPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            actualBackupPath = null;
        }

        return new ConfigLoadResult(
            AppConfig.CreateDefault(),
            RecoveredFromCorruption: true,
            CorruptBackupPath: actualBackupPath);
    }

    private static bool TryValidateStructure(AppConfig? config, out string validationError)
    {
        if (config is null)
        {
            validationError = "Configuration cannot be null.";
            return false;
        }

        if (config.SchemaVersion <= 0 || config.SchemaVersion > AppConfig.CurrentSchemaVersion)
        {
            validationError = $"Unsupported SchemaVersion {config.SchemaVersion}; expected 1..{AppConfig.CurrentSchemaVersion}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(config.ActiveBaseScenarioId))
        {
            validationError = "ActiveBaseScenarioId cannot be empty.";
            return false;
        }

        if (config.Global is null)
        {
            validationError = "Global hardware configuration cannot be null.";
            return false;
        }

        if (!Enum.IsDefined(config.Global.BlueLight))
        {
            validationError = $"Undefined BlueLightLevel value '{config.Global.BlueLight}'.";
            return false;
        }

        if (config.Global.ModeLedRules is null)
        {
            validationError = "Global.ModeLedRules cannot be null.";
            return false;
        }

        foreach ((ThermalMode mode, ModeLedRule? rule) in config.Global.ModeLedRules)
        {
            if (!Enum.IsDefined(mode))
            {
                validationError = $"Undefined ThermalMode key '{mode}' in Global.ModeLedRules.";
                return false;
            }

            if (rule is null)
            {
                validationError = $"ModeLedRule for '{mode}' cannot be null.";
                return false;
            }

            if (!Enum.IsDefined(rule.Effect))
            {
                validationError = $"Undefined ModeLedEffect '{rule.Effect}' for '{mode}'.";
                return false;
            }
        }

        if (config.ModeGpuOcDefaults is null)
        {
            validationError = "ModeGpuOcDefaults cannot be null.";
            return false;
        }

        foreach (ThermalMode mode in config.ModeGpuOcDefaults.Keys)
        {
            if (!Enum.IsDefined(mode))
            {
                validationError = $"Undefined ThermalMode key '{mode}' in ModeGpuOcDefaults.";
                return false;
            }
        }

        if (config.Scenarios is null || config.Scenarios.Count == 0)
        {
            validationError = "Scenarios must contain at least one scenario profile.";
            return false;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool activeScenarioFound = false;

        foreach (ScenarioProfile? scenario in config.Scenarios)
        {
            if (!TryValidateScenario(scenario, seenIds, out validationError))
            {
                return false;
            }

            if (string.Equals(scenario!.Id, config.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase))
            {
                activeScenarioFound = true;
            }
        }

        if (!activeScenarioFound)
        {
            validationError = $"ActiveBaseScenarioId '{config.ActiveBaseScenarioId}' does not match any scenario.";
            return false;
        }

        validationError = string.Empty;
        return true;
    }

    private static bool TryValidateScenario(
        ScenarioProfile? scenario,
        HashSet<string> seenIds,
        out string validationError)
    {
        if (scenario is null)
        {
            validationError = "Scenarios cannot contain null entries.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(scenario.Id))
        {
            validationError = "Scenario Id cannot be empty.";
            return false;
        }

        if (!seenIds.Add(scenario.Id))
        {
            validationError = $"Duplicate scenario Id '{scenario.Id}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(scenario.Name))
        {
            validationError = $"Scenario '{scenario.Id}' Name cannot be empty.";
            return false;
        }

        if (!Enum.IsDefined(scenario.AcMode))
        {
            validationError = $"Scenario '{scenario.Id}' has undefined AcMode '{scenario.AcMode}'.";
            return false;
        }

        if (!Enum.IsDefined(scenario.DcMode))
        {
            validationError = $"Scenario '{scenario.Id}' has undefined DcMode '{scenario.DcMode}'.";
            return false;
        }

        if (!Enum.IsDefined(scenario.FanMode))
        {
            validationError = $"Scenario '{scenario.Id}' has undefined FanMode '{scenario.FanMode}'.";
            return false;
        }

        if (scenario.Lighting is null)
        {
            validationError = $"Scenario '{scenario.Id}' Lighting cannot be null.";
            return false;
        }

        if (!Enum.IsDefined(scenario.Lighting.ActiveLayer))
        {
            validationError = $"Scenario '{scenario.Id}' has undefined Lighting.ActiveLayer '{scenario.Lighting.ActiveLayer}'.";
            return false;
        }

        if (!Enum.IsDefined(scenario.Lighting.Pulsar.Effect))
        {
            validationError = $"Scenario '{scenario.Id}' has undefined Pulsar.Effect '{scenario.Lighting.Pulsar.Effect}'.";
            return false;
        }

        if (scenario.Lighting.SoftwareEffectId is null)
        {
            validationError = $"Scenario '{scenario.Id}' Lighting.SoftwareEffectId cannot be null.";
            return false;
        }

        if (scenario.Lighting.SoftwareParameters is SoftwareEffectParameters software)
        {
            if (!double.IsFinite(software.Speed))
            {
                validationError = $"Scenario '{scenario.Id}' Lighting.SoftwareParameters.Speed must be finite.";
                return false;
            }

            if (software.CustomKeyframes is not null && software.CustomKeyframes.Any(kf => kf is null))
            {
                validationError = $"Scenario '{scenario.Id}' Lighting.SoftwareParameters.CustomKeyframes cannot contain null entries.";
                return false;
            }
        }

        if (scenario.LinkedExecutables is null || scenario.LinkedExecutables.Any(exe => exe is null))
        {
            validationError = $"Scenario '{scenario.Id}' LinkedExecutables cannot be null or contain null entries.";
            return false;
        }

        if (scenario.CustomFanCurve is not null &&
            (!HasValidCurvePoints(scenario.CustomFanCurve.CpuPoints) ||
             !HasValidCurvePoints(scenario.CustomFanCurve.GpuPoints)))
        {
            validationError = $"Scenario '{scenario.Id}' CustomFanCurve points cannot be null, empty, or contain null entries.";
            return false;
        }

        validationError = string.Empty;
        return true;
    }

    private static bool HasValidCurvePoints(List<FanCurvePoint>? points) =>
        points is not null && points.Count > 0 && points.All(p => p is not null);

    private static AppConfig Normalize(AppConfig config)
    {
        Dictionary<ThermalMode, ModeLedRule> defaultModeLedRules = AppConfig.CreateDefaultModeLedRules();
        var normalizedModeLedRules = new Dictionary<ThermalMode, ModeLedRule>();
        foreach ((ThermalMode mode, ModeLedRule rule) in config.Global.ModeLedRules)
        {
            var normalizedRule = new ModeLedRule(
                PresetCode: ClampByte(rule.PresetCode, 0, 127),
                Effect: rule.Effect,
                EffectSpeed: ClampByte(rule.EffectSpeed, 0, 9),
                CustomColor: rule.CustomColor,
                CustomBrightness: ClampByte(rule.CustomBrightness, 0, 100),
                Source: rule.Source,
                CycleColors: rule.CycleColors?.Take(ModeLedCycle.MaxColors).ToList(),
                CycleTimePerColorMs: (int)Math.Clamp(
                    rule.CycleTimePerColorMs,
                    ModeLedCycle.MinTimePerColor.TotalMilliseconds,
                    ModeLedCycle.MaxTimePerColor.TotalMilliseconds),
                CycleFade: rule.CycleFade);

            // A source this build doesn't know, or one missing its colours, falls back to the preset.
            bool sourceUsable = normalizedRule.Source switch
            {
                ModeLedSource.Preset => true,
                ModeLedSource.CustomColor => normalizedRule.IsCustomColor,
                ModeLedSource.ColorCycle => normalizedRule.IsColorCycle,
                _ => false,
            };
            normalizedModeLedRules[mode] = sourceUsable ? normalizedRule : normalizedRule with { Source = ModeLedSource.Preset };
        }

        foreach ((ThermalMode mode, ModeLedRule fallbackRule) in defaultModeLedRules)
        {
            normalizedModeLedRules.TryAdd(mode, fallbackRule);
        }

        GlobalHardwareConfig normalizedGlobal = config.Global with
        {
            ModeLedRules = normalizedModeLedRules,
            // A number this build doesn't know (written by a newer one) falls back to the default.
            ModeKeyBehavior = Enum.IsDefined(config.Global.ModeKeyBehavior)
                ? config.Global.ModeKeyBehavior
                : ModeKeyBehavior.CycleModes,
            OverlayCorner = Enum.IsDefined(config.Global.OverlayCorner) ? config.Global.OverlayCorner : OverlayCorner.TopLeft,
            OverlayOpacityPercent = Math.Clamp(config.Global.OverlayOpacityPercent, GlobalHardwareConfig.MinOverlayOpacityPercent, 100),
            OverlayLayout = Enum.IsDefined(config.Global.OverlayLayout) ? config.Global.OverlayLayout : OverlayLayout.Full,
            OverlaySize = Enum.IsDefined(config.Global.OverlaySize) ? config.Global.OverlaySize : OverlaySize.Normal,
        };

        Dictionary<ThermalMode, GpuClockOffset> defaultGpuOc = AppConfig.CreateDefaultModeGpuOcDefaults();
        var normalizedGpuOcDefaults = new Dictionary<ThermalMode, GpuClockOffset>();
        foreach ((ThermalMode mode, GpuClockOffset offset) in config.ModeGpuOcDefaults)
        {
            normalizedGpuOcDefaults[mode] = ClampGpuOffset(offset);
        }

        foreach ((ThermalMode mode, GpuClockOffset fallbackOffset) in defaultGpuOc)
        {
            normalizedGpuOcDefaults.TryAdd(mode, fallbackOffset);
        }

        var normalizedScenarios = new List<ScenarioProfile>(config.Scenarios.Count);
        foreach (ScenarioProfile scenario in config.Scenarios)
        {
            FanCurveConfig? normalizedCurve = scenario.CustomFanCurve is null
                ? null
                : new FanCurveConfig(
                    CpuPoints: scenario.CustomFanCurve.CpuPoints.Select(ClampFanCurvePoint).ToList(),
                    GpuPoints: scenario.CustomFanCurve.GpuPoints.Select(ClampFanCurvePoint).ToList(),
                    HysteresisC: Math.Clamp(scenario.CustomFanCurve.HysteresisC, 0, 20),
                    MinStepPercent: Math.Clamp(scenario.CustomFanCurve.MinStepPercent, 0, 50),
                    CpuEmergencyTempC: Math.Clamp(scenario.CustomFanCurve.CpuEmergencyTempC, 60, 105),
                    GpuEmergencyTempC: Math.Clamp(scenario.CustomFanCurve.GpuEmergencyTempC, 60, 105));

            GpuClockOffset? normalizedOverride = scenario.GpuOcOverride.HasValue
                ? ClampGpuOffset(scenario.GpuOcOverride.Value)
                : null;

            KeyboardZones staticZones = scenario.Lighting.StaticZones with
            {
                Brightness = ClampByte(scenario.Lighting.StaticZones.Brightness, 0, 100),
            };

            PulsarEffectConfig pulsar = scenario.Lighting.Pulsar with
            {
                Speed = ClampByte(scenario.Lighting.Pulsar.Speed, 1, 9),
                Brightness = ClampByte(scenario.Lighting.Pulsar.Brightness, 0, 100),
            };

            KeyboardLightingConfig normalizedLighting = scenario.Lighting with
            {
                StaticZones = staticZones,
                Pulsar = pulsar,
                SoftwareBrightness = ClampByte(scenario.Lighting.SoftwareBrightness, 0, 100),
                SoftwareFpsCap = Math.Clamp(scenario.Lighting.SoftwareFpsCap, 1, 60),
                SoftwareParameters = scenario.Lighting.SoftwareParameters is null
                    ? null
                    : NormalizeSoftwareParameters(scenario.Lighting.SoftwareParameters),
            };

            normalizedScenarios.Add(scenario with
            {
                ManualCpuFanPercent = Math.Clamp(scenario.ManualCpuFanPercent, 0, 100),
                ManualGpuFanPercent = Math.Clamp(scenario.ManualGpuFanPercent, 0, 100),
                CustomFanCurve = normalizedCurve,
                GpuOcOverride = normalizedOverride,
                Lighting = normalizedLighting,
                LinkedExecutables = [.. scenario.LinkedExecutables],
                // A sound mode this build doesn't know (written by a newer one) leaves the sound mode alone.
                AudioPreset = scenario.AudioPreset is { } preset && Enum.IsDefined(preset) ? preset : null,
            });
        }

        return config with
        {
            Global = normalizedGlobal,
            ModeGpuOcDefaults = normalizedGpuOcDefaults,
            Scenarios = normalizedScenarios,
        };
    }

    private static byte ClampByte(byte value, int min, int max) =>
        (byte)Math.Clamp((int)value, min, max);

    private static SoftwareEffectParameters NormalizeSoftwareParameters(SoftwareEffectParameters parameters)
    {
        double clampedSpeed = Math.Clamp(parameters.Speed, MinSoftwareSpeed, MaxSoftwareSpeed);

        List<RgbTimelineKeyframe>? normalizedKeyframes = null;
        if (parameters.CustomKeyframes is not null)
        {
            int count = Math.Min(parameters.CustomKeyframes.Count, MaxCustomKeyframes);
            normalizedKeyframes = new List<RgbTimelineKeyframe>(count);
            for (int i = 0; i < count; i++)
            {
                RgbTimelineKeyframe frame = parameters.CustomKeyframes[i];
                normalizedKeyframes.Add(frame with
                {
                    DurationMs = Math.Clamp(frame.DurationMs, MinKeyframeDurationMs, MaxKeyframeDurationMs),
                });
            }
        }

        return parameters with
        {
            Speed = clampedSpeed,
            CustomKeyframes = normalizedKeyframes,
        };
    }

    private static FanCurvePoint ClampFanCurvePoint(FanCurvePoint point) =>
        new(
            TempC: Math.Clamp(point.TempC, 0, 115),
            SpeedPercent: Math.Clamp(point.SpeedPercent, 0, 100));

    private static GpuClockOffset ClampGpuOffset(GpuClockOffset offset) =>
        new(
            CoreMhz: Math.Clamp(offset.CoreMhz, INvApiController.MinCoreOffsetMhz, INvApiController.MaxCoreOffsetMhz),
            MemoryMhz: Math.Clamp(offset.MemoryMhz, INvApiController.MinMemOffsetMhz, INvApiController.MaxMemOffsetMhz));

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
