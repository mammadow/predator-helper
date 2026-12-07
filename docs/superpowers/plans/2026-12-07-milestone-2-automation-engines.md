# PredatorHelper Milestone 2 — Core Automation Engines Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build and unit-test all Core automation engines on top of Milestone 1's live-verified PHN16-71 hardware backends: live-probe refinements (`Killer Network Service` name fix, Win32 Raw Input hotkey listener, active misc register helpers), atomic `AppConfigStore`, `FanCurveEngine` with thermal and power-event fail-safes, `ModeLedDaemon`, `ScenarioEngine` with AC/DC and process-running orchestration, `WindowsKeyFilter`, `BatteryCalibrationController`, and `TaskSchedulerHelper`.

**Architecture:** All engines live in the UI-free `PredatorHelper.Core` library behind constructor-injected interfaces (`IAcerGamingWmi`, `IAcerBatteryWmi`, `IIt5570EcClient`, `INvApiController`, `IDisplayController`, `IPowerPlanWatcher`, `IProcessSnapshotProvider`, `IWindowsKeyFilter`, `ITaskSchedulerBackend`, and `TimeProvider`) so every state machine, fail-safe, and timing window is deterministically unit-tested without touching live hardware or OS settings.

**Tech Stack:** C# / .NET 10 (`net10.0-windows`), `System.Text.Json`, Win32 P/Invoke (`user32.dll`, `kernel32.dll`), Task Scheduler COM (`Schedule.Service`), `xUnit`. No new NuGet packages added to `PredatorHelper.Core`.

**Spec:** `docs/superpowers/specs/2026-12-07-predator-helper-design.md`

## Global Constraints

- Target hardware: Acer Predator Helios Neo 16 (`PHN16-71`), BIOS `V1.20`, Core i9-13900HX, RTX 4070 Laptop GPU + Intel UHD, 2560x1600 @ 60/165 Hz, ITE `IT5570E` EC (`0x5570`).
- Live Milestone 1 probe ground truth locked in:
  - `GetGamingMiscSetting(0x0A) == 0x73` (Eco, Quiet, Balanced, Performance, Turbo all supported); `0x0B` is active thermal profile.
  - Active PHN16-71 misc IDs are `0x01`, `0x02`, `0x06`, `0x07`, `0x08`, `0x09`, `0x0A`, `0x0B` (`0x0C..0x20` rejected by firmware).
  - Verified `GetGamingSysInfo` sensors (`0x00 == 0x2270000`): `0x01` CPU temp, `0x02` CPU RPM, `0x03` System temp, `0x06` GPU RPM, `0x0A` GPU temp; no BIOS CPU watts sensor.
  - Verified fan control: `FanIndex.Cpu = 1`, `FanIndex.Gpu = 4`; Auto/Max/Custom all read back cleanly.
  - Verified `BatteryControl`: `list = 0x03` (both 80% charge limit and calibration supported).
  - Verified NVAPI RTX 4070 OC: `+100 / +200 MHz` applies, reads back, and resets cleanly to `0 / 0`.
  - Verified EC SMBus-D keyboard streaming: `16.71 ms` avg (`18.74 ms` max), 0 errors.
  - Verified PredatorSense key: `AcerHardwareService.exe` uses Win32 Raw Input (`RegisterRawInputDevices`/`GetRawInputData`), not `AcerGenericEvent`/`APGeEvent`.
  - Verified Killer service name: `"Killer Network Service"` (with spaces).
- Keep NuGet dependencies in `PredatorHelper.Core` strictly to `System.Management` and `System.ServiceProcess.ServiceController`; keep monitoring user-mode (no `WinRing0`).
- Keep existing `predator_i2ec.c`, `acer_gkbd/`, `windows/`, and `README.md` untouched; keep all git commits local.
- Default config path: `%LocalAppData%\PredatorHelper\config.json`; backup path: `%LocalAppData%\PredatorHelper\service-backup.json`; driver backup path: `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys`.
- No live hardware mutations, OS hook installations, or Task Scheduler mutations run during `dotnet test`.

## Review Focus

