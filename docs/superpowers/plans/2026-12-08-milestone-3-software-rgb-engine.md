# PredatorHelper Milestone 3 — Software RGB Engine Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build and deterministically test the real-time 4-zone software keyboard RGB engine on top of `FastKeyboardRgbDriver` and `IAcerGamingWmi`, including pure math effects, custom keyframe timelines, WASAPI loopback FFT audio visualizer, privacy-preserving typing-reactive ripple, DXGI Desktop Duplication ambient sync, session/display pause watcher, and `RgbAnimationEngine` integration with `ScenarioEngine` and `ModeLedDaemon`.

**Architecture:** Effects implement a stateless/frame-pure `IRgbEffect` contract driven by `TimeProvider` and snapshot providers (`IAudioSpectrumProvider`, `ITypingActivitySource`, `IScreenAmbientSampler`, `ISessionDisplayWatcher`), while `RgbAnimationEngine` enforces mutual exclusion between BIOS WMI hardware lighting (`HardwareStatic` / `HardwarePulsar`) and EC SMBus-D (`0xF280`/`0xC2`) streaming, yields `600 ms` on `ModeLedDaemon.HardwareFlashTriggered`, honors `FastKeyboardRgbDriver.RecommendedBackoffDelay` on bus errors, and stops optional live captures whenever paused or inactive. All production capture backends use direct Win32/COM interop with testable analyzer/pure helpers so `dotnet test` runs with zero live hardware or OS hooks.

**Tech Stack:** C# / .NET 10 (`net10.0-windows`), `AllowUnsafeBlocks` (`PredatorHelper.Core`), Win32/COM interop (`ole32.dll`, `dxgi.dll`, `d3d11.dll`, `wtsapi32.dll`, `user32.dll`, `IKeyboardHookNative`), `xUnit`. No new NuGet packages in `PredatorHelper.Core`.

**Spec:** `docs/superpowers/specs/2026-12-07-predator-helper-design.md`

## Global Constraints

- Target hardware: Acer Predator Helios Neo 16 (`PHN16-71`), BIOS `V1.20`, Core i9-13900HX, RTX 4070 Laptop GPU + Intel UHD, 2560x1600 @ 60/165 Hz, ITE `IT5570E` EC (`0x5570`).
- Live Milestone 1 & 2 ground truth locked in:
  - `FastKeyboardRgbDriver.ApplyZones(KeyboardZones, waitQuietWindow: false)` streams 4-zone RGB + brightness (`0..100`) to `0xF280` / `0xE080` (`0xC2`) at ~`16.7 ms` avg (`~30+ Hz` capable) and exposes `RecommendedBackoffDelay` (`50 ms..2000 ms`) from `IIt5570EcClient.ConsecutiveBusErrors`.
  - `ModeLedDaemon.HardwareFlashTriggered` emits `TimeSpan.FromMilliseconds(600)` when `0xCD` preset programming flashes the keyboard controller.
  - Physical Predator key verified live via Raw Input: `MakeCode=0x0075`, `Flags=0x0002` (`RiKeyE0`), `VKey=0x00FF`.
- Keep `PredatorHelper.Core.csproj` NuGet references strictly to `System.Management` (`11.0.0`) and `System.ServiceProcess.ServiceController` (`11.0.0`); implement WASAPI loopback, DXGI Desktop Duplication, session lock/display power notifications, and typing-reactive hooks via direct COM/Win32 P/Invoke without adding NuGet libraries.
- Zero key logging in Typing-Reactive: `TypingActivityListener` converts `vkCode` to coarse keyboard zone `0..3` immediately, retains only zone pulse timestamps, never stores key codes/characters/window titles, and always forwards `CallNextHookEx(nint.Zero, nCode, wParam, lParam)`.
- No live WASAPI streams, DXGI Desktop Duplication sessions, `SetWindowsHookExW` hooks, WMI calls, EC I/O, or OS display/power mutations run during `dotnet test`.
- Keep existing `predator_i2ec.c`, `acer_gkbd/`, `windows/`, and `README.md` untouched; keep all git commits local.

## Review Focus

1. **Mode-LED flash yield and forced repaint:** Receiving `ModeLedDaemon.HardwareFlashTriggered(600 ms)` pauses software EC streaming for `600 ms` and forces the next unpaused frame to write via `FastKeyboardRgbDriver.ApplyZones` even if its RGB values equal the last pre-flash frame (pinned in Task 6).
2. **Strict lazy lifecycle of live capture backends:** `IAudioSpectrumProvider`, `ITypingActivitySource`, and `IScreenAmbientSampler` are started only when `KeyboardLightingLayer.SoftwareEffect` is active, unpaused, and selecting that effect's ID, and are stopped immediately on effect switch, pause (lock screen, display off, suspend, battery pause, brightness `0`), or `Dispose()` (pinned in Task 6).
3. **EC unavailability & bus-error backoff:** When `IIt5570EcClient.IsAvailable == false`, software streaming yields cleanly without throwing while Hardware Static and Hardware Pulsar WMI layers continue applying normally; consecutive EC bus errors honor `FastKeyboardRgbDriver.RecommendedBackoffDelay` before retrying (pinned in Task 6).
4. **Typing-Reactive privacy & pass-through guarantee:** `TypingActivityListener` returns `_native.CallNextHookEx(...)` unconditionally for every key event (never blocks any key), never records `vkCode` or text, and tolerates clock/hook teardown cleanly (pinned in Task 3).
5. **Optimus multi-GPU DXGI selection & WASAPI format/device resilience:** `DxgiDesktopDuplicationSampler` locates the adapter owning the attached desktop output (rather than assuming adapter index `0` on Intel UHD + RTX 4070 Optimus), and handles `DXGI_ERROR_WAIT_TIMEOUT`, `DXGI_ERROR_ACCESS_LOST`, and `E_ACCESSDENIED`; `WasapiLoopbackSpectrumProvider` supports IEEE float32 + PCM16 streams and recovers from `AUDCLNT_E_DEVICE_INVALIDATED` (pinned in Tasks 2 & 4).

