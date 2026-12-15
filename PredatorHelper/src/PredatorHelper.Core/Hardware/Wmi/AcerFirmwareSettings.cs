namespace PredatorHelper.Core.Hardware.Wmi;

/// <summary>BIOS GPU operating mode (misc setting 0x02). The value is what the firmware stores.</summary>
public enum GpuOperatingMode : byte
{
    Optimus = 1,
    DiscreteOnly = 2,
    AutomaticSelection = 3,
}

public static class GpuOperatingModeText
{
    /// <summary>The names PredatorSense uses.</summary>
    public static string ToDisplayName(this GpuOperatingMode mode) => mode switch
    {
        GpuOperatingMode.Optimus => "Optimus",
        GpuOperatingMode.DiscreteOnly => "Discrete only",
        GpuOperatingMode.AutomaticSelection => "Automatic Selection",
        _ => $"Mode {(byte)mode}",
    };
}

/// <summary>Power-off USB charging and the battery level at which the firmware stops it.</summary>
public readonly record struct UsbPowerOffChargingState(bool Enabled, byte BatteryCutoffPercent);

/// <summary>Everything <see cref="IAcerFirmwareSettings"/> can read, each with its own result.</summary>
public sealed record FirmwareSettingsSnapshot(
    HardwareResult<UsbPowerOffChargingState> UsbPowerOffCharging,
    HardwareResult<bool> LcdOverdrive,
    HardwareResult<byte> KeyboardBacklightTimeoutSeconds,
    HardwareResult<bool> BootAnimationSound,
    HardwareResult<GpuOperatingMode> GpuMode,
    HardwareResult<IReadOnlyList<GpuOperatingMode>> SupportedGpuModes)
{
    public static FirmwareSettingsSnapshot Unavailable(string? message = null) => new(
        HardwareResult<UsbPowerOffChargingState>.Fail(HardwareStatus.Unavailable, message),
        HardwareResult<bool>.Fail(HardwareStatus.Unavailable, message),
        HardwareResult<byte>.Fail(HardwareStatus.Unavailable, message),
        HardwareResult<bool>.Fail(HardwareStatus.Unavailable, message),
        HardwareResult<GpuOperatingMode>.Fail(HardwareStatus.Unavailable, message),
        HardwareResult<IReadOnlyList<GpuOperatingMode>>.Fail(HardwareStatus.Unavailable, message));
}

/// <summary>Switches to write; null fields are left as they are.</summary>
public sealed record FirmwareSettingsChange(
    UsbPowerOffChargingState? UsbPowerOffCharging = null,
    bool? LcdOverdrive = null,
    byte? KeyboardBacklightTimeoutSeconds = null,
    bool? BootAnimationSound = null,
    GpuOperatingMode? GpuMode = null)
{
    public bool IsEmpty =>
        UsbPowerOffCharging is null && LcdOverdrive is null && KeyboardBacklightTimeoutSeconds is null &&
        BootAnimationSound is null && GpuMode is null;
}

/// <summary>
/// The PredatorSense "Personal settings" switches. The firmware stores all of them across reboots, so it is the
/// source of truth. Setters read the value back and fail if the firmware did not keep it (except GPU mode, which
/// only takes effect after a restart).
/// </summary>
public interface IAcerFirmwareSettings
{
    HardwareResult<UsbPowerOffChargingState> GetUsbPowerOffCharging();
    HardwareResult SetUsbPowerOffCharging(UsbPowerOffChargingState state);
    HardwareResult<bool> GetLcdOverdrive();
    HardwareResult SetLcdOverdrive(bool enabled);
    HardwareResult<byte> GetKeyboardBacklightTimeout();
    HardwareResult SetKeyboardBacklightTimeout(byte seconds);
    HardwareResult<bool> GetBootAnimationSound();
    HardwareResult SetBootAnimationSound(bool enabled);
    HardwareResult<GpuOperatingMode> GetGpuMode();
    HardwareResult<IReadOnlyList<GpuOperatingMode>> GetSupportedGpuModes();

    /// <summary>Stores the GPU mode the BIOS uses from the next boot on.</summary>
    HardwareResult SetGpuMode(GpuOperatingMode mode);

