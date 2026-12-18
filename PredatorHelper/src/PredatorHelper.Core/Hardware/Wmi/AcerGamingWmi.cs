using System.Globalization;

namespace PredatorHelper.Core.Hardware.Wmi;

public interface IAcerGamingWmi
{
    HardwareResult<ThermalMode> GetThermalMode();
    HardwareResult SetThermalMode(ThermalMode mode);
    HardwareResult<ulong> GetSupportedProfilesRaw();
    HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both);
    HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode);
    HardwareResult SetFanSpeed(byte fanIndex, byte percent);
    HardwareResult SetFanSpeed(FanIndex fan, byte percent) => SetFanSpeed((byte)fan, percent);
    HardwareResult<ulong> GetSupportedSensorsMask();
    HardwareResult<ushort> ReadSensorRaw(byte sensorId);
    HardwareResult<ThermalSnapshot> ReadThermalSnapshot();
    HardwareResult SetKeyboardZoneColors(KeyboardZones zones);

    /// <summary>
    /// One frame of a software keyboard effect. With no <paramref name="previous"/> frame, or another brightness,
    /// it's <see cref="SetKeyboardZoneColors"/> (the zone colours, then the static effect at that brightness);
    /// otherwise only the zones whose colour changed, one call each. The firmware shows zone colours about every
    /// 100 ms on the PHN16-71, so frames faster than 10 a second are lost.
    /// </summary>
    HardwareResult SetKeyboardZoneFrame(KeyboardZones zones, KeyboardZones? previous) => SetKeyboardZoneColors(zones);

    HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask);
    HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config);
    HardwareResult<byte[]> GetKeyboardPulsarEffectRaw();
    HardwareResult<byte> GetMiscSettingRaw(byte settingId);
    HardwareResult SetMiscSettingRaw(byte settingId, byte value);
}

public sealed class AcerGamingWmi : IAcerGamingWmi
{
    public const string WmiClassName = "AcerGamingFunction";

    private const byte MiscSupportedProfilesId = 0x0A;
    private const byte MiscThermalProfileId = 0x0B;
    private const ushort SysInfoSupportedSensorsCommand = 0x0000;
    private const ushort SysInfoReadSensorCommand = 0x0001;
    private const uint KeyboardDeviceId = 1;

    private const byte SensorCpuTemp = 0x01;
    private const byte SensorCpuFanRpm = 0x02;
    private const byte SensorSystemTemp = 0x03;
    private const byte SensorGpuFanRpm = 0x06;
    private const byte SensorGpuTemp = 0x0A;

    private static readonly byte[] KeyboardZoneMasks = [1, 2, 4, 8];

    /// <summary>
    /// Wait between the static backlight call and the second, confirming one. On the PHN16-71 a WMI change
    /// reached the camera about 45 ms (one or two 33 ms frames) later than a direct EC write, counted from
    /// when the call returned, so the firmware applies it after returning. 150 ms leaves room for that.
    /// </summary>
    internal static readonly TimeSpan BacklightConfirmDelay = TimeSpan.FromMilliseconds(150);

    private readonly IWmiTransport _transport;
    private readonly Action<TimeSpan> _sleep;

    public AcerGamingWmi(IWmiTransport transport)
        : this(transport, sleep: null)
    {
    }