---

## File Structure

```text
PredatorHelper/
  src/
    PredatorHelper.Core/
      Config/
        AppConfig.cs                                      # modify: SoftwareEffectParameters, RgbTimelineKeyframe
      Hardware/
        System/
          IAudioSpectrumProvider.cs                       # create
          WasapiLoopbackSpectrumProvider.cs               # create
          ITypingActivitySource.cs                        # create
          TypingActivityListener.cs                       # create
          IScreenAmbientSampler.cs                        # create
          DxgiDesktopDuplicationSampler.cs                # create
          ISessionDisplayWatcher.cs                       # create
          WindowsSessionDisplayWatcher.cs                 # create
      Services/
        AppConfigStore.cs                                 # modify: validate & clamp SoftwareParameters + CustomKeyframes
        ScenarioEngine.cs                                 # modify: optional IRgbAnimationEngine lighting + suspend wiring
        RgbAnimationEngine.cs                             # create
        Rgb/
          RgbColorMath.cs                                 # create
          IRgbEffect.cs                                   # create
          AudioSpectrumAnalyzer.cs                        # create
          ScreenColorAnalyzer.cs                          # create
          Effects/
            GradientWaveEffect.cs                         # create
            RainbowWaveEffect.cs                          # create
            BreathingEffect.cs                            # create
            SparkleEffect.cs                              # create
            CustomTimelineEffect.cs                       # create
            TempReactiveEffect.cs                         # create
            BatteryBarEffect.cs                           # create
            AudioVisualizerEffect.cs                      # create
            TypingReactiveEffect.cs                       # create
            ScreenAmbientEffect.cs                        # create
  tests/
    PredatorHelper.Tests/
      Services/
        AppConfigStoreTests.cs                            # modify: SoftwareParameters & keyframe tests
        TaskSchedulerAndIntegrationTests.cs               # modify: Milestone 3 end-to-end headless scenario/RGB integration
        Rgb/
          RgbCoreEffectsTests.cs                          # create
          AudioSpectrumAndVisualizerTests.cs              # create
          TypingReactiveTests.cs                          # create
          ScreenAmbientTests.cs                           # create
          SessionDisplayWatcherTests.cs                   # create
          RgbAnimationEngineTests.cs                      # create
```

---

### Task 1: Config lighting parameters, `RgbColorMath`, `IRgbEffect`, and 7 pure keyboard effects

