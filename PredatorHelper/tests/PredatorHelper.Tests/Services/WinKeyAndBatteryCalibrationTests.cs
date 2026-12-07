using System.Runtime.InteropServices;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Hardware.Wmi;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class WinKeyAndBatteryCalibrationTests
{
    private sealed class FakeKeyboardHookNative : IKeyboardHookNative
    {
        private nint _nextHandle = new(0x1000);

        public int SetHookCount { get; private set; }
        public int UnhookCount { get; private set; }
        public int CallNextHookCount { get; private set; }
        public nint LastCallNextHookHandle { get; private set; } = new(-1);
        public int? LastHookId { get; private set; }
        public LowLevelKeyboardProc? CapturedProc { get; private set; }
        public List<nint> UnhookedHandles { get; } = [];

        public bool FailNextSetHook { get; set; }
        public int NextSetHookError { get; set; } = 5;
        public bool FailNextUnhook { get; set; }

        public nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, out int win32Error)
        {
            SetHookCount++;
            LastHookId = idHook;
            CapturedProc = lpfn;

            if (FailNextSetHook)
            {
                FailNextSetHook = false;
                win32Error = NextSetHookError;
                return 0;
            }

            win32Error = 0;
            nint handle = _nextHandle;
            _nextHandle = new nint(_nextHandle.ToInt64() + 1);
            return handle;
        }

        public bool UnhookWindowsHookEx(nint hhk)
        {
            UnhookCount++;
            UnhookedHandles.Add(hhk);

            if (FailNextUnhook)
            {
                FailNextUnhook = false;
                return false;
            }

            return true;
        }

        public nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam)
        {
            CallNextHookCount++;
            LastCallNextHookHandle = hhk;
            return new nint(42);
        }
    }

    private sealed class FakeAcerBatteryWmi : IAcerBatteryWmi
    {
        private readonly Queue<HardwareResult<BatteryHealthState>> _healthResponses = new();

        public int GetHealthCount { get; private set; }
        public List<bool> SetChargeLimitCalls { get; } = [];
        public List<bool> SetCalibrationModeCalls { get; } = [];

        public HardwareResult<BatteryHealthState>? DefaultHealthResponse { get; set; }
        public HardwareResult NextSetChargeLimitResult { get; set; } = HardwareResult.Ok();
        public HardwareResult NextSetCalibrationModeResult { get; set; } = HardwareResult.Ok();

        public void EnqueueHealth(BatteryHealthState state) =>
            _healthResponses.Enqueue(HardwareResult<BatteryHealthState>.Ok(state));

        public void EnqueueHealthFailure(HardwareStatus status, string message, uint firmwareCode = 0) =>
            _healthResponses.Enqueue(HardwareResult<BatteryHealthState>.Fail(status, message, firmwareCode));

        public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1)
        {
            GetHealthCount++;
            if (_healthResponses.Count > 0)
            {
                return _healthResponses.Dequeue();
            }

            if (DefaultHealthResponse.HasValue)
            {
                return DefaultHealthResponse.Value;
            }

            throw new InvalidOperationException("No fake BatteryHealthState response queued.");
        }

        public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1)
        {
            SetChargeLimitCalls.Add(enabled);
            return NextSetChargeLimitResult;
        }

        public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1)
        {
            SetCalibrationModeCalls.Add(enabled);
            return NextSetCalibrationModeResult;
        }

        public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask) =>
            throw new NotSupportedException();
    }

    private static BatteryHealthState MakeHealth(
        bool chargeLimitSupported = true,
        bool chargeLimitEnabled = false,
        bool calibrationSupported = true,
        bool calibrationActive = false) =>
        new(
            ChargeLimitSupported: chargeLimitSupported,
            ChargeLimitEnabled: chargeLimitEnabled,
            CalibrationSupported: calibrationSupported,
            CalibrationActive: calibrationActive,
            RawFunctionList: (byte)((chargeLimitSupported ? 0x01 : 0x00) | (calibrationSupported ? 0x02 : 0x00)),
            RawFunctionStatus: [(byte)((chargeLimitEnabled ? 0x01 : 0x00) | (calibrationActive ? 0x02 : 0x00)), 0, 0, 0, 0]);

    private static HardwareResult<BatteryTelemetry> MakeTelemetry(int? percent = 80, bool? onAcPower = true) =>
        HardwareResult<BatteryTelemetry>.Ok(new BatteryTelemetry(
            Percent: percent,
            OnAcPower: onAcPower,
            DesignCapacityMwh: 90000,
            FullChargeCapacityMwh: 85000,
            WearPercent: 5.56,
            CycleCount: 25,
            ChargeRateMw: onAcPower == true ? 25000 : 0,
            DischargeRateMw: onAcPower == false ? 18000 : 0));

    [Theory]
    [InlineData(0x5B, true, true)]   // VK_LWIN
    [InlineData(0x5C, true, true)]   // VK_RWIN
    [InlineData(0x5D, true, true)]   // VK_APPS
    [InlineData(0x5B, false, false)]
    [InlineData(0x5C, false, false)]
    [InlineData(0x5D, false, false)]
    [InlineData(0x41, true, false)]  // VK_A
    [InlineData(0x41, false, false)]
    [InlineData(0x1B, true, false)]  // VK_ESCAPE
    [InlineData(0x1B, false, false)]
    public void ShouldBlockVirtualKey_BlocksOnlyWinAndMenuKeysWhenLocked(
        int vkCode,
        bool isLocked,
        bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, WindowsKeyFilter.ShouldBlockVirtualKey(vkCode, isLocked));
    }

    [Theory]
    [InlineData(0, 0x0100, 0u, 0x5B, true, true)]     // WM_KEYDOWN + VK_LWIN while locked -> block
    [InlineData(0, 0x0104, 0x01u, 0x5C, true, true)]  // WM_SYSKEYDOWN + VK_RWIN while locked -> block
    [InlineData(0, 0x0100, 0u, 0x5D, true, true)]     // WM_KEYDOWN + VK_APPS while locked -> block
    [InlineData(0, 0x0101, 0x80u, 0x5B, true, false)] // WM_KEYUP -> pass through so held keys never stick
    [InlineData(0, 0x0105, 0x81u, 0x5C, true, false)] // WM_SYSKEYUP -> pass through so held keys never stick
    [InlineData(0, 0x0100, 0x80u, 0x5B, true, false)] // LLKHF_UP flag set -> pass through
    [InlineData(-1, 0x0100, 0u, 0x5B, true, false)]   // nCode < 0 -> pass through
    [InlineData(0, 0x0100, 0u, 0x5B, false, false)]   // unlocked -> pass through
    [InlineData(0, 0x0100, 0u, 0x41, true, false)]    // VK_A -> pass through
    public void ShouldBlockKeyboardMessage_BlocksOnlyKeyDown_AndAlwaysPassesKeyUp(
        int nCode,
        int wParam,
        uint flags,
        int vkCode,
        bool isLocked,
        bool expectedBlocked)
    {
        Assert.Equal(
            expectedBlocked,
            WindowsKeyFilter.ShouldBlockKeyboardMessage(nCode, new nint(wParam), flags, vkCode, isLocked));
    }

    [Fact]
    public void LowLevelKeyboardCallback_BlocksWinKeyDown_AndPassesThroughKeyUpAndNonWinKeys()
    {
        var native = new FakeKeyboardHookNative();
        using var filter = new WindowsKeyFilter(native);

        Assert.True(filter.SetLocked(true).IsOk);
        Assert.NotNull(native.CapturedProc);
        LowLevelKeyboardProc proc = native.CapturedProc!;

        nint lParam = Marshal.AllocHGlobal(24);
        try
        {
            void WriteHookStruct(uint vkCode, uint flags)
            {
                Marshal.WriteInt32(lParam, 0, unchecked((int)vkCode));
                Marshal.WriteInt32(lParam, 4, 0);
                Marshal.WriteInt32(lParam, 8, unchecked((int)flags));
                Marshal.WriteInt32(lParam, 12, 0);
                Marshal.WriteIntPtr(lParam, 16, 0);
            }

            WriteHookStruct(0x5B, 0x01); // VK_LWIN down
            Assert.Equal((nint)1, proc(0, 0x0100, lParam));
            Assert.Equal(0, native.CallNextHookCount);

            WriteHookStruct(0x5C, 0x01); // VK_RWIN syskeydown
            Assert.Equal((nint)1, proc(0, 0x0104, lParam));
            Assert.Equal(0, native.CallNextHookCount);

            WriteHookStruct(0x5D, 0x00); // VK_APPS down
            Assert.Equal((nint)1, proc(0, 0x0100, lParam));
            Assert.Equal(0, native.CallNextHookCount);

            WriteHookStruct(0x5B, 0x81); // VK_LWIN keyup -> must pass through
            Assert.Equal((nint)42, proc(0, 0x0101, lParam));
            Assert.Equal(1, native.CallNextHookCount);
            Assert.Equal(nint.Zero, native.LastCallNextHookHandle);

            WriteHookStruct(0x5C, 0x81); // VK_RWIN syskeyup -> must pass through
            Assert.Equal((nint)42, proc(0, 0x0105, lParam));
            Assert.Equal(2, native.CallNextHookCount);
            Assert.Equal(nint.Zero, native.LastCallNextHookHandle);

            WriteHookStruct(0x41, 0x00); // VK_A down -> pass through
            Assert.Equal((nint)42, proc(0, 0x0100, lParam));
            Assert.Equal(3, native.CallNextHookCount);
            Assert.Equal(nint.Zero, native.LastCallNextHookHandle);

            WriteHookStruct(0x5B, 0x00); // nCode < 0 -> pass through
            Assert.Equal((nint)42, proc(-1, 0x0100, lParam));
            Assert.Equal(4, native.CallNextHookCount);
            Assert.Equal(nint.Zero, native.LastCallNextHookHandle);
        }
        finally
        {
            Marshal.FreeHGlobal(lParam);
        }
    }

    [Fact]
    public void WindowsKeyFilter_UnlockAndDispose_AlwaysUnhook()
    {
        var native = new FakeKeyboardHookNative();
        var filter = new WindowsKeyFilter(native);

        Assert.False(filter.IsLocked);
        Assert.Equal(0, native.SetHookCount);
        Assert.Equal(0, native.UnhookCount);

        Assert.True(filter.SetLocked(true).IsOk);
        Assert.True(filter.IsLocked);
        Assert.Equal(1, native.SetHookCount);
        Assert.Equal(WindowsKeyFilter.WhKeyboardLl, native.LastHookId);

        // Idempotent lock does not double-install hooks.
        Assert.True(filter.SetLocked(true).IsOk);
        Assert.Equal(1, native.SetHookCount);

        Assert.True(filter.SetLocked(false).IsOk);
        Assert.False(filter.IsLocked);
        Assert.Equal(1, native.UnhookCount);

        // Idempotent unlock does not call UnhookWindowsHookEx again.
        Assert.True(filter.SetLocked(false).IsOk);
        Assert.Equal(1, native.UnhookCount);

        Assert.True(filter.SetLocked(true).IsOk);
        Assert.True(filter.IsLocked);
        Assert.Equal(2, native.SetHookCount);

        filter.Dispose();
        Assert.Equal(2, native.UnhookCount);
        Assert.False(filter.IsLocked);

        // Idempotent Dispose.
        filter.Dispose();
        Assert.Equal(2, native.UnhookCount);
        Assert.False(filter.IsLocked);

        Assert.Throws<ObjectDisposedException>(() => filter.SetLocked(true));
        Assert.Throws<ObjectDisposedException>(() => filter.SetLocked(false));
    }

    [Fact]
    public void WindowsKeyFilter_WhenSetHookOrUnhookFails_MapsStatusAndNeverStaysStuckLocked()
    {
        var native = new FakeKeyboardHookNative
        {
            FailNextSetHook = true,
            NextSetHookError = 5,
        };
        using var filter = new WindowsKeyFilter(native);

        HardwareResult denied = filter.SetLocked(true);
        Assert.False(denied.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, denied.Status);
        Assert.False(filter.IsLocked);
        Assert.Equal(0, native.UnhookCount);

        native.FailNextSetHook = true;
        native.NextSetHookError = 1428;
        HardwareResult unavailable = filter.SetLocked(true);
        Assert.False(unavailable.IsOk);
        Assert.Equal(HardwareStatus.Unavailable, unavailable.Status);
        Assert.False(filter.IsLocked);

        Assert.True(filter.SetLocked(true).IsOk);
        Assert.True(filter.IsLocked);

        native.FailNextUnhook = true;
        HardwareResult unhookFail = filter.SetLocked(false);
        Assert.False(unhookFail.IsOk);
        Assert.False(filter.IsLocked);
    }

    [Fact]
    public void BatteryCalibrationController_StartsPollsCompletes_AndRestoresPrior80Limit()
    {
        var batteryWmi = new FakeAcerBatteryWmi();
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        var controller = new BatteryCalibrationController(
            batteryWmi,
            () => MakeTelemetry(percent: 90, onAcPower: true));

        Assert.Equal(BatteryCalibrationPhase.Idle, controller.CurrentStatus.Phase);

        HardwareResult startRes = controller.StartCalibration();
        Assert.True(startRes.IsOk);
        Assert.Equal(new[] { true }, batteryWmi.SetCalibrationModeCalls);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);
        Assert.True(controller.CurrentStatus.PreviousChargeLimit80);
        Assert.Equal(90, controller.CurrentStatus.BatteryPercent);
        Assert.True(controller.CurrentStatus.OnAcPower);

        HardwareResult<BatteryCalibrationStatus> poll1 = controller.PollStatus();
        Assert.True(poll1.IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, poll1.Value!.Phase);
        Assert.Empty(batteryWmi.SetChargeLimitCalls);

        HardwareResult<BatteryCalibrationStatus> poll2 = controller.PollStatus();
        Assert.True(poll2.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, poll2.Value!.Phase);
        Assert.Equal(new[] { true }, batteryWmi.SetChargeLimitCalls);

        // Subsequent poll after completion does not re-trigger WMI or SetChargeLimit.
        HardwareResult<BatteryCalibrationStatus> poll3 = controller.PollStatus();
        Assert.True(poll3.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, poll3.Value!.Phase);
        Assert.Single(batteryWmi.SetChargeLimitCalls);
        Assert.Equal(3, batteryWmi.GetHealthCount);
    }

    [Fact]
    public void BatteryCalibrationController_DoesNotRestoreLimit_WhenPriorLimitOffOrStillEnabled()
    {
        var batteryNoCap = new FakeAcerBatteryWmi();
        batteryNoCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));
        batteryNoCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        batteryNoCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        var ctrl1 = new BatteryCalibrationController(batteryNoCap, () => MakeTelemetry(80, true));
        Assert.True(ctrl1.StartCalibration().IsOk);
        Assert.True(ctrl1.PollStatus().IsOk);
        HardwareResult<BatteryCalibrationStatus> done1 = ctrl1.PollStatus();
        Assert.True(done1.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, done1.Value!.Phase);
        Assert.Empty(batteryNoCap.SetChargeLimitCalls);

        var batteryKeptCap = new FakeAcerBatteryWmi();
        batteryKeptCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        batteryKeptCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: true));
        batteryKeptCap.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));

        var ctrl2 = new BatteryCalibrationController(batteryKeptCap, () => MakeTelemetry(80, true));
        Assert.True(ctrl2.StartCalibration().IsOk);
        Assert.True(ctrl2.PollStatus().IsOk);
        HardwareResult<BatteryCalibrationStatus> done2 = ctrl2.PollStatus();
        Assert.True(done2.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, done2.Value!.Phase);
        Assert.Empty(batteryKeptCap.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_Cancel_DisablesCalibrationAndRestoresPrior80Limit()
    {
        var batteryWmi = new FakeAcerBatteryWmi();
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));

        var controller = new BatteryCalibrationController(
            batteryWmi,
            () => MakeTelemetry(percent: 75, onAcPower: true));

        Assert.True(controller.StartCalibration().IsOk);

        HardwareResult cancelRes = controller.CancelCalibration();
        Assert.True(cancelRes.IsOk);
        Assert.Equal(new[] { true, false }, batteryWmi.SetCalibrationModeCalls);
        Assert.Equal(new[] { true }, batteryWmi.SetChargeLimitCalls);
        Assert.Equal(BatteryCalibrationPhase.Cancelled, controller.CurrentStatus.Phase);

        // Idempotent second cancel makes no additional WMI calls.
        Assert.True(controller.CancelCalibration().IsOk);
        Assert.Equal(2, batteryWmi.SetCalibrationModeCalls.Count);
        Assert.Single(batteryWmi.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_AcDisconnect_RejectsStartAndAbortsActiveCalibration()
    {
        var batteryWmi = new FakeAcerBatteryWmi();
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));

        bool onAc = false;
        var controller = new BatteryCalibrationController(
            batteryWmi,
            () => MakeTelemetry(percent: 60, onAcPower: onAc));

        HardwareResult startOnBattery = controller.StartCalibration();
        Assert.False(startOnBattery.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, startOnBattery.Status);
        Assert.Empty(batteryWmi.SetCalibrationModeCalls);
        Assert.Equal(BatteryCalibrationPhase.Failed, controller.CurrentStatus.Phase);
        Assert.False(controller.CurrentStatus.OnAcPower);

        // Now plug in AC and start calibration, then unplug AC mid-calibration.
        onAc = true;
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));

        Assert.True(controller.StartCalibration().IsOk);
        Assert.True(controller.PollStatus().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);

        onAc = false;
        HardwareResult<BatteryCalibrationStatus> abortPoll = controller.PollStatus();
        Assert.True(abortPoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Failed, abortPoll.Value!.Phase);
        Assert.False(abortPoll.Value.OnAcPower);
        Assert.Equal(new[] { true, false }, batteryWmi.SetCalibrationModeCalls);
        Assert.Equal(new[] { true }, batteryWmi.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_AllowsStartWhenTelemetryUnavailable_AndHandlesUnsupportedOrWmiFailures()
    {
        var unsupportedWmi = new FakeAcerBatteryWmi();
        unsupportedWmi.EnqueueHealth(MakeHealth(calibrationSupported: false));
        var unsupportedController = new BatteryCalibrationController(
            unsupportedWmi,
            () => HardwareResult<BatteryTelemetry>.Fail(HardwareStatus.Unavailable, "No battery telemetry."));

        HardwareResult unsupportedRes = unsupportedController.StartCalibration();
        Assert.False(unsupportedRes.IsOk);
        Assert.Equal(HardwareStatus.Unavailable, unsupportedRes.Status);
        Assert.Empty(unsupportedWmi.SetCalibrationModeCalls);
        Assert.Equal(BatteryCalibrationPhase.Failed, unsupportedController.CurrentStatus.Phase);

        var unavailableTelemetryWmi = new FakeAcerBatteryWmi();
        unavailableTelemetryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        unavailableTelemetryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        unavailableTelemetryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        var controller = new BatteryCalibrationController(
            unavailableTelemetryWmi,
            () => HardwareResult<BatteryTelemetry>.Fail(HardwareStatus.Unavailable, "Telemetry unreadable."));

        Assert.True(controller.StartCalibration().IsOk);
        Assert.Null(controller.CurrentStatus.OnAcPower);
        Assert.True(controller.PollStatus().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);

        HardwareResult<BatteryCalibrationStatus> completed = controller.PollStatus();
        Assert.True(completed.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, completed.Value!.Phase);
        Assert.Equal(new[] { true }, unavailableTelemetryWmi.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_DisposeSafety_IsIdempotentAndGuardsSubsequentCalls()
    {
        var batteryWmi = new FakeAcerBatteryWmi();
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));

        var controller = new BatteryCalibrationController(batteryWmi, () => MakeTelemetry(85, true));
        Assert.True(controller.StartCalibration().IsOk);

        // Dispose must not issue unexpected WMI mutations or throw even if disposed multiple times.
        controller.Dispose();
        controller.Dispose();

        Assert.Equal(new[] { true }, batteryWmi.SetCalibrationModeCalls);
        Assert.Empty(batteryWmi.SetChargeLimitCalls);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);

        Assert.Throws<ObjectDisposedException>(() => controller.StartCalibration());
        Assert.Throws<ObjectDisposedException>(() => controller.PollStatus());
        Assert.Throws<ObjectDisposedException>(() => controller.CancelCalibration());
    }

    [Fact]
    public void BatteryCalibrationController_AcDisconnectWhenFirmwareAlreadyStopped_MarksFailedAndRestores80Limit()
    {
        var batteryWmi = new FakeAcerBatteryWmi();
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        batteryWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        bool onAc = true;
        using var controller = new BatteryCalibrationController(
            batteryWmi,
            () => MakeTelemetry(percent: 55, onAcPower: onAc));

        Assert.True(controller.StartCalibration().IsOk);
        Assert.True(controller.PollStatus().IsOk);

        // AC unplugged and firmware already cleared CalibrationActive -> must be Failed, not Completed.
        onAc = false;
        HardwareResult<BatteryCalibrationStatus> poll = controller.PollStatus();
        Assert.True(poll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Failed, poll.Value!.Phase);
        Assert.False(poll.Value.OnAcPower);
        Assert.Equal(new[] { true }, batteryWmi.SetCalibrationModeCalls); // no redundant SetCalibrationMode(false)
        Assert.Equal(new[] { true }, batteryWmi.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_CancelWithoutPriorLimit_AndFailurePropagation()
    {
        // Cancel when PreviousChargeLimit80 == false must not enable 80% limit.
        var noCapWmi = new FakeAcerBatteryWmi();
        noCapWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        using var noCapCtrl = new BatteryCalibrationController(noCapWmi, () => MakeTelemetry(70, true));
        Assert.True(noCapCtrl.StartCalibration().IsOk);
        Assert.True(noCapCtrl.CancelCalibration().IsOk);
        Assert.Equal(new[] { true, false }, noCapWmi.SetCalibrationModeCalls);
        Assert.Empty(noCapWmi.SetChargeLimitCalls);
        Assert.Equal(BatteryCalibrationPhase.Cancelled, noCapCtrl.CurrentStatus.Phase);

        // Cancel when SetCalibrationMode(false) fails still attempts SetChargeLimit(true) and keeps ActiveInFirmware on transient error.
        var cancelFailWmi = new FakeAcerBatteryWmi();
        cancelFailWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        using var cancelFailCtrl = new BatteryCalibrationController(cancelFailWmi, () => MakeTelemetry(70, true));
        Assert.True(cancelFailCtrl.StartCalibration().IsOk);

        cancelFailWmi.NextSetCalibrationModeResult = HardwareResult.Fail(HardwareStatus.TransportError, "WMI timeout");
        HardwareResult cancelErr = cancelFailCtrl.CancelCalibration();
        Assert.False(cancelErr.IsOk);
        Assert.Equal(HardwareStatus.TransportError, cancelErr.Status);
        Assert.Equal(new[] { true }, cancelFailWmi.SetChargeLimitCalls);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, cancelFailCtrl.CurrentStatus.Phase);

        // Completion restore failure returns failure while marking Completed.
        var restoreFailWmi = new FakeAcerBatteryWmi();
        restoreFailWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        restoreFailWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        restoreFailWmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));
        restoreFailWmi.NextSetChargeLimitResult = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "FW error", 0x09);

        using var restoreFailCtrl = new BatteryCalibrationController(restoreFailWmi, () => MakeTelemetry(95, true));
        Assert.True(restoreFailCtrl.StartCalibration().IsOk);
        Assert.True(restoreFailCtrl.PollStatus().IsOk);
        HardwareResult<BatteryCalibrationStatus> completeRes = restoreFailCtrl.PollStatus();
        Assert.False(completeRes.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, completeRes.Status);
        Assert.Equal(0x09u, completeRes.FirmwareCode);
        Assert.Equal(BatteryCalibrationPhase.Completed, restoreFailCtrl.CurrentStatus.Phase);
    }

    [Fact]
    public void BatteryCalibrationController_PollFromIdle_ObservesExternalCalibration_AndPropagatesWmiErrors()
    {
        var wmi = new FakeAcerBatteryWmi();
        wmi.EnqueueHealthFailure(HardwareStatus.AccessDenied, "Elevation required.", 5u);
        wmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: true));
        wmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: false, calibrationActive: false));

        using var controller = new BatteryCalibrationController(wmi, () => MakeTelemetry(88, true));

        HardwareResult<BatteryCalibrationStatus> deniedPoll = controller.PollStatus();
        Assert.False(deniedPoll.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, deniedPoll.Status);
        Assert.Equal(5u, deniedPoll.FirmwareCode);

        HardwareResult<BatteryCalibrationStatus> activePoll = controller.PollStatus();
        Assert.True(activePoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, activePoll.Value!.Phase);

        HardwareResult<BatteryCalibrationStatus> completedPoll = controller.PollStatus();
        Assert.True(completedPoll.IsOk);
        Assert.Equal(BatteryCalibrationPhase.Completed, completedPoll.Value!.Phase);
        Assert.Empty(wmi.SetChargeLimitCalls);
    }

    [Fact]
    public void BatteryCalibrationController_HandlesStartFailures_AndIdempotentSecondStart()
    {
        var wmi = new FakeAcerBatteryWmi();
        using var controller = new BatteryCalibrationController(wmi, () => MakeTelemetry(90, true));

        // 1. GetBatteryHealthStatus failure during StartCalibration -> Failed, no SetCalibrationMode call.
        wmi.EnqueueHealthFailure(HardwareStatus.AccessDenied, "Elevation required.", 5u);
        HardwareResult healthFailure = controller.StartCalibration();
        Assert.False(healthFailure.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, healthFailure.Status);
        Assert.Equal(5u, healthFailure.FirmwareCode);
        Assert.Equal(BatteryCalibrationPhase.Failed, controller.CurrentStatus.Phase);
        Assert.Equal("Elevation required.", controller.CurrentStatus.Message);
        Assert.Empty(wmi.SetCalibrationModeCalls);

        // 2. SetCalibrationMode(true) failure -> Failed with preserved PreviousChargeLimit80 and firmware error.
        wmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        wmi.NextSetCalibrationModeResult = HardwareResult.Fail(
            HardwareStatus.RejectedByFirmware,
            "Firmware refused calibration.",
            0x12u);

        HardwareResult modeFailure = controller.StartCalibration();
        Assert.False(modeFailure.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, modeFailure.Status);
        Assert.Equal(0x12u, modeFailure.FirmwareCode);
        Assert.Equal(BatteryCalibrationPhase.Failed, controller.CurrentStatus.Phase);
        Assert.True(controller.CurrentStatus.PreviousChargeLimit80);
        Assert.Equal(90, controller.CurrentStatus.BatteryPercent);
        Assert.True(controller.CurrentStatus.OnAcPower);
        Assert.Equal("Firmware refused calibration.", controller.CurrentStatus.Message);
        Assert.Equal(new[] { true }, wmi.SetCalibrationModeCalls);

        // 3. Successful StartCalibration followed by idempotent second StartCalibration while ActiveInFirmware.
        wmi.NextSetCalibrationModeResult = HardwareResult.Ok();
        wmi.EnqueueHealth(MakeHealth(chargeLimitEnabled: true, calibrationActive: false));
        Assert.True(controller.StartCalibration().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);
        int healthCountAfterStart = wmi.GetHealthCount;
        int setModeCountAfterStart = wmi.SetCalibrationModeCalls.Count;

        // No additional health response queued: second StartCalibration returns Ok without invoking WMI.
        Assert.True(controller.StartCalibration().IsOk);
        Assert.Equal(BatteryCalibrationPhase.ActiveInFirmware, controller.CurrentStatus.Phase);
        Assert.Equal(healthCountAfterStart, wmi.GetHealthCount);
        Assert.Equal(setModeCountAfterStart, wmi.SetCalibrationModeCalls.Count);
    }
}
