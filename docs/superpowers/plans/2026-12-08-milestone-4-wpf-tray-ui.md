# PredatorHelper Milestone 4 — WPF Tray App, Studio Windows, & Bloatware Migration Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use `executing-plans` or `subagent-driven-development` to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the compact `.NET 10` WPF system-tray application (`PredatorHelper.App`), on-demand studio windows (Fans & GPU OC, RGB Studio, Scenarios & Hotkeys, Monitoring & Health, Acer Services & Bloatware Cleanup), click-through OSD toast, and safe `inpoutx64.sys` kernel driver recovery so every PHN16-71 hardware control can be verified and Acer's background stack disabled cleanly.

**Architecture:** `PredatorHelper.App` is a UI-thin pure WPF executable (`UseWPF=true`, no WinForms dependency, zero third-party NuGet packages) anchored by a Win32 `Shell_NotifyIconW` tray host and single-instance wakeup IPC (`Local\PredatorHelper_SingleInstance` + `Local\PredatorHelper_ShowPopupEvent`). `AppRuntimeHost` composes Milestone 1–3 `PredatorHelper.Core` services with clean constructor seams and guarantees emergency BIOS `Auto` fan + gamma + hook restoration on exit/crash, while ViewModels hold all testable logic and `WindowCoordinator` creates and dereferences secondary windows on demand to keep idle tray RAM minimal (~15–30 MB).

**Tech Stack:** C# / .NET 10 (`net10.0-windows`, `UseWPF=true`), Win32 `Shell_NotifyIconW` / `HwndSource` / `advapi32.dll` SCM `CreateServiceW`, MVVM ViewModels, `xUnit`. Zero third-party NuGet dependencies.

**Spec:** `docs/superpowers/specs/2026-12-07-predator-helper-design.md`

## Global Constraints

- Target hardware: Acer Predator Helios Neo 16 (`PHN16-71`), BIOS `V1.20`, Core i9-13900HX, RTX 4070 Laptop GPU + Intel UHD, 2560x1600 @ 60/165 Hz, ITE `IT5570E` EC (`0x5570`).
- Physical Predator key confirmed live: `MakeCode = 0x0075`, `Flags = 0x0002` (`RiKeyE0`), `VKey = 0x00FF`.
- `PredatorHelper.Core.csproj` keeps ONLY `System.Management` (`11.0.0`) and `System.ServiceProcess.ServiceController` (`11.0.0`); `PredatorHelper.App.csproj` adds ZERO NuGet packages and sets `<UseWPF>true</UseWPF>` (no `<UseWindowsForms>true</UseWindowsForms>`).
- Tray icon uses Win32 `Shell_NotifyIconW` (`TrayIconHost.cs`); secondary windows instantiate only on click and clear references on `Closed`.
- CPU package watts render as `N/A (user-mode)` (strictly no `WinRing0` / MSR driver).
- Optional third-party services (`AcerARTAIMMXService`, `AcerARTAIMMXDriverService`, `AcerPixyService`, `DtsApo4Service`, `Killer Network Service`, `KAPSService`, `KNDBWM`) stay strictly separate from `AcerServiceManager.DisableAcerBloatware`.
- No live WPF message pumps, SCM mutations, WMI writes, EC writes, or OS hooks run during `dotnet test`.
- Keep existing `predator_i2ec.c`, `acer_gkbd/`, `windows/`, and `README.md` untouched; keep all git commits strictly local.

## Review Focus

1. **Exit, crash, and session-end safety:** `AppRuntimeHost` restores BIOS `FanMode.Auto`, display gamma ramp, stock Mode-LED (when `RestoreStockModeLedOnExit == true`), and tears down `WindowsKeyFilter`, `RawInputHotkeyListener`, and `RgbAnimationEngine` capture sources on normal exit, session end, or unhandled dispatcher/domain exceptions (pinned in Task 1).
2. **Calibration-safe startup:** `AppRuntimeHost` polls `BatteryCalibrationController.PollStatus()` before calling `ScenarioEngine.ApplyConfigAsync` at launch so an active firmware calibration cycle is not disrupted by re-applying `BatteryChargeLimit80` (pinned in Task 1).
3. **AC/DC Turbo guard & conflict banner:** Main popup disables `Turbo` on battery with `"AC required"` tooltip and surfaces the Acer conflict banner iff `AcerServiceManager.HasConflictingAcerServicesRunning()` returns true (pinned in Task 2).
4. **Curve editor bounds & per-mode GPU OC isolation:** Curve editor clamps points (`5..8` points, `30..100 C`, `0..100%`), keeps temperatures non-decreasing, and isolates GPU OC edits to the selected `ThermalMode` within `[-200..250]` / `[-500..500]` MHz (pinned in Task 3).
5. **Reversible Acer migration & `inpoutx64` recovery:** `Stop & Disable All` writes `%LocalAppData%\PredatorHelper\service-backup.json` first and disables only `AcerBloatwareServices`; `inpoutx64` backup/re-register uses `%ProgramData%\PredatorHelper\drivers\inpoutx64.sys` and SCM `SERVICE_KERNEL_DRIVER` behind `IServiceControlBackend` (pinned in Tasks 1 & 6).

