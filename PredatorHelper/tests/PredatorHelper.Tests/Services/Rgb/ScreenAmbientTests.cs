using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services.Rgb;
using PredatorHelper.Core.Services.Rgb.Effects;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class ScreenAmbientTests
{
    [Fact]
    public void ScreenColorAnalyzer_ExtractsFourDistinctColumnColors_AndHandlesPaddingRowPitch()
    {
        const int width = 16;
        const int height = 8;
        const int rowPitch = (width * 4) + 28; // padded stride
        byte[] bgra = new byte[height * rowPitch];

        FillColumnRect(bgra, 0, 4, height, rowPitch, new RgbColor(240, 20, 20));   // Red
        FillColumnRect(bgra, 4, 8, height, rowPitch, new RgbColor(20, 230, 30));   // Green
        FillColumnRect(bgra, 8, 12, height, rowPitch, new RgbColor(20, 50, 245));  // Blue
        FillColumnRect(bgra, 12, 16, height, rowPitch, new RgbColor(245, 220, 20)); // Yellow

        var analyzer = new ScreenColorAnalyzer();
        ScreenColumnColors colors = analyzer.AnalyzeBgra32(
            bgra,
            width,
            height,
            rowPitch,
            smoothingAlpha: 1.0,
            sampleStride: 1);

        Assert.True(colors.Zone1.R > 200 && colors.Zone1.G < 50);
        Assert.True(colors.Zone2.G > 200 && colors.Zone2.R < 50);
        Assert.True(colors.Zone3.B > 200 && colors.Zone3.R < 50);
        Assert.True(colors.Zone4.R > 200 && colors.Zone4.G > 180 && colors.Zone4.B < 50);
    }

    [Fact]
    public void ScreenColorAnalyzer_PrefersVibrantAccentsOverGrayChrome_AndSmoothsTemporally()
    {
        const int width = 16;
        const int height = 8;
        const int rowPitch = width * 4;
        byte[] bgra = new byte[height * rowPitch];

        // Fill everything neutral gray first, then 2 rows of vivid orange in Zone 1.
        FillColumnRect(bgra, 0, 16, height, rowPitch, new RgbColor(120, 120, 120));
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                WriteBgra(bgra, (y * rowPitch) + (x * 4), new RgbColor(255, 60, 0));
            }
        }

        var analyzer = new ScreenColorAnalyzer();
        ScreenColumnColors first = analyzer.AnalyzeBgra32(bgra, width, height, rowPitch, smoothingAlpha: 1.0, sampleStride: 1);
        Assert.True(first.Zone1.R > first.Zone1.B + 80, $"Expected orange bias in Zone 1, got {first.Zone1}");

        // Next frame solid blue -> EMA smoothingAlpha 0.5 should blend rather than snap immediately.
        FillColumnRect(bgra, 0, 4, height, rowPitch, new RgbColor(0, 0, 255));
        ScreenColumnColors second = analyzer.AnalyzeBgra32(bgra, width, height, rowPitch, smoothingAlpha: 0.5, sampleStride: 1);
        Assert.InRange(second.Zone1.R, 80, 160);
        Assert.InRange(second.Zone1.B, 80, 160);
    }

    [Fact]
    public void ScreenColorAnalyzer_HandlesEmptyDarkAndShortSpansSafely()
    {
        var analyzer = new ScreenColorAnalyzer();
        Assert.Equal(default, analyzer.AnalyzeBgra32([], 0, 0, 0));
        Assert.Equal(default, analyzer.AnalyzeBgra32([0, 0, 0], 4, 4, 16));

        byte[] black = new byte[8 * 8 * 4];
        ScreenColumnColors dark = analyzer.AnalyzeBgra32(black, 8, 8, 8 * 4, smoothingAlpha: 1.0, sampleStride: 1);
        Assert.Equal(new RgbColor(0, 0, 0), dark.Zone1);
    }

    [Fact]
    public void ScreenAmbientEffect_RequiresScreenCapture_AndRendersColumnColorsWithBrightness()
    {
        RgbEffectRegistry registry = RgbEffectRegistry.CreateBuiltIn();
        Assert.True(registry.TryGetEffect("screen-ambient", out IRgbEffect? registered));
        var effect = Assert.IsType<ScreenAmbientEffect>(registered);

        Assert.Equal("screen-ambient", effect.Metadata.Id);
        Assert.True(effect.Metadata.RequiresScreenCapture);
        Assert.False(effect.Metadata.RequiresAudio);
        Assert.False(effect.Metadata.RequiresTypingHook);

        var screen = new ScreenColumnColors(
            new RgbColor(255, 0, 0),
            new RgbColor(0, 255, 0),
            new RgbColor(0, 0, 255),
            new RgbColor(255, 255, 0));

        KeyboardZones normal = effect.RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.Zero,
            ElapsedStopwatchTicks: 0,
            StopwatchFrequency: 1000,
            Brightness: 85,
            Parameters: SoftwareEffectParameters.CreateDefault(),
            Screen: screen));

        Assert.Equal(85, normal.Brightness);
        Assert.Equal(screen.Zone1, normal.Zone1);
        Assert.Equal(screen.Zone4, normal.Zone4);

        KeyboardZones reversed = effect.RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.Zero,
            ElapsedStopwatchTicks: 0,
            StopwatchFrequency: 1000,
            Brightness: 85,
            Parameters: new SoftwareEffectParameters(Reversed: true),
            Screen: screen));

        Assert.Equal(screen.Zone4, reversed.Zone1);
        Assert.Equal(screen.Zone1, reversed.Zone4);
    }

    [Fact]
    public void DxgiDesktopDuplicationSampler_SelectsAttachedDesktopOutput_AndRecoversOnAccessLostAndTimeout()
    {
        // Pure Optimus selection helper test: adapter 0 unattached, adapter 1 attached -> picks (1, 0).
        (int adapterIdx, int outputIdx)? picked = DxgiDesktopDuplicationSampler.SelectAttachedOutput(
            [
                (AdapterIndex: 0, Outputs: [(OutputIndex: 0, AttachedToDesktop: false)]),
                (AdapterIndex: 1, Outputs: [(OutputIndex: 0, AttachedToDesktop: true)]),
            ]);
        Assert.Equal((1, 0), picked);

        Assert.Equal(HardwareStatus.AccessDenied, DxgiDesktopDuplicationSampler.MapHresult(unchecked((int)0x80070005)));
        Assert.Equal(HardwareStatus.Unavailable, DxgiDesktopDuplicationSampler.MapHresult(DxgiDesktopDuplicationSampler.DxgiErrorAccessLost));

        byte[] redFrame = new byte[16 * 8 * 4];
        FillColumnRect(redFrame, 0, 16, 8, 16 * 4, new RgbColor(250, 20, 20));

        byte[] greenFrame = new byte[16 * 8 * 4];
        FillColumnRect(greenFrame, 0, 16, 8, 16 * 4, new RgbColor(10, 240, 10));

        var session = new FakeDxgiDuplicationSession(
        [
            FakeDxgiFrame.Frame(redFrame, 16, 8, 16 * 4),
            FakeDxgiFrame.Timeout(),
            FakeDxgiFrame.AccessLost(),
            FakeDxgiFrame.Frame(greenFrame, 16, 8, 16 * 4),
        ]);

        using var sampler = new DxgiDesktopDuplicationSampler(() => session, new ScreenColorAnalyzer());
        Assert.True(sampler.Start().IsOk);
        Assert.True(sampler.IsActive);

        // 1. Red frame
        ScreenColumnColors c1 = sampler.GetLatestColors();
        Assert.True(c1.Zone1.R > 180);

        // 2. DXGI_ERROR_WAIT_TIMEOUT -> retains previous colors
        ScreenColumnColors c2 = sampler.GetLatestColors();
        Assert.Equal(c1, c2);

        // 3. DXGI_ERROR_ACCESS_LOST -> closes/disposes stale session for clean re-open without throwing
        ScreenColumnColors c3 = sampler.GetLatestColors();
        Assert.Equal(c1, c3);
        Assert.True(session.DisposedCount >= 1);

        // 4. Next call re-opens and reads green frame
        ScreenColumnColors c4 = sampler.GetLatestColors();
        Assert.Equal(2, session.OpenCount);
        Assert.True(c4.Zone1.G > c4.Zone1.R);

        sampler.Stop();
        Assert.False(sampler.IsActive);
    }

    [Fact]
    public void DxgiDesktopDuplicationSampler_ReopenFailure_HonorsCooldownBeforeRetrying()
    {
        var time = new FakeTimeProvider();
        int openCalls = 0;
        int callSequence = 0;
        byte[] greenFrame = new byte[16 * 8 * 4];
        FillColumnRect(greenFrame, 0, 16, 8, 16 * 4, new RgbColor(20, 220, 30));

        using var sampler = new DxgiDesktopDuplicationSampler(
            () =>
            {
                callSequence++;
                if (callSequence == 2)
                {
                    return new FailingOpenDxgiSession(() => openCalls++);
                }

                return new CountingSuccessOpenSession(
                    () => openCalls++,
                    [FakeDxgiFrame.AccessLost(), FakeDxgiFrame.Frame(greenFrame, 16, 8, 16 * 4)]);
            },
            new ScreenColorAnalyzer(),
            time);

        Assert.True(sampler.Start().IsOk);
        Assert.Equal(1, openCalls);

        // First call observes ACCESS_LOST and tears down session.
        _ = sampler.GetLatestColors();

        // Second call attempts reopen, fails -> enters 500ms cooldown.
        _ = sampler.GetLatestColors();
        Assert.Equal(2, openCalls);

        // Within 500ms cooldown, retries are skipped without invoking factory/Open.
        time.Advance(TimeSpan.FromMilliseconds(200));
        _ = sampler.GetLatestColors();
        Assert.Equal(2, openCalls);

        // Crossing 500ms cooldown re-opens cleanly.
        time.Advance(TimeSpan.FromMilliseconds(350));
        _ = sampler.GetLatestColors();
        Assert.Equal(3, openCalls);
    }

    private sealed class FailingOpenDxgiSession : IDxgiDuplicationSession
    {
        private readonly Action _onOpen;
        public FailingOpenDxgiSession(Action onOpen) => _onOpen = onOpen;
        public HardwareResult Open() { _onOpen(); return HardwareResult.Fail(HardwareStatus.Unavailable, "Simulated secure desktop."); }
        public DxgiAcquireStatus TryCaptureAndAnalyze(ScreenColorAnalyzer analyzer, out ScreenColumnColors colors) { colors = default; return DxgiAcquireStatus.Error; }
        public void Dispose() { }
    }

    private sealed class CountingSuccessOpenSession : IDxgiDuplicationSession
    {
        private readonly Action _onOpen;
        private readonly FakeDxgiDuplicationSession _inner;

        public CountingSuccessOpenSession(Action onOpen, IEnumerable<FakeDxgiFrame> frames)
        {
            _onOpen = onOpen;
            _inner = new FakeDxgiDuplicationSession(frames);
        }

        public HardwareResult Open() { _onOpen(); return _inner.Open(); }
        public DxgiAcquireStatus TryCaptureAndAnalyze(ScreenColorAnalyzer analyzer, out ScreenColumnColors colors) => _inner.TryCaptureAndAnalyze(analyzer, out colors);
        public void Dispose() => _inner.Dispose();
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    private static void FillColumnRect(byte[] bgra, int xStart, int xEnd, int height, int rowPitch, RgbColor color)
    {
        for (int y = 0; y < height; y++)
        {
            for (int x = xStart; x < xEnd; x++)
            {
                WriteBgra(bgra, (y * rowPitch) + (x * 4), color);
            }
        }
    }

    private static void WriteBgra(byte[] bgra, int offset, RgbColor color)
    {
        bgra[offset] = color.B;
        bgra[offset + 1] = color.G;
        bgra[offset + 2] = color.R;
        bgra[offset + 3] = 255;
    }

    private sealed record FakeDxgiFrame(DxgiAcquireStatus Status, byte[]? Pixels, int Width, int Height, int RowPitch)
    {
        public static FakeDxgiFrame Frame(byte[] pixels, int w, int h, int pitch) =>
            new(DxgiAcquireStatus.FrameReady, pixels, w, h, pitch);

        public static FakeDxgiFrame Timeout() =>
            new(DxgiAcquireStatus.Timeout, null, 0, 0, 0);

        public static FakeDxgiFrame AccessLost() =>
            new(DxgiAcquireStatus.AccessLost, null, 0, 0, 0);
    }

    private sealed class FakeDxgiDuplicationSession : IDxgiDuplicationSession
    {
        private readonly Queue<FakeDxgiFrame> _frames;

        public FakeDxgiDuplicationSession(IEnumerable<FakeDxgiFrame> frames)
        {
            _frames = new Queue<FakeDxgiFrame>(frames);
        }

        public int OpenCount { get; private set; }
        public int DisposedCount { get; private set; }

        public HardwareResult Open()
        {
            OpenCount++;
            return HardwareResult.Ok();
        }

        public DxgiAcquireStatus TryCaptureAndAnalyze(ScreenColorAnalyzer analyzer, out ScreenColumnColors colors)
        {
            colors = default;
            if (_frames.Count == 0)
            {
                return DxgiAcquireStatus.Timeout;
            }

            FakeDxgiFrame next = _frames.Dequeue();
            if (next.Status != DxgiAcquireStatus.FrameReady || next.Pixels is null)
            {
                return next.Status;
            }

            colors = analyzer.AnalyzeBgra32(
                next.Pixels,
                next.Width,
                next.Height,
                next.RowPitch,
                smoothingAlpha: 1.0,
                sampleStride: 1);
            return DxgiAcquireStatus.FrameReady;
        }

        public void Dispose()
        {
            DisposedCount++;
        }
    }
}
