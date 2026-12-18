using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.Hardware;

public class KeyboardColorCorrectionTests
{
    private static readonly KeyboardColorProfile Profile = KeyboardColorProfile.Phn1671;

    [Theory]
    [InlineData(0xFF, 0xFF, 0xFF, 0xFF, 0xB7, 0x70)] // white -> the measured neutral white
    [InlineData(0x00, 0x00, 0x00, 0x00, 0x00, 0x00)] // black stays black
    [InlineData(0x80, 0x80, 0x80, 0x3D, 0x2C, 0x1B)] // mid grey follows the tone curve
    [InlineData(0x40, 0x40, 0x40, 0x10, 0x0C, 0x07)]
    [InlineData(0xFF, 0x00, 0x00, 0xFF, 0x00, 0x00)] // primaries keep their hue
    [InlineData(0x00, 0xFF, 0x00, 0x00, 0xB7, 0x00)]
    [InlineData(0x00, 0x00, 0xFF, 0x00, 0x00, 0x70)]
    [InlineData(0xFF, 0x80, 0x00, 0xFF, 0x2C, 0x00)] // orange needs far less green than its sRGB value
    public void Correct_MapsRequestedColorsToMeasuredDrive(byte r, byte g, byte b, byte er, byte eg, byte eb)
    {
        Assert.Equal(new RgbColor(er, eg, eb), KeyboardColorCorrection.Correct(new RgbColor(r, g, b), Profile));
    }

    [Fact]
    public void Correct_IsMonotonicInEveryChannel()
    {
        RgbColor previous = KeyboardColorCorrection.Correct(new RgbColor(0, 0, 0), Profile);
        for (int v = 1; v <= 255; v++)
        {
            RgbColor current = KeyboardColorCorrection.Correct(new RgbColor((byte)v, (byte)v, (byte)v), Profile);
            Assert.True(current.R >= previous.R && current.G >= previous.G && current.B >= previous.B, $"Drop at {v}.");
            Assert.True(current.R <= Profile.NeutralWhite.R && current.G <= Profile.NeutralWhite.G && current.B <= Profile.NeutralWhite.B);
            previous = current;
        }
    }

    [Fact]
    public void Correct_Zones_CorrectsEveryZoneAndKeepsBrightness()
    {
        var zones = new KeyboardZones(
            new RgbColor(0xFF, 0xFF, 0xFF),
            new RgbColor(0x80, 0x80, 0x80),
            new RgbColor(0xFF, 0x00, 0x00),
            new RgbColor(0x00, 0x00, 0x00),
            42);

        KeyboardZones corrected = KeyboardColorCorrection.Correct(zones, Profile);

        Assert.Equal(new RgbColor(0xFF, 0xB7, 0x70), corrected.Zone1);
        Assert.Equal(new RgbColor(0x3D, 0x2C, 0x1B), corrected.Zone2);
        Assert.Equal(new RgbColor(0xFF, 0x00, 0x00), corrected.Zone3);
        Assert.Equal(new RgbColor(0x00, 0x00, 0x00), corrected.Zone4);
        Assert.Equal(42, corrected.Brightness);
    }

    [Theory]
    [InlineData(0xFF, 0xFF, 0xFF)]
    [InlineData(0x80, 0x40, 0xC8)]
    [InlineData(0x12, 0x34, 0x56)]
    [InlineData(0xFF, 0x80, 0x00)]
    [InlineData(0x00, 0xAE, 0xC7)]
    public void PreviewCorrected_AtFullBrightness_ShowsTheRequestedColor(byte r, byte g, byte b)
    {
        RgbColor preview = KeyboardColorCorrection.PreviewCorrected(new RgbColor(r, g, b), 100, Profile);

        Assert.InRange(preview.R, r - 1, r + 1);
        Assert.InRange(preview.G, g - 1, g + 1);
        Assert.InRange(preview.B, b - 1, b + 1);
    }

    [Fact]
    public void PreviewCorrected_DimsAlongTheToneCurveAndStaysNeutral()
    {
        Assert.Equal(new RgbColor(173, 173, 173), KeyboardColorCorrection.PreviewCorrected(new RgbColor(255, 255, 255), 50, Profile));
        Assert.Equal(default, KeyboardColorCorrection.PreviewCorrected(new RgbColor(255, 255, 255), 0, Profile));
    }

