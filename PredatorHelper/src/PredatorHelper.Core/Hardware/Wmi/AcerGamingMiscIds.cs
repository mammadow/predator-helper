namespace PredatorHelper.Core.Hardware.Wmi;

/// <summary>
/// <c>GetGamingMiscSetting</c> ids that answer on a PHN16-71 (BIOS V1.20). Meanings were mapped against
/// PredatorSense; the ones still called SettingNN have not been identified.
/// </summary>
public static class AcerGamingMiscIds
{
    public const byte Setting01 = 0x01;

    /// <summary>GPU operating mode the BIOS boots with: 1 Optimus, 2 discrete only, 3 automatic selection.</summary>
    public const byte GpuMode = 0x02;

    /// <summary>System boot animation and sound: 0 off, 1 on.</summary>
    public const byte BootAnimationSound = 0x06;

    public const byte Setting07 = 0x07;

    /// <summary>Reads 1 whatever the GPU mode is; it is not the GPU mode.</summary>
    public const byte Setting08 = 0x08;

    /// <summary>GPU modes the BIOS offers: bit (mode - 1) per <see cref="GpuOperatingMode"/>.</summary>
    public const byte GpuModeSupported = 0x09;

    public const byte SupportedProfiles = 0x0A;
    public const byte PlatformProfile = 0x0B;

    public static readonly byte[] Phn1671ActiveMiscIds =
    [
        Setting01,
        GpuMode,
        BootAnimationSound,
        Setting07,
        Setting08,
        GpuModeSupported,
        SupportedProfiles,
        PlatformProfile,
    ];
}