---

## File Structure

```text
PredatorHelper/
  PredatorHelper.sln                                        # modify: register PredatorHelper.App
  src/
    PredatorHelper.Core/Hardware/System/
      IServiceControlBackend.cs                             # modify: RegisterKernelDriverService
      WindowsServiceControlBackend.cs                       # modify: SCM CreateServiceW + OpenSCManagerW
      AcerServiceManager.cs                                 # modify: default backup paths & RestoreAndRegisterInpoutDriver
    PredatorHelper.App/
      PredatorHelper.App.csproj                             # create
      app.manifest                                          # create
      App.xaml / App.xaml.cs                                # create
      Themes/DarkTheme.xaml                                 # create
      Infrastructure/
        ViewModelBase.cs                                    # create
        RelayCommand.cs                                     # create
        SingleInstanceGuard.cs                              # create
        TrayIconHost.cs                                     # create
      Services/
        AppRuntimeHost.cs                                   # create
        WindowCoordinator.cs                                # create
      ViewModels/
        MainPopupViewModel.cs                               # create
        FanCurveEditorLogic.cs                              # create
        FansGpuViewModel.cs                                 # create
        RgbStudioViewModel.cs                               # create
        ScenariosViewModel.cs                               # create
        MonitoringViewModel.cs                              # create
        AcerServicesViewModel.cs                            # create
      Views/
        PopupWindow.xaml / .xaml.cs                         # create
        OsdToastWindow.xaml / .xaml.cs                      # create
        FansGpuWindow.xaml / .xaml.cs                       # create
        RgbStudioWindow.xaml / .xaml.cs                     # create
        ScenariosWindow.xaml / .xaml.cs                     # create
        MonitoringWindow.xaml / .xaml.cs                    # create
        AcerServicesWindow.xaml / .xaml.cs                  # create
  tests/
    PredatorHelper.Tests/
      PredatorHelper.Tests.csproj                           # modify: UseWPF=true + reference App
      Hardware/System/AcerServiceManagerTests.cs            # modify: driver restore/registration tests
      App/
        AppBootstrapAndServiceRecoveryTests.cs              # create
        MainPopupViewModelTests.cs                          # create
        FansGpuViewModelTests.cs                            # create
        RgbStudioViewModelTests.cs                          # create
        ScenariosAndMonitoringViewModelTests.cs             # create
        AcerServicesViewModelTests.cs                       # create
```

---

### Task 1: Core `inpoutx64` Recovery + `PredatorHelper.App` Scaffold & `AppRuntimeHost`

**Files:**
- Modify: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/IServiceControlBackend.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/WindowsServiceControlBackend.cs`
- Modify: `PredatorHelper/src/PredatorHelper.Core/Hardware/System/AcerServiceManager.cs`
- Modify: `PredatorHelper/PredatorHelper.sln`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/PredatorHelper.Tests.csproj`
- Modify: `PredatorHelper/tests/PredatorHelper.Tests/Hardware/System/AcerServiceManagerTests.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/*` (`csproj`, `app.manifest`, `App.xaml*`, `DarkTheme.xaml`, `ViewModelBase.cs`, `RelayCommand.cs`, `SingleInstanceGuard.cs`, `TrayIconHost.cs`, `AppRuntimeHost.cs`)
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/AppBootstrapAndServiceRecoveryTests.cs`

**Interfaces:**
- Produces:
  - `IServiceControlBackend.RegisterKernelDriverService(string serviceName, string driverPath)` (`HardwareResult`)
  - `AcerServiceManager.DefaultBackupJsonPath`, `DefaultInpoutBackupPath`, `RestoreAndRegisterInpoutDriver(string backupPath)`
  - `SingleInstanceGuard`, `TrayIconHost`, `ViewModelBase`, `RelayCommand`, `AppRuntimeHost`

- [ ] **Step 1:** Write failing tests in `AcerServiceManagerTests.cs` and `AppBootstrapAndServiceRecoveryTests.cs` (pinning Review Focus #1, #2, #5).
- [ ] **Step 2:** Verify RED (`dotnet test --filter "AcerServiceManagerTests|AppBootstrapAndServiceRecoveryTests"`).
- [ ] **Step 3:** Implement Core `inpoutx64` SCM registration + `PredatorHelper.App` project scaffold, theme, MVVM base, Win32 tray host, single-instance guard, and `AppRuntimeHost`.
- [ ] **Step 4:** Build (`--no-incremental`) + run full test suite (`--blame-hang-timeout 30s`), expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add inpoutx64 driver recovery and PredatorHelper.App WPF tray scaffold`).

---

