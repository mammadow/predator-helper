using System.Text;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class AppConfigStoreTests : IDisposable
{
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
        Assert.Contains(cfg.Scenarios, s => s.Name == "Daily Use");
        Assert.Contains(cfg.Scenarios, s => s.Name == "Gaming");
        Assert.Contains(cfg.Scenarios, s => s.Name == "Quiet");
        Assert.Contains(cfg.Scenarios, s => s.Id == cfg.ActiveBaseScenarioId);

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

    [Theory]
    [InlineData("{ invalid json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("")]
    public void Load_WhenJsonCorrupt_BacksUpToCorruptFileAndReturnsDefaults(string corruptPayload)
    {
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
    public void Save_NullConfig_ReturnsInvalidArgumentWithoutCreatingFiles()
    {
        string configPath = Path.Combine(_tempDir, "null-save", "config.json");
        var store = new AppConfigStore(configPath);

        HardwareResult result = store.Save(null!);

        Assert.Equal(HardwareStatus.InvalidArgument, result.Status);
        Assert.False(File.Exists(configPath));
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
}
