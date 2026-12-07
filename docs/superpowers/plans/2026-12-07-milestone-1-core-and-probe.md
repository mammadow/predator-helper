# PredatorHelper Milestone 1 — Core Hardware Backends and Live Probe Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build and unit-test the UI-free `PredatorHelper.Core` hardware backends (WMI, EC SMBus-D, NVAPI, Display, Battery/SMART, user-mode CPU telemetry, and Acer Service Manager) plus the elevated `PredatorHelper.Probe` CLI to verify all PHN16-71 BIOS V1.20 hardware controls live before building automation engines or the WPF tray UI.

**Architecture:** Clean layered .NET 10 solution placed at `PredatorHelper/` inside this repository. Every hardware backend sits behind a testable interface returning typed `HardwareResult<T>` values, keeping WMI bit-packing, EC register whitelisting, NVAPI safety bounds, and Acer service backup/restore 100% unit-testable without touching live hardware. `PredatorHelper.Probe` wires the real Windows backends into read-only default diagnostics and explicit `--yes` opt-in hardware checks.

**Tech Stack:** C# / .NET 10 (`net10.0-windows`), `System.Management`, `System.ServiceProcess.ServiceController`, Win32/NVAPI P/Invoke (`nvapi64.dll`, `user32.dll`, `gdi32.dll`, `kernel32.dll`), `xUnit`.

**Spec:** `docs/superpowers/specs/2026-12-07-predator-helper-design.md`

**Scope Note:** Per `writing-plans` scope rules, PredatorHelper is split into four independently working plans:
1. **Plan 1 (this document):** Milestone 1 — `PredatorHelper.Core` hardware backends + `PredatorHelper.Probe` live PHN16-71 verification.
2. **Plan 2 (after Milestone 1 probe results):** Automation engines (`AppConfigStore`, `FanCurveEngine`, `ScenarioEngine`, `ModeLedController` daemon, `WindowsKeyFilter`, `BatterySmartMonitor` calibration flow, `TaskSchedulerHelper`).
3. **Plan 3:** Rich 4-zone software RGB animation engine (`RgbAnimationEngine`, `IRgbEffect` plugins: waves, keyframes, WASAPI audio visualizer, typing reactive, temp/battery reactive, DXGI screen ambilight).
4. **Plan 4:** Compact WPF .NET 10 tray app (`PredatorHelper.App`), on-demand secondary windows, Mode OSD toast, and end-to-end Acer bloatware migration + RAM/CPU profiling.

## Global Constraints

- Target hardware: Acer Predator Helios Neo 16 (`PHN16-71`), BIOS `V1.20`, Core i9-13900HX, RTX 4070 Laptop GPU + Intel UHD, 2560x1600 @ 60/165 Hz, ITE `IT5570E` EC (`0x5570`).
- Runtime already installed: `.NET 10.0.302 SDK` and `Microsoft.WindowsDesktop.App 10.0.15`; keep NuGet dependencies minimal (`System.Management`, `System.ServiceProcess.ServiceController`, `xUnit` in tests only).
- Solution root: `c:\projects\predatormodebutton\PredatorHelper\`; existing `predator_i2ec.c`, `acer_gkbd/`, `windows/`, and `README.md` must stay untouched.
- License: GPL-2.0 (matching repository license).
- EC safety invariants: validate IT5570E chip ID (`0x2000 == 0x55`, `0x2001 == 0x70`) before any write, guard every `0x2E/0x2F` I2EC access with `Global\Access_ISABUS.HTP.Method`, and strictly whitelist EC writes to SMBus-D host registers `0x1C35-0x1C3C`.
- Strictly user-mode CPU monitoring: no `WinRing0` or extra kernel MSR drivers.
- No live Acer service modifications or hardware write calls run during `dotnet test` or default `PredatorHelper.Probe readonly`.

## Review Focus

1. **Out-of-range EC write or wrong chip ID (`!= 0x5570`):** Any EC write outside `0x1C35-0x1C3C` or operation on a mismatched chip ID must throw before issuing any port I/O (pinned in Task 4).
2. **Wedged SMBus-D bus or collision with EC's 1 Hz `0x4D` temp poll:** On `HOSTA` error bits (`0x1C`) or timeout, `It5570EcClient` must issue `HOCTL_KILL` (`0x02`), clear `HOSTA` (`0xFE`), increment its consecutive-error backoff counter, and return failure instead of hanging (pinned in Task 4 and Task 5).
3. **Non-zero BIOS WMI status byte or missing elevation:** `AcerGamingWmi` and `AcerBatteryWmi` must map `UnauthorizedAccessException`/COM access-denied to `HardwareStatus.AccessDenied` and non-zero firmware status bytes (such as Turbo rejected on battery) to `HardwareStatus.RejectedByFirmware` rather than throwing uncaught exceptions or claiming success (pinned in Task 2 and Task 3).
4. **NVAPI missing or unsafe GPU clock offset:** `NvApiController` must reject offsets outside `[-200..+250 MHz]` core or `[-500..+500 MHz]` VRAM, return `HardwareStatus.Unavailable` when `nvapi64.dll` or private P-state resolution fails, and expose a `ResetClockOffsets()` path (pinned in Task 6).
5. **Idempotent Acer service disable and third-party isolation:** Running `DisableAcerBloatware` twice must never overwrite an existing `service-backup.json` with `Disabled` values, and must never modify Purified Voice/View, DTS:X Ultra, or Intel Killer services (pinned in Task 7).

---

## File Structure

```
PredatorHelper/
  PredatorHelper.sln
  src/
    PredatorHelper.Core/
      PredatorHelper.Core.csproj
      Hardware/
        HardwareResult.cs
        ThermalMode.cs
        FanModels.cs
        LightingModels.cs
        Wmi/
          IWmiTransport.cs
          SystemManagementWmiTransport.cs
          AcerGamingPayload.cs
          AcerGamingWmi.cs
          AcerBatteryWmi.cs
          AcerHotkeyWatcher.cs
        Ec/
          IPortIo.cs
          InpoutPortIo.cs
          It5570EcClient.cs
          ModeLedController.cs
          FastKeyboardRgbDriver.cs
        Gpu/
          NvApiController.cs
        System/
          DisplayController.cs
          BatterySmartMonitor.cs
          CpuTelemetryReader.cs
          IServiceControlBackend.cs
          WindowsServiceControlBackend.cs
          AcerServiceManager.cs
    PredatorHelper.Probe/
      PredatorHelper.Probe.csproj
      ProbeArgs.cs
      Program.cs
  tests/
    PredatorHelper.Tests/
      PredatorHelper.Tests.csproj
      Hardware/
        DomainModelsTests.cs
        Wmi/
          AcerGamingWmiTests.cs
          AcerBatteryAndHotkeyTests.cs
        Ec/
          It5570EcClientTests.cs
          EcLightingControllersTests.cs
        GpuAndSystemTests.cs
        System/
          AcerServiceManagerTests.cs
      Probe/
        ProbeArgsTests.cs
