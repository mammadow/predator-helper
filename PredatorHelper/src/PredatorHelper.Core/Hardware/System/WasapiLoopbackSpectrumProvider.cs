using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

public readonly record struct WaveAudioFormat(
    int SampleRateHz,
    int Channels,
    int BitsPerSample,
    bool IsFloat);

internal enum WasapiReadStatus
{
    Empty,
    PacketRead,
    DeviceInvalidated,
    Error,
}

internal interface IWasapiLoopbackSession : IDisposable
{
    HardwareResult<WaveAudioFormat> Open();
    WasapiReadStatus ReadNextPacket(AudioSpectrumAnalyzer analyzer, WaveAudioFormat format);
}

public sealed class WasapiLoopbackSpectrumProvider : IAudioSpectrumProvider
{
    internal const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    private const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
    private const int ErrorAccessDenied = unchecked((int)0x80070005);
    private const int AudclntBufferFlagsSilent = 0x2;

    private static readonly Guid KsDataFormatSubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KsDataFormatSubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly TimeSpan ReinitCooldown = TimeSpan.FromMilliseconds(500);

    private readonly Func<IWasapiLoopbackSession> _sessionFactory;
    private readonly TimeProvider _timeProvider;
    private readonly AudioSpectrumAnalyzer _analyzer;
    private readonly object _sync = new();

    private CancellationTokenSource? _runCts;
    private Thread? _workerThread;
    private AudioBands _latestBands;
    private int _isActive;
    private int _disposed;

    public WasapiLoopbackSpectrumProvider()
        : this(static () => new CoreAudioWasapiLoopbackSession(), TimeProvider.System)
    {
    }

