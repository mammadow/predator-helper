using System.Runtime.InteropServices;
using PredatorHelper.Core.Services.Rgb;

namespace PredatorHelper.Core.Hardware.System;

internal enum DxgiAcquireStatus
{
    FrameReady,
    Timeout,
    AccessLost,
    Error,
}

internal interface IDxgiDuplicationSession : IDisposable
{
    HardwareResult Open();
    DxgiAcquireStatus TryCaptureAndAnalyze(ScreenColorAnalyzer analyzer, out ScreenColumnColors colors);
}

public sealed class DxgiDesktopDuplicationSampler : IScreenAmbientSampler
{
    internal const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    internal const int DxgiErrorAccessLost = unchecked((int)0x887A0026);
    internal const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
    internal const int ErrorAccessDenied = unchecked((int)0x80070005);

    private static readonly TimeSpan ReopenCooldown = TimeSpan.FromMilliseconds(500);

    private readonly Func<IDxgiDuplicationSession> _sessionFactory;
    private readonly ScreenColorAnalyzer _analyzer;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    private IDxgiDuplicationSession? _session;
    private ScreenColumnColors _latestColors;
    private long? _lastFailedReopenTicks;
    private int _isActive;
    private int _disposed;

    public DxgiDesktopDuplicationSampler()
        : this(static () => new DirectXDesktopDuplicationSession(), new ScreenColorAnalyzer(), TimeProvider.System)
    {
    }

    internal DxgiDesktopDuplicationSampler(
        Func<IDxgiDuplicationSession> sessionFactory,
        ScreenColorAnalyzer? analyzer = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(sessionFactory);
        _sessionFactory = sessionFactory;
        _analyzer = analyzer ?? new ScreenColorAnalyzer();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsActive => Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _isActive) != 0;

