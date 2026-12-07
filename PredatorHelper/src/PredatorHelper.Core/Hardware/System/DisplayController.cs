using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public enum BlueLightLevel
{
    Off = 0,
    Low = 1,
    Medium = 2,
    High = 3,
}

public interface IDisplayController : IDisposable
{
    IReadOnlyList<int> GetSupportedRefreshRates();
    int? GetCurrentRefreshRate();
    HardwareResult SetRefreshRate(int hz);
    HardwareResult SetBlueLightLevel(BlueLightLevel level);
    HardwareResult RestoreGammaRamp();
}

public static class GammaRampMath
{
    public const int ChannelLength = 256;
    public const int RampElementCount = ChannelLength * 3;

    public static ushort[] BuildWarmthRamp(BlueLightLevel level)
    {
        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Unknown blue light level.");
        }

        ushort[] ramp = new ushort[RampElementCount];

        if (level == BlueLightLevel.Off)
        {
            for (int i = 0; i < ChannelLength; i++)
            {
                ushort identity = (ushort)(i << 8);
                ramp[i] = identity;
                ramp[ChannelLength + i] = identity;
                ramp[(ChannelLength * 2) + i] = identity;
            }

            return ramp;
        }

        (double greenScale, double blueScale) = level switch
        {
            BlueLightLevel.Low => (0.94, 0.84),
            BlueLightLevel.Medium => (0.87, 0.70),
            BlueLightLevel.High => (0.79, 0.54),
            _ => (1.0, 1.0),
        };

        for (int i = 0; i < ChannelLength; i++)
        {
            int linear = i << 8;
            ramp[i] = (ushort)linear;
            ramp[ChannelLength + i] = ScaleChannelValue(linear, greenScale);
            ramp[(ChannelLength * 2) + i] = ScaleChannelValue(linear, blueScale);
        }

        return ramp;
    }

    private static ushort ScaleChannelValue(int linear, double scale) =>
        (ushort)Math.Clamp((int)Math.Round(linear * scale, MidpointRounding.AwayFromZero), 0, ushort.MaxValue);
}

public sealed class DisplayController : IDisplayController
{
    private const int EnumCurrentSettings = -1;
    private const uint DmDisplayFrequency = 0x00400000u;
    private const uint CdsUpdateRegistry = 0x00000001u;
    private const int DispChangeSuccessful = 0;
    private const int DispChangeRestart = 1;
    private const int DispChangeBadMode = -2;

    private readonly object _sync = new();
    private ushort[]? _initialRamp;
    private bool _gammaModified;
    private int _disposed;

