using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>Frames per second of running games, for the in-game overlay.</summary>
public interface IFrameRateSource : IDisposable
{
    bool IsRunning { get; }

    /// <summary>Starts counting frames. Safe to call when already running.</summary>
    HardwareResult Start();

    /// <summary>Stops counting, so nothing runs while the overlay is hidden.</summary>
    void Stop();

    /// <summary>
    /// Frames per second the process showed over the last second it presented anything, or null when it presented
    /// nothing recently (or draws in a way that isn't counted, such as Vulkan or OpenGL).
    /// </summary>
    double? GetFramesPerSecond(int processId);
}

/// <summary>Used where frames can't be counted (tests, simulation).</summary>
public sealed class NoFrameRateSource : IFrameRateSource
{
    public bool IsRunning => false;

    public HardwareResult Start() => HardwareResult.Fail(HardwareStatus.Unavailable, "Frame counting isn't available.");

    public void Stop()
    {
    }

    public double? GetFramesPerSecond(int processId) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Turns Present calls into frames per second. A game can present more than one swap chain (a second one for its
/// own overlay, say), so each swap chain is counted on its own and the busiest one is the game's frame rate.
/// Timestamps are in <c>ticksPerSecond</c> units and only compared with each other.
/// </summary>
public sealed class PresentCounter
{
    private readonly object _gate = new();
    private readonly Dictionary<(int ProcessId, ulong SwapChain), Queue<long>> _presents = [];
    private readonly long _window;
    private readonly long _staleAfter;

    public PresentCounter(long ticksPerSecond)
    {
        if (ticksPerSecond <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
        }

        TicksPerSecond = ticksPerSecond;
        _window = ticksPerSecond;
        _staleAfter = ticksPerSecond * 5 / 2;
    }

    public long TicksPerSecond { get; }

    public void Record(int processId, ulong swapChain, long timestamp)
    {
        lock (_gate)
        {
            if (!_presents.TryGetValue((processId, swapChain), out Queue<long>? times))
            {
                times = new Queue<long>();
                _presents[(processId, swapChain)] = times;
            }

            times.Enqueue(timestamp);
            while (times.Count > 0 && times.Peek() < timestamp - _window)
            {
                times.Dequeue();
            }
        }
    }

    /// <param name="now">The current time on the same clock as the recorded timestamps.</param>
    public double? GetRate(int processId, long now) =>
        GetRates(now).TryGetValue(processId, out double rate) ? rate : null;

    /// <summary>The frame rate of every process that presented recently.</summary>
    public IReadOnlyDictionary<int, double> GetRates(long now)
    {
        lock (_gate)
        {
            var best = new Dictionary<int, double>();
            List<(int, ulong)>? stale = null;
            foreach (((int pid, ulong swapChain), Queue<long> times) in _presents)
            {
                long last = times.Count > 0 ? times.Last() : long.MinValue;
                if (times.Count == 0 || last < now - _staleAfter)
                {
                    (stale ??= []).Add((pid, swapChain));
                    continue;
                }

                if (times.Count < 2)
                {
                    continue;
                }

                long first = times.Peek();
                if (last <= first)
                {
                    continue;
                }

                double rate = (times.Count - 1) * (double)TicksPerSecond / (last - first);
                best[pid] = best.TryGetValue(pid, out double other) ? Math.Max(other, rate) : rate;
            }

            if (stale is not null)
            {
                foreach ((int, ulong) key in stale)
                {
                    _presents.Remove(key);
                }
            }

            return best;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _presents.Clear();
        }
    }
}

/// <summary>
/// Counts Present calls with an ETW real-time session, the way PredatorSense's overlay and PresentMon do. It listens
/// to Microsoft-Windows-DXGI (Direct3D 10, 11 and 12) and Microsoft-Windows-D3D9; Vulkan and OpenGL games present
/// through neither, so they show no frame rate. The session runs only while the overlay shows the frame rate, has a
/// fixed name, and a session left behind by a crash is stopped before a new one starts. Needs administrator rights,
/// which PredatorHelper has.
/// </summary>
public sealed unsafe class EtwFrameRateMonitor : IFrameRateSource
{
    public const string SessionName = "PredatorHelper Frame Rate";

    internal static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    internal static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    internal const ushort DxgiPresentStart = 42;
    internal const ushort DxgiPresentMultiplaneOverlayStart = 55;
    internal const ushort D3D9PresentStart = 1;

    private const int PropertiesSize = 120;
    private const int NameBytes = 1024;
    private const int LogFileSize = 448;
    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceUseMsFlushTimer = 0x00000010;

    /// <summary>
    /// How often ETW hands buffered events to the counter. With the 1 s minimum of the seconds-based
    /// timer the first frames took about 2 s to show up on the PHN16-71; a quarter second keeps the
    /// overlay's first number close to when it opens.
    /// </summary>
    internal const uint FlushIntervalMs = 250;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ushort EventHeaderFlag32BitHeader = 0x0020;
    private const uint ErrorAlreadyExists = 183;
    private const uint ErrorAccessDenied = 5;
    private const ulong InvalidTraceHandle = ulong.MaxValue;

    private readonly object _gate = new();
    private readonly PresentCounter _counter = new(TimeSpan.TicksPerSecond);
    private ulong _session;
    private ulong _trace;
    private IntPtr _properties;
    private IntPtr _logFile;
    private IntPtr _loggerName;
    private GCHandle _self;
    private Thread? _thread;
    private bool _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _thread is not null;
            }
        }
    }

    public HardwareResult Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
            {
                return HardwareResult.Ok();
            }

            if (!Environment.Is64BitProcess)
            {
                // The event layouts below are the 64-bit ones.
                return HardwareResult.Fail(HardwareStatus.Unavailable, "Frame counting needs the 64-bit app.");
            }

            // A session survives the process that started it, so one left by a crash is stopped first.
            StopSessionByName();
            _properties = NewProperties();
            ulong session;
            uint error = NativeMethods.StartTraceW(out session, SessionName, _properties);
            if (error == ErrorAlreadyExists)
            {
                StopSessionByName();
                error = NativeMethods.StartTraceW(out session, SessionName, _properties);
            }

            if (error != 0)
            {
                FreeBuffers();
                return HardwareResult.Fail(
                    error == ErrorAccessDenied ? HardwareStatus.AccessDenied : HardwareStatus.Unavailable,
                    $"Windows didn't start frame counting (error {error}).");
            }

            _session = session;
            foreach (Guid provider in new[] { DxgiProvider, D3D9Provider })
            {
                Guid id = provider;
                _ = NativeMethods.EnableTraceEx2(_session, &id, EventControlCodeEnableProvider, TraceLevelInformation, ulong.MaxValue, 0, 0, IntPtr.Zero);
            }

            _self = GCHandle.Alloc(this);
            _loggerName = Marshal.StringToHGlobalUni(SessionName);
            _logFile = Marshal.AllocHGlobal(LogFileSize);
            new Span<byte>((void*)_logFile, LogFileSize).Clear();
            byte* log = (byte*)_logFile;
            *(IntPtr*)(log + 8) = _loggerName;                                       // LoggerName
            *(uint*)(log + 28) = ProcessTraceModeRealTime | ProcessTraceModeEventRecord; // ProcessTraceMode
            *(IntPtr*)(log + 424) = (IntPtr)(delegate* unmanaged<byte*, void>)&OnEvent; // EventRecordCallback
            *(IntPtr*)(log + 440) = GCHandle.ToIntPtr(_self);                         // Context

            _trace = NativeMethods.OpenTraceW(_logFile);
            if (_trace == InvalidTraceHandle)
            {
                int openError = Marshal.GetLastPInvokeError();
                StopLocked();
                return HardwareResult.Fail(HardwareStatus.Unavailable, $"Windows didn't open the frame counting session (error {openError}).");
            }

            ulong trace = _trace;
            _thread = new Thread(() =>
            {
                ulong handle = trace;
                _ = NativeMethods.ProcessTrace(&handle, 1, IntPtr.Zero, IntPtr.Zero);
            })
            {
                IsBackground = true,
                Name = "PredatorHelper frame counter",
            };
            _thread.Start();
            return HardwareResult.Ok();
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    public double? GetFramesPerSecond(int processId) =>
        _counter.GetRate(processId, DateTime.UtcNow.ToFileTimeUtc());

    /// <summary>Every process that presented frames recently, for diagnostics.</summary>
    public IReadOnlyDictionary<int, double> GetAllFramesPerSecond() =>
        _counter.GetRates(DateTime.UtcNow.ToFileTimeUtc());

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            StopLocked();
            _disposed = true;
        }
    }

    private void StopLocked()
    {
        if (_session != 0)
        {
            _ = NativeMethods.ControlTraceW(_session, null, _properties, EventTraceControlStop);
            _session = 0;
        }

        if (_trace != 0 && _trace != InvalidTraceHandle)
        {
            _ = NativeMethods.CloseTrace(_trace);
        }

        _trace = 0;
        bool exited = _thread?.Join(TimeSpan.FromSeconds(3)) ?? true;
        _thread = null;
        if (exited)
        {
            FreeBuffers();
        }
        else
        {
            // ProcessTrace hasn't returned, so a callback may still read these; leak them rather than free them under it.
            _self = default;
            _properties = _logFile = _loggerName = IntPtr.Zero;
        }

        _counter.Clear();
    }

    private void FreeBuffers()
    {
        if (_self.IsAllocated)
        {
            _self.Free();
        }

        foreach (IntPtr buffer in new[] { _properties, _logFile, _loggerName })
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        _properties = _logFile = _loggerName = IntPtr.Zero;
    }

    /// <summary>A zeroed EVENT_TRACE_PROPERTIES for this session; the caller frees it with <see cref="Marshal.FreeHGlobal"/>.</summary>
    internal static IntPtr NewProperties()
    {
        int size = PropertiesSize + NameBytes;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        new Span<byte>((void*)buffer, size).Clear();
        byte* p = (byte*)buffer;
        *(uint*)(p + 0) = (uint)size;                 // Wnode.BufferSize
        *(uint*)(p + 40) = 1;                         // Wnode.ClientContext: QueryPerformanceCounter
        *(uint*)(p + 44) = WnodeFlagTracedGuid;       // Wnode.Flags
        *(uint*)(p + 48) = 64;                        // BufferSize (KB)
        *(uint*)(p + 52) = 4;                         // MinimumBuffers
        *(uint*)(p + 56) = 16;                        // MaximumBuffers
        *(uint*)(p + 64) = EventTraceRealTimeMode | EventTraceUseMsFlushTimer; // LogFileMode
        *(uint*)(p + 68) = FlushIntervalMs;           // FlushTimer (milliseconds, see LogFileMode)
        *(uint*)(p + 116) = PropertiesSize;           // LoggerNameOffset
        return buffer;
    }

    private static void StopSessionByName()
    {
        IntPtr properties = NewProperties();
        try
        {
            _ = NativeMethods.ControlTraceW(0, SessionName, properties, EventTraceControlStop);
        }
        finally
        {
            Marshal.FreeHGlobal(properties);
        }
    }

    /// <summary>EVENT_RECORD callback. Runs on the ProcessTrace thread and must never throw.</summary>
    [UnmanagedCallersOnly]
    private static void OnEvent(byte* record)
    {
        try
        {
            IntPtr context = *(IntPtr*)(record + 104);   // UserContext
            if (context == IntPtr.Zero || GCHandle.FromIntPtr(context).Target is not EtwFrameRateMonitor monitor)
            {
                return;
            }

            if (ReadPresent(record) is { } present)
            {
                monitor._counter.Record(present.ProcessId, present.SwapChain, present.Timestamp);
            }
        }
        catch
        {
            // Never let an exception cross back into ETW's native code.
        }
    }

    /// <summary>The process, swap chain and time of a Present event, or null for any other event.</summary>
    internal static (int ProcessId, ulong SwapChain, long Timestamp)? ReadPresent(byte* record)
    {
        Guid provider = *(Guid*)(record + 24);
        ushort id = *(ushort*)(record + 40);
        bool isPresent = (provider == DxgiProvider && id is DxgiPresentStart or DxgiPresentMultiplaneOverlayStart) ||
            (provider == D3D9Provider && id == D3D9PresentStart);
        if (!isPresent)
        {
            return null;
        }

        int processId = *(int*)(record + 12);
        long timestamp = *(long*)(record + 16);
        ushort flags = *(ushort*)(record + 4);
        ushort userDataLength = *(ushort*)(record + 86);
        byte* userData = *(byte**)(record + 96);

        // The first field of both events is the swap chain's address, 4 bytes long in a 32-bit game.
        int pointerSize = (flags & EventHeaderFlag32BitHeader) != 0 ? 4 : 8;
        ulong swapChain = userData == null || userDataLength < pointerSize
            ? 0
            : pointerSize == 4 ? *(uint*)userData : *(ulong*)userData;
        return (processId, swapChain, timestamp);
    }

    private static class NativeMethods
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint StartTraceW(out ulong traceHandle, string instanceName, IntPtr properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint ControlTraceW(ulong traceHandle, string? instanceName, IntPtr properties, uint controlCode);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        public static extern uint EnableTraceEx2(
            ulong traceHandle,
            Guid* providerId,
            uint controlCode,
            byte level,
            ulong matchAnyKeyword,
            ulong matchAllKeyword,
            uint timeout,
            IntPtr enableParameters);

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        public static extern ulong OpenTraceW(IntPtr logfile);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        public static extern uint ProcessTrace(ulong* handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        public static extern uint CloseTrace(ulong traceHandle);
    }
}