```

---

### Task 1: Solution scaffold and core hardware domain models

**Files:**
- Create: `PredatorHelper/PredatorHelper.sln`
- Create: `PredatorHelper/src/PredatorHelper.Core/PredatorHelper.Core.csproj`
- Create: `PredatorHelper/src/PredatorHelper.Probe/PredatorHelper.Probe.csproj`
- Create: `PredatorHelper/tests/PredatorHelper.Tests/PredatorHelper.Tests.csproj`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/HardwareResult.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/ThermalMode.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/FanModels.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/LightingModels.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/DomainModelsTests.cs`

**Interfaces:**
- Consumes: none
- Produces:
  - `enum HardwareStatus { Ok, AccessDenied, Unavailable, RejectedByFirmware, BusError, InvalidArgument, TransportError }`
  - `readonly record struct HardwareResult(HardwareStatus Status, string? Message = null, uint FirmwareCode = 0)` with `bool IsOk` and factories `Ok()`, `Fail(...)`
  - `readonly record struct HardwareResult<T>(HardwareStatus Status, T? Value, string? Message = null, uint FirmwareCode = 0)` with `bool IsOk` and factories `Ok(T value)`, `Fail(...)`
  - `enum ThermalMode { Eco, Quiet, Balanced, Performance, Turbo }`
  - `static class ThermalModeMap` with `ToWmiValue(ThermalMode) -> byte`, `FromWmiValue(byte) -> ThermalMode?`, `FromEcByte(byte) -> ThermalMode?`, `ToStockLedCode(ThermalMode) -> byte`
  - `enum FanMode : byte { Auto = 1, Max = 2, Custom = 3 }`
  - `[Flags] enum FanChannel : ushort { Cpu = 0x1, Gpu = 0x8, Both = 0x9 }`
  - `readonly record struct FanBehaviorState(FanMode CpuMode, FanMode GpuMode)`
  - `readonly record struct ThermalSnapshot(int? CpuTempC, int? GpuTempC, int? SystemTempC, int? CpuFanRpm, int? GpuFanRpm)`
  - `readonly record struct RgbColor(byte R, byte G, byte B)` with `static bool TryParseHex(string hex, out RgbColor color)`
  - `readonly record struct KeyboardZones(RgbColor Zone1, RgbColor Zone2, RgbColor Zone3, RgbColor Zone4, byte Brightness)`
  - `enum PulsarEffect : byte { Static = 0, Breathing = 1, Neon = 2, Wave = 3, Shifting = 4, Zoom = 5 }`
  - `readonly record struct PulsarEffectConfig(PulsarEffect Effect, byte Speed, byte Brightness, byte Direction, RgbColor Color)`
  - `enum ModeLedEffect : byte { Static = 0xA0, Breathing = 0xA1, Cycle = 0xA2 }`
  - `static class ModeLedPalette` with `IReadOnlyDictionary<string, byte> NamedPresets` (all 21 named entries from `predator_i2ec.c`), `TryParse(string token, out byte code)` (accepts names case-insensitively or 0-127 integers), `GetName(byte code)`

- [ ] **Step 1: Scaffold the .NET 10 solution and projects**

Create `PredatorHelper/PredatorHelper.sln` and the three `net10.0-windows` projects (`PredatorHelper.Core` with `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` and package refs `System.Management` and `System.ServiceProcess.ServiceController`; `PredatorHelper.Probe` console exe referencing Core; `PredatorHelper.Tests` xUnit project referencing Core and Probe). Add `PredatorHelper/**/bin/` and `PredatorHelper/**/obj/` to `.gitignore` if not already covered.

- [ ] **Step 2: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/DomainModelsTests.cs`**

```csharp
[Theory]
[InlineData(ThermalMode.Eco, 0x06, 0x04, 1)]
[InlineData(ThermalMode.Quiet, 0x00, 0x01, 2)]
[InlineData(ThermalMode.Balanced, 0x01, 0x00, 3)]
[InlineData(ThermalMode.Performance, 0x04, 0x02, 4)]
[InlineData(ThermalMode.Turbo, 0x05, 0x03, 5)]
public void ThermalModeMap_MatchesVerifiedPhn1671Tables(ThermalMode mode, byte wmi, byte ec, byte led)
{
    Assert.Equal(wmi, ThermalModeMap.ToWmiValue(mode));
    Assert.Equal(mode, ThermalModeMap.FromWmiValue(wmi));
    Assert.Equal(mode, ThermalModeMap.FromEcByte(ec));
    Assert.Equal(led, ThermalModeMap.ToStockLedCode(mode));
}

[Fact]
public void ModeLedPalette_ParsesNamedAndNumericAndRejectsOutOfRange()
{
    Assert.True(ModeLedPalette.TryParse("red", out var red));
    Assert.Equal(7, red);
    Assert.True(ModeLedPalette.TryParse("light-blue", out var lb));
    Assert.Equal(123, lb);
    Assert.True(ModeLedPalette.TryParse("42", out var num));
    Assert.Equal(42, num);
    Assert.False(ModeLedPalette.TryParse("128", out _));
    Assert.False(ModeLedPalette.TryParse("not-a-color", out _));
}

