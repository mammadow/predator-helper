using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.App;

/// <summary>The read-only BIOS and updates card in the Monitoring window.</summary>
public sealed class LiveUpdateTests
{
    private sealed class FakeReader(HardwareResult<FirmwareInfo> result) : IFirmwareInfoReader
    {
        public int Reads { get; private set; }

        public HardwareResult<FirmwareInfo> Read()
        {
            Reads++;
            return result;
        }
    }

    [Theory]
    [InlineData("20240517000000.000000+000", 2024, 5, 17)]
    [InlineData("20231231", 2023, 12, 31)]
    public void ParseCimDate_ReadsTheDatePart(string value, int year, int month, int day)
    {
        Assert.Equal(new DateOnly(year, month, day), WmiFirmwareInfoReader.ParseCimDate(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2024")]
    [InlineData("20241340000000.000000+000")]
    [InlineData("not a date")]
    public void ParseCimDate_ReturnsNull_ForAnythingElse(string? value)
    {
        Assert.Null(WmiFirmwareInfoReader.ParseCimDate(value));
    }

    [Fact]
    public async Task Card_ShowsTheModelAndBios_WithoutANote_OnTheTestedBios()
    {
        var reader = new FakeReader(HardwareResult<FirmwareInfo>.Ok(
            new FirmwareInfo(" Predator PHN16-71 ", "Insyde Corp.", "V1.20", new DateOnly(2024, 5, 17))));
        var card = new LiveUpdateViewModel(reader, marshalToUi: a => a());
        Assert.Equal("Reading…", card.BiosText);

        await card.LoadAsync();

        Assert.Equal(1, reader.Reads);
        Assert.Equal("Predator PHN16-71", card.ModelText);
        Assert.Equal("V1.20 (2024-05-17) · Insyde Corp.", card.BiosText);
        Assert.Equal(string.Empty, card.BiosNote);
    }

    [Fact]
    public void Card_SaysSo_WhenTheBiosIsNotTheTestedOne()
    {
        var card = new LiveUpdateViewModel(UnavailableFirmwareInfoReader.Instance, marshalToUi: a => a());

        card.Apply(HardwareResult<FirmwareInfo>.Ok(new FirmwareInfo("Predator PHN16-71", "", "V1.23", null)));

        Assert.Equal("V1.23", card.BiosText);
        Assert.Contains("tested with BIOS V1.20", card.BiosNote);
    }

    [Fact]
    public async Task Card_ExplainsAFailedRead()
    {
        var card = new LiveUpdateViewModel(UnavailableFirmwareInfoReader.Instance, marshalToUi: a => a());

        await card.LoadAsync();

        Assert.Equal("Unknown", card.BiosText);
        Assert.Equal("The BIOS version wasn't read.", card.BiosNote);
    }

    [Fact]
    public void Buttons_OpenAcersSupportSite_AndWindowsUpdatePages()
    {
        var urls = new List<string>();
        var pages = new List<string>();
        var card = new LiveUpdateViewModel(
            UnavailableFirmwareInfoReader.Instance,
            marshalToUi: a => a(),
            openUrl: u => { urls.Add(u); return true; },
            openSettings: p => { pages.Add(p); return true; });

        card.OpenAcerSupportCommand.Execute(null);
        card.OpenOptionalUpdatesCommand.Execute(null);
        card.OpenWindowsUpdateCommand.Execute(null);

        Assert.Equal(["https://www.acer.com/support"], urls);
        Assert.Equal(["windowsupdate-optionalupdates", "windowsupdate"], pages);
        Assert.All(pages, p => Assert.Contains(p, PredatorHelper.App.Infrastructure.ShellLauncher.SettingsPages));
    }

    [Fact]
    public void ShellLauncher_OpensOnlyTheListedSettingsPages()
    {
        Assert.False(PredatorHelper.App.Infrastructure.ShellLauncher.TryOpenSettings("privacy-webcam"));
        Assert.False(PredatorHelper.App.Infrastructure.ShellLauncher.TryOpenSettings("windowsupdate & calc"));
    }
}
