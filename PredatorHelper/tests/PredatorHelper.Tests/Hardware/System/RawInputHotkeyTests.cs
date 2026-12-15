using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.Hardware.System;

public sealed class RawInputHotkeyTests
{
    [Fact]
    public void ParseKeyboardRawInput_IgnoresKeyUpBreakFlag_AndPreservesMakeCode()
    {
        var down = RawInputParser.ParseKeyboardRawInput(0x75, 0x02, 0x00, DateTimeOffset.UtcNow);
        Assert.NotNull(down);
        Assert.Equal(RawInputEventKind.Keyboard, down!.Value.Kind);
        Assert.Equal((ushort)0x75, down.Value.MakeCode);
        Assert.Equal((ushort)0x02, down.Value.Flags);

        var up = RawInputParser.ParseKeyboardRawInput(0x75, 0x03, 0x00, DateTimeOffset.UtcNow);
        Assert.Null(up);
    }

    [Fact]
    public void TryMatchPredatorKey_MatchesConfiguredMakeCodeAndE0Flag()
    {
        var evt = new RawInputKeyEvent(RawInputEventKind.Keyboard, 0x75, 0x02, 0x00, null, DateTimeOffset.UtcNow);
        Assert.True(RawInputParser.TryMatchPredatorKey(evt, 0x75, 0x02));
        Assert.False(RawInputParser.TryMatchPredatorKey(evt, 0x75, 0x00));
        Assert.False(RawInputParser.TryMatchPredatorKey(evt, 0x74, 0x02));

        var keyUpEvt = new RawInputKeyEvent(RawInputEventKind.Keyboard, 0x75, 0x03, 0x00, null, DateTimeOffset.UtcNow);
        Assert.False(RawInputParser.TryMatchPredatorKey(keyUpEvt, 0x75, 0x02));

        var hidEvt = new RawInputKeyEvent(RawInputEventKind.Hid, 0x75, 0x02, 0x00, [0x01], DateTimeOffset.UtcNow);
        Assert.False(RawInputParser.TryMatchPredatorKey(hidEvt, 0x75, 0x02));
    }

    [Fact]
    public void RawInputHotkeyListener_StartAndDispose_ExitsCleanlyWithoutHanging()
    {
        using var listener = new RawInputHotkeyListener();
        HardwareResult startResult = listener.Start();

        // In normal interactive Windows sessions Start() succeeds; in headless/restricted
        // environments it must fail cleanly rather than throwing or hanging.
        Assert.True(
            startResult.IsOk || startResult.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied,
            $"Unexpected start result: {startResult.Status} - {startResult.Message}");

        // Second Start() call while active or after clean failure must be safe.
        if (startResult.IsOk)
        {
            Assert.True(listener.Start().IsOk);
        }

        listener.Dispose();
        listener.Dispose();

        Assert.Throws<ObjectDisposedException>(() => { _ = listener.Start(); });
    }

    [Fact]
    public void AcerGamingMiscIds_ExposesVerifiedPhn1671ActiveIds()
    {
        byte[] expected =
        [
            AcerGamingMiscIds.Setting01,
            AcerGamingMiscIds.GpuMode,
            AcerGamingMiscIds.BootAnimationSound,
            AcerGamingMiscIds.Setting07,
            AcerGamingMiscIds.Setting08,
            AcerGamingMiscIds.GpuModeSupported,
            AcerGamingMiscIds.SupportedProfiles,
            AcerGamingMiscIds.PlatformProfile,
        ];

        Assert.Equal(new byte[] { 0x01, 0x02, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B }, expected);
        Assert.Equal(expected, AcerGamingMiscIds.Phn1671ActiveMiscIds);
    }
}