[Fact]
public void RgbColor_TryParseHex_HandlesOptionalHash()
{
    Assert.True(RgbColor.TryParseHex("#00AEC7", out var c));
    Assert.Equal(new RgbColor(0x00, 0xAE, 0xC7), c);
    Assert.False(RgbColor.TryParseHex("ZZZZZZ", out _));
}
```

- [ ] **Step 3: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter DomainModelsTests`
Expected: FAIL (compile error because model types do not exist yet).

- [ ] **Step 4: Implement `HardwareResult.cs`, `ThermalMode.cs`, `FanModels.cs`, and `LightingModels.cs`**

Implement the exact types and mappings above in `PredatorHelper/src/PredatorHelper.Core/Hardware/`. Ensure `ModeLedPalette.NamedPresets` includes all 21 named entries from `predator_i2ec.c` (`off=0, green=1, white=2, cyan=3, purple=4, pink=5, orange=6, red=7, dim-cyan=8, dim-white=9, dim-orange=27, yellow=37, salmon=39, dim-blue=43, lemon=46, dim-purple=50, rose=80, magenta=81, light-orange=83, blue=86, light-blue=123`).

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter DomainModelsTests`
Expected: PASS (all tests green).

- [ ] **Step 6: Commit**

```powershell
git add .gitignore PredatorHelper
git commit -m "feat: scaffold PredatorHelper solution and core hardware domain models"
```

---

### Task 2: BIOS WMI transport and `AcerGamingWmi`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/IWmiTransport.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/SystemManagementWmiTransport.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerGamingPayload.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerGamingWmi.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerGamingWmiTests.cs`

**Interfaces:**
- Consumes: Task 1 types (`HardwareResult`, `ThermalMode`, `ThermalModeMap`, `FanMode`, `FanChannel`, `FanBehaviorState`, `ThermalSnapshot`, `RgbColor`, `KeyboardZones`, `PulsarEffectConfig`)
- Produces:
  - `sealed record WmiMethodOutput(IReadOnlyDictionary<string, object?> Properties)`
  - `interface IWmiTransport`:
    - `HardwareResult<WmiMethodOutput> InvokeInstanceMethod(string className, string methodName, IReadOnlyDictionary<string, object> inputs)`
    - `HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail)`
  - `static class AcerGamingPayload`:
    - `ulong PackMiscSet(byte settingId, byte value)` -> `(ulong)settingId | ((ulong)value << 8)`
    - `(byte Status, byte Value) UnpackMiscGet(ulong raw)` -> `((byte)(raw & 0xFF), (byte)((raw >> 8) & 0xFF))`
    - `ulong PackFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)` -> `(ulong)(ushort)mask | ((ulong)(byte)cpuMode << 16) | ((ulong)(byte)gpuMode << 22)`
    - `(byte Status, FanBehaviorState State) UnpackFanBehavior(ulong raw)` -> status `raw & 0xFF`, CPU mode `(FanMode)((raw >> 8) & 0x3)`, GPU mode `(FanMode)((raw >> 14) & 0x3)`
    - `ulong PackFanSpeed(byte fanIndex, byte percent)` -> `(ulong)fanIndex | ((ulong)Math.Clamp(percent, (byte)0, (byte)100) << 8)`
    - `uint PackSysInfoCommand(ushort command, byte index = 0)` -> `(uint)command | ((uint)index << 8)` (for `0x0001` sensor read: `0x0001 | (sensorId << 8)`)
    - `(byte Status, ushort Value) UnpackSysInfoReading(ulong raw)` -> `((byte)(raw & 0xFF), (ushort)((raw >> 8) & 0xFFFF))`
    - `ulong PackRgbZone(byte zoneMask, RgbColor c)` -> `(ulong)zoneMask | ((ulong)c.R << 8) | ((ulong)c.G << 16) | ((ulong)c.B << 24)`
    - `byte[] PackPulsarEffect(PulsarEffectConfig cfg)` -> 16-byte array `[effect, speed, brightness, 0, direction, R, G, B, 0, 1, 0, 0, 0, 0, 0, 0]` (matches `windows/PredatorLights.ps1`)
  - `interface IAcerGamingWmi` & `class AcerGamingWmi`:
    - `HardwareResult<ThermalMode> GetThermalMode()`
    - `HardwareResult SetThermalMode(ThermalMode mode)`
    - `HardwareResult<ulong> GetSupportedProfilesRaw()`
    - `HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both)`
    - `HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)`
    - `HardwareResult SetFanSpeed(byte fanIndex, byte percent)`
    - `HardwareResult<ulong> GetSupportedSensorsMask()`
    - `HardwareResult<ushort> ReadSensorRaw(byte sensorId)`
    - `HardwareResult<ThermalSnapshot> ReadThermalSnapshot()` (queries verified Linux `acer-wmi` IDs: CPU temp `0x01`, CPU RPM `0x02`, Sys temp `0x03`, GPU RPM `0x06`, GPU temp `0x0A`)
    - `HardwareResult SetKeyboardZoneColors(KeyboardZones zones)` (calls `SetGamingRgbKb` for masks `1,2,4,8` then `SetGamingKBBacklight` static with brightness)
    - `HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask)`
    - `HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config)`
    - `HardwareResult<byte[]> GetKeyboardPulsarEffectRaw()`
    - `HardwareResult<byte> GetMiscSettingRaw(byte settingId)`
    - `HardwareResult SetMiscSettingRaw(byte settingId, byte value)`

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerGamingWmiTests.cs`**

Include unit tests using a fake `IWmiTransport`:
- `PackFanBehavior_MatchesVerifiedTurboBitmask`: `PackFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max) == 0x820009UL` and `UnpackFanBehavior` round-trips `CpuMode` and `GpuMode`.
- `SetThermalMode_PacksMiscSetting0x0B_AndReturnsRejectedOnNonZeroStatus` (Review Focus #3): verifies `gmInput == 0x050BUL` for `ThermalMode.Turbo`, and when `gmOutput` has low byte `0x01`, returns `HardwareStatus.RejectedByFirmware` with `FirmwareCode == 1`.
- `GetThermalMode_PropagatesAccessDeniedFromTransport` (Review Focus #3): when transport returns `HardwareStatus.AccessDenied`, `GetThermalMode()` returns `HardwareStatus.AccessDenied` without throwing.
- `SetKeyboardZoneColors_WritesFourZoneMasksThenAppliesStaticBrightness`: verifies 4 `SetGamingRgbKb` calls (masks `1, 2, 4, 8`) followed by 1 `SetGamingKBBacklight` 16-byte static call with `bytes[2] == brightness` and `bytes[9] == 1`.
- `ReadThermalSnapshot_ReadsFiveKnownSensorIds`: verifies `GetGamingSysInfo` queries sensor IDs `0x01, 0x02, 0x03, 0x06, 0x0A` and unpacks temperatures and RPMs cleanly.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerGamingWmiTests`
Expected: FAIL (missing types).

