using System.Text.Json;

namespace PredatorHelper.Tests.App;

/// <summary>
/// The Start with Windows task runs PredatorHelper elevated in the user's environment, which any
/// program the user runs can change. Release builds must ignore DOTNET_STARTUP_HOOKS so a user-set
/// hook can't load into that elevated process; Debug keeps hooks for Hot Reload and dotnet watch.
/// </summary>
public sealed class ElevatedStartupHardeningTests
{
    private const string StartupHookSwitch = "System.StartupHookProvider.IsSupported";

    [Fact]
    public void AppRuntimeConfig_DisablesStartupHooksOutsideDebug()
    {
        // Referencing the app project copies its runtimeconfig.json next to the test assembly.
        string path = Path.Combine(AppContext.BaseDirectory, "PredatorHelper.runtimeconfig.json");
        Assert.True(File.Exists(path), $"Expected the app's runtimeconfig at {path}");

        using JsonDocument config = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement options = config.RootElement.GetProperty("runtimeOptions");
        bool hasSwitch = options.TryGetProperty("configProperties", out JsonElement properties)
            && properties.TryGetProperty(StartupHookSwitch, out _);

#if DEBUG
        Assert.False(hasSwitch, $"Debug builds should leave {StartupHookSwitch} unset so Hot Reload keeps working.");
#else
        Assert.True(hasSwitch, $"Release builds must set {StartupHookSwitch} in PredatorHelper.runtimeconfig.json.");
        Assert.Equal(JsonValueKind.False, properties.GetProperty(StartupHookSwitch).ValueKind);
#endif
    }
}