1. **Fan curve fail-safe and deadband:** CPU `>= 95 C` or GPU `>= 86 C` forces `FanMode.Max`; suspend, exit, or `Dispose()` always restores BIOS `FanMode.Auto`; `2 C` hysteresis and `2%` deadband prevent WMI fan thrashing (pinned in Task 3).
2. **Corrupt or missing `config.json` recovery and atomic save:** Missing or malformed JSON never throws on startup (malformed file moves to `config.json.corrupt` and returns defaults with Daily Use, Gaming, Quiet); `Save()` writes atomically via `.tmp` + replace (pinned in Task 2).
3. **Scenario precedence, Turbo-on-battery guard, and manual override:** Priority-ordered running `.exe` matching holds across alt-tab, restores last manual base Scenario on exit, blocks Turbo on DC (falling back to DC mode and resetting NVAPI OC to `0 / 0`), and keeps Scenario lighting/refresh/WinLock intact on temporary thermal-mode overrides (pinned in Task 5).
4. **Mode-LED daemon settle delay and RGB flash yield:** Mode change waits `200 ms` settle window before issuing `0xCD` preset and raises `HardwareFlashTriggered(TimeSpan.FromMilliseconds(600))` so Plan 3's RGB engine re-paints cleanly after the hardware flash (pinned in Task 4).
5. **Low-level keyboard hook teardown and Task Scheduler COM errors:** `WindowsKeyFilter` always unhooks on unlock/dispose so the Windows key never sticks blocked, and `TaskSchedulerHelper` maps COM `0x80070005`/`0x80070002` cleanly to `HardwareStatus.AccessDenied`/`Unavailable` (pinned in Task 6 and Task 7).

## File Structure

```
PredatorHelper/
  src/
    PredatorHelper.Core/
      Config/
        AppConfig.cs
      Hardware/
        Wmi/
          AcerGamingMiscIds.cs
        System/
          IRawInputHotkeyListener.cs
          RawInputHotkeyListener.cs
          IPowerPlanWatcher.cs
          WindowsPowerPlanWatcher.cs
          IWindowsKeyFilter.cs
          WindowsKeyFilter.cs
          ITaskSchedulerBackend.cs
          ComTaskSchedulerBackend.cs
          TaskSchedulerHelper.cs
          AcerServiceManager.cs              # modify: "Killer Network Service"
      Services/
        AppConfigStore.cs
        FanCurveEvaluator.cs
        FanCurveEngine.cs
        ModeLedDaemon.cs
        IProcessSnapshotProvider.cs
        WindowsProcessSnapshotProvider.cs
        ScenarioEngine.cs
        BatteryCalibrationController.cs
    PredatorHelper.Probe/
      ProbeArgs.cs                           # modify: add diff-misc subcommand
      Program.cs                             # modify: log Raw Input in hotkeys + diff-misc
  tests/
    PredatorHelper.Tests/
      Hardware/
        System/
          AcerServiceManagerTests.cs         # modify: update Killer service name test
          RawInputHotkeyTests.cs
      Services/
        AppConfigStoreTests.cs
        FanCurveEngineTests.cs
        ModeLedDaemonTests.cs
        ScenarioEngineTests.cs
        WinKeyAndBatteryCalibrationTests.cs
        TaskSchedulerAndIntegrationTests.cs
      Probe/
        ProbeArgsTests.cs                    # modify: test diff-misc parsing
```

### Task 1: Live-probe hardware refinements (`AcerServiceManager`, `AcerGamingMiscIds`, `RawInputHotkeyListener`, and Probe CLI)

**Files:**
- Modify: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/AcerServiceManager.cs`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/AcerServiceManagerTests.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerGamingMiscIds.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IRawInputHotkeyListener.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/RawInputHotkeyListener.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Probe/ProbeArgs.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Probe/Program.cs`
- Create: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/RawInputHotkeyTests.cs`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/Probe/ProbeArgsTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `HardwareResult`, `AcerGamingWmi`, `AcerServiceManager`, `ProbeArgs`
- Produces:
  - `AcerServiceManager.OptionalThirdPartyServices` uses exact `"Killer Network Service"` (with spaces).
  - `static class AcerGamingMiscIds` with verified PHN16-71 active IDs (`Setting01 = 0x01`, `Setting02 = 0x02`, `Setting06 = 0x06`, `Setting07 = 0x07`, `GpuModeCurrent = 0x08`, `GpuModeSupported = 0x09`, `SupportedProfiles = 0x0A`, `PlatformProfile = 0x0B`) and `static readonly byte[] Phn1671ActiveMiscIds`.
  - `enum RawInputEventKind { Keyboard, Hid }`
  - `readonly record struct RawInputKeyEvent(RawInputEventKind Kind, ushort MakeCode, ushort Flags, ushort VKey, byte[]? RawHidBytes, DateTimeOffset Timestamp)`
  - `interface IRawInputHotkeyListener : IDisposable`: `HardwareResult Start()`, `event Action<RawInputKeyEvent>? InputReceived`
  - `static class RawInputParser` with `bool TryMatchPredatorKey(RawInputKeyEvent evt, ushort configuredMakeCode, ushort configuredFlags)` and `RawInputKeyEvent? ParseKeyboardRawInput(ushort makeCode, ushort flags, ushort vKey, DateTimeOffset timestamp)` (captures key-down make codes while ignoring key-up `RI_KEY_BREAK = 0x01`)
  - `class RawInputHotkeyListener : IRawInputHotkeyListener` (background STA/message-only `HWND_MESSAGE` thread registering `RIDEV_INPUTSINK` for Keyboard `UsagePage=0x01, Usage=0x06` + Consumer Control `UsagePage=0x0C, Usage=0x01` + Vendor HID `UsagePage=0xFF00` where present, cleaning up cleanly on `Dispose()`)
  - `ProbeCommand.DiffMisc` (`diff-misc [seconds=15]`): snapshots `GetGamingMiscSetting(0x00..0x20)` before and after a countdown so the user can flip one PredatorSense toggle and see the exact register + value change.

- [ ] **Step 1: Write the failing tests**

Update `AcerServiceManagerTests.cs` to assert `"Killer Network Service"` is in `OptionalThirdPartyServices` (and `"KillerNetworkService"` is not).
Create `RawInputHotkeyTests.cs`:
```csharp
[Fact]
public void ParseKeyboardRawInput_IgnoresKeyUpBreakFlag_AndPreservesMakeCode()
{
    var down = RawInputParser.ParseKeyboardRawInput(0x75, 0x02, 0x00, DateTimeOffset.UtcNow);
    Assert.NotNull(down);
    Assert.Equal((ushort)0x75, down!.Value.MakeCode);
    var up = RawInputParser.ParseKeyboardRawInput(0x75, 0x03, 0x00, DateTimeOffset.UtcNow);
    Assert.Null(up);
}

