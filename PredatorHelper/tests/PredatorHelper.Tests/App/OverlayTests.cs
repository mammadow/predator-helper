using System.Runtime.InteropServices;
using PredatorHelper.App.Services;
using PredatorHelper.App.ViewModels;
using PredatorHelper.App.Views;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

/// <summary>The in-game overlay: Ctrl + Predator key, the readings it shows, and frame counting.</summary>
public sealed class OverlayTests
{
    private const int VkLeftShift = 0xA0;
    private const int VkLeftControl = 0xA2;
    private const int VkRightControl = 0xA3;
    private const int VkRightAlt = 0xA5;

    private static void PressPredatorKey(AppTestRig rig) =>
        rig.RawInput.RaiseKey(makeCode: 0x0075, flags: RawInputParser.RiKeyE0, vKey: 0x00FF);

    private static (int Overlay, int Popup) CountToggles(AppTestRig rig, Action press)
    {
        int overlay = 0, popup = 0;
        void OnOverlay() => overlay++;
        void OnPopup() => popup++;
        rig.Host.OverlayToggleRequested += OnOverlay;
        rig.Host.PopupToggleRequested += OnPopup;
        try
        {
            press();
        }
        finally
        {
            rig.Host.OverlayToggleRequested -= OnOverlay;
            rig.Host.PopupToggleRequested -= OnPopup;
        }

        return (overlay, popup);
    }

    [Theory]
    [InlineData(new int[0], false)]
    [InlineData(new[] { VkLeftControl }, true)]
    [InlineData(new[] { VkRightControl }, true)]
    [InlineData(new[] { VkLeftControl, VkLeftShift }, false)]
    [InlineData(new[] { VkRightControl, VkRightAlt }, false)]
    [InlineData(new[] { VkLeftShift }, false)]
    public void Chord_IsCtrlAlone(int[] held, bool expected)
    {
        var keys = new HashSet<int>(held);
        Assert.Equal(expected, OverlayHotkey.IsOverlayChord(keys.Contains));
    }

    [Fact]
    public async Task PredatorKey_AloneOpensThePopup_WithCtrlTheOverlay()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        Assert.Equal((0, 1), CountToggles(rig, () => PressPredatorKey(rig)));

        rig.HeldKeys.Add(VkLeftControl);
        Assert.Equal((1, 0), CountToggles(rig, () => PressPredatorKey(rig)));

