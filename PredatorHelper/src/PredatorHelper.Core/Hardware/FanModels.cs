namespace PredatorHelper.Core.Hardware;

public enum FanMode : byte
{
    Auto = 1,
    Max = 2,
    Custom = 3,
}

public enum FanIndex : byte
{
    Cpu = 1,
    Gpu = 4,
}

[Flags]
public enum FanChannel : ushort
{
    Cpu = 0x1,
    Gpu = 0x8,
    Both = Cpu | Gpu,
}

public readonly record struct FanBehaviorState(FanMode CpuMode, FanMode GpuMode);

public readonly record struct ThermalSnapshot(
    int? CpuTempC,
    int? GpuTempC,
    int? SystemTempC,
    int? CpuFanRpm,
    int? GpuFanRpm);