[Fact]
public void TryMatchPredatorKey_MatchesConfiguredMakeCodeAndE0Flag()
{
    var evt = new RawInputKeyEvent(RawInputEventKind.Keyboard, 0x75, 0x02, 0x00, null, DateTimeOffset.UtcNow);
    Assert.True(RawInputParser.TryMatchPredatorKey(evt, 0x75, 0x02));
    Assert.False(RawInputParser.TryMatchPredatorKey(evt, 0x75, 0x00));
}
```
Add `ProbeArgsTests.cs` test verifying `ProbeArgs.Parse(["diff-misc", "10"])` parses `ProbeCommand.DiffMisc` with `DurationSeconds == 10` (read-only, does not require `--yes`).

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter "AcerServiceManagerTests|RawInputHotkeyTests|ProbeArgsTests"`
Expected: FAIL.

- [ ] **Step 3: Implement the Task 1 changes**

Update `AcerServiceManager.cs`, create `AcerGamingMiscIds.cs`, `IRawInputHotkeyListener.cs`, `RawInputHotkeyListener.cs`, and wire `RawInputHotkeyListener` into `Program.cs` `RunHotkeys` plus add `RunDiffMisc` for `ProbeCommand.DiffMisc`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --verbosity normal`
Expected: PASS (0 warnings, 0 errors).

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper
git commit -m "feat: fix Killer service name, add Raw Input hotkey listener, and add diff-misc probe"
```

