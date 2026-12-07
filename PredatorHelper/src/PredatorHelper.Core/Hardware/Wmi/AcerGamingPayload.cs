namespace PredatorHelper.Core.Hardware.Wmi;

public static class AcerGamingPayload
{
    public static ulong PackMiscSet(byte settingId, byte value) =>
        (ulong)settingId | ((ulong)value << 8);

    public static (byte Status, byte Value) UnpackMiscGet(ulong raw) =>
        ((byte)(raw & 0xFF), (byte)((raw >> 8) & 0xFF));

    public static ulong PackFanBehavior(FanChannel mask, FanMode cpuMode, FanMode gpuMode) =>
        (ulong)(ushort)mask | ((ulong)(byte)cpuMode << 16) | ((ulong)(byte)gpuMode << 22);

    public static (byte Status, FanBehaviorState State) UnpackFanBehavior(ulong raw) =>
        ((byte)(raw & 0xFF),
         new FanBehaviorState((FanMode)((raw >> 8) & 0x3), (FanMode)((raw >> 14) & 0x3)));

    public static ulong PackFanSpeed(byte fanIndex, byte percent) =>
        (ulong)fanIndex | ((ulong)Math.Clamp(percent, (byte)0, (byte)100) << 8);

    public static uint PackSysInfoCommand(ushort command, byte index = 0) =>
        (uint)command | ((uint)index << 8);

    public static (byte Status, ushort Value) UnpackSysInfoReading(ulong raw) =>
        ((byte)(raw & 0xFF), (ushort)((raw >> 8) & 0xFFFF));

    public static ulong PackRgbZone(byte zoneMask, RgbColor c) =>
        (ulong)zoneMask | ((ulong)c.R << 8) | ((ulong)c.G << 16) | ((ulong)c.B << 24);

    public static (byte Status, RgbColor Color) UnpackRgbZone(ulong raw) =>
        ((byte)(raw & 0xFF),
         new RgbColor(
             (byte)((raw >> 8) & 0xFF),
             (byte)((raw >> 16) & 0xFF),
             (byte)((raw >> 24) & 0xFF)));

    public static byte[] PackPulsarEffect(PulsarEffectConfig cfg)
    {
        byte brightness = Math.Clamp(cfg.Brightness, (byte)0, (byte)100);
        return
        [
            (byte)cfg.Effect,
            cfg.Speed,
            brightness,
            0,
            cfg.Direction,
            cfg.Color.R,
            cfg.Color.G,
            cfg.Color.B,
            0,
            1,
            0,
            0,
            0,
            0,
            0,
            0,
        ];
    }
}