**Files:**
- Modify: `PredatorHelper/src/PredatorHelper.Core/Config/AppConfig.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Core/Services/AppConfigStore.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/RgbColorMath.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/IRgbEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/GradientWaveEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/RainbowWaveEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/BreathingEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/SparkleEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/CustomTimelineEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/TempReactiveEffect.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/BatteryBarEffect.cs`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/Services/AppConfigStoreTests.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/RgbCoreEffectsTests.cs`

**Interfaces:**
- Consumes: `RgbColor`, `KeyboardZones`, `ThermalSnapshot` (Milestone 1); `KeyboardLightingConfig`, `AppConfig`, `AppConfigStore` (Milestone 2).
- Produces:
  - `sealed record RgbTimelineKeyframe(int DurationMs, RgbColor Zone1, RgbColor Zone2, RgbColor Zone3, RgbColor Zone4, bool SmoothTransition = true)`
  - `sealed record SoftwareEffectParameters(double Speed = 1.0, bool Reversed = false, RgbColor PrimaryColor = default, RgbColor SecondaryColor = default, List<RgbTimelineKeyframe>? CustomKeyframes = null)` with `static SoftwareEffectParameters CreateDefault()`
  - Backward-compatible trailing parameter `SoftwareEffectParameters? SoftwareParameters = null` added to `KeyboardLightingConfig`
  - `static class RgbColorMath`:
    - `static RgbColor Lerp(RgbColor a, RgbColor b, double t)`
    - `static RgbColor Scale(RgbColor color, double factor)`
    - `static RgbColor FromHsv(double hueDegrees, double saturation, double value)`
    - `static RgbColor MaxBlend(RgbColor a, RgbColor b)`
  - `readonly record struct AudioBands(double Bass, double LowMid, double HighMid, double Treble, double Peak)`
  - `readonly record struct TypingPulseSnapshot(long LastZone1Ticks, long LastZone2Ticks, long LastZone3Ticks, long LastZone4Ticks)`
  - `readonly record struct ScreenColumnColors(RgbColor Zone1, RgbColor Zone2, RgbColor Zone3, RgbColor Zone4)`
  - `sealed record RgbFrameContext(TimeSpan Elapsed, long ElapsedStopwatchTicks, long StopwatchFrequency, byte Brightness, SoftwareEffectParameters Parameters, ThermalSnapshot? Thermal = null, int? BatteryPercent = null, bool? IsOnAcPower = null, AudioBands Audio = default, TypingPulseSnapshot Typing = default, ScreenColumnColors Screen = default)`
  - `sealed record RgbEffectMetadata(string Id, string DisplayName, bool RequiresAudio = false, bool RequiresTypingHook = false, bool RequiresScreenCapture = false)`
  - `interface IRgbEffect { RgbEffectMetadata Metadata { get; } KeyboardZones RenderFrame(RgbFrameContext context); }`
  - `class RgbEffectRegistry` with `IReadOnlyList<IRgbEffect> Effects`, `bool TryGetEffect(string? id, out IRgbEffect effect)`, `IRgbEffect GetOrFallback(string? id)` (defaults to `"gradient-wave"`), and `static RgbEffectRegistry CreateBuiltIn()`

- [ ] **Step 1: Write failing tests in `AppConfigStoreTests.cs` and `RgbCoreEffectsTests.cs`**

In `AppConfigStoreTests.cs`, add tests asserting:
- `SoftwareParameters` + `CustomKeyframes` round-trip cleanly through `AppConfigStore.Save()`/`Load()`.
- JSON `"CustomKeyframes": [null]` triggers `.corrupt` recovery, while out-of-range `Speed` (`0.0` / `20.0`), `DurationMs` (`10` / `999_999`), or `> 64` keyframes clamp/truncate safely in `Normalize`.

In `RgbCoreEffectsTests.cs`, write failing tests covering:
- `RgbColorMath.Lerp`, `Scale`, `FromHsv` (`0°` red, `120°` green, `240°` blue), `MaxBlend`.
- `GradientWaveEffect` (`gradient-wave`), `RainbowWaveEffect` (`rainbow-wave`), `BreathingEffect` (`breathing`, smooth pulse vs zero-bright trough), `SparkleEffect` (`sparkle`, deterministic output for given `Elapsed` + `Brightness`), `CustomTimelineEffect` (`custom-timeline`, step vs smooth keyframe interpolation + loop wrap + empty-keyframe fallback), `TempReactiveEffect` (`temp-reactive`, cool `40 C` -> hot `90 C` shift + null telemetry fallback), `BatteryBarEffect` (`battery-bar`, `0%`, `50%` filling 2 zones, `100%` full 4 zones), and `RgbEffectRegistry.CreateBuiltIn()` containing all expected IDs.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter RgbCoreEffectsTests`
Expected: FAIL (missing `RgbColorMath`, `IRgbEffect`, and effects).

- [ ] **Step 3: Implement config extension, `RgbColorMath`, `IRgbEffect`, `RgbEffectRegistry`, and 7 pure effects**

- Extend `AppConfig.cs` (`RgbTimelineKeyframe`, `SoftwareEffectParameters`, optional `SoftwareParameters` on `KeyboardLightingConfig` preserving existing 6/7-arg positional compatibility and initializing `CreateDefault()` cleanly) and `AppConfigStore.cs` (`TryValidateStructure` rejecting null elements in `CustomKeyframes`; `Normalize` clamping `Speed` to `0.1..5.0`, `DurationMs` to `50..60_000`, `CustomKeyframes` max `64` copies).
- Implement `RgbColorMath.cs` cleanly with clamping `Math.Clamp` and HSV conversion in `[0, 360)`.
- Implement `IRgbEffect.cs` + `RgbEffectRegistry` (with `CreateBuiltIn()` registering all built-in effects once available, or taking `IEnumerable<IRgbEffect>` with built-ins default).
- Implement each of the 7 pure effects cleanly in ~40–90 lines without mutable shared state across calls (pure function of `RgbFrameContext`, embedding any deterministic hash in `SparkleEffect` cleanly with no shared `System.Random` race).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter "AppConfigStoreTests|RgbCoreEffectsTests" --verbosity normal`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Config/AppConfig.cs PredatorHelper/src/PredatorHelper.Core/Services/AppConfigStore.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb PredatorHelper/tests/PredatorHelper.Tests/Services/AppConfigStoreTests.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/RgbCoreEffectsTests.cs
git commit -m "feat: add RGB effect contracts, config parameters, and 7 core pure effects"
```

---

### Task 2: WASAPI Loopback Audio Spectrum Provider & `AudioVisualizerEffect`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IAudioSpectrumProvider.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/AudioSpectrumAnalyzer.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WasapiLoopbackSpectrumProvider.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/AudioVisualizerEffect.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/AudioSpectrumAndVisualizerTests.cs`