- [ ] **Step 3: Implement `IWmiTransport.cs`, `SystemManagementWmiTransport.cs`, `AcerGamingPayload.cs`, and `AcerGamingWmi.cs`**

In `SystemManagementWmiTransport`, always invoke WMI methods on the first concrete instance returned by `ManagementClass.GetInstances()` (never static calls, which fail on `AcerGamingFunction` setters). Map `ManagementException` with `ManagementStatus.AccessDenied` or `UnauthorizedAccessException` to `HardwareStatus.AccessDenied`, and missing instances (`InvalidClass` / empty collection) to `HardwareStatus.Unavailable`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerGamingWmiTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerGamingWmiTests.cs
git commit -m "feat: add WMI transport and AcerGamingWmi backend with bit-packing tests"
```

---

### Task 3: `AcerBatteryWmi` (`BatteryControl`) and `AcerHotkeyWatcher`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerBatteryWmi.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerHotkeyWatcher.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerBatteryAndHotkeyTests.cs`

**Interfaces:**
- Consumes: Task 1 (`HardwareResult`), Task 2 (`IWmiTransport`)
- Produces:
  - `readonly record struct BatteryHealthState(bool ChargeLimitSupported, bool ChargeLimitEnabled, bool CalibrationSupported, bool CalibrationActive, byte RawFunctionList, byte[] RawFunctionStatus)`
  - `interface IAcerBatteryWmi` & `class AcerBatteryWmi`:
    - `HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1)` — invokes `BatteryControl.GetBatteryHealthControlStatus` with exact verified MOF params (`uBatteryNo`, `uFunctionQuery = 0x01`, `uReserved = new byte[2]`).
    - `HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)` — invokes `BatteryControl.SetBatteryHealthControl` (`uBatteryNo`, `uFunctionMask = 0x01`, `uFunctionStatus = enabled ? 1 : 0`, `uReservedIn = new byte[5]`).
    - `HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1)` — invokes `BatteryControl.SetBatteryHealthControl` (`uBatteryNo`, `uFunctionMask = 0x02`, `uFunctionStatus = enabled ? 1 : 0`, `uReservedIn = new byte[5]`).
    - `HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask)` — invokes `BatteryControl.GetBatteryFunctionData` (`uFunctionMask`, `uReservedIn = new byte[3]`).
  - `readonly record struct AcerHotkeyEvent(string SourceClass, byte[] EventDetail, DateTimeOffset Timestamp)`
  - `class AcerHotkeyWatcher : IDisposable`:
    - `HardwareResult Start()` (subscribes to `AcerGenericEvent` and `APGeEvent` via `IWmiTransport.SubscribeEvent`)
    - `event Action<AcerHotkeyEvent>? HotkeyReceived`
    - `void Dispose()`

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerBatteryAndHotkeyTests.cs`**

Test with fake `IWmiTransport`:
- `GetBatteryHealthStatus_DecodesChargeLimitAndCalibrationFlags`: verifies exact MOF input parameter names (`uBatteryNo`, `uFunctionQuery`, `uReserved`) and decodes `uFunctionList` / `uFunctionStatus` bit flags (`0x01` health/charge limit, `0x02` calibration) when `uReturn` is `[0, 0]`.
- `SetChargeLimit_SendsExactMofParameters_AndMapsNonZeroReturnToRejected` (Review Focus #3): verifies `uFunctionMask == 0x01`, `uFunctionStatus == 1`, `uReservedIn.Length == 5`, and maps non-zero `uReturn` to `HardwareStatus.RejectedByFirmware`.
- `AcerHotkeyWatcher_SubscribesToBothEventClasses_AndForwardsPayloads`: verifies both `AcerGenericEvent` and `APGeEvent` subscriptions fire `HotkeyReceived` with exact bytes and dispose cleanly.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerBatteryAndHotkeyTests`
Expected: FAIL.

- [ ] **Step 3: Implement `AcerBatteryWmi.cs` and `AcerHotkeyWatcher.cs`**

Match the exact MOF parameter names verified on PHN16-71 (`uBatteryNo`, `uFunctionQuery`, `uReserved`, `uFunctionList`, `uFunctionStatus`, `uReturn`, `uFunctionMask`, `uReservedIn`, `uReservedOut`).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerBatteryAndHotkeyTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerBatteryWmi.cs PredatorHelper/src/PredatorHelper.Core/Hardware/Wmi/AcerHotkeyWatcher.cs PredatorHelper/tests/PredatorHelper.Tests/Hardware/Wmi/AcerBatteryAndHotkeyTests.cs
git commit -m "feat: add AcerBatteryWmi and AcerHotkeyWatcher"
```

---

### Task 4: `InpoutPortIo` and safe `It5570EcClient` (I2EC + SMBus-D)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/IPortIo.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/InpoutPortIo.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/It5570EcClient.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/It5570EcClientTests.cs`

