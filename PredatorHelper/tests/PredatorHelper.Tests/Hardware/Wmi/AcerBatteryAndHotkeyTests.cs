using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.Hardware.Wmi;

public class AcerBatteryAndHotkeyTests
{
    private sealed record RecordedCall(
        string ClassName,
        string MethodName,
        IReadOnlyDictionary<string, object> Inputs);

    private sealed class FakeSubscription(string className) : IDisposable
    {
        public string ClassName { get; } = className;
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class FakeWmiTransport : IWmiTransport
    {
        private readonly Queue<Func<RecordedCall, HardwareResult<WmiMethodOutput>>> _methodHandlers = new();
        private readonly Dictionary<string, Func<Action<byte[]>, HardwareResult<IDisposable>>> _eventHandlers =
            new(StringComparer.OrdinalIgnoreCase);

        public List<RecordedCall> Calls { get; } = [];
        public List<string> SubscribedClasses { get; } = [];
        public Dictionary<string, Action<byte[]>> EventCallbacks { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<FakeSubscription> CreatedSubscriptions { get; } = [];

        public void EnqueueResult(HardwareResult<WmiMethodOutput> result) =>
            _methodHandlers.Enqueue(_ => result);

        public void EnqueueOutput(params (string Key, object? Value)[] properties)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in properties)
            {
                dict[key] = value;
            }

            EnqueueResult(HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(dict)));
        }

        public void ConfigureEventFailure(string className, HardwareStatus status, string message)
        {
            _eventHandlers[className] = _ => HardwareResult<IDisposable>.Fail(status, message);
        }

        public void ConfigureEventHandler(string className, Func<Action<byte[]>, HardwareResult<IDisposable>> handler)
        {
            _eventHandlers[className] = handler;
        }

        public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
            string className,
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            var copy = new Dictionary<string, object>(inputs, StringComparer.OrdinalIgnoreCase);
            var call = new RecordedCall(className, methodName, copy);
            Calls.Add(call);

            if (_methodHandlers.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No fake WMI handler queued for {className}.{methodName}.");
            }

