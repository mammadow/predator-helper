using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.App;

/// <summary>The XAML value converters and <see cref="ModeVisuals"/>, which every window binds through.</summary>
public sealed class ValueConverterTests
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static TheoryData<ThermalMode> Modes
    {
        get
        {
            var modes = new TheoryData<ThermalMode>();
            foreach (ThermalMode mode in Enum.GetValues<ThermalMode>())
            {
                modes.Add(mode);
            }

            return modes;
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ModeVisuals_DescribeEveryMode(ThermalMode mode)
    {
        Assert.False(string.IsNullOrWhiteSpace(ModeVisuals.GetDisplayName(mode)));
        Assert.False(string.IsNullOrWhiteSpace(ModeVisuals.GetShortLabel(mode)));
        Assert.False(string.IsNullOrWhiteSpace(ModeVisuals.GetDescription(mode)));
        Assert.Equal(mode, ModeVisuals.FromShortcutDigit(ModeVisuals.GetShortcutDigit(mode)));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ModeVisuals_ShareOneFrozenBrushPerMode(ThermalMode mode)
    {
        SolidColorBrush brush = ModeVisuals.GetBrush(mode);

        Assert.True(brush.IsFrozen);
        Assert.Same(brush, ModeVisuals.GetBrush(mode));
        Assert.Equal(ModeVisuals.GetColor(mode), brush.Color);
        Color c = ModeVisuals.GetColor(mode);
        Assert.Equal(0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B, ModeVisuals.GetArgb(mode));
    }

    [Fact]
    public void ModeVisuals_GiveEachModeItsOwnColour()
    {
        Color[] colours = Enum.GetValues<ThermalMode>().Select(ModeVisuals.GetColor).ToArray();

        Assert.Equal(colours.Length, colours.Distinct().Count());
    }

    [Theory]
    [InlineData(ThermalMode.Quiet, "#FFFFFF")]
    [InlineData(ThermalMode.Balanced, "#1DBBFF")]
    [InlineData(ThermalMode.Performance, "#7D5BF0")]
    [InlineData(ThermalMode.Turbo, "#FF00E1")]
    [InlineData(ThermalMode.Eco, "#1EFF94")]
    public void ModeVisuals_UsePredatorSenseColours(ThermalMode mode, string hex) =>
        Assert.Equal((Color)ColorConverter.ConvertFromString(hex), ModeVisuals.GetColor(mode));

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(-1)]
    public void ModeVisuals_IgnoreDigitsOutsideOneToFive(int digit) =>
        Assert.Null(ModeVisuals.FromShortcutDigit(digit));

    [Fact]
    public void ModeVisuals_FallBackToBalancedForUnknownModes()
    {
        var unknown = (ThermalMode)99;

        Assert.Equal(ModeVisuals.GetColor(ThermalMode.Balanced), ModeVisuals.GetBrush(unknown).Color);
        Assert.Equal(0, ModeVisuals.GetShortcutDigit(unknown));
    }

    [Theory]
    [InlineData(true, false, null, Visibility.Visible)]
    [InlineData(false, false, null, Visibility.Collapsed)]
    [InlineData(true, true, null, Visibility.Collapsed)]
    [InlineData(true, false, "Invert", Visibility.Collapsed)]
    [InlineData(false, false, "invert", Visibility.Visible)]
    [InlineData(true, true, "Invert", Visibility.Visible)]
    public void BoolToVisibility_HonoursBothWaysToInvert(bool value, bool invertProperty, string? parameter, Visibility expected)
    {
        var converter = new BoolToVisibilityConverter { Invert = invertProperty };

        Assert.Equal(expected, converter.Convert(value, typeof(Visibility), parameter, Culture));
    }

    [Fact]
    public void BoolToVisibility_TreatsNonBooleansAsFalse()
    {
        var converter = new BoolToVisibilityConverter();

        Assert.Equal(Visibility.Collapsed, converter.Convert(null, typeof(Visibility), null, Culture));
        Assert.Equal(Visibility.Collapsed, converter.Convert("true", typeof(Visibility), null, Culture));
        Assert.Equal(true, converter.ConvertBack(Visibility.Visible, typeof(bool), null, Culture));
        Assert.Equal(true, new BoolToVisibilityConverter { Invert = true }.ConvertBack(Visibility.Collapsed, typeof(bool), null, Culture));
    }

    [Fact]
    public void InverseBool_FlipsBooleansAndDefaultsToTrue()
    {
        var converter = new InverseBoolConverter();

        Assert.Equal(false, converter.Convert(true, typeof(bool), null, Culture));
        Assert.Equal(true, converter.Convert(false, typeof(bool), null, Culture));
        Assert.Equal(true, converter.Convert(null, typeof(bool), null, Culture));
        Assert.Equal(true, converter.ConvertBack(false, typeof(bool), null, Culture));
    }

    [Fact]
    public void EnumEquals_ComparesNamesIgnoringCase()
    {
        var converter = new EnumEqualsConverter();

        Assert.Equal(true, converter.Convert(ThermalMode.Turbo, typeof(bool), "turbo", Culture));
        Assert.Equal(false, converter.Convert(ThermalMode.Turbo, typeof(bool), "Quiet", Culture));
        Assert.Equal(false, converter.Convert(null, typeof(bool), "Turbo", Culture));
        Assert.Equal(false, converter.Convert(ThermalMode.Turbo, typeof(bool), null, Culture));
    }

    [Theory]
    [InlineData(null, Visibility.Collapsed)]
    [InlineData("", Visibility.Collapsed)]
    [InlineData("   ", Visibility.Collapsed)]
    [InlineData("Saved.", Visibility.Visible)]
    public void EmptyToCollapsed_HidesBlankText(string? value, Visibility expected) =>
        Assert.Equal(expected, new EmptyToCollapsedConverter().Convert(value, typeof(Visibility), null, Culture));

    [Fact]
    public void HexToBrush_ShowsValidColoursAndGreysOutTheRest()
    {
        var converter = new HexToBrushConverter();

        var valid = (SolidColorBrush)converter.Convert("#7B2FF7", typeof(Brush), null, Culture);
        var fromColor = (SolidColorBrush)converter.Convert(Colors.Orange, typeof(Brush), null, Culture);
        var invalid = (SolidColorBrush)converter.Convert("#12", typeof(Brush), null, Culture);

        Assert.Equal(Color.FromRgb(0x7B, 0x2F, 0xF7), valid.Color);
        Assert.Equal(Colors.Orange, fromColor.Color);
        Assert.Equal(Color.FromRgb(0x3F, 0x48, 0x59), invalid.Color);
        Assert.True(valid.IsFrozen && fromColor.IsFrozen && invalid.IsFrozen);
    }

    [Theory]
    [InlineData("#FFFFFF", true)]
    [InlineData("#FF8C00", true)]
    [InlineData("#00B4D8", true)]   // the cyan accent is light enough for black text
    [InlineData("#0B0E14", false)]
    [InlineData("#7B2FF7", false)]
    [InlineData("#000000", false)]
    [InlineData("not a colour", false)]
    public void ContrastText_PicksBlackOnLightColours(string background, bool expectBlack)
    {
        object brush = new ContrastTextBrushConverter().Convert(background, typeof(Brush), null, Culture);

        Assert.Same(expectBlack ? Brushes.Black : Brushes.White, brush);
    }

    [Fact]
    public void ModeToBrush_UsesTheBoundModeThenTheParameterThenBalanced()
    {
        var converter = new ModeToBrushConverter();

        Assert.Same(ModeVisuals.GetBrush(ThermalMode.Turbo), converter.Convert(ThermalMode.Turbo, typeof(Brush), null, Culture));
        Assert.Same(ModeVisuals.GetBrush(ThermalMode.Eco), converter.Convert(null, typeof(Brush), "eco", Culture));
        Assert.Same(ModeVisuals.GetBrush(ThermalMode.Balanced), converter.Convert(null, typeof(Brush), "nonsense", Culture));
    }

    [Theory]
    [InlineData(60, "Cool")]
    [InlineData(74.9, "Cool")]
    [InlineData(75, "Warm")]
    [InlineData(87.9, "Warm")]
    [InlineData(88, "Hot")]
    [InlineData(101, "Hot")]
    public void TemperatureToBrush_ColoursByThreshold(double celsius, string band)
    {
        var converter = new TemperatureToBrushConverter();
        var brush = (SolidColorBrush)converter.Convert(celsius, typeof(Brush), null, Culture);
        var asInt = (SolidColorBrush)converter.Convert((int)Math.Floor(celsius), typeof(Brush), null, Culture);

        Color expected = band switch
        {
            "Hot" => Color.FromRgb(0xEF, 0x44, 0x44),
            "Warm" => Color.FromRgb(0xF5, 0x9E, 0x0B),
            _ => Color.FromRgb(0xF1, 0xF5, 0xF9),
        };
        Assert.Equal(expected, brush.Color);
        if (celsius == Math.Floor(celsius))
        {
            Assert.Equal(expected, asInt.Color);
        }
    }

    [Fact]
    public void TemperatureToBrush_GreysOutMissingReadings()
    {
        var brush = (SolidColorBrush)new TemperatureToBrushConverter().Convert(null, typeof(Brush), null, Culture);

        Assert.Equal(Color.FromRgb(0x94, 0xA3, 0xB8), brush.Color);
    }

    [Fact]
    public void TemperatureToBrush_UsesCustomThresholds()
    {
        var converter = new TemperatureToBrushConverter { WarmThreshold = 50, HotThreshold = 60 };

        Assert.Equal(Color.FromRgb(0xEF, 0x44, 0x44), ((SolidColorBrush)converter.Convert(60, typeof(Brush), null, Culture)).Color);
        Assert.Equal(Color.FromRgb(0xF5, 0x9E, 0x0B), ((SolidColorBrush)converter.Convert(55, typeof(Brush), null, Culture)).Color);
    }

    [Fact]
    public void StringsEqual_ShowsOnlyMatchingIds()
    {
        var converter = new StringsEqualToVisibilityConverter();

        Assert.Equal(Visibility.Visible, converter.Convert(["daily-use", "Daily-Use"], typeof(Visibility), null, Culture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(["daily-use", "gaming"], typeof(Visibility), null, Culture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(["daily-use"], typeof(Visibility), null, Culture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(["daily-use", null!], typeof(Visibility), null, Culture));
        Assert.Throws<NotSupportedException>(() => converter.ConvertBack(Visibility.Visible, [typeof(string)], null, Culture));
    }
}
