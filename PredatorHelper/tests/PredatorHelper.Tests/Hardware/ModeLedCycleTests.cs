using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.Hardware;

public sealed class ModeLedCycleTests
{
    private static readonly RgbColor Red = new(0xFF, 0, 0);
    private static readonly RgbColor Green = new(0, 0xFF, 0);
    private static readonly RgbColor Blue = new(0, 0, 0xFF);

    [Fact]
    public void Step_HoldsEachColourForItsTime_ThenStartsOver()
    {
        var cycle = new ModeLedCycle([Red, Green, Blue], TimeSpan.FromSeconds(1), fade: false);

        Assert.Equal(Red, cycle.ColorAt(TimeSpan.Zero));
        Assert.Equal(Red, cycle.ColorAt(TimeSpan.FromMilliseconds(999)));
        Assert.Equal(Green, cycle.ColorAt(TimeSpan.FromSeconds(1)));
        Assert.Equal(Blue, cycle.ColorAt(TimeSpan.FromMilliseconds(2500)));
        Assert.Equal(Red, cycle.ColorAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(Green, cycle.ColorAt(TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public void Fade_BlendsIntoTheNextColour_AndTheLastBackIntoTheFirst()
    {
        var cycle = new ModeLedCycle([Red, Blue], TimeSpan.FromSeconds(2), fade: true);

        Assert.Equal(Red, cycle.ColorAt(TimeSpan.Zero));
        Assert.Equal(new RgbColor(0x80, 0, 0x80), cycle.ColorAt(TimeSpan.FromSeconds(1)));
        Assert.Equal(Blue, cycle.ColorAt(TimeSpan.FromSeconds(2)));
        Assert.Equal(new RgbColor(0xBF, 0, 0x40), cycle.ColorAt(TimeSpan.FromSeconds(3.5)));
        Assert.Equal(Red, cycle.ColorAt(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void Limits_TwoToEightColours_AndTimePerColourIsClamped()
    {
        Assert.Throws<ArgumentException>(() => new ModeLedCycle([Red], TimeSpan.FromSeconds(1), fade: true));

        var capped = new ModeLedCycle(Enumerable.Repeat(Red, 12), TimeSpan.FromMinutes(5), fade: true);
        Assert.Equal(ModeLedCycle.MaxColors, capped.Colors.Count);
        Assert.Equal(ModeLedCycle.MaxTimePerColor, capped.TimePerColor);

        var fast = new ModeLedCycle([Red, Green], TimeSpan.FromMilliseconds(10), fade: false);
        Assert.Equal(ModeLedCycle.MinTimePerColor, fast.TimePerColor);
        Assert.Equal(Red, fast.ColorAt(TimeSpan.FromMilliseconds(-50)));
    }

    [Fact]
    public void Equality_ComparesColoursTimingAndFade()
    {
        var a = new ModeLedCycle([Red, Green], TimeSpan.FromSeconds(1), fade: true);

        Assert.Equal(a, new ModeLedCycle([Red, Green], TimeSpan.FromSeconds(1), fade: true));
        Assert.Equal(a.GetHashCode(), new ModeLedCycle([Red, Green], TimeSpan.FromSeconds(1), fade: true).GetHashCode());
        Assert.NotEqual(a, new ModeLedCycle([Green, Red], TimeSpan.FromSeconds(1), fade: true));
        Assert.NotEqual(a, new ModeLedCycle([Red, Green], TimeSpan.FromSeconds(2), fade: true));
        Assert.NotEqual(a, new ModeLedCycle([Red, Green], TimeSpan.FromSeconds(1), fade: false));
    }
}