**Interfaces:**
- Consumes: Task 1 (`HardwareResult`, `ThermalMode`, `ThermalModeMap`)
- Produces:
  - `interface IPortIo : IDisposable`:
    - `bool IsAvailable { get; }`
    - `HardwareResult Open()`
    - `byte ReadPort(ushort port)`
    - `void WritePort(ushort port, byte value)`
    - `IDisposable AcquireBusLock(TimeSpan timeout)`
  - `class InpoutPortIo : IPortIo`:
    - Constants: `DevicePath = @"\\.\inpoutx64"`, `IsaMutexName = @"Global\Access_ISABUS.HTP.Method"`, `IoctlReadPortUchar = 0x9C402004u`, `IoctlWritePortUchar = 0x9C402008u` (matching `CTL_CODE(40000, 0x801/0x802, METHOD_BUFFERED, FILE_ANY_ACCESS)` from `predator_i2ec.c`).
  - `enum SmbusStepKind { WriteByte, WriteWord, BlockWrite }`
  - `readonly record struct SmbusStep(SmbusStepKind Kind, byte Command, ushort WordOrByte, byte[]? BlockData = null)`
  - `interface IIt5570EcClient : IDisposable`:
    - `bool IsAvailable { get; }`
    - `int ConsecutiveBusErrors { get; }`
    - `HardwareResult Initialize()` (opens port I/O and asserts `ReadXram(0x2000) == 0x55 && ReadXram(0x2001) == 0x70`)
    - `byte ReadXram(ushort addr)`
    - `ThermalMode? ReadCurrentEcMode()` (reads `0x0554`)
    - `(byte FanA, byte FanB) ReadFanPwmDuty()` (reads `0x1807`, `0x1808`)
    - `void WriteSmbusDRegister(ushort addr, byte value)` (strict whitelist `0x1C35..0x1C3C`, throws `ArgumentOutOfRangeException` outside range)
    - `HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)`

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/It5570EcClientTests.cs`**

Use an in-memory `FakeIt5570PortIo` simulating Super I/O `0x2E/0x2F` depth-2 I2EC registers (`0x10`, `0x11`, `0x12`) and an XRAM array:
- `InpoutIoctlConstants_MatchPredatorI2ecCtlCode`: asserts `IoctlReadPortUchar == 0x9C402004u` and `IoctlWritePortUchar == 0x9C402008u`.
- `Initialize_RejectsWrongChipId_AndBlocksWrites` (Review Focus #1): when `0x2000/0x2001` return `0xFF/0xFF`, `Initialize()` returns `HardwareStatus.Unavailable`, and any subsequent `WriteSmbusDRegister` throws `InvalidOperationException` with zero I2EC data writes.
- `WriteSmbusDRegister_ThrowsOutside0x1C35To0x1C3C_WithZeroPortWrites` (Review Focus #1): tests `0x1C34`, `0x1C3D`, `0x0554`, `0x1610` all throw `ArgumentOutOfRangeException` before touching `IPortIo`.
- `RunLightingSequence_OnHostaError_SendsKillAndClearsStatus_AndIncrementsBackoff` (Review Focus #2): simulates `HOSTA` returning `0x04` (dev error) mid-transfer; asserts `HOCTL` (`0x1C36`) receives `0x02` (`HOCTL_KILL`), `HOSTA` (`0x1C35`) receives `0xFE`, result is `HardwareStatus.BusError`, and `ConsecutiveBusErrors == 1`.
- `RunLightingSequence_BlockWrite_StreamsAllBytesViaHobdbAndClearsBds`: simulates 13-byte block write with `HOSTA_BDS` (`0x80`) handshaking and verifies every byte lands in sequence and resets `ConsecutiveBusErrors == 0`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter It5570EcClientTests`
Expected: FAIL.

- [ ] **Step 3: Implement `IPortIo.cs`, `InpoutPortIo.cs`, and `It5570EcClient.cs`**

Port the exact Super I/O I2EC protocol (`0x2E/0x2F`, `D2_I2EC_ADDR_H=0x11`, `ADDR_L=0x10`, `DATA=0x12`), SMBus-D register addresses (`0x1C35..0x1C3B`), `LED_SLAVE_W = 0xCE`, `HOCTL` protocol flags, `smbd_wait_quiet` (with fast non-busy check option for continuous streaming), and `smbd_xfer` / `smbd_block_write` from `predator_i2ec.c`. Always acquire `IPortIo.AcquireBusLock` around every I2EC read/write triplet.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter It5570EcClientTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/Ec PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/It5570EcClientTests.cs
git commit -m "feat: add InpoutPortIo and safe whitelisted It5570EcClient"
```

---

### Task 5: EC lighting controllers (`ModeLedController` and `FastKeyboardRgbDriver`)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/ModeLedController.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/FastKeyboardRgbDriver.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/EcLightingControllersTests.cs`