**Interfaces:**
- Consumes: `AudioBands`, `IRgbEffect`, `RgbFrameContext`, `RgbColorMath`, `HardwareResult`, `HardwareStatus`
- Produces:
  - `interface IAudioSpectrumProvider : IDisposable`:
    - `bool IsActive { get; }`
    - `HardwareResult Start()`
    - `void Stop()`
    - `AudioBands GetLatestBands()`
  - `sealed class AudioSpectrumAnalyzer`:
    - `AudioSpectrumAnalyzer(int fftSize = 1024)` (power-of-two `>= 256 && <= 4096`)
    - `AudioBands ProcessAudioFrames(ReadOnlySpan<byte> buffer, int channels, int bitsPerSample, bool isFloat, int sampleRateHz)`
    - `AudioBands DecaySilence()` (smooth exponential decay when loopback produces `AUDCLNT_BUFFERFLAGS_SILENT` / empty frames)
  - `sealed class WasapiLoopbackSpectrumProvider : IAudioSpectrumProvider` (COM interop with `CLSID_MMDeviceEnumerator`, `IMMDeviceEnumerator`, `IMMDevice`, `IAudioClient`, `IAudioCaptureClient`, `AUDCLNT_STREAMFLAGS_LOOPBACK`, `CoInitializeEx(COINIT_MULTITHREADED)` on dedicated background thread, `AUDCLNT_E_DEVICE_INVALIDATED` retry backoff, strict per-object `try/catch Marshal.FinalReleaseComObject`, pure helper for format parsing & COM HRESULT mapping)
  - `sealed class AudioVisualizerEffect : IRgbEffect` (`Id = "audio-visualizer"`, `RequiresAudio = true`, maps `Bass`->Zone 1, `LowMid`->Zone 2, `HighMid`->Zone 3, `Treble`->Zone 4 with primary->secondary color ramp and brightness scaling)

- [ ] **Step 1: Write failing tests in `AudioSpectrumAndVisualizerTests.cs`**