    FirmwareSettingsSnapshot ReadAll() => new(
        GetUsbPowerOffCharging(),
        GetLcdOverdrive(),
        GetKeyboardBacklightTimeout(),
        GetBootAnimationSound(),
        GetGpuMode(),
        GetSupportedGpuModes());
}

/// <summary>
/// Reaches the switches the way Acer's own services do (mapped on a PHN16-71, BIOS V1.20):
/// <list type="bullet">
/// <item>Power-off USB charging: <c>APGeAction.GetFunction(0x04)</c> returns status, state (0x0F on, 0x1F off) and
/// battery cut-off % in bytes 0, 1, 2. <c>SetFunction</c> takes the same layout.</item>
/// <item>Keyboard backlight timeout: <c>APGeAction.GetFunction(0x088401)</c> has the seconds in byte 5;
/// <c>SetFunction(0x088402 | seconds &lt;&lt; 40)</c> writes them. 0 means never.</item>
/// <item>LCD overdrive: <c>AcerGamingFunction.GetGamingProfile(0)</c> has the state in byte 6;
/// <c>SetGamingProfile(0x10 | on &lt;&lt; 48)</c> writes it (0x10 selects the overdrive field).</item>
/// <item>Boot animation and sound: misc setting 0x06. GPU mode: misc 0x02, supported modes: misc 0x09.</item>
/// </list>
/// </summary>
public sealed class AcerFirmwareSettings : IAcerFirmwareSettings
{
    public const string ApgeClassName = "APGeAction";

    internal const uint UsbChargingFunction = 0x04;
    internal const byte UsbStateOn = 0x0F;
    internal const byte UsbStateOff = 0x1F;
    internal const uint KeyboardTimeoutGetInput = 0x088401;
    internal const ulong KeyboardTimeoutSetInput = 0x088402;
    internal const int KeyboardTimeoutShift = 40;
    internal const ulong OverdriveFieldMask = 0x10;
    internal const int OverdriveShift = 48;

    /// <summary>Battery cut-off levels PredatorSense offers for power-off USB charging.</summary>
    public static readonly IReadOnlyList<byte> UsbCutoffPercents = [10, 20, 30];

    private readonly IWmiTransport _transport;
    private readonly IAcerGamingWmi _gaming;

