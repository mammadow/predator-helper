namespace PredatorHelper.Core.Hardware.System;

public enum HardwareSupportLevel
{
    /// <summary>Acer PHN16-71 with the BIOS everything was tested on.</summary>
    Supported,

    /// <summary>Acer PHN16-71 with a different BIOS. The EC layout is probably the same, but untested.</summary>
    UntestedBios,

    /// <summary>A different laptop. The EC registers PredatorHelper writes may mean something else here.</summary>
    Unsupported,

    /// <summary>The model could not be read, so PredatorHelper can't tell whether it is safe.</summary>
    Unknown,
}

public sealed record HardwareCompatibilityReport(
    HardwareSupportLevel Level,
    SystemIdentity? Identity,
    string? ReadError = null)
{
    /// <summary>Key stored in config when the user agrees to run on this hardware anyway.</summary>
    public string Id => Identity?.Id ?? "unknown";

    /// <summary>One-line description for logs and dialogs.</summary>
    public string Description => Identity?.ToString() ?? "unknown hardware";
}

/// <summary>Decides whether the machine is the one PredatorHelper was built and tested on.</summary>
public static class HardwareCompatibility
{
    public const string SupportedManufacturer = "Acer";
    public const string SupportedModel = "PHN16-71";
    public const string TestedBiosVersion = "V1.20";

    public static HardwareSupportLevel Classify(SystemIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        bool isAcer = identity.Manufacturer.Contains(SupportedManufacturer, StringComparison.OrdinalIgnoreCase);
        bool isSupportedModel = identity.Model.Contains(SupportedModel, StringComparison.OrdinalIgnoreCase);
        if (!isAcer || !isSupportedModel)
        {
            return HardwareSupportLevel.Unsupported;
        }

        return IsTestedBios(identity.BiosVersion)
            ? HardwareSupportLevel.Supported
            : HardwareSupportLevel.UntestedBios;
    }

    /// <summary>Reads the identity and classifies it. Never throws; a failed read gives <see cref="HardwareSupportLevel.Unknown"/>.</summary>
    public static HardwareCompatibilityReport Check(ISystemIdentityReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        HardwareResult<SystemIdentity> read;
        try
        {
            read = reader.Read();
        }
        catch (Exception ex)
        {
            return new HardwareCompatibilityReport(HardwareSupportLevel.Unknown, null, ex.Message);
        }

        if (!read.IsOk || read.Value is null)
        {
            return new HardwareCompatibilityReport(
                HardwareSupportLevel.Unknown,
                null,
                read.Message ?? read.Status.ToString());
        }

        SystemIdentity identity = read.Value;
        if (string.IsNullOrWhiteSpace(identity.Manufacturer) && string.IsNullOrWhiteSpace(identity.Model))
        {
            return new HardwareCompatibilityReport(
                HardwareSupportLevel.Unknown,
                identity,
                "The firmware reported no manufacturer or model.");
        }

        return new HardwareCompatibilityReport(Classify(identity), identity);
    }

    // Acer writes the version as "V1.20"; accept "1.20" too.
    private static bool IsTestedBios(string biosVersion) =>
        string.Equals(
            StripVersionPrefix(biosVersion),
            StripVersionPrefix(TestedBiosVersion),
            StringComparison.OrdinalIgnoreCase);

    private static string StripVersionPrefix(string version) => version.Trim().TrimStart('V', 'v');
}
