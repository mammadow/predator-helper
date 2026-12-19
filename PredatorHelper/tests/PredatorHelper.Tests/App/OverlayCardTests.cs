using System.Globalization;
using System.Windows.Media;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.App.Services;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.App;

/// <summary>What the overlay card shows: frame times and 1% lows, battery drain, GPU power, layout and size.</summary>
public sealed class OverlayCardTests
{
    private const long Tps = 1_000_000;

    private static OverlayViewModel CreateOverlay(AppTestRig rig, int? foregroundPid = 4242) =>
        new(rig.Host, () => foregroundPid, () => new MemoryUsage(32UL << 30, 20UL << 30), marshalToUi: a => a());

    private static long Record(PresentCounter counter, long start, int frames, long interval)
    {
        long t = start;
        for (int i = 0; i < frames; i++)
        {
            t += interval;
            counter.Record(42, swapChain: 1, timestamp: t);
        }

        return t;
    }

    [Fact]
    public void PresentCounter_ReportsTheOnePercentLow_FromTheSlowestFrames()
    {
        var counter = new PresentCounter(Tps);
        counter.Record(42, 1, 0);
        long t = Record(counter, 0, 296, Tps / 144);
        t = Record(counter, t, 4, Tps / 50);

        FrameStats? stats = counter.GetStats(42, now: t);

        Assert.NotNull(stats);
        Assert.Equal(50, stats.Value.OnePercentLowFps!.Value, 1);
        Assert.InRange(stats.Value.FramesPerSecond, 120, 145);
    }

    [Fact]
    public void PresentCounter_IsNotFooledByPresentsArrivingOutOfOrder()
    {
        var counter = new PresentCounter(Tps);
        long interval = Tps / 100;
        for (int i = 0; i <= 300; i += 2)
        {
            // Pairs swapped, the way two processors' buffers can hand over a game's presents.
            counter.Record(42, 1, (i + 1) * interval);
            counter.Record(42, 1, i * interval);
        }

        FrameStats stats = counter.GetStats(42, now: 302 * interval)!.Value;

        Assert.Equal(100, stats.OnePercentLowFps!.Value, 1);
        Assert.InRange(stats.FramesPerSecond, 99, 101);
    }

    [Fact]
    public void PresentCounter_GivesNoLow_UntilEnoughFramesWereSeen()
    {
        var counter = new PresentCounter(Tps);
        counter.Record(42, 1, 0);
        long t = Record(counter, 0, PresentCounter.MinimumFramesForLows - 1, Tps / 60);

        FrameStats? stats = counter.GetStats(42, now: t);

        Assert.NotNull(stats);
        Assert.Null(stats.Value.OnePercentLowFps);
        Assert.InRange(stats.Value.FramesPerSecond, 59, 61);

        t = Record(counter, t, 1, Tps / 60);
        Assert.NotNull(counter.GetStats(42, now: t)!.Value.OnePercentLowFps);
    }

    [Fact]
    public void PresentCounter_ForgetsStutterOlderThanItsHistory()
    {
        var counter = new PresentCounter(Tps);
        counter.Record(42, 1, 0);
        long t = Record(counter, 0, 5, Tps / 5);
        t = Record(counter, t, 800, Tps / 100);

        Assert.Equal(100, counter.GetStats(42, now: t)!.Value.OnePercentLowFps!.Value, 1);
    }

    [Fact]
    public void PresentCounter_StatsFollowTheBusiestSwapChain_AndOnlyLiveProcesses()
    {
        var counter = new PresentCounter(Tps);
        for (int i = 0; i <= 144; i++)
        {
            counter.Record(42, swapChain: 1, timestamp: i * Tps / 144);
        }

        for (int i = 0; i <= 10; i++)
        {
            counter.Record(42, swapChain: 2, timestamp: i * Tps / 10);
        }

        Assert.InRange(counter.GetStats(42, now: Tps)!.Value.FramesPerSecond, 143, 145);
        Assert.Null(counter.GetStats(7, now: Tps));
        Assert.Null(counter.GetStats(42, now: Tps * 10));
    }

