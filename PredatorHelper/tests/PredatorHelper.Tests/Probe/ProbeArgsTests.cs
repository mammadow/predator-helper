using PredatorHelper.Core.Hardware;
using PredatorHelper.Probe;

namespace PredatorHelper.Tests.Probe;

public class ProbeArgsTests
{
    [Fact]
    public void Parse_DefaultsToReadOnly()
    {
        var res = ProbeArgs.Parse([]);
        Assert.True(res.IsOk);
        Assert.Equal(ProbeCommand.ReadOnly, res.Value!.Command);
        Assert.False(res.Value.ConfirmedWrite);
        Assert.Null(res.Value.JsonOutPath);
    }

    [Fact]
    public void Parse_ReadOnly_SupportsOptionalJsonOutput()
    {
        var res = ProbeArgs.Parse(["readonly", "--json", "probe-output.json"]);
        Assert.True(res.IsOk);
        Assert.Equal(ProbeCommand.ReadOnly, res.Value!.Command);
        Assert.Equal("probe-output.json", res.Value.JsonOutPath);
    }

    [Fact]
    public void Parse_ReadOnly_MissingJsonPathFails()
    {
        var res = ProbeArgs.Parse(["readonly", "--json"]);
        Assert.Equal(HardwareStatus.InvalidArgument, res.Status);
    }

    [Fact]
    public void Parse_Hotkeys_DefaultsTo15SecondsAndAcceptsOverride()
    {
        var def = ProbeArgs.Parse(["hotkeys"]);
        Assert.True(def.IsOk);
        Assert.Equal(ProbeCommand.Hotkeys, def.Value!.Command);
        Assert.Equal(15, def.Value.DurationSeconds);

        var custom = ProbeArgs.Parse(["hotkeys", "30"]);
        Assert.True(custom.IsOk);
        Assert.Equal(ProbeCommand.Hotkeys, custom.Value!.Command);
        Assert.Equal(30, custom.Value.DurationSeconds);

        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["hotkeys", "0"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["hotkeys", "-5"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["hotkeys", "abc"]).Status);
    }

    [Fact]
    public void Parse_DiffMisc_DefaultsTo15SecondsAndDoesNotRequireYes()
    {
        var def = ProbeArgs.Parse(["diff-misc"]);
        Assert.True(def.IsOk);
        Assert.Equal(ProbeCommand.DiffMisc, def.Value!.Command);
        Assert.False(def.Value.ConfirmedWrite);
        Assert.Equal(15, def.Value.DurationSeconds);

        var custom = ProbeArgs.Parse(["diff-misc", "10"]);
        Assert.True(custom.IsOk);
        Assert.Equal(ProbeCommand.DiffMisc, custom.Value!.Command);
        Assert.False(custom.Value.ConfirmedWrite);
        Assert.Equal(10, custom.Value.DurationSeconds);

        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["diff-misc", "0"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["diff-misc", "-5"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["diff-misc", "abc"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["diff-misc", "10", "extra"]).Status);
    }

    [Theory]
    [InlineData("test-fan", ProbeCommand.TestFan)]
    [InlineData("test-battery", ProbeCommand.TestBattery)]
    [InlineData("test-nvapi-oc", ProbeCommand.TestNvapiOc)]
    [InlineData("test-ec-rgb", ProbeCommand.TestEcRgb)]
    public void Parse_WriteCommandsRequireYesFlag(string cmd, ProbeCommand expectedCommand)
    {
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse([cmd]).Status);
        var ok = ProbeArgs.Parse([cmd, "--yes"]);
        Assert.True(ok.IsOk);
        Assert.Equal(expectedCommand, ok.Value!.Command);
        Assert.True(ok.Value.ConfirmedWrite);
    }

    [Fact]
    public void Parse_TestMisc_ParsesHexIdAndValue()
    {
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["test-misc", "0x0B", "0x01"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["test-misc", "0x0B", "--yes"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["test-misc", "0x100", "0x01", "--yes"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["test-misc", "ZZ", "0x01", "--yes"]).Status);

        var ok = ProbeArgs.Parse(["test-misc", "0x0B", "0x01", "--yes"]);
        Assert.True(ok.IsOk);
        Assert.Equal(ProbeCommand.TestMisc, ok.Value!.Command);
        Assert.True(ok.Value.ConfirmedWrite);
        Assert.Equal((byte)0x0B, ok.Value.MiscId);
        Assert.Equal((byte)0x01, ok.Value.MiscValue);
    }

    [Fact]
    public void Parse_UnknownCommandOrExtraArgs_ReturnsInvalidArgument()
    {
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["unknown-cmd"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["test-fan", "--yes", "extra"]).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, ProbeArgs.Parse(["readonly", "--bogus"]).Status);
    }

    [Fact]
    public void Parse_NullArgs_ReturnsInvalidArgument()
    {
        HardwareResult<ProbeOptions> res = ProbeArgs.Parse(null!);
        Assert.False(res.IsOk);
        Assert.Equal(HardwareStatus.InvalidArgument, res.Status);
    }

    [Theory]
    [InlineData("hotkeys")]
    [InlineData("diff-misc")]
    [InlineData("test-fan", "--yes")]
    [InlineData("test-battery", "--yes")]
    [InlineData("test-nvapi-oc", "--yes")]
    [InlineData("test-ec-rgb", "--yes")]
    [InlineData("test-misc", "0x0B", "0x01", "--yes")]
    public void Parse_JsonOptionRejectedOnNonReadOnlyCommands(params string[] baseArgs)
    {
        string[] fullArgs = [.. baseArgs, "--json", "out.json"];
        HardwareResult<ProbeOptions> res = ProbeArgs.Parse(fullArgs);
        Assert.False(res.IsOk);
        Assert.Equal(HardwareStatus.InvalidArgument, res.Status);
    }

    [Fact]
    public void IsHelpRequested_DoesNotInterceptJsonFilenameHelp_AndMatchesHelpFlags()
    {
        Assert.False(ProbeArgs.IsHelpRequested(["readonly", "--json", "help"]));
        Assert.False(ProbeArgs.IsHelpRequested([]));
        Assert.False(ProbeArgs.IsHelpRequested(null));

        Assert.True(ProbeArgs.IsHelpRequested(["help"]));
        Assert.True(ProbeArgs.IsHelpRequested(["HELP"]));
        Assert.True(ProbeArgs.IsHelpRequested(["-h"]));
        Assert.True(ProbeArgs.IsHelpRequested(["--help"]));
        Assert.True(ProbeArgs.IsHelpRequested(["readonly", "--help"]));
    }
}