Include tests (pinning Review Focus #5 WASAPI portion):
- `AudioSpectrumAnalyzer_PureBassSineWave_IsolatesBassBandIntoZone1`: feeds synthetic `48 kHz` stereo IEEE float32 and PCM16 `60 Hz` sine buffers -> asserts `Bass` dominates `LowMid`/`HighMid`/`Treble`.
- `AudioSpectrumAnalyzer_HighFrequencySineWave_IsolatesTrebleBand`: feeds synthetic `6000 Hz` sine buffer -> asserts `Treble` dominates `Bass`.
- `AudioSpectrumAnalyzer_SilenceDecay_DropsToZeroSmoothly`: feeds signal then `DecaySilence()` -> values monotonically decrease toward `0.0` without `NaN`/`Infinity`.
- `AudioVisualizerEffect_MapsFourBandsToFourZones`: verifies `RequiresAudio == true` and 4 bands scale zones 1..4 cleanly.
- `WasapiLoopbackSpectrumProvider_WaveFormatParsing_AndHresultMapping_DoNotTouchAudioDevice`: tests `WAVEFORMATEX` / `WAVEFORMATEXTENSIBLE` parsing (PCM16, IEEE float32, multi-channel downmix), `AUDCLNT_E_DEVICE_INVALIDATED` detection, and safe `Start`/`Stop`/`Dispose` semantics behind internal COM-factory seam without opening real Core Audio devices.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AudioSpectrumAndVisualizerTests`
Expected: FAIL.

- [ ] **Step 3: Implement `IAudioSpectrumProvider`, `AudioSpectrumAnalyzer`, `WasapiLoopbackSpectrumProvider`, and `AudioVisualizerEffect`**

- Write an allocation-light radix-2 Cooley-Tukey FFT in `AudioSpectrumAnalyzer` using Hann windowing and log-spaced band bin ranges (`20..180 Hz`, `180..600 Hz`, `600..2500 Hz`, `2500..12000 Hz`) normalized cleanly to `[0.0, 1.0]`.
- Keep all Core Audio COM interfaces declared explicitly via `[ComImport, Guid(...), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]` with exact vtable slot ordering matching Windows SDK `mmdeviceapi.h` / `audioclient.h` (plus `Marshal.FreeCoTaskMem` for `GetMixFormat` pointer). Include an internal COM backend factory seam so tests exercise device invalidation, silent-buffer handling, and per-object RCW cleanup without touching OS audio hardware.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter AudioSpectrumAndVisualizerTests --verbosity normal`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/IAudioSpectrumProvider.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/WasapiLoopbackSpectrumProvider.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb/AudioSpectrumAnalyzer.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/AudioVisualizerEffect.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/AudioSpectrumAndVisualizerTests.cs
git commit -m "feat: add WASAPI loopback spectrum analyzer and audio-visualizer RGB effect"
```

---

### Task 3: Privacy-Preserving Typing-Reactive Listener & `TypingReactiveEffect`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/ITypingActivitySource.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/TypingActivityListener.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/TypingReactiveEffect.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/TypingReactiveTests.cs`

**Interfaces:**
- Consumes: `IKeyboardHookNative`, `Win32KeyboardHookNative` (from Task 6 M2 `WindowsKeyFilter.cs`), `TypingPulseSnapshot`, `IRgbEffect`, `RgbFrameContext`, `RgbColorMath`, `TimeProvider`
- Produces:
  - `interface ITypingActivitySource : IDisposable`:
    - `bool IsActive { get; }`
    - `HardwareResult Start()`
    - `void Stop()`
    - `TypingPulseSnapshot GetSnapshot()`
  - `sealed class TypingActivityListener : ITypingActivitySource`:
    - Reuses `IKeyboardHookNative` strictly in pass-through mode (`CallNextHookEx(nint.Zero, nCode, wParam, lParam)` unconditionally on every callback, zero blocking).
    - Maps virtual key codes via static `int MapVirtualKeyToZone(int vkCode)` (`0..3` left-to-right physical 4-zone clusters on the PHN16-71 ANSI keyboard — left alphas/Esc/Tab/LCtrl/WASD -> `0`, center-left RFVTGB/`4-6` -> `1`, center-right YHNJUM/`7-0` -> `2`, right punctuation/Enter/arrows/numpad -> `3`).
    - Updates only per-zone atomic timestamps (`Interlocked.Exchange(ref _lastZoneTicks[zone], _timeProvider.GetTimestamp())`); retains zero `vkCode` or history.
  - `sealed class TypingReactiveEffect : IRgbEffect` (`Id = "typing-reactive"`, `RequiresTypingHook = true`, bright flash fading smoothly over configurable speed-scaled decay window plus optional soft neighbor ripple).

- [ ] **Step 1: Write failing tests in `TypingReactiveTests.cs`**

Include tests (pinning Review Focus #4):
- `MapVirtualKeyToZone_DistributesLeftCenterRightNumpadAcrossAllFourZones`: maps `'A'`, `'G'`, `'J'`, `VK_NUMPAD5` / `VK_RETURN` into zones `0`, `1`, `2`, `3`.
- `TypingActivityListener_AlwaysPassesThroughEveryKey_AndNeverBlocks`: injects `FakeKeyboardHookNative`, sends `WM_KEYDOWN`, `WM_SYSKEYDOWN`, `WM_KEYUP` across `VK_LWIN`, `'A'`, `VK_RETURN`, asserts return value equals `CallNextHookEx` return (`0x42`) on every single call and only `WM_KEYDOWN`/`WM_SYSKEYDOWN` update zone timestamps (no stuck repeats, zero `vkCode` retained).
- `TypingActivityListener_StartStopLifecycle_InstallsAndRemovesHookLazily_NeverTouchingLiveWin32`: verifies `Start()` installs hook, `Stop()`/`Dispose()` unhooking idempotently, and `GetSnapshot()` resets cleanly or expires gracefully.
- `TypingReactiveEffect_DecaysPulseOverTimeDeterministically`: verifies peak intensity at pulse timestamp, half-decayed midpoint, and baseline dim/off background after expiry via `FakeTimeProvider`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter TypingReactiveTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ITypingActivitySource`, `TypingActivityListener`, and `TypingReactiveEffect`**

- Note: check `Win32KeyboardHookNative` visibility in `WindowsKeyFilter.cs` — make `Win32KeyboardHookNative` `internal` (keeping default `IKeyboardHookNative` creation shared cleanly without duplicating Win32 STA keyboard hook boilerplate).
- Verify `TypingActivityListener` never stores raw `vkCode`, never suppresses keys, and handles hook failure (`0x80070005` -> `AccessDenied`) cleanly.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter TypingReactiveTests --verbosity normal`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsKeyFilter.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/ITypingActivitySource.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/TypingActivityListener.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/TypingReactiveEffect.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/TypingReactiveTests.cs
git commit -m "feat: add pass-through typing-reactive listener and RGB effect"
```

---

### Task 4: DXGI Desktop Duplication Ambient Sampler & `ScreenAmbientEffect`

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IScreenAmbientSampler.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/ScreenColorAnalyzer.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/DxgiDesktopDuplicationSampler.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/ScreenAmbientEffect.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/ScreenAmbientTests.cs`

**Interfaces:**
- Consumes: `ScreenColumnColors`, `IRgbEffect`, `RgbFrameContext`, `RgbColor`, `RgbColorMath`, `HardwareResult`, `HardwareStatus`
- Produces:
  - `interface IScreenAmbientSampler : IDisposable`:
    - `bool IsActive { get; }`
    - `HardwareResult Start()`
    - `void Stop()`
    - `ScreenColumnColors GetLatestColors()`
  - `sealed class ScreenColorAnalyzer`:
    - `ScreenColumnColors AnalyzeBgra32(ReadOnlySpan<byte> pixels, int width, int height, int rowPitchBytes, double smoothingAlpha = 0.35, int sampleStride = 8)`
    - Handles arbitrary `rowPitchBytes >= width * 4`, skips pure black/near-black pixels cleanly (unless the entire column is dark), weights vibrant pixels moderately over gray/washed UI chrome, and applies exponential smoothing between frames.
  - `sealed class DxgiDesktopDuplicationSampler : IScreenAmbientSampler` (`CreateDXGIFactory1` -> enumerates adapters + outputs checking `DXGI_OUTPUT_DESC.AttachedToDesktop != 0` so Optimus selects the adapter driving the display -> `D3D11CreateDevice` -> `IDXGIOutput1.DuplicateOutput` -> reusable `D3D11_USAGE_STAGING` texture -> `AcquireNextFrame(0)` + `Map`/`Unmap` -> `ReleaseFrame`, handling `DXGI_ERROR_WAIT_TIMEOUT` (`0x887A0027`) by keeping previous colors, `DXGI_ERROR_ACCESS_LOST` (`0x887A0026`) by tearing down duplication session for re-init on next frame, and `E_ACCESSDENIED` without crashing, releasing every COM interface individually).
  - `sealed class ScreenAmbientEffect : IRgbEffect` (`Id = "screen-ambient"`, `RequiresScreenCapture = true`, renders `context.Screen` scaled by `context.Brightness`).

- [ ] **Step 1: Write failing tests in `ScreenAmbientTests.cs`**

Include tests (pinning Review Focus #5 DXGI portion):
- `ScreenColorAnalyzer_ExtractsFourDistinctColumnColors_AndHandlesPaddingRowPitch`: builds synthetic `16x8` BGRA32 buffer with non-trivial `rowPitchBytes > width * 4` having red/green/blue/yellow columns -> verifies Zones 1..4 match cleanly.
- `ScreenColorAnalyzer_PrefersVibrantAccentsOverGrayChrome_AndSmoothsTemporally`: verifies vivid small highlight beats neutral gray background and smoothing blends toward next frame without snapping.
- `ScreenAmbientEffect_RequiresScreenCapture_AndRendersColumnColorsWithBrightness`.
- `DxgiDesktopDuplicationSampler_SelectsAttachedDesktopOutput_AndRecoversOnAccessLostAndTimeout`: tests internal DXGI/D3D11 abstraction seam (adapter 0 unattached, adapter 1 `AttachedToDesktop == true` on Optimus; `DXGI_ERROR_WAIT_TIMEOUT` preserves previous colors; `DXGI_ERROR_ACCESS_LOST` recreates duplication session cleanly without leaking COM objects or calling real DXGI).

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ScreenAmbientTests`
Expected: FAIL.

- [ ] **Step 3: Implement `IScreenAmbientSampler`, `ScreenColorAnalyzer`, `DxgiDesktopDuplicationSampler`, and `ScreenAmbientEffect`**

- Carefully verify every COM vtable slot in `IDXGIFactory1`, `IDXGIAdapter1`, `IDXGIOutput`, `IDXGIOutput1`, `IDXGIOutputDuplication`, `ID3D11Device`, `ID3D11DeviceContext`, `ID3D11Texture2D`, and `IDXGISurface` / `IDXGIResource` against standard Windows SDK DirectX/DXGI IDL layouts (`PreserveSig` on `AcquireNextFrame` / `Map` / `EnumOutputs` so timeouts and `ACCESS_LOST` return HRESULT directly without throw overhead!).
- Re-use a single staging `ID3D11Texture2D` until frame dimensions change to avoid per-frame VRAM/staging allocations and keep idle CPU/RAM tiny.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter ScreenAmbientTests --verbosity normal`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/IScreenAmbientSampler.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/DxgiDesktopDuplicationSampler.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb/ScreenColorAnalyzer.cs PredatorHelper/src/PredatorHelper.Core/Services/Rgb/Effects/ScreenAmbientEffect.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/ScreenAmbientTests.cs
git commit -m "feat: add Optimus-aware DXGI desktop duplication sampler and screen-ambient effect"
```

---

### Task 5: `WindowsSessionDisplayWatcher` (Session Lock/Unlock & Display On/Off)

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/ISessionDisplayWatcher.cs`
- Create: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsSessionDisplayWatcher.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/SessionDisplayWatcherTests.cs`

**Interfaces:**
- Consumes: `HardwareResult`, `HardwareStatus`
- Produces:
  - `interface ISessionDisplayWatcher : IDisposable`:
    - `bool IsSessionLocked { get; }`
    - `bool IsDisplayOff { get; }`
    - `event Action<bool>? SessionLockChanged;`
    - `event Action<bool>? DisplayPowerChanged;`
  - `sealed class WindowsSessionDisplayWatcher : ISessionDisplayWatcher`:
    - Dedicated STA `HWND_MESSAGE` window loop (mirroring `WindowsPowerPlanWatcher`'s `StartAttemptState` timeout safety and self-join guard).
    - `HardwareResult Start()` registers `WTSRegisterSessionNotification(hwnd, NOTIFY_FOR_THIS_SESSION)` (`wtsapi32.dll`, `WM_WTSSESSION_CHANGE = 0x02B1`: `WTS_SESSION_LOCK = 0x7` -> `true`, `WTS_SESSION_UNLOCK = 0x8` -> `false`) and `RegisterPowerSettingNotification(hwnd, ref GuidConsoleDisplayState, DEVICE_NOTIFY_WINDOW_HANDLE)` (`user32.dll`, `{6FE69556-704A-47A0-8F24-C28D936FDA47}`, `PBT_POWERSETTINGCHANGE = 0x8013`: `0` -> `IsDisplayOff = true`, `1` / `2` -> `IsDisplayOff = false`).
    - Unregisters both notifications idempotently before `DestroyWindow` / `UnregisterClassW`, raises events outside locks, and exposes `internal nint WindowHandle` for deterministic STA message-pump testing.

- [ ] **Step 1: Write failing tests in `SessionDisplayWatcherTests.cs`**

Include tests:
- `WindowsSessionDisplayWatcher_ReceivesSessionLockAndUnlockViaRealHwndMessage`: calls `Start()`, dispatches `WM_WTSSESSION_CHANGE` (`0x02B1`) with `WTS_SESSION_LOCK (0x7)` -> `WTS_SESSION_UNLOCK (0x8)` via `SendMessageW` to `WindowHandle`, verifies `IsSessionLocked` flips `true -> false`, repeated duplicate states do not emit duplicate events, and `Dispose()` cleanly exits STA thread.
- `WindowsSessionDisplayWatcher_ReceivesDisplayPowerSettingChangeViaRealHwndMessage`: dispatches `PBT_POWERSETTINGCHANGE` (`0x8013`) with `GuidConsoleDisplayState` `0` (Off) -> `2` (Dimmed -> treated active `false`) -> `1` (On), plus ignores unrelated power setting GUIDs cleanly.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter SessionDisplayWatcherTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ISessionDisplayWatcher` and `WindowsSessionDisplayWatcher`**

- Reuse the exact `POWERBROADCAST_SETTING` header marshaling discipline (`lParam == 0`, `DataLength < sizeof(uint)`, unrelated GUID filtering) established in Task 5 of Milestone 2.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter SessionDisplayWatcherTests --verbosity normal`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Hardware/System/ISessionDisplayWatcher.cs PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsSessionDisplayWatcher.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/SessionDisplayWatcherTests.cs
git commit -m "feat: add WindowsSessionDisplayWatcher for lock-screen and display-off RGB pause"
```

---

### Task 6: `RgbAnimationEngine`, `ScenarioEngine` Lighting Integration, and End-to-End Integration Tests

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.Core/Services/RgbAnimationEngine.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Core/Services/ScenarioEngine.cs`
- Create: `PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/RgbAnimationEngineTests.cs`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/Services/TaskSchedulerAndIntegrationTests.cs`

**Interfaces:**
- Consumes: `IAcerGamingWmi`, `FastKeyboardRgbDriver`, `IIt5570EcClient`, `IModeLedDaemon`, `IPowerPlanWatcher`, `ISessionDisplayWatcher`, `IAudioSpectrumProvider`, `ITypingActivitySource`, `IScreenAmbientSampler`, `RgbEffectRegistry`, `KeyboardLightingConfig`, `KeyboardLightingLayer`, `ThermalSnapshot`, `TimeProvider`
- Produces:
  - `sealed record RgbEngineState(KeyboardLightingLayer ActiveLayer, string ActiveEffectId, bool IsStreaming, bool IsPaused, string? PauseReason, bool HardwareLayerApplied, KeyboardZones CurrentZones)`
  - `interface IRgbAnimationEngine : IDisposable`:
    - `RgbEngineState CurrentState { get; }`
    - `event Action<KeyboardZones>? FrameRendered;`
    - `event Action<RgbEngineState>? StateChanged;`
    - `HardwareResult ApplyLighting(KeyboardLightingConfig config, bool isOnAcPower)`
    - `HardwareResult OnPowerSourceChanged(bool isOnAcPower)`
    - `void OnSystemSuspending()`
    - `void OnSystemResumed(bool isOnAcPower)`
    - `void UpdateLiveTelemetry(ThermalSnapshot? thermal, int? batteryPercent)`
    - `HardwareResult TickOnce()`
  - `sealed class RgbAnimationEngine : IRgbAnimationEngine`:
    - Mutually exclusive layer switch:
      - `HardwareStatic`: stops software stream & any active capture source, sets `IAcerGamingWmi.SetKeyboardZoneColors(config.StaticZones)`.
      - `HardwarePulsar`: stops software stream & any active capture source, sets `IAcerGamingWmi.SetKeyboardPulsarEffect(config.Pulsar)`.
      - `SoftwareEffect`: stops hardware layer overwrite, tracks `PauseSoftwareOnBattery`, `IsSessionLocked`, `IsDisplayOff`, `SystemSuspending`, `SoftwareBrightness == 0`, `IIt5570EcClient.IsAvailable == false`; activates ONLY the matching capture provider (`RequiresAudio` / `RequiresTypingHook` / `RequiresScreenCapture`) while unpaused; runs a single `TimeProvider` timer paced at `1000 ms / Math.Clamp(SoftwareFpsCap, 1, 30)` with non-overlapping tick guard, duplicate-frame suppression, `FastKeyboardRgbDriver.RecommendedBackoffDelay` cooldown on EC errors, and `ModeLedDaemon.HardwareFlashTriggered` `600 ms` yield + forced repaint (`_forceRepaintAfterYield = true`).
      - Raises `FrameRendered` and `StateChanged` outside locks.
  - Modify `ScenarioEngine`:
    - Add optional `IRgbAnimationEngine? rgbAnimationEngine = null` parameter (preserving all existing Milestone 2 callers).
    - Apply `_rgbAnimationEngine?.ApplyLighting(scenario.Lighting, isOnAcPower)` in `ApplyScenarioCoreAsync` (before `ModeLedDaemon.ApplyForModeAsync` or after non-lighting hardware writes while `_suspended == 0`).
    - Keep scenario lighting unchanged on `ApplyManualThermalModeOverrideAsync` (as required by Spec: pressing physical Mode key overrides thermal mode only, preserving Scenario lighting/refresh/WinLock!).
    - Call `_rgbAnimationEngine?.OnSystemSuspending()` in `HandleSystemSuspending()` and `_rgbAnimationEngine?.OnSystemResumed(currentAc)` (plus `ApplyLighting` via `ApplyScenarioCoreAsync`) on resume.

- [ ] **Step 1: Write failing tests in `RgbAnimationEngineTests.cs` and `TaskSchedulerAndIntegrationTests.cs`**

In `RgbAnimationEngineTests.cs`, include tests pinning Review Focus #1, #2, and #3 plus `ScenarioEngine` wiring:
- `ApplyLighting_HardwareStaticAndPulsar_UseWmiAndStopSoftwareCapture`.
- `SoftwareEffect_ModeLedFlashYield_HoldsFramesFor600MsAndForcesRepaintEvenIfFrameUnchanged` (Review Focus #1).
- `SoftwareEffect_LazyCaptureLifecycle_StartsAndStopsOnlyMatchingProviderAcrossSwitchesAndPauses` (Review Focus #2: audio, typing, screen capture start only when unpaused & matching effect active, stop on lock/display-off/battery/suspend/brightness-0/dispose).
- `SoftwareEffect_EcUnavailableAndBusErrors_PausesGracefullyAndHonorsExponentialBackoff` (Review Focus #3: EC unavailable pauses software cleanly while WMI Static/Pulsar still work; 1..3 consecutive EC errors honor `RecommendedBackoffDelay`).
- `ScenarioEngine_WithRgbEngine_PreservesLightingOnManualModeOverride_AndSyncsOnGameSwitchAndBattery`.

In `TaskSchedulerAndIntegrationTests.cs`, add `HeadlessIntegration_Milestone3RgbStreaming_CoordinatesScenarioSwitchModeLedYieldAndPauseResume` wiring `AppConfigStore`, `AcerGamingWmi`, `FastKeyboardRgbDriver` + `FakeIt5570EcClient`, `ModeLedDaemon`, `FanCurveEngine`, `WindowsKeyFilter`, `WindowsSessionDisplayWatcher` (fake watcher), and `RgbAnimationEngine` inside `ScenarioEngine` through game launch (`SoftwareEffect`) -> physical Mode key (`HardwareFlashTriggered(600 ms)` yield + forced EC repaint) -> session lock (capture stop + pause) -> unlock (capture resume) -> battery unplug (`PauseSoftwareOnBattery`) -> clean `Dispose()`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test PredatorHelper/PredatorHelper.sln --filter RgbAnimationEngineTests`
Expected: FAIL.

- [ ] **Step 3: Implement `RgbAnimationEngine` and wire optional `IRgbAnimationEngine` into `ScenarioEngine`**

- Keep locking clean: never invoke `FrameRendered`, `StateChanged`, `IAudioSpectrumProvider.Start/Stop`, `ITypingActivitySource.Start/Stop`, or `IScreenAmbientSampler.Start/Stop` if re-entrant events could deadlock — serialize engine transitions under `_sync`, snapshot callbacks/state outside `_sync`, and guard `Dispose()` against timer callbacks via `_loopGeneration` + `_disposed`.
- Ensure `ApplyLighting` in `ScenarioEngine.ApplyScenarioCoreAsync` runs only when `_suspended == 0`, checks `Volatile.Read(ref _suspended) != 0` afterward, and does NOT run in `ApplyManualThermalModeOverrideAsync`.

- [ ] **Step 4: Run full solution build and tests**

Run:
- `dotnet build PredatorHelper/PredatorHelper.sln --no-incremental`
- `dotnet test PredatorHelper/PredatorHelper.sln --no-build --verbosity normal`
Expected: Build succeeds with `0 Warning(s)`, `0 Error(s)`, and all Milestone 1 + Milestone 2 + Milestone 3 tests PASS.

- [ ] **Step 5: Commit**

```powershell
git add PredatorHelper/src/PredatorHelper.Core/Services/RgbAnimationEngine.cs PredatorHelper/src/PredatorHelper.Core/Services/ScenarioEngine.cs PredatorHelper/tests/PredatorHelper.Tests/Services/Rgb/RgbAnimationEngineTests.cs PredatorHelper/tests/PredatorHelper.Tests/Services/TaskSchedulerAndIntegrationTests.cs
git commit -m "feat: add RgbAnimationEngine and integrate software RGB lifecycle with ScenarioEngine"
```
