using System.Runtime.CompilerServices;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.Tests;

/// <summary>Keeps test runs out of the real app log in %LocalAppData%\PredatorHelper\logs.</summary>
internal static class TestLogRedirect
{
#pragma warning disable CA2255 // A module initializer is the only hook that runs before every test in this assembly.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize() =>
        CrashLog.LogDirectory = Path.Combine(Path.GetTempPath(), "PredatorHelperTests", "logs");
}