    [Theory]
    [InlineData(0xFF, 0xFF, 0xFF, 100, 0xB5, 0xDE, 0xFF)] // #FFFFFF sent unchanged shows light blue
    [InlineData(0x80, 0x80, 0x80, 100, 0xA9, 0xC3, 0xFF)] // greys come out bluish
    [InlineData(0xFF, 0xFF, 0xFF, 25, 0x83, 0x95, 0xB6)]
    [InlineData(0xFF, 0xB7, 0x70, 100, 0xFF, 0xFF, 0xFF)] // the neutral white looks white
    [InlineData(0xFF, 0x80, 0x00, 100, 0xFF, 0xC8, 0x00)] // uncorrected orange leans yellow
    [InlineData(0xFF, 0x00, 0x00, 100, 0xFF, 0x00, 0x00)] // primaries stay primary
    [InlineData(0x00, 0xFF, 0x00, 100, 0x00, 0xFF, 0x00)]
    [InlineData(0x00, 0x00, 0xFF, 100, 0x00, 0x00, 0xFF)]
    [InlineData(0xFF, 0xFF, 0xFF, 0, 0x00, 0x00, 0x00)]
    [InlineData(0x00, 0x00, 0x00, 100, 0x00, 0x00, 0x00)]
    public void PreviewRaw_ShowsHowUncorrectedBytesLook(byte r, byte g, byte b, byte brightness, byte er, byte eg, byte eb)
    {
        Assert.Equal(new RgbColor(er, eg, eb), KeyboardColorCorrection.PreviewRaw(new RgbColor(r, g, b), brightness, Profile));
    }

    [Theory]
    [InlineData(0xFF, 0xFF, 0xFF, 100)]
    [InlineData(0x80, 0x40, 0xC8, 100)]
    [InlineData(0x12, 0x34, 0x56, 100)]
    [InlineData(0xFF, 0x80, 0x00, 100)]
    [InlineData(0x00, 0xAE, 0xC7, 100)]
    [InlineData(0xFF, 0xFF, 0xFF, 40)]
    [InlineData(0x80, 0x40, 0xC8, 15)]
    public void PreviewRaw_OfCorrectedBytes_MatchesPreviewCorrected(byte r, byte g, byte b, byte brightness)
    {
        // Both previews describe the same keyboard: the same bytes must look the same with the toggle on or off.
        var requested = new RgbColor(r, g, b);
        RgbColor viaCorrection = KeyboardColorCorrection.PreviewCorrected(requested, brightness, Profile);
        RgbColor viaRaw = KeyboardColorCorrection.PreviewRaw(KeyboardColorCorrection.Correct(requested, Profile), brightness, Profile);

        Assert.InRange(viaRaw.R - viaCorrection.R, -3, 3);
        Assert.InRange(viaRaw.G - viaCorrection.G, -3, 3);
        Assert.InRange(viaRaw.B - viaCorrection.B, -3, 3);
    }

    [Theory]
    [InlineData("PHN16-71", true)]
    [InlineData("Predator PHN16-71", true)]
    [InlineData("predator phn16-71 ", true)]
    [InlineData("PHN16-72", false)]
    [InlineData("Nitro AN515-58", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ForModel_OnlyReturnsTheProfileForTheMeasuredKeyboard(string? model, bool expected)
    {
        KeyboardColorProfile? profile = KeyboardColorProfile.ForModel(model);

        Assert.Equal(expected, profile is not null);
        if (expected)
        {
            Assert.Same(KeyboardColorProfile.Phn1671, profile);
        }
    }

    [Fact]
    public void ToneDrive_InvertsToneLight()
    {
        for (double f = 0; f <= 1.0; f += 0.01)
        {
            Assert.Equal(f, Profile.ToneDrive(Profile.ToneLight(f)), 9);
        }

        Assert.Equal(0, Profile.ToneLight(-1));
        Assert.Equal(1, Profile.ToneLight(2));
        Assert.Equal(0, Profile.ToneLight(double.NaN));
    }

    [Fact]
    public void Constructor_RejectsCurvesThatDoNotSpanZeroToOneOrDoNotRise()
    {
        (double, double)[] good = [(0, 0), (0.5, 0.4), (1, 1)];
        RgbColor white = new(255, 200, 150);

        Assert.Throws<ArgumentException>(() => new KeyboardColorProfile("X", white, [(0, 0), (0.5, 0.4)], good, (1, 1, 1)));
        Assert.Throws<ArgumentException>(() => new KeyboardColorProfile("X", white, [(0.1, 0), (1, 1)], good, (1, 1, 1)));
        Assert.Throws<ArgumentException>(() => new KeyboardColorProfile("X", white, [(0, 0), (0.5, 0.6), (0.5, 0.7), (1, 1)], good, (1, 1, 1)));
        Assert.Throws<ArgumentException>(() => new KeyboardColorProfile("X", white, good, [(0, 0), (0.5, 0.6), (0.6, 0.5), (1, 1)], (1, 1, 1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KeyboardColorProfile("X", white, good, good, (1, 0, 1)));
        Assert.Throws<ArgumentException>(() => new KeyboardColorProfile(" ", white, good, good, (1, 1, 1)));

        var profile = new KeyboardColorProfile("X", white, good, good, (1, 1, 1));
        Assert.Equal(white, profile.NeutralWhite);
    }
}
