using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Core.Services;

public enum HardwareGateDecision
{
    Proceed,
    Exit,
}

public sealed record HardwareGateResult(
    HardwareCompatibilityReport Report,
    HardwareGateDecision Decision,
    bool Prompted,
    bool UsedRememberedChoice,
    string? SaveError = null);

/// <summary>
/// Startup check that runs before anything is applied to the firmware. On a machine other than the
/// tested PHN16-71 + BIOS it asks the user once whether to continue and remembers a "continue" in
/// <see cref="GlobalHardwareConfig.AcknowledgedHardwareId"/>. "Exit" is not remembered, so the next
/// launch asks again instead of quitting silently.
/// </summary>
public sealed class HardwareCompatibilityGate
{
    private readonly AppConfigStore _configStore;

    public HardwareCompatibilityGate(AppConfigStore configStore)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
    }

    /// <param name="report">Result of <see cref="HardwareCompatibility.Check"/>.</param>
    /// <param name="confirmContinue">Asks the user; returns true to continue anyway, false to exit.</param>
    public HardwareGateResult Evaluate(
        HardwareCompatibilityReport report,
        Func<HardwareCompatibilityReport, bool> confirmContinue)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(confirmContinue);

        if (report.Level == HardwareSupportLevel.Supported)
        {
            return new HardwareGateResult(report, HardwareGateDecision.Proceed, Prompted: false, UsedRememberedChoice: false);
        }

        AppConfig config = _configStore.Load().Config;
        if (string.Equals(config.Global.AcknowledgedHardwareId, report.Id, StringComparison.Ordinal))
        {
            return new HardwareGateResult(report, HardwareGateDecision.Proceed, Prompted: false, UsedRememberedChoice: true);
        }

        if (!confirmContinue(report))
        {
            return new HardwareGateResult(report, HardwareGateDecision.Exit, Prompted: true, UsedRememberedChoice: false);
        }

        AppConfig acknowledged = config with
        {
            Global = config.Global with { AcknowledgedHardwareId = report.Id },
        };
        HardwareResult saved = _configStore.Save(acknowledged);
        return new HardwareGateResult(
            report,
            HardwareGateDecision.Proceed,
            Prompted: true,
            UsedRememberedChoice: false,
            SaveError: saved.IsOk ? null : saved.Message ?? saved.Status.ToString());
    }
}
