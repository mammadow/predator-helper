using System.Globalization;

namespace PredatorHelper.Core.Hardware.Wmi;

public readonly record struct BatteryHealthState(
    bool ChargeLimitSupported,
    bool ChargeLimitEnabled,
    bool CalibrationSupported,
    bool CalibrationActive,
    byte RawFunctionList,
    byte[] RawFunctionStatus);

public interface IAcerBatteryWmi
{
    HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1);
    HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1);
    HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1);
    HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask);
}

public sealed class AcerBatteryWmi : IAcerBatteryWmi
{
    public const string WmiClassName = "BatteryControl";

    private const byte FunctionQueryStatus = 0x01;
    private const byte FunctionMaskChargeLimit = 0x01;
    private const byte FunctionMaskCalibration = 0x02;

    private readonly IWmiTransport _transport;

    public AcerBatteryWmi(IWmiTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public HardwareResult<BatteryHealthState> GetBatteryHealthStatus(byte batteryNo = 1)
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            WmiClassName,
            "GetBatteryHealthControlStatus",
            new Dictionary<string, object>
            {
                ["uBatteryNo"] = batteryNo,
                ["uFunctionQuery"] = FunctionQueryStatus,
                ["uReserved"] = new byte[2],
            });

        if (!call.IsOk)
        {
            return HardwareResult<BatteryHealthState>.Fail(call.Status, call.Message, call.FirmwareCode);
        }

        IReadOnlyDictionary<string, object?> props = call.Value!.Properties;

        if (props.TryGetValue("uReturn", out object? returnObj) && returnObj is not null)
        {
            if (!TryParseReturnCode(returnObj, out uint returnCode))
            {
                return HardwareResult<BatteryHealthState>.Fail(
                    HardwareStatus.TransportError,
                    "GetBatteryHealthControlStatus returned an invalid 'uReturn' value.");
            }

            if (returnCode != 0)
            {
                return HardwareResult<BatteryHealthState>.Fail(
                    HardwareStatus.RejectedByFirmware,
                    $"GetBatteryHealthControlStatus rejected by firmware with return code 0x{returnCode:X4}.",
                    returnCode);
            }
        }

        if (!props.TryGetValue("uFunctionList", out object? listObj) ||
            !TryConvertToByte(listObj, out byte functionList))
        {
            return HardwareResult<BatteryHealthState>.Fail(
                HardwareStatus.TransportError,
                "GetBatteryHealthControlStatus did not return a valid 'uFunctionList' byte.");
        }

        if (!props.TryGetValue("uFunctionStatus", out object? statusObj) ||
            !TryConvertToByteArray(statusObj, out byte[] functionStatus) ||
            functionStatus.Length == 0)
        {
            return HardwareResult<BatteryHealthState>.Fail(
                HardwareStatus.TransportError,
                "GetBatteryHealthControlStatus did not return a non-empty 'uFunctionStatus' byte array.");
        }

        return HardwareResult<BatteryHealthState>.Ok(new BatteryHealthState(
            ChargeLimitSupported: (functionList & FunctionMaskChargeLimit) != 0,
            ChargeLimitEnabled: (functionStatus[0] & FunctionMaskChargeLimit) != 0,
            CalibrationSupported: (functionList & FunctionMaskCalibration) != 0,
            CalibrationActive: (functionStatus[0] & FunctionMaskCalibration) != 0,
            RawFunctionList: functionList,
            RawFunctionStatus: functionStatus));
    }

    public HardwareResult SetChargeLimit(bool enabled, byte batteryNo = 1) =>
        SetBatteryHealthControl(FunctionMaskChargeLimit, enabled, batteryNo);

    public HardwareResult SetCalibrationMode(bool enabled, byte batteryNo = 1) =>
        SetBatteryHealthControl(FunctionMaskCalibration, enabled, batteryNo);

    public HardwareResult<WmiMethodOutput> GetBatteryFunctionDataRaw(byte functionMask)
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            WmiClassName,
            "GetBatteryFunctionData",
            new Dictionary<string, object>
            {
                ["uFunctionMask"] = functionMask,
                ["uReservedIn"] = new byte[3],
            });

        if (!call.IsOk)
        {
            return call;
        }

        IReadOnlyDictionary<string, object?> props = call.Value!.Properties;
        if (props.TryGetValue("uReturnCode", out object? returnObj) && returnObj is not null)
        {
            if (!TryParseReturnCode(returnObj, out uint returnCode))
            {
                return HardwareResult<WmiMethodOutput>.Fail(
                    HardwareStatus.TransportError,
                    "GetBatteryFunctionData returned an invalid 'uReturnCode' value.");
            }

            if (returnCode != 0)
            {
                return HardwareResult<WmiMethodOutput>.Fail(
                    HardwareStatus.RejectedByFirmware,
                    $"GetBatteryFunctionData(0x{functionMask:X2}) rejected by firmware with return code 0x{returnCode:X4}.",
                    returnCode);
            }
        }

        return HardwareResult<WmiMethodOutput>.Ok(call.Value!);
    }

    private HardwareResult SetBatteryHealthControl(byte functionMask, bool enabled, byte batteryNo)
    {
        HardwareResult<WmiMethodOutput> call = _transport.InvokeInstanceMethod(
            WmiClassName,
            "SetBatteryHealthControl",
            new Dictionary<string, object>
            {
                ["uBatteryNo"] = batteryNo,
                ["uFunctionMask"] = functionMask,
                ["uFunctionStatus"] = (byte)(enabled ? 1 : 0),
                ["uReservedIn"] = new byte[5],
            });

        if (!call.IsOk)
        {
            return HardwareResult.Fail(call.Status, call.Message, call.FirmwareCode);
        }

        if (!call.Value!.Properties.TryGetValue("uReturn", out object? returnObj) ||
            !TryParseReturnCode(returnObj, out uint returnCode))
        {
            return HardwareResult.Fail(
                HardwareStatus.TransportError,
                "SetBatteryHealthControl did not return a valid 'uReturn' value.");
        }

        return returnCode != 0
            ? HardwareResult.Fail(
                HardwareStatus.RejectedByFirmware,
                $"SetBatteryHealthControl(mask=0x{functionMask:X2}) rejected by firmware with return code 0x{returnCode:X4}.",
                returnCode)
            : HardwareResult.Ok();
    }

    private static bool TryParseReturnCode(object? rawValue, out uint code)
    {
        code = 0;
        if (rawValue is null)
        {
            return false;
        }

        if (TryConvertToByteArray(rawValue, out byte[] bytes))
        {
            if (bytes.Length == 0)
            {
                return false;
            }

            int count = Math.Min(bytes.Length, 4);
            for (int i = 0; i < count; i++)
            {
                code |= (uint)bytes[i] << (i * 8);
            }

            return true;
        }

        try
        {
            if (rawValue is string str)
            {
                return uint.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out code);
            }

            code = Convert.ToUInt32(rawValue, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static bool TryConvertToByte(object? rawValue, out byte value)
    {
        value = 0;
        if (rawValue is null)
        {
            return false;
        }

        if (rawValue is byte b)
        {
            value = b;
            return true;
        }

        try
        {
            if (rawValue is string str)
            {
                return byte.TryParse(str.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            }

            value = Convert.ToByte(rawValue, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return false;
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