    [Theory]
    [InlineData(125, 8.0)]
    [InlineData(0, 0)]
    public void FrameStats_FrameTimeIsTheInverseOfTheRate(double fps, double ms) =>
        Assert.Equal(ms, new FrameStats(fps, null).FrameTimeMs, 3);

    [Fact]
    public void FrameSources_WithoutLows_FallBackToTheRate()
    {
        using IFrameRateSource none = new NoFrameRateSource();
        Assert.Null(none.GetFrameStats(1));

        IFrameRateSource fixedRate = new FixedRate(90);
        Assert.Equal(new FrameStats(90, null), fixedRate.GetFrameStats(1));
    }

    [Fact]
    public void FormatFrames_ShowsFrameTimeAndTheLowOnceKnown()
    {
        Assert.Equal("7.1 ms · 1% low 118", OverlayViewModel.FormatFrames(new FrameStats(141, 118.4)));
        Assert.Equal("16.7 ms", OverlayViewModel.FormatFrames(new FrameStats(60, null)));
    }

    [Fact]
    public void FormatBattery_ShowsChargeAndDrain()
    {
        Assert.Equal("64% · 42 W", OverlayViewModel.FormatBattery(Battery(64, onAc: false, dischargeMw: 41_800)));
        Assert.Equal("64%", OverlayViewModel.FormatBattery(Battery(64, onAc: false, dischargeMw: null)));
        Assert.Equal("--%", OverlayViewModel.FormatBattery(Battery(null, onAc: false, dischargeMw: 0)));
    }

    [Theory]
    [InlineData(OverlaySize.Small, 0.85)]
    [InlineData(OverlaySize.Normal, 1.0)]
    [InlineData(OverlaySize.Large, 1.25)]
    [InlineData((OverlaySize)9, 1.0)]
    public void ScaleFor_MatchesTheSize(OverlaySize size, double scale) =>
        Assert.Equal(scale, OverlayViewModel.ScaleFor(size), 3);

    [Fact]
    public async Task Overlay_ShowsFrameTimeAndOnePercentLow()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.FrameRate.Rates[4242] = 143.6;
        rig.FrameRate.Lows[4242] = 118;
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.Activate();

        Assert.Equal("144", overlay.FpsText);
        Assert.Equal(143.6, overlay.Fps!.Value, 3);
        Assert.Equal("7.0 ms · 1% low 118", overlay.FrameText);