    internal AcerGamingWmi(IWmiTransport transport, Action<TimeSpan>? sleep)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _sleep = sleep ?? Thread.Sleep;
    }

    public HardwareResult<ThermalMode> GetThermalMode()
    {
        HardwareResult<byte> rawResult = GetMiscSettingRaw(MiscThermalProfileId);
        if (!rawResult.IsOk)
        {
            return HardwareResult<ThermalMode>.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        ThermalMode? mapped = ThermalModeMap.FromWmiValue(rawResult.Value);
        return mapped is null
            ? HardwareResult<ThermalMode>.Fail(
                HardwareStatus.TransportError,
                $"Unknown thermal mode WMI value 0x{rawResult.Value:X2}.")
            : HardwareResult<ThermalMode>.Ok(mapped.Value);
    }

    public HardwareResult SetThermalMode(ThermalMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown thermal mode '{mode}'.");
        }

        return SetMiscSettingRaw(MiscThermalProfileId, ThermalModeMap.ToWmiValue(mode));
    }

    public HardwareResult<ulong> GetSupportedProfilesRaw()
    {
        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingMiscSetting", (uint)MiscSupportedProfilesId);
        if (!rawResult.IsOk)
        {
            return rawResult;
        }

        byte status = (byte)(rawResult.Value & 0xFF);
        return status != 0
            ? HardwareResult<ulong>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingMiscSetting(0x{MiscSupportedProfilesId:X2}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<ulong>.Ok(rawResult.Value >> 8);
    }

    public HardwareResult<FanBehaviorState> GetFanBehavior(FanChannel mask = FanChannel.Both)
    {
        if (mask == 0)
        {
            return HardwareResult<FanBehaviorState>.Fail(
                HardwareStatus.InvalidArgument,
                "Fan channel mask must not be zero.");
        }

        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingFanBehavior", (uint)(ushort)mask);
        if (!rawResult.IsOk)
        {
            return HardwareResult<FanBehaviorState>.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        (byte status, FanBehaviorState state) = AcerGamingPayload.UnpackFanBehavior(rawResult.Value);
        return status != 0
            ? HardwareResult<FanBehaviorState>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingFanBehavior(0x{(ushort)mask:X}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<FanBehaviorState>.Ok(state);
    }

    public HardwareResult SetFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode)
    {
        if (mask == 0 || !Enum.IsDefined(cpuMode) || !Enum.IsDefined(gpuMode))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Invalid fan behavior arguments: mask={mask}, cpu={cpuMode}, gpu={gpuMode}.");
        }

        ulong input = AcerGamingPayload.PackFanBehavior(mask, cpuMode, gpuMode);
        return InvokeStatusCommand("SetGamingFanBehavior", input);
    }

    public HardwareResult SetFanSpeed(byte fanIndex, byte percent)
    {
        ulong input = AcerGamingPayload.PackFanSpeed(fanIndex, percent);
        return InvokeStatusCommand("SetGamingFanSpeed", input);
    }

    public HardwareResult SetFanSpeed(FanIndex fan, byte percent)
    {
        if (!Enum.IsDefined(fan))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown fan index '{fan}'.");
        }

        return SetFanSpeed((byte)fan, percent);
    }

    public HardwareResult<ulong> GetSupportedSensorsMask()
    {
        uint input = AcerGamingPayload.PackSysInfoCommand(SysInfoSupportedSensorsCommand);
        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingSysInfo", input);
        if (!rawResult.IsOk)
        {
            return rawResult;
        }

        byte status = (byte)(rawResult.Value & 0xFF);
        return status != 0
            ? HardwareResult<ulong>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingSysInfo(0x0000) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<ulong>.Ok(rawResult.Value >> 8);
    }

    public HardwareResult<ushort> ReadSensorRaw(byte sensorId)
    {
        uint input = AcerGamingPayload.PackSysInfoCommand(SysInfoReadSensorCommand, sensorId);
        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingSysInfo", input);
        if (!rawResult.IsOk)
        {
            return HardwareResult<ushort>.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        (byte status, ushort value) = AcerGamingPayload.UnpackSysInfoReading(rawResult.Value);
        return status != 0
            ? HardwareResult<ushort>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingSysInfo(sensor 0x{sensorId:X2}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<ushort>.Ok(value);
    }

    public HardwareResult<ThermalSnapshot> ReadThermalSnapshot()
    {
        Span<byte> sensorIds = [SensorCpuTemp, SensorCpuFanRpm, SensorSystemTemp, SensorGpuFanRpm, SensorGpuTemp];
        Span<int?> values = stackalloc int?[5];
        int successCount = 0;
        HardwareResult<ushort>? firstRejection = null;

        for (int i = 0; i < sensorIds.Length; i++)
        {
            HardwareResult<ushort> reading = ReadSensorRaw(sensorIds[i]);
            if (reading.IsOk)
            {
                values[i] = reading.Value;
                successCount++;
                continue;
            }

            if (reading.Status != HardwareStatus.RejectedByFirmware)
            {
                return HardwareResult<ThermalSnapshot>.Fail(reading.Status, reading.Message, reading.FirmwareCode);
            }

            firstRejection ??= reading;
        }

        if (successCount == 0 && firstRejection.HasValue)
        {
            return HardwareResult<ThermalSnapshot>.Fail(
                HardwareStatus.RejectedByFirmware,
                firstRejection.Value.Message,
                firstRejection.Value.FirmwareCode);
        }

        return HardwareResult<ThermalSnapshot>.Ok(new ThermalSnapshot(
            CpuTempC: values[0],
            GpuTempC: values[4],
            SystemTempC: values[2],
            CpuFanRpm: values[1],
            GpuFanRpm: values[3]));
    }

    /// <summary>
    /// Stores the four zone colours, then applies them with a static backlight call at the zones' brightness.
    /// </summary>
    /// <remarks>
    /// On the PHN16-71 the static call sometimes shows the new colours but keeps the keys at the
    /// previous brightness (4 times in a few hundred camera-measured changes, every time with a new
    /// brightness). So when the brightness changes, or the previous one can't be read, the same static
    /// call is sent a second time after <see cref="BacklightConfirmDelay"/>, when the colours are stored
    /// and the first call has been handled. Re-sending the same colours and brightness changes nothing
    /// when the first call worked. A colour-only change (same brightness) sends the static call once.
    /// </remarks>
    public HardwareResult SetKeyboardZoneColors(KeyboardZones zones)
    {
        byte brightness = Math.Clamp(zones.Brightness, (byte)0, (byte)100);
        byte? previousBrightness = TryReadKeyboardBrightness();

        RgbColor[] colors = [zones.Zone1, zones.Zone2, zones.Zone3, zones.Zone4];
        for (int i = 0; i < KeyboardZoneMasks.Length; i++)
        {
            ulong input = AcerGamingPayload.PackRgbZone(KeyboardZoneMasks[i], colors[i]);
            HardwareResult zoneRes = InvokeStatusCommand("SetGamingRgbKb", input);
            if (!zoneRes.IsOk)
            {
                return zoneRes;
            }
        }

        var staticConfig = new PulsarEffectConfig(
            PulsarEffect.Static,
            Speed: 0,
            Brightness: brightness,
            Direction: 1,
            Color: zones.Zone1);

        HardwareResult applied = SetKeyboardPulsarEffect(staticConfig);
        if (!applied.IsOk || previousBrightness == brightness)
        {
            return applied;
        }

        _sleep(BacklightConfirmDelay);
        return SetKeyboardPulsarEffect(staticConfig);
    }

    public HardwareResult SetKeyboardZoneFrame(KeyboardZones zones, KeyboardZones? previous)
    {
        if (previous is not { } last || last.Brightness != zones.Brightness)
        {
            return SetKeyboardZoneColors(zones);
        }

        RgbColor[] colors = [zones.Zone1, zones.Zone2, zones.Zone3, zones.Zone4];
        RgbColor[] before = [last.Zone1, last.Zone2, last.Zone3, last.Zone4];
        for (int i = 0; i < KeyboardZoneMasks.Length; i++)
        {
            if (colors[i] == before[i])
            {
                continue;
            }

            HardwareResult zoneRes = InvokeStatusCommand(
                "SetGamingRgbKb",
                AcerGamingPayload.PackRgbZone(KeyboardZoneMasks[i], colors[i]));
            if (!zoneRes.IsOk)
            {
                return zoneRes;
            }
        }

        return HardwareResult.Ok();
    }

    /// <summary>
    /// The brightness of the firmware's current keyboard effect (byte 2 of <c>GetGamingKBBacklight</c>),
    /// or <c>null</c> when it can't be read or the reply doesn't look like an effect.
    /// </summary>
    private byte? TryReadKeyboardBrightness()
    {
        HardwareResult<byte[]> raw = GetKeyboardPulsarEffectRaw();
        if (!raw.IsOk || raw.Value is not { Length: >= 3 } bytes || !Enum.IsDefined((PulsarEffect)bytes[0]))
        {
            return null;
        }

        return bytes[2];
    }

    public HardwareResult<RgbColor> GetKeyboardZoneColor(byte zoneMask)
    {
        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingRgbKb", (uint)zoneMask);
        if (!rawResult.IsOk)
        {
            return HardwareResult<RgbColor>.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        (byte status, RgbColor color) = AcerGamingPayload.UnpackRgbZone(rawResult.Value);
        return status != 0
            ? HardwareResult<RgbColor>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingRgbKb(0x{zoneMask:X2}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<RgbColor>.Ok(color);
    }

    public HardwareResult SetKeyboardPulsarEffect(PulsarEffectConfig config)
    {
        if (!Enum.IsDefined(config.Effect))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unknown Pulsar effect '{config.Effect}'.");
        }

        byte[] payload = AcerGamingPayload.PackPulsarEffect(config);
        return InvokeStatusCommand("SetGamingKBBacklight", payload);
    }

    public HardwareResult<byte[]> GetKeyboardPulsarEffectRaw()
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            WmiClassName,
            "GetGamingKBBacklight",
            new Dictionary<string, object> { ["gmInput"] = KeyboardDeviceId });

        if (!call.IsOk)
        {
            return HardwareResult<byte[]>.Fail(call.Status, call.Message, call.FirmwareCode);
        }

        IReadOnlyDictionary<string, object?> props = call.Value!.Properties;
        if (props.TryGetValue("gmReturn", out object? returnObj) && returnObj is not null)
        {
            if (!TryConvertToUInt64(returnObj, out ulong statusRaw))
            {
                return HardwareResult<byte[]>.Fail(
                    HardwareStatus.TransportError,
                    "GetGamingKBBacklight returned a non-convertible 'gmReturn' value.");
            }

            if (statusRaw != 0)
            {
                return HardwareResult<byte[]>.Fail(
                    HardwareStatus.RejectedByFirmware,
                    $"GetGamingKBBacklight rejected by firmware with status 0x{statusRaw:X2}.",
                    (uint)statusRaw);
            }
        }

        if (!props.TryGetValue("gmOutput", out object? outputObj) ||
            !TryConvertToByteArray(outputObj, out byte[] bytes))
        {
            return HardwareResult<byte[]>.Fail(
                HardwareStatus.TransportError,
                "GetGamingKBBacklight did not return a byte array in 'gmOutput'.");
        }

        return HardwareResult<byte[]>.Ok(bytes);
    }

    public HardwareResult<byte> GetMiscSettingRaw(byte settingId)
    {
        HardwareResult<ulong> rawResult = InvokeUInt64("GetGamingMiscSetting", (uint)settingId);
        if (!rawResult.IsOk)
        {
            return HardwareResult<byte>.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        (byte status, byte value) = AcerGamingPayload.UnpackMiscGet(rawResult.Value);
        return status != 0
            ? HardwareResult<byte>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"GetGamingMiscSetting(0x{settingId:X2}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<byte>.Ok(value);
    }

    public HardwareResult SetMiscSettingRaw(byte settingId, byte value)
    {
        ulong input = AcerGamingPayload.PackMiscSet(settingId, value);
        return InvokeStatusCommand("SetGamingMiscSetting", input);
    }

    private HardwareResult InvokeStatusCommand(string methodName, object gmInput)
    {
        HardwareResult<ulong> rawResult = InvokeUInt64(methodName, gmInput);
        if (!rawResult.IsOk)
        {
            return HardwareResult.Fail(rawResult.Status, rawResult.Message, rawResult.FirmwareCode);
        }

        byte status = (byte)(rawResult.Value & 0xFF);
        return status != 0
            ? HardwareResult.Fail(
                HardwareStatus.RejectedByFirmware,
                $"{methodName} rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult.Ok();
    }

    private HardwareResult<ulong> InvokeUInt64(string methodName, object gmInput)
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            WmiClassName,
            methodName,
            new Dictionary<string, object> { ["gmInput"] = gmInput });

        if (!call.IsOk)
        {
            return HardwareResult<ulong>.Fail(call.Status, call.Message, call.FirmwareCode);
        }

        if (!call.Value!.Properties.TryGetValue("gmOutput", out object? rawObj) ||
            !TryConvertToUInt64(rawObj, out ulong value))
        {
            return HardwareResult<ulong>.Fail(
                HardwareStatus.TransportError,
                $"{methodName} did not return a convertible integer 'gmOutput'.");
        }

        return HardwareResult<ulong>.Ok(value);
    }

    internal static bool TryConvertToUInt64(object? rawValue, out ulong value)
    {
        value = 0;
        switch (rawValue)
        {
            case null:
                return false;
            case ulong u64:
                value = u64;
                return true;
            case uint u32:
                value = u32;
                return true;
            case ushort u16:
                value = u16;
                return true;
            case byte u8:
                value = u8;
                return true;
            case long i64 when i64 >= 0:
                value = (ulong)i64;
                return true;
            case int i32 when i32 >= 0:
                value = (uint)i32;
                return true;
            case short i16 when i16 >= 0:
                value = (ushort)i16;
                return true;
            case sbyte i8 when i8 >= 0:
                value = (byte)i8;
                return true;
            case string str:
                return ulong.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                try
                {
                    value = Convert.ToUInt64(rawValue, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                {
                    return false;
                }
        }
    }

    private static bool TryConvertToByteArray(object? rawValue, out byte[] bytes)
    {
        bytes = [];
        if (rawValue is byte[] direct)
        {
            bytes = direct;
            return true;
        }

        if (rawValue is Array array)
        {
            try
            {
                var buffer = new byte[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    buffer[i] = Convert.ToByte(array.GetValue(i), CultureInfo.InvariantCulture);
                }

                bytes = buffer;
                return true;
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return false;
            }
        }

        return false;
    }
}