### Task 2: Configuration schema and atomic `AppConfigStore`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Config/AppConfig.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/AppConfigStore.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/AppConfigStoreTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `ThermalMode`, `FanMode`, `RgbColor`, `KeyboardZones`, `PulsarEffectConfig`, `ModeLedEffect`, `GpuClockOffset`, `BlueLightLevel`
- Produces:
  - `enum KeyboardLightingLayer { HardwareStatic, HardwarePulsar, SoftwareEffect }`
  - `sealed record FanCurvePoint(int TempC, int SpeedPercent)`
  - `sealed record FanCurveConfig(List<FanCurvePoint> CpuPoints, List<FanCurvePoint> GpuPoints, int HysteresisC = 2, int MinStepPercent = 2, int CpuEmergencyTempC = 95, int GpuEmergencyTempC = 86)`
  - `sealed record ModeLedRule(byte PresetCode, ModeLedEffect Effect = ModeLedEffect.Static, byte EffectSpeed = 0)`
  - `sealed record KeyboardLightingConfig(KeyboardLightingLayer ActiveLayer, KeyboardZones StaticZones, PulsarEffectConfig Pulsar, string SoftwareEffectId, byte SoftwareBrightness, int SoftwareFpsCap = 24, bool PauseSoftwareOnBattery = true)`
  - `sealed record ScenarioProfile(string Id, string Name, ThermalMode AcMode, ThermalMode DcMode, FanMode FanMode, int ManualCpuFanPercent, int ManualGpuFanPercent, FanCurveConfig? CustomFanCurve, GpuClockOffset? GpuOcOverride, KeyboardLightingConfig Lighting, int? RefreshRateOverrideHz, bool LockWindowsKey, List<string> LinkedExecutables)`
  - `sealed record GlobalHardwareConfig(bool BatteryChargeLimit80, bool UsbPowerOffCharging, bool BootAnimationSound, bool KeyboardTimeout30s, bool LcdOverdrive, BlueLightLevel BlueLight, bool Auto60HzOnBattery, bool ShowModeOsd, bool RestoreStockModeLedOnExit, ushort PredatorKeyMakeCode, ushort PredatorKeyFlags, Dictionary<ThermalMode, ModeLedRule> ModeLedRules)`
  - `sealed record AppConfig(int SchemaVersion, string ActiveBaseScenarioId, GlobalHardwareConfig Global, Dictionary<ThermalMode, GpuClockOffset> ModeGpuOcDefaults, List<ScenarioProfile> Scenarios)` with `static AppConfig CreateDefault()` (Daily Use, Gaming, Quiet scenarios; Turbo default `+100 / +200 MHz`, others `0 / 0`; default 6-point CPU/GPU fan curves)
  - `sealed record ConfigLoadResult(AppConfig Config, bool RecoveredFromCorruption, string? CorruptBackupPath)`
  - `class AppConfigStore`:
    - `static string DefaultConfigPath` -> `%LocalAppData%\PredatorHelper\config.json`
    - `ConfigLoadResult Load()`
    - `HardwareResult Save(AppConfig config)` (writes `.tmp` + atomic `File.Move(..., overwrite: true)`)

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/AppConfigStoreTests.cs`**

Include tests (pinning Review Focus #2):
- `Load_WhenFileMissing_ReturnsDefaultsWithThreeScenariosAndTurboOc`: verifies `SchemaVersion == 1`, `Daily Use`/`Gaming`/`Quiet`, `ModeGpuOcDefaults[ThermalMode.Turbo] == new GpuClockOffset(100, 200)`, and `RecoveredFromCorruption == false`.
- `SaveAndLoad_RoundTripsAllFieldsCleanly`: modifies scenario, fan curve, lighting, and Mode-LED rules, saves atomically, reloads into fresh `AppConfigStore`, asserts equality and no leftover `.tmp` files.
- `Load_WhenJsonCorrupt_BacksUpToCorruptFileAndReturnsDefaults` (Review Focus #2): writes `"{ invalid json"`, asserts `RecoveredFromCorruption == true`, `.corrupt` backup file exists with original corrupt bytes, and returned config is valid defaults.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AppConfigStoreTests`
Expected: FAIL.

- [ ] **Step 3: Implement `AppConfig.cs` and `AppConfigStore.cs`**

Use `System.Text.Json` with `JsonStringEnumConverter`, `WriteIndented = true`, and atomic temp-file replacement in `Save()`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AppConfigStoreTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Config PredatorHelper/src/PredatorHelper.Core/Services/AppConfigStore.cs PredatorHelper/tests/PredatorHelper.Tests/Services/AppConfigStoreTests.cs
git commit -m "feat: add AppConfig schema and atomic AppConfigStore with corruption recovery"
```

### Task 3: `FanCurveEvaluator` and `FanCurveEngine` (with thermal and lifecycle fail-safes)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/FanCurveEvaluator.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/FanCurveEngine.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/FanCurveEngineTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `IAcerGamingWmi`, `FanMode`, `FanChannel`, `FanIndex`, `ThermalSnapshot`; Task 2 `FanCurveConfig`, `FanCurvePoint`
- Produces:
  - `static class FanCurveEvaluator`:
    - `int EvaluateRawPercent(IReadOnlyList<FanCurvePoint> points, int tempC)` (sorts by `TempC`, clamps below min / above max, linear interpolation rounded to `0..100`)
    - `int ApplyHysteresisAndDeadband(IReadOnlyList<FanCurvePoint> points, int currentTempC, int? lastAppliedTempC, int? lastAppliedPercent, int hysteresisC, int minStepPercent)` (rising temps ramp immediately when step `>= minStepPercent`; falling temps only ramp down once temp drops by `>= hysteresisC` below `lastAppliedTempC` and step `>= minStepPercent`)
  - `sealed record FanControlState(FanMode Mode, int? AppliedCpuPercent, int? AppliedGpuPercent, bool EmergencyOverrideActive)`
  - `interface IFanCurveEngine : IDisposable`:
    - `FanControlState CurrentState { get; }`
    - `HardwareResult SetAuto()`
    - `HardwareResult SetMax()`
    - `HardwareResult SetManual(int cpuPercent, int gpuPercent)`
    - `HardwareResult SetCustomCurve(FanCurveConfig curve)`
    - `HardwareResult TickOnce()` (deterministic single evaluation step for both timer and unit tests)
    - `HardwareResult OnSystemSuspending()` (immediately forces BIOS `Auto` and pauses custom loop)
    - `HardwareResult OnSystemResumed()` (resumes prior mode safely)
    - `HardwareResult EmergencyRestoreAuto()`
  - `class FanCurveEngine : IFanCurveEngine` (uses `PeriodicTimer` or `ITimer` via `TimeProvider` when running background loop; `Dispose()` always calls `EmergencyRestoreAuto()`).

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/FanCurveEngineTests.cs`**