    public AcerFirmwareSettings(IWmiTransport transport, IAcerGamingWmi gaming)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(gaming);
        _transport = transport;
        _gaming = gaming;
    }

    public HardwareResult<UsbPowerOffChargingState> GetUsbPowerOffCharging()
    {
        HardwareResult<ulong> raw = InvokeChecked(ApgeClassName, "GetFunction", "uiInput", UsbChargingFunction, "uiOutput");
        if (!raw.IsOk)
        {
            return HardwareResult<UsbPowerOffChargingState>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
        }

        byte state = (byte)((raw.Value >> 8) & 0xFF);
        byte cutoff = (byte)((raw.Value >> 16) & 0xFF);
        return state switch
        {
            UsbStateOn => HardwareResult<UsbPowerOffChargingState>.Ok(new UsbPowerOffChargingState(true, cutoff)),
            UsbStateOff => HardwareResult<UsbPowerOffChargingState>.Ok(new UsbPowerOffChargingState(false, cutoff)),
            _ => HardwareResult<UsbPowerOffChargingState>.Fail(
                HardwareStatus.TransportError,
                $"Unknown power-off USB charging state 0x{state:X2} (raw 0x{raw.Value:X})."),
        };
    }

    public HardwareResult SetUsbPowerOffCharging(UsbPowerOffChargingState state)
    {
        if (!UsbCutoffPercents.Contains(state.BatteryCutoffPercent))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Battery cut-off must be one of {string.Join(", ", UsbCutoffPercents)} %, not {state.BatteryCutoffPercent}.");
        }

        byte stateByte = state.Enabled ? UsbStateOn : UsbStateOff;
        ulong input = UsbChargingFunction | ((ulong)stateByte << 8) | ((ulong)state.BatteryCutoffPercent << 16);
        HardwareResult<ulong> write = InvokeChecked(ApgeClassName, "SetFunction", "uiInput", input, "uiOutput");
        if (!write.IsOk)
        {
            return HardwareResult.Fail(write.Status, write.Message, write.FirmwareCode);
        }

        return VerifyReadBack("Power-off USB charging", GetUsbPowerOffCharging(), state);
    }

    public HardwareResult<bool> GetLcdOverdrive()
    {
        HardwareResult<ulong> raw = InvokeChecked(AcerGamingWmi.WmiClassName, "GetGamingProfile", "gmInput", 0u, "gmOutput");
        return raw.IsOk
            ? HardwareResult<bool>.Ok(((raw.Value >> OverdriveShift) & 0xFF) != 0)
            : HardwareResult<bool>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
    }

    public HardwareResult SetLcdOverdrive(bool enabled)
    {
        ulong input = OverdriveFieldMask | ((enabled ? 1UL : 0UL) << OverdriveShift);
        HardwareResult<ulong> write = InvokeChecked(AcerGamingWmi.WmiClassName, "SetGamingProfile", "gmInput", input, "gmOutput");
        if (!write.IsOk)
        {
            return HardwareResult.Fail(write.Status, write.Message, write.FirmwareCode);
        }

        return VerifyReadBack("LCD overdrive", GetLcdOverdrive(), enabled);
    }

    public HardwareResult<byte> GetKeyboardBacklightTimeout()
    {
        HardwareResult<ulong> raw = InvokeChecked(ApgeClassName, "GetFunction", "uiInput", KeyboardTimeoutGetInput, "uiOutput");
        return raw.IsOk
            ? HardwareResult<byte>.Ok((byte)((raw.Value >> KeyboardTimeoutShift) & 0xFF))
            : HardwareResult<byte>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
    }

    public HardwareResult SetKeyboardBacklightTimeout(byte seconds)
    {
        ulong input = KeyboardTimeoutSetInput | ((ulong)seconds << KeyboardTimeoutShift);
        HardwareResult<ulong> write = InvokeChecked(ApgeClassName, "SetFunction", "uiInput", input, "uiOutput");
        if (!write.IsOk)
        {
            return HardwareResult.Fail(write.Status, write.Message, write.FirmwareCode);
        }

        return VerifyReadBack("Keyboard backlight timeout", GetKeyboardBacklightTimeout(), seconds);
    }

    public HardwareResult<bool> GetBootAnimationSound()
    {
        HardwareResult<byte> raw = _gaming.GetMiscSettingRaw(AcerGamingMiscIds.BootAnimationSound);
        return raw.IsOk
            ? HardwareResult<bool>.Ok(raw.Value != 0)
            : HardwareResult<bool>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
    }

    public HardwareResult SetBootAnimationSound(bool enabled)
    {
        HardwareResult write = _gaming.SetMiscSettingRaw(AcerGamingMiscIds.BootAnimationSound, enabled ? (byte)1 : (byte)0);
        return write.IsOk ? VerifyReadBack("Boot animation and sound", GetBootAnimationSound(), enabled) : write;
    }

    public HardwareResult<GpuOperatingMode> GetGpuMode()
    {
        HardwareResult<byte> raw = _gaming.GetMiscSettingRaw(AcerGamingMiscIds.GpuMode);
        if (!raw.IsOk)
        {
            return HardwareResult<GpuOperatingMode>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
        }

        var mode = (GpuOperatingMode)raw.Value;
        return Enum.IsDefined(mode)
            ? HardwareResult<GpuOperatingMode>.Ok(mode)
            : HardwareResult<GpuOperatingMode>.Fail(HardwareStatus.TransportError, $"Unknown GPU mode value 0x{raw.Value:X2}.");
    }

    public HardwareResult<IReadOnlyList<GpuOperatingMode>> GetSupportedGpuModes()
    {
        HardwareResult<byte> raw = _gaming.GetMiscSettingRaw(AcerGamingMiscIds.GpuModeSupported);
        if (!raw.IsOk)
        {
            return HardwareResult<IReadOnlyList<GpuOperatingMode>>.Fail(raw.Status, raw.Message, raw.FirmwareCode);
        }

        return HardwareResult<IReadOnlyList<GpuOperatingMode>>.Ok(DecodeSupportedGpuModes(raw.Value));
    }

    public HardwareResult SetGpuMode(GpuOperatingMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown GPU mode '{mode}'.");
        }

        HardwareResult<IReadOnlyList<GpuOperatingMode>> supported = GetSupportedGpuModes();
        if (supported.IsOk && !supported.Value!.Contains(mode))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"This laptop does not offer GPU mode '{mode}'.");
        }

        return _gaming.SetMiscSettingRaw(AcerGamingMiscIds.GpuMode, (byte)mode);
    }

    /// <summary>Misc 0x09 sets bit (mode - 1) for each mode the BIOS offers (0x07 = all three).</summary>
    public static IReadOnlyList<GpuOperatingMode> DecodeSupportedGpuModes(byte mask) =>
        Enum.GetValues<GpuOperatingMode>().Where(m => (mask & (1 << ((byte)m - 1))) != 0).ToArray();

    private static HardwareResult VerifyReadBack<T>(string name, HardwareResult<T> readBack, T expected)
    {
        if (!readBack.IsOk)
        {
            return HardwareResult.Fail(readBack.Status, $"{name} was written but could not be read back: {readBack.Message}", readBack.FirmwareCode);
        }

        return EqualityComparer<T>.Default.Equals(readBack.Value, expected)
            ? HardwareResult.Ok()
            : HardwareResult.Fail(
                HardwareStatus.RejectedByFirmware,
                $"{name}: the firmware reports {readBack.Value} after writing {expected}.");
    }

    /// <summary>Calls a method and fails if the low byte of its output (the firmware status) is not zero.</summary>
    private HardwareResult<ulong> InvokeChecked(string className, string methodName, string inputName, object input, string outputName)
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            className,
            methodName,
            new Dictionary<string, object> { [inputName] = input });

        if (!call.IsOk)
        {
            return HardwareResult<ulong>.Fail(call.Status, call.Message, call.FirmwareCode);
        }

        if (!call.Value!.Properties.TryGetValue(outputName, out object? rawObj) ||
            !AcerGamingWmi.TryConvertToUInt64(rawObj, out ulong value))
        {
            return HardwareResult<ulong>.Fail(
                HardwareStatus.TransportError,
                $"{className}.{methodName} did not return a convertible integer '{outputName}'.");
        }

        byte status = (byte)(value & 0xFF);
        return status != 0
            ? HardwareResult<ulong>.Fail(
                HardwareStatus.RejectedByFirmware,
                $"{className}.{methodName}(0x{input:X}) rejected by firmware with status 0x{status:X2}.",
                status)
            : HardwareResult<ulong>.Ok(value);
    }
}

