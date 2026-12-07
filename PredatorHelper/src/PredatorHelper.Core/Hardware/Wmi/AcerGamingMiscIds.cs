namespace PredatorHelper.Core.Hardware.Wmi;

public static class AcerGamingMiscIds
{
    public const byte Setting01 = 0x01;
    public const byte Setting02 = 0x02;
    public const byte Setting06 = 0x06;
    public const byte Setting07 = 0x07;
    public const byte GpuModeCurrent = 0x08;
    public const byte GpuModeSupported = 0x09;
    public const byte SupportedProfiles = 0x0A;
    public const byte PlatformProfile = 0x0B;

    public static readonly byte[] Phn1671ActiveMiscIds =
    [
        Setting01,
        Setting02,
        Setting06,
        Setting07,
        GpuModeCurrent,
        GpuModeSupported,
        SupportedProfiles,
        PlatformProfile,
    ];
}
