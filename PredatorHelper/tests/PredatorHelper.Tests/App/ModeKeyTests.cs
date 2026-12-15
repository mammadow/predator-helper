using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

/// <summary>The Mode key setting (PredatorSense's "Mode switch key behavior") from config to key press.</summary>
public sealed class ModeKeyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static AppConfig ConfigWith(ModeKeyBehavior behavior)
    {
        AppConfig config = AppConfig.CreateDefault();
        return config with { Global = config.Global with { ModeKeyBehavior = behavior } };
    }

    [Fact]
    public async Task Press_WithAcersServicesStopped_CyclesToTheNextMode()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        Assert.Equal(1, rig.ModeKey.StartCalls);
        Assert.Equal(ThermalMode.Balanced, rig.Host.ScenarioEngine.State.ActiveMode);

        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Performance, rig.Host.ScenarioEngine.State.ActiveMode);
        Assert.Equal(ThermalMode.Performance, rig.GamingWmi.CurrentMode);

        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Turbo, rig.GamingWmi.CurrentMode);
    }

    [Fact]
    public async Task Press_FromTheKeyEvent_ReachesTheScenarioEngine()
    {
        using var rig = new AppTestRig(ConfigWith(ModeKeyBehavior.TurboToggle));
        await rig.InitializeAsync();
        int callsBefore = rig.GamingWmi.SetModeCalls.Count;

        rig.ModeKey.Press();

        var wait = Stopwatch.StartNew();
        while (rig.Host.ScenarioEngine.State.ActiveMode != ThermalMode.Turbo && wait.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }

        Assert.Equal(ThermalMode.Turbo, rig.Host.ScenarioEngine.State.ActiveMode);
        Assert.Equal([ThermalMode.Turbo], rig.GamingWmi.SetModeCalls.Skip(callsBefore));
    }

    [Fact]
    public async Task Press_WhileAcersServicesHandleTheKey_LeavesTheModeToThem()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.AcerHandlesModeKey = true;
        int callsBefore = rig.GamingWmi.SetModeCalls.Count;

        Assert.False(await rig.Host.HandleModeKeyPressAsync());

        Assert.Equal(callsBefore, rig.GamingWmi.SetModeCalls.Count);
        Assert.Equal(ThermalMode.Balanced, rig.Host.ScenarioEngine.State.ActiveMode);
    }

    [Fact]
    public async Task TurboToggle_GoesToTurboAndBack_AndOnBatteryUsesPerformance()
    {
        using var rig = new AppTestRig(ConfigWith(ModeKeyBehavior.TurboToggle));
        await rig.InitializeAsync();

        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Turbo, rig.GamingWmi.CurrentMode);
        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Balanced, rig.GamingWmi.CurrentMode);

        Assert.True((await rig.Host.ScenarioEngine.HandlePowerSourceChangedAsync(false)).IsOk);
        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Performance, rig.GamingWmi.CurrentMode);
        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Balanced, rig.GamingWmi.CurrentMode);
    }

    [Fact]
    public void Dispose_StopsListeningToTheKey()
    {
        var rig = new AppTestRig();
        rig.Dispose();

        Assert.True(rig.ModeKey.Disposed);
        rig.ModeKey.Press();
    }

    [Fact]
    public async Task ScenariosWindow_LoadsEditsAndSavesTheModeKeyBehavior()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);
        Assert.Equal(ModeKeyBehavior.CycleModes, vm.ModeKeyBehavior);
        Assert.Equal(["Mode Cycle Switching", "Turbo On/Off"], vm.ModeKeyBehaviorOptions.Select(o => o.Label));
        Assert.Equal(string.Empty, vm.ModeKeyNote);
        Assert.False(vm.HasUnsavedChanges);

        vm.ModeKeyBehavior = ModeKeyBehavior.TurboToggle;
        Assert.True(vm.HasUnsavedChanges);
        Assert.True((await vm.SaveAsync()).IsOk);

        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(ModeKeyBehavior.TurboToggle, rig.Host.CurrentConfig.Global.ModeKeyBehavior);
        Assert.Equal(ModeKeyBehavior.TurboToggle, rig.ConfigStore.Load().Config.Global.ModeKeyBehavior);

        // The key now follows the saved choice.
        Assert.True(await rig.Host.HandleModeKeyPressAsync());
        Assert.Equal(ThermalMode.Turbo, rig.GamingWmi.CurrentMode);
    }

    [Fact]
    public async Task ScenariosWindow_SaysWhenAcersServicesHandleTheKey()
    {
        using var rig = new AppTestRig(ConfigWith(ModeKeyBehavior.TurboToggle));
        rig.AcerHandlesModeKey = true;
        await rig.InitializeAsync();

        using var vm = new ScenariosViewModel(rig.Host);

        Assert.Equal(ModeKeyBehavior.TurboToggle, vm.ModeKeyBehavior);
        Assert.Contains("PredatorSense", vm.ModeKeyNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Config_WithoutTheField_LoadsAsModeCycleSwitching()
    {
        string dir = Path.Combine(Path.GetTempPath(), "PredatorHelperModeKey_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "config.json");
            JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), JsonOptions))!;
            Assert.True(root["Global"]!.AsObject().Remove(nameof(GlobalHardwareConfig.ModeKeyBehavior)));
            File.WriteAllText(path, root.ToJsonString(JsonOptions));

            ConfigLoadResult loaded = new AppConfigStore(path).Load();

            Assert.False(loaded.RecoveredFromCorruption);
            Assert.Equal(ModeKeyBehavior.CycleModes, loaded.Config.Global.ModeKeyBehavior);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("\"TurboToggle\"", ModeKeyBehavior.TurboToggle)]
    [InlineData("\"CycleModes\"", ModeKeyBehavior.CycleModes)]
    [InlineData("1", ModeKeyBehavior.TurboToggle)]
    [InlineData("7", ModeKeyBehavior.CycleModes)]
    public void Config_ReadsTheStoredBehavior_AndFallsBackForUnknownNumbers(string json, ModeKeyBehavior expected)
    {
        string dir = Path.Combine(Path.GetTempPath(), "PredatorHelperModeKey_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "config.json");
            JsonNode root = JsonNode.Parse(JsonSerializer.Serialize(AppConfig.CreateDefault(), JsonOptions))!;
            root["Global"]![nameof(GlobalHardwareConfig.ModeKeyBehavior)] = JsonNode.Parse(json);
            File.WriteAllText(path, root.ToJsonString(JsonOptions));

            ConfigLoadResult loaded = new AppConfigStore(path).Load();

            Assert.False(loaded.RecoveredFromCorruption);
            Assert.Equal(expected, loaded.Config.Global.ModeKeyBehavior);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