**Interfaces:**
- Consumes: Task 1 (`HardwareResult`, `ThermalModeMap`, `KeyboardZones`, `ModeLedEffect`), Task 4 (`IIt5570EcClient`, `SmbusStep`)
- Produces:
  - `class ModeLedController`:
    - `HardwareResult ApplyPreset(byte presetCode)` — masks `presetCode & 0x7F`, runs `[w00:FC81, b03:[code], w00:E080, c01:CD]`.
    - `HardwareResult ApplyEffect(ModeLedEffect effect, byte speed = 0)` — clamps speed `0..9`, runs `[w00:FD81, b03:[0x01, speed], w00:E080, c01:(byte)effect]`.
    - `HardwareResult RestoreStockForCurrentMode()` — reads `ReadCurrentEcMode()` and sends its stock LED code (`1..5`).
  - `class FastKeyboardRgbDriver`:
    - `HardwareResult ApplyZones(KeyboardZones zones, bool waitQuietWindow = false)` — clamps brightness `0..100`, runs `[w00:F280, b03:[12 RGB bytes + brightness], w00:FD81, b03:[0x01, 0x00], w00:E080, c01:0xC2]`.
    - `TimeSpan RecommendedBackoffDelay` — returns `TimeSpan.Zero` when `ConsecutiveBusErrors == 0`, exponential backoff (`50ms * 2^(errors-1)`, capped at `2000ms`) on bus errors.

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/EcLightingControllersTests.cs`**

Test with a fake `IIt5570EcClient`:
- `ModeLedController_ApplyPreset_SendsExactFourStepSequence`: asserts `w00:FC81`, `b03:[7]`, `w00:E080`, `c01:CD` for red (`7`).
- `ModeLedController_ApplyEffect_SendsFdCommitAndOpcode`: asserts `w00:FD81`, `b03:[0x01, 9]`, `w00:E080`, `c01:A2` for `ModeLedEffect.Cycle` speed `9`.
- `FastKeyboardRgbDriver_ApplyZones_SendsExactSixStepSequence`: asserts `w00:F280`, 13-byte payload `[Z1.RGB, Z2.RGB, Z3.RGB, Z4.RGB, brightness]`, `w00:FD81`, `[0x01, 0x00]`, `w00:E080`, `c01:C2`.
- `BothControllers_ReturnUnavailableGracefully_WhenEcNotAvailable`: asserts `HardwareStatus.Unavailable` and zero calls to `RunLightingSequence`.
- `FastKeyboardRgbDriver_ComputesExponentialBackoffOnBusErrors` (Review Focus #2): asserts `0ms`, `50ms`, `100ms`, `200ms`, capped at `2000ms`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter EcLightingControllersTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ModeLedController.cs` and `FastKeyboardRgbDriver.cs`**

Follow the exact sequences documented in `README.md` lines 64–83 & 160–165 and `predator_i2ec.c` lines 827–836.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter EcLightingControllersTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/ModeLedController.cs PredatorHelper/src/PredatorHelper.Core/Hardware/Ec/FastKeyboardRgbDriver.cs PredatorHelper/tests/PredatorHelper.Tests/Hardware/Ec/EcLightingControllersTests.cs
git commit -m "feat: add ModeLedController and FastKeyboardRgbDriver over EC SMBus-D"
```

---

### Task 6: `NvApiController`, `DisplayController`, `BatterySmartMonitor`, and `CpuTelemetryReader`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/Gpu/NvApiController.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/DisplayController.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/BatterySmartMonitor.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/CpuTelemetryReader.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/GpuAndSystemTests.cs`

**Interfaces:**
- Consumes: Task 1 (`HardwareResult`)
- Produces:
  - `readonly record struct GpuClockOffset(int CoreMhz, int MemoryMhz)` with `static readonly GpuClockOffset Stock = new(0, 0)` and `static readonly GpuClockOffset PredatorTurbo = new(100, 200)`
  - `readonly record struct GpuTelemetry(string Name, int? TemperatureC, int? UtilizationPercent, int? CoreClockMhz, int? MemoryClockMhz, double? PowerWatts)`
  - `interface INvApiController : IDisposable`:
    - `const int MinCoreOffsetMhz = -200, MaxCoreOffsetMhz = 250, MinMemOffsetMhz = -500, MaxMemOffsetMhz = 500;`
    - `bool IsAvailable { get; }`
    - `HardwareResult<GpuTelemetry> ReadTelemetry()`
    - `HardwareResult<GpuClockOffset> GetClockOffsets()`
    - `HardwareResult SetClockOffsets(GpuClockOffset offset)`
    - `HardwareResult ResetClockOffsets()`
  - `enum BlueLightLevel { Off = 0, Low = 1, Medium = 2, High = 3 }`
  - `interface IDisplayController : IDisposable`:
    - `IReadOnlyList<int> GetSupportedRefreshRates()`
    - `int? GetCurrentRefreshRate()`
    - `HardwareResult SetRefreshRate(int hz)`
    - `HardwareResult SetBlueLightLevel(BlueLightLevel level)`
    - `HardwareResult RestoreGammaRamp()`
  - `static class GammaRampMath` with `ushort[] BuildWarmthRamp(BlueLightLevel level)` (256x3 R/G/B LUT, identity when `Off`, progressive blue/green attenuation for `Low`/`Medium`/`High`)
  - `readonly record struct BatteryTelemetry(int? Percent, bool? OnAcPower, int? DesignCapacityMwh, int? FullChargeCapacityMwh, double? WearPercent, int? CycleCount, int? ChargeRateMw, int? DischargeRateMw)`
  - `readonly record struct NvmeSmartSummary(string Model, string DeviceId, bool Healthy, int? TemperatureC, int? WearPercent)`
  - `class BatterySmartMonitor`:
    - `static double? ComputeWearPercent(int designMwh, int fullChargeMwh)`
    - `HardwareResult<BatteryTelemetry> ReadBatteryTelemetry()`
    - `HardwareResult<IReadOnlyList<NvmeSmartSummary>> ReadNvmeHealth()`
  - `readonly record struct CpuTelemetry(double? UsagePercent, int? EffectiveClockMhz)`
  - `class CpuTelemetryReader : IDisposable` (PDH `PerformanceCounter` only — zero kernel drivers): `CpuTelemetry Read()`

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/GpuAndSystemTests.cs`**

Include tests for:
- `NvApiController_RejectsUnsafeClockOffsets` (Review Focus #4): `+300` core or `+600` memory returns `HardwareStatus.InvalidArgument` without calling native NVAPI.
- `NvApiController_ReturnsUnavailable_WhenDllCannotLoad` (Review Focus #4): construct with non-existent DLL path (`"__missing_nvapi__.dll"`), assert `IsAvailable == false`, `ReadTelemetry()` and `SetClockOffsets(GpuClockOffset.PredatorTurbo)` return `HardwareStatus.Unavailable`, and `ResetClockOffsets()` does not throw.
- `GammaRampMath_OffIsIdentity_AndHigherLevelsReduceBlueChannel`: asserts `BuildWarmthRamp(Off)` is `i << 8` across all 3 channels, and `Low > Medium > High` for the blue channel endpoint while red stays linear.
- `BatterySmartMonitor_ComputeWearPercent_ClampsAndHandlesInvalidZeroDesign`: `90000` design / `81000` full -> `10.0%`; `0` design -> `null`; full > design -> `0.0%`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter GpuAndSystemTests`
Expected: FAIL.

