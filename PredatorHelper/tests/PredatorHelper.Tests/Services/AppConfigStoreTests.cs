using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class AppConfigStoreTests : IDisposable
{
    private static readonly JsonSerializerOptions TestJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _tempDir;

    public AppConfigStoreTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PredatorHelperConfigTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }

    [Fact]
    public void Load_WhenFileMissing_ReturnsDefaultsWithThreeScenariosAndTurboOc()
    {
        string configPath = Path.Combine(_tempDir, "PredatorHelper", "config.json");
        var store = new AppConfigStore(configPath);

        ConfigLoadResult result = store.Load();

        Assert.False(result.RecoveredFromCorruption);
        Assert.Null(result.CorruptBackupPath);
        Assert.False(File.Exists(configPath));

        AppConfig cfg = result.Config;
        Assert.Equal(1, cfg.SchemaVersion);
        Assert.Equal(3, cfg.Scenarios.Count);

        ScenarioProfile dailyUse = Assert.Single(cfg.Scenarios, s => s.Name == "Daily Use");
        ScenarioProfile gaming = Assert.Single(cfg.Scenarios, s => s.Name == "Gaming");
        ScenarioProfile quiet = Assert.Single(cfg.Scenarios, s => s.Name == "Quiet");

        Assert.Equal(dailyUse.Id, cfg.ActiveBaseScenarioId);
        Assert.Equal(ThermalMode.Balanced, dailyUse.AcMode);
        Assert.Equal(ThermalMode.Balanced, dailyUse.DcMode);
        Assert.Equal(ThermalMode.Turbo, gaming.AcMode);
        Assert.Equal(ThermalMode.Performance, gaming.DcMode);
        Assert.Equal(ThermalMode.Quiet, quiet.AcMode);
        Assert.Equal(ThermalMode.Eco, quiet.DcMode);

        Assert.NotSame(dailyUse.CustomFanCurve, gaming.CustomFanCurve);
        Assert.NotSame(gaming.CustomFanCurve, quiet.CustomFanCurve);
        Assert.NotSame(dailyUse.CustomFanCurve, quiet.CustomFanCurve);
        Assert.NotSame(dailyUse.CustomFanCurve!.CpuPoints, gaming.CustomFanCurve!.CpuPoints);
        Assert.NotSame(dailyUse.CustomFanCurve.GpuPoints, gaming.CustomFanCurve.GpuPoints);
        Assert.NotSame(dailyUse.LinkedExecutables, gaming.LinkedExecutables);

        Assert.Equal(new GpuClockOffset(100, 200), cfg.ModeGpuOcDefaults[ThermalMode.Turbo]);
        Assert.Equal(new GpuClockOffset(0, 0), cfg.ModeGpuOcDefaults[ThermalMode.Eco]);
        Assert.Equal(new GpuClockOffset(0, 0), cfg.ModeGpuOcDefaults[ThermalMode.Quiet]);
        Assert.Equal(new GpuClockOffset(0, 0), cfg.ModeGpuOcDefaults[ThermalMode.Balanced]);
        Assert.Equal(new GpuClockOffset(0, 0), cfg.ModeGpuOcDefaults[ThermalMode.Performance]);

        foreach (ThermalMode mode in Enum.GetValues<ThermalMode>())
        {
            Assert.True(cfg.Global.ModeLedRules.ContainsKey(mode), $"Missing ModeLedRule for {mode}.");
        }

        foreach (ScenarioProfile scenario in cfg.Scenarios)
        {
            Assert.NotNull(scenario.CustomFanCurve);
            Assert.Equal(6, scenario.CustomFanCurve!.CpuPoints.Count);
            Assert.Equal(6, scenario.CustomFanCurve.GpuPoints.Count);
            Assert.Equal(95, scenario.CustomFanCurve.CpuEmergencyTempC);
            Assert.Equal(86, scenario.CustomFanCurve.GpuEmergencyTempC);
            Assert.Equal(2, scenario.CustomFanCurve.HysteresisC);
            Assert.Equal(2, scenario.CustomFanCurve.MinStepPercent);
        }

        Assert.Equal((ushort)0x75, cfg.Global.PredatorKeyMakeCode);
        Assert.Equal((ushort)0x02, cfg.Global.PredatorKeyFlags);

        Assert.NotNull(dailyUse.Lighting.SoftwareParameters);
        Assert.NotNull(gaming.Lighting.SoftwareParameters);
        Assert.NotNull(quiet.Lighting.SoftwareParameters);
        Assert.NotSame(dailyUse.Lighting.SoftwareParameters, gaming.Lighting.SoftwareParameters);
        Assert.Equal(1.0, dailyUse.Lighting.SoftwareParameters!.Speed);
        Assert.False(dailyUse.Lighting.SoftwareParameters.Reversed);
        Assert.Equal(new RgbColor(0x00, 0xAE, 0xC7), dailyUse.Lighting.SoftwareParameters.PrimaryColor);
        Assert.Equal(SoftwareEffectParameters.DefaultSecondaryColor, dailyUse.Lighting.SoftwareParameters.SecondaryColor);
        Assert.Null(dailyUse.Lighting.SoftwareParameters.CustomKeyframes);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsAllFieldsCleanly()
    {
        string configDir = Path.Combine(_tempDir, "nested");
        string configPath = Path.Combine(configDir, "config.json");
        var store = new AppConfigStore(configPath);

        AppConfig defaults = AppConfig.CreateDefault();
        var customModeLedRules = new Dictionary<ThermalMode, ModeLedRule>
        {
            [ThermalMode.Eco] = new(1, ModeLedEffect.Static, 0),
            [ThermalMode.Quiet] = new(8, ModeLedEffect.Breathing, 3),
            [ThermalMode.Balanced] = new(3, ModeLedEffect.Static, 0),
            [ThermalMode.Performance] = new(4, ModeLedEffect.Cycle, 6),
            [ThermalMode.Turbo] = new(7, ModeLedEffect.Breathing, 4),
        };

        var modifiedGlobal = defaults.Global with
        {
            BatteryChargeLimit80 = true,
            UsbPowerOffCharging = true,
            BootAnimationSound = false,
            KeyboardTimeout30s = false,
            LcdOverdrive = false,
            BlueLight = BlueLightLevel.High,
            Auto60HzOnBattery = false,
            ShowModeOsd = false,
            RestoreStockModeLedOnExit = false,
            PredatorKeyMakeCode = 0x76,
            PredatorKeyFlags = 0x00,
            ModeLedRules = customModeLedRules,
        };

        var modifiedGpuOcDefaults = new Dictionary<ThermalMode, GpuClockOffset>
        {
            [ThermalMode.Eco] = new(0, 0),
            [ThermalMode.Quiet] = new(-50, 0),
            [ThermalMode.Balanced] = new(25, 50),
            [ThermalMode.Performance] = new(75, 100),
            [ThermalMode.Turbo] = new(120, 240),
        };

        var customCurve = new FanCurveConfig(
            CpuPoints:
            [
                new FanCurvePoint(40, 20),
                new FanCurvePoint(55, 35),
                new FanCurvePoint(70, 55),
                new FanCurvePoint(80, 75),
                new FanCurvePoint(88, 90),
                new FanCurvePoint(94, 100),
            ],
            GpuPoints:
            [
                new FanCurvePoint(40, 25),
                new FanCurvePoint(52, 40),
                new FanCurvePoint(64, 58),
                new FanCurvePoint(72, 74),
                new FanCurvePoint(79, 88),
                new FanCurvePoint(85, 100),
            ],
            HysteresisC: 3,
            MinStepPercent: 4,
            CpuEmergencyTempC: 94,
            GpuEmergencyTempC: 85);

        var modifiedGaming = new ScenarioProfile(
            Id: "gaming",
            Name: "Gaming",
            AcMode: ThermalMode.Turbo,
            DcMode: ThermalMode.Balanced,
            FanMode: FanMode.Custom,
            ManualCpuFanPercent: 80,
            ManualGpuFanPercent: 85,
            CustomFanCurve: customCurve,
            GpuOcOverride: new GpuClockOffset(140, 300),
            Lighting: new KeyboardLightingConfig(
                ActiveLayer: KeyboardLightingLayer.HardwarePulsar,
                StaticZones: new KeyboardZones(
                    new RgbColor(255, 10, 20),
                    new RgbColor(20, 255, 30),
                    new RgbColor(30, 40, 255),
                    new RgbColor(255, 255, 0),
                    Brightness: 85),
                Pulsar: new PulsarEffectConfig(
                    PulsarEffect.Wave,
                    Speed: 7,
                    Brightness: 90,
                    Direction: 2,
                    Color: new RgbColor(0, 174, 199)),
                SoftwareEffectId: "audio-visualizer",
                SoftwareBrightness: 75,
                SoftwareFpsCap: 30,
                PauseSoftwareOnBattery: false),
            RefreshRateOverrideHz: 165,
            LockWindowsKey: true,
            LinkedExecutables: ["cyberpunk2077.exe", "eldenring.exe"]);

        var modifiedDaily = defaults.Scenarios[0] with
        {
            Lighting = defaults.Scenarios[0].Lighting with
            {
                ActiveLayer = KeyboardLightingLayer.SoftwareEffect,
                SoftwareEffectId = "temp-reactive",
                SoftwareBrightness = 65,
                SoftwareFpsCap = 20,
            },
            LinkedExecutables = ["code.exe"],
        };

        var expected = new AppConfig(
            SchemaVersion: 1,
            ActiveBaseScenarioId: "gaming",
            Global: modifiedGlobal,
            ModeGpuOcDefaults: modifiedGpuOcDefaults,
            Scenarios: [modifiedDaily, modifiedGaming, defaults.Scenarios[2]]);

        HardwareResult saveResult = store.Save(expected);
        Assert.True(saveResult.IsOk, saveResult.Message);
        Assert.True(File.Exists(configPath));
        Assert.Empty(Directory.GetFiles(configDir, "*.tmp"));

        string savedJson = File.ReadAllText(configPath);
        Assert.Contains("\"Turbo\"", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"HardwarePulsar\"", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"Breathing\"", savedJson, StringComparison.Ordinal);
        Assert.Contains("\"High\"", savedJson, StringComparison.Ordinal);

        var reloadedStore = new AppConfigStore(configPath);
        ConfigLoadResult loadedResult = reloadedStore.Load();

        Assert.False(loadedResult.RecoveredFromCorruption);
        Assert.Null(loadedResult.CorruptBackupPath);
        AssertConfigEquivalent(expected, loadedResult.Config);
    }

    [Fact]
    public void Save_WhenOverwritingExistingFile_ReplacesContentAndLeavesNoTempFiles()
    {
        string configDir = Path.Combine(_tempDir, "overwrite");
        string configPath = Path.Combine(configDir, "config.json");
        var store = new AppConfigStore(configPath);

        AppConfig initial = AppConfig.CreateDefault();
        Assert.True(store.Save(initial).IsOk);

        AppConfig updated = initial with
        {
            ActiveBaseScenarioId = "gaming",
            Global = initial.Global with { BatteryChargeLimit80 = true },
        };

        HardwareResult overwriteResult = store.Save(updated);
        Assert.True(overwriteResult.IsOk, overwriteResult.Message);
        Assert.Empty(Directory.GetFiles(configDir, "*.tmp"));

        ConfigLoadResult reloaded = new AppConfigStore(configPath).Load();
        Assert.False(reloaded.RecoveredFromCorruption);
        AssertConfigEquivalent(updated, reloaded.Config);
    }

    [Theory]
    [MemberData(nameof(GetCorruptJsonPayloads))]
    public void Load_WhenJsonCorrupt_BacksUpToCorruptFileAndReturnsDefaults(string caseName, string corruptPayload)
    {
        _ = caseName;
        string configPath = Path.Combine(_tempDir, "config.json");
        byte[] originalBytes = Encoding.UTF8.GetBytes(corruptPayload);
        File.WriteAllBytes(configPath, originalBytes);

        var store = new AppConfigStore(configPath);
        ConfigLoadResult result = store.Load();

        Assert.True(result.RecoveredFromCorruption);
        Assert.Equal(configPath + ".corrupt", result.CorruptBackupPath);
        Assert.True(File.Exists(result.CorruptBackupPath));
        Assert.False(File.Exists(configPath));
        Assert.Equal(originalBytes, File.ReadAllBytes(result.CorruptBackupPath!));

        AssertConfigEquivalent(AppConfig.CreateDefault(), result.Config);
    }

    public static IEnumerable<object[]> GetCorruptJsonPayloads()
    {
        yield return ["malformed-syntax", "{ invalid json"];
        yield return ["json-null-literal", "null"];
        yield return ["empty-object", "{}"];
        yield return ["empty-file", ""];
        yield return ["schema-version-zero", MutateDefaultJson(root => root["SchemaVersion"] = 0)];
        yield return ["schema-version-future", MutateDefaultJson(root => root["SchemaVersion"] = 2)];
        yield return ["global-null", MutateDefaultJson(root => root["Global"] = null)];
        yield return ["mode-led-rule-null", MutateDefaultJson(root => root["Global"]!["ModeLedRules"]!["Turbo"] = null)];
        yield return ["mode-gpu-oc-null", MutateDefaultJson(root => root["ModeGpuOcDefaults"]!["Turbo"] = null)];
        yield return ["cpu-points-null-item", MutateDefaultJson(root => root["Scenarios"]![0]!["CustomFanCurve"]!["CpuPoints"] = new JsonArray { null })];
        yield return ["gpu-points-null-item", MutateDefaultJson(root => root["Scenarios"]![0]!["CustomFanCurve"]!["GpuPoints"] = new JsonArray { null })];
        yield return ["linked-executables-null-item", MutateDefaultJson(root => root["Scenarios"]![0]!["LinkedExecutables"] = new JsonArray { null })];
        yield return ["custom-keyframes-null-item", MutateDefaultJson(root => root["Scenarios"]![0]!["Lighting"]!["SoftwareParameters"]!["CustomKeyframes"] = new JsonArray { null })];
        yield return ["empty-scenarios", MutateDefaultJson(root => root["Scenarios"] = new JsonArray())];
        yield return ["empty-cpu-points", MutateDefaultJson(root => root["Scenarios"]![0]!["CustomFanCurve"]!["CpuPoints"] = new JsonArray())];
        yield return ["empty-gpu-points", MutateDefaultJson(root => root["Scenarios"]![0]!["CustomFanCurve"]!["GpuPoints"] = new JsonArray())];
        yield return ["dangling-active-scenario", MutateDefaultJson(root => root["ActiveBaseScenarioId"] = "non-existent")];
        yield return ["duplicate-scenario-ids", MutateDefaultJson(root => root["Scenarios"]![1]!["Id"] = "daily-use")];
        yield return ["undefined-ac-mode-numeric", MutateDefaultJson(root => root["Scenarios"]![0]!["AcMode"] = 99)];
        yield return ["undefined-fan-mode-numeric", MutateDefaultJson(root => root["Scenarios"]![0]!["FanMode"] = 99)];
        yield return ["undefined-blue-light-numeric", MutateDefaultJson(root => root["Global"]!["BlueLight"] = 99)];
        yield return ["undefined-lighting-layer-numeric", MutateDefaultJson(root => root["Scenarios"]![0]!["Lighting"]!["ActiveLayer"] = 99)];
        yield return ["undefined-mode-led-effect-numeric", MutateDefaultJson(root => root["Global"]!["ModeLedRules"]!["Turbo"]!["Effect"] = 99)];
        yield return ["undefined-pulsar-effect-numeric", MutateDefaultJson(root => root["Scenarios"]![0]!["Lighting"]!["Pulsar"]!["Effect"] = 99)];
        yield return ["undefined-mode-led-rule-key", MutateDefaultJson(root => ((JsonObject)root["Global"]!["ModeLedRules"]!)["99"] = new JsonObject { ["PresetCode"] = 1 })];
        yield return ["undefined-gpu-oc-key", MutateDefaultJson(root => ((JsonObject)root["ModeGpuOcDefaults"]!)["99"] = new JsonObject { ["CoreMhz"] = 0, ["MemoryMhz"] = 0 })];
    }

    [Fact]
    public void Load_WhenCorruptBackupAlreadyExists_OverwritesBackupAndReturnsDefaults()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string corruptPath = configPath + ".corrupt";
        File.WriteAllText(corruptPath, "older-corrupt-content");
        byte[] newerCorruptBytes = Encoding.UTF8.GetBytes("{ broken again");
        File.WriteAllBytes(configPath, newerCorruptBytes);

        var store = new AppConfigStore(configPath);
        ConfigLoadResult result = store.Load();

        Assert.True(result.RecoveredFromCorruption);
        Assert.Equal(corruptPath, result.CorruptBackupPath);
        Assert.Equal(newerCorruptBytes, File.ReadAllBytes(corruptPath));
        AssertConfigEquivalent(AppConfig.CreateDefault(), result.Config);
    }

    [Fact]
    public void Load_WhenCorruptBackupMoveFails_DoesNotReportStaleBackupPath()
    {
        string configPath = Path.Combine(_tempDir, "locked", "config.json");
        string corruptPath = configPath + ".corrupt";
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

        File.WriteAllText(corruptPath, "stale-corrupt");
        File.WriteAllText(configPath, "{ invalid json");

        // Hold an exclusive lock on the existing .corrupt file so File.Move fails.
        using var lockStream = new FileStream(corruptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var store = new AppConfigStore(configPath);
        ConfigLoadResult result = store.Load();

        Assert.True(result.RecoveredFromCorruption);
        Assert.Null(result.CorruptBackupPath);
        AssertConfigEquivalent(AppConfig.CreateDefault(), result.Config);
    }

    [Fact]
    public void Load_WhenPartialJsonOmitsGlobalFieldsAndModeEntries_RetainsDefaultsAndBackfillsMissingKeys()
    {
        string configPath = Path.Combine(_tempDir, "partial", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

        AppConfig defaults = AppConfig.CreateDefault();
        JsonNode? root = JsonNode.Parse(JsonSerializer.Serialize(defaults, TestJsonOptions));
        Assert.NotNull(root);

        // Replace Global with partial object omitting scalar defaults and most ModeLedRules.
        root!["Global"] = new JsonObject
        {
            ["BatteryChargeLimit80"] = true,
            ["ModeLedRules"] = new JsonObject
            {
                ["Turbo"] = new JsonObject
                {
                    ["PresetCode"] = 7,
                    ["Effect"] = "Breathing",
                    ["EffectSpeed"] = 4,
                },
            },
        };

        // Leave only Turbo in ModeGpuOcDefaults.
        root["ModeGpuOcDefaults"] = new JsonObject
        {
            ["Turbo"] = new JsonObject
            {
                ["CoreMhz"] = 110,
                ["MemoryMhz"] = 220,
            },
        };

        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        ConfigLoadResult result = new AppConfigStore(configPath).Load();
        Assert.False(result.RecoveredFromCorruption);

        AppConfig cfg = result.Config;
        Assert.True(cfg.Global.BatteryChargeLimit80);
        Assert.Equal(defaults.Global.BootAnimationSound, cfg.Global.BootAnimationSound);
        Assert.Equal(defaults.Global.KeyboardTimeout30s, cfg.Global.KeyboardTimeout30s);
        Assert.Equal(defaults.Global.LcdOverdrive, cfg.Global.LcdOverdrive);
        Assert.Equal(defaults.Global.Auto60HzOnBattery, cfg.Global.Auto60HzOnBattery);
        Assert.Equal(defaults.Global.ShowModeOsd, cfg.Global.ShowModeOsd);
        Assert.Equal(defaults.Global.RestoreStockModeLedOnExit, cfg.Global.RestoreStockModeLedOnExit);
        Assert.Equal((ushort)0x75, cfg.Global.PredatorKeyMakeCode);
        Assert.Equal((ushort)0x02, cfg.Global.PredatorKeyFlags);

        Assert.Equal(new ModeLedRule(7, ModeLedEffect.Breathing, 4), cfg.Global.ModeLedRules[ThermalMode.Turbo]);
        foreach (ThermalMode mode in Enum.GetValues<ThermalMode>())
        {
            Assert.True(cfg.Global.ModeLedRules.ContainsKey(mode));
            Assert.True(cfg.ModeGpuOcDefaults.ContainsKey(mode));
        }

        Assert.Equal(defaults.Global.ModeLedRules[ThermalMode.Eco], cfg.Global.ModeLedRules[ThermalMode.Eco]);
        Assert.Equal(new GpuClockOffset(110, 220), cfg.ModeGpuOcDefaults[ThermalMode.Turbo]);
        Assert.Equal(GpuClockOffset.Stock, cfg.ModeGpuOcDefaults[ThermalMode.Balanced]);
    }

    [Fact]
    public void Load_AndSave_ClampOutOfRangeNumericValuesSafely()
    {
        string configPath = Path.Combine(_tempDir, "clamped", "config.json");
        AppConfig defaults = AppConfig.CreateDefault();

        var outOfRange = new AppConfig(
            SchemaVersion: 1,
            ActiveBaseScenarioId: defaults.ActiveBaseScenarioId,
            Global: defaults.Global with
            {
                ModeLedRules = new Dictionary<ThermalMode, ModeLedRule>
                {
                    [ThermalMode.Turbo] = new(200, ModeLedEffect.Cycle, 42),
                },
            },
            ModeGpuOcDefaults: new Dictionary<ThermalMode, GpuClockOffset>
            {
                [ThermalMode.Quiet] = new(-999, -999),
                [ThermalMode.Turbo] = new(999, 999),
            },
            Scenarios:
            [
                defaults.Scenarios[0] with
                {
                    ManualCpuFanPercent = -20,
                    ManualGpuFanPercent = 150,
                    CustomFanCurve = new FanCurveConfig(
                        CpuPoints: [new FanCurvePoint(-15, -5), new FanCurvePoint(150, 140)],
                        GpuPoints: [new FanCurvePoint(-1, 105)],
                        HysteresisC: -4,
                        MinStepPercent: 80,
                        CpuEmergencyTempC: 40,
                        GpuEmergencyTempC: 125),
                    GpuOcOverride = new GpuClockOffset(400, -700),
                    Lighting = defaults.Scenarios[0].Lighting with
                    {
                        StaticZones = new KeyboardZones(
                            new RgbColor(1, 2, 3),
                            new RgbColor(1, 2, 3),
                            new RgbColor(1, 2, 3),
                            new RgbColor(1, 2, 3),
                            Brightness: 250),
                        Pulsar = new PulsarEffectConfig(
                            PulsarEffect.Wave,
                            Speed: 0,
                            Brightness: 200,
                            Direction: 1,
                            Color: new RgbColor(4, 5, 6)),
                        SoftwareBrightness = 180,
                        SoftwareFpsCap = 0,
                    },
                },
                defaults.Scenarios[1] with
                {
                    Lighting = defaults.Scenarios[1].Lighting with
                    {
                        Pulsar = defaults.Scenarios[1].Lighting.Pulsar with { Speed = 25 },
                        SoftwareFpsCap = 240,
                    },
                },
                defaults.Scenarios[2],
            ]);

        var store = new AppConfigStore(configPath);
        HardwareResult saveResult = store.Save(outOfRange);
        Assert.True(saveResult.IsOk, saveResult.Message);

        ConfigLoadResult loaded = store.Load();
        Assert.False(loaded.RecoveredFromCorruption);

        AppConfig cfg = loaded.Config;
        Assert.Equal((byte)127, cfg.Global.ModeLedRules[ThermalMode.Turbo].PresetCode);
        Assert.Equal((byte)9, cfg.Global.ModeLedRules[ThermalMode.Turbo].EffectSpeed);
        Assert.Equal(5, cfg.Global.ModeLedRules.Count);
        Assert.Equal(5, cfg.ModeGpuOcDefaults.Count);
        Assert.Equal(new GpuClockOffset(-200, -500), cfg.ModeGpuOcDefaults[ThermalMode.Quiet]);
        Assert.Equal(new GpuClockOffset(250, 500), cfg.ModeGpuOcDefaults[ThermalMode.Turbo]);

        ScenarioProfile s0 = cfg.Scenarios[0];
        Assert.Equal(0, s0.ManualCpuFanPercent);
        Assert.Equal(100, s0.ManualGpuFanPercent);
        Assert.Equal(new GpuClockOffset(250, -500), s0.GpuOcOverride);
        Assert.Equal((byte)100, s0.Lighting.StaticZones.Brightness);
        Assert.Equal((byte)1, s0.Lighting.Pulsar.Speed);
        Assert.Equal((byte)100, s0.Lighting.Pulsar.Brightness);
        Assert.Equal((byte)100, s0.Lighting.SoftwareBrightness);
        Assert.Equal(1, s0.Lighting.SoftwareFpsCap);
        Assert.NotNull(s0.CustomFanCurve);
        Assert.Equal(0, s0.CustomFanCurve!.HysteresisC);
        Assert.Equal(50, s0.CustomFanCurve.MinStepPercent);
        Assert.Equal(60, s0.CustomFanCurve.CpuEmergencyTempC);
        Assert.Equal(105, s0.CustomFanCurve.GpuEmergencyTempC);
        Assert.Equal([new FanCurvePoint(0, 0), new FanCurvePoint(115, 100)], s0.CustomFanCurve.CpuPoints);
        Assert.Equal([new FanCurvePoint(0, 100)], s0.CustomFanCurve.GpuPoints);

        ScenarioProfile s1 = cfg.Scenarios[1];
        Assert.Equal((byte)9, s1.Lighting.Pulsar.Speed);
        Assert.Equal(60, s1.Lighting.SoftwareFpsCap);
    }

    [Fact]
    public void Save_NullOrStructurallyInvalidConfig_ReturnsInvalidArgumentWithoutOverwritingExistingFile()
    {
        string configPath = Path.Combine(_tempDir, "invalid-save", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig baseline = AppConfig.CreateDefault();
        Assert.True(store.Save(baseline).IsOk);
        byte[] baselineBytes = File.ReadAllBytes(configPath);

        Assert.Equal(HardwareStatus.InvalidArgument, store.Save(null!).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, store.Save(baseline with { SchemaVersion = 0 }).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, store.Save(baseline with { Scenarios = [] }).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, store.Save(baseline with { ActiveBaseScenarioId = "missing" }).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            store.Save(baseline with { Scenarios = [baseline.Scenarios[0] with { AcMode = (ThermalMode)99 }] }).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            store.Save(baseline with { Scenarios = [baseline.Scenarios[0], baseline.Scenarios[1] with { Id = baseline.Scenarios[0].Id }] }).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            store.Save(baseline with
            {
                Scenarios =
                [
                    baseline.Scenarios[0] with
                    {
                        Lighting = baseline.Scenarios[0].Lighting with
                        {
                            SoftwareParameters = SoftwareEffectParameters.CreateDefault() with { Speed = double.NaN },
                        },
                    },
                ],
            }).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            store.Save(baseline with
            {
                Scenarios =
                [
                    baseline.Scenarios[0] with
                    {
                        Lighting = baseline.Scenarios[0].Lighting with
                        {
                            SoftwareParameters = SoftwareEffectParameters.CreateDefault() with
                            {
                                CustomKeyframes = [null!],
                            },
                        },
                    },
                ],
            }).Status);

        Assert.Equal(baselineBytes, File.ReadAllBytes(configPath));
    }

    [Fact]
    public void SaveAndLoad_SoftwareParametersAndCustomKeyframes_RoundTripWithDefensiveCopy()
    {
        string configPath = Path.Combine(_tempDir, "rgb-roundtrip", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();

        var keyframes = new List<RgbTimelineKeyframe>
        {
            new(
                DurationMs: 250,
                Zone1: new RgbColor(255, 0, 0),
                Zone2: new RgbColor(0, 255, 0),
                Zone3: new RgbColor(0, 0, 255),
                Zone4: new RgbColor(255, 255, 255),
                SmoothTransition: true),
            new(
                DurationMs: 500,
                Zone1: new RgbColor(10, 20, 30),
                Zone2: new RgbColor(40, 50, 60),
                Zone3: new RgbColor(70, 80, 90),
                Zone4: new RgbColor(100, 110, 120),
                SmoothTransition: false),
        };

        var expectedParams = new SoftwareEffectParameters(
            Speed: 2.5,
            Reversed: true,
            PrimaryColor: new RgbColor(12, 34, 56),
            SecondaryColor: new RgbColor(210, 120, 45),
            CustomKeyframes: keyframes);

        AppConfig expected = defaults with
        {
            Scenarios =
            [
                defaults.Scenarios[0] with
                {
                    Lighting = defaults.Scenarios[0].Lighting with
                    {
                        ActiveLayer = KeyboardLightingLayer.SoftwareEffect,
                        SoftwareEffectId = "custom-timeline",
                        SoftwareParameters = expectedParams,
                    },
                },
                defaults.Scenarios[1],
                defaults.Scenarios[2],
            ],
        };

        HardwareResult saveResult = store.Save(expected);
        Assert.True(saveResult.IsOk, saveResult.Message);

        // Mutate caller list after Save to ensure defensive copy/isolation doesn't affect persisted data.
        keyframes.Add(new RgbTimelineKeyframe(100, default, default, default, default));

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();
        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Null(loaded.CorruptBackupPath);

        SoftwareEffectParameters? actualParams = loaded.Config.Scenarios[0].Lighting.SoftwareParameters;
        Assert.NotNull(actualParams);
        Assert.Equal(2.5, actualParams!.Speed);
        Assert.True(actualParams.Reversed);
        Assert.Equal(new RgbColor(12, 34, 56), actualParams.PrimaryColor);
        Assert.Equal(new RgbColor(210, 120, 45), actualParams.SecondaryColor);
        Assert.NotNull(actualParams.CustomKeyframes);
        Assert.Equal(2, actualParams.CustomKeyframes!.Count);
        Assert.Equal(250, actualParams.CustomKeyframes[0].DurationMs);
        Assert.True(actualParams.CustomKeyframes[0].SmoothTransition);
        Assert.Equal(new RgbColor(255, 0, 0), actualParams.CustomKeyframes[0].Zone1);
        Assert.Equal(500, actualParams.CustomKeyframes[1].DurationMs);
        Assert.False(actualParams.CustomKeyframes[1].SmoothTransition);
        Assert.Equal(new RgbColor(100, 110, 120), actualParams.CustomKeyframes[1].Zone4);
    }

    [Fact]
    public void Load_WhenPartialJsonOmitsSoftwareParametersOrSubfields_PreservesCompatibilityAndDefaults()
    {
        string configPath = Path.Combine(_tempDir, "partial-rgb", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

        AppConfig defaults = AppConfig.CreateDefault();
        JsonObject root = JsonNode.Parse(JsonSerializer.Serialize(defaults, TestJsonOptions))!.AsObject();

        // Scenario 0 simulates Milestone 2 config omitting SoftwareParameters entirely.
        ((JsonObject)root["Scenarios"]![0]!["Lighting"]!).Remove("SoftwareParameters");

        // Scenario 1 simulates partial SoftwareParameters omitting PrimaryColor/SecondaryColor/Reversed.
        root["Scenarios"]![1]!["Lighting"]!["SoftwareParameters"] = new JsonObject
        {
            ["Speed"] = 2.25,
        };

        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        ConfigLoadResult result = new AppConfigStore(configPath).Load();
        Assert.False(result.RecoveredFromCorruption);
        Assert.Null(result.CorruptBackupPath);

        Assert.Null(result.Config.Scenarios[0].Lighting.SoftwareParameters);

        SoftwareEffectParameters? partialParams = result.Config.Scenarios[1].Lighting.SoftwareParameters;
        Assert.NotNull(partialParams);
        Assert.Equal(2.25, partialParams!.Speed);
        Assert.False(partialParams.Reversed);
        Assert.Equal(new RgbColor(0x00, 0xAE, 0xC7), partialParams.PrimaryColor);
        Assert.Equal(SoftwareEffectParameters.DefaultSecondaryColor, partialParams.SecondaryColor);
        Assert.Null(partialParams.CustomKeyframes);
    }

    [Fact]
    public void Load_AndSave_ClampSoftwareParametersSpeedDurationAndMaxKeyframesSafely()
    {
        string configPath = Path.Combine(_tempDir, "clamped-rgb", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();

        var oversizedKeyframes = Enumerable.Range(0, 70)
            .Select(i => new RgbTimelineKeyframe(
                DurationMs: i == 0 ? 10 : (i == 1 ? 999_999 : 200),
                Zone1: new RgbColor((byte)(i % 256), 0, 0),
                Zone2: new RgbColor(0, (byte)(i % 256), 0),
                Zone3: new RgbColor(0, 0, (byte)(i % 256)),
                Zone4: new RgbColor(255, 255, 255),
                SmoothTransition: i % 2 == 0))
            .ToList();

        AppConfig outOfRange = defaults with
        {
            Scenarios =
            [
                defaults.Scenarios[0] with
                {
                    Lighting = defaults.Scenarios[0].Lighting with
                    {
                        SoftwareParameters = new SoftwareEffectParameters(
                            Speed: 0.0,
                            Reversed: false,
                            PrimaryColor: new RgbColor(1, 2, 3),
                            SecondaryColor: new RgbColor(4, 5, 6),
                            CustomKeyframes: oversizedKeyframes),
                    },
                },
                defaults.Scenarios[1] with
                {
                    Lighting = defaults.Scenarios[1].Lighting with
                    {
                        SoftwareParameters = new SoftwareEffectParameters(
                            Speed: 20.0,
                            Reversed: true,
                            PrimaryColor: new RgbColor(7, 8, 9),
                            SecondaryColor: new RgbColor(10, 11, 12),
                            CustomKeyframes: null),
                    },
                },
                defaults.Scenarios[2],
            ],
        };

        HardwareResult saveResult = store.Save(outOfRange);
        Assert.True(saveResult.IsOk, saveResult.Message);

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();
        Assert.False(loaded.RecoveredFromCorruption);

        SoftwareEffectParameters s0 = loaded.Config.Scenarios[0].Lighting.SoftwareParameters!;
        Assert.Equal(0.1, s0.Speed);
        Assert.NotNull(s0.CustomKeyframes);
        Assert.NotSame(oversizedKeyframes, s0.CustomKeyframes);
        Assert.Equal(64, s0.CustomKeyframes!.Count);
        Assert.Equal(50, s0.CustomKeyframes[0].DurationMs);
        Assert.Equal(60_000, s0.CustomKeyframes[1].DurationMs);
        Assert.Equal(200, s0.CustomKeyframes[2].DurationMs);
        Assert.Equal((byte)63, s0.CustomKeyframes[63].Zone1.R);

        SoftwareEffectParameters s1 = loaded.Config.Scenarios[1].Lighting.SoftwareParameters!;
        Assert.Equal(5.0, s1.Speed);
        Assert.Null(s1.CustomKeyframes);
    }

    [Fact]
    public void Save_WhenTargetIsExistingDirectory_ReturnsFailureAndLeavesNoTempFiles()
    {
        string configDir = Path.Combine(_tempDir, "blocked");
        string configPath = Path.Combine(configDir, "config.json");
        Directory.CreateDirectory(configPath);

        var store = new AppConfigStore(configPath);
        HardwareResult result = store.Save(AppConfig.CreateDefault());

        Assert.False(result.IsOk);
        Assert.True(result.Status is HardwareStatus.AccessDenied or HardwareStatus.TransportError);
        Assert.Empty(Directory.GetFiles(configDir, "*.tmp"));
    }

    [Fact]
    public void Load_WhenValidJsonHasUtf8Bom_LoadsCleanly()
    {
        string configPath = Path.Combine(_tempDir, "bom", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig expected = AppConfig.CreateDefault();
        Assert.True(store.Save(expected).IsOk);

        byte[] utf8 = File.ReadAllBytes(configPath);
        byte[] bom = [0xEF, 0xBB, 0xBF];
        File.WriteAllBytes(configPath, [.. bom, .. utf8]);

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();
        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Null(loaded.CorruptBackupPath);
        AssertConfigEquivalent(expected, loaded.Config);
    }

    [Fact]
    public void LoadAndSave_MatchActiveBaseScenarioId_CaseInsensitively()
    {
        string configPath = Path.Combine(_tempDir, "case-id", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig config = AppConfig.CreateDefault() with { ActiveBaseScenarioId = "DAILY-USE" };

        HardwareResult saveResult = store.Save(config);
        Assert.True(saveResult.IsOk, saveResult.Message);

        ConfigLoadResult loadResult = store.Load();
        Assert.False(loadResult.RecoveredFromCorruption);
        Assert.Null(loadResult.CorruptBackupPath);
        Assert.Equal("DAILY-USE", loadResult.Config.ActiveBaseScenarioId);
    }

    [Fact]
    public void DefaultConfigPath_TargetsLocalAppDataPredatorHelperConfigJson()
    {
        string expectedSuffix = Path.Combine("PredatorHelper", "config.json");
        Assert.EndsWith(expectedSuffix, AppConfigStore.DefaultConfigPath, StringComparison.OrdinalIgnoreCase);

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            Assert.Equal(
                Path.Combine(localAppData, "PredatorHelper", "config.json"),
                AppConfigStore.DefaultConfigPath);
        }
    }

    private static string MutateDefaultJson(Action<JsonObject> mutate)
    {
        string baseline = JsonSerializer.Serialize(AppConfig.CreateDefault(), TestJsonOptions);
        JsonObject root = JsonNode.Parse(baseline)!.AsObject();
        mutate(root);
        return root.ToJsonString(TestJsonOptions);
    }

    private static void AssertConfigEquivalent(AppConfig expected, AppConfig actual)
    {
        Assert.Equal(expected.SchemaVersion, actual.SchemaVersion);
        Assert.Equal(expected.ActiveBaseScenarioId, actual.ActiveBaseScenarioId);

        Assert.Equal(expected.Global.BatteryChargeLimit80, actual.Global.BatteryChargeLimit80);
        Assert.Equal(expected.Global.UsbPowerOffCharging, actual.Global.UsbPowerOffCharging);
        Assert.Equal(expected.Global.BootAnimationSound, actual.Global.BootAnimationSound);
        Assert.Equal(expected.Global.KeyboardTimeout30s, actual.Global.KeyboardTimeout30s);
        Assert.Equal(expected.Global.LcdOverdrive, actual.Global.LcdOverdrive);
        Assert.Equal(expected.Global.BlueLight, actual.Global.BlueLight);
        Assert.Equal(expected.Global.Auto60HzOnBattery, actual.Global.Auto60HzOnBattery);
        Assert.Equal(expected.Global.ShowModeOsd, actual.Global.ShowModeOsd);
        Assert.Equal(expected.Global.RestoreStockModeLedOnExit, actual.Global.RestoreStockModeLedOnExit);
        Assert.Equal(expected.Global.PredatorKeyMakeCode, actual.Global.PredatorKeyMakeCode);
        Assert.Equal(expected.Global.PredatorKeyFlags, actual.Global.PredatorKeyFlags);

        Assert.Equal(expected.Global.ModeLedRules.Count, actual.Global.ModeLedRules.Count);
        foreach ((ThermalMode mode, ModeLedRule expectedRule) in expected.Global.ModeLedRules)
        {
            Assert.True(actual.Global.ModeLedRules.TryGetValue(mode, out ModeLedRule? actualRule));
            Assert.Equal(expectedRule, actualRule);
        }

        Assert.Equal(expected.ModeGpuOcDefaults.Count, actual.ModeGpuOcDefaults.Count);
        foreach ((ThermalMode mode, GpuClockOffset expectedOffset) in expected.ModeGpuOcDefaults)
        {
            Assert.True(actual.ModeGpuOcDefaults.TryGetValue(mode, out GpuClockOffset actualOffset));
            Assert.Equal(expectedOffset, actualOffset);
        }

        Assert.Equal(expected.Scenarios.Count, actual.Scenarios.Count);
        for (int i = 0; i < expected.Scenarios.Count; i++)
        {
            AssertScenarioEquivalent(expected.Scenarios[i], actual.Scenarios[i]);
        }
    }

    private static void AssertScenarioEquivalent(ScenarioProfile expected, ScenarioProfile actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.AcMode, actual.AcMode);
        Assert.Equal(expected.DcMode, actual.DcMode);
        Assert.Equal(expected.FanMode, actual.FanMode);
        Assert.Equal(expected.ManualCpuFanPercent, actual.ManualCpuFanPercent);
        Assert.Equal(expected.ManualGpuFanPercent, actual.ManualGpuFanPercent);
        Assert.Equal(expected.GpuOcOverride, actual.GpuOcOverride);
        Assert.Equal(expected.Lighting, actual.Lighting);
        Assert.Equal(expected.RefreshRateOverrideHz, actual.RefreshRateOverrideHz);
        Assert.Equal(expected.LockWindowsKey, actual.LockWindowsKey);
        Assert.Equal(expected.LinkedExecutables, actual.LinkedExecutables);

        if (expected.CustomFanCurve is null)
        {
            Assert.Null(actual.CustomFanCurve);
        }
        else
        {
            Assert.NotNull(actual.CustomFanCurve);
            Assert.Equal(expected.CustomFanCurve.HysteresisC, actual.CustomFanCurve!.HysteresisC);
            Assert.Equal(expected.CustomFanCurve.MinStepPercent, actual.CustomFanCurve.MinStepPercent);
            Assert.Equal(expected.CustomFanCurve.CpuEmergencyTempC, actual.CustomFanCurve.CpuEmergencyTempC);
            Assert.Equal(expected.CustomFanCurve.GpuEmergencyTempC, actual.CustomFanCurve.GpuEmergencyTempC);
            Assert.Equal(expected.CustomFanCurve.CpuPoints, actual.CustomFanCurve.CpuPoints);
            Assert.Equal(expected.CustomFanCurve.GpuPoints, actual.CustomFanCurve.GpuPoints);
        }
    }

    [Fact]
    public void SoftwareEffectParameters_EqualsAndHashCode_CompareCustomKeyframesByValue()
    {
        var k1 = new List<RgbTimelineKeyframe>
        {
            new(250, new RgbColor(1, 2, 3), new RgbColor(4, 5, 6), new RgbColor(7, 8, 9), new RgbColor(10, 11, 12), true),
        };
        var k2 = new List<RgbTimelineKeyframe>
        {
            new(250, new RgbColor(1, 2, 3), new RgbColor(4, 5, 6), new RgbColor(7, 8, 9), new RgbColor(10, 11, 12), true),
        };
        var kDifferent = new List<RgbTimelineKeyframe>
        {
            new(300, new RgbColor(1, 2, 3), new RgbColor(4, 5, 6), new RgbColor(7, 8, 9), new RgbColor(10, 11, 12), true),
        };

        var p1 = new SoftwareEffectParameters(1.5, true, new RgbColor(10, 20, 30), new RgbColor(40, 50, 60), k1);
        var p2 = new SoftwareEffectParameters(1.5, true, new RgbColor(10, 20, 30), new RgbColor(40, 50, 60), k2);
        var pDifferent = p1 with { CustomKeyframes = kDifferent };

        Assert.NotSame(k1, k2);
        Assert.Equal(p1, p2);
        Assert.Equal(p1.GetHashCode(), p2.GetHashCode());
        Assert.NotEqual(p1, pDifferent);
        Assert.Equal(new SoftwareEffectParameters(CustomKeyframes: []), new SoftwareEffectParameters(CustomKeyframes: []));
        Assert.NotEqual(new SoftwareEffectParameters(CustomKeyframes: null), new SoftwareEffectParameters(CustomKeyframes: []));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("\"Shooter\"", AudioPreset.Shooter)]
    [InlineData("10", AudioPreset.Automatic)]
    [InlineData("7", null)]
    [InlineData("null", null)]
    public void AudioPreset_IsReadBack_AndUnknownNumbersLeaveTheSoundModeAlone(string? json, AudioPreset? expected)
    {
        string configPath = Path.Combine(_tempDir, "audio", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), TestJsonOptions))!;
        JsonObject gaming = root["Scenarios"]![1]!.AsObject();
        gaming.Remove(nameof(ScenarioProfile.AudioPreset));
        if (json is not null)
        {
            // A config written before this field existed has no AudioPreset at all (the null case above).
            gaming[nameof(ScenarioProfile.AudioPreset)] = JsonNode.Parse(json);
        }

        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();

        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Equal(expected, loaded.Config.Scenarios[1].AudioPreset);
    }

    [Fact]
    public void AudioPreset_SurvivesSaveAndLoad()
    {
        string configPath = Path.Combine(_tempDir, "audio-roundtrip", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig cfg = AppConfig.CreateDefault();
        cfg = cfg with { Scenarios = [cfg.Scenarios[0] with { AudioPreset = AudioPreset.Rpg }, .. cfg.Scenarios.Skip(1)] };

        Assert.True(store.Save(cfg).IsOk);
        AppConfig loaded = store.Load().Config;

        Assert.Equal(AudioPreset.Rpg, loaded.Scenarios[0].AudioPreset);
        Assert.Null(loaded.Scenarios[1].AudioPreset);
        Assert.Contains("\"AudioPreset\": \"Rpg\"", File.ReadAllText(configPath));
    }

    [Fact]
    public void KeyboardColorCorrection_IsOnForOlderConfigsAndOffSurvivesSaveAndLoad()
    {
        string configPath = Path.Combine(_tempDir, "color-correction", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        AppConfig defaults = AppConfig.CreateDefault();
        Assert.All(defaults.Scenarios, s => Assert.True(s.Lighting.ColorCorrection));

        JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(defaults, TestJsonOptions))!;
        foreach (JsonNode? scenario in root["Scenarios"]!.AsArray())
        {
            Assert.True(scenario!["Lighting"]!.AsObject().Remove(nameof(KeyboardLightingConfig.ColorCorrection)));
        }

        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));
        var store = new AppConfigStore(configPath);
        AppConfig old = store.Load().Config;
        Assert.All(old.Scenarios, s => Assert.True(s.Lighting.ColorCorrection));

        AppConfig raw = old with
        {
            Scenarios = [old.Scenarios[0] with { Lighting = old.Scenarios[0].Lighting with { ColorCorrection = false } }, .. old.Scenarios.Skip(1)],
        };
        Assert.True(store.Save(raw).IsOk);
        AppConfig loaded = store.Load().Config;

        Assert.False(loaded.Scenarios[0].Lighting.ColorCorrection);
        Assert.True(loaded.Scenarios[1].Lighting.ColorCorrection);
    }

    [Fact]
    public void OverlaySettings_MissingFromAnOlderConfig_TakeTheDefaults()
    {
        string configPath = Path.Combine(_tempDir, "overlay-old", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), TestJsonOptions))!;
        JsonObject global = root["Global"]!.AsObject();
        foreach (string name in new[]
        {
            nameof(GlobalHardwareConfig.OverlayHotkeyEnabled), nameof(GlobalHardwareConfig.OverlayCorner),
            nameof(GlobalHardwareConfig.OverlayOpacityPercent), nameof(GlobalHardwareConfig.OverlayShowFps),
            nameof(GlobalHardwareConfig.OverlayLayout), nameof(GlobalHardwareConfig.OverlaySize),
        })
        {
            Assert.True(global.Remove(name), name);
        }

        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        GlobalHardwareConfig loaded = new AppConfigStore(configPath).Load().Config.Global;

        Assert.True(loaded.OverlayHotkeyEnabled);
        Assert.True(loaded.OverlayShowFps);
        Assert.Equal(OverlayCorner.TopLeft, loaded.OverlayCorner);
        Assert.Equal(GlobalHardwareConfig.DefaultOverlayOpacityPercent, loaded.OverlayOpacityPercent);
        Assert.Equal(OverlayLayout.Full, loaded.OverlayLayout);
        Assert.Equal(OverlaySize.Normal, loaded.OverlaySize);
    }

    [Theory]
    [InlineData("\"Compact\"", "\"Large\"", OverlayLayout.Compact, OverlaySize.Large)]
    [InlineData("1", "0", OverlayLayout.Compact, OverlaySize.Small)]
    [InlineData("7", "9", OverlayLayout.Full, OverlaySize.Normal)]
    public void OverlayLayoutAndSize_UnknownValues_FallBackToTheDefaults(string layoutJson, string sizeJson, OverlayLayout layout, OverlaySize size)
    {
        string configPath = Path.Combine(_tempDir, "overlay-look-" + Guid.NewGuid().ToString("N"), "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), TestJsonOptions))!;
        JsonObject global = root["Global"]!.AsObject();
        global[nameof(GlobalHardwareConfig.OverlayLayout)] = JsonNode.Parse(layoutJson);
        global[nameof(GlobalHardwareConfig.OverlaySize)] = JsonNode.Parse(sizeJson);
        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();

        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Equal(layout, loaded.Config.Global.OverlayLayout);
        Assert.Equal(size, loaded.Config.Global.OverlaySize);
    }

    [Theory]
    [InlineData("10", "\"BottomRight\"", 40, OverlayCorner.BottomRight)]
    [InlineData("150", "3", 100, OverlayCorner.BottomRight)]
    [InlineData("70", "9", 70, OverlayCorner.TopLeft)]
    public void OverlaySettings_OutOfRange_AreBroughtBackIntoRange(string opacityJson, string cornerJson, int opacity, OverlayCorner corner)
    {
        string configPath = Path.Combine(_tempDir, "overlay-range-" + Guid.NewGuid().ToString("N"), "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), TestJsonOptions))!;
        JsonObject global = root["Global"]!.AsObject();
        global[nameof(GlobalHardwareConfig.OverlayOpacityPercent)] = JsonNode.Parse(opacityJson);
        global[nameof(GlobalHardwareConfig.OverlayCorner)] = JsonNode.Parse(cornerJson);
        File.WriteAllText(configPath, root.ToJsonString(TestJsonOptions));

        ConfigLoadResult loaded = new AppConfigStore(configPath).Load();

        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Equal(opacity, loaded.Config.Global.OverlayOpacityPercent);
        Assert.Equal(corner, loaded.Config.Global.OverlayCorner);
    }

    [Fact]
    public void ModeLedCustomColour_RoundTrips_AndBrightnessIsClampedTo100()
    {
        string configPath = Path.Combine(_tempDir, "mode-led-custom", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();
        var rules = new Dictionary<ThermalMode, ModeLedRule>(defaults.Global.ModeLedRules)
        {
            [ThermalMode.Turbo] = new(5, ModeLedEffect.Breathing, 2, new RgbColor(0xFF, 0x10, 0x80), 35, ModeLedSource.CustomColor),
            [ThermalMode.Quiet] = new(2, ModeLedEffect.Static, 0, new RgbColor(0, 0, 0xFF), 250, ModeLedSource.CustomColor),
        };

        Assert.True(store.Save(defaults with { Global = defaults.Global with { ModeLedRules = rules } }).IsOk);

        string json = File.ReadAllText(configPath);
        Assert.Contains("\"CustomColor\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(ModeLedRule.IsCustomColor), json, StringComparison.Ordinal);

        ConfigLoadResult loaded = store.Load();
        Assert.False(loaded.RecoveredFromCorruption);
        Dictionary<ThermalMode, ModeLedRule> loadedRules = loaded.Config.Global.ModeLedRules;
        Assert.Equal(rules[ThermalMode.Turbo], loadedRules[ThermalMode.Turbo]);
        Assert.Equal(new ModeLedRule(2, ModeLedEffect.Static, 0, new RgbColor(0, 0, 0xFF), 100, ModeLedSource.CustomColor), loadedRules[ThermalMode.Quiet]);
        Assert.False(loadedRules[ThermalMode.Balanced].IsCustomColor);
        Assert.Equal(ModeLedRule.DefaultCustomBrightness, loadedRules[ThermalMode.Balanced].CustomBrightness);
    }

    [Fact]
    public void ModeLedColourCycle_RoundTrips_WithLimits_AndASourceWithoutItsColoursFallsBackToThePreset()
    {
        string configPath = Path.Combine(_tempDir, "mode-led-cycle", "config.json");
        var store = new AppConfigStore(configPath);
        AppConfig defaults = AppConfig.CreateDefault();
        var red = new RgbColor(0xFF, 0, 0);
        var blue = new RgbColor(0, 0, 0xFF);
        var rules = new Dictionary<ThermalMode, ModeLedRule>(defaults.Global.ModeLedRules)
        {
            [ThermalMode.Turbo] = new(5, CustomBrightness: 40, Source: ModeLedSource.ColorCycle,
                CycleColors: [red, blue, red], CycleTimePerColorMs: 750, CycleFade: false),
            [ThermalMode.Performance] = new(4, Source: ModeLedSource.ColorCycle,
                CycleColors: Enumerable.Repeat(blue, 12).ToList(), CycleTimePerColorMs: 50),
            [ThermalMode.Quiet] = new(2, Source: ModeLedSource.ColorCycle, CycleColors: [red]),
            [ThermalMode.Eco] = new(1, Source: ModeLedSource.CustomColor),
        };

        Assert.True(store.Save(defaults with { Global = defaults.Global with { ModeLedRules = rules } }).IsOk);
        ConfigLoadResult loaded = store.Load();
        Assert.False(loaded.RecoveredFromCorruption);
        Dictionary<ThermalMode, ModeLedRule> loadedRules = loaded.Config.Global.ModeLedRules;

        Assert.Equal(rules[ThermalMode.Turbo], loadedRules[ThermalMode.Turbo]);
        Assert.True(loadedRules[ThermalMode.Turbo].IsColorCycle);
        Assert.Equal(new ModeLedCycle([red, blue, red], TimeSpan.FromMilliseconds(750), fade: false), loadedRules[ThermalMode.Turbo].ToCycle());

        ModeLedRule capped = loadedRules[ThermalMode.Performance];
        Assert.Equal(ModeLedCycle.MaxColors, capped.CycleColors!.Count);
        Assert.Equal((int)ModeLedCycle.MinTimePerColor.TotalMilliseconds, capped.CycleTimePerColorMs);

        // One colour is not a cycle, and a custom source with no colour has nothing to show.
        Assert.Equal(ModeLedSource.Preset, loadedRules[ThermalMode.Quiet].Source);
        Assert.Equal([red], loadedRules[ThermalMode.Quiet].CycleColors!);
        Assert.Equal(ModeLedSource.Preset, loadedRules[ThermalMode.Eco].Source);
        Assert.Null(loadedRules[ThermalMode.Balanced].ToCycle());
    }
}
