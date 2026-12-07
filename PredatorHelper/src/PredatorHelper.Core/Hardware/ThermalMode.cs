namespace PredatorHelper.Core.Hardware;

public enum ThermalMode
{
    Eco,
    Quiet,
    Balanced,
    Performance,
    Turbo,
}

public static class ThermalModeMap
{
    public static byte ToWmiValue(ThermalMode mode) => mode switch
    {
        ThermalMode.Eco => 0x06,
        ThermalMode.Quiet => 0x00,
        ThermalMode.Balanced => 0x01,
        ThermalMode.Performance => 0x04,
        ThermalMode.Turbo => 0x05,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown thermal mode."),
    };

    public static ThermalMode? FromWmiValue(byte value) => value switch
    {
        0x06 => ThermalMode.Eco,
        0x00 => ThermalMode.Quiet,
        0x01 => ThermalMode.Balanced,
        0x04 => ThermalMode.Performance,
        0x05 => ThermalMode.Turbo,
        _ => null,
    };

    public static ThermalMode? FromEcByte(byte value) => value switch
    {
        0x04 => ThermalMode.Eco,
        0x01 => ThermalMode.Quiet,
        0x00 => ThermalMode.Balanced,
        0x02 => ThermalMode.Performance,
        0x03 => ThermalMode.Turbo,
        _ => null,
    };

    public static byte ToStockLedCode(ThermalMode mode) => mode switch
    {
        ThermalMode.Eco => 1,
        ThermalMode.Quiet => 2,
        ThermalMode.Balanced => 3,
        ThermalMode.Performance => 4,
        ThermalMode.Turbo => 5,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown thermal mode."),
    };
}
