using System.Runtime.InteropServices;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services.Rgb;
using PredatorHelper.Core.Services.Rgb.Effects;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class TypingReactiveTests
{
    private const int HcAction = 0;
    private const nint WmKeyDown = 0x0100;
    private const nint WmKeyUp = 0x0101;
    private const nint WmSysKeyDown = 0x0104;
    private const uint LlkhfUp = 0x00000080u;

    [Theory]
    [InlineData(0x41, 0)] // 'A'
    [InlineData(0x1B, 0)] // VK_ESCAPE
    [InlineData(0x57, 0)] // 'W'
    [InlineData(0x47, 1)] // 'G'
    [InlineData(0x52, 1)] // 'R'
    [InlineData(0x4A, 2)] // 'J'
    [InlineData(0x59, 2)] // 'Y'
    [InlineData(0x0D, 3)] // VK_RETURN
    [InlineData(0x65, 3)] // VK_NUMPAD5
    [InlineData(0x27, 3)] // VK_RIGHT
    public void MapVirtualKeyToZone_DistributesLeftCenterRightNumpadAcrossAllFourZones(int vkCode, int expectedZone)
    {
        Assert.Equal(expectedZone, TypingActivityListener.MapVirtualKeyToZone(vkCode));
    }

    [Fact]
    public void TypingActivityListener_AlwaysPassesThroughEveryKey_AndNeverBlocks()
    {
        var time = new FakeTimeProvider();
        time.Advance(TimeSpan.FromSeconds(1));
        var native = new FakeKeyboardHookNative();

        using var listener = new TypingActivityListener(native, time);
        Assert.True(listener.Start().IsOk);
        Assert.NotNull(native.InstalledCallback);

        nint r1 = DispatchKey(native.InstalledCallback!, HcAction, WmKeyDown, vkCode: 0x5B, flags: 0); // VK_LWIN -> Zone 0
        Assert.Equal((nint)0x42, r1);
        long t1 = listener.GetSnapshot().LastZone1Ticks;
        Assert.Equal(time.GetTimestamp(), t1);

        time.Advance(TimeSpan.FromMilliseconds(50));
        nint r2 = DispatchKey(native.InstalledCallback!, HcAction, WmKeyUp, vkCode: 0x4A, flags: LlkhfUp); // 'J' UP -> ignored timestamp
        Assert.Equal((nint)0x42, r2);
        Assert.Equal(0, listener.GetSnapshot().LastZone3Ticks);

        time.Advance(TimeSpan.FromMilliseconds(50));
        nint r3 = DispatchKey(native.InstalledCallback!, HcAction, WmSysKeyDown, vkCode: 0x4A, flags: 0); // 'J' SYSKEYDOWN -> Zone 2
        Assert.Equal((nint)0x42, r3);
        Assert.Equal(time.GetTimestamp(), listener.GetSnapshot().LastZone3Ticks);

        nint r4 = DispatchKey(native.InstalledCallback!, nCode: -1, WmKeyDown, vkCode: 0x41, flags: 0);
        Assert.Equal((nint)0x42, r4);
        Assert.Equal(4, native.CallNextCount);
    }

    [Fact]
    public void TypingActivityListener_StartStopLifecycle_InstallsAndRemovesHookLazily()
    {
        var time = new FakeTimeProvider();
        var native = new FakeKeyboardHookNative { NextError = 5 }; // ERROR_ACCESS_DENIED
        using var failing = new TypingActivityListener(native, time);
        HardwareResult denied = failing.Start();
        Assert.False(denied.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, denied.Status);
        Assert.False(failing.IsActive);

        native.NextError = 0;
        using var listener = new TypingActivityListener(native, time);
        Assert.False(listener.IsActive);

        Assert.True(listener.Start().IsOk);
        Assert.True(listener.Start().IsOk); // Idempotent
        Assert.True(listener.IsActive);
        Assert.Equal(1, native.InstallCount);

        time.Advance(TimeSpan.FromSeconds(2));
        DispatchKey(native.InstalledCallback!, HcAction, WmKeyDown, vkCode: 0x0D, flags: 0);
        Assert.True(listener.GetSnapshot().LastZone4Ticks > 0);

        listener.Stop();
        listener.Stop(); // Idempotent
        Assert.False(listener.IsActive);
        Assert.Equal(1, native.UnhookCount);
        Assert.Equal(default, listener.GetSnapshot());
    }

    [Fact]
    public void TypingReactiveEffect_DecaysPulseOverTimeDeterministically_AndRegistersInBuiltIn()
    {
        RgbEffectRegistry registry = RgbEffectRegistry.CreateBuiltIn();
        Assert.True(registry.TryGetEffect("typing-reactive", out IRgbEffect? registered));
        var effect = Assert.IsType<TypingReactiveEffect>(registered);
        Assert.True(effect.Metadata.RequiresTypingHook);
        Assert.False(effect.Metadata.RequiresAudio);
        Assert.False(effect.Metadata.RequiresScreenCapture);

        long freq = TimeSpan.TicksPerSecond;
        long pulseTick = freq * 10; // t = 10s
        var parameters = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: new RgbColor(10, 20, 40),
            SecondaryColor: new RgbColor(255, 80, 0));

        KeyboardZones peakFrame = effect.RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.FromSeconds(10),
            ElapsedStopwatchTicks: pulseTick,
            StopwatchFrequency: freq,
            Brightness: 90,
            Parameters: parameters,
            Typing: new TypingPulseSnapshot(0, pulseTick, 0, 0)));

        Assert.Equal(90, peakFrame.Brightness);
        Assert.Equal(parameters.SecondaryColor, peakFrame.Zone2);
        Assert.True(peakFrame.Zone1.R > parameters.PrimaryColor.R, "Adjacent Zone 1 should receive soft ripple.");
        Assert.True(peakFrame.Zone3.R > parameters.PrimaryColor.R, "Adjacent Zone 3 should receive soft ripple.");
        Assert.Equal(parameters.PrimaryColor, peakFrame.Zone4);

        long midTick = pulseTick + (TimeSpan.TicksPerMillisecond * 250);
        KeyboardZones midFrame = effect.RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.FromSeconds(10.25),
            ElapsedStopwatchTicks: midTick,
            StopwatchFrequency: freq,
            Brightness: 90,
            Parameters: parameters,
            Typing: new TypingPulseSnapshot(0, pulseTick, 0, 0)));

        Assert.True(midFrame.Zone2.R < peakFrame.Zone2.R);
        Assert.True(midFrame.Zone2.R > parameters.PrimaryColor.R);

        long expiredTick = pulseTick + (TimeSpan.TicksPerSecond * 5);
        KeyboardZones expiredFrame = effect.RenderFrame(new RgbFrameContext(
            Elapsed: TimeSpan.FromSeconds(15),
            ElapsedStopwatchTicks: expiredTick,
            StopwatchFrequency: freq,
            Brightness: 90,
            Parameters: parameters,
            Typing: new TypingPulseSnapshot(0, pulseTick, 0, 0)));

        Assert.Equal(parameters.PrimaryColor, expiredFrame.Zone2);
    }

    private static nint DispatchKey(LowLevelKeyboardProc callback, int nCode, nint wParam, int vkCode, uint flags)
    {
        var data = new HookStruct { VkCode = (uint)vkCode, Flags = flags };
        nint ptr = Marshal.AllocHGlobal(Marshal.SizeOf<HookStruct>());
        try
        {
            Marshal.StructureToPtr(data, ptr, fDeleteOld: false);
            return callback(nCode, wParam, ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint DwExtraInfo;
    }

    private sealed class FakeKeyboardHookNative : IKeyboardHookNative
    {
        private nint _nextHandle = 100;

        public LowLevelKeyboardProc? InstalledCallback { get; private set; }
        public int InstallCount { get; private set; }
        public int UnhookCount { get; private set; }
        public int CallNextCount { get; private set; }
        public int NextError { get; set; }

        public nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, out int win32Error)
        {
            if (NextError != 0)
            {
                win32Error = NextError;
                return 0;
            }

            InstalledCallback = lpfn;
            InstallCount++;
            win32Error = 0;
            return _nextHandle++;
        }

        public bool UnhookWindowsHookEx(nint hhk)
        {
            UnhookCount++;
            InstalledCallback = null;
            return true;
        }

        public nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam)
        {
            CallNextCount++;
            return (nint)0x42;
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
