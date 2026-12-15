using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Wmi;

namespace PredatorHelper.Tests.Hardware.Wmi;

/// <summary>
/// Inputs and outputs here are the values seen on a PHN16-71 (BIOS V1.20) while flipping the switches in
/// PredatorSense and from Acer's own hardware-service log.
/// </summary>
public sealed class AcerFirmwareSettingsTests
{
    [Fact]
    public void UsbPowerOffCharging_DecodesStateAndCutoff()
    {
        var fw = new FakeAcerFirmware { UsbRaw = 0x1E1F00 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.Equal(new UsbPowerOffChargingState(false, 30), settings.GetUsbPowerOffCharging().Value);
        Assert.Equal(("APGeAction.GetFunction", (object)0x04u), fw.Calls[^1]);

        fw.UsbRaw = 0x140F00;
        Assert.Equal(new UsbPowerOffChargingState(true, 20), settings.GetUsbPowerOffCharging().Value);

        fw.UsbRaw = 0x1E0500;
        Assert.Equal(HardwareStatus.TransportError, settings.GetUsbPowerOffCharging().Status);

        fw.UsbRaw = 0x1E1F01;
        Assert.Equal(HardwareStatus.RejectedByFirmware, settings.GetUsbPowerOffCharging().Status);
    }

    [Fact]
    public void SetUsbPowerOffCharging_WritesQuickAccessLayout_AndChecksTheFirmwareKeptIt()
    {
        var fw = new FakeAcerFirmware { UsbRaw = 0x1E1F00 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.True(settings.SetUsbPowerOffCharging(new UsbPowerOffChargingState(true, 20)).IsOk);
        Assert.Contains(("APGeAction.SetFunction", (object)0x140F04UL), fw.Calls);
        Assert.Equal(0x140F00UL, fw.UsbRaw);

        Assert.True(settings.SetUsbPowerOffCharging(new UsbPowerOffChargingState(false, 30)).IsOk);
        Assert.Contains(("APGeAction.SetFunction", (object)0x1E1F04UL), fw.Calls);

        fw.IgnoreWrites = true;
        HardwareResult ignored = settings.SetUsbPowerOffCharging(new UsbPowerOffChargingState(true, 10));
        Assert.Equal(HardwareStatus.RejectedByFirmware, ignored.Status);

        int callsBefore = fw.Calls.Count;
        HardwareResult invalid = settings.SetUsbPowerOffCharging(new UsbPowerOffChargingState(true, 25));
        Assert.Equal(HardwareStatus.InvalidArgument, invalid.Status);
        Assert.Equal(callsBefore, fw.Calls.Count);
    }

    [Fact]
    public void FirmwareWriteStatus_IsReported()
    {
        var fw = new FakeAcerFirmware { WriteStatus = 0x03 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        HardwareResult res = settings.SetLcdOverdrive(false);
        Assert.Equal(HardwareStatus.RejectedByFirmware, res.Status);
        Assert.Equal(3u, res.FirmwareCode);
    }

    [Fact]
    public void LcdOverdrive_UsesGamingProfileByteSix()
    {
        var fw = new FakeAcerFirmware { ProfileRaw = 0x1000001000000 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.True(settings.GetLcdOverdrive().Value);
        Assert.Equal(("AcerGamingFunction.GetGamingProfile", (object)0u), fw.Calls[^1]);

        Assert.True(settings.SetLcdOverdrive(false).IsOk);
        Assert.Contains(("AcerGamingFunction.SetGamingProfile", (object)0x10UL), fw.Calls);
        Assert.False(settings.GetLcdOverdrive().Value);
        Assert.Equal(0x1000000UL, fw.ProfileRaw);

        Assert.True(settings.SetLcdOverdrive(true).IsOk);
        Assert.Contains(("AcerGamingFunction.SetGamingProfile", (object)0x1000000000010UL), fw.Calls);
        Assert.True(settings.GetLcdOverdrive().Value);
    }

    [Fact]
    public void KeyboardBacklightTimeout_UsesSecondsInByteFive()
    {
        var fw = new FakeAcerFirmware { KeyboardRaw = 0x80000 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.Equal((byte)0, settings.GetKeyboardBacklightTimeout().Value);
        Assert.Equal(("APGeAction.GetFunction", (object)0x088401u), fw.Calls[^1]);

        Assert.True(settings.SetKeyboardBacklightTimeout(30).IsOk);
        Assert.Contains(("APGeAction.SetFunction", (object)0x1E0000088402UL), fw.Calls);
        Assert.Equal(0x1E0000080000UL, fw.KeyboardRaw);
        Assert.Equal((byte)30, settings.GetKeyboardBacklightTimeout().Value);

        Assert.True(settings.SetKeyboardBacklightTimeout(0).IsOk);
        Assert.Contains(("APGeAction.SetFunction", (object)0x088402UL), fw.Calls);
    }

    [Fact]
    public void BootAnimationSound_UsesMiscSetting06()
    {
        var fw = new FakeAcerFirmware();
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.False(settings.GetBootAnimationSound().Value);
        Assert.True(settings.SetBootAnimationSound(true).IsOk);
        Assert.Contains(("AcerGamingFunction.SetGamingMiscSetting", (object)0x106UL), fw.Calls);
        Assert.True(settings.GetBootAnimationSound().Value);
    }

    [Fact]
    public void GpuMode_ReadsMisc02_AndWritesOnlySupportedModes()
    {
        var fw = new FakeAcerFirmware();
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        Assert.Equal(GpuOperatingMode.AutomaticSelection, settings.GetGpuMode().Value);
        Assert.Equal(
            [GpuOperatingMode.Optimus, GpuOperatingMode.DiscreteOnly, GpuOperatingMode.AutomaticSelection],
            settings.GetSupportedGpuModes().Value);

        Assert.True(settings.SetGpuMode(GpuOperatingMode.Optimus).IsOk);
        Assert.Contains(("AcerGamingFunction.SetGamingMiscSetting", (object)0x102UL), fw.Calls);

        fw.Misc[AcerGamingMiscIds.GpuModeSupported] = 0x05;
        int callsBefore = fw.Calls.Count(c => c.Call.EndsWith("SetGamingMiscSetting", StringComparison.Ordinal));
        Assert.Equal(HardwareStatus.InvalidArgument, settings.SetGpuMode(GpuOperatingMode.DiscreteOnly).Status);
        Assert.Equal(callsBefore, fw.Calls.Count(c => c.Call.EndsWith("SetGamingMiscSetting", StringComparison.Ordinal)));

        fw.Misc[AcerGamingMiscIds.GpuMode] = 0x09;
        Assert.Equal(HardwareStatus.TransportError, settings.GetGpuMode().Status);
    }

    [Fact]
    public void DecodeSupportedGpuModes_MapsBitsToModes()
    {
        Assert.Empty(AcerFirmwareSettings.DecodeSupportedGpuModes(0));
        Assert.Equal([GpuOperatingMode.Optimus, GpuOperatingMode.AutomaticSelection], AcerFirmwareSettings.DecodeSupportedGpuModes(0x05));
        Assert.Equal("Discrete only", GpuOperatingMode.DiscreteOnly.ToDisplayName());
        Assert.Equal("Automatic Selection", GpuOperatingMode.AutomaticSelection.ToDisplayName());
    }

    [Fact]
    public void ReadAll_ReportsEachSwitchSeparately()
    {
        var fw = new FakeAcerFirmware { UsbRaw = 0x1E0500 };
        var settings = new AcerFirmwareSettings(fw, new AcerGamingWmi(fw));

        FirmwareSettingsSnapshot snapshot = ((IAcerFirmwareSettings)settings).ReadAll();
        Assert.False(snapshot.UsbPowerOffCharging.IsOk);
        Assert.True(snapshot.LcdOverdrive.IsOk);
        Assert.True(snapshot.KeyboardBacklightTimeoutSeconds.IsOk);
        Assert.True(snapshot.BootAnimationSound.IsOk);
        Assert.Equal(GpuOperatingMode.AutomaticSelection, snapshot.GpuMode.Value);
    }

    /// <summary>
    /// Behaves like the PHN16-71 firmware for the calls above, and checks each input has the integer type the
    /// WMI method declares (UInt32 for the getters, UInt64 for the setters).
    /// </summary>
    private sealed class FakeAcerFirmware : IWmiTransport
    {
        public ulong UsbRaw { get; set; } = 0x1E1F00;
        public ulong KeyboardRaw { get; set; } = 0x80000;
        public ulong ProfileRaw { get; set; } = 0x1000001000000;
        public Dictionary<byte, byte> Misc { get; } = new()
        {
            [AcerGamingMiscIds.GpuMode] = 3,
            [AcerGamingMiscIds.BootAnimationSound] = 0,
            [AcerGamingMiscIds.GpuModeSupported] = 7,
        };

        public byte WriteStatus { get; set; }
        public bool IgnoreWrites { get; set; }
        public List<(string Call, object Input)> Calls { get; } = [];

        public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
            string className,
            string methodName,
            IReadOnlyDictionary<string, object> inputs)
        {
            string call = $"{className}.{methodName}";
            bool apge = className == AcerFirmwareSettings.ApgeClassName;
            object input = inputs[apge ? "uiInput" : "gmInput"];
            Calls.Add((call, input));
            bool store = WriteStatus == 0 && !IgnoreWrites;

            switch (call)
            {
                case "APGeAction.GetFunction":
                    uint fn = Assert.IsType<uint>(input);
                    return Output("uiOutput", fn switch
                    {
                        0x04 => UsbRaw,
                        0x088401 => KeyboardRaw,
                        _ => 0xE1UL,
                    });

                case "APGeAction.SetFunction":
                    ulong set = Assert.IsType<ulong>(input);
                    if (store && (set & 0xFF) == 0x04)
                    {
                        UsbRaw = set & 0xFFFF00;
                    }
                    else if (store && (set & 0xFFFFFF) == 0x088402)
                    {
                        KeyboardRaw = 0x80000 | (set & 0xFF0000000000);
                    }

                    return Output("uiOutput", (uint)WriteStatus);

                case "AcerGamingFunction.GetGamingProfile":
                    Assert.Equal(0u, Assert.IsType<uint>(input));
                    return Output("gmOutput", ProfileRaw);

                case "AcerGamingFunction.SetGamingProfile":
                    ulong profile = Assert.IsType<ulong>(input);
                    if (store && (profile & 0x10) != 0)
                    {
                        ProfileRaw = (ProfileRaw & ~(0xFFUL << 48)) | (profile & (0xFFUL << 48));
                    }

                    return Output("gmOutput", (uint)WriteStatus);

                case "AcerGamingFunction.GetGamingMiscSetting":
                    byte id = (byte)Assert.IsType<uint>(input);
                    return Output("gmOutput", Misc.TryGetValue(id, out byte value) ? (ulong)value << 8 : 0x02UL);

                case "AcerGamingFunction.SetGamingMiscSetting":
                    ulong misc = Assert.IsType<ulong>(input);
                    if (store)
                    {
                        Misc[(byte)(misc & 0xFF)] = (byte)((misc >> 8) & 0xFF);
                    }

                    return Output("gmOutput", (ulong)WriteStatus);

                default:
                    throw new InvalidOperationException($"Unexpected WMI call {call}.");
            }
        }

        public HardwareResult<IDisposable> SubscribeEvent(string className, Action<byte[]> onEventDetail) =>
            HardwareResult<IDisposable>.Fail(HardwareStatus.Unavailable);

        private static HardwareResult<WmiMethodOutput> Output(string name, object value) =>
            HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(new Dictionary<string, object?> { [name] = value }));
    }
}