    public IReadOnlyList<int> GetSupportedRefreshRates()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!TryGetCurrentMode(out DevModeW current))
        {
            return [];
        }

        var rates = new SortedSet<int>();
        int modeIndex = 0;
        while (true)
        {
            DevModeW mode = CreateDevMode();
            if (!NativeMethods.EnumDisplaySettingsW(null, modeIndex, ref mode))
            {
                break;
            }

            modeIndex++;

            if (mode.dmPelsWidth == current.dmPelsWidth &&
                mode.dmPelsHeight == current.dmPelsHeight &&
                mode.dmBitsPerPel == current.dmBitsPerPel &&
                mode.dmDisplayOrientation == current.dmDisplayOrientation &&
                mode.dmDisplayFrequency > 1)
            {
                rates.Add((int)mode.dmDisplayFrequency);
            }
        }

        return rates.ToArray();
    }

    public int? GetCurrentRefreshRate()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!TryGetCurrentMode(out DevModeW current) || current.dmDisplayFrequency <= 1)
        {
            return null;
        }

        return (int)current.dmDisplayFrequency;
    }

    public HardwareResult SetRefreshRate(int hz)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (hz <= 0)
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Refresh rate must be positive; got {hz} Hz.");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (!TryGetCurrentMode(out DevModeW current))
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Unable to query current display settings.");
            }

            if ((int)current.dmDisplayFrequency == hz)
            {
                return HardwareResult.Ok();
            }

            if (!TryFindModeForRefreshRate(current, hz, out DevModeW targetMode))
            {
                return HardwareResult.Fail(
                    HardwareStatus.InvalidArgument,
                    $"Refresh rate {hz} Hz is not supported at {current.dmPelsWidth}x{current.dmPelsHeight}.");
            }

            targetMode.dmFields |= DmDisplayFrequency;
            int status = NativeMethods.ChangeDisplaySettingsExW(
                null,
                ref targetMode,
                IntPtr.Zero,
                CdsUpdateRegistry,
                IntPtr.Zero);

            return status switch
            {
                DispChangeSuccessful or DispChangeRestart => HardwareResult.Ok(),
                DispChangeBadMode => HardwareResult.Fail(
                    HardwareStatus.InvalidArgument,
                    $"Display driver rejected {hz} Hz mode (DISP_CHANGE_BADMODE).",
                    unchecked((uint)status)),
                _ => HardwareResult.Fail(
                    HardwareStatus.TransportError,
                    $"ChangeDisplaySettingsExW failed with status {status}.",
                    unchecked((uint)status)),
            };
        }
    }

    public HardwareResult SetBlueLightLevel(BlueLightLevel level)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!Enum.IsDefined(level))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unknown BlueLightLevel value '{level}'.");
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (level == BlueLightLevel.Off)
            {
                return _initialRamp is not null && _gammaModified
                    ? RestoreGammaRampCore()
                    : HardwareResult.Ok();
            }

            IntPtr hdc = NativeMethods.GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Failed to acquire primary display device context.");
            }

            try
            {
                if (_initialRamp is null)
                {
                    ushort[] initial = new ushort[GammaRampMath.RampElementCount];
                    if (!NativeMethods.GetDeviceGammaRamp(hdc, initial))
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.Unavailable,
                            "Primary display device does not support GDI gamma ramp capture.");
                    }

                    _initialRamp = initial;
                }

                ushort[] warmthRamp = GammaRampMath.BuildWarmthRamp(level);
                if (!NativeMethods.SetDeviceGammaRamp(hdc, warmthRamp))
                {
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        "SetDeviceGammaRamp failed (display driver, HDR, or Night Light may restrict gamma LUT writes).");
                }

                _gammaModified = true;
                return HardwareResult.Ok();
            }
            finally
            {
                _ = NativeMethods.ReleaseDC(IntPtr.Zero, hdc);
            }
        }
    }

    public HardwareResult RestoreGammaRamp()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return RestoreGammaRampCore();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_gammaModified && _initialRamp is not null)
            {
                try
                {
                    _ = RestoreGammaRampCore();
                }
                catch
                {
                }
            }
        }
    }

    private HardwareResult RestoreGammaRampCore()
    {
        if (_initialRamp is null)
        {
            _gammaModified = false;
            return HardwareResult.Ok();
        }

        IntPtr hdc = NativeMethods.GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "Failed to acquire primary display device context for gamma restore.");
        }

        try
        {
            if (!NativeMethods.SetDeviceGammaRamp(hdc, _initialRamp))
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "Failed to restore original GDI gamma ramp.");
            }

            _gammaModified = false;
            return HardwareResult.Ok();
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    private static bool TryGetCurrentMode(out DevModeW mode)
    {
        mode = CreateDevMode();
        return NativeMethods.EnumDisplaySettingsW(null, EnumCurrentSettings, ref mode);
    }

    internal delegate bool TryEnumDisplayMode(int modeIndex, ref DevModeW mode);

    private static bool TryFindModeForRefreshRate(in DevModeW current, int hz, out DevModeW matchingMode) =>
        TryFindModeForRefreshRate(current, hz, EnumPrimaryDisplayMode, out matchingMode);

    internal static bool TryFindModeForRefreshRate(
        in DevModeW current,
        int hz,
        TryEnumDisplayMode enumerateMode,
        out DevModeW matchingMode)
    {
        DevModeW? fallback = null;
        int modeIndex = 0;
        while (true)
        {
            DevModeW candidate = CreateDevMode();
            if (!enumerateMode(modeIndex, ref candidate))
            {
                break;
            }

            modeIndex++;

            if (candidate.dmPelsWidth == current.dmPelsWidth &&
                candidate.dmPelsHeight == current.dmPelsHeight &&
                candidate.dmBitsPerPel == current.dmBitsPerPel &&
                candidate.dmDisplayOrientation == current.dmDisplayOrientation &&
                candidate.dmDisplayFrequency == (uint)hz)
            {
                if (candidate.dmDisplayFixedOutput == current.dmDisplayFixedOutput)
                {
                    matchingMode = candidate;
                    return true;
                }

                fallback ??= candidate;
            }
        }

        if (fallback.HasValue)
        {
            matchingMode = fallback.Value;
            return true;
        }

        matchingMode = default;
        return false;
    }

    private static bool EnumPrimaryDisplayMode(int modeIndex, ref DevModeW mode) =>
        NativeMethods.EnumDisplaySettingsW(null, modeIndex, ref mode);

    internal static DevModeW CreateDevMode() => new()
    {
        dmDeviceName = string.Empty,
        dmFormName = string.Empty,
        dmSize = (ushort)Marshal.SizeOf<DevModeW>(),
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DevModeW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumDisplaySettingsW(
            string? lpszDeviceName,
            int iModeNum,
            ref DevModeW lpDevMode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int ChangeDisplaySettingsExW(
            string? lpszDeviceName,
            ref DevModeW lpDevMode,
            IntPtr hwnd,
            uint dwflags,
            IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetDeviceGammaRamp(IntPtr hdc, [Out] ushort[] lpRamp);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetDeviceGammaRamp(IntPtr hdc, [In] ushort[] lpRamp);
    }
}
