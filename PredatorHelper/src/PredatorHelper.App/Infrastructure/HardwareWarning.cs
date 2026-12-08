using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.App.Infrastructure;

/// <summary>Text and button setup for the startup hardware warning.</summary>
public sealed record HardwareWarningPrompt(
    string Title,
    string Message,
    string ContinueLabel,
    string ExitLabel,
    bool ExitIsDefault,
    bool IsDestructive);

public static class HardwareWarning
{
    private const string BuiltFor = "Acer Predator Helios Neo 16 (" + HardwareCompatibility.SupportedModel + ")";

    private const string EcRisk =
        "PredatorHelper writes directly to the embedded controller (EC) that runs the fans, keyboard and " +
        "power modes. On other laptops the EC layout may differ, so those writes can change the wrong " +
        "settings.";

    private const string NothingChangedYet = "Nothing has been changed yet.";

    public static HardwareWarningPrompt Create(HardwareCompatibilityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        return report.Level switch
        {
            HardwareSupportLevel.UntestedBios => new HardwareWarningPrompt(
                Title: "Untested BIOS version",
                Message:
                    $"This {HardwareCompatibility.SupportedModel} runs BIOS {report.Identity?.BiosVersion.Trim()}. " +
                    $"PredatorHelper was only tested with BIOS {HardwareCompatibility.TestedBiosVersion}. " +
                    "BIOS updates rarely move the EC registers it uses, but this version hasn't been checked.\n\n" +
                    $"{NothingChangedYet} If you continue, you won't be asked again for this BIOS version.",
                ContinueLabel: "Continue",
                ExitLabel: "Exit",
                ExitIsDefault: false,
                IsDestructive: false),

            HardwareSupportLevel.Unsupported => new HardwareWarningPrompt(
                Title: "This laptop isn't supported",
                Message:
                    $"PredatorHelper was built for the {BuiltFor}. This laptop reports itself as {report.Description}.\n\n" +
                    $"{EcRisk}\n\n" +
                    $"{NothingChangedYet} If you continue, you won't be asked again on this model and BIOS.",
                ContinueLabel: "Continue at my own risk",
                ExitLabel: "Exit",
                ExitIsDefault: true,
                IsDestructive: true),

            HardwareSupportLevel.Unknown => new HardwareWarningPrompt(
                Title: "Couldn't identify this laptop",
                Message:
                    "PredatorHelper couldn't read the laptop model" +
                    (string.IsNullOrWhiteSpace(report.ReadError) ? string.Empty : $" ({report.ReadError.Trim()})") +
                    $", so it can't check that this is the {BuiltFor} it was built for.\n\n" +
                    $"{EcRisk}\n\n" +
                    $"{NothingChangedYet} If you continue, you won't be asked again.",
                ContinueLabel: "Continue at my own risk",
                ExitLabel: "Exit",
                ExitIsDefault: true,
                IsDestructive: true),

            _ => throw new ArgumentOutOfRangeException(
                nameof(report),
                report.Level,
                "Supported hardware needs no warning."),
        };
    }

    /// <summary>Short label for the startup log line.</summary>
    public static string DescribeForLog(HardwareCompatibilityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        return report.Level switch
        {
            HardwareSupportLevel.Supported => $"{report.Description} [supported]",
            HardwareSupportLevel.UntestedBios => $"{report.Description} [untested BIOS]",
            HardwareSupportLevel.Unsupported => $"{report.Description} [unsupported model]",
            _ => $"{report.Description} [model unreadable: {report.ReadError ?? "no details"}]",
        };
    }
}
