using System.Text.Json.Nodes;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Hardware.System;

/// <summary>
/// Startup hardware check. Every test uses <see cref="FakeSystemIdentityReader"/>; nothing here may
/// construct <see cref="WmiSystemIdentityReader"/> or otherwise reach real WMI.
/// </summary>
public sealed class HardwareCompatibilityTests : IDisposable
{
    private static readonly SystemIdentity TestedPhn1671 = new("Acer", "Predator PHN16-71", "V1.20");
    private static readonly SystemIdentity NewerBiosPhn1671 = new("Acer", "Predator PHN16-71", "V1.23");
    private static readonly SystemIdentity OtherAcer = new("Acer", "Predator PHN16-72", "V1.05");

    private readonly string _tempDir;
    private readonly string _configPath;

    public HardwareCompatibilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PredatorHelperHwCheckTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }

    // ---- Classification ----

    [Theory]
    [InlineData("Acer", "Predator PHN16-71", "V1.20")]
    [InlineData("ACER", "predator phn16-71", "v1.20")]
    [InlineData(" Acer ", "PHN16-71", " 1.20 ")]
    public void Classify_TestedModelAndBios_IsSupported(string manufacturer, string model, string bios)
    {
        Assert.Equal(
            HardwareSupportLevel.Supported,
            HardwareCompatibility.Classify(new SystemIdentity(manufacturer, model, bios)));
    }

    [Theory]
    [InlineData("V1.23")]
    [InlineData("V1.05")]
    [InlineData("V1.2")]
    [InlineData("")]
    public void Classify_Phn1671WithOtherBios_IsUntestedBios(string bios)
    {
        Assert.Equal(
            HardwareSupportLevel.UntestedBios,
            HardwareCompatibility.Classify(new SystemIdentity("Acer", "Predator PHN16-71", bios)));
    }

    [Theory]
    [InlineData("Acer", "Predator PHN16-72", "V1.20")]
    [InlineData("Acer", "Predator PH18-71", "V1.20")]
    [InlineData("Acer", "Nitro AN515-58", "V1.20")]
    [InlineData("Dell Inc.", "PHN16-71", "V1.20")]
    [InlineData("LENOVO", "82WK", "KWCN38WW")]
    public void Classify_OtherModelOrVendor_IsUnsupported(string manufacturer, string model, string bios)
    {
        Assert.Equal(
            HardwareSupportLevel.Unsupported,
            HardwareCompatibility.Classify(new SystemIdentity(manufacturer, model, bios)));
    }

    [Fact]
    public void Check_ReaderFails_IsUnknownWithReason()
    {
        var reader = FakeSystemIdentityReader.Failing(HardwareStatus.AccessDenied, "WMI access denied");

        HardwareCompatibilityReport report = HardwareCompatibility.Check(reader);

        Assert.Equal(HardwareSupportLevel.Unknown, report.Level);
        Assert.Null(report.Identity);
        Assert.Equal("WMI access denied", report.ReadError);
        Assert.Equal(1, reader.ReadCount);
    }

    [Fact]
    public void Check_ReaderThrows_IsUnknownInsteadOfCrashing()
    {
        var reader = FakeSystemIdentityReader.Throwing(new InvalidOperationException("boom"));

        HardwareCompatibilityReport report = HardwareCompatibility.Check(reader);

        Assert.Equal(HardwareSupportLevel.Unknown, report.Level);
        Assert.Equal("boom", report.ReadError);
    }

    [Fact]
    public void Check_BlankManufacturerAndModel_IsUnknown()
    {
        HardwareCompatibilityReport report = HardwareCompatibility.Check(
            FakeSystemIdentityReader.Returning(new SystemIdentity("", " ", "V1.20")));

        Assert.Equal(HardwareSupportLevel.Unknown, report.Level);
    }

    [Fact]
    public void Check_ReadsIdentityAndClassifies()
    {
        Assert.Equal(
            HardwareSupportLevel.Supported,
            HardwareCompatibility.Check(FakeSystemIdentityReader.Returning(TestedPhn1671)).Level);
        Assert.Equal(
            HardwareSupportLevel.UntestedBios,
            HardwareCompatibility.Check(FakeSystemIdentityReader.Returning(NewerBiosPhn1671)).Level);
        Assert.Equal(
            HardwareSupportLevel.Unsupported,
            HardwareCompatibility.Check(FakeSystemIdentityReader.Returning(OtherAcer)).Level);
    }

    [Fact]
    public void SystemIdentity_Id_ChangesWithBiosVersion()
    {
        Assert.NotEqual(TestedPhn1671.Id, NewerBiosPhn1671.Id);
        Assert.Equal(TestedPhn1671.Id, new SystemIdentity(" Acer", "Predator PHN16-71 ", "V1.20").Id);
    }

    // ---- Startup gate and remembered choice ----

    [Fact]
    public void Gate_SupportedHardware_ProceedsWithoutPromptingOrTouchingConfig()
    {
        var prompt = new RecordingPrompt(answer: false);
        var gate = new HardwareCompatibilityGate(new AppConfigStore(_configPath));

        HardwareGateResult result = gate.Evaluate(Report(TestedPhn1671), prompt.Ask);

        Assert.Equal(HardwareGateDecision.Proceed, result.Decision);
        Assert.False(result.Prompted);
        Assert.Equal(0, prompt.Calls);
        Assert.False(File.Exists(_configPath));
    }

    [Fact]
    public void Gate_UnsupportedModel_UserExits_ExitsAndRemembersNothing()
    {
        var store = new AppConfigStore(_configPath);
        var prompt = new RecordingPrompt(answer: false);

        HardwareGateResult result = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), prompt.Ask);

        Assert.Equal(HardwareGateDecision.Exit, result.Decision);
        Assert.True(result.Prompted);
        Assert.Equal(1, prompt.Calls);
        Assert.Equal(HardwareSupportLevel.Unsupported, prompt.LastReport!.Level);
        Assert.False(File.Exists(_configPath));

        // Exit is not remembered: the next launch asks again rather than quitting silently.
        var secondPrompt = new RecordingPrompt(answer: false);
        HardwareGateResult second = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), secondPrompt.Ask);
        Assert.True(second.Prompted);
        Assert.Equal(1, secondPrompt.Calls);
    }

    [Fact]
    public void Gate_UnsupportedModel_UserContinues_RemembersChoiceAndDoesNotAskAgain()
    {
        var store = new AppConfigStore(_configPath);
        var prompt = new RecordingPrompt(answer: true);

        HardwareGateResult first = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), prompt.Ask);

        Assert.Equal(HardwareGateDecision.Proceed, first.Decision);
        Assert.True(first.Prompted);
        Assert.Null(first.SaveError);
        Assert.Equal(OtherAcer.Id, store.Load().Config.Global.AcknowledgedHardwareId);

        var secondPrompt = new RecordingPrompt(answer: false);
        HardwareGateResult second = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), secondPrompt.Ask);

        Assert.Equal(HardwareGateDecision.Proceed, second.Decision);
        Assert.False(second.Prompted);
        Assert.True(second.UsedRememberedChoice);
        Assert.Equal(0, secondPrompt.Calls);
    }

    [Fact]
    public void Gate_RememberedChoice_IsPerModelAndBios()
    {
        var store = new AppConfigStore(_configPath);
        _ = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), new RecordingPrompt(answer: true).Ask);

        // Same model after a BIOS update: asked again.
        var updatedBios = OtherAcer with { BiosVersion = "V1.09" };
        var biosPrompt = new RecordingPrompt(answer: true);
        HardwareGateResult afterBiosUpdate = new HardwareCompatibilityGate(store).Evaluate(Report(updatedBios), biosPrompt.Ask);
        Assert.True(afterBiosUpdate.Prompted);
        Assert.Equal(1, biosPrompt.Calls);
        Assert.Equal(updatedBios.Id, store.Load().Config.Global.AcknowledgedHardwareId);

        // A different model: asked again.
        var otherModel = new SystemIdentity("Acer", "Predator PH18-71", "V1.05");
        var modelPrompt = new RecordingPrompt(answer: false);
        HardwareGateResult differentModel = new HardwareCompatibilityGate(store).Evaluate(Report(otherModel), modelPrompt.Ask);
        Assert.Equal(HardwareGateDecision.Exit, differentModel.Decision);
        Assert.Equal(1, modelPrompt.Calls);
    }

    [Fact]
    public void Gate_UntestedBios_PromptsOnceAndRemembers()
    {
        var store = new AppConfigStore(_configPath);
        var prompt = new RecordingPrompt(answer: true);

        HardwareGateResult first = new HardwareCompatibilityGate(store).Evaluate(Report(NewerBiosPhn1671), prompt.Ask);
        HardwareGateResult second = new HardwareCompatibilityGate(store).Evaluate(Report(NewerBiosPhn1671), prompt.Ask);

        Assert.Equal(HardwareSupportLevel.UntestedBios, prompt.LastReport!.Level);
        Assert.Equal(1, prompt.Calls);
        Assert.Equal(HardwareGateDecision.Proceed, first.Decision);
        Assert.True(second.UsedRememberedChoice);
    }

    [Fact]
    public void Gate_UnknownHardware_PromptsAndRemembers()
    {
        var store = new AppConfigStore(_configPath);
        HardwareCompatibilityReport unknown = HardwareCompatibility.Check(
            FakeSystemIdentityReader.Failing(HardwareStatus.Unavailable, "WMI unavailable"));
        var prompt = new RecordingPrompt(answer: true);

        _ = new HardwareCompatibilityGate(store).Evaluate(unknown, prompt.Ask);
        HardwareGateResult second = new HardwareCompatibilityGate(store).Evaluate(unknown, prompt.Ask);

        Assert.Equal(1, prompt.Calls);
        Assert.True(second.UsedRememberedChoice);
    }

    [Fact]
    public void Gate_SavingTheChoice_KeepsTheUsersOtherSettings()
    {
        var store = new AppConfigStore(_configPath);
        AppConfig custom = AppConfig.CreateDefault() with { ActiveBaseScenarioId = "gaming" };
        custom = custom with { Global = custom.Global with { BatteryChargeLimit80 = true, ShowModeOsd = false } };
        Assert.True(store.Save(custom).IsOk);

        _ = new HardwareCompatibilityGate(store).Evaluate(Report(OtherAcer), new RecordingPrompt(answer: true).Ask);

        AppConfig reloaded = store.Load().Config;
        Assert.Equal("gaming", reloaded.ActiveBaseScenarioId);
        Assert.True(reloaded.Global.BatteryChargeLimit80);
        Assert.False(reloaded.Global.ShowModeOsd);
        Assert.Equal(OtherAcer.Id, reloaded.Global.AcknowledgedHardwareId);
    }

    [Fact]
    public void Config_WithoutAcknowledgement_LoadsAsNull()
    {
        // Configs written before this feature have no AcknowledgedHardwareId.
        var store = new AppConfigStore(_configPath);
        Assert.True(store.Save(AppConfig.CreateDefault()).IsOk);
        JsonNode root = JsonNode.Parse(File.ReadAllText(_configPath))!;
        JsonObject global = root["Global"]!.AsObject();
        Assert.True(global.Remove("AcknowledgedHardwareId"));
        File.WriteAllText(_configPath, root.ToJsonString());

        ConfigLoadResult loaded = store.Load();
        Assert.False(loaded.RecoveredFromCorruption);
        Assert.Null(loaded.Config.Global.AcknowledgedHardwareId);
    }

    // ---- Dialog wording ----

    [Fact]
    public void Warning_UnsupportedModel_DefaultsToExitAndOffersContinueAtOwnRisk()
    {
        HardwareWarningPrompt prompt = HardwareWarning.Create(Report(OtherAcer));

        Assert.True(prompt.ExitIsDefault);
        Assert.True(prompt.IsDestructive);
        Assert.Equal("Exit", prompt.ExitLabel);
        Assert.Equal("Continue at my own risk", prompt.ContinueLabel);
        Assert.Contains("PHN16-72", prompt.Message, StringComparison.Ordinal);
        Assert.Contains("EC layout may differ", prompt.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Warning_UntestedBios_IsSofter()
    {
        HardwareWarningPrompt prompt = HardwareWarning.Create(Report(NewerBiosPhn1671));

        Assert.False(prompt.ExitIsDefault);
        Assert.False(prompt.IsDestructive);
        Assert.Contains("V1.23", prompt.Message, StringComparison.Ordinal);
        Assert.Contains(HardwareCompatibility.TestedBiosVersion, prompt.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Warning_UnknownHardware_DefaultsToExit()
    {
        HardwareWarningPrompt prompt = HardwareWarning.Create(
            new HardwareCompatibilityReport(HardwareSupportLevel.Unknown, null, "WMI unavailable"));

        Assert.True(prompt.ExitIsDefault);
        Assert.Contains("WMI unavailable", prompt.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Warning_SupportedHardware_HasNoPrompt()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => HardwareWarning.Create(Report(TestedPhn1671)));
    }

    [Fact]
    public void StartupLogText_IncludesModelBiosAndLevel()
    {
        Assert.Equal(
            "Acer Predator PHN16-71 (BIOS V1.20) [supported]",
            HardwareWarning.DescribeForLog(Report(TestedPhn1671)));
        Assert.Equal(
            "Acer Predator PHN16-71 (BIOS V1.23) [untested BIOS]",
            HardwareWarning.DescribeForLog(Report(NewerBiosPhn1671)));
    }

    private static HardwareCompatibilityReport Report(SystemIdentity identity) =>
        HardwareCompatibility.Check(FakeSystemIdentityReader.Returning(identity));

    private sealed class RecordingPrompt(bool answer)
    {
        public int Calls { get; private set; }

        public HardwareCompatibilityReport? LastReport { get; private set; }

        public bool Ask(HardwareCompatibilityReport report)
        {
            Calls++;
            LastReport = report;
            return answer;
        }
    }
}

internal sealed class FakeSystemIdentityReader : ISystemIdentityReader
{
    private readonly Func<HardwareResult<SystemIdentity>> _read;

    private FakeSystemIdentityReader(Func<HardwareResult<SystemIdentity>> read) => _read = read;

    public int ReadCount { get; private set; }

    public static FakeSystemIdentityReader Returning(SystemIdentity identity) =>
        new(() => HardwareResult<SystemIdentity>.Ok(identity));

    public static FakeSystemIdentityReader Failing(HardwareStatus status, string message) =>
        new(() => HardwareResult<SystemIdentity>.Fail(status, message));

    public static FakeSystemIdentityReader Throwing(Exception ex) =>
        new(() => throw ex);

    public HardwareResult<SystemIdentity> Read()
    {
        ReadCount++;
        return _read();
    }
}
