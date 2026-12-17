using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

/// <summary>
/// Covers the GUI usability pass: fan choices, unsaved-edit protection, scenario editing,
/// confirmations, the RGB working copy, tray icon rendering and the simulated runtime.
/// </summary>
public sealed class GuiUsabilityTests
{
    // Opening the Monitor asks the host for a fresh reading on its timer thread. These tests check the first
    // render, so later updates are dropped instead of racing the asserts.
    private static void IgnoreBackgroundUpdates(Action update)
    {
    }

    [Fact]
    public void FanChoiceMap_MapsFirmwareModesAndFixedSpeedRoundTrip()
    {
        ScenarioProfile baseline = AppConfig.CreateDefault().Scenarios[0] with
        {
            FanMode = FanMode.Auto,
            CustomFanCurve = null,
            UseFixedFanSpeed = false,
        };

        Assert.Equal(FanChoice.Auto, FanChoiceMap.FromScenario(baseline));
        Assert.Equal(FanChoice.Max, FanChoiceMap.FromScenario(baseline with { FanMode = FanMode.Max }));

        // Custom without a curve can only mean fixed speeds.
        Assert.Equal(FanChoice.Fixed, FanChoiceMap.FromScenario(baseline with { FanMode = FanMode.Custom }));

        // Choosing "Curve" seeds a default curve so the editor never shows an empty chart.
        ScenarioProfile curve = FanChoiceMap.Apply(baseline, FanChoice.Curve);
        Assert.Equal(FanMode.Custom, curve.FanMode);
        Assert.False(curve.UseFixedFanSpeed);
        Assert.NotNull(curve.CustomFanCurve);
        Assert.Equal(FanChoice.Curve, FanChoiceMap.FromScenario(curve));

        // "Fixed" keeps the curve around (so switching back restores it) but flags fixed speeds.
        ScenarioProfile fixedSpeed = FanChoiceMap.Apply(curve, FanChoice.Fixed);
        Assert.Equal(FanMode.Custom, fixedSpeed.FanMode);
        Assert.True(fixedSpeed.UseFixedFanSpeed);
        Assert.Same(curve.CustomFanCurve, fixedSpeed.CustomFanCurve);
        Assert.Equal(FanChoice.Fixed, FanChoiceMap.FromScenario(fixedSpeed));
        Assert.Equal(FanChoice.Curve, FanChoiceMap.FromScenario(FanChoiceMap.Apply(fixedSpeed, FanChoice.Curve)));

        ScenarioProfile auto = FanChoiceMap.Apply(fixedSpeed, FanChoice.Auto);
        Assert.Equal(FanMode.Auto, auto.FanMode);
        Assert.False(auto.UseFixedFanSpeed);

        Assert.True(FanChoiceMap.TryParse("Custom", out FanChoice legacy));
        Assert.Equal(FanChoice.Curve, legacy);
        Assert.True(FanChoiceMap.TryParse(FanMode.Max, out FanChoice fromEnum));
        Assert.Equal(FanChoice.Max, fromEnum);
        Assert.True(FanChoiceMap.TryParse("fixed", out FanChoice fromString));
        Assert.Equal(FanChoice.Fixed, fromString);
        Assert.False(FanChoiceMap.TryParse("turbo-boost", out _));

        Assert.All(Enum.GetValues<FanChoice>(), c => Assert.False(string.IsNullOrWhiteSpace(FanChoiceMap.Describe(c))));
    }

    [Fact]
    public async Task FansGpuViewModel_FixedSpeedChoice_PersistsAndDrivesManualFanSpeeds()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new FansGpuViewModel(rig.Host);
        vm.SelectedFanChoice = FanChoice.Fixed;
        vm.ManualCpuPercent = 45;
        vm.ManualGpuPercent = 60;
        Assert.True(vm.IsFixedMode);
        Assert.True(vm.HasUnsavedChanges);

        Assert.True((await vm.SaveFansAsync()).IsOk);
        Assert.False(vm.HasUnsavedChanges);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        ScenarioProfile active = reloaded.Config.Scenarios.First(s => s.Id == reloaded.Config.ActiveBaseScenarioId);
        Assert.Equal(FanMode.Custom, active.FanMode);
        Assert.True(active.UseFixedFanSpeed);
        Assert.Equal(45, active.ManualCpuFanPercent);
        Assert.Equal(60, active.ManualGpuFanPercent);