Include tests (pinning Review Focus #1):
- `EvaluateRawPercent_InterpolatesLinearlyAndClampsOutOfRange`: verifies midpoint interpolation and clamping at 0..100.
- `ApplyHysteresisAndDeadband_RampsUpImmediately_HoldsUntilHysteresisDropOnCooling`: verifies `1 C` cooling jitter does not lower fan speed and `1%` change does not trigger a WMI write.
- `TickOnce_ForcesMaxWhenCpuReaches95OrGpuReaches86_AndRecoversBelowHysteresis` (Review Focus #1): feeds `CpuTempC = 95`, asserts `SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max)` is invoked and `EmergencyOverrideActive == true`; feeds `GpuTempC = 86`, same assertion; when temps cool below `95 - hysteresis` / `86 - hysteresis`, returns to `Custom` curve.
- `OnSystemSuspending_AndDispose_AlwaysRestoreBiosAuto` (Review Focus #1): while in `Manual(40, 40)` or `CustomCurve`, calling `OnSystemSuspending()` or `Dispose()` invokes `SetFanBehavior(FanChannel.Both, FanMode.Auto, FanMode.Auto)`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter FanCurveEngineTests`
Expected: FAIL.

- [ ] **Step 3: Implement `FanCurveEvaluator.cs` and `FanCurveEngine.cs`**

Keep background timer opt-in via `StartBackgroundLoop()` (so unit tests drive `TickOnce()` deterministically with zero flakiness). Ensure `SetFanSpeed` uses `FanIndex.Cpu` (`1`) and `FanIndex.Gpu` (`4`).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter FanCurveEngineTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Services/FanCurveEvaluator.cs PredatorHelper/src/PredatorHelper.Core/Services/FanCurveEngine.cs PredatorHelper/tests/PredatorHelper.Tests/Services/FanCurveEngineTests.cs
git commit -m "feat: add FanCurveEvaluator and fail-safe FanCurveEngine"
```

### Task 4: `ModeLedDaemon` (EC mode watcher, settle delay, and flash-yield signaling)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/ModeLedDaemon.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/ModeLedDaemonTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `IIt5570EcClient`, `ModeLedController`, `ThermalMode`, `ModeLedEffect`; Task 2 `ModeLedRule`
- Produces:
  - `interface IModeLedDaemon : IDisposable`:
    - `static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(200);`
    - `static readonly TimeSpan DefaultRgbYieldDuration = TimeSpan.FromMilliseconds(600);`
    - `bool IsEnabled { get; }`
    - `event Action<TimeSpan>? HardwareFlashTriggered;`
    - `void UpdateRules(IReadOnlyDictionary<ThermalMode, ModeLedRule> rules, bool restoreStockOnExit)`
    - `Task<HardwareResult> ApplyForModeAsync(ThermalMode mode, bool waitSettleDelay, CancellationToken ct = default)`
    - `Task<HardwareResult> PollOnceAsync(CancellationToken ct = default)` (reads EC `0x0554`; if mode changed since last observation, waits settle delay, applies preset + effect, raises `HardwareFlashTriggered(DefaultRgbYieldDuration)`)
    - `HardwareResult RestoreStock()`
  - `class ModeLedDaemon : IModeLedDaemon` (accepts `TimeProvider` for deterministic testing; `Dispose()` restores stock color when `restoreStockOnExit == true` and EC is available; gracefully returns `HardwareStatus.Unavailable` without throwing when EC is unavailable).

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/ModeLedDaemonTests.cs`**

Include tests (pinning Review Focus #4):
- `PollOnceAsync_OnModeChange_WaitsSettleDelay_AppliesPresetAndEffect_AndSignals600msFlashYield` (Review Focus #4): changes EC `0x0554` from `Balanced` to `Turbo`, verifies `ApplyPreset(7)` + `ApplyEffect(ModeLedEffect.Breathing, 4)` run only after `200 ms` delay and `HardwareFlashTriggered` fires with `600 ms`.
- `PollOnceAsync_WhenModeUnchanged_DoesNotResendFlash`: consecutive polls with same EC `0x0554` send zero SMBus writes.
- `Dispose_WhenRestoreStockOnExitEnabled_CallsRestoreStock`: asserts stock mode preset is sent on `Dispose()`, and skipped when `restoreStockOnExit == false`.
- `ApplyForModeAsync_WhenEcUnavailable_ReturnsUnavailableWithoutThrowing`: asserts `HardwareStatus.Unavailable`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ModeLedDaemonTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ModeLedDaemon.cs`**

Use `Task.Delay(settleDelay, _timeProvider, ct)` so tests use a fake/zero-delay `TimeProvider` and never sleep real wall-clock time. Serialize SMBus calls with a `SemaphoreSlim(1, 1)` so overlapping mode switches cancel stale pending settle timers cleanly.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ModeLedDaemonTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Services/ModeLedDaemon.cs PredatorHelper/tests/PredatorHelper.Tests/Services/ModeLedDaemonTests.cs
git commit -m "feat: add ModeLedDaemon with settle delay and RGB flash-yield signaling"
```

### Task 5: `PowerPlanWatcher`, `ProcessSnapshotProvider`, and `ScenarioEngine`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IPowerPlanWatcher.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsPowerPlanWatcher.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/IProcessSnapshotProvider.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/WindowsProcessSnapshotProvider.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/ScenarioEngine.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/ScenarioEngineTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `IAcerGamingWmi`, `INvApiController`, `IDisplayController`, `ThermalMode`, `GpuClockOffset`; Task 2 `AppConfig`, `ScenarioProfile`; Task 3 `IFanCurveEngine`; Task 4 `IModeLedDaemon`; Task 6 `IWindowsKeyFilter` (define minimal `IWindowsKeyFilter` interface in Task 5 and implement `WindowsKeyFilter.cs` in Task 6)
- Produces:
  - `interface IPowerPlanWatcher : IDisposable`: `bool IsOnAcPower { get; }`, `event Action<bool>? PowerSourceChanged`, `event Action? SystemSuspending`, `event Action? SystemResumed`
  - `interface IProcessSnapshotProvider`: `IReadOnlySet<string> GetRunningProcessNames()` (case-insensitive executable names, e.g., `"cyberpunk2077.exe"` or `"cyberpunk2077"`, normalized without `.exe` suffix)
  - `interface IWindowsKeyFilter : IDisposable`: `bool IsLocked { get; }`, `HardwareResult SetLocked(bool locked)`
  - `sealed record ActiveRuntimeState(string ActiveScenarioId, bool IsAutoMatchedScenario, ThermalMode ActiveMode, ThermalMode? ManualModeOverride, bool IsOnAcPower, GpuClockOffset AppliedGpuOc)`
  - `class ScenarioEngine : IDisposable`:
    - `ActiveRuntimeState State { get; }`
    - `event Action<ActiveRuntimeState>? StateChanged`
    - `event Action<ThermalMode, string>? ModeNotificationRequested` (for Plan 4 OSD toast)
    - `Task<HardwareResult> ApplyConfigAsync(AppConfig config, CancellationToken ct = default)`
    - `Task<HardwareResult> SelectBaseScenarioAsync(string scenarioId, CancellationToken ct = default)`
    - `Task<HardwareResult> EvaluateRunningProcessesAsync(CancellationToken ct = default)`
    - `Task<HardwareResult> ApplyManualThermalModeOverrideAsync(ThermalMode mode, CancellationToken ct = default)`
    - `Task<HardwareResult> ClearManualModeOverrideAsync(CancellationToken ct = default)`
    - `Task<HardwareResult> HandlePowerSourceChangedAsync(bool onAcPower, CancellationToken ct = default)`
    - `HardwareResult HandleSystemSuspending()` / `Task<HardwareResult> HandleSystemResumedAsync(CancellationToken ct = default)`

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/ScenarioEngineTests.cs`**

Include tests (pinning Review Focus #3):
- `EvaluateRunningProcesses_PriorityOrderedMatchWins_AndRestoresBaseScenarioOnExit` (Review Focus #3): configures Scenario A (priority 0, `game.exe`) and Scenario B (priority 1, `browser.exe`); when both run, Scenario A wins and applies its AC mode, fans, GPU OC, refresh rate, and WinLock; when `game.exe` exits, switches to Scenario B; when all exit, restores last manually chosen base Scenario.
- `HandlePowerSourceChanged_ToBattery_BlocksTurbo_ResetsGpuOc_AndAppliesAuto60Hz` (Review Focus #3): while on AC Turbo (`+100/+200 MHz`, `165 Hz`), switching to DC applies Scenario's DC mode (never Turbo), resets NVAPI offsets to `0 / 0`, and switches display to `60 Hz` when `Auto60HzOnBattery == true`.
- `ApplyManualThermalModeOverride_RejectsTurboOnBattery_AndPreservesScenarioWinLockAndRefresh` (Review Focus #3): on battery, `ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)` returns `HardwareStatus.RejectedByFirmware` (or `InvalidArgument`); on AC, overriding `Balanced -> Performance` changes thermal mode + GPU OC + triggers ModeLedDaemon while keeping Scenario's `LockWindowsKey` and `RefreshRateOverrideHz` intact.
- `HandleSystemSuspending_DelegatesToFanCurveEngineAutoRestore`: verifies `FanCurveEngine.OnSystemSuspending()` is called.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ScenarioEngineTests`
Expected: FAIL.

- [ ] **Step 3: Implement `IPowerPlanWatcher.cs`, `WindowsPowerPlanWatcher.cs`, `IProcessSnapshotProvider.cs`, `WindowsProcessSnapshotProvider.cs`, `IWindowsKeyFilter.cs`, and `ScenarioEngine.cs`**

Normalize `.exe` names case-insensitively (`Path.GetFileNameWithoutExtension`). In `ScenarioEngine`, apply GPU OC from `scenario.GpuOcOverride ?? config.ModeGpuOcDefaults[effectiveMode]`, clamped to `GpuClockOffset.Stock` whenever on battery (`!IsOnAcPower`).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ScenarioEngineTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/IPowerPlanWatcher.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsPowerPlanWatcher.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/IWindowsKeyFilter.cs PredatorHelper/src/PredatorHelper.Core/Services/IProcessSnapshotProvider.cs PredatorHelper/src/PredatorHelper.Core/Services/WindowsProcessSnapshotProvider.cs PredatorHelper/src/PredatorHelper.Core/Services/ScenarioEngine.cs PredatorHelper/tests/PredatorHelper.Tests/Services/ScenarioEngineTests.cs
git commit -m "feat: add PowerPlanWatcher, ProcessSnapshotProvider, and ScenarioEngine orchestrator"
```

### Task 6: `WindowsKeyFilter` (`WH_KEYBOARD_LL`) and `BatteryCalibrationController`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsKeyFilter.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/BatteryCalibrationController.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/WinKeyAndBatteryCalibrationTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `IAcerBatteryWmi`, `BatteryHealthState`, `BatterySmartMonitor`; Task 5 `IWindowsKeyFilter`
- Produces:
  - `interface IKeyboardHookNative`: abstracts `SetWindowsHookEx(WH_KEYBOARD_LL)` and `UnhookWindowsHookEx` for deterministic hook lifecycle tests.
  - `class WindowsKeyFilter : IWindowsKeyFilter`:
    - `static bool ShouldBlockVirtualKey(int vkCode, bool isLocked)` -> true only when `isLocked` and `vkCode is 0x5B (VK_LWIN) or 0x5C (VK_RWIN) or 0x5D (VK_APPS)`.
    - `SetLocked(true)` installs hook lazily; `SetLocked(false)` and `Dispose()` unconditionally call `UnhookWindowsHookEx`.
  - `enum BatteryCalibrationPhase { Idle, ActiveInFirmware, Completed, Cancelled, Failed }`
  - `sealed record BatteryCalibrationStatus(BatteryCalibrationPhase Phase, bool PreviousChargeLimit80, int? BatteryPercent, bool? OnAcPower, string? Message)`
  - `class BatteryCalibrationController`:
    - `BatteryCalibrationStatus CurrentStatus { get; }`
    - `HardwareResult StartCalibration()` (records prior 80% charge limit state, verifies AC power if readable, calls `IAcerBatteryWmi.SetCalibrationMode(true)`)
    - `HardwareResult<BatteryCalibrationStatus> PollStatus()` (polls `IAcerBatteryWmi.GetBatteryHealthStatus()`; when `CalibrationActive` transitions `true -> false`, marks `Completed` and restores 80% charge limit if it was previously enabled and firmware cleared it)
    - `HardwareResult CancelCalibration()` (calls `SetCalibrationMode(false)` and restores prior 80% charge limit)

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/WinKeyAndBatteryCalibrationTests.cs`**

Include tests (pinning Review Focus #5 part 1):
- `ShouldBlockVirtualKey_BlocksOnlyWinAndMenuKeysWhenLocked`: verifies `0x5B`, `0x5C`, `0x5D` blocked when locked, allowed when unlocked, and `VK_A (0x41)` / `VK_ESCAPE (0x1B)` always allowed.
- `WindowsKeyFilter_UnlockAndDispose_AlwaysUnhook` (Review Focus #5): uses fake `IKeyboardHookNative`; locks -> asserts `SetHookCount == 1`; unlocks -> asserts `UnhookCount == 1`; locks again + `Dispose()` -> asserts `UnhookCount == 2` and `IsLocked == false`.
- `BatteryCalibrationController_StartsPollsCompletes_AndRestoresPrior80Limit`: starts calibration while 80% cap was enabled -> `PollStatus()` observes `CalibrationActive == true` -> next poll observes `CalibrationActive == false, ChargeLimitEnabled == false` -> asserts `SetChargeLimit(true)` is called to restore the user's 80% cap!
- `BatteryCalibrationController_Cancel_DisablesCalibrationAndRestoresPrior80Limit`: verifies `SetCalibrationMode(false)` + `SetChargeLimit(true)`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter WinKeyAndBatteryCalibrationTests`
Expected: FAIL.

- [ ] **Step 3: Implement `WindowsKeyFilter.cs` and `BatteryCalibrationController.cs`**

Keep a pinned delegate field on `WindowsKeyFilter` so GC never collects the native `HOOKPROC` callback while installed.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter WinKeyAndBatteryCalibrationTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsKeyFilter.cs PredatorHelper/src/PredatorHelper.Core/Services/BatteryCalibrationController.cs PredatorHelper/tests/PredatorHelper.Tests/Services/WinKeyAndBatteryCalibrationTests.cs
git commit -m "feat: add WindowsKeyFilter and BatteryCalibrationController"
```

### Task 7: `TaskSchedulerHelper` (`ONLOGON` elevated task) and headless engine integration tests

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/ITaskSchedulerBackend.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/ComTaskSchedulerBackend.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/TaskSchedulerHelper.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/TaskSchedulerAndIntegrationTests.cs`

**Interfaces:**
- Consumes: Milestone 1 `HardwareResult`; Tasks 2–6 (`AppConfigStore`, `FanCurveEngine`, `ModeLedDaemon`, `ScenarioEngine`, `WindowsKeyFilter`, `BatteryCalibrationController`)
- Produces:
  - `sealed record LogonTaskDefinition(string TaskPath, string ExecutablePath, string Arguments, bool RunHighestLevel)`
  - `interface ITaskSchedulerBackend`:
    - `HardwareResult<bool> TaskExists(string taskPath)`
    - `HardwareResult RegisterLogonTask(LogonTaskDefinition definition)`
    - `HardwareResult DeleteTask(string taskPath)`
  - `class ComTaskSchedulerBackend : ITaskSchedulerBackend` (uses `Type.GetTypeFromProgID("Schedule.Service")`, releases COM objects with per-object `try/catch` `Marshal.FinalReleaseComObject`, maps `0x80070005` -> `AccessDenied` and `0x80070002`/`0x80070003` -> `Unavailable`, sets `Principal.RunLevel = 1 (TASK_RUNLEVEL_HIGHEST)`, `Trigger.Type = 9 (TASK_TRIGGER_LOGON)`, `DisallowStartIfOnBatteries = false`, `StopIfGoingOnBatteries = false`, `ExecutionTimeLimit = "PT0S"`)
  - `class TaskSchedulerHelper`:
    - `public const string DefaultTaskPath = @"\PredatorHelper\PredatorHelperAutoStart";`
    - `HardwareResult<bool> IsAutoStartEnabled()`
    - `HardwareResult EnableAutoStart(string executablePath, string arguments = "--minimized")` (validates executable path non-empty/exists before calling backend)
    - `HardwareResult DisableAutoStart()` (treats missing task `Unavailable` as idempotent `Ok`)

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Services/TaskSchedulerAndIntegrationTests.cs`**

Include tests (pinning Review Focus #5 part 2 + headless Milestone 2 integration):
- `TaskSchedulerHelper_EnableAndDisable_RegistersHighestLogonTask_AndPropagatesAccessDenied` (Review Focus #5): asserts `RunHighestLevel == true`, `TaskPath == DefaultTaskPath`, idempotent `DisableAutoStart()` when missing, and `AccessDenied` propagation when backend hits `0x80070005`.
- `HeadlessIntegration_GameLaunchSwitchesToGamingScenario_BatteryUnplugDropsTurboAndOc_SuspendRestoresAutoFans`: wires real `AppConfigStore` (temp dir), `FanCurveEngine`, `ModeLedDaemon`, `WindowsKeyFilter` (fake native hook), and `ScenarioEngine` with fake hardware transports; simulates game launch -> Gaming scenario (Turbo + `+100/+200 OC` + custom fan curve + WinLock + Mode-LED preset + `600 ms` flash yield) -> battery unplug -> drops Turbo to DC mode + resets OC `0/0` + switches to `60 Hz` -> system suspend -> restores BIOS `Auto` fans!

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter TaskSchedulerAndIntegrationTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ITaskSchedulerBackend.cs`, `ComTaskSchedulerBackend.cs`, and `TaskSchedulerHelper.cs`**

Ensure `ComTaskSchedulerBackend` releases each COM object (`action`, `actions`, `trigger`, `triggers`, `principal`, `settings`, `taskDef`, `folder`, `rootFolder`, `service`) inside individual `try/catch` blocks so one release failure never skips releasing the rest.

- [ ] **Step 4: Run full solution build and test suite**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --verbosity normal`
Expected: Build succeeds with 0 warnings, 0 errors, and all Milestone 1 + Milestone 2 tests PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/ITaskSchedulerBackend.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/ComTaskSchedulerBackend.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/TaskSchedulerHelper.cs PredatorHelper/tests/PredatorHelper.Tests/Services/TaskSchedulerAndIntegrationTests.cs
git commit -m "feat: add TaskSchedulerHelper and headless Milestone 2 engine integration tests"
```