        rig.FrameRate.Rates.Remove(4242);
        overlay.Refresh();
        Assert.Equal("--", overlay.FpsText);
        Assert.Null(overlay.Fps);
        Assert.Equal("--", overlay.FrameText);
    }

    [Fact]
    public async Task Overlay_ShowsTheBatteryRow_OnlyOnBattery()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.ApplySnapshot(Snapshot(Battery(64, onAc: false, dischargeMw: 42_000)));
        Assert.True(overlay.ShowBattery);
        Assert.Equal("64% · 42 W", overlay.BatteryText);

        overlay.ApplySnapshot(Snapshot(Battery(64, onAc: true, dischargeMw: null)));
        Assert.False(overlay.ShowBattery);
        Assert.Equal(string.Empty, overlay.BatteryText);

        overlay.ApplySnapshot(Snapshot(null));
        Assert.False(overlay.ShowBattery);
    }

    [Fact]
    public async Task Overlay_AddsGpuPower_WhenTheGpuReportsIt()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.ApplySnapshot(new LiveHardwareSnapshot(
            new ThermalSnapshot(71, 48, 40, 3100, 2900), null,
            new GpuTelemetry("RTX", 66, 97, 2205, 8000, 112.4), null, [], 80, true, DateTimeOffset.UtcNow));

        Assert.Equal("97% · 2.2 GHz · 112 W", overlay.GpuDetailText);
    }

    [Fact]
    public async Task Overlay_FollowsTheSavedLayoutAndSize()
    {
        AppConfig config = AppConfig.CreateDefault();
        using var rig = new AppTestRig(config with
        {
            Global = config.Global with { OverlayLayout = OverlayLayout.Compact, OverlaySize = OverlaySize.Large },
        });
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);
        Assert.True(overlay.IsCompact);
        Assert.Equal(1.25, overlay.Scale, 3);

        var changed = new List<string?>();
        overlay.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        overlay.Activate();
        HardwareResult saved = await rig.Host.UpdateAndApplyConfigAsync(c => c with
        {
            Global = c.Global with { OverlayLayout = OverlayLayout.Full, OverlaySize = OverlaySize.Small },
        });

        Assert.True(saved.IsOk, saved.Message);
        Assert.False(overlay.IsCompact);
        Assert.Equal(OverlayLayout.Full, overlay.Layout);
        Assert.Equal(0.85, overlay.Scale, 3);
        Assert.Contains(nameof(OverlayViewModel.IsCompact), changed);
    }

    [Fact]
    public async Task Overlay_ClearsFrameReadings_WhenFpsIsTurnedOff()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.FrameRate.Rates[4242] = 90;
        using OverlayViewModel overlay = CreateOverlay(rig);
        overlay.Activate();
        Assert.Equal(90.0, overlay.Fps!.Value, 3);

        await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { OverlayShowFps = false } });

        Assert.Null(overlay.Fps);
        Assert.Equal("--", overlay.FrameText);
        Assert.Equal(string.Empty, overlay.FpsText);
    }

    [Theory]
    [InlineData(165.0, "Smooth")]
    [InlineData(60.0, "Smooth")]
    [InlineData(45.0, "Playable")]
    [InlineData(30.0, "Playable")]
    [InlineData(12.0, "Choppy")]
    [InlineData(null, "None")]
    [InlineData("165", "None")]
    public void FpsBrush_ColoursTheRateByHowSmoothItIs(object? value, string expected)
    {
        var converter = new FpsToBrushConverter();
        SolidColorBrush want = expected switch
        {
            "Smooth" => FpsToBrushConverter.Smooth,
            "Playable" => FpsToBrushConverter.Playable,
            "Choppy" => FpsToBrushConverter.Choppy,
            _ => FpsToBrushConverter.None,
        };

        Assert.Same(want, converter.Convert(value, typeof(Brush), null, CultureInfo.InvariantCulture));
        Assert.True(want.IsFrozen);
    }

    [Theory]
    [InlineData("Micron_3400_MTFDKBA1T0TFH", "Micron 3400")]
    [InlineData("Samsung SSD 990 PRO 1TB", "Samsung 990")]
    [InlineData("Micron 3400 1TB (simulated)", "Micron 3400")]
    [InlineData("KINGSTON SNV2S1000G", "KINGSTON SNV2S1000G")]
    [InlineData("NVMe Drive", "NVMe Drive")]
    [InlineData("  ", "SSD")]
    [InlineData(null, "SSD")]
    public void ShortDriveName_KeepsTheMakerAndModel(string? model, string expected) =>
        Assert.Equal(expected, OverlayViewModel.ShortDriveName(model));

    [Fact]
    public async Task Overlay_ReadsTheSsds_OnlyWhileItShowsThem()
    {
        // Not initialized, so no background poll reads behind the test's back.
        using var rig = new AppTestRig();
        long clock = 1_000_000;
        rig.Host.TickClock = () => clock;
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.Activate();
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(0, rig.NvmeReads);
        Assert.False(overlay.ShowSsd);
        Assert.Empty(overlay.SsdRows);

        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { OverlayShowSsd = true } })).IsOk);
        Assert.True(overlay.ShowSsd);
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(1, rig.NvmeReads);
        Assert.Equal([new OverlaySsdRow("54°", 54, "Micron 3400"), new OverlaySsdRow("49°", 49, "Samsung 990")], overlay.SsdRows);
        Assert.Equal("54°", overlay.SsdHottestText);
        Assert.Equal(54, overlay.SsdHottestC);

        // Between the full reads only the temperatures are read again.
        rig.NvmeRefreshedTemperatureC = 61;
        clock += 4_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((1, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));
        Assert.Equal("61°", overlay.SsdHottestText);

        // Hidden, it reads nothing, however long it stays hidden.
        overlay.Deactivate();
        clock += 31_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((1, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));

        // Shown again it reads at once; turned off while it shows, it stops.
        overlay.Activate();
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(2, rig.NvmeReads);
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { OverlayShowSsd = false } })).IsOk);
        Assert.False(overlay.ShowSsd);
        Assert.Empty(overlay.SsdRows);
        Assert.Equal("--", overlay.SsdHottestText);
        Assert.Null(overlay.SsdHottestC);
        clock += 31_000;
        _ = rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal((2, 1), (rig.NvmeReads, rig.NvmeTemperatureReads));
    }

    [Fact]
    public async Task Overlay_MarksAWarnedDrive_AndShowsDashesWithoutReadings()
    {
        using var rig = new AppTestRig();
        using OverlayViewModel overlay = CreateOverlay(rig);
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { OverlayShowSsd = true } })).IsOk);
        overlay.Activate();

        overlay.ApplySnapshot(Snapshot(null) with { NvmeDrives = [new NvmeSmartSummary("Micron_3400_MTFDKBA1T0TFH", "0", false, null, 7)] });
        Assert.Equal([new OverlaySsdRow("--", null, "Micron 3400 · warning")], overlay.SsdRows);
        Assert.Equal("--", overlay.SsdHottestText);

        overlay.ApplySnapshot(Snapshot(null));
        Assert.Equal([new OverlaySsdRow("--", null, string.Empty)], overlay.SsdRows);
    }

    [Fact]
    public async Task Overlay_KeepsTheSameSsdRows_WhenNothingOnThemChanged()
    {
        using var rig = new AppTestRig();
        using OverlayViewModel overlay = CreateOverlay(rig);
        Assert.True((await rig.Host.UpdateAndApplyConfigAsync(c => c with { Global = c.Global with { OverlayShowSsd = true } })).IsOk);
        overlay.Activate();
        LiveHardwareSnapshot snap = Snapshot(null) with { NvmeDrives = rig.NvmeDrivesValue };
        overlay.ApplySnapshot(snap);
        IReadOnlyList<OverlaySsdRow> rows = overlay.SsdRows;

        overlay.ApplySnapshot(snap with { NvmeDrives = [.. rig.NvmeDrivesValue] });

        Assert.Same(rows, overlay.SsdRows);
    }

    [Theory]
    [InlineData(45, "Cool")]
    [InlineData(60, "Warm")]
    [InlineData(70, "Hot")]
    public void SsdTemperatures_TurnAmberAt60_AndRedAt70(int celsius, string expected)
    {
        var converter = new TemperatureToBrushConverter { WarmThreshold = 60, HotThreshold = 70 };
        var cpu = new TemperatureToBrushConverter();
        var brush = (SolidColorBrush)converter.Convert(celsius, typeof(Brush), null, CultureInfo.InvariantCulture);
        Color want = ((SolidColorBrush)cpu.Convert(expected switch { "Hot" => 95, "Warm" => 80, _ => 40 }, typeof(Brush), null, CultureInfo.InvariantCulture)).Color;

        Assert.Equal(want, brush.Color);
    }

    private static BatteryTelemetry Battery(int? percent, bool onAc, int? dischargeMw) =>
        new(percent, onAc, 80_000, 76_000, 5, 120, null, dischargeMw);

    private static LiveHardwareSnapshot Snapshot(BatteryTelemetry? battery) =>
        new(new ThermalSnapshot(60, 50, 40, 2000, 2000), new CpuTelemetry(20, 3000), null, battery, [], 80, true, DateTimeOffset.UtcNow);

    private sealed class FixedRate(double fps) : IFrameRateSource
    {
        public bool IsRunning => true;

        public HardwareResult Start() => HardwareResult.Ok();

        public void Stop()
        {
        }

        public double? GetFramesPerSecond(int processId) => fps;

        public void Dispose()
        {
        }
    }
}