    public HardwareResult Start()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return HardwareResult.Fail(HardwareStatus.Unavailable, "DxgiDesktopDuplicationSampler has been disposed.");
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return HardwareResult.Fail(HardwareStatus.Unavailable, "DxgiDesktopDuplicationSampler has been disposed.");
            }

            if (Volatile.Read(ref _isActive) != 0)
            {
                return HardwareResult.Ok();
            }

            IDxgiDuplicationSession candidate = _sessionFactory();
            HardwareResult openRes = candidate.Open();
            if (!openRes.IsOk)
            {
                candidate.Dispose();
                return openRes;
            }

            _session = candidate;
            _lastFailedReopenTicks = null;
            Volatile.Write(ref _isActive, 1);
            return HardwareResult.Ok();
        }
    }

    public void Stop()
    {
        IDxgiDuplicationSession? sessionToDispose;
        lock (_sync)
        {
            Volatile.Write(ref _isActive, 0);
            sessionToDispose = _session;
            _session = null;
            _latestColors = default;
            _lastFailedReopenTicks = null;
            _analyzer.Reset();
        }

        sessionToDispose?.Dispose();
    }

    public ScreenColumnColors GetLatestColors()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return default;
        }

        lock (_sync)
        {
            if (Volatile.Read(ref _isActive) == 0 || Volatile.Read(ref _disposed) != 0)
            {
                return default;
            }

            if (_session is null)
            {
                if (_lastFailedReopenTicks.HasValue &&
                    _timeProvider.GetElapsedTime(_lastFailedReopenTicks.Value) < ReopenCooldown)
                {
                    return _latestColors;
                }

                IDxgiDuplicationSession reopened = _sessionFactory();
                HardwareResult openRes = reopened.Open();
                if (!openRes.IsOk)
                {
                    reopened.Dispose();
                    _lastFailedReopenTicks = _timeProvider.GetTimestamp();
                    return _latestColors;
                }

                _session = reopened;
                _lastFailedReopenTicks = null;
            }

            DxgiAcquireStatus status = _session.TryCaptureAndAnalyze(_analyzer, out ScreenColumnColors colors);
            switch (status)
            {
                case DxgiAcquireStatus.FrameReady:
                    _latestColors = colors;
                    return _latestColors;

                case DxgiAcquireStatus.Timeout:
                    return _latestColors;

                case DxgiAcquireStatus.AccessLost:
                case DxgiAcquireStatus.Error:
                    _session.Dispose();
                    _session = null;
                    return _latestColors;

                default:
                    return _latestColors;
            }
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

    internal static (int AdapterIndex, int OutputIndex)? SelectAttachedOutput(
        IReadOnlyList<(int AdapterIndex, IReadOnlyList<(int OutputIndex, bool AttachedToDesktop)> Outputs)> adapters)
    {
        foreach ((int adapterIdx, IReadOnlyList<(int OutputIndex, bool AttachedToDesktop)> outputs) in adapters)
        {
            foreach ((int outputIdx, bool attached) in outputs)
            {
                if (attached)
                {
                    return (adapterIdx, outputIdx);
                }
            }
        }

        return null;
    }

    internal static HardwareStatus MapHresult(int hr) =>
        hr == ErrorAccessDenied
            ? HardwareStatus.AccessDenied
            : HardwareStatus.Unavailable;

    private sealed unsafe class DirectXDesktopDuplicationSession : IDxgiDuplicationSession
    {
        private const int D3dDriverTypeUnknown = 0;
        private const uint D3d11SdkVersion = 7;
        private const uint D3d11UsageStaging = 3;
        private const uint D3d11CpuAccessRead = 0x20000;
        private const int D3d11MapRead = 1;
        private const uint DxgiFormatB8G8R8A8Unorm = 87;
        private const uint DxgiFormatB8G8R8A8UnormSrgb = 91;

        private static readonly Guid IidIdxgiFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");
        private static readonly Guid IidIdxgiOutput1 = new("00CDDEA8-939B-4B83-A340-A685226666CC");
        private static readonly Guid IidId3d11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

        private nint _factory;
        private nint _adapter;
        private nint _output;
        private nint _output1;
        private nint _d3dDevice;
        private nint _d3dContext;
        private nint _duplication;
        private nint _stagingTexture;
        private uint _stagingWidth;
        private uint _stagingHeight;
        private uint _stagingFormat;

        public HardwareResult Open()
        {
            Dispose();

            Guid factoryIid = IidIdxgiFactory1;
            int hr = NativeMethods.CreateDXGIFactory1(ref factoryIid, out _factory);
            if (hr < 0 || _factory == 0)
            {
                Dispose();
                return HardwareResult.Fail(MapHresult(hr), $"CreateDXGIFactory1 failed: 0x{hr:X8}");
            }

            if (!TrySelectAttachedDesktopOutput(out _adapter, out _output))
            {
                Dispose();
                return HardwareResult.Fail(HardwareStatus.Unavailable, "No DXGI output attached to desktop was found.");
            }

            uint[] featureLevels = [0xB100, 0xB000, 0xA100, 0xA000];
            fixed (uint* pLevels = featureLevels)
            {
                hr = NativeMethods.D3D11CreateDevice(
                    _adapter,
                    D3dDriverTypeUnknown,
                    0,
                    0,
                    pLevels,
                    (uint)featureLevels.Length,
                    D3d11SdkVersion,
                    out _d3dDevice,
                    out _,
                    out _d3dContext);
            }

            if (hr < 0 || _d3dDevice == 0 || _d3dContext == 0)
            {
                Dispose();
                return HardwareResult.Fail(MapHresult(hr), $"D3D11CreateDevice failed: 0x{hr:X8}");
            }

            Guid output1Iid = IidIdxgiOutput1;
            hr = CallQueryInterface(_output, ref output1Iid, out _output1);
            if (hr < 0 || _output1 == 0)
            {
                Dispose();
                return HardwareResult.Fail(MapHresult(hr), $"IDXGIOutput.QueryInterface(IDXGIOutput1) failed: 0x{hr:X8}");
            }

            hr = CallDuplicateOutput(_output1, _d3dDevice, out _duplication);
            if (hr < 0 || _duplication == 0)
            {
                Dispose();
                return HardwareResult.Fail(MapHresult(hr), $"IDXGIOutput1.DuplicateOutput failed: 0x{hr:X8}");
            }

            return HardwareResult.Ok();
        }

        public DxgiAcquireStatus TryCaptureAndAnalyze(ScreenColorAnalyzer analyzer, out ScreenColumnColors colors)
        {
            colors = default;
            if (_duplication == 0 || _d3dDevice == 0 || _d3dContext == 0)
            {
                return DxgiAcquireStatus.Error;
            }

            nint desktopResource = 0;
            nint frameTexture = 0;
            bool frameAcquired = false;
            bool mapped = false;

            try
            {
                DxgiOutduplFrameInfo frameInfo;
                int hr = CallAcquireNextFrame(_duplication, 0, &frameInfo, &desktopResource);
                if (hr == DxgiErrorWaitTimeout)
                {
                    return DxgiAcquireStatus.Timeout;
                }

                if (hr == DxgiErrorAccessLost)
                {
                    return DxgiAcquireStatus.AccessLost;
                }

                if (hr < 0 || desktopResource == 0)
                {
                    return DxgiAcquireStatus.Error;
                }

                frameAcquired = true;

                Guid texIid = IidId3d11Texture2D;
                hr = CallQueryInterface(desktopResource, ref texIid, out frameTexture);
                if (hr < 0 || frameTexture == 0)
                {
                    return DxgiAcquireStatus.Error;
                }

                D3d11Texture2dDesc srcDesc;
                CallTextureGetDesc(frameTexture, &srcDesc);
                if (srcDesc.Width == 0 ||
                    srcDesc.Height == 0 ||
                    (srcDesc.Format != DxgiFormatB8G8R8A8Unorm && srcDesc.Format != DxgiFormatB8G8R8A8UnormSrgb))
                {
                    return DxgiAcquireStatus.Timeout;
                }

                if (!EnsureStagingTexture(srcDesc))
                {
                    return DxgiAcquireStatus.Error;
                }

                CallCopyResource(_d3dContext, _stagingTexture, frameTexture);

                D3d11MappedSubresource mapInfo;
                hr = CallMap(_d3dContext, _stagingTexture, 0, D3d11MapRead, 0, &mapInfo);
                if (hr < 0 || mapInfo.pData == 0)
                {
                    return DxgiAcquireStatus.Error;
                }

                mapped = true;

                long totalBytes = (long)mapInfo.RowPitch * srcDesc.Height;
                if (totalBytes <= 0 || totalBytes > int.MaxValue || mapInfo.RowPitch < srcDesc.Width * 4)
                {
                    return DxgiAcquireStatus.Error;
                }

                var span = new ReadOnlySpan<byte>((void*)mapInfo.pData, (int)totalBytes);
                colors = analyzer.AnalyzeBgra32(
                    span,
                    checked((int)srcDesc.Width),
                    checked((int)srcDesc.Height),
                    checked((int)mapInfo.RowPitch));
                return DxgiAcquireStatus.FrameReady;
            }
            catch
            {
                return DxgiAcquireStatus.Error;
            }
            finally
            {
                if (mapped && _d3dContext != 0 && _stagingTexture != 0)
                {
                    CallUnmap(_d3dContext, _stagingTexture, 0);
                }

                ReleaseComPtr(ref frameTexture);
                ReleaseComPtr(ref desktopResource);

                if (frameAcquired && _duplication != 0)
                {
                    _ = CallReleaseFrame(_duplication);
                }
            }
        }

        public void Dispose()
        {
            ReleaseComPtr(ref _stagingTexture);
            _stagingWidth = 0;
            _stagingHeight = 0;
            _stagingFormat = 0;
            ReleaseComPtr(ref _duplication);
            ReleaseComPtr(ref _output1);
            ReleaseComPtr(ref _d3dContext);
            ReleaseComPtr(ref _d3dDevice);
            ReleaseComPtr(ref _output);
            ReleaseComPtr(ref _adapter);
            ReleaseComPtr(ref _factory);
        }

        private bool TrySelectAttachedDesktopOutput(out nint selectedAdapter, out nint selectedOutput)
        {
            selectedAdapter = 0;
            selectedOutput = 0;

            for (uint adapterIndex = 0; ; adapterIndex++)
            {
                nint adapter = 0;
                int hr = CallEnumAdapters1(_factory, adapterIndex, &adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == 0)
                {
                    ReleaseComPtr(ref adapter);
                    break;
                }

                bool keepAdapter = false;
                try
                {
                    for (uint outputIndex = 0; ; outputIndex++)
                    {
                        nint output = 0;
                        int outHr = CallEnumOutputs(adapter, outputIndex, &output);
                        if (outHr == DxgiErrorNotFound || outHr < 0 || output == 0)
                        {
                            ReleaseComPtr(ref output);
                            break;
                        }

                        DxgiOutputDesc desc;
                        int descHr = CallOutputGetDesc(output, &desc);
                        if (descHr >= 0 && desc.AttachedToDesktop != 0)
                        {
                            selectedAdapter = adapter;
                            selectedOutput = output;
                            keepAdapter = true;
                            return true;
                        }

                        ReleaseComPtr(ref output);
                    }
                }
                finally
                {
                    if (!keepAdapter)
                    {
                        ReleaseComPtr(ref adapter);
                    }
                }
            }

            return false;
        }

        private bool EnsureStagingTexture(D3d11Texture2dDesc srcDesc)
        {
            if (_stagingTexture != 0 &&
                _stagingWidth == srcDesc.Width &&
                _stagingHeight == srcDesc.Height &&
                _stagingFormat == srcDesc.Format)
            {
                return true;
            }

            ReleaseComPtr(ref _stagingTexture);
            var stagingDesc = new D3d11Texture2dDesc
            {
                Width = srcDesc.Width,
                Height = srcDesc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = srcDesc.Format,
                SampleCount = 1,
                SampleQuality = 0,
                Usage = D3d11UsageStaging,
                BindFlags = 0,
                CpuAccessFlags = D3d11CpuAccessRead,
                MiscFlags = 0,
            };

            int hr = CallCreateTexture2D(_d3dDevice, &stagingDesc, 0, out _stagingTexture);
            if (hr < 0 || _stagingTexture == 0)
            {
                ReleaseComPtr(ref _stagingTexture);
                return false;
            }

            _stagingWidth = srcDesc.Width;
            _stagingHeight = srcDesc.Height;
            _stagingFormat = srcDesc.Format;
            return true;
        }

        private static nint* Vtbl(nint comPtr) => *(nint**)comPtr;

        private static int CallQueryInterface(nint comPtr, ref Guid iid, out nint ppvObject)
        {
            ppvObject = 0;
            fixed (Guid* pIid = &iid)
            fixed (nint* ppv = &ppvObject)
            {
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(comPtr)[0])(comPtr, pIid, ppv);
            }
        }

        private static void ReleaseComPtr(ref nint comPtr)
        {
            nint ptr = Interlocked.Exchange(ref comPtr, 0);
            if (ptr == 0)
            {
                return;
            }

            try
            {
                _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(ptr)[2])(ptr);
            }
            catch
            {
                // Ensure COM Release errors never skip remaining cleanup.
            }
        }

        private static int CallEnumAdapters1(nint factory, uint index, nint* ppAdapter) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(factory)[12])(factory, index, ppAdapter);

        private static int CallEnumOutputs(nint adapter, uint index, nint* ppOutput) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(adapter)[7])(adapter, index, ppOutput);

        private static int CallOutputGetDesc(nint output, DxgiOutputDesc* pDesc) =>
            ((delegate* unmanaged[Stdcall]<nint, DxgiOutputDesc*, int>)Vtbl(output)[7])(output, pDesc);

        private static int CallDuplicateOutput(nint output1, nint device, out nint ppDupl)
        {
            ppDupl = 0;
            fixed (nint* p = &ppDupl)
            {
                return ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(output1)[22])(output1, device, p);
            }
        }

        private static int CallAcquireNextFrame(nint dupl, uint timeoutMs, DxgiOutduplFrameInfo* pInfo, nint* ppRes) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, DxgiOutduplFrameInfo*, nint*, int>)Vtbl(dupl)[8])(dupl, timeoutMs, pInfo, ppRes);

        private static int CallReleaseFrame(nint dupl) =>
            ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(dupl)[14])(dupl);

        private static int CallCreateTexture2D(nint device, D3d11Texture2dDesc* pDesc, nint pInit, out nint ppTex)
        {
            ppTex = 0;
            fixed (nint* p = &ppTex)
            {
                return ((delegate* unmanaged[Stdcall]<nint, D3d11Texture2dDesc*, nint, nint*, int>)Vtbl(device)[5])(device, pDesc, pInit, p);
            }
        }

        private static void CallTextureGetDesc(nint texture, D3d11Texture2dDesc* pDesc) =>
            ((delegate* unmanaged[Stdcall]<nint, D3d11Texture2dDesc*, void>)Vtbl(texture)[10])(texture, pDesc);

        private static void CallCopyResource(nint context, nint dst, nint src) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Vtbl(context)[47])(context, dst, src);

        private static int CallMap(nint context, nint res, uint sub, int mapType, uint flags, D3d11MappedSubresource* pMapped) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, uint, D3d11MappedSubresource*, int>)Vtbl(context)[14])(
                context, res, sub, mapType, flags, pMapped);

        private static void CallUnmap(nint context, nint res, uint sub) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Vtbl(context)[15])(context, res, sub);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DxgiOutputDesc
    {
        public fixed char DeviceName[32];
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DxgiOutduplFrameInfo
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public int PointerX;
        public int PointerY;
        public int PointerVisible;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3d11Texture2dDesc
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CpuAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3d11MappedSubresource
    {
        public nint pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private static partial class NativeMethods
    {
        [DllImport("dxgi.dll")]
        internal static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

        [DllImport("d3d11.dll")]
        internal static extern unsafe int D3D11CreateDevice(
            nint pAdapter,
            int driverType,
            nint software,
            uint flags,
            uint* pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out nint ppDevice,
            out uint pFeatureLevel,
            out nint ppImmediateContext);
    }
}