- [ ] **Step 3: Implement `NvApiController.cs`, `DisplayController.cs`, `BatterySmartMonitor.cs`, and `CpuTelemetryReader.cs`**

In `NvApiController`, load `nvapi64.dll` via `NativeLibrary.TryLoad` (allowing constructor override for testing), resolve `nvapi_QueryInterface`, initialize NVAPI (`0x0150E828`), enumerate physical GPUs (`0xE5AC921F`), read full name (`0xCEEE8E9F`), thermal settings (`0xE3640A56`), dynamic P-states utilization (`0x189A1FDF`), clock frequencies (`0xDCB616C3`), and read/write P-states 2.0 clock deltas (`0x6FF81213` get / `0x0F4DAE6B` set) using exact `NV_GPU_PERF_PSTATES20_INFO_V2` layout (verified live on the RTX 4070 in Task 8). In `DisplayController`, capture the initial GDI gamma ramp once before first warmth change and restore it on `RestoreGammaRamp()` and `Dispose()`.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter GpuAndSystemTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/Gpu PredatorHelper/src/PredatorHelper.Core/Hardware/System/DisplayController.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/BatterySmartMonitor.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/CpuTelemetryReader.cs PredatorHelper/tests/PredatorHelper.Tests/Hardware/GpuAndSystemTests.cs
git commit -m "feat: add NVAPI, Display, Battery/SMART, and user-mode CPU telemetry backends"
```

---

### Task 7: `AcerServiceManager` (bloatware control, reversible backup, and `inpoutx64.sys` safety)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IServiceControlBackend.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsServiceControlBackend.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/AcerServiceManager.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/AcerServiceManagerTests.cs`

**Interfaces:**
- Consumes: Task 1 (`HardwareResult`)
- Produces:
  - `enum ServiceGroup { AcerBloatware, OptionalThirdParty, EcDriver }`
  - `readonly record struct ServiceEntryStatus(string Name, ServiceGroup Group, bool Exists, string State, string StartType)`
  - `sealed record ServiceBackupRecord(DateTimeOffset CreatedUtc, Dictionary<string, string> ServiceStartTypes, Dictionary<string, bool> TaskEnabledStates)`
  - `interface IServiceControlBackend`:
    - `ServiceEntryStatus QueryService(string serviceName, ServiceGroup group)`
    - `HardwareResult StopService(string serviceName)`
    - `HardwareResult StartService(string serviceName)`
    - `HardwareResult SetServiceStartType(string serviceName, string startType)` (`"auto"`, `"demand"`, `"disabled"`)
    - `bool IsScheduledTaskEnabled(string taskName)`
    - `HardwareResult SetScheduledTaskEnabled(string taskName, bool enabled)`
    - `int KillProcessesByName(string processName)`
    - `bool FileExists(string path)`
    - `HardwareResult CopyFile(string source, string destination)`
  - `class AcerServiceManager`:
    - `static readonly string[] AcerBloatwareServices` = `["AASSvc", "ASMSvc", "AcerLightingService", "AcerCCAgentSvis", "AcerQAAgentSvis", "AcerDIAgentSvis", "AcerServiceSvc", "AcerDeviceEnablingServiceV2"]`
    - `static readonly string[] AcerBloatwareTasks` = `[@"\PredatorSenseLauncher"]`
    - `static readonly string[] AcerBloatwareProcesses` = `["PredatorSense", "ACCStd", "ACCUserPS", "AQAUserPS", "OpenRGB"]`
    - `static readonly string[] OptionalThirdPartyServices` = `["AcerARTAIMMXService", "AcerARTAIMMXDriverService", "AcerPixyService", "DtsApo4Service", "KillerNetworkService", "KAPSService", "KNDBWM"]`
    - `IReadOnlyList<ServiceEntryStatus> GetStatusSnapshot()`
    - `bool HasConflictingAcerServicesRunning()` (true if `AASSvc`, `AcerLightingService`, or `AcerCCAgentSvis` is Running)
    - `HardwareResult DisableAcerBloatware(string backupJsonPath)`
    - `HardwareResult RestoreAcerBloatware(string backupJsonPath)`
    - `HardwareResult SetOptionalServiceEnabled(string serviceName, bool enabled)` (rejects service names not in `OptionalThirdPartyServices` with `InvalidArgument`)
    - `HardwareResult BackupInpoutDriver(string destinationPath)` (copies `C:\Windows\System32\drivers\inpoutx64.sys`)

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/AcerServiceManagerTests.cs`**

Test with an in-memory `FakeServiceControlBackend` and temp directory for `service-backup.json`:
- `DisableAcerBloatware_BacksUpOriginals_DisablesOnlyAcerGroup_NeverTouchesOptionalThirdParty` (Review Focus #5): asserts all 8 Acer services are stopped & set to `disabled`, `\PredatorSenseLauncher` is disabled, Acer processes are killed, `service-backup.json` records original `auto` start types, and **none** of the 7 `OptionalThirdPartyServices` are stopped or changed.
- `DisableAcerBloatware_CalledTwice_PreservesOriginalBackupFile` (Review Focus #5): runs `DisableAcerBloatware` twice; asserts `service-backup.json` still contains `"auto"` (not `"disabled"`), and `RestoreAcerBloatware` restores all 8 services back to `"auto"` and starts them.
- `SetOptionalServiceEnabled_RejectsUnknownOrAcerBloatwareService`: returns `HardwareStatus.InvalidArgument` for `"AASSvc"` or `"Spooler"`.
- `BackupInpoutDriver_CopiesSystemDriverWhenPresent_AndReturnsUnavailableWhenMissing`: verifies copy from `C:\Windows\System32\drivers\inpoutx64.sys` and clean error when absent.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerServiceManagerTests`
Expected: FAIL.

- [ ] **Step 3: Implement `IServiceControlBackend.cs`, `WindowsServiceControlBackend.cs`, and `AcerServiceManager.cs`**