        // Ctrl + Shift isn't the overlay chord, so it's a plain press.
        rig.HeldKeys.Add(VkLeftShift);
        Assert.Equal((0, 1), CountToggles(rig, () => PressPredatorKey(rig)));
    }

    [Fact]
    public async Task CtrlPredatorKey_OpensNothing_WhilePredatorSensesOverlayTakesIt()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.AcerOpensOverlay = true;
        rig.HeldKeys.Add(VkRightControl);

        Assert.Equal((0, 0), CountToggles(rig, () => PressPredatorKey(rig)));
    }

    [Fact]
    public async Task CtrlPredatorKey_OpensThePopup_WhenTheOverlayKeyIsOff()
    {
        AppConfig config = AppConfig.CreateDefault();
        using var rig = new AppTestRig(config with { Global = config.Global with { OverlayHotkeyEnabled = false } });
        await rig.InitializeAsync();
        rig.HeldKeys.Add(VkLeftControl);

        Assert.Equal((0, 1), CountToggles(rig, () => PressPredatorKey(rig)));
    }

    [Fact]
    public void PresentCounter_CountsFramesOverTheLastSecond()
    {
        var counter = new PresentCounter(ticksPerSecond: 1000);
        for (int i = 0; i <= 120; i++)
        {
            counter.Record(processId: 42, swapChain: 1, timestamp: 10_000 + (i * 1000 / 60));
        }

        double? fps = counter.GetRate(42, now: 12_000);
        Assert.NotNull(fps);
        Assert.InRange(fps.Value, 59, 61);
        Assert.Null(counter.GetRate(7, now: 12_000));
    }

    [Fact]
    public void PresentCounter_ReportsTheBusiestSwapChain()
    {
        var counter = new PresentCounter(ticksPerSecond: 1000);
        for (int i = 0; i <= 144; i++)
        {
            counter.Record(42, swapChain: 1, timestamp: i * 1000 / 144);
        }

        for (int i = 0; i <= 10; i++)
        {
            counter.Record(42, swapChain: 2, timestamp: i * 100);
        }

        Assert.InRange(counter.GetRate(42, now: 1000)!.Value, 143, 145);
    }

    [Fact]
    public void PresentCounter_ForgetsAProcessThatStoppedPresenting()
    {
        var counter = new PresentCounter(ticksPerSecond: 1000);
        counter.Record(42, 1, 0);
        counter.Record(42, 1, 16);
        Assert.NotNull(counter.GetRate(42, now: 100));

        Assert.Null(counter.GetRate(42, now: 5_000));
        Assert.Empty(counter.GetRates(now: 100));
    }

    [Fact]
    public void PresentCounter_RejectsANonPositiveClock()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PresentCounter(0));
    }

    [Theory]
    [InlineData("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9", 42, false, true)]
    [InlineData("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9", 55, false, true)]
    [InlineData("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9", 43, false, false)]
    [InlineData("783ACA0A-790E-4D7F-8451-AA850511C6B9", 1, true, true)]
    [InlineData("783ACA0A-790E-4D7F-8451-AA850511C6B9", 2, false, false)]
    [InlineData("00000000-0000-0000-0000-000000000000", 42, false, false)]
    public unsafe void ReadPresent_KeepsOnlyPresentEvents(string provider, int eventId, bool is32BitGame, bool expected)
    {
        const ulong swapChain = 0x0000_01F4_DEAD_BEEF;
        byte* userData = (byte*)Marshal.AllocHGlobal(16);
        byte* record = (byte*)Marshal.AllocHGlobal(112);
        try
        {
            new Span<byte>(record, 112).Clear();
            *(ulong*)userData = is32BitGame ? 0x00C0FFEE : swapChain;
            *(ushort*)(record + 4) = (ushort)(is32BitGame ? 0x0020 : 0x0040);   // EVENT_HEADER.Flags
            *(int*)(record + 12) = 4242;                                         // ProcessId
            *(long*)(record + 16) = 133_000_000_000_000_000;                     // TimeStamp
            *(Guid*)(record + 24) = Guid.Parse(provider);                        // ProviderId
            *(ushort*)(record + 40) = (ushort)eventId;                           // EventDescriptor.Id
            *(ushort*)(record + 86) = 16;                                        // UserDataLength
            *(byte**)(record + 96) = userData;                                   // UserData

            var present = EtwFrameRateMonitor.ReadPresent(record);

            Assert.Equal(expected, present is not null);
            if (present is { } p)
            {
                Assert.Equal(4242, p.ProcessId);
                Assert.Equal(133_000_000_000_000_000, p.Timestamp);
                Assert.Equal(is32BitGame ? 0x00C0FFEEUL : swapChain, p.SwapChain);
            }
        }
        finally
        {
            Marshal.FreeHGlobal((IntPtr)record);
            Marshal.FreeHGlobal((IntPtr)userData);
        }
    }

    [Fact]
    public unsafe void SessionProperties_DeliverFramesFourTimesASecond()
    {
        IntPtr properties = EtwFrameRateMonitor.NewProperties();
        try
        {
            byte* p = (byte*)properties;
            Assert.Equal(120u + 1024u, *(uint*)(p + 0));        // Wnode.BufferSize: header plus room for the name
            Assert.Equal(1u, *(uint*)(p + 40));                 // Wnode.ClientContext: QueryPerformanceCounter
            Assert.Equal(0x100u | 0x10u, *(uint*)(p + 64));     // LogFileMode: real time, FlushTimer in milliseconds
            Assert.Equal(EtwFrameRateMonitor.FlushIntervalMs, *(uint*)(p + 68));
            Assert.Equal(250u, EtwFrameRateMonitor.FlushIntervalMs);
            Assert.Equal(120u, *(uint*)(p + 116));              // LoggerNameOffset
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    [Theory]
    [InlineData(OverlayCorner.TopLeft, 112, 12)]
    [InlineData(OverlayCorner.TopRight, 1388, 12)]
    [InlineData(OverlayCorner.BottomLeft, 112, 888)]
    [InlineData(OverlayCorner.BottomRight, 1388, 888)]
    public void Placement_PutsTheCardInTheChosenCorner(OverlayCorner corner, int x, int y)
    {
        // A 1600 x 1000 monitor to the right of a 100 px wide one, card 300 x 100, margin 12.
        Assert.Equal((x, y), OverlayPlacement.GetPosition(corner, 100, 0, 1700, 1000, 300, 100, 12));
    }

    [Theory]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    [InlineData("UnrealWindow", false)]
    [InlineData("Chrome_WidgetWin_1", false)]
    [InlineData("", false)]
    public void Placement_TreatsOnlyTheDesktopAsNotAGame(string className, bool isDesktop) =>
        Assert.Equal(isDesktop, OverlayPlacement.IsDesktopWindowClass(className));

    [Fact]
    public void Placement_StaysOnAMonitorTooSmallForTheCard()
    {
        Assert.Equal((0, 0), OverlayPlacement.GetPosition(OverlayCorner.BottomRight, 0, 0, 200, 80, 300, 100, 12));
    }

    private static OverlayViewModel CreateOverlay(AppTestRig rig, int? foregroundPid = 4242) =>
        new(rig.Host, () => foregroundPid, () => new MemoryUsage(32UL << 30, 20UL << 30), marshalToUi: a => a());

    [Fact]
    public void Overlay_ReadsSensorsOnlyWhileShown()
    {
        // Not initialized, so the background poll doesn't race these reads.
        using var rig = new AppTestRig();
        using OverlayViewModel overlay = CreateOverlay(rig);

        int before = rig.CpuReads;
        rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(before, rig.CpuReads);

        overlay.Activate();
        Assert.True(overlay.IsActive);
        rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(before + 1, rig.CpuReads);
        Assert.Equal("15% · 3.4 GHz", overlay.CpuDetailText);

        overlay.Deactivate();
        Assert.False(overlay.IsActive);
        rig.Host.RefreshTelemetry(readEverything: false);
        Assert.Equal(before + 1, rig.CpuReads);
    }

    [Fact]
    public async Task Overlay_ShowsTheForegroundGamesFrameRate_AndStopsCountingWhenHidden()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.FrameRate.Rates[4242] = 143.6;
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.Activate();
        Assert.True(rig.FrameRate.IsRunning);
        Assert.Equal("144", overlay.FpsText);
        Assert.Equal("Balanced", overlay.ModeText);
        Assert.Equal("12.0 / 32 GB", overlay.MemoryText);

        overlay.Deactivate();
        Assert.False(rig.FrameRate.IsRunning);
    }

    [Fact]
    public async Task Overlay_ShowsDashes_ForAWindowThatDrawsNoCountedFrames()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig, foregroundPid: 99);

        overlay.Activate();

        Assert.Equal("--", overlay.FpsText);
    }

    [Fact]
    public async Task Overlay_TriesFrameCountingOncePerOpening_WhenWindowsRefuses()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.FrameRate.FailStart = true;
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.Activate();
        overlay.Refresh();
        overlay.Refresh();
        Assert.Equal("n/a", overlay.FpsText);
        Assert.Equal(1, rig.FrameRate.StartCalls);

        overlay.Deactivate();
        overlay.Activate();
        Assert.Equal(2, rig.FrameRate.StartCalls);
    }

    [Fact]
    public async Task Overlay_DoesntCountFrames_WhenFpsIsOff()
    {
        AppConfig config = AppConfig.CreateDefault();
        using var rig = new AppTestRig(config with
        {
            Global = config.Global with { OverlayShowFps = false, OverlayCorner = OverlayCorner.BottomRight, OverlayOpacityPercent = 60 },
        });
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.Activate();
        overlay.Refresh();

        Assert.Equal(0, rig.FrameRate.StartCalls);
        Assert.False(overlay.ShowFps);
        Assert.Equal(string.Empty, overlay.FpsText);
        Assert.Equal(OverlayCorner.BottomRight, overlay.Corner);
        Assert.Equal(0.6, overlay.CardOpacity, 3);
    }

    [Fact]
    public async Task Overlay_FollowsSettingsSavedWhileItShows()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);
        overlay.Activate();
        Assert.True(rig.FrameRate.IsRunning);

        HardwareResult saved = await rig.Host.UpdateAndApplyConfigAsync(c => c with
        {
            Global = c.Global with { OverlayShowFps = false, OverlayCorner = OverlayCorner.TopRight },
        });

        Assert.True(saved.IsOk, saved.Message);
        Assert.False(overlay.ShowFps);
        Assert.False(rig.FrameRate.IsRunning);
        Assert.Equal(OverlayCorner.TopRight, overlay.Corner);
    }

    [Fact]
    public async Task Overlay_SaysTheGpuIsAsleep_InsteadOfWakingIt()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();
        using OverlayViewModel overlay = CreateOverlay(rig);

        overlay.ApplySnapshot(new LiveHardwareSnapshot(
            new ThermalSnapshot(71, 48, 40, 3100, 2900), new CpuTelemetry(37.2, 950), null, null, [], 80, true,
            DateTimeOffset.UtcNow, GpuAsleep: true));

        Assert.Equal("71°", overlay.CpuTempText);
        Assert.Equal("37% · 950 MHz", overlay.CpuDetailText);
        Assert.Equal("--", overlay.GpuTempText);
        Assert.Equal("asleep", overlay.GpuDetailText);
        Assert.Null(overlay.GpuTempC);
        Assert.Equal("3100 · 2900 RPM", overlay.FansText);

        overlay.ApplySnapshot(new LiveHardwareSnapshot(
            new ThermalSnapshot(71, 48, 40, 3100, 2900), null,
            new GpuTelemetry("RTX", 66, 97, 2205, 8000, null), null, [], 80, true, DateTimeOffset.UtcNow));

        Assert.Equal("66°", overlay.GpuTempText);
        Assert.Equal("97% · 2.2 GHz", overlay.GpuDetailText);
        Assert.Equal("--% · --", overlay.CpuDetailText);
    }

    [Fact]
    public async Task DisposedHost_DisposesTheFrameCounter()
    {
        var rig = new AppTestRig();
        await rig.InitializeAsync();
        rig.Dispose();

        Assert.True(rig.FrameRate.Disposed);
    }

    [Fact]
    public void NoFrameRateSource_NeverCounts()
    {
        using var none = new NoFrameRateSource();
        Assert.False(none.Start().IsOk);
        Assert.False(none.IsRunning);
        Assert.Null(none.GetFramesPerSecond(1));
    }

    [Fact]
    public void SystemMemory_ReadsThisPc()
    {
        MemoryUsage? memory = SystemMemory.Read();
        Assert.NotNull(memory);
        Assert.True(memory.Value.TotalBytes > 0);
        Assert.InRange(memory.Value.UsedBytes, 1UL, memory.Value.TotalBytes);
    }
}
