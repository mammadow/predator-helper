using System.Runtime.InteropServices;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class ScenarioEngineTests
{
    private sealed class FakeAcerGamingWmi : IAcerGamingWmi
    {
        public List<ThermalMode> SetThermalModeCalls { get; } = [];
        public HardwareResult NextSetThermalModeResult { get; set; } = HardwareResult.Ok();
        public Action<ThermalMode>? OnSetThermalMode { get; set; }

        public HardwareResult<ThermalMode> GetThermalMode() =>
            HardwareResult<ThermalMode>.Ok(SetThermalModeCalls.Count > 0 ? SetThermalModeCalls[^1] : ThermalMode.Balanced);

        public HardwareResult SetThermalMode(ThermalMode mode)
        {
            SetThermalModeCalls.Add(mode);
            OnSetThermalMode?.Invoke(mode);
            return NextSetThermalModeResult;
        }

        public HardwareResult<ulong> GetSupportedProfilesRaw() => throw new NotSupportedException();
        public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both) => throw new NotSupportedException();
        public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode) => throw new NotSupportedException();
        public HardwareResult SetFanSpeed(byte fanIndex, byte percent) => throw new NotSupportedException();
        public HardwareResult<ulong> GetSupportedSensorsMask() => throw new NotSupportedException();
        public HardwareResult<ushort> ReadSensorRaw(byte sensorId) => throw new NotSupportedException();
        public HardwareResult<ThermalSnapshot> ReadThermalSnapshot() => throw new NotSupportedException();
        public HardwareResult SetKeyboardZoneColors(KeyboardZones zones) => throw new NotSupportedException();
        public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask) => throw new NotSupportedException();
        public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config) => throw new NotSupportedException();
        public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw() => throw new NotSupportedException();
        public HardwareResult<byte> GetMiscSettingRaw(byte settingId) => throw new NotSupportedException();
        public HardwareResult SetMiscSettingRaw(byte settingId, byte value) => throw new NotSupportedException();
    }

    private sealed class FakeAcerBatteryWmi : IAcerBatteryWmi
    {
        public List<bool> ChargeLimitCalls { get; } = [];
        public HardwareResult NextChargeLimitResult { get; set; } = HardwareResult.Ok();

        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1) =>
            throw new NotSupportedException();

        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)
        {
            ChargeLimitCalls.Add(enabled);
            return NextChargeLimitResult;
        }

        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1) =>
            throw new NotSupportedException();

        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) =>
            throw new NotSupportedException();
    }

    private sealed class FakeNvApiController : INvApiController
    {
        public bool IsAvailable { get; set; } = true;
        public List<GpuClockOffset> SetClockOffsetCalls { get; } = [];
        public int ResetClockOffsetsCount { get; private set; }
        public GpuClockOffset CurrentOffset { get; private set; } = GpuClockOffset.Stock;
        public HardwareResult NextSetResult { get; set; } = HardwareResult.Ok();

        public HardwareResult<GpuTelemetry> ReadTelemetry() => throw new NotSupportedException();

        public HardwareResult<GpuClockOffset> GetClockOffsets() =>
            IsAvailable
                ? HardwareResult<GpuClockOffset>.Ok(CurrentOffset)
                : HardwareResult<GpuClockOffset>.Fail(HardwareStatus.Unavailable, "Unavailable");

        public HardwareResult SetClockOffsets(GpuClockOffset offset)
        {
            if (!IsAvailable)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "NVAPI unavailable.");
            }

            SetClockOffsetCalls.Add(offset);
            OnSetClockOffsets?.Invoke(offset);
            if (!NextSetResult.IsOk)
            {
                return NextSetResult;
            }

            CurrentOffset = offset;
            return HardwareResult.Ok();
        }

        public Action<GpuClockOffset>? OnSetClockOffsets { get; set; }

        public HardwareResult ResetClockOffsets()
        {
            if (!IsAvailable)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "NVAPI unavailable.");
            }

            ResetClockOffsetsCount++;
            return SetClockOffsets(GpuClockOffset.Stock);
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeDisplayController : IDisplayController
    {
        public int? CurrentRefreshRate { get; set; } = 165;
        public IReadOnlyList<int> SupportedRates { get; set; } = [60, 165];
        public List<int> SetRefreshRateCalls { get; } = [];
        public List<BlueLightLevel> SetBlueLightCalls { get; } = [];
        public int RestoreGammaRampCount { get; private set; }
        public HardwareResult NextSetRefreshRateResult { get; set; } = HardwareResult.Ok();
        public HardwareResult NextSetBlueLightResult { get; set; } = HardwareResult.Ok();
        public Action<BlueLightLevel>? OnSetBlueLightLevel { get; set; }

        public IReadOnlyList<int> GetSupportedRefreshRates() => SupportedRates;

        public int? GetCurrentRefreshRate() => CurrentRefreshRate;

        public HardwareResult SetRefreshRate(int hz)
        {
            SetRefreshRateCalls.Add(hz);
            if (!NextSetRefreshRateResult.IsOk)
            {
                return NextSetRefreshRateResult;
            }

            CurrentRefreshRate = hz;
            return HardwareResult.Ok();
        }

        public HardwareResult SetBlueLightLevel(BlueLightLevel level)
        {
            SetBlueLightCalls.Add(level);
            OnSetBlueLightLevel?.Invoke(level);
            return NextSetBlueLightResult;
        }

        public HardwareResult RestoreGammaRamp()
        {
            RestoreGammaRampCount++;
            return HardwareResult.Ok();
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeFanCurveEngine : IFanCurveEngine
    {
        public List<string> Calls { get; } = [];
        public FanCurveConfig? LastCustomCurve { get; private set; }
        public (int Cpu, int Gpu)? LastManualSpeeds { get; private set; }
        public int OnSystemSuspendingCount { get; private set; }
        public int OnSystemResumedCount { get; private set; }
        public Action<FanCurveConfig>? OnSetCustomCurve { get; set; }
        public FanControlState CurrentState { get; private set; } = new(FanMode.Auto, null, null, false);

        public HardwareResult SetAuto()
        {
            Calls.Add("Auto");
            CurrentState = new(FanMode.Auto, null, null, false);
            return HardwareResult.Ok();
        }

        public HardwareResult SetMax()
        {
            Calls.Add("Max");
            CurrentState = new(FanMode.Max, null, null, false);
            return HardwareResult.Ok();
        }

        public HardwareResult SetManual(int cpuPercent, int gpuPercent)
        {
            Calls.Add($"Manual({cpuPercent},{gpuPercent})");
            LastManualSpeeds = (cpuPercent, gpuPercent);
            CurrentState = new(FanMode.Custom, cpuPercent, gpuPercent, false);
            return HardwareResult.Ok();
        }

        public HardwareResult SetCustomCurve(FanCurveConfig curve)
        {
            Calls.Add("CustomCurve");
            LastCustomCurve = curve;
            OnSetCustomCurve?.Invoke(curve);
            CurrentState = new(FanMode.Custom, null, null, false);
            return HardwareResult.Ok();
        }

        public HardwareResult TickOnce() => HardwareResult.Ok();

        public HardwareResult OnSystemSuspending()
        {
            Calls.Add("Suspend");
            OnSystemSuspendingCount++;
            CurrentState = new(FanMode.Auto, null, null, false);
            return HardwareResult.Ok();
        }

        public HardwareResult OnSystemResumed()
        {
            Calls.Add("Resume");
            OnSystemResumedCount++;
            return HardwareResult.Ok();
        }

        public HardwareResult EmergencyRestoreAuto() => SetAuto();

        public void Dispose()
        {
        }
    }

    private sealed class FakeModeLedDaemon : IModeLedDaemon
    {
        public bool IsEnabled { get; set; } = true;
        public Dictionary<ThermalMode, ModeLedRule> LastRules { get; private set; } = [];
        public bool LastRestoreStockOnExit { get; private set; }
        public int UpdateRulesCount { get; private set; }
        public List<(ThermalMode Mode, bool WaitSettleDelay)> AppliedModes { get; } = [];
        public HardwareResult NextApplyResult { get; set; } = HardwareResult.Ok();
        public Func<ThermalMode, bool, CancellationToken, Task<HardwareResult>>? ApplyHandler { get; set; }

        public event Action<TimeSpan>? HardwareFlashTriggered;

        public void UpdateRules(IReadOnlyDictionary<ThermalMode, ModeLedRule> rules, bool restoreStockOnExit)
        {
            UpdateRulesCount++;
            LastRules = new Dictionary<ThermalMode, ModeLedRule>(rules);
            LastRestoreStockOnExit = restoreStockOnExit;
        }

        public Task<HardwareResult> ApplyForModeAsync(ThermalMode mode, bool waitSettleDelay, CancellationToken ct = default)
        {
            if (ApplyHandler is not null)
            {
                return ApplyHandler(mode, waitSettleDelay, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (!IsEnabled)
            {
                return Task.FromResult(HardwareResult.Fail(HardwareStatus.Unavailable, "EC unavailable."));
            }

            AppliedModes.Add((mode, waitSettleDelay));
            if (NextApplyResult.IsOk)
            {
                HardwareFlashTriggered?.Invoke(IModeLedDaemon.DefaultRgbYieldDuration);
            }

            return Task.FromResult(NextApplyResult);
        }

        public Task<HardwareResult> PollOnceAsync(CancellationToken ct = default) =>
            Task.FromResult(HardwareResult.Ok());

        public HardwareResult RestoreStock() => HardwareResult.Ok();

        public void Dispose()
        {
        }
    }

    private sealed class FakePowerPlanWatcher : IPowerPlanWatcher
    {
        public bool IsOnAcPower { get; set; } = true;
        public event Action<bool>? PowerSourceChanged;
        public event Action? SystemSuspending;
        public event Action? SystemResumed;

        public void RaisePowerSourceChanged(bool isOnAcPower)
        {
            IsOnAcPower = isOnAcPower;
            PowerSourceChanged?.Invoke(isOnAcPower);
        }

        public void RaiseSystemSuspending() => SystemSuspending?.Invoke();

        public void RaiseSystemResumed() => SystemResumed?.Invoke();

        public void Dispose()
        {
        }
    }

    private sealed class FakeProcessSnapshotProvider : IProcessSnapshotProvider
    {
        public HashSet<string> RunningProcesses { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> GetRunningProcessNames() =>
            new HashSet<string>(RunningProcesses, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeWindowsKeyFilter : IWindowsKeyFilter
    {
        public bool IsLocked { get; private set; }
        public List<bool> SetLockedCalls { get; } = [];

        public HardwareResult SetLocked(bool locked)
        {
            SetLockedCalls.Add(locked);
            IsLocked = locked;
            return HardwareResult.Ok();
        }

        public void Dispose()
        {
            IsLocked = false;
        }
    }

    private sealed class FakeAudioPresets : IAudioPresetController
    {
        public AudioPreset Current { get; set; } = AudioPreset.CustomAudio;
        public List<AudioPreset> SetCalls { get; } = [];
        public HardwareResult? NextSetResult { get; set; }
        public int GetCalls { get; private set; }

        public HardwareResult<AudioPreset> GetPreset()
        {
            GetCalls++;
            return HardwareResult<AudioPreset>.Ok(Current);
        }

        public HardwareResult SetPreset(AudioPreset preset)
        {
            SetCalls.Add(preset);
            if (NextSetResult is { } forced)
            {
                return forced;
            }

            Current = preset;
            return HardwareResult.Ok();
        }

        public HardwareResult<bool> IsOnDefaultOutput() => HardwareResult<bool>.Ok(true);
    }

    private sealed class FakeRgbEngine : IRgbAnimationEngine
    {
        public List<KeyboardLightingConfig> Applied { get; } = [];
        public List<TimeSpan> Holds { get; } = [];

        public RgbEngineState CurrentState { get; } = new(
            KeyboardLightingLayer.HardwareStatic,
            "gradient-wave",
            IsStreaming: false,
            IsPaused: false,
            PauseReason: null,
            HardwareLayerApplied: false,
            default);

        public event Action<KeyboardZones>? FrameRendered { add { } remove { } }
        public event Action<RgbEngineState>? StateChanged { add { } remove { } }

        public HardwareResult ApplyLighting(KeyboardLightingConfig config, bool isOnAcPower)
        {
            Applied.Add(config);
            return HardwareResult.Ok();
        }

        public HardwareResult OnPowerSourceChanged(bool isOnAcPower) => HardwareResult.Ok();
        public void OnSystemSuspending() { }
        public void OnSystemResumed(bool isOnAcPower, bool applyImmediately = true) { }
        public void UpdateLiveTelemetry(ThermalSnapshot? thermal, int? batteryPercent) { }
        public HardwareResult TickOnce() => HardwareResult.Ok();
        public void HoldForPresetFlash(TimeSpan duration) => Holds.Add(duration);
        public void Dispose() { }
    }

    private sealed class EngineHarness : IDisposable
    {
        public FakeAcerGamingWmi GamingWmi { get; } = new();
        public FakeAcerBatteryWmi BatteryWmi { get; } = new();
        public FakeNvApiController NvApi { get; } = new();
        public FakeDisplayController Display { get; } = new();
        public FakeFanCurveEngine FanCurve { get; } = new();
        public FakeModeLedDaemon ModeLed { get; } = new();
        public FakePowerPlanWatcher PowerWatcher { get; } = new();
        public FakeProcessSnapshotProvider Processes { get; } = new();
        public FakeWindowsKeyFilter WinKey { get; } = new();
        public FakeAudioPresets Audio { get; } = new();
        public ScenarioEngine Engine { get; }

        public EngineHarness(
            bool onAcPower = true,
            bool includeBatteryWmi = true,
            bool includeAudio = false,
            IRgbAnimationEngine? rgb = null)
        {
            PowerWatcher.IsOnAcPower = onAcPower;
            Engine = new ScenarioEngine(
                GamingWmi,
                NvApi,
                Display,
                FanCurve,
                ModeLed,
                PowerWatcher,
                Processes,
                WinKey,
                includeBatteryWmi ? BatteryWmi : null,
                rgbAnimationEngine: rgb,
                audioPresets: includeAudio ? Audio : null);
        }

        public void Dispose() => Engine.Dispose();
    }

    private static KeyboardLightingConfig DefaultLighting() =>
        AppConfig.CreateDefault().Scenarios[0].Lighting;

    [Fact]
    public async Task ApplyLighting_AppliesLightingAndTheModeLedRule_WithoutSettingTheModeAgain()
    {
        var rgb = new FakeRgbEngine();
        using var harness = new EngineHarness(rgb: rgb);
        AppConfig config = AppConfig.CreateDefault();
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        ThermalMode mode = harness.Engine.State.ActiveMode;
        string scenarioId = harness.Engine.State.ActiveScenarioId;
        harness.GamingWmi.SetThermalModeCalls.Clear();
        harness.ModeLed.AppliedModes.Clear();
        rgb.Applied.Clear();
        rgb.Holds.Clear();

        KeyboardLightingConfig lighting = config.Scenarios.First(s => s.Id == scenarioId).Lighting with
        {
            ActiveLayer = KeyboardLightingLayer.SoftwareEffect,
            SoftwareEffectId = "christmas-tree",
        };
        var rules = new Dictionary<ThermalMode, ModeLedRule>(config.Global.ModeLedRules)
        {
            [mode] = new ModeLedRule(7),
        };
        AppConfig edited = config with
        {
            Scenarios = config.Scenarios.Select(s => s.Id == scenarioId ? s with { Lighting = lighting } : s).ToList(),
            Global = config.Global with { ModeLedRules = rules },
        };
        Assert.True(AppConfigChanges.OnlyLightingChanged(config, edited));

        Assert.True((await harness.Engine.ApplyLightingAsync(edited)).IsOk);

        // No mode set means no preset flash, so software frames aren't held either.
        Assert.Empty(harness.GamingWmi.SetThermalModeCalls);
        Assert.Empty(rgb.Holds);
        Assert.Equal(lighting, Assert.Single(rgb.Applied));
        Assert.Equal(new ModeLedRule(7), harness.ModeLed.LastRules[mode]);
        Assert.Equal((mode, false), Assert.Single(harness.ModeLed.AppliedModes));
        Assert.Equal(scenarioId, harness.Engine.State.ActiveScenarioId);
        Assert.Equal(mode, harness.Engine.State.ActiveMode);

        // The next full apply uses the edited config.
        Assert.True((await harness.Engine.ApplyConfigAsync(edited)).IsOk);
        Assert.Equal(lighting, rgb.Applied[^1]);
    }

    [Fact]
    public async Task ApplyLighting_BeforeAnyConfig_AppliesItInFull()
    {
        var rgb = new FakeRgbEngine();
        using var harness = new EngineHarness(rgb: rgb);

        Assert.True((await harness.Engine.ApplyLightingAsync(AppConfig.CreateDefault())).IsOk);

        Assert.NotEmpty(harness.GamingWmi.SetThermalModeCalls);
        Assert.Single(rgb.Applied);
    }

    [Fact]
    public async Task EvaluateRunningProcesses_PriorityOrderedMatchWins_AndRestoresBaseScenarioOnExit()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var gameCurve = AppConfig.CreateDefaultFanCurve();

        var scenarioA = new ScenarioProfile(
            Id: "scenario-a",
            Name: "Scenario A",
            AcMode: ThermalMode.Turbo,
            DcMode: ThermalMode.Performance,
            FanMode: FanMode.Custom,
            ManualCpuFanPercent: 80,
            ManualGpuFanPercent: 80,
            CustomFanCurve: gameCurve,
            GpuOcOverride: null,
            Lighting: DefaultLighting(),
            RefreshRateOverrideHz: 165,
            LockWindowsKey: true,
            LinkedExecutables: ["game.exe"]);

        var scenarioB = new ScenarioProfile(
            Id: "scenario-b",
            Name: "Scenario B",
            AcMode: ThermalMode.Performance,
            DcMode: ThermalMode.Balanced,
            FanMode: FanMode.Max,
            ManualCpuFanPercent: 50,
            ManualGpuFanPercent: 50,
            CustomFanCurve: null,
            GpuOcOverride: null,
            Lighting: DefaultLighting(),
            RefreshRateOverrideHz: 60,
            LockWindowsKey: false,
            LinkedExecutables: ["browser.exe"]);

        var baseDaily = AppConfig.CreateDefault().Scenarios[0] with
        {
            Id = "daily-use",
            Name = "Daily Use",
            AcMode = ThermalMode.Balanced,
            DcMode = ThermalMode.Balanced,
            FanMode = FanMode.Auto,
            RefreshRateOverrideHz = null,
            LockWindowsKey = false,
            LinkedExecutables = [],
        };

        var baseQuiet = AppConfig.CreateDefault().Scenarios[2] with
        {
            Id = "quiet",
            Name = "Quiet",
            AcMode = ThermalMode.Quiet,
            DcMode = ThermalMode.Eco,
            FanMode = FanMode.Auto,
            RefreshRateOverrideHz = null,
            LockWindowsKey = false,
            LinkedExecutables = [],
        };

        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = baseDaily.Id,
            Scenarios = [scenarioA, scenarioB, baseDaily, baseQuiet],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal("daily-use", harness.Engine.State.ActiveScenarioId);
        Assert.False(harness.Engine.State.IsAutoMatchedScenario);

        // User chooses Quiet as their base Scenario before launching games.
        Assert.True((await harness.Engine.SelectBaseScenarioAsync("quiet")).IsOk);
        Assert.Equal("quiet", harness.Engine.State.ActiveScenarioId);
        Assert.Equal(ThermalMode.Quiet, harness.Engine.State.ActiveMode);

        // Both game and browser run -> priority-0 Scenario A wins.
        harness.Processes.RunningProcesses.Add("GAME");
        harness.Processes.RunningProcesses.Add("browser");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);

        Assert.Equal("scenario-a", harness.Engine.State.ActiveScenarioId);
        Assert.True(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.NvApi.CurrentOffset);
        Assert.Equal("CustomCurve", harness.FanCurve.Calls[^1]);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);
        Assert.True(harness.WinKey.IsLocked);
        Assert.Equal(ThermalMode.Turbo, harness.ModeLed.AppliedModes[^1].Mode);
        Assert.False(harness.ModeLed.AppliedModes[^1].WaitSettleDelay);

        // Poll again while unchanged -> must not re-apply WMI or NVAPI unnecessarily.
        int wmiCallsBeforeNoopPoll = harness.GamingWmi.SetThermalModeCalls.Count;
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(wmiCallsBeforeNoopPoll, harness.GamingWmi.SetThermalModeCalls.Count);

        // game.exe exits while browser.exe keeps running -> switches to Scenario B.
        harness.Processes.RunningProcesses.Remove("GAME");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);

        Assert.Equal("scenario-b", harness.Engine.State.ActiveScenarioId);
        Assert.True(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.Stock, harness.NvApi.CurrentOffset);
        Assert.Equal("Max", harness.FanCurve.Calls[^1]);
        Assert.Equal(60, harness.Display.CurrentRefreshRate);
        Assert.False(harness.WinKey.IsLocked);

        // browser.exe exits -> restores the last manually selected base Scenario ("quiet").
        harness.Processes.RunningProcesses.Remove("browser");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);

        Assert.Equal("quiet", harness.Engine.State.ActiveScenarioId);
        Assert.False(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Equal(ThermalMode.Quiet, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
        Assert.Equal("Auto", harness.FanCurve.Calls[^1]);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);
        Assert.False(harness.WinKey.IsLocked);
    }

    [Fact]
    public async Task HandlePowerSourceChanged_ToBattery_BlocksTurbo_ResetsGpuOc_AndAppliesAuto60Hz()
    {
        using var harness = new EngineHarness(onAcPower: true);
        harness.Display.CurrentRefreshRate = 165;

        var gaming = AppConfig.CreateDefault().Scenarios[1] with
        {
            AcMode = ThermalMode.Turbo,
            DcMode = ThermalMode.Performance,
            RefreshRateOverrideHz = 165,
            LockWindowsKey = true,
        };

        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = gaming.Id,
            Global = AppConfig.CreateDefault().Global with { Auto60HzOnBattery = true },
            Scenarios = [gaming],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);

        var stateEvents = new List<ActiveRuntimeState>();
        var notifications = new List<(ThermalMode Mode, string Scenario)>();
        harness.Engine.StateChanged += s => stateEvents.Add(s);
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

        // Switch to battery (DC).
        Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(false)).IsOk);

        Assert.False(harness.Engine.State.IsOnAcPower);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
        Assert.NotEqual(ThermalMode.Turbo, harness.GamingWmi.SetThermalModeCalls[^1]);
        Assert.Equal(ThermalMode.Performance, harness.GamingWmi.SetThermalModeCalls[^1]);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.Stock, harness.NvApi.CurrentOffset);
        Assert.True(harness.NvApi.ResetClockOffsetsCount >= 1);
        Assert.Equal(60, harness.Display.CurrentRefreshRate);
        Assert.Equal(ThermalMode.Performance, harness.ModeLed.AppliedModes[^1].Mode);
        Assert.Single(stateEvents);
        Assert.Single(notifications);
        Assert.Equal((ThermalMode.Performance, gaming.Name), notifications[0]);

        // Switching back to AC restores AC Turbo, +100/+200 OC, and 165 Hz.
        Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(true)).IsOk);
        Assert.True(harness.Engine.State.IsOnAcPower);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);
    }

    [Fact]
    public async Task HandlePowerSourceChanged_ToBattery_ClampsMisconfiguredDcTurboAndOcOverrideToStock()
    {
        using var harness = new EngineHarness(onAcPower: true);

        var misconfigured = AppConfig.CreateDefault().Scenarios[1] with
        {
            AcMode = ThermalMode.Turbo,
            DcMode = ThermalMode.Turbo,
            GpuOcOverride = new GpuClockOffset(125, 250),
            RefreshRateOverrideHz = 165,
        };

        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = misconfigured.Id,
            Global = AppConfig.CreateDefault().Global with { Auto60HzOnBattery = false },
            Scenarios = [misconfigured],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(new GpuClockOffset(125, 250), harness.Engine.State.AppliedGpuOc);

        int refreshCallsBeforeDc = harness.Display.SetRefreshRateCalls.Count;
        Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(false)).IsOk);

        // Never applies Turbo on battery even if DcMode was edited to Turbo; OC is always clamped to 0/0.
        Assert.NotEqual(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
        Assert.Equal(GpuClockOffset.Stock, harness.NvApi.CurrentOffset);
        // Auto60HzOnBattery is false, so 60 Hz was not forced; scenario's 165 Hz stays respected.
        Assert.DoesNotContain(60, harness.Display.SetRefreshRateCalls.Skip(refreshCallsBeforeDc));
    }

    [Fact]
    public async Task ApplyManualThermalModeOverride_RejectsTurboOnBattery_AndPreservesScenarioWinLockAndRefresh()
    {
        // 1. On battery -> Turbo must be rejected without mutating hardware or state.
        using (var batteryHarness = new EngineHarness(onAcPower: false))
        {
            AppConfig config = AppConfig.CreateDefault();
            Assert.True((await batteryHarness.Engine.ApplyConfigAsync(config)).IsOk);

            int wmiCallsBefore = batteryHarness.GamingWmi.SetThermalModeCalls.Count;
            int nvapiCallsBefore = batteryHarness.NvApi.SetClockOffsetCalls.Count;
            int modeLedCallsBefore = batteryHarness.ModeLed.AppliedModes.Count;

            HardwareResult turboAttempt = await batteryHarness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo);
            Assert.Equal(HardwareStatus.RejectedByFirmware, turboAttempt.Status);
            Assert.Null(batteryHarness.Engine.State.ManualModeOverride);
            Assert.Equal(ThermalMode.Balanced, batteryHarness.Engine.State.ActiveMode);
            Assert.Equal(wmiCallsBefore, batteryHarness.GamingWmi.SetThermalModeCalls.Count);
            Assert.Equal(nvapiCallsBefore, batteryHarness.NvApi.SetClockOffsetCalls.Count);
            Assert.Equal(modeLedCallsBefore, batteryHarness.ModeLed.AppliedModes.Count);
        }

        // 2. On AC -> Balanced -> Performance updates mode, GPU OC, ModeLedDaemon while keeping WinLock & Refresh untouched.
        using (var acHarness = new EngineHarness(onAcPower: true))
        {
            var scenario = AppConfig.CreateDefault().Scenarios[0] with
            {
                AcMode = ThermalMode.Balanced,
                RefreshRateOverrideHz = 165,
                LockWindowsKey = true,
            };

            var defaults = AppConfig.CreateDefaultModeGpuOcDefaults();
            defaults[ThermalMode.Performance] = new GpuClockOffset(75, 150);

            var config = AppConfig.CreateDefault() with
            {
                ActiveBaseScenarioId = scenario.Id,
                ModeGpuOcDefaults = defaults,
                Scenarios = [scenario],
            };

            Assert.True((await acHarness.Engine.ApplyConfigAsync(config)).IsOk);
            Assert.True(acHarness.WinKey.IsLocked);
            Assert.Equal(165, acHarness.Display.CurrentRefreshRate);

            int winLockCallsBefore = acHarness.WinKey.SetLockedCalls.Count;
            int refreshCallsBefore = acHarness.Display.SetRefreshRateCalls.Count;
            int fanCallsBefore = acHarness.FanCurve.Calls.Count;

            var notifications = new List<(ThermalMode Mode, string ScenarioName)>();
            acHarness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

            Assert.True((await acHarness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance)).IsOk);

            Assert.Equal(ThermalMode.Performance, acHarness.Engine.State.ActiveMode);
            Assert.Equal(ThermalMode.Performance, acHarness.Engine.State.ManualModeOverride);
            Assert.Equal(ThermalMode.Performance, acHarness.GamingWmi.SetThermalModeCalls[^1]);
            Assert.Equal(new GpuClockOffset(75, 150), acHarness.Engine.State.AppliedGpuOc);
            Assert.Equal(new GpuClockOffset(75, 150), acHarness.NvApi.CurrentOffset);
            Assert.Equal(ThermalMode.Performance, acHarness.ModeLed.AppliedModes[^1].Mode);

            // WinLock, refresh rate, and fans must remain intact and untouched.
            Assert.True(acHarness.WinKey.IsLocked);
            Assert.Equal(165, acHarness.Display.CurrentRefreshRate);
            Assert.Equal(winLockCallsBefore, acHarness.WinKey.SetLockedCalls.Count);
            Assert.Equal(refreshCallsBefore, acHarness.Display.SetRefreshRateCalls.Count);
            Assert.Equal(fanCallsBefore, acHarness.FanCurve.Calls.Count);
            Assert.Single(notifications, (ThermalMode.Performance, scenario.Name));

            // ClearManualModeOverrideAsync restores Balanced and Stock GPU OC.
            Assert.True((await acHarness.Engine.ClearManualModeOverrideAsync()).IsOk);
            Assert.Null(acHarness.Engine.State.ManualModeOverride);
            Assert.Equal(ThermalMode.Balanced, acHarness.Engine.State.ActiveMode);
            Assert.Equal(GpuClockOffset.Stock, acHarness.Engine.State.AppliedGpuOc);
        }
    }

    [Fact]
    public async Task HandleSystemSuspending_DelegatesToFanCurveEngineAutoRestore()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var config = AppConfig.CreateDefault() with
        {
            Global = AppConfig.CreateDefault().Global with { BlueLight = BlueLightLevel.Medium },
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        HardwareResult suspendResult = harness.Engine.HandleSystemSuspending();
        Assert.True(suspendResult.IsOk);
        Assert.Equal(1, harness.FanCurve.OnSystemSuspendingCount);
        Assert.Equal(1, harness.Display.RestoreGammaRampCount);

        // Simulate AC unplugged while asleep, then resume.
        harness.PowerWatcher.IsOnAcPower = false;
        HardwareResult resumeResult = await harness.Engine.HandleSystemResumedAsync();
        Assert.True(resumeResult.IsOk);
        Assert.False(harness.Engine.State.IsOnAcPower);
        Assert.Equal(60, harness.Display.CurrentRefreshRate);
        Assert.Equal(BlueLightLevel.Medium, harness.Display.SetBlueLightCalls[^1]);
    }

    [Fact]
    public async Task ApplyConfigAndGracefulFallback_AppliesGlobalToggles_AndIgnoresUnavailableOptionalBackends()
    {
        using var harness = new EngineHarness(onAcPower: true);
        harness.NvApi.IsAvailable = false;
        harness.ModeLed.IsEnabled = false;

        var config = AppConfig.CreateDefault() with
        {
            Global = AppConfig.CreateDefault().Global with
            {
                BatteryChargeLimit80 = true,
                BlueLight = BlueLightLevel.High,
                RestoreStockModeLedOnExit = false,
                ShowModeOsd = false,
            },
        };

        HardwareResult result = await harness.Engine.ApplyConfigAsync(config);
        Assert.True(result.IsOk);
        Assert.Equal([true], harness.BatteryWmi.ChargeLimitCalls);
        Assert.Equal([BlueLightLevel.High], harness.Display.SetBlueLightCalls);
        Assert.Equal(1, harness.ModeLed.UpdateRulesCount);
        Assert.False(harness.ModeLed.LastRestoreStockOnExit);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);

        var notifications = new List<(ThermalMode, string)>();
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

        // ShowModeOsd = false suppresses OSD notifications on mode overrides.
        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)).IsOk);
        Assert.Empty(notifications);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
    }

    [Fact]
    public async Task PowerPlanWatcherEvents_DriveScenarioEngine_AndUnsubscribeOnDispose()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var gaming = AppConfig.CreateDefault().Scenarios[1];
        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = gaming.Id,
            Scenarios = [gaming],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);

        harness.PowerWatcher.RaisePowerSourceChanged(false);
        Assert.False(harness.Engine.State.IsOnAcPower);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);

        harness.PowerWatcher.RaiseSystemSuspending();
        Assert.Equal(1, harness.FanCurve.OnSystemSuspendingCount);

        harness.PowerWatcher.IsOnAcPower = true;
        harness.PowerWatcher.RaiseSystemResumed();
        Assert.True(harness.Engine.State.IsOnAcPower);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);

        harness.Engine.Dispose();

        // After Dispose(), watcher events must no longer invoke ScenarioEngine.
        int fanSuspendsBefore = harness.FanCurve.OnSystemSuspendingCount;
        harness.PowerWatcher.RaiseSystemSuspending();
        Assert.Equal(fanSuspendsBefore, harness.FanCurve.OnSystemSuspendingCount);
    }

    [Fact]
    public void WindowsProcessSnapshotProvider_NormalizesExecutableNames_AndIncludesCurrentProcess()
    {
        Assert.Equal("cyberpunk2077", WindowsProcessSnapshotProvider.NormalizeExecutableName("cyberpunk2077.exe"));
        Assert.Equal("Cyberpunk2077", WindowsProcessSnapshotProvider.NormalizeExecutableName("  \"C:\\Games\\CP2077\\Cyberpunk2077.EXE\"  "));
        Assert.Equal("my.app", WindowsProcessSnapshotProvider.NormalizeExecutableName("my.app.exe"));
        Assert.Equal("my.app", WindowsProcessSnapshotProvider.NormalizeExecutableName("my.app"));
        Assert.Equal(string.Empty, WindowsProcessSnapshotProvider.NormalizeExecutableName("   "));

        var provider = new WindowsProcessSnapshotProvider();
        IReadOnlySet<string> running = provider.GetRunningProcessNames();
        string currentProcess = Environment.ProcessPath is string path
            ? Path.GetFileNameWithoutExtension(path)
            : System.Diagnostics.Process.GetCurrentProcess().ProcessName;

        Assert.NotEmpty(running);
        Assert.Contains(currentProcess, running);
        Assert.Contains(currentProcess.ToUpperInvariant(), running);
        Assert.DoesNotContain(running, static name => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void WindowsPowerPlanWatcher_HandlesPowerBroadcastMessages_AndRealWindowPumpSafely()
    {
        bool? simulatedAc = true;
        using var watcher = new WindowsPowerPlanWatcher(() => simulatedAc);
        Assert.True(watcher.IsOnAcPower);

        var powerEvents = new List<bool>();
        int suspendCount = 0;
        int resumeCount = 0;
        bool? acSeenDuringResume = null;
        using var powerEventSignal = new ManualResetEventSlim(false);
        using var suspendSignal = new ManualResetEventSlim(false);
        using var resumeSignal = new ManualResetEventSlim(false);

        watcher.PowerSourceChanged += ac =>
        {
            powerEvents.Add(ac);
            powerEventSignal.Set();
        };
        watcher.SystemSuspending += () =>
        {
            suspendCount++;
            suspendSignal.Set();
        };
        watcher.SystemResumed += () =>
        {
            resumeCount++;
            acSeenDuringResume = watcher.IsOnAcPower;
            resumeSignal.Set();
        };

        // 1. Direct message parser checks (PBT_APMPOWERSTATUSCHANGE, PBT_APMSUSPEND, PBT_APMRESUMEAUTOMATIC, PBT_POWERSETTINGCHANGE).
        Assert.True(watcher.ProcessPowerBroadcastMessage(WindowsPowerPlanWatcher.PbtApmPowerStatusChange, 0));
        Assert.Empty(powerEvents);

        simulatedAc = false;
        Assert.True(watcher.ProcessPowerBroadcastMessage(WindowsPowerPlanWatcher.PbtApmPowerStatusChange, 0));
        Assert.False(watcher.IsOnAcPower);
        Assert.Equal([false], powerEvents);

        Assert.True(watcher.ProcessPowerBroadcastMessage(WindowsPowerPlanWatcher.PbtApmSuspend, 0));
        Assert.Equal(1, suspendCount);

        simulatedAc = true;
        Assert.True(watcher.ProcessPowerBroadcastMessage(WindowsPowerPlanWatcher.PbtApmResumeAutomatic, 0));
        Assert.Equal(1, resumeCount);
        Assert.True(acSeenDuringResume);
        Assert.Equal([false, true], powerEvents);

        Assert.False(watcher.ProcessPowerBroadcastMessage(0x9999, 0));

        // 2. Real Win32 HWND_MESSAGE window + RegisterSuspendResumeNotification + RegisterPowerSettingNotification.
        HardwareResult startRes = watcher.Start();
        Assert.True(startRes.IsOk, $"WindowsPowerPlanWatcher.Start() failed: {startRes.Status} - {startRes.Message}");
        Assert.True(watcher.Start().IsOk);
        Assert.NotEqual(nint.Zero, watcher.WindowHandle);

        int callerThreadId = Environment.CurrentManagedThreadId;
        int? lastEventThreadId = null;
        watcher.PowerSourceChanged += _ => lastEventThreadId = Environment.CurrentManagedThreadId;

        // Post PBT_APMSUSPEND through the live Win32 message loop.
        suspendSignal.Reset();
        Assert.True(Win32TestNative.PostMessageW(
            watcher.WindowHandle,
            WindowsPowerPlanWatcher.WmPowerBroadcast,
            WindowsPowerPlanWatcher.PbtApmSuspend,
            0));
        Assert.True(suspendSignal.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for PBT_APMSUSPEND dispatch.");
        Assert.Equal(2, suspendCount);

        // Registering for GUID_ACDC_POWER_SOURCE makes Windows deliver this machine's real AC state to the
        // watcher. Normalize back to "on AC" so the resume step always sees an AC -> DC change, whether the
        // laptop running the tests is plugged in or not.
        simulatedAc = true;
        _ = watcher.ProcessPowerBroadcastMessage(WindowsPowerPlanWatcher.PbtApmPowerStatusChange, 0);
        Assert.True(watcher.IsOnAcPower);

        // Post PBT_APMRESUMEAUTOMATIC through the live Win32 message loop with AC changed to DC while suspended.
        simulatedAc = false;
        resumeSignal.Reset();
        powerEventSignal.Reset();
        Assert.True(Win32TestNative.PostMessageW(
            watcher.WindowHandle,
            WindowsPowerPlanWatcher.WmPowerBroadcast,
            WindowsPowerPlanWatcher.PbtApmResumeAutomatic,
            0));
        Assert.True(resumeSignal.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for PBT_APMRESUMEAUTOMATIC dispatch.");
        Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for PowerSourceChanged on resume.");
        Assert.False(acSeenDuringResume);
        Assert.False(watcher.IsOnAcPower);
        Assert.NotEqual(callerThreadId, lastEventThreadId);

        // Send PBT_POWERSETTINGCHANGE (0x8013) with GUID_ACDC_POWER_SOURCE = PoAc (0 => AC true) through live STA message loop
        // (Win32 requires SendMessage for pointer-bearing WM_POWERBROADCAST payloads).
        nint acSettingBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 0u);
        try
        {
            powerEventSignal.Reset();
            lastEventThreadId = null;
            nint res = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                acSettingBuffer);
            Assert.Equal((nint)1, res);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for PBT_POWERSETTINGCHANGE(PoAc) dispatch.");
            Assert.True(watcher.IsOnAcPower);
            Assert.True(powerEvents[^1]);
            Assert.NotEqual(callerThreadId, lastEventThreadId);
        }
        finally
        {
            Marshal.FreeHGlobal(acSettingBuffer);
        }

        // Send PBT_POWERSETTINGCHANGE (0x8013) with GUID_ACDC_POWER_SOURCE = PoDc (1 => AC false) through live STA message loop.
        nint dcSettingBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 1u);
        try
        {
            powerEventSignal.Reset();
            lastEventThreadId = null;
            nint res = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                dcSettingBuffer);
            Assert.Equal((nint)1, res);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)), "Timed out waiting for PBT_POWERSETTINGCHANGE(PoDc) dispatch.");
            Assert.False(watcher.IsOnAcPower);
            Assert.False(powerEvents[^1]);
            Assert.NotEqual(callerThreadId, lastEventThreadId);
        }
        finally
        {
            Marshal.FreeHGlobal(dcSettingBuffer);
        }

        // Unrelated power setting GUID must not emit PowerSourceChanged.
        nint otherGuidBuffer = AllocPowerSettingBuffer(Guid.NewGuid(), 0u);
        try
        {
            int countBefore = powerEvents.Count;
            _ = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                otherGuidBuffer);
            Assert.Equal(countBefore, powerEvents.Count);
        }
        finally
        {
            Marshal.FreeHGlobal(otherGuidBuffer);
        }

        // PoAc (0) -> AC true, then PoHot (2) -> AC false.
        nint backToAcBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 0u);
        nint poHotBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 2u);
        try
        {
            powerEventSignal.Reset();
            _ = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                backToAcBuffer);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(watcher.IsOnAcPower);

            powerEventSignal.Reset();
            nint hotRes = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                poHotBuffer);
            Assert.Equal((nint)1, hotRes);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)));
            Assert.False(watcher.IsOnAcPower);
            Assert.False(powerEvents[^1]);
        }
        finally
        {
            Marshal.FreeHGlobal(backToAcBuffer);
            Marshal.FreeHGlobal(poHotBuffer);
        }

        // Truncated DataLength < sizeof(uint) falls back to GetSystemPowerStatus reader.
        simulatedAc = true;
        nint shortLenBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 1u, dataLength: 2);
        try
        {
            powerEventSignal.Reset();
            nint shortRes = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                shortLenBuffer);
            Assert.Equal((nint)1, shortRes);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(watcher.IsOnAcPower);
            Assert.True(powerEvents[^1]);
        }
        finally
        {
            Marshal.FreeHGlobal(shortLenBuffer);
        }

        // lParam == 0 on PBT_POWERSETTINGCHANGE falls back to GetSystemPowerStatus reader.
        simulatedAc = false;
        powerEventSignal.Reset();
        nint zeroLParamRes = Win32TestNative.SendMessageW(
            watcher.WindowHandle,
            WindowsPowerPlanWatcher.WmPowerBroadcast,
            WindowsPowerPlanWatcher.PbtPowerSettingChange,
            0);
        Assert.Equal((nint)1, zeroLParamRes);
        Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)));
        Assert.False(watcher.IsOnAcPower);
        Assert.False(powerEvents[^1]);

        // simulatedAc == null (e.g. ACLineStatus == 255 / API failure) on lParam == 0, DataLength < sizeof(uint),
        // or unknown dataValue == 99 must preserve existing IsOnAcPower without emitting PowerSourceChanged.
        nint poAcResetBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 0u);
        nint shortLenNullBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 1u, dataLength: 2);
        nint unknownValueNullBuffer = AllocPowerSettingBuffer(WindowsPowerPlanWatcher.GuidAcDcPowerSource, 99u);
        try
        {
            powerEventSignal.Reset();
            _ = Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                poAcResetBuffer);
            Assert.True(powerEventSignal.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(watcher.IsOnAcPower);

            simulatedAc = null;
            int eventsBeforeNullFallback = powerEvents.Count;

            Assert.Equal((nint)1, Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                0));
            Assert.True(watcher.IsOnAcPower);
            Assert.Equal(eventsBeforeNullFallback, powerEvents.Count);

            Assert.Equal((nint)1, Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                shortLenNullBuffer));
            Assert.True(watcher.IsOnAcPower);
            Assert.Equal(eventsBeforeNullFallback, powerEvents.Count);

            Assert.Equal((nint)1, Win32TestNative.SendMessageW(
                watcher.WindowHandle,
                WindowsPowerPlanWatcher.WmPowerBroadcast,
                WindowsPowerPlanWatcher.PbtPowerSettingChange,
                unknownValueNullBuffer));
            Assert.True(watcher.IsOnAcPower);
            Assert.Equal(eventsBeforeNullFallback, powerEvents.Count);
        }
        finally
        {
            Marshal.FreeHGlobal(poAcResetBuffer);
            Marshal.FreeHGlobal(shortLenNullBuffer);
            Marshal.FreeHGlobal(unknownValueNullBuffer);
        }

        watcher.Dispose();
        watcher.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = watcher.Start());
    }

    private static nint AllocPowerSettingBuffer(Guid settingGuid, uint value, int dataLength = 4)
    {
        nint buffer = Marshal.AllocHGlobal(24);
        byte[] guidBytes = settingGuid.ToByteArray();
        Marshal.Copy(guidBytes, 0, buffer, 16);
        Marshal.WriteInt32(buffer, 16, dataLength);
        Marshal.WriteInt32(buffer, 20, unchecked((int)value));
        return buffer;
    }

    private static class Win32TestNative
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    }

    [Fact]
    public async Task SelectBaseScenario_WhileAutoMatched_DefersSwitchUntilGameExits_AndRejectsInvalidIds()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var defaults = AppConfig.CreateDefault();
        var gaming = defaults.Scenarios[1] with { LinkedExecutables = ["game.exe"] };
        var config = defaults with { Scenarios = [defaults.Scenarios[0], gaming, defaults.Scenarios[2]] };

        Assert.Equal(HardwareStatus.Unavailable, (await harness.Engine.SelectBaseScenarioAsync("quiet")).Status);
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        Assert.Equal(HardwareStatus.InvalidArgument, (await harness.Engine.SelectBaseScenarioAsync("")).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, (await harness.Engine.SelectBaseScenarioAsync("missing")).Status);

        harness.Processes.RunningProcesses.Add("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("gaming", harness.Engine.State.ActiveScenarioId);
        Assert.True(harness.Engine.State.IsAutoMatchedScenario);

        // Apply temporary manual mode override while game is running.
        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance)).IsOk);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ManualModeOverride);

        // Unchanged process poll while alt-tabbed preserves both auto-matched scenario and manual override.
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("gaming", harness.Engine.State.ActiveScenarioId);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ManualModeOverride);

        // Selecting base scenario while auto-matched records choice without interrupting game.
        Assert.True((await harness.Engine.SelectBaseScenarioAsync("quiet")).IsOk);
        Assert.Equal("gaming", harness.Engine.State.ActiveScenarioId);
        Assert.True(harness.Engine.State.IsAutoMatchedScenario);

        // Game exits -> switches to newly chosen base scenario ("quiet") and clears manual override.
        harness.Processes.RunningProcesses.Remove("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("quiet", harness.Engine.State.ActiveScenarioId);
        Assert.False(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Null(harness.Engine.State.ManualModeOverride);
        Assert.Equal(ThermalMode.Quiet, harness.Engine.State.ActiveMode);
    }

    [Fact]
    public async Task Scenario_WithManualFanSpeeds_AndWmiOverrideFailure_HandlesBothCleanly()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var manualFanScenario = AppConfig.CreateDefault().Scenarios[0] with
        {
            FanMode = FanMode.Custom,
            CustomFanCurve = null,
            ManualCpuFanPercent = 65,
            ManualGpuFanPercent = 70,
        };

        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = manualFanScenario.Id,
            Scenarios = [manualFanScenario],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal((65, 70), harness.FanCurve.LastManualSpeeds);
        Assert.Equal("Manual(65,70)", harness.FanCurve.Calls[^1]);

        harness.GamingWmi.NextSetThermalModeResult = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "Firmware busy");
        HardwareResult failOverride = await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance);
        Assert.Equal(HardwareStatus.RejectedByFirmware, failOverride.Status);
        Assert.Null(harness.Engine.State.ManualModeOverride);
        Assert.Equal(ThermalMode.Balanced, harness.Engine.State.ActiveMode);
    }

    [Fact]
    public async Task PartialHardwareFailures_PreserveActualGpuOcAndRefreshOverrideState()
    {
        using var harness = new EngineHarness(onAcPower: true);
        harness.Display.CurrentRefreshRate = 60;

        var gameScenario = AppConfig.CreateDefault().Scenarios[1] with
        {
            Id = "game-oc",
            AcMode = ThermalMode.Turbo,
            GpuOcOverride = new GpuClockOffset(100, 200),
            RefreshRateOverrideHz = 165,
            LinkedExecutables = ["game.exe"],
        };

        var dailyScenario = AppConfig.CreateDefault().Scenarios[0] with
        {
            Id = "daily-use",
            AcMode = ThermalMode.Balanced,
            RefreshRateOverrideHz = null,
            LinkedExecutables = [],
        };

        var config = AppConfig.CreateDefault() with
        {
            ActiveBaseScenarioId = dailyScenario.Id,
            Scenarios = [gameScenario, dailyScenario],
        };

        // Fail initial refresh rate override while entering game -> _refreshRateOverridden must remain false.
        harness.Display.NextSetRefreshRateResult = HardwareResult.Fail(HardwareStatus.TransportError, "Display locked");
        harness.Processes.RunningProcesses.Add("game.exe");
        HardwareResult initialApply = await harness.Engine.ApplyConfigAsync(config);
        Assert.Equal(HardwareStatus.TransportError, initialApply.Status);
        Assert.Equal(new GpuClockOffset(100, 200), harness.Engine.State.AppliedGpuOc);

        // Exit game with working display -> since 165 Hz override never succeeded, no spurious restore SetRefreshRate(60) call occurs.
        harness.Display.NextSetRefreshRateResult = HardwareResult.Ok();
        int refreshCallsBeforeExit = harness.Display.SetRefreshRateCalls.Count;
        harness.Processes.RunningProcesses.Remove("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(refreshCallsBeforeExit, harness.Display.SetRefreshRateCalls.Count);

        // Enter game with working display (baseline 60 -> 165 Hz, OC +100/+200).
        harness.Processes.RunningProcesses.Add("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);
        Assert.Equal(new GpuClockOffset(100, 200), harness.Engine.State.AppliedGpuOc);

        // Attempting higher manual OC +200/+300 fails -> AppliedGpuOc must keep prior +100/+200 instead of falsely reporting Stock.
        var defaultsWithHigherTurbo = new Dictionary<ThermalMode, GpuClockOffset>(config.ModeGpuOcDefaults)
        {
            [ThermalMode.Performance] = new GpuClockOffset(150, 250),
        };
        var updatedConfig = config with
        {
            ModeGpuOcDefaults = defaultsWithHigherTurbo,
            Scenarios = [gameScenario with { GpuOcOverride = null }, dailyScenario],
        };
        Assert.True((await harness.Engine.ApplyConfigAsync(updatedConfig)).IsOk);
        Assert.Equal(new GpuClockOffset(100, 200), harness.Engine.State.AppliedGpuOc);

        harness.NvApi.NextSetResult = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "OC rejected");
        HardwareResult failOcOverride = await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance);
        Assert.Equal(HardwareStatus.RejectedByFirmware, failOcOverride.Status);
        Assert.Equal(new GpuClockOffset(100, 200), harness.Engine.State.AppliedGpuOc);

        // Failing to restore baseline 60 Hz when exiting game keeps _refreshRateOverridden true so next transition retries restore.
        harness.NvApi.NextSetResult = HardwareResult.Ok();
        harness.Display.NextSetRefreshRateResult = HardwareResult.Fail(HardwareStatus.TransportError, "Restore failed");
        harness.Processes.RunningProcesses.Remove("game.exe");
        HardwareResult exitResult = await harness.Engine.EvaluateRunningProcessesAsync();
        Assert.Equal(HardwareStatus.TransportError, exitResult.Status);
        Assert.Equal(165, harness.Display.CurrentRefreshRate);

        // Next transition clears override once SetRefreshRate(60) succeeds.
        harness.Display.NextSetRefreshRateResult = HardwareResult.Ok();
        Assert.True((await harness.Engine.SelectBaseScenarioAsync("daily-use")).IsOk);
        Assert.Equal(60, harness.Display.CurrentRefreshRate);
    }

    [Fact]
    public async Task ApplyManualThermalModeOverride_WhenCancelledBeforeModeLed_CommitsModeAndStateConsistently()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var config = AppConfig.CreateDefault();
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        using var cts = new CancellationTokenSource();
        var stateEvents = new List<ActiveRuntimeState>();
        harness.Engine.StateChanged += s => stateEvents.Add(s);

        // Cancel caller token right after WMI SetThermalMode succeeds (during GPU OC step before ModeLedDaemon).
        harness.NvApi.OnSetClockOffsets = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Performance, cts.Token));

        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ManualModeOverride);
        Assert.Single(stateEvents);
        Assert.Equal(ThermalMode.Performance, stateEvents[0].ActiveMode);
    }

    [Fact]
    public async Task EvaluateRunningProcesses_WhenSuspendOccursMidTransition_AbortsFanOverrideAndKeepsAuto()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var gaming = AppConfig.CreateDefault().Scenarios[1] with
        {
            FanMode = FanMode.Custom,
            CustomFanCurve = AppConfig.CreateDefaultFanCurve(),
            LinkedExecutables = ["game.exe"],
        };
        var config = AppConfig.CreateDefault() with
        {
            Scenarios = [gaming, AppConfig.CreateDefault().Scenarios[0]],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        // Trigger HandleSystemSuspending right inside WMI SetThermalMode during scenario switch.
        harness.GamingWmi.OnSetThermalMode = _mode => { _ = harness.Engine.HandleSystemSuspending(); };
        harness.Processes.RunningProcesses.Add("game.exe");

        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(1, harness.FanCurve.OnSystemSuspendingCount);
        Assert.Equal(FanMode.Auto, harness.FanCurve.CurrentState.Mode);
        Assert.DoesNotContain("CustomCurve", harness.FanCurve.Calls);
    }

    [Fact]
    public async Task EvaluateRunningProcesses_WhenCancelledDuringModeLed_CommitsStateAndRestoresBaseOnExit()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var defaults = AppConfig.CreateDefault();
        var gaming = defaults.Scenarios[1] with { LinkedExecutables = ["game.exe"] };
        var config = defaults with { Scenarios = [gaming, defaults.Scenarios[0]] };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        using var cts = new CancellationTokenSource();
        var stateEvents = new List<ActiveRuntimeState>();
        var notifications = new List<(ThermalMode, string)>();
        harness.Engine.StateChanged += s => stateEvents.Add(s);
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

        // Cancel caller token inside ModeLedDaemon after ScenarioEngine finished hardware writes & committed state.
        harness.ModeLed.ApplyHandler = (_, _, token) =>
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(HardwareResult.Ok());
        };

        harness.Processes.RunningProcesses.Add("game.exe");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Engine.EvaluateRunningProcessesAsync(cts.Token));

        Assert.Equal("gaming", harness.Engine.State.ActiveScenarioId);
        Assert.True(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.Engine.State.AppliedGpuOc);
        Assert.Single(stateEvents);
        Assert.Equal("gaming", stateEvents[0].ActiveScenarioId);
        Assert.Empty(notifications);

        // Next evaluation after game exits must restore daily-use cleanly.
        harness.ModeLed.ApplyHandler = null;
        harness.Processes.RunningProcesses.Remove("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("daily-use", harness.Engine.State.ActiveScenarioId);
        Assert.False(harness.Engine.State.IsAutoMatchedScenario);
        Assert.Equal(GpuClockOffset.Stock, harness.Engine.State.AppliedGpuOc);
    }

    [Fact]
    public async Task EvaluateRunningProcesses_WhenDisposedDuringModeLed_ThrowsObjectDisposedException()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var defaults = AppConfig.CreateDefault();
        var gaming = defaults.Scenarios[1] with { LinkedExecutables = ["game.exe"] };
        var config = defaults with { Scenarios = [gaming, defaults.Scenarios[0]] };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        var enteredModeLed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ModeLed.ApplyHandler = async (_, _, token) =>
        {
            enteredModeLed.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return HardwareResult.Ok();
        };

        var stateEventsAfterConfig = new List<ActiveRuntimeState>();
        harness.Engine.StateChanged += s => stateEventsAfterConfig.Add(s);

        harness.Processes.RunningProcesses.Add("game.exe");
        Task<HardwareResult> evalTask = harness.Engine.EvaluateRunningProcessesAsync();

        await enteredModeLed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        harness.Engine.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => evalTask);
        Assert.Empty(stateEventsAfterConfig);
    }

    [Fact]
    public async Task ApplyManualThermalModeOverride_WhenSuspendedMidTransition_AbortsGpuOcStateAndOsd()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var config = AppConfig.CreateDefault();
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        var notifications = new List<(ThermalMode, string)>();
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

        int ocCallsBefore = harness.NvApi.SetClockOffsetCalls.Count;
        harness.GamingWmi.OnSetThermalMode = _mode => { _ = harness.Engine.HandleSystemSuspending(); };

        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)).IsOk);
        Assert.Equal(ocCallsBefore, harness.NvApi.SetClockOffsetCalls.Count);
        Assert.Null(harness.Engine.State.ManualModeOverride);
        Assert.Equal(ThermalMode.Balanced, harness.Engine.State.ActiveMode);
        Assert.Empty(notifications);
    }

    [Fact]
    public async Task SuspendGuards_DeferGlobalConfigUntilResume_KeepLogicalStateSynced_AndNotifyWhenConfigNull()
    {
        // 1. HandleSystemResumedAsync with _config == null emits StateChanged if AC status changed while asleep.
        using (var nullCfgHarness = new EngineHarness(onAcPower: true))
        {
            var states = new List<ActiveRuntimeState>();
            nullCfgHarness.Engine.StateChanged += s => states.Add(s);

            Assert.True(nullCfgHarness.Engine.HandleSystemSuspending().IsOk);
            nullCfgHarness.PowerWatcher.IsOnAcPower = false;
            Assert.True((await nullCfgHarness.Engine.HandleSystemResumedAsync()).IsOk);

            Assert.False(nullCfgHarness.Engine.State.IsOnAcPower);
            Assert.Single(states);
            Assert.False(states[0].IsOnAcPower);
            Assert.Equal(1, nullCfgHarness.FanCurve.OnSystemResumedCount);
        }

        // 2. ApplyConfigAsync while suspended skips ChargeLimit & BlueLight until resume; suspended updates keep State in sync.
        using (var harness = new EngineHarness(onAcPower: true))
        {
            Assert.True(harness.Engine.HandleSystemSuspending().IsOk);

            var defaults = AppConfig.CreateDefault();
            var gaming = defaults.Scenarios[1] with { AcMode = ThermalMode.Turbo, DcMode = ThermalMode.Performance };
            var config = defaults with
            {
                ActiveBaseScenarioId = defaults.Scenarios[0].Id,
                Global = defaults.Global with
                {
                    BatteryChargeLimit80 = true,
                    BlueLight = BlueLightLevel.High,
                },
                Scenarios = [defaults.Scenarios[0], gaming],
            };

            Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
            Assert.Empty(harness.BatteryWmi.ChargeLimitCalls);
            Assert.Empty(harness.Display.SetBlueLightCalls);

            // Logical updates while suspended update State without calling FanCurveEngine.
            int fanCallsBefore = harness.FanCurve.Calls.Count;
            Assert.True((await harness.Engine.SelectBaseScenarioAsync(gaming.Id)).IsOk);
            Assert.Equal(gaming.Id, harness.Engine.State.ActiveScenarioId);
            Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
            Assert.Equal(fanCallsBefore, harness.FanCurve.Calls.Count);

            Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(false)).IsOk);
            Assert.False(harness.Engine.State.IsOnAcPower);
            Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
            Assert.Equal(fanCallsBefore, harness.FanCurve.Calls.Count);

            // Resume applies deferred BatteryChargeLimit80, BlueLightLevel, and scenario hardware.
            harness.PowerWatcher.IsOnAcPower = false;
            Assert.True((await harness.Engine.HandleSystemResumedAsync()).IsOk);
            Assert.Equal([true], harness.BatteryWmi.ChargeLimitCalls);
            Assert.Equal([BlueLightLevel.High], harness.Display.SetBlueLightCalls);
            Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);
            Assert.Equal(60, harness.Display.CurrentRefreshRate);
        }
    }

    [Fact]
    public async Task EvaluateRunningProcesses_WhenSuspendFiresDuringSetCustomCurve_ReRestoresAutoFans()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var gaming = AppConfig.CreateDefault().Scenarios[1] with
        {
            FanMode = FanMode.Custom,
            CustomFanCurve = AppConfig.CreateDefaultFanCurve(),
            LinkedExecutables = ["game.exe"],
        };
        var config = AppConfig.CreateDefault() with
        {
            Scenarios = [gaming, AppConfig.CreateDefault().Scenarios[0]],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        int nvapiCallsBefore = harness.NvApi.SetClockOffsetCalls.Count;
        harness.FanCurve.OnSetCustomCurve = _curve => { _ = harness.Engine.HandleSystemSuspending(); };
        harness.Processes.RunningProcesses.Add("game.exe");

        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal(2, harness.FanCurve.OnSystemSuspendingCount);
        Assert.Equal("Suspend", harness.FanCurve.Calls[^1]);
        Assert.Equal(FanMode.Auto, harness.FanCurve.CurrentState.Mode);
        Assert.Equal(nvapiCallsBefore, harness.NvApi.SetClockOffsetCalls.Count);
    }

    [Fact]
    public async Task ApplyConfigAndResume_WhenSuspendFiresDuringBlueLight_RestoresGammaRamp()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var defaults = AppConfig.CreateDefault();
        var config = defaults with
        {
            Global = defaults.Global with { BlueLight = BlueLightLevel.High },
        };

        harness.Display.OnSetBlueLightLevel = _level => { _ = harness.Engine.HandleSystemSuspending(); };
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(2, harness.Display.RestoreGammaRampCount);

        // Resume also restores gamma ramp if suspend fires concurrently with SetBlueLightLevel.
        Assert.True((await harness.Engine.HandleSystemResumedAsync()).IsOk);
        Assert.Equal(4, harness.Display.RestoreGammaRampCount);
    }

    [Fact]
    public async Task EvaluateRunningProcesses_WhenSuspendFiresDuringModeLed_SuppressesOsdNotification()
    {
        using var harness = new EngineHarness(onAcPower: true);
        var defaults = AppConfig.CreateDefault();
        var gaming = defaults.Scenarios[1] with { LinkedExecutables = ["game.exe"] };
        var config = defaults with
        {
            Global = defaults.Global with { ShowModeOsd = true },
            Scenarios = [gaming, defaults.Scenarios[0]],
        };

        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        var notifications = new List<(ThermalMode, string)>();
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));
        harness.ModeLed.ApplyHandler = (_, _, _) =>
        {
            _ = harness.Engine.HandleSystemSuspending();
            return Task.FromResult(HardwareResult.Ok());
        };

        harness.Processes.RunningProcesses.Add("game.exe");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);

        Assert.Empty(notifications);
        Assert.Equal(1, harness.FanCurve.OnSystemSuspendingCount);
        Assert.Equal(FanMode.Auto, harness.FanCurve.CurrentState.Mode);
    }

    [Fact]
    public async Task SyncExternalThermalModeAsync_AppliesGpuOcAndOsdWithoutRewritingWmiModeOrModeLed()
    {
        using var harness = new EngineHarness(onAcPower: true);
        AppConfig config = AppConfig.CreateDefault();
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);

        harness.GamingWmi.SetThermalModeCalls.Clear();
        harness.ModeLed.AppliedModes.Clear();

        var stateEvents = new List<ActiveRuntimeState>();
        var notifications = new List<(ThermalMode Mode, string Scenario)>();
        harness.Engine.StateChanged += s => stateEvents.Add(s);
        harness.Engine.ModeNotificationRequested += (m, s) => notifications.Add((m, s));

        HardwareResult syncRes = await harness.Engine.SyncExternalThermalModeAsync(ThermalMode.Turbo);
        Assert.True(syncRes.IsOk);

        // Must NOT echo back SetThermalMode or re-flash ModeLED via ApplyForModeAsync.
        Assert.Empty(harness.GamingWmi.SetThermalModeCalls);
        Assert.Empty(harness.ModeLed.AppliedModes);

        // Must apply Turbo GPU OC (+100/+200), update runtime state, and emit OSD notification.
        Assert.Equal(GpuClockOffset.PredatorTurbo, harness.NvApi.CurrentOffset);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ManualModeOverride);
        Assert.Single(stateEvents);
        Assert.Equal([(ThermalMode.Turbo, "Daily Use")], notifications);

        // Idempotent repeat does not emit duplicate StateChanged/OSD.
        Assert.True((await harness.Engine.SyncExternalThermalModeAsync(ThermalMode.Turbo)).IsOk);
        Assert.Single(stateEvents);
    }

    private static AppConfig ModeKeyConfig(
        ModeKeyBehavior behavior,
        ThermalMode acMode = ThermalMode.Balanced,
        ThermalMode dcMode = ThermalMode.Balanced)
    {
        AppConfig config = AppConfig.CreateDefault();
        ScenarioProfile scenario = config.Scenarios[0] with { AcMode = acMode, DcMode = dcMode };
        return config with
        {
            ActiveBaseScenarioId = scenario.Id,
            Global = config.Global with { ModeKeyBehavior = behavior },
            Scenarios = [scenario],
        };
    }

    private static async Task<List<ThermalMode>> PressModeKeyAsync(EngineHarness harness, int presses)
    {
        var modes = new List<ThermalMode>();
        for (int i = 0; i < presses; i++)
        {
            Assert.True((await harness.Engine.HandleModeKeyPressAsync()).IsOk);
            modes.Add(harness.Engine.State.ActiveMode);
        }

        return modes;
    }

    [Theory]
    [InlineData(ThermalMode.Quiet, true, ThermalMode.Balanced)]
    [InlineData(ThermalMode.Balanced, true, ThermalMode.Performance)]
    [InlineData(ThermalMode.Performance, true, ThermalMode.Turbo)]
    [InlineData(ThermalMode.Turbo, true, ThermalMode.Quiet)]
    [InlineData(ThermalMode.Eco, true, ThermalMode.Quiet)]
    [InlineData(ThermalMode.Eco, false, ThermalMode.Quiet)]
    [InlineData(ThermalMode.Quiet, false, ThermalMode.Balanced)]
    [InlineData(ThermalMode.Balanced, false, ThermalMode.Performance)]
    [InlineData(ThermalMode.Performance, false, ThermalMode.Eco)]
    public void NextCycleMode_FollowsPredatorSenseOrderOnAc_AndLeavesOutTurboOnBattery(
        ThermalMode current, bool onAc, ThermalMode expected)
    {
        Assert.Equal(expected, ScenarioEngine.NextCycleMode(current, onAc));
    }

    [Fact]
    public async Task HandleModeKeyPress_CycleModes_StepsThroughTheAcCycleAsManualOverrides()
    {
        using var harness = new EngineHarness(onAcPower: true);
        AppConfig config = ModeKeyConfig(ModeKeyBehavior.CycleModes);
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        var notifications = new List<ThermalMode>();
        harness.Engine.ModeNotificationRequested += (mode, _) => notifications.Add(mode);

        List<ThermalMode> modes = await PressModeKeyAsync(harness, 5);

        // The order PredatorSense uses, seen on the laptop: Performance -> Turbo -> Quiet -> Balanced -> Performance.
        ThermalMode[] expected = [ThermalMode.Performance, ThermalMode.Turbo, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance];
        Assert.Equal(expected, modes);
        Assert.Equal(expected, harness.GamingWmi.SetThermalModeCalls.TakeLast(5));
        Assert.Equal(expected, harness.ModeLed.AppliedModes.TakeLast(5).Select(a => a.Mode));
        Assert.Equal(expected, notifications);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ManualModeOverride);
    }

    [Fact]
    public async Task HandleModeKeyPress_CycleModes_OnBatteryNeverSelectsTurbo()
    {
        using var harness = new EngineHarness(onAcPower: false);
        Assert.True((await harness.Engine.ApplyConfigAsync(ModeKeyConfig(ModeKeyBehavior.CycleModes))).IsOk);

        List<ThermalMode> modes = await PressModeKeyAsync(harness, 4);

        Assert.Equal([ThermalMode.Performance, ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced], modes);
        Assert.DoesNotContain(ThermalMode.Turbo, harness.GamingWmi.SetThermalModeCalls);
    }

    [Fact]
    public async Task HandleModeKeyPress_TurboToggle_SwitchesBetweenTurboAndTheModeBefore()
    {
        using var harness = new EngineHarness(onAcPower: true);
        Assert.True((await harness.Engine.ApplyConfigAsync(ModeKeyConfig(ModeKeyBehavior.TurboToggle))).IsOk);

        // As PredatorSense's Turbo On/Off did on the laptop: Balanced -> Turbo -> Balanced -> Turbo.
        Assert.Equal([ThermalMode.Turbo, ThermalMode.Balanced, ThermalMode.Turbo], await PressModeKeyAsync(harness, 3));

        // The mode picked in the popup before Turbo is the one the key returns to.
        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Quiet)).IsOk);
        Assert.Equal([ThermalMode.Turbo, ThermalMode.Quiet], await PressModeKeyAsync(harness, 2));

        // Also when Turbo itself came from the popup.
        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Eco)).IsOk);
        Assert.True((await harness.Engine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)).IsOk);
        Assert.Equal([ThermalMode.Eco], await PressModeKeyAsync(harness, 1));
    }

    [Fact]
    public async Task HandleModeKeyPress_TurboToggle_OnBatteryUsesPerformanceInsteadOfTurbo()
    {
        using var harness = new EngineHarness(onAcPower: false);
        Assert.True((await harness.Engine.ApplyConfigAsync(ModeKeyConfig(ModeKeyBehavior.TurboToggle, dcMode: ThermalMode.Quiet))).IsOk);

        Assert.Equal([ThermalMode.Performance, ThermalMode.Quiet, ThermalMode.Performance], await PressModeKeyAsync(harness, 3));
        Assert.DoesNotContain(ThermalMode.Turbo, harness.GamingWmi.SetThermalModeCalls);
    }

    [Fact]
    public async Task HandleModeKeyPress_TurboToggle_AfterUnpluggingInTurbo_FallsBackToTheScenarioMode()
    {
        using var harness = new EngineHarness(onAcPower: true);
        AppConfig config = ModeKeyConfig(ModeKeyBehavior.TurboToggle, acMode: ThermalMode.Turbo, dcMode: ThermalMode.Performance);
        Assert.True((await harness.Engine.ApplyConfigAsync(config)).IsOk);
        Assert.Equal(ThermalMode.Turbo, harness.Engine.State.ActiveMode);

        // Unplugged: the scenario's battery mode is Performance and the mode before it was Turbo, which isn't allowed now.
        harness.PowerWatcher.IsOnAcPower = false;
        Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(false)).IsOk);
        Assert.Equal(ThermalMode.Performance, harness.Engine.State.ActiveMode);

        Assert.Equal([ThermalMode.Balanced, ThermalMode.Performance], await PressModeKeyAsync(harness, 2));
        Assert.DoesNotContain(ThermalMode.Turbo, harness.GamingWmi.SetThermalModeCalls.Skip(1));
    }

    [Fact]
    public async Task HandleModeKeyPress_BeforeConfigIsApplied_ReportsUnavailableWithoutTouchingHardware()
    {
        using var harness = new EngineHarness(onAcPower: true);

        HardwareResult result = await harness.Engine.HandleModeKeyPressAsync();

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
        Assert.Empty(harness.GamingWmi.SetThermalModeCalls);
    }

    private static AppConfig AudioConfig(AudioPreset? dailyPreset, AudioPreset? gamingPreset)
    {
        AppConfig defaults = AppConfig.CreateDefault();
        return defaults with
        {
            ActiveBaseScenarioId = "daily-use",
            Scenarios =
            [
                defaults.Scenarios[0] with { AudioPreset = dailyPreset },
                defaults.Scenarios[1] with { AudioPreset = gamingPreset, LinkedExecutables = ["game.exe"] },
                defaults.Scenarios[2],
            ],
        };
    }

    [Fact]
    public async Task AudioPreset_IsSetWhenTheScenarioTurnsOn_AndNotAgainOnReapply()
    {
        using var harness = new EngineHarness(includeAudio: true);

        Assert.True((await harness.Engine.ApplyConfigAsync(AudioConfig(AudioPreset.Music, AudioPreset.Shooter))).IsOk);
        Assert.Equal([AudioPreset.Music], harness.Audio.SetCalls);

        // Unplugging re-applies the same scenario: a sound mode picked in the DTS app meanwhile is kept.
        harness.Audio.Current = AudioPreset.Movie;
        Assert.True((await harness.Engine.HandlePowerSourceChangedAsync(false)).IsOk);
        Assert.Equal([AudioPreset.Music], harness.Audio.SetCalls);

        // A linked game turns its scenario on, with its own sound mode.
        harness.Processes.RunningProcesses.Add("game");
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal([AudioPreset.Music, AudioPreset.Shooter], harness.Audio.SetCalls);

        // The game closes: back to the base scenario and its sound mode.
        harness.Processes.RunningProcesses.Clear();
        Assert.True((await harness.Engine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal([AudioPreset.Music, AudioPreset.Shooter, AudioPreset.Music], harness.Audio.SetCalls);
    }

    [Fact]
    public async Task AudioPreset_NullLeavesDtsAlone_AndAMatchingModeIsNotWrittenAgain()
    {
        using var harness = new EngineHarness(includeAudio: true);

        Assert.True((await harness.Engine.ApplyConfigAsync(AudioConfig(null, AudioPreset.CustomAudio))).IsOk);
        Assert.Equal(0, harness.Audio.GetCalls);
        Assert.Empty(harness.Audio.SetCalls);

        // DTS is already on Custom Audio, so switching to Gaming reads but doesn't write.
        Assert.True((await harness.Engine.SelectBaseScenarioAsync("gaming")).IsOk);
        Assert.Equal(1, harness.Audio.GetCalls);
        Assert.Empty(harness.Audio.SetCalls);
    }

    [Fact]
    public async Task AudioPreset_MissingDtsDoesNotFailTheScenario_ButARejectedModeIsReported()
    {
        using var harness = new EngineHarness(includeAudio: true);
        harness.Audio.NextSetResult = HardwareResult.Fail(HardwareStatus.Unavailable, "not installed");

        Assert.True((await harness.Engine.ApplyConfigAsync(AudioConfig(AudioPreset.Music, null))).IsOk);
        Assert.Equal("daily-use", harness.Engine.State.ActiveScenarioId);

        // A failed attempt is retried on the next apply, and a real rejection is reported.
        harness.Audio.NextSetResult = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "DTS stayed on Movie");
        HardwareResult result = await harness.Engine.HandlePowerSourceChangedAsync(false);
        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(2, harness.Audio.SetCalls.Count);
        Assert.Equal("daily-use", harness.Engine.State.ActiveScenarioId);
    }
}