            return _methodHandlers.Dequeue()(call);
        }

        public HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail)
        {
            SubscribedClasses.Add(className);
            if (_eventHandlers.TryGetValue(className, out var handler))
            {
                return handler(onEventDetail);
            }

            EventCallbacks[className] = onEventDetail;
            var sub = new FakeSubscription(className);
            CreatedSubscriptions.Add(sub);
            return HardwareResult<IDisposable>.Ok(sub);
        }
    }

    [Theory]
    [InlineData(0x03, 0x01, true, true, true, false)]
    [InlineData(0x03, 0x02, true, false, true, true)]
    [InlineData(0x03, 0x03, true, true, true, true)]
    [InlineData(0x01, 0x00, true, false, false, false)]
    [InlineData(0x00, 0x00, false, false, false, false)]
    public void GetBatteryHealthStatus_DecodesChargeLimitAndCalibrationFlags(
        byte functionList,
        byte statusByte0,
        bool expectedLimitSupported,
        bool expectedLimitEnabled,
        bool expectedCalSupported,
        bool expectedCalActive)
    {
        var transport = new FakeWmiTransport();
        byte[] statusBytes = [statusByte0, 0, 0, 0, 0];
        transport.EnqueueOutput(
            ("uFunctionList", functionList),
            ("uFunctionStatus", statusBytes),
            ("uReturn", new byte[] { 0, 0 }));

        var battery = new AcerBatteryWmi(transport);
        HardwareResult<BatteryHealthState> result = battery.GetBatteryHealthStatus();

        Assert.True(result.IsOk);
        Assert.Single(transport.Calls);
        RecordedCall call = transport.Calls[0];
        Assert.Equal("BatteryControl", call.ClassName);
        Assert.Equal("GetBatteryHealthControlStatus", call.MethodName);
        Assert.Equal((byte)1, Assert.IsType<byte>(call.Inputs["uBatteryNo"]));
        Assert.Equal((byte)0x01, Assert.IsType<byte>(call.Inputs["uFunctionQuery"]));
        byte[] reserved = Assert.IsType<byte[]>(call.Inputs["uReserved"]);
        Assert.Equal(2, reserved.Length);

        BatteryHealthState state = result.Value;
        Assert.Equal(expectedLimitSupported, state.ChargeLimitSupported);
        Assert.Equal(expectedLimitEnabled, state.ChargeLimitEnabled);
        Assert.Equal(expectedCalSupported, state.CalibrationSupported);
        Assert.Equal(expectedCalActive, state.CalibrationActive);
        Assert.Equal(functionList, state.RawFunctionList);
        Assert.Equal(statusBytes, state.RawFunctionStatus);
    }

    [Fact]
    public void GetBatteryHealthStatus_MapsNonZeroReturnToRejected_AndPropagatesTransportFailure()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(
            ("uFunctionList", (byte)0x03),
            ("uFunctionStatus", new byte[5]),
            ("uReturn", new byte[] { 0x05, 0x00 }));
        transport.EnqueueResult(HardwareResult<WmiMethodOutput>.Fail(
            HardwareStatus.AccessDenied,
            "Elevation required."));
        transport.EnqueueOutput(
            ("uFunctionList", (byte)0x01),
            ("uReturn", new byte[] { 0, 0 })); // missing uFunctionStatus

        var battery = new AcerBatteryWmi(transport);

        var rejected = battery.GetBatteryHealthStatus(batteryNo: 2);
        Assert.False(rejected.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, rejected.Status);
        Assert.Equal(5u, rejected.FirmwareCode);
        Assert.Equal((byte)2, Assert.IsType<byte>(transport.Calls[0].Inputs["uBatteryNo"]));

        var denied = battery.GetBatteryHealthStatus();
        Assert.False(denied.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, denied.Status);

        var malformed = battery.GetBatteryHealthStatus();
        Assert.False(malformed.IsOk);
        Assert.Equal(HardwareStatus.TransportError, malformed.Status);
    }

    [Fact]
    public void SetChargeLimit_SendsExactMofParameters_AndMapsNonZeroReturnToRejected()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("uReservedOut", (ushort)0), ("uReturn", (ushort)0));
        transport.EnqueueOutput(("uReservedOut", (ushort)0), ("uReturn", (ushort)0x02));

        var battery = new AcerBatteryWmi(transport);

        HardwareResult okResult = battery.SetChargeLimit(enabled: true);
        Assert.True(okResult.IsOk);

        RecordedCall first = transport.Calls[0];
        Assert.Equal("BatteryControl", first.ClassName);
        Assert.Equal("SetBatteryHealthControl", first.MethodName);
        Assert.Equal((byte)1, Assert.IsType<byte>(first.Inputs["uBatteryNo"]));
        Assert.Equal((byte)0x01, Assert.IsType<byte>(first.Inputs["uFunctionMask"]));
        Assert.Equal((byte)1, Assert.IsType<byte>(first.Inputs["uFunctionStatus"]));
        byte[] reservedIn = Assert.IsType<byte[]>(first.Inputs["uReservedIn"]);
        Assert.Equal(5, reservedIn.Length);

        HardwareResult rejectedResult = battery.SetChargeLimit(enabled: false);
        Assert.False(rejectedResult.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, rejectedResult.Status);
        Assert.Equal(2u, rejectedResult.FirmwareCode);
        Assert.Equal((byte)0, Assert.IsType<byte>(transport.Calls[1].Inputs["uFunctionStatus"]));
    }

    [Fact]
    public void SetCalibrationMode_SendsExactMofParameters_AndMapsNonZeroReturnToRejected()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("uReservedOut", (ushort)0), ("uReturn", (ushort)0));
        transport.EnqueueOutput(("uReservedOut", (ushort)0), ("uReturn", (ushort)1));

        var battery = new AcerBatteryWmi(transport);

        HardwareResult okResult = battery.SetCalibrationMode(enabled: true, batteryNo: 2);
        Assert.True(okResult.IsOk);

        RecordedCall call = transport.Calls[0];
        Assert.Equal("BatteryControl", call.ClassName);
        Assert.Equal("SetBatteryHealthControl", call.MethodName);
        Assert.Equal((byte)2, Assert.IsType<byte>(call.Inputs["uBatteryNo"]));
        Assert.Equal((byte)0x02, Assert.IsType<byte>(call.Inputs["uFunctionMask"]));
        Assert.Equal((byte)1, Assert.IsType<byte>(call.Inputs["uFunctionStatus"]));
        byte[] reservedIn = Assert.IsType<byte[]>(call.Inputs["uReservedIn"]);
        Assert.Equal(5, reservedIn.Length);

        HardwareResult rejected = battery.SetCalibrationMode(enabled: false);
        Assert.False(rejected.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, rejected.Status);
        Assert.Equal(1u, rejected.FirmwareCode);
        Assert.Equal((byte)0, Assert.IsType<byte>(transport.Calls[1].Inputs["uFunctionStatus"]));
    }

    [Fact]
    public void GetBatteryFunctionDataRaw_SendsExactMofParameters_AndChecksReturnCode()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(
            ("uBACStartTime", new byte[] { 0x0C, 0x1E }),
            ("uBACStatus", (byte)0x01),
            ("uBACStopTime", new byte[] { 0x0E, 0x00 }),
            ("uReservedOut", new byte[9]),
            ("uReturnCode", new byte[] { 0x00, 0x00 }));
        transport.EnqueueOutput(("uReturnCode", new byte[] { 0x04, 0x00 }));

        var battery = new AcerBatteryWmi(transport);

        HardwareResult<WmiMethodOutput> ok = battery.GetBatteryFunctionDataRaw(0x02);
        Assert.True(ok.IsOk);
        RecordedCall call = transport.Calls[0];
        Assert.Equal("BatteryControl", call.ClassName);
        Assert.Equal("GetBatteryFunctionData", call.MethodName);
        Assert.Equal((byte)0x02, Assert.IsType<byte>(call.Inputs["uFunctionMask"]));
        byte[] reservedIn = Assert.IsType<byte[]>(call.Inputs["uReservedIn"]);
        Assert.Equal(3, reservedIn.Length);
        Assert.Equal((byte)0x01, ok.Value!.Properties["uBACStatus"]);

        HardwareResult<WmiMethodOutput> rejected = battery.GetBatteryFunctionDataRaw(0x02);
        Assert.False(rejected.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, rejected.Status);
        Assert.Equal(4u, rejected.FirmwareCode);
    }

    [Fact]
    public void BatteryMethods_ReturnTransportError_WhenReturnPropertyIsMissingNullOrUnparseable()
    {
        var transport = new FakeWmiTransport();
        // GetBatteryHealthStatus: missing uReturn, null uReturn, unparseable uReturn
        transport.EnqueueOutput(("uFunctionList", (byte)0x03), ("uFunctionStatus", new byte[5]));
        transport.EnqueueOutput(("uFunctionList", (byte)0x03), ("uFunctionStatus", new byte[5]), ("uReturn", null));
        transport.EnqueueOutput(("uFunctionList", (byte)0x03), ("uFunctionStatus", new byte[5]), ("uReturn", "bad-code"));

        // GetBatteryFunctionDataRaw: missing uReturnCode (e.g. wrong property name), null uReturnCode, empty array
        transport.EnqueueOutput(("uReturn", new byte[] { 0x00, 0x00 }));
        transport.EnqueueOutput(("uReturnCode", null));
        transport.EnqueueOutput(("uReturnCode", Array.Empty<byte>()));

        // SetChargeLimit: missing uReturn, null uReturn
        transport.EnqueueOutput(("uReservedOut", (ushort)0));
        transport.EnqueueOutput(("uReservedOut", (ushort)0), ("uReturn", null));

        var battery = new AcerBatteryWmi(transport);

        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryHealthStatus().Status);
        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryHealthStatus().Status);
        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryHealthStatus().Status);

        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryFunctionDataRaw(0x02).Status);
        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryFunctionDataRaw(0x02).Status);
        Assert.Equal(HardwareStatus.TransportError, battery.GetBatteryFunctionDataRaw(0x02).Status);

        Assert.Equal(HardwareStatus.TransportError, battery.SetChargeLimit(true).Status);
        Assert.Equal(HardwareStatus.TransportError, battery.SetChargeLimit(false).Status);
    }

    [Fact]
    public void AcerHotkeyWatcher_SubscribesToBothEventClasses_AndForwardsPayloads()
    {
        var transport = new FakeWmiTransport();
        using var watcher = new AcerHotkeyWatcher(transport);
        var received = new List<AcerHotkeyEvent>();
        watcher.HotkeyReceived += evt => received.Add(evt);

        HardwareResult startResult = watcher.Start();

        Assert.True(startResult.IsOk);
        Assert.Equal(new[] { "AcerGenericEvent", "APGeEvent" }, transport.SubscribedClasses);
        Assert.Equal(2, transport.CreatedSubscriptions.Count);

        byte[] genericPayload = [0x01, 0x02, 0x10, 0x00];
        byte[] apgePayload = [0x05, 0xAA, 0xBB];
        DateTimeOffset before = DateTimeOffset.UtcNow;

        transport.EventCallbacks["AcerGenericEvent"](genericPayload);
        transport.EventCallbacks["APGeEvent"](apgePayload);

        DateTimeOffset after = DateTimeOffset.UtcNow;

        Assert.Equal(2, received.Count);
        Assert.Equal("AcerGenericEvent", received[0].SourceClass);
        Assert.Equal(genericPayload, received[0].EventDetail);
        Assert.InRange(received[0].Timestamp, before, after);

        Assert.Equal("APGeEvent", received[1].SourceClass);
        Assert.Equal(apgePayload, received[1].EventDetail);
        Assert.InRange(received[1].Timestamp, before, after);

        watcher.Dispose();
        Assert.All(transport.CreatedSubscriptions, sub => Assert.True(sub.IsDisposed));

        // Subsequent events after Dispose should be ignored cleanly.
        transport.EventCallbacks["AcerGenericEvent"]([0x99]);
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public void AcerHotkeyWatcher_Start_DisposesFirstSubscriptionIfSecondFails()
    {
        var transport = new FakeWmiTransport();
        transport.ConfigureEventFailure("APGeEvent", HardwareStatus.AccessDenied, "Access denied.");

        using var watcher = new AcerHotkeyWatcher(transport);
        HardwareResult result = watcher.Start();

        Assert.False(result.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, result.Status);
        Assert.Single(transport.CreatedSubscriptions);
        Assert.True(transport.CreatedSubscriptions[0].IsDisposed);
    }

    [Fact]
    public void AcerHotkeyWatcher_Start_IsIdempotent_AndThrowsObjectDisposedAfterDispose()
    {
        var transport = new FakeWmiTransport();
        var watcher = new AcerHotkeyWatcher(transport);

        Assert.True(watcher.Start().IsOk);
        Assert.True(watcher.Start().IsOk);

        Assert.Equal(2, transport.SubscribedClasses.Count);
        Assert.Equal(2, transport.CreatedSubscriptions.Count);

        watcher.Dispose();
        watcher.Dispose();

        Assert.All(transport.CreatedSubscriptions, sub => Assert.True(sub.IsDisposed));
        Assert.Throws<ObjectDisposedException>(() => watcher.Start());
    }

    [Fact]
    public void AcerHotkeyWatcher_Start_DisposesSubscriptionsAndThrows_IfDisposedMidStart()
    {
        var transport = new FakeWmiTransport();
        var watcher = new AcerHotkeyWatcher(transport);
        FakeSubscription? secondSub = null;

        transport.ConfigureEventHandler("APGeEvent", _ =>
        {
            watcher.Dispose();
            secondSub = new FakeSubscription("APGeEvent");
            transport.CreatedSubscriptions.Add(secondSub);
            return HardwareResult<IDisposable>.Ok(secondSub);
        });

        Assert.Throws<ObjectDisposedException>(() => watcher.Start());
        Assert.NotNull(secondSub);
        Assert.Equal(2, transport.CreatedSubscriptions.Count);
        Assert.All(transport.CreatedSubscriptions, sub => Assert.True(sub.IsDisposed));
    }

    [Theory]
    [InlineData("APGeEvent", new byte[] { 0x07, 0x05, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00 }, true)]
    [InlineData("APGeEvent", new byte[] { 0x07, 0x05 }, true)]
    [InlineData("APGeEvent", new byte[] { 0x07, 0x04, 0x01, 0x00 }, false)]
    [InlineData("APGeEvent", new byte[] { 0x01, 0x05, 0x01, 0x00 }, false)]
    [InlineData("APGeEvent", new byte[] { 0x07 }, false)]
    [InlineData("APGeEvent", new byte[0], false)]
    [InlineData("AcerGenericEvent", new byte[] { 0x07, 0x05, 0x01, 0x00 }, false)]
    public void AcerModeKeyWatcher_IsModeKeyPress_MatchesOnlyTheModeKeyEvent(string sourceClass, byte[] detail, bool expected)
    {
        // 07 05 01 00 … is what one press of the PHN16-71's Mode key sends (recorded on the laptop, BIOS V1.20).
        Assert.Equal(expected, AcerModeKeyWatcher.IsModeKeyPress(new AcerHotkeyEvent(sourceClass, detail, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public void AcerModeKeyWatcher_RaisesOncePerModeKeyEvent_AndStopsAfterDispose()
    {
        var transport = new FakeWmiTransport();
        var watcher = new AcerModeKeyWatcher(transport);
        int presses = 0;
        watcher.ModeKeyPressed += () => presses++;

        Assert.True(watcher.Start().IsOk);
        transport.EventCallbacks["APGeEvent"]([0x07, 0x05, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00]);
        transport.EventCallbacks["APGeEvent"]([0x02, 0x00, 0x00, 0x00]);
        transport.EventCallbacks["AcerGenericEvent"]([0x07, 0x05, 0x01, 0x00]);
        transport.EventCallbacks["APGeEvent"]([0x07, 0x05, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00]);
        Assert.Equal(2, presses);

        watcher.Dispose();
        Assert.All(transport.CreatedSubscriptions, sub => Assert.True(sub.IsDisposed));
        transport.EventCallbacks["APGeEvent"]([0x07, 0x05, 0x01, 0x00]);
        Assert.Equal(2, presses);
    }
}
