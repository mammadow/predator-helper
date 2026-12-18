using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.Hardware.Wmi;

public class AcerGamingWmiTests
{
    private sealed record RecordedCall(
        string ClassName,
        string MethodName,
        IReadOnlyDictionary<string, object> Inputs);

    private sealed class FakeWmiTransport : IWmiTransport
    {
        private readonly Queue<Func<RecordedCall, HardwareResult<WmiMethodOutput>>> _handlers = new();

        public List<RecordedCall> Calls { get; } = [];

        public void EnqueueResult(HardwareResult<WmiMethodOutput> result) =>
            _handlers.Enqueue(_ => result);

        public void EnqueueOutput(params (string Key, object? Value)[] properties)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in properties)
            {
                dict[key] = value;
            }

            EnqueueResult(HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(dict)));
        }

        public void EnqueueHandler(Func<RecordedCall, HardwareResult<WmiMethodOutput>> handler) =>
            _handlers.Enqueue(handler);

        /// <summary>Queues a <c>GetGamingKBBacklight</c> reply laid out like the PHN16-71's 15 bytes.</summary>
        public void EnqueueKeyboardEffectReply(PulsarEffect effect, byte brightness, RgbColor color = default) =>
            EnqueueOutput(
                ("gmOutput", new byte[] { (byte)effect, 0, brightness, 0, 1, color.R, color.G, color.B, 0, 0, 0, 0, 0, 0, 0 }),
                ("gmReturn", 0u));

        public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
            string className,
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            var copy = new Dictionary<string, object>(inputs, StringComparer.OrdinalIgnoreCase);
            var call = new RecordedCall(className, methodName, copy);
            Calls.Add(call);

            if (_handlers.Count == 0)
            {
                throw new InvalidOperationException(
                    $"No fake WMI handler queued for {className}.{methodName}.");
            }

            return _handlers.Dequeue()(call);
        }

        public HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail) =>
            HardwareResult<IDisposable>.Fail(HardwareStatus.Unavailable, "Not configured in test.");
    }

    [Fact]
    public void PackFanBehavior_MatchesVerifiedTurboBitmask()
    {
        ulong packed = AcerGamingPayload.PackFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max);
        Assert.Equal(0x820009UL, packed);

        ulong simulatedOutput =
            ((ulong)FanMode.Max << 8) |
            ((ulong)FanMode.Max << 14);
        var (status, state) = AcerGamingPayload.UnpackFanBehavior(simulatedOutput);
        Assert.Equal((byte)0, status);
        Assert.Equal(FanMode.Max, state.CpuMode);
        Assert.Equal(FanMode.Max, state.GpuMode);

        ulong customAutoOutput =
            0x02UL |
            ((ulong)FanMode.Custom << 8) |
            ((ulong)FanMode.Auto << 14);
        var (status2, state2) = AcerGamingPayload.UnpackFanBehavior(customAutoOutput);
        Assert.Equal((byte)0x02, status2);
        Assert.Equal(FanMode.Custom, state2.CpuMode);
        Assert.Equal(FanMode.Auto, state2.GpuMode);
    }

    [Fact]
    public void PackMiscAndSysInfoAndFanSpeed_RoundTripAndClamp()
    {
        Assert.Equal(0x050BUL, AcerGamingPayload.PackMiscSet(0x0B, 0x05));
        var misc = AcerGamingPayload.UnpackMiscGet(0x0000000000000400UL);
        Assert.Equal((byte)0x00, misc.Status);
        Assert.Equal((byte)0x04, misc.Value);

        Assert.Equal(0x0A01u, AcerGamingPayload.PackSysInfoCommand(0x0001, 0x0A));
        Assert.Equal(0x0000u, AcerGamingPayload.PackSysInfoCommand(0x0000));
        var reading = AcerGamingPayload.UnpackSysInfoReading(0x00096000UL);
        Assert.Equal((byte)0x00, reading.Status);
        Assert.Equal((ushort)2400, reading.Value);

        Assert.Equal(0x6401UL, AcerGamingPayload.PackFanSpeed(0x01, 200));
        Assert.Equal(0x0008UL, AcerGamingPayload.PackFanSpeed(0x08, 0));

        var rgb = new RgbColor(0x11, 0x22, 0x33);
        Assert.Equal(0x33221104UL, AcerGamingPayload.PackRgbZone(0x04, rgb));

        var pulsar = AcerGamingPayload.PackPulsarEffect(
            new PulsarEffectConfig(PulsarEffect.Wave, Speed: 5, Brightness: 150, Direction: 2, Color: rgb));
        Assert.Equal(16, pulsar.Length);
        Assert.Equal((byte)PulsarEffect.Wave, pulsar[0]);
        Assert.Equal((byte)5, pulsar[1]);
        Assert.Equal((byte)100, pulsar[2]);
        Assert.Equal((byte)0, pulsar[3]);
        Assert.Equal((byte)2, pulsar[4]);
        Assert.Equal((byte)0x11, pulsar[5]);
        Assert.Equal((byte)0x22, pulsar[6]);
        Assert.Equal((byte)0x33, pulsar[7]);
        Assert.Equal((byte)0, pulsar[8]);
        Assert.Equal((byte)1, pulsar[9]);
    }

    [Fact]
    public void SetThermalMode_PacksMiscSetting0x0B_AndReturnsRejectedOnNonZeroStatus()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("gmOutput", 0x00000001u));
        var wmi = new AcerGamingWmi(transport);

        HardwareResult result = wmi.SetThermalMode(ThermalMode.Turbo);

        Assert.Single(transport.Calls);
        RecordedCall call = transport.Calls[0];
        Assert.Equal("AcerGamingFunction", call.ClassName);
        Assert.Equal("SetGamingMiscSetting", call.MethodName);
        Assert.Equal(0x050BUL, Assert.IsType<ulong>(call.Inputs["gmInput"]));

        Assert.False(result.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(1u, result.FirmwareCode);
    }

    [Fact]
    public void GetThermalMode_PropagatesAccessDeniedFromTransport()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueResult(HardwareResult<WmiMethodOutput>.Fail(
            HardwareStatus.AccessDenied,
            "Administrator privileges required."));
        var wmi = new AcerGamingWmi(transport);

        HardwareResult<ThermalMode> result = wmi.GetThermalMode();

        Assert.False(result.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, result.Status);
    }

    [Theory]
    [InlineData(0x06, ThermalMode.Eco)]
    [InlineData(0x00, ThermalMode.Quiet)]
    [InlineData(0x01, ThermalMode.Balanced)]
    [InlineData(0x04, ThermalMode.Performance)]
    [InlineData(0x05, ThermalMode.Turbo)]
    public void GetThermalMode_DecodesAllKnownModes_IncludingStringUInt64(byte wmiByte, ThermalMode expected)
    {
        var transport = new FakeWmiTransport();
        ulong packed = (ulong)wmiByte << 8;
        transport.EnqueueOutput(("gmOutput", packed.ToString()));
        var wmi = new AcerGamingWmi(transport);

        var result = wmi.GetThermalMode();

        Assert.True(result.IsOk);
        Assert.Equal(expected, result.Value);
        Assert.Equal((uint)0x0B, Assert.IsType<uint>(transport.Calls[0].Inputs["gmInput"]));
    }

    [Fact]
    public void SetKeyboardZoneColors_ReadsBrightnessThenWritesFourZoneMasksThenAppliesStaticBrightness()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueKeyboardEffectReply(PulsarEffect.Wave, brightness: 75);
        for (int i = 0; i < 5; i++)
        {
            transport.EnqueueOutput(("gmOutput", 0u));
        }

        var sleeps = new List<TimeSpan>();
        var wmi = new AcerGamingWmi(transport, sleeps.Add);
        var zones = new KeyboardZones(
            Zone1: new RgbColor(0xFF, 0x00, 0x00),
            Zone2: new RgbColor(0x00, 0xFF, 0x00),
            Zone3: new RgbColor(0x00, 0x00, 0xFF),
            Zone4: new RgbColor(0x12, 0x34, 0x56),
            Brightness: 75);

        HardwareResult result = wmi.SetKeyboardZoneColors(zones);

        Assert.True(result.IsOk);
        Assert.Equal(6, transport.Calls.Count);

        Assert.Equal("GetGamingKBBacklight", transport.Calls[0].MethodName);
        Assert.Equal(1u, Assert.IsType<uint>(transport.Calls[0].Inputs["gmInput"]));

        byte[] expectedMasks = [1, 2, 4, 8];
        RgbColor[] expectedColors = [zones.Zone1, zones.Zone2, zones.Zone3, zones.Zone4];
        for (int i = 0; i < 4; i++)
        {
            RecordedCall zoneCall = transport.Calls[i + 1];
            Assert.Equal("AcerGamingFunction", zoneCall.ClassName);
            Assert.Equal("SetGamingRgbKb", zoneCall.MethodName);
            ulong expectedPacked = AcerGamingPayload.PackRgbZone(expectedMasks[i], expectedColors[i]);
            Assert.Equal(expectedPacked, Assert.IsType<ulong>(zoneCall.Inputs["gmInput"]));
        }

        RecordedCall backlightCall = transport.Calls[5];
        Assert.Equal("AcerGamingFunction", backlightCall.ClassName);
        Assert.Equal("SetGamingKBBacklight", backlightCall.MethodName);
        byte[] bytes = Assert.IsType<byte[]>(backlightCall.Inputs["gmInput"]);
        Assert.Equal(16, bytes.Length);
        Assert.Equal((byte)PulsarEffect.Static, bytes[0]);
        Assert.Equal((byte)75, bytes[2]);
        Assert.Equal((byte)1, bytes[9]);

        // Same brightness as before (only the effect and colours change): one static call, no wait.
        Assert.Empty(sleeps);
    }

    // The four changes where the keys kept the old brightness on the PHN16-71 (2026-12-17 calibration).
    [Theory]
    [InlineData("FFFFFF", 1, "FF0000", 100)]
    [InlineData("00FF00", 5, "0000FF", 100)]
    [InlineData("FFFFFF", 10, "FFFFFF", 5)]
    [InlineData("FF0000", 50, "FFFF80", 100)]
    public void SetKeyboardZoneColors_SendsStaticCallAgainAfterDelay_WhenBrightnessChanges(
        string fromHex,
        byte fromBrightness,
        string toHex,
        byte toBrightness)
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueKeyboardEffectReply(PulsarEffect.Static, fromBrightness, Hex(fromHex));
        for (int i = 0; i < 6; i++)
        {
            transport.EnqueueOutput(("gmOutput", 0u));
        }

        var sleeps = new List<(TimeSpan Delay, int CallsSoFar)>();
        var wmi = new AcerGamingWmi(transport, d => sleeps.Add((d, transport.Calls.Count)));
        RgbColor to = Hex(toHex);

        HardwareResult result = wmi.SetKeyboardZoneColors(new KeyboardZones(to, to, to, to, toBrightness));

        Assert.True(result.IsOk);
        Assert.Equal(
            ["GetGamingKBBacklight", "SetGamingRgbKb", "SetGamingRgbKb", "SetGamingRgbKb", "SetGamingRgbKb",
             "SetGamingKBBacklight", "SetGamingKBBacklight"],
            transport.Calls.Select(c => c.MethodName));

        byte[] first = Assert.IsType<byte[]>(transport.Calls[5].Inputs["gmInput"]);
        byte[] second = Assert.IsType<byte[]>(transport.Calls[6].Inputs["gmInput"]);
        Assert.Equal(first, second);
        Assert.Equal((byte)PulsarEffect.Static, second[0]);
        Assert.Equal(toBrightness, second[2]);

        // One wait, between the two static calls.
        var sleep = Assert.Single(sleeps);
        Assert.Equal(AcerGamingWmi.BacklightConfirmDelay, sleep.Delay);
        Assert.Equal(6, sleep.CallsSoFar);
    }

    [Fact]
    public void SetKeyboardZoneFrame_SendsOnlyTheZonesThatChanged()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("gmOutput", 0u));
        transport.EnqueueOutput(("gmOutput", 0u));
        var wmi = new AcerGamingWmi(transport, _ => throw new InvalidOperationException("No wait expected."));
        var red = new RgbColor(0xFF, 0, 0);
        var blue = new RgbColor(0, 0, 0xFF);
        var previous = new KeyboardZones(red, red, red, red, 80);

        HardwareResult result = wmi.SetKeyboardZoneFrame(previous with { Zone2 = blue, Zone4 = blue }, previous);

        Assert.True(result.IsOk);
        Assert.Equal(
            [AcerGamingPayload.PackRgbZone(2, blue), AcerGamingPayload.PackRgbZone(8, blue)],
            transport.Calls.Select(c => Assert.IsType<ulong>(c.Inputs["gmInput"])));
        Assert.All(transport.Calls, c => Assert.Equal("SetGamingRgbKb", c.MethodName));

        // An unchanged frame sends nothing.
        Assert.True(wmi.SetKeyboardZoneFrame(previous, previous).IsOk);
        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public void SetKeyboardZoneFrame_WithNoPreviousFrameOrAnotherBrightness_SendsTheFullStaticSetup()
    {
        var red = new RgbColor(0xFF, 0, 0);
        var zones = new KeyboardZones(red, red, red, red, 80);
        foreach (KeyboardZones? previous in new KeyboardZones?[] { null, zones with { Brightness = 40 } })
        {
            var transport = new FakeWmiTransport();
            transport.EnqueueKeyboardEffectReply(PulsarEffect.Static, brightness: 80);
            for (int i = 0; i < 5; i++)
            {
                transport.EnqueueOutput(("gmOutput", 0u));
            }

            var wmi = new AcerGamingWmi(transport, _ => { });
            Assert.True(wmi.SetKeyboardZoneFrame(zones, previous).IsOk);
            Assert.Equal(
                ["GetGamingKBBacklight", "SetGamingRgbKb", "SetGamingRgbKb", "SetGamingRgbKb", "SetGamingRgbKb", "SetGamingKBBacklight"],
                transport.Calls.Select(c => c.MethodName));
        }
    }

    [Fact]
    public void SetKeyboardZoneFrame_StopsAtTheFirstFailedZone()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueResult(HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.TransportError, "WMI call failed"));
        var wmi = new AcerGamingWmi(transport, _ => { });
        var red = new RgbColor(0xFF, 0, 0);
        var blue = new RgbColor(0, 0, 0xFF);
        var previous = new KeyboardZones(red, red, red, red, 80);

        HardwareResult result = wmi.SetKeyboardZoneFrame(new KeyboardZones(blue, blue, blue, blue, 80), previous);

        Assert.Equal(HardwareStatus.TransportError, result.Status);
        Assert.Single(transport.Calls);
    }

    public static TheoryData<string, (string Key, object? Value)[]> UnreadableBrightnessReplies => new()
    {
        { "rejected", [("gmOutput", new byte[15]), ("gmReturn", 1u)] },
        { "empty", [("gmOutput", Array.Empty<byte>()), ("gmReturn", 0u)] },
        { "too short", [("gmOutput", new byte[] { 0, 0 }), ("gmReturn", 0u)] },
        { "unknown effect", [("gmOutput", new byte[] { 0x7F, 0, 40, 0, 1 }), ("gmReturn", 0u)] },
        { "no byte array", [("gmOutput", 0u), ("gmReturn", 0u)] },
    };

    [Theory]
    [MemberData(nameof(UnreadableBrightnessReplies))]
    public void SetKeyboardZoneColors_SendsStaticCallAgain_WhenPreviousBrightnessCannotBeRead(
        string caseName,
        (string Key, object? Value)[] reply)
    {
        Assert.False(string.IsNullOrEmpty(caseName));
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(reply);
        for (int i = 0; i < 6; i++)
        {
            transport.EnqueueOutput(("gmOutput", 0u));
        }

        var sleeps = new List<TimeSpan>();
        var wmi = new AcerGamingWmi(transport, sleeps.Add);
        RgbColor white = new(0xFF, 0xFF, 0xFF);

        // 40 is also what the "unknown effect" reply holds at byte 2; it must not count as a match.
        HardwareResult result = wmi.SetKeyboardZoneColors(new KeyboardZones(white, white, white, white, 40));

        Assert.True(result.IsOk);
        Assert.Equal(7, transport.Calls.Count);
        Assert.Equal("SetGamingKBBacklight", transport.Calls[5].MethodName);
        Assert.Equal("SetGamingKBBacklight", transport.Calls[6].MethodName);
        Assert.Equal([AcerGamingWmi.BacklightConfirmDelay], sleeps);
    }

    [Fact]
    public void SetKeyboardZoneColors_DoesNotSendAgain_WhenFirstStaticCallIsRejected()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueKeyboardEffectReply(PulsarEffect.Static, brightness: 10);
        for (int i = 0; i < 4; i++)
        {
            transport.EnqueueOutput(("gmOutput", 0u));
        }

        transport.EnqueueOutput(("gmOutput", 0x02u)); // static call rejected

        var sleeps = new List<TimeSpan>();
        var wmi = new AcerGamingWmi(transport, sleeps.Add);
        RgbColor red = new(0xFF, 0, 0);

        HardwareResult result = wmi.SetKeyboardZoneColors(new KeyboardZones(red, red, red, red, 100));

        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(2u, result.FirmwareCode);
        Assert.Equal(6, transport.Calls.Count);
        Assert.Empty(sleeps);
    }

    [Fact]
    public void SetKeyboardZoneColors_ReportsFailureOfTheConfirmingStaticCall()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueKeyboardEffectReply(PulsarEffect.Static, brightness: 10);
        for (int i = 0; i < 5; i++)
        {
            transport.EnqueueOutput(("gmOutput", 0u));
        }

        transport.EnqueueOutput(("gmOutput", 0x03u)); // confirming static call rejected

        var wmi = new AcerGamingWmi(transport, _ => { });
        RgbColor red = new(0xFF, 0, 0);

        HardwareResult result = wmi.SetKeyboardZoneColors(new KeyboardZones(red, red, red, red, 100));

        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(3u, result.FirmwareCode);
        Assert.Equal(7, transport.Calls.Count);
    }

    [Fact]
    public void SetKeyboardZoneColors_StopsAtTheFirstRejectedZoneWrite()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueKeyboardEffectReply(PulsarEffect.Static, brightness: 10);
        transport.EnqueueOutput(("gmOutput", 0u));
        transport.EnqueueOutput(("gmOutput", 0x01u)); // zone 2 rejected

        var sleeps = new List<TimeSpan>();
        var wmi = new AcerGamingWmi(transport, sleeps.Add);
        RgbColor red = new(0xFF, 0, 0);

        HardwareResult result = wmi.SetKeyboardZoneColors(new KeyboardZones(red, red, red, red, 100));

        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(3, transport.Calls.Count);
        Assert.DoesNotContain(transport.Calls, c => c.MethodName == "SetGamingKBBacklight");
        Assert.Empty(sleeps);
    }

    [Fact]
    public void SetKeyboardZoneColors_ShowsNewBrightness_WhenFirmwareKeepsOldBrightnessOnFirstStaticCall()
    {
        // Firmware model of the glitch: the static call shows the stored colours but keeps the old
        // brightness, while GetGamingKBBacklight already reports the new one (so a read-back can't see it).
        var firmware = new SimulatedKeyboardFirmware();
        var wmi = new AcerGamingWmi(firmware, _ => { });
        RgbColor white = new(0xFF, 0xFF, 0xFF);
        RgbColor red = new(0xFF, 0, 0);

        Assert.True(wmi.SetKeyboardZoneColors(new KeyboardZones(white, white, white, white, 1)).IsOk);
        Assert.Equal((white, (byte)1), (firmware.ShownZones[0], firmware.ShownBrightness));

        firmware.KeepOldBrightnessOnNextStaticCall = true;
        Assert.True(wmi.SetKeyboardZoneColors(new KeyboardZones(red, red, red, red, 100)).IsOk);

        Assert.Equal([red, red, red, red], firmware.ShownZones);
        Assert.Equal((byte)100, firmware.ShownBrightness);
        Assert.Equal((byte)100, firmware.StoredEffect[2]);
    }

    [Fact]
    public void SetKeyboardZoneColors_SendsStaticCallOnce_WhenOnlyTheColourChanges()
    {
        var firmware = new SimulatedKeyboardFirmware();
        var wmi = new AcerGamingWmi(firmware, _ => { });
        RgbColor red = new(0xFF, 0, 0);
        RgbColor blue = new(0, 0, 0xFF);

        Assert.True(wmi.SetKeyboardZoneColors(new KeyboardZones(red, red, red, red, 60)).IsOk);
        int staticCallsBefore = firmware.StaticCalls;

        firmware.KeepOldBrightnessOnNextStaticCall = true;
        Assert.True(wmi.SetKeyboardZoneColors(new KeyboardZones(blue, blue, blue, blue, 60)).IsOk);

        Assert.Equal(1, firmware.StaticCalls - staticCallsBefore);
        Assert.Equal([blue, blue, blue, blue], firmware.ShownZones);
        Assert.Equal((byte)60, firmware.ShownBrightness);
    }

    private static RgbColor Hex(string hex)
    {
        Assert.True(RgbColor.TryParseHex(hex, out RgbColor color));
        return color;
    }

    /// <summary>
    /// The keyboard side of AcerGamingFunction as seen on the PHN16-71: <c>SetGamingRgbKb</c> only stores a
    /// zone colour, a static <c>SetGamingKBBacklight</c> shows the stored colours at its brightness, and
    /// <c>GetGamingKBBacklight</c> returns the stored effect bytes.
    /// </summary>
    private sealed class SimulatedKeyboardFirmware : IWmiTransport
    {
        private readonly RgbColor[] _storedZones = new RgbColor[4];

        public byte[] StoredEffect { get; private set; } = [(byte)PulsarEffect.Wave, 3, 100, 0, 1, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0];

        public RgbColor[] ShownZones { get; } = new RgbColor[4];

        public byte ShownBrightness { get; private set; } = 100;

        public int StaticCalls { get; private set; }

        /// <summary>Makes the next static call keep the brightness the keys already have.</summary>
        public bool KeepOldBrightnessOnNextStaticCall { get; set; }

        public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
            string className,
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            Assert.Equal(AcerGamingWmi.WmiClassName, className);
            object input = inputs["gmInput"];
            switch (methodName)
            {
                case "SetGamingRgbKb":
                {
                    (byte mask, RgbColor color) = ((byte)((ulong)input & 0xFF), AcerGamingPayload.UnpackRgbZone((ulong)input).Color);
                    _storedZones[Array.IndexOf([1, 2, 4, 8], mask)] = color;
                    return Output(("gmOutput", 0UL));
                }

                case "SetGamingKBBacklight":
                {
                    byte[] payload = (byte[])input;
                    StoredEffect = payload[..15];
                    if (payload[0] == (byte)PulsarEffect.Static)
                    {
                        StaticCalls++;
                        _storedZones.CopyTo(ShownZones, 0);
                        if (!KeepOldBrightnessOnNextStaticCall)
                        {
                            ShownBrightness = payload[2];
                        }

                        KeepOldBrightnessOnNextStaticCall = false;
                    }

                    return Output(("gmOutput", 0UL));
                }

                case "GetGamingKBBacklight":
                    return Output(("gmOutput", StoredEffect.ToArray()), ("gmReturn", 0u));

                default:
                    throw new InvalidOperationException($"Unexpected WMI method {methodName}.");
            }
        }

        public HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail) =>
            HardwareResult<IDisposable>.Fail(HardwareStatus.Unavailable, "Not configured in test.");

        private static HardwareResult<WmiMethodOutput> Output(params (string Key, object? Value)[] properties) =>
            HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(properties.ToDictionary(p => p.Key, p => p.Value)));
    }

    [Fact]
    public void ReadThermalSnapshot_ReadsFiveKnownSensorIds()
    {
        var transport = new FakeWmiTransport();
        var readings = new Dictionary<uint, ushort>
        {
            [0x0101u] = 68,    // CPU temp (0x01)
            [0x0201u] = 2650,  // CPU RPM (0x02)
            [0x0301u] = 43,    // Sys temp (0x03)
            [0x0601u] = 2400,  // GPU RPM (0x06)
            [0x0A01u] = 61,    // GPU temp (0x0A)
        };

        for (int i = 0; i < 5; i++)
        {
            transport.EnqueueHandler(call =>
            {
                uint cmd = Assert.IsType<uint>(call.Inputs["gmInput"]);
                ushort val = readings[cmd];
                ulong packed = (ulong)val << 8;
                return HardwareResult<WmiMethodOutput>.Ok(
                    new WmiMethodOutput(new Dictionary<string, object?> { ["gmOutput"] = packed }));
            });
        }

        var wmi = new AcerGamingWmi(transport);
        HardwareResult<ThermalSnapshot> result = wmi.ReadThermalSnapshot();

        Assert.True(result.IsOk);
        Assert.Equal(5, transport.Calls.Count);
        Assert.All(transport.Calls, c => Assert.Equal("GetGamingSysInfo", c.MethodName));

        var queriedIds = transport.Calls
            .Select(c => (byte)((uint)c.Inputs["gmInput"] >> 8))
            .ToArray();
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03, 0x06, 0x0A }, queriedIds);

        Assert.Equal(68, result.Value.CpuTempC);
        Assert.Equal(2650, result.Value.CpuFanRpm);
        Assert.Equal(43, result.Value.SystemTempC);
        Assert.Equal(2400, result.Value.GpuFanRpm);
        Assert.Equal(61, result.Value.GpuTempC);
    }

    [Fact]
    public void ReadThermalSnapshot_LeavesFirmwareRejectedSensorNull_AndAbortsOnAccessDenied()
    {
        var partialTransport = new FakeWmiTransport();
        partialTransport.EnqueueOutput(("gmOutput", (ulong)70 << 8)); // 0x01 CPU temp
        partialTransport.EnqueueOutput(("gmOutput", (ulong)2000 << 8)); // 0x02 CPU RPM
        partialTransport.EnqueueOutput(("gmOutput", (ulong)41 << 8)); // 0x03 Sys temp
        partialTransport.EnqueueOutput(("gmOutput", (ulong)1800 << 8)); // 0x06 GPU RPM
        partialTransport.EnqueueOutput(("gmOutput", 0x0001UL)); // 0x0A GPU temp rejected (status 1)

        var wmiPartial = new AcerGamingWmi(partialTransport);
        var partialRes = wmiPartial.ReadThermalSnapshot();
        Assert.True(partialRes.IsOk);
        Assert.Equal(70, partialRes.Value.CpuTempC);
        Assert.Null(partialRes.Value.GpuTempC);

        var deniedTransport = new FakeWmiTransport();
        deniedTransport.EnqueueResult(HardwareResult<WmiMethodOutput>.Fail(HardwareStatus.AccessDenied, "Denied"));
        var wmiDenied = new AcerGamingWmi(deniedTransport);
        var deniedRes = wmiDenied.ReadThermalSnapshot();
        Assert.False(deniedRes.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, deniedRes.Status);
        Assert.Single(deniedTransport.Calls);
    }

    [Fact]
    public void RemainingGamingWmiMethods_PackInputsAndUnpackOutputs()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("gmOutput", 0x7300UL)); // GetSupportedProfilesRaw
        transport.EnqueueOutput(("gmOutput", ((ulong)FanMode.Custom << 8) | ((ulong)FanMode.Max << 14))); // GetFanBehavior
        transport.EnqueueOutput(("gmOutput", 0u)); // SetFanBehavior
        transport.EnqueueOutput(("gmOutput", 0u)); // SetFanSpeed
        transport.EnqueueOutput(("gmOutput", 0x044FUL << 8)); // GetSupportedSensorsMask
        transport.EnqueueOutput(("gmOutput", (ulong)0x1234 << 8)); // ReadSensorRaw
        transport.EnqueueOutput(("gmOutput", 0x00CCBBAA00UL)); // GetKeyboardZoneColor
        transport.EnqueueOutput(("gmOutput", 0u)); // SetKeyboardPulsarEffect
        transport.EnqueueOutput(("gmOutput", new byte[] { 3, 5, 100, 0, 1 }), ("gmReturn", (byte)0)); // GetKeyboardPulsarEffectRaw
        transport.EnqueueOutput(("gmOutput", 0x0100UL)); // GetMiscSettingRaw
        transport.EnqueueOutput(("gmOutput", 0u)); // SetMiscSettingRaw

        var wmi = new AcerGamingWmi(transport);

        var profiles = wmi.GetSupportedProfilesRaw();
        Assert.True(profiles.IsOk);
        Assert.Equal(0x73UL, profiles.Value);
        Assert.Equal(0x0Au, Assert.IsType<uint>(transport.Calls[0].Inputs["gmInput"]));

        var fanBehavior = wmi.GetFanBehavior();
        Assert.True(fanBehavior.IsOk);
        Assert.Equal(new FanBehaviorState(FanMode.Custom, FanMode.Max), fanBehavior.Value);
        Assert.Equal(0x09u, Assert.IsType<uint>(transport.Calls[1].Inputs["gmInput"]));

        Assert.True(wmi.SetFanBehavior(FanChannel.Both, FanMode.Max, FanMode.Max).IsOk);
        Assert.Equal(0x820009UL, Assert.IsType<ulong>(transport.Calls[2].Inputs["gmInput"]));

        Assert.True(wmi.SetFanSpeed(0x01, 50).IsOk);
        Assert.Equal(0x3201UL, Assert.IsType<ulong>(transport.Calls[3].Inputs["gmInput"]));

        var sensorMask = wmi.GetSupportedSensorsMask();
        Assert.True(sensorMask.IsOk);
        Assert.Equal(0x044FUL, sensorMask.Value);
        Assert.Equal(0u, Assert.IsType<uint>(transport.Calls[4].Inputs["gmInput"]));

        var sensorVal = wmi.ReadSensorRaw(0x0A);
        Assert.True(sensorVal.IsOk);
        Assert.Equal((ushort)0x1234, sensorVal.Value);
        Assert.Equal(0x0A01u, Assert.IsType<uint>(transport.Calls[5].Inputs["gmInput"]));

        var zoneColor = wmi.GetKeyboardZoneColor(2);
        Assert.True(zoneColor.IsOk);
        Assert.Equal(new RgbColor(0xAA, 0xBB, 0xCC), zoneColor.Value);
        Assert.Equal(2u, Assert.IsType<uint>(transport.Calls[6].Inputs["gmInput"]));

        Assert.True(wmi.SetKeyboardPulsarEffect(
            new PulsarEffectConfig(PulsarEffect.Breathing, 4, 90, 1, new RgbColor(1, 2, 3))).IsOk);

        var rawEffect = wmi.GetKeyboardPulsarEffectRaw();
        Assert.True(rawEffect.IsOk);
        Assert.Equal(new byte[] { 3, 5, 100, 0, 1 }, rawEffect.Value);
        Assert.Equal(1u, Assert.IsType<uint>(transport.Calls[8].Inputs["gmInput"]));

        var miscGet = wmi.GetMiscSettingRaw(0x10);
        Assert.True(miscGet.IsOk);
        Assert.Equal((byte)0x01, miscGet.Value);
        Assert.Equal(0x10u, Assert.IsType<uint>(transport.Calls[9].Inputs["gmInput"]));

        Assert.True(wmi.SetMiscSettingRaw(0x10, 0x01).IsOk);
        Assert.Equal(0x0110UL, Assert.IsType<ulong>(transport.Calls[10].Inputs["gmInput"]));
    }

    [Fact]
    public void GetKeyboardPulsarEffectRaw_ReturnsRejected_WhenGmReturnIsNonZero()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(
            ("gmOutput", new byte[16]),
            ("gmReturn", (byte)0x01));
        var wmi = new AcerGamingWmi(transport);

        var result = wmi.GetKeyboardPulsarEffectRaw();

        Assert.False(result.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Equal(1u, result.FirmwareCode);
    }

    [Fact]
    public void InvalidArgumentsAndMalformedOutputs_ReturnCleanFailureResults()
    {
        var transport = new FakeWmiTransport();
        var wmi = new AcerGamingWmi(transport);

        Assert.Equal(HardwareStatus.InvalidArgument, wmi.SetThermalMode((ThermalMode)99).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, wmi.GetFanBehavior(0).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, wmi.SetFanBehavior(0, FanMode.Auto, FanMode.Auto).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, wmi.SetFanBehavior(FanChannel.Both, (FanMode)9, FanMode.Auto).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            wmi.SetKeyboardPulsarEffect(new PulsarEffectConfig((PulsarEffect)99, 1, 50, 1, new RgbColor(0, 0, 0))).Status);
        Assert.Empty(transport.Calls);

        transport.EnqueueOutput(("gmOutput", 0x9900UL)); // unknown thermal mode byte 0x99
        Assert.Equal(HardwareStatus.TransportError, wmi.GetThermalMode().Status);

        transport.EnqueueOutput(("gmOutput", "not-a-number"));
        Assert.Equal(HardwareStatus.TransportError, wmi.GetSupportedSensorsMask().Status);

        transport.EnqueueOutput(("wrongKey", 0UL));
        Assert.Equal(HardwareStatus.TransportError, wmi.SetMiscSettingRaw(0x0B, 0x01).Status);
    }

    [Fact]
    public void SystemManagementWmiTransport_ValidatesArgumentsAndHandlesMissingClassGracefully()
    {
        var transport = new SystemManagementWmiTransport();

        Assert.Throws<ArgumentException>(() => transport.InvokeInstanceMethod("", "M", new Dictionary<string, object>()));
        Assert.Throws<ArgumentException>(() => transport.InvokeInstanceMethod("C", "", new Dictionary<string, object>()));
        Assert.Throws<ArgumentNullException>(() => transport.InvokeInstanceMethod("C", "M", null!));
        Assert.Throws<ArgumentException>(() => transport.SubscribeEvent("", _ => { }));
        Assert.Throws<ArgumentNullException>(() => transport.SubscribeEvent("C", null!));

        var missing = transport.InvokeInstanceMethod(
            "__PredatorHelper_NonExistent_WmiClass__",
            "SomeMethod",
            new Dictionary<string, object>());
        Assert.False(missing.IsOk);
        Assert.True(
            missing.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied,
            $"Unexpected status for missing WMI class: {missing.Status} ({missing.Message})");
    }

    [Fact]
    public void SetFanSpeed_WithFanIndexEnum_SendsExpectedHardwareIndexAndRejectsInvalidEnum()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(("gmOutput", 0u));
        transport.EnqueueOutput(("gmOutput", 0u));
        var wmi = new AcerGamingWmi(transport);

        Assert.True(wmi.SetFanSpeed(FanIndex.Gpu, 50).IsOk);
        Assert.Equal(0x3204UL, Assert.IsType<ulong>(transport.Calls[0].Inputs["gmInput"]));

        Assert.True(wmi.SetFanSpeed(FanIndex.Cpu, 50).IsOk);
        Assert.Equal(0x3201UL, Assert.IsType<ulong>(transport.Calls[1].Inputs["gmInput"]));

        HardwareResult invalid = wmi.SetFanSpeed((FanIndex)99, 50);
        Assert.Equal(HardwareStatus.InvalidArgument, invalid.Status);
        Assert.Equal(2, transport.Calls.Count);
    }

    [Fact]
    public void GetKeyboardPulsarEffectRaw_ReturnsTransportError_WhenGmReturnIsNegativeOrUnparseable()
    {
        var transport = new FakeWmiTransport();
        transport.EnqueueOutput(
            ("gmOutput", new byte[16]),
            ("gmReturn", -1));
        transport.EnqueueOutput(
            ("gmOutput", new byte[16]),
            ("gmReturn", "not-a-number"));

        var wmi = new AcerGamingWmi(transport);

        HardwareResult<byte[]> negativeReturn = wmi.GetKeyboardPulsarEffectRaw();
        Assert.False(negativeReturn.IsOk);
        Assert.Equal(HardwareStatus.TransportError, negativeReturn.Status);

        HardwareResult<byte[]> unparseableReturn = wmi.GetKeyboardPulsarEffectRaw();
        Assert.False(unparseableReturn.IsOk);
        Assert.Equal(HardwareStatus.TransportError, unparseableReturn.Status);
    }

    [Fact]
    public void SystemManagementWmiTransport_SubscribeEvent_HandlesMissingClassAndMalformedEventDetail()
    {
        var transport = new SystemManagementWmiTransport();
        HardwareResult<IDisposable> missingClass = transport.SubscribeEvent(
            "__PredatorHelper_NonExistent_WmiClass__",
            _ => { });
        Assert.False(missingClass.IsOk);
        Assert.True(
            missingClass.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied,
            $"Unexpected status for missing WMI event class: {missingClass.Status} ({missingClass.Message})");

        var badNamespace = new SystemManagementWmiTransport(@"root\__PredatorHelper_NonExistent_Namespace__");
        HardwareResult<IDisposable> missingNs = badNamespace.SubscribeEvent("SomeEvent", _ => { });
        Assert.False(missingNs.IsOk);
        Assert.True(
            missingNs.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied,
            $"Unexpected status for missing WMI namespace: {missingNs.Status} ({missingNs.Message})");

        Assert.True(SystemManagementWmiTransport.TryConvertEventDetailValue(new byte[] { 1, 2, 3 }, out byte[] direct));
        Assert.Equal(new byte[] { 1, 2, 3 }, direct);

        Assert.True(SystemManagementWmiTransport.TryConvertEventDetailValue(new int[] { 4, 5, 255 }, out byte[] converted));
        Assert.Equal(new byte[] { 4, 5, 255 }, converted);

        Assert.False(SystemManagementWmiTransport.TryConvertEventDetailValue(new byte[2, 2], out _));
        Assert.False(SystemManagementWmiTransport.TryConvertEventDetailValue(new int[] { 256 }, out _));
        Assert.False(SystemManagementWmiTransport.TryConvertEventDetailValue(new int[] { -1 }, out _));
        Assert.False(SystemManagementWmiTransport.TryConvertEventDetailValue(new object[] { "bad" }, out _));
        Assert.False(SystemManagementWmiTransport.TryConvertEventDetailValue(null, out _));
    }
}