/// <summary>Used where no firmware is reachable (tests that do not care, unsupported machines).</summary>
public sealed class UnavailableFirmwareSettings : IAcerFirmwareSettings
{
    public static readonly UnavailableFirmwareSettings Instance = new();

    private const string Reason = "Firmware switches are not available.";

    private UnavailableFirmwareSettings()
    {
    }

    public HardwareResult<UsbPowerOffChargingState> GetUsbPowerOffCharging() => HardwareResult<UsbPowerOffChargingState>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult SetUsbPowerOffCharging(UsbPowerOffChargingState state) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult<bool> GetLcdOverdrive() => HardwareResult<bool>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult SetLcdOverdrive(bool enabled) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult<byte> GetKeyboardBacklightTimeout() => HardwareResult<byte>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult SetKeyboardBacklightTimeout(byte seconds) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult<bool> GetBootAnimationSound() => HardwareResult<bool>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult SetBootAnimationSound(bool enabled) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult<GpuOperatingMode> GetGpuMode() => HardwareResult<GpuOperatingMode>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult<IReadOnlyList<GpuOperatingMode>> GetSupportedGpuModes() => HardwareResult<IReadOnlyList<GpuOperatingMode>>.Fail(HardwareStatus.Unavailable, Reason);
    public HardwareResult SetGpuMode(GpuOperatingMode mode) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);
}