    internal WasapiLoopbackSpectrumProvider(
        Func<IWasapiLoopbackSession> sessionFactory,
        TimeProvider? timeProvider = null,
        AudioSpectrumAnalyzer? analyzer = null)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        _sessionFactory = sessionFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _analyzer = analyzer ?? new AudioSpectrumAnalyzer();
    }

    public bool IsActive => Volatile.Read(ref _isActive) != 0 && Volatile.Read(ref _disposed) == 0;

    public HardwareResult Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, "WasapiLoopbackSpectrumProvider has been disposed.");
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "WasapiLoopbackSpectrumProvider has been disposed.");
            }

            if (_workerThread is not null)
            {
                return HardwareResult.Ok();
            }

            var cts = new CancellationTokenSource();
            _runCts = cts;
            Volatile.Write(ref _isActive, 1);

            var thread = new Thread(() => RunCaptureLoop(cts.Token))
            {
                IsBackground = true,
                Name = "PredatorHelper.WasapiLoopback",
            };
            _workerThread = thread;
            thread.Start();
            return HardwareResult.Ok();
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        CancellationTokenSource? ctsToDispose;

        lock (_sync)
        {
            ctsToDispose = _runCts;
            _runCts = null;
            threadToJoin = _workerThread;
            _workerThread = null;
            Volatile.Write(ref _isActive, 0);
        }

        if (ctsToDispose is not null)
        {
            try
            {
                ctsToDispose.Cancel();
            }
            catch
            {
                // Ignore concurrent cancellation races during shutdown.
            }

            ctsToDispose.Dispose();
        }

        if (threadToJoin is not null && Thread.CurrentThread.ManagedThreadId != threadToJoin.ManagedThreadId)
        {
            threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        lock (_sync)
        {
            _latestBands = default;
            _analyzer.Reset();
        }
    }

    public AudioBands GetLatestBands()
    {
        if (!IsActive)
        {
            return default;
        }

        lock (_sync)
        {
            return _latestBands;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }

    internal static bool TryParseWaveFormat(ReadOnlySpan<byte> bytes, out WaveAudioFormat format)
    {
        format = default;
        if (bytes.Length < 16)
        {
            return false;
        }

        ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(bytes[0..2]);
        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..4]);
        int sampleRate = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..8]);
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..16]);

        if (channels == 0 || sampleRate <= 0)
        {
            return false;
        }

        if (formatTag == 1 && bitsPerSample is 16 or 24 or 32)
        {
            format = new WaveAudioFormat(sampleRate, channels, bitsPerSample, IsFloat: false);
            return true;
        }

        if (formatTag == 3 && bitsPerSample == 32)
        {
            format = new WaveAudioFormat(sampleRate, channels, bitsPerSample, IsFloat: true);
            return true;
        }

        if (formatTag == 0xFFFE && bytes.Length >= 40)
        {
            var subFormat = new Guid(bytes.Slice(24, 16));
            if (subFormat == KsDataFormatSubtypeIeeeFloat && bitsPerSample == 32)
            {
                format = new WaveAudioFormat(sampleRate, channels, bitsPerSample, IsFloat: true);
                return true;
            }

            if (subFormat == KsDataFormatSubtypePcm && bitsPerSample is 16 or 24 or 32)
            {
                format = new WaveAudioFormat(sampleRate, channels, bitsPerSample, IsFloat: false);
                return true;
            }
        }

        return false;
    }

    internal static HardwareStatus MapHresult(int hr) =>
        hr switch
        {
            ErrorAccessDenied => HardwareStatus.AccessDenied,
            AudclntEExclusiveModeNotAllowed => HardwareStatus.AccessDenied,
            AudclntEDeviceInvalidated => HardwareStatus.Unavailable,
            _ => HardwareStatus.Unavailable,
        };

    private void RunCaptureLoop(CancellationToken ct)
    {
        IWasapiLoopbackSession? session = null;
        WaveAudioFormat activeFormat = default;
        long? cooldownStartTicks = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (session is null)
                {
                    if (cooldownStartTicks.HasValue &&
                        _timeProvider.GetElapsedTime(cooldownStartTicks.Value) < ReinitCooldown)
                    {
                        Thread.Sleep(15);
                        continue;
                    }

                    session = _sessionFactory();
                    HardwareResult<WaveAudioFormat> openRes = session.Open();
                    if (!openRes.IsOk)
                    {
                        session.Dispose();
                        session = null;
                        cooldownStartTicks = _timeProvider.GetTimestamp();
                        Thread.Sleep(25);
                        continue;
                    }

                    activeFormat = openRes.Value;
                    cooldownStartTicks = null;
                }

                WasapiReadStatus status = session.ReadNextPacket(_analyzer, activeFormat);
                switch (status)
                {
                    case WasapiReadStatus.PacketRead:
                        PublishBands(_analyzer.LatestBands);
                        break;
                    case WasapiReadStatus.Empty:
                        PublishBands(_analyzer.DecaySilence());
                        Thread.Sleep(10);
                        break;
                    case WasapiReadStatus.DeviceInvalidated:
                    case WasapiReadStatus.Error:
                        session.Dispose();
                        session = null;
                        cooldownStartTicks = _timeProvider.GetTimestamp();
                        PublishBands(_analyzer.DecaySilence());
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[WasapiLoopbackSpectrumProvider] Capture loop stopped: {ex.Message}");
        }
        finally
        {
            session?.Dispose();
        }
    }

    private void PublishBands(AudioBands bands)
    {
        lock (_sync)
        {
            _latestBands = bands;
        }
    }

    private sealed class CoreAudioWasapiLoopbackSession : IWasapiLoopbackSession
    {
        private const int ERender = 0;
        private const int ERoleMultimedia = 1;
        private const uint ClsCtxAll = 23;
        private const uint AudclntStreamFlagsLoopback = 0x00020000;
        private const uint CoinitMultithreaded = 0x0;
        private const int RpcEChangedMode = unchecked((int)0x80010106);

        private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

        private IMMDeviceEnumerator? _enumerator;
        private IMMDevice? _device;
        private IAudioClient? _audioClient;
        private IAudioCaptureClient? _captureClient;
        private bool _comInitialized;
        private byte[] _scratchBuffer = new byte[4096];

        public HardwareResult<WaveAudioFormat> Open()
        {
            Dispose();

            int initHr = NativeMethods.CoInitializeEx(nint.Zero, CoinitMultithreaded);
            if (initHr is 0 or 1)
            {
                _comInitialized = true;
            }
            else if (initHr != RpcEChangedMode)
            {
                return HardwareResult<WaveAudioFormat>.Fail(MapHresult(initHr), $"CoInitializeEx failed: 0x{initHr:X8}");
            }

            nint mixFormatPtr = nint.Zero;
            try
            {
                Type? enumeratorType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator, throwOnError: false);
                if (enumeratorType is null)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(HardwareStatus.Unavailable, "MMDeviceEnumerator CLSID unavailable.");
                }

                _enumerator = Activator.CreateInstance(enumeratorType) as IMMDeviceEnumerator;
                if (_enumerator is null)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(HardwareStatus.Unavailable, "Failed to create IMMDeviceEnumerator.");
                }

                int hr = _enumerator.GetDefaultAudioEndpoint(ERender, ERoleMultimedia, out _device);
                if (hr < 0 || _device is null)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"GetDefaultAudioEndpoint failed: 0x{hr:X8}");
                }

                Guid audioClientIid = IidIAudioClient;
                hr = _device.Activate(ref audioClientIid, ClsCtxAll, nint.Zero, out object? clientObj);
                _audioClient = clientObj as IAudioClient;
                if (clientObj is not null && _audioClient is null)
                {
                    ReleaseUnexpectedComObject(clientObj);
                }

                if (hr < 0 || _audioClient is null)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"IMMDevice.Activate(IAudioClient) failed: 0x{hr:X8}");
                }

                hr = _audioClient.GetMixFormat(out mixFormatPtr);
                if (hr < 0 || mixFormatPtr == nint.Zero)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"GetMixFormat failed: 0x{hr:X8}");
                }

                WaveAudioFormat parsedFormat;
                unsafe
                {
                    int cbSize = Marshal.ReadInt16(mixFormatPtr, 16);
                    int totalBytes = Math.Clamp(18 + cbSize, 18, 128);
                    if (!TryParseWaveFormat(new ReadOnlySpan<byte>((void*)mixFormatPtr, totalBytes), out parsedFormat))
                    {
                        return HardwareResult<WaveAudioFormat>.Fail(HardwareStatus.Unavailable, "Unsupported WASAPI mix format.");
                    }
                }

                const long hns200Ms = 2_000_000;
                hr = _audioClient.Initialize(
                    shareMode: 0,
                    streamFlags: AudclntStreamFlagsLoopback,
                    hnsBufferDuration: hns200Ms,
                    hnsPeriodicity: 0,
                    pFormat: mixFormatPtr,
                    audioSessionGuid: nint.Zero);
                if (hr < 0)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"IAudioClient.Initialize failed: 0x{hr:X8}");
                }

                Guid captureClientIid = IidIAudioCaptureClient;
                hr = _audioClient.GetService(ref captureClientIid, out object? captureObj);
                _captureClient = captureObj as IAudioCaptureClient;
                if (captureObj is not null && _captureClient is null)
                {
                    ReleaseUnexpectedComObject(captureObj);
                }

                if (hr < 0 || _captureClient is null)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"IAudioClient.GetService failed: 0x{hr:X8}");
                }

                hr = _audioClient.Start();
                if (hr < 0)
                {
                    return HardwareResult<WaveAudioFormat>.Fail(MapHresult(hr), $"IAudioClient.Start failed: 0x{hr:X8}");
                }

                return HardwareResult<WaveAudioFormat>.Ok(parsedFormat);
            }
            catch (COMException ex)
            {
                Dispose();
                return HardwareResult<WaveAudioFormat>.Fail(MapHresult(ex.HResult), ex.Message);
            }
            catch (Exception ex)
            {
                Dispose();
                return HardwareResult<WaveAudioFormat>.Fail(HardwareStatus.Unavailable, ex.Message);
            }
            finally
            {
                if (mixFormatPtr != nint.Zero)
                {
                    Marshal.FreeCoTaskMem(mixFormatPtr);
                }
            }
        }

        public WasapiReadStatus ReadNextPacket(AudioSpectrumAnalyzer analyzer, WaveAudioFormat format)
        {
            if (_captureClient is null)
            {
                return WasapiReadStatus.Error;
            }

            int hr = _captureClient.GetNextPacketSize(out uint packetFrames);
            if (hr == AudclntEDeviceInvalidated)
            {
                return WasapiReadStatus.DeviceInvalidated;
            }

            if (hr < 0)
            {
                return WasapiReadStatus.Error;
            }

            if (packetFrames == 0)
            {
                return WasapiReadStatus.Empty;
            }

            hr = _captureClient.GetBuffer(
                out nint dataPtr,
                out uint numFramesToRead,
                out uint flags,
                out _,
                out _);

            if (hr == AudclntEDeviceInvalidated)
            {
                return WasapiReadStatus.DeviceInvalidated;
            }

            if (hr < 0)
            {
                return WasapiReadStatus.Error;
            }

            try
            {
                if ((flags & AudclntBufferFlagsSilent) != 0 || dataPtr == nint.Zero || numFramesToRead == 0)
                {
                    analyzer.DecaySilence();
                }
                else
                {
                    int blockAlign = format.Channels * (format.BitsPerSample / 8);
                    int byteCount = checked((int)numFramesToRead * blockAlign);
                    if (_scratchBuffer.Length < byteCount)
                    {
                        _scratchBuffer = new byte[byteCount];
                    }

                    Marshal.Copy(dataPtr, _scratchBuffer, 0, byteCount);
                    analyzer.ProcessAudioFrames(
                        _scratchBuffer.AsSpan(0, byteCount),
                        format.Channels,
                        format.BitsPerSample,
                        format.IsFloat,
                        format.SampleRateHz);
                }
            }
            finally
            {
                _ = _captureClient.ReleaseBuffer(numFramesToRead);
            }

            return WasapiReadStatus.PacketRead;
        }

        public void Dispose()
        {
            if (_audioClient is not null)
            {
                try
                {
                    _ = _audioClient.Stop();
                }
                catch
                {
                    // Ignore stop failures during teardown.
                }
            }

            ReleaseComObject(ref _captureClient);
            ReleaseComObject(ref _audioClient);
            ReleaseComObject(ref _device);
            ReleaseComObject(ref _enumerator);

            if (_comInitialized)
            {
                _comInitialized = false;
                NativeMethods.CoUninitialize();
            }
        }

        private static void ReleaseComObject<T>(ref T? instance) where T : class
        {
            T? obj = Interlocked.Exchange(ref instance, null);
            if (obj is null)
            {
                return;
            }

            try
            {
                if (Marshal.IsComObject(obj))
                {
                    Marshal.FinalReleaseComObject(obj);
                }
            }
            catch
            {
                // Ensure releasing one COM interface never skips remaining interfaces.
            }
        }

        private static void ReleaseUnexpectedComObject(object obj)
        {
            try
            {
                if (Marshal.IsComObject(obj))
                {
                    Marshal.FinalReleaseComObject(obj);
                }
            }
            catch
            {
                // Best-effort cleanup of unexpected RCW instances.
            }
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out nint ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            nint pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            nint pFormat,
            nint audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, nint pFormat, out nint ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out nint ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(nint eventHandle);

        [PreserveSig]
        int GetService(
            ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out nint ppData,
            out uint pNumFramesToRead,
            out uint pdwFlags,
            out ulong pu64DevicePosition,
            out ulong pu64QPCPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    private static partial class NativeMethods
    {
        [DllImport("ole32.dll")]
        internal static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        internal static extern void CoUninitialize();
    }
}