### Task 2: Compact Main Tray Popup & Click-Through OSD Toast

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/MainPopupViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/PopupWindow.xaml` & `.xaml.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/OsdToastWindow.xaml` & `.xaml.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/MainPopupViewModelTests.cs`

- [ ] **Step 1:** Write failing tests in `MainPopupViewModelTests.cs` (pinning Review Focus #3: conflict banner, DC Turbo disable, mode/fan/refresh/BlueLight/battery-limit/lighting/auto-start persistence).
- [ ] **Step 2:** Verify RED.
- [ ] **Step 3:** Implement `MainPopupViewModel`, ~420x620 work-area-anchored `PopupWindow` (`Esc`/deactivate auto-close), and click-through `OsdToastWindow` (`1.5 s` auto-hide, `WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`).
- [ ] **Step 4:** Build & run full test suite, expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add compact main tray popup and click-through OSD toast`).

---

### Task 3: Fans & GPU OC Secondary Window

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/FanCurveEditorLogic.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/FansGpuViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/FansGpuWindow.xaml` & `.xaml.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/FansGpuViewModelTests.cs`

- [ ] **Step 1:** Write failing tests in `FansGpuViewModelTests.cs` (pinning Review Focus #4: `5..8` point bounds, `30..100 C` / `0..100%` clamping, non-decreasing sort, per-mode GPU OC isolation within NVAPI bounds).
- [ ] **Step 2:** Verify RED.
- [ ] **Step 3:** Implement `FanCurveEditorLogic`, `FansGpuViewModel`, and `FansGpuWindow` (interactive CPU/GPU curve canvases, live temp markers, hysteresis slider, 95°C/86°C emergency notice, manual sliders, per-mode OC inputs).
- [ ] **Step 4:** Build & run full test suite, expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add Fans and GPU OC secondary window with draggable curve editor`).

---

### Task 4: RGB Studio Secondary Window & Live 4-Zone Preview

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/RgbStudioViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/RgbStudioWindow.xaml` & `.xaml.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/RgbStudioViewModelTests.cs`

- [ ] **Step 1:** Write failing tests in `RgbStudioViewModelTests.cs` (live 4-zone preview sync, Hardware Static & Pulsar tab, 10 Software effects + timeline keyframe add/remove, Mode-LED 128-entry palette & named presets, EC unavailable badge).
- [ ] **Step 2:** Verify RED.
- [ ] **Step 3:** Implement `RgbStudioViewModel` and `RgbStudioWindow` with live 4-zone + Mode button preview and 3 tabs (Hardware, Software Effects + Custom Timeline, Mode-Button LED).
- [ ] **Step 4:** Build & run full test suite, expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add RGB Studio window with live 4-zone preview and timeline editor`).

---

### Task 5: Scenarios & Hotkeys Window + Monitoring & Health Window

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/ScenariosViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/ScenariosWindow.xaml` & `.xaml.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/MonitoringViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/MonitoringWindow.xaml` & `.xaml.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/ScenariosAndMonitoringViewModelTests.cs`

- [ ] **Step 1:** Write failing tests in `ScenariosAndMonitoringViewModelTests.cs` (scenario CRUD keeping `>= 1` scenario, priority reorder, `.exe` trigger add/remove, OSD & Predator key readout `0x0075/E0`, monitoring telemetry + `N/A (user-mode)` CPU watts, sparkline math, battery wear/calibration lifecycle, NVMe SMART cards).
- [ ] **Step 2:** Verify RED.
- [ ] **Step 3:** Implement `ScenariosViewModel`, `ScenariosWindow`, `MonitoringViewModel`, and `MonitoringWindow`.
- [ ] **Step 4:** Build & run full test suite, expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add Scenarios and Monitoring secondary windows`).

---

### Task 6: Acer Services & Bloatware Cleanup Window + Full Window Lifecycle Wiring

**Files:**
- Create: `PredatorHelper/src/PredatorHelper.App/ViewModels/AcerServicesViewModel.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Views/AcerServicesWindow.xaml` & `.xaml.cs`
- Create: `PredatorHelper/src/PredatorHelper.App/Services/WindowCoordinator.cs`
- Modify: `PredatorHelper/src/PredatorHelper.App/App.xaml` & `.xaml.cs`
- Test: `PredatorHelper/tests/PredatorHelper.Tests/App/AcerServicesViewModelTests.cs`

- [ ] **Step 1:** Write failing tests in `AcerServicesViewModelTests.cs` (pinning Review Focus #5: Acer bloatware stop/disable + backup, restore original state, `inpoutx64` backup + re-register, optional third-party toggles isolated from bloatware kill-switch).
- [ ] **Step 2:** Verify RED.
- [ ] **Step 3:** Implement `AcerServicesViewModel`, `AcerServicesWindow`, `WindowCoordinator` (on-demand secondary window factory/cleanup on close), and full `App.xaml.cs` startup/tray/hotkey/OSD/exception lifecycle wiring.
- [ ] **Step 4:** Build Debug & Release (`--no-incremental`), run full test suite (`--blame-hang-timeout 30s`), expect PASS with 0 warnings/errors.
- [ ] **Step 5:** Commit locally (`feat: add Acer Services migration window and complete WPF app wiring`).