        // The engine applies fixed speeds, not the stored curve.
        Assert.Equal(45, rig.GamingWmi.CpuManualPercent);
        Assert.Equal(60, rig.GamingWmi.GpuManualPercent);
    }

    [Fact]
    public async Task EditorViewModel_ExternalConfigChangeKeepsUnsavedEdits_AndRevertRestoresSavedValues()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new FansGpuViewModel(rig.Host);
        int savedHysteresis = vm.HysteresisC;
        int edited = savedHysteresis == 6 ? 7 : 6;

        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.RevertCommand.CanExecute(null));

        vm.HysteresisC = edited;
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.RevertCommand.CanExecute(null));

        // A change made elsewhere (popup, tray, Mode key) must not wipe the in-progress edit.
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { ShowModeOsd = !c.Global.ShowModeOsd } })).IsOk);
        Assert.Equal(edited, vm.HysteresisC);
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.HasExternalChanges);

        vm.RevertCommand.Execute(null);
        Assert.Equal(savedHysteresis, vm.HysteresisC);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.HasExternalChanges);

        // With nothing pending, outside changes reload silently.
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { ShowModeOsd = !c.Global.ShowModeOsd } })).IsOk);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.HasExternalChanges);
    }

    [Fact]
    public async Task ScenariosViewModel_RenameKeepsSelection_DeleteAsksFirst_AndDuplicateSkipsApps()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);
        int initialCount = vm.Scenarios.Count;
        Assert.True(initialCount >= 3);

        // Editing a field replaces the list item; the selection must stay on it.
        vm.SelectedScenarioIndex = 1;
        string selectedId = vm.Scenarios[1].Id;
        vm.ScenarioName = "Renamed";
        vm.AcMode = ThermalMode.Quiet;
        Assert.Equal(1, vm.SelectedScenarioIndex);
        Assert.Equal(selectedId, vm.Scenarios[1].Id);
        Assert.Equal("Renamed", vm.Scenarios[1].Name);
        Assert.Equal(ThermalMode.Quiet, vm.Scenarios[1].AcMode);
        Assert.True(vm.HasUnsavedChanges);

        // Delete goes through the confirmation callback; declining leaves everything in place.
        ConfirmationRequest? asked = null;
        vm.Confirm = request =>
        {
            asked = request;
            return false;
        };
        vm.DeleteSelectedScenarioCommand.Execute(null);
        Assert.NotNull(asked);
        Assert.True(asked!.IsDestructive);
        Assert.Contains("Renamed", asked.Message);
        Assert.Equal(initialCount, vm.Scenarios.Count);

        vm.Confirm = _ => true;
        vm.DeleteSelectedScenarioCommand.Execute(null);
        Assert.Equal(initialCount - 1, vm.Scenarios.Count);
        Assert.DoesNotContain(vm.Scenarios, s => s.Id == selectedId);
        Assert.True(vm.HasSelection);

        // Duplicate copies settings but not the linked apps (two scenarios can't own one game).
        vm.SelectedScenarioIndex = 0;
        vm.NewExecutableName = "eldenring.exe";
        vm.AddExecutableCommand.Execute(null);
        Assert.Contains("eldenring.exe", vm.LinkedExecutables);
        ScenarioProfile source = vm.Scenarios[0];

        vm.DuplicateScenarioCommand.Execute(null);
        ScenarioProfile copy = vm.Scenarios[vm.SelectedScenarioIndex];
        Assert.NotEqual(source.Id, copy.Id);
        Assert.NotEqual(source.Name, copy.Name);
        Assert.Equal(source.AcMode, copy.AcMode);
        Assert.Empty(copy.LinkedExecutables);

        // Linking an app that another scenario already owns warns instead of failing silently.
        vm.NewExecutableName = "eldenring.exe";
        vm.AddExecutableCommand.Execute(null);
        Assert.Equal(StatusKind.Warning, vm.StatusKind);
    }

    [Fact]
    public async Task ScenariosViewModel_UseNowActivatesSelection_AndRunningAppsHideSystemProcesses()
    {
        using var rig = new AppTestRig();
        rig.ProcessProvider.Running.Add("Cyberpunk2077.exe");
        rig.ProcessProvider.Running.Add("svchost.exe");
        rig.ProcessProvider.Running.Add("explorer.exe");
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);

        vm.RefreshRunningAppsCommand.Execute(null);
        Assert.Contains(vm.RunningApps, n => string.Equals(n, "cyberpunk2077.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.RunningApps, n => string.Equals(n, "svchost.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vm.RunningApps, n => string.Equals(n, "explorer.exe", StringComparison.OrdinalIgnoreCase));

        int target = Enumerable.Range(0, vm.Scenarios.Count)
            .First(i => !string.Equals(vm.Scenarios[i].Id, rig.Host.CurrentConfig.ActiveBaseScenarioId, StringComparison.OrdinalIgnoreCase));
        vm.SelectedScenarioIndex = target;
        string targetId = vm.Scenarios[target].Id;

        // Pending edits are saved before switching.
        vm.ScenarioName = "Tournament";
        Assert.True((await vm.UseSelectedScenarioNowAsync()).IsOk);

        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(targetId, rig.Host.CurrentConfig.ActiveBaseScenarioId, ignoreCase: true);
        Assert.Equal(targetId, vm.ActiveScenarioId, ignoreCase: true);
        Assert.Equal("Tournament", rig.ConfigStore.Load().Config.Scenarios.First(s => s.Id == targetId).Name);
    }

    [Fact]
    public async Task RgbStudioViewModel_ModeLedEditsSurviveTargetSwitches_AndZoneShortcutsWork()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);

        // Opens on the mode the laptop is in right now.
        Assert.Equal(rig.Host.ScenarioEngine.State.ActiveMode, vm.SelectedModeLedTarget);

        vm.SelectedModeLedTarget = ThermalMode.Eco;
        vm.ModeLedCode = 10;
        vm.SelectedModeLedTarget = ThermalMode.Turbo;
        vm.ModeLedCode = 20;
        Assert.True(vm.HasUnsavedChanges);

        // Switching back shows the unsaved Eco edit instead of reloading the saved value.
        vm.SelectedModeLedTarget = ThermalMode.Eco;
        Assert.Equal((byte)10, vm.ModeLedCode);

        vm.SetAllStaticZonesCommand.Execute("#00FF7F");
        Assert.Equal("#00FF7F", vm.StaticZone1Hex);
        Assert.Equal("#00FF7F", vm.StaticZone4Hex);
        vm.SetAllStaticZonesCommand.Execute("not-a-color");
        Assert.Equal("#00FF7F", vm.StaticZone2Hex);

        vm.StaticZone1Hex = "#123456";
        vm.CopyZone1ToAllCommand.Execute(null);
        Assert.Equal("#123456", vm.StaticZone2Hex);
        Assert.Equal("#123456", vm.StaticZone3Hex);
        Assert.Equal("#123456", vm.StaticZone4Hex);

        // One save writes every pending Mode LED rule.
        Assert.True(await vm.SaveAllAsync());
        Assert.False(vm.HasUnsavedChanges);
        AppConfig saved = rig.ConfigStore.Load().Config;
        Assert.Equal((byte)10, saved.Global.ModeLedRules[ThermalMode.Eco].PresetCode);
        Assert.Equal((byte)20, saved.Global.ModeLedRules[ThermalMode.Turbo].PresetCode);
    }

    [Fact]
    public async Task AcerServicesViewModel_DecliningConfirmationLeavesServicesRunning()
    {
        using var rig = new AppTestRig();
        rig.ServiceBackend.AddService("AASSvc", ServiceGroup.AcerBloatware, state: "Running", startType: "auto");
        await rig.InitializeAsync();

        using var vm = new AcerServicesViewModel(
            rig.Host,
            Path.Combine(rig.TempDir, "acer-backup.json"),
            Path.Combine(rig.TempDir, "inpoutx64.sys.bak"));

        Assert.True(vm.HasConflictingServices);

        ConfirmationRequest? asked = null;
        vm.Confirm = request =>
        {
            asked = request;
            return false;
        };

        vm.DisableBloatwareCommand.Execute(null);
        Assert.NotNull(asked);
        Assert.True(asked!.IsDestructive);
        Assert.Equal("Running", rig.ServiceBackend.Services["AASSvc"].State);
        Assert.Equal("auto", rig.ServiceBackend.Services["AASSvc"].StartType);
        Assert.False(vm.HasServiceBackup);
    }

    [Fact]
    public async Task MonitoringViewModel_ShowsBatteryRateInSignedWatts()
    {
        using (var chargingRig = new AppTestRig())
        {
            chargingRig.BatteryTelemetryValue = new BatteryTelemetry(82, true, 90090, 84210, 6.5, 143, 18400, 0);
            await chargingRig.InitializeAsync();
            using var charging = new MonitoringViewModel(chargingRig.Host, marshalToUi: IgnoreBackgroundUpdates);
            Assert.Equal("+18.4 W", charging.BatteryRateText);
            Assert.Equal("Plugged in", charging.BatteryAcText);
        }

        using var rig = new AppTestRig();
        rig.BatteryTelemetryValue = new BatteryTelemetry(64, false, 90090, 84210, 6.5, 143, 0, 23750);
        await rig.InitializeAsync();
        using var discharging = new MonitoringViewModel(rig.Host, marshalToUi: IgnoreBackgroundUpdates);
        Assert.Equal("−23.8 W", discharging.BatteryRateText);
        Assert.Equal("On battery", discharging.BatteryAcText);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void TrayIcon_RendersCrispModeColoredFanAtEverySize(int size)
    {
        foreach (ThermalMode mode in new[] { ThermalMode.Eco, ThermalMode.Quiet, ThermalMode.Balanced, ThermalMode.Performance, ThermalMode.Turbo })
        {
            uint[] pixels = TrayIconHost.RenderModeIconPixels(mode, size);
            Assert.Equal(size * size, pixels.Length);

            // The corners lie between the blades and stay fully transparent; the hub in the middle is solid.
            Assert.Equal(0u, pixels[0]);
            Assert.Equal(0u, pixels[size - 1]);
            Assert.Equal(0u, pixels[(size - 1) * size]);
            Assert.Equal(0u, pixels[(size * size) - 1]);
            Assert.Equal(0xFFu, pixels[((size / 2) * size) + (size / 2)] >> 24);

            // The whole fan is the mode color, only its edges anti-aliased, on a transparent background.
            uint modeRgb = ModeVisuals.GetArgb(mode) & 0x00FFFFFF;
            Assert.All(pixels.Where(p => p != 0), p => Assert.Equal(modeRgb, p & 0x00FFFFFF));
            int solid = pixels.Count(p => p >> 24 == 0xFF);
            Assert.InRange(solid, size * size / 4, size * size * 3 / 5);
        }

        Assert.NotEqual(
            TrayIconHost.RenderModeIconPixels(ThermalMode.Eco, size),
            TrayIconHost.RenderModeIconPixels(ThermalMode.Turbo, size));
    }

    [Theory]
    [InlineData(24)]
    [InlineData(48)]
    public void TrayIcon_FanHasSixBladesWithGapsBetweenThem(int size)
    {
        uint[] pixels = TrayIconHost.RenderModeIconPixels(ThermalMode.Balanced, size);

        // Going once round a circle through the middle of the blades, the fan is entered and left six times.
        int changes = 0;
        bool? wasInside = null;
        bool firstInside = false;
        for (int step = 0; step < 720; step++)
        {
            double angle = step * Math.PI / 360;
            int x = (int)((size / 2.0) + (Math.Cos(angle) * size * 0.32));
            int y = (int)((size / 2.0) + (Math.Sin(angle) * size * 0.32));
            bool inside = pixels[(y * size) + x] >> 24 >= 0x80;
            if (wasInside is null)
            {
                firstInside = inside;
            }
            else if (inside != wasInside)
            {
                changes++;
            }

            wasInside = inside;
        }

        if (wasInside != firstInside)
        {
            changes++;
        }

        Assert.Equal(12, changes);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void TrayIcon_OnLightTaskbar_WhiteFanGetsADarkEdge(int size)
    {
        uint[] plain = TrayIconHost.RenderModeIconPixels(ThermalMode.Quiet, size);
        uint[] outlined = TrayIconHost.RenderModeIconPixels(ThermalMode.Quiet, size, lightTaskbar: true);

        // On a dark taskbar the white fan needs no edge: every pixel is white, only the alpha varies.
        Assert.All(plain.Where(p => p != 0), p => Assert.Equal(0xFFFFFFu, p & 0x00FFFFFF));

        // On a light one it keeps its white body and gains a dark edge, still inside the icon's corners.
        Assert.Equal(0u, outlined[0]);
        Assert.Equal(0u, outlined[(size * size) - 1]);
        int white = outlined.Count(p => p == 0xFFFFFFFF);
        int dark = outlined.Count(p => p >> 24 >= 0x80 && ((p >> 16) & 0xFF) < 0x40 && ((p >> 8) & 0xFF) < 0x40 && (p & 0xFF) < 0x40);
        Assert.True(white >= size * size / 10, $"{white} white pixels at {size} px");
        Assert.True(dark >= size * 2, $"{dark} dark edge pixels at {size} px");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(null, false)]
    [InlineData("1", false)]
    public void TrayIcon_FollowsTheSystemLightThemeValue(object? value, bool light) =>
        Assert.Equal(light, TrayIconHost.IsLightTheme(value));

    [Fact]
    public async Task SimulatedRuntime_InitializesInsideSandboxOnly()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), "PredatorHelperSimTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using (AppRuntimeHost host = AppRuntimeHost.CreateSimulated(sandbox))
            {
                Assert.True(host.IsSimulated);
                Assert.StartsWith(sandbox, host.ServiceBackupJsonPath, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith(sandbox, host.InpoutBackupPath, StringComparison.OrdinalIgnoreCase);

                Assert.True((await host.InitializeAsync()).IsOk);
                Assert.NotEmpty(host.CurrentConfig.Scenarios);

                // Mode switching works end-to-end against simulated firmware.
                Assert.True((await host.ScenarioEngine.ApplyManualThermalModeOverrideAsync(ThermalMode.Turbo)).IsOk);
                Assert.Equal(ThermalMode.Turbo, host.ScenarioEngine.State.ActiveMode);

                using var popup = new MainPopupViewModel(host);
                Assert.True(popup.IsSimulated);

                // Saved settings land in the sandbox, never in the real %LocalAppData% config.
                Assert.True((await host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { ShowModeOsd = false } })).IsOk);
            }

            Assert.True(File.Exists(Path.Combine(sandbox, "config.json")));
        }
        finally
        {
            try
            {
                Directory.Delete(sandbox, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task ScenariosSave_KeepsFanChangesMadeElsewhereWhileEditing()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);
        int gamingIndex = vm.Scenarios.ToList().FindIndex(s => s.Id == "gaming");
        vm.SelectedScenarioIndex = gamingIndex;
        vm.ScenarioName = "Gaming (renamed)";
        Assert.True(vm.HasUnsavedChanges);

        // Meanwhile the popup / Fans window switches Gaming to Max fans.
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with
        {
            Scenarios = c.Scenarios.Select(s => s.Id == "gaming" ? s with { FanMode = FanMode.Max } : s).ToList(),
        })).IsOk);
        Assert.True(vm.HasExternalChanges);

        Assert.True((await vm.SaveAsync()).IsOk);
        ScenarioProfile saved = rig.ConfigStore.Load().Config.Scenarios.First(s => s.Id == "gaming");
        Assert.Equal("Gaming (renamed)", saved.Name);
        Assert.Equal(FanMode.Max, saved.FanMode);
    }

    [Fact]
    public async Task FansEditor_SavesToTheScenarioBeingEdited_WhenAGameSwitchesTheActiveScenario()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with
        {
            Scenarios = c.Scenarios.Select(s => s.Id == "gaming" ? s with { LinkedExecutables = ["game.exe"] } : s).ToList(),
        })).IsOk);

        using var vm = new FansGpuViewModel(rig.Host);
        string editedId = rig.Host.ScenarioEngine.State.ActiveScenarioId;
        Assert.NotEqual("gaming", editedId);
        int gamingHysteresisBefore = rig.Host.CurrentConfig.Scenarios.First(s => s.Id == "gaming").CustomFanCurve?.HysteresisC ?? -1;
        int edited = vm.HysteresisC == 9 ? 8 : 9;
        vm.HysteresisC = edited;

        // A linked game starts while the edit is pending.
        rig.ProcessProvider.Running.Add("game.exe");
        Assert.True((await rig.Host.ScenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("gaming", rig.Host.ScenarioEngine.State.ActiveScenarioId);
        Assert.Equal(edited, vm.HysteresisC);

        Assert.True(await vm.SaveAllAsync());
        AppConfig saved = rig.ConfigStore.Load().Config;
        Assert.Equal(edited, saved.Scenarios.First(s => s.Id == editedId).CustomFanCurve!.HysteresisC);
        Assert.Equal(gamingHysteresisBefore, saved.Scenarios.First(s => s.Id == "gaming").CustomFanCurve?.HysteresisC ?? -1);

        // With nothing pending, the editor now follows the game's scenario.
        rig.ProcessProvider.Running.Clear();
        Assert.True((await rig.Host.ScenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        rig.ProcessProvider.Running.Add("game.exe");
        Assert.True((await rig.Host.ScenarioEngine.EvaluateRunningProcessesAsync()).IsOk);
        Assert.Equal("Gaming", vm.EditingScenarioName);

        // "Use now" explains that the running game keeps its scenario.
        using var scenarios = new ScenariosViewModel(rig.Host);
        scenarios.SelectedScenarioIndex = scenarios.Scenarios.ToList().FindIndex(s => s.Id == "quiet");
        Assert.True((await scenarios.UseSelectedScenarioNowAsync()).IsOk);
        Assert.Equal(StatusKind.Warning, scenarios.StatusKind);
        Assert.Equal("gaming", rig.Host.ScenarioEngine.State.ActiveScenarioId);
    }

    [Fact]
    public void FixedFanChoice_NeverAppliesSpeedsBelowTheSafetyFloor()
    {
        ScenarioProfile silent = AppConfig.CreateDefault().Scenarios[0] with { ManualCpuFanPercent = 0, ManualGpuFanPercent = 5 };
        ScenarioProfile fixedSpeed = FanChoiceMap.Apply(silent, FanChoice.Fixed);
        Assert.Equal(FanCurveEngine.MinFixedFanPercent, fixedSpeed.ManualCpuFanPercent);
        Assert.Equal(FanCurveEngine.MinFixedFanPercent, fixedSpeed.ManualGpuFanPercent);
    }

    [Fact]
    public async Task FixedFanSpeeds_FromOldConfigs_AreRaisedToTheSafetyFloorWhenApplied()
    {
        AppConfig cfg = AppConfig.CreateDefault();
        cfg = cfg with
        {
            Scenarios = cfg.Scenarios.Select(s => s.Id == cfg.ActiveBaseScenarioId
                ? s with { FanMode = FanMode.Custom, UseFixedFanSpeed = true, ManualCpuFanPercent = 0, ManualGpuFanPercent = 10 }
                : s).ToList(),
        };

        using var rig = new AppTestRig(cfg);
        await rig.InitializeAsync();
        Assert.Equal(FanCurveEngine.MinFixedFanPercent, rig.GamingWmi.CpuManualPercent);
        Assert.Equal(FanCurveEngine.MinFixedFanPercent, rig.GamingWmi.GpuManualPercent);
    }

    [Fact]
    public async Task RgbStudio_PreviewShowsUnsavedStaticColors_ThenFollowsTheKeyboardAgain()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new RgbStudioViewModel(rig.Host);
        vm.SelectedLayer = KeyboardLightingLayer.HardwareStatic;
        vm.SetAllStaticZonesCommand.Execute("#FF0000");
        Assert.True(vm.IsPreviewingEdits);
        Assert.True(RgbColor.TryParseHex("#FF0000", out RgbColor red));
        Assert.Equal(red, vm.PreviewZones.Zone1);
        Assert.Equal(red, vm.PreviewZones.Zone4);

        vm.StaticZone2Hex = "#0000FF";
        Assert.True(RgbColor.TryParseHex("#0000FF", out RgbColor blue));
        Assert.Equal(blue, vm.PreviewZones.Zone2);

        Assert.True(await vm.SaveAllAsync());
        Assert.False(vm.IsPreviewingEdits);
    }
}