Write `service-backup.json` atomically (`tmp` + rename) only when the file does not already exist. In `WindowsServiceControlBackend`, use `ServiceController` for status/start/stop and `sc.exe config` / `schtasks.exe /Change` for start type and task enablement.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AcerServiceManagerTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/IServiceControlBackend.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsServiceControlBackend.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/AcerServiceManager.cs PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/AcerServiceManagerTests.cs
git commit -m "feat: add AcerServiceManager with idempotent backup/restore and third-party isolation"
```

---

### Task 8: `PredatorHelper.Probe` elevated hardware verification CLI

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Probe/ProbeArgs.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Probe/Program.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Probe/ProbeArgsTests.cs`

**Interfaces:**
- Consumes: All Core backends from Tasks 1–7 (`AcerGamingWmi`, `AcerBatteryWmi`, `AcerHotkeyWatcher`, `It5570EcClient`, `ModeLedController`, `FastKeyboardRgbDriver`, `NvApiController`, `DisplayController`, `BatterySmartMonitor`, `CpuTelemetryReader`, `AcerServiceManager`)
- Produces:
  - `enum ProbeCommand { ReadOnly, Hotkeys, TestFan, TestBattery, TestNvapiOc, TestEcRgb, TestMisc }`
  - `sealed record ProbeOptions(ProbeCommand Command, bool ConfirmedWrite, int DurationSeconds, byte? MiscId, byte? MiscValue, string? JsonOutPath)`
  - `static class ProbeArgs` with `HardwareResult<ProbeOptions> Parse(string[] args)` — rejects any write command (`TestFan`, `TestBattery`, `TestNvapiOc`, `TestEcRgb`, `TestMisc`) with `HardwareStatus.InvalidArgument` unless `--yes` is explicitly present.

- [ ] **Step 1: Write the failing tests in `PredatorHelper/tests/PredatorHelper.Tests/Probe/ProbeArgsTests.cs`**

```csharp
[Fact]
public void Parse_DefaultsToReadOnly()
{
    var res = ProbeArgs.Parse([]);
    Assert.True(res.IsOk);
    Assert.Equal(ProbeCommand.ReadOnly, res.Value!.Command);
    Assert.False(res.Value.ConfirmedWrite);
}

[Theory]
[InlineData("test-fan")]
[InlineData("test-battery")]
[InlineData("test-nvapi-oc")]
[InlineData("test-ec-rgb")]
public void Parse_WriteCommandsRequireYesFlag(string cmd)
{
    Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse([cmd]).Status);
    var ok = ProbeArgs.Parse([cmd, "--yes"]);
    Assert.True(ok.IsOk);
    Assert.True(ok.Value!.ConfirmedWrite);
}

[Fact]
public void Parse_TestMisc_ParsesHexIdAndValue()
{
    var ok = ProbeArgs.Parse(["test-misc", "0x0B", "0x01", "--yes"]);
    Assert.True(ok.IsOk);
    Assert.Equal((byte)0x0B, ok.Value!.MiscId);
    Assert.Equal((byte)0x01, ok.Value.MiscValue);
}
```

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ProbeArgsTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ProbeArgs.cs` and `Program.cs`**

Implement the subcommands in `PredatorHelper.Probe/Program.cs`:
- `readonly` (default): prints elevation status, `AcerGamingFunction` supported profiles (`0x0A`), active profile (`0x0B`), supported sensors mask (`0x00`), raw sensor readings `0x01..0x10`, fan behavior (`0x09`), `GetGamingMiscSetting` sweep `0x00..0x20`, `BatteryControl` health status + raw function data, EC IT5570E chip ID / `0x0554` / fan PWM duty, NVAPI GPU telemetry + current clock offsets, Display supported/current refresh rates, Battery wear + NVMe SMART health, user-mode CPU PDH telemetry, and `AcerServiceManager` status snapshot (plus optional `--json <path>` export).
- `hotkeys [seconds=15]`: subscribes to `AcerGenericEvent` and `APGeEvent` while polling EC `0x0554` every 100 ms so pressing the Predator and Mode buttons logs exact WMI event bytes and shows whether EC `0x0554` switches autonomously.
- `test-fan --yes`: records original fan behavior, tests `Max` (2 s) -> `Custom` 50% (2 s) -> restores original (always restores `Auto` in `finally`).
- `test-battery --yes`: reads current 80% limit, toggles, reads back, restores original in `finally`.
- `test-nvapi-oc --yes`: reads offsets, applies `+100 / +200 MHz`, reads back, resets to `0 / 0` in `finally`.
- `test-ec-rgb --yes`: streams 30 cyan-to-purple gradient frames over SMBus-D `F2` + `0xC2`, reports avg/max frame ms and error count, restores cyan.
- `test-misc <hexId> <hexVal> --yes`: reads original misc setting, writes `<hexVal>`, reads back, prints diff.

- [ ] **Step 4: Run full solution build and test suite**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --verbosity normal`
Expected: Build succeeds with 0 warnings/errors and all tests PASS.

Run (read-only smoke check of probe CLI):
`dotnet run --project PredatorHelper/src/PredatorHelper.Probe -- readonly`
Expected: Exits cleanly (reporting `AccessDenied` cleanly on elevated WMI calls if run from a non-elevated shell, and reporting real GPU/Display/Battery/SMART/Services/EC data without any unhandled exceptions).

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Probe PredatorHelper/tests/PredatorHelper.Tests/Probe
git commit -m "feat: add PredatorHelper.Probe CLI for live PHN16-71 hardware verification"
```

---

## Live Verification Handoff (End of Milestone 1)

Once all 8 tasks pass unit tests, the user runs `PredatorHelper.Probe.exe` from an elevated terminal (`readonly`, `hotkeys`, and the opt-in `--yes` hardware probes, including testing `hotkeys` briefly with `AASSvc` stopped) and shares the output so we lock exact verified PHN16-71 BIOS V1.20 constants into **Plan 2 (Core Automation Engines)**.
