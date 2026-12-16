using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

/// <summary>
/// The DTS:X Ultra sound modes that PredatorSense calls TrueHarmony presets. The numbers are the ones the DTS
/// service itself uses.
/// </summary>
public enum AudioPreset
{
    Music = 0,
    Movie = 1,
    Voice = 2,
    Strategy = 3,
    Rpg = 4,
    Shooter = 5,
    CustomAudio = 6,
    Automatic = 10,
}

public static class AudioPresetExtensions
{
    /// <summary>The order PredatorSense and the DTS:X Ultra app list the modes in.</summary>
    public static IReadOnlyList<AudioPreset> All { get; } =
    [
        AudioPreset.Automatic,
        AudioPreset.Music,
        AudioPreset.Movie,
        AudioPreset.Voice,
        AudioPreset.Strategy,
        AudioPreset.Rpg,
        AudioPreset.Shooter,
        AudioPreset.CustomAudio,
    ];

    public static string ToDisplayName(this AudioPreset preset) => preset switch
    {
        AudioPreset.Music => "Music",
        AudioPreset.Movie => "Movie",
        AudioPreset.Voice => "Voice",
        AudioPreset.Strategy => "Strategy",
        AudioPreset.Rpg => "RPG",
        AudioPreset.Shooter => "Shooter",
        AudioPreset.CustomAudio => "Custom Audio",
        AudioPreset.Automatic => "Automatic",
        _ => preset.ToString(),
    };
}

/// <summary>Reads and switches the DTS:X Ultra sound mode (TrueHarmony).</summary>
public interface IAudioPresetController
{
    /// <summary>The sound mode DTS uses now. Fails when DTS isn't installed or its service isn't running.</summary>
    HardwareResult<AudioPreset> GetPreset();

    /// <summary>Switches the sound mode, then reads it back to make sure DTS took it.</summary>
    HardwareResult SetPreset(AudioPreset preset);

    /// <summary>
    /// Whether the current default sound output goes through DTS. Only the built-in speakers and the headphone
    /// jack do; HDMI, USB and Bluetooth outputs don't, so a preset changes nothing there.
    /// </summary>
    HardwareResult<bool> IsOnDefaultOutput();
}

/// <summary>Used where DTS isn't present (tests, other laptops).</summary>
public sealed class UnavailableAudioPresetController : IAudioPresetController
{
    public static readonly UnavailableAudioPresetController Instance = new();

    private const string Reason = "DTS:X Ultra audio isn't installed on this PC.";

    public HardwareResult<AudioPreset> GetPreset() => HardwareResult<AudioPreset>.Fail(HardwareStatus.Unavailable, Reason);

    public HardwareResult SetPreset(AudioPreset preset) => HardwareResult.Fail(HardwareStatus.Unavailable, Reason);

    public HardwareResult<bool> IsOnDefaultOutput() => HardwareResult<bool>.Fail(HardwareStatus.Unavailable, Reason);
}

/// <summary>One connection to the DTS service.</summary>
internal interface IDtsSession : IDisposable
{
    int GetMode();

    void SetMode(int mode);

    /// <summary>Returns an HRESULT; <paramref name="exists"/> is non-zero when DTS processes the default output.</summary>
    long GetApoExistsOnDefaultOutput(out byte exists);
}

/// <summary>
/// Switches DTS:X Ultra sound modes through Acer's DTS service (DtsApo4Service), using the small client DLL
/// Acer's driver package installs, the same one PredatorSense uses. Works without admin rights. Every request
/// opens its own connection, so a restarted service is picked up, and a service that stops answering only
/// fails the request instead of stalling the caller.
/// </summary>
public sealed class DtsAudioPresetController : IAudioPresetController
{
    /// <summary>What the service answers when it couldn't read its own mode.</summary>
    internal const int ModeReadFailed = 9;

    private const int ReadBackAttempts = 4;
    private const int ReadBackDelayMs = 100;
    private static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(4);

    private readonly Func<HardwareResult<IDtsSession>> _openSession;
    private readonly TimeSpan _callTimeout;
    private readonly Action<int> _sleep;
    private int _busy;

    public DtsAudioPresetController()
        : this(DtsClientLibrary.OpenSession, DefaultCallTimeout)
    {
    }

    internal DtsAudioPresetController(Func<HardwareResult<IDtsSession>> openSession, TimeSpan callTimeout, Action<int>? sleep = null)
    {
        _openSession = openSession ?? throw new ArgumentNullException(nameof(openSession));
        _callTimeout = callTimeout;
        _sleep = sleep ?? Thread.Sleep;
    }

    public HardwareResult<AudioPreset> GetPreset()
    {
        HardwareResult<int> raw = Run(session => session.GetMode());
        return raw.IsOk ? ToPreset(raw.Value) : HardwareResult<AudioPreset>.Fail(raw.Status, raw.Message);
    }

    public HardwareResult SetPreset(AudioPreset preset)
    {
        if (!Enum.IsDefined(preset))
        {
            return HardwareResult.Fail(HardwareStatus.InvalidArgument, $"{(int)preset} isn't a DTS sound mode.");
        }

        int wanted = (int)preset;
        HardwareResult<int> raw = Run(session =>
        {
            session.SetMode(wanted);
            int readBack = session.GetMode();
            for (int attempt = 1; attempt < ReadBackAttempts && readBack != wanted; attempt++)
            {
                _sleep(ReadBackDelayMs);
                readBack = session.GetMode();
            }

            return readBack;
        });

        if (!raw.IsOk)
        {
            return HardwareResult.Fail(raw.Status, raw.Message);
        }

        if (raw.Value == wanted)
        {
            return HardwareResult.Ok();
        }

        return raw.Value == ModeReadFailed
            ? HardwareResult.Fail(HardwareStatus.Unavailable, "DTS didn't report its sound mode after the change.")
            : HardwareResult.Fail(HardwareStatus.RejectedByFirmware, $"DTS stayed on {DescribeMode(raw.Value)} instead of {preset.ToDisplayName()}.");
    }

    public HardwareResult<bool> IsOnDefaultOutput()
    {
        HardwareResult<int> raw = Run(session =>
        {
            long hr = session.GetApoExistsOnDefaultOutput(out byte exists);
            return hr < 0 ? -1 : exists != 0 ? 1 : 0;
        });

        if (!raw.IsOk)
        {
            return HardwareResult<bool>.Fail(raw.Status, raw.Message);
        }

        return raw.Value < 0
            ? HardwareResult<bool>.Fail(HardwareStatus.Unavailable, "DTS couldn't tell which sound output is in use.")
            : HardwareResult<bool>.Ok(raw.Value == 1);
    }

    internal static HardwareResult<AudioPreset> ToPreset(int raw)
    {
        if (raw == ModeReadFailed)
        {
            return HardwareResult<AudioPreset>.Fail(HardwareStatus.Unavailable, "DTS couldn't read its sound mode.");
        }

        return Enum.IsDefined((AudioPreset)raw)
            ? HardwareResult<AudioPreset>.Ok((AudioPreset)raw)
            : HardwareResult<AudioPreset>.Fail(HardwareStatus.Unavailable, $"DTS reported a sound mode this version doesn't know ({raw}).");
    }

    private static string DescribeMode(int raw) =>
        Enum.IsDefined((AudioPreset)raw) ? ((AudioPreset)raw).ToDisplayName() : $"mode {raw}";

    private HardwareResult<int> Run(Func<IDtsSession, int> work)
    {
        // One request at a time. A request still running here is one the service never answered.
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return HardwareResult<int>.Fail(HardwareStatus.Unavailable, "The DTS audio service hasn't answered an earlier request yet.");
        }

        Task<HardwareResult<int>> request = Task.Run(() =>
        {
            try
            {
                HardwareResult<IDtsSession> opened = _openSession();
                if (!opened.IsOk || opened.Value is null)
                {
                    return HardwareResult<int>.Fail(opened.IsOk ? HardwareStatus.Unavailable : opened.Status, opened.Message);
                }

                using IDtsSession session = opened.Value;
                return HardwareResult<int>.Ok(work(session));
            }
            catch (Exception ex) when (ex is SEHException or ExternalException or InvalidOperationException or EntryPointNotFoundException)
            {
                return HardwareResult<int>.Fail(HardwareStatus.TransportError, $"The DTS audio service failed: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });

        try
        {
            return request.Wait(_callTimeout)
                ? request.Result
                : HardwareResult<int>.Fail(HardwareStatus.Unavailable, "The DTS audio service didn't answer.");
        }
        catch (AggregateException ex)
        {
            return HardwareResult<int>.Fail(HardwareStatus.TransportError, ex.InnerException?.Message ?? ex.Message);
        }
    }
}

/// <summary>
/// Loads Acer's DTS client DLL (DtsApoAppWin32DLL.dll) from the Windows driver store. PredatorHelper runs as
/// administrator, so the DLL is loaded only when its folder can be changed by administrators alone and the
/// file carries a valid Windows signature, and its own imports resolve only from its folder and System32.
/// </summary>
internal static unsafe class DtsClientLibrary
{
    internal const string LibraryName = "DtsApoAppWin32DLL.dll";
    internal const string DriverPackagePattern = "predatorservice.inf_amd64_*";

    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    private static readonly object Gate = new();
    private static Exports? _exports;
    private static string? _loadError;

    public static HardwareResult<IDtsSession> OpenSession()
    {
        Exports? exports = LoadExports(out string? error);
        if (exports is null)
        {
            return HardwareResult<IDtsSession>.Fail(HardwareStatus.Unavailable, error);
        }

        IntPtr self = exports.Create();
        if (self == IntPtr.Zero)
        {
            return HardwareResult<IDtsSession>.Fail(HardwareStatus.Unavailable, "DTS didn't create its client.");
        }

        if (exports.InitializeConnection(self) == 0)
        {
            exports.Destroy(self);
            return HardwareResult<IDtsSession>.Fail(HardwareStatus.Unavailable, "The DTS audio service (DtsApo4Service) isn't running.");
        }

        return HardwareResult<IDtsSession>.Ok(new Session(exports, self));
    }

    /// <summary>The newest copy in Acer's driver packages (old packages stay in the store after an update).</summary>
    internal static string? FindLibrary(string fileRepository)
    {
        if (!Directory.Exists(fileRepository))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateDirectories(fileRepository, DriverPackagePattern)
                .Select(dir => new FileInfo(Path.Combine(dir, LibraryName)))
                .Where(file => file.Exists)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Exports? LoadExports(out string? error)
    {
        lock (Gate)
        {
            if (_exports is not null || _loadError is not null)
            {
                error = _loadError;
                return _exports;
            }

            _exports = TryLoad(out _loadError);
            error = _loadError;
            return _exports;
        }
    }

    private static Exports? TryLoad(out string? error)
    {
        // Environment.SystemDirectory comes from Windows itself, not from an environment variable.
        string repository = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");
        string? path = FindLibrary(repository);
        if (path is null)
        {
            error = "DTS:X Ultra audio isn't installed on this PC.";
            return null;
        }

        InstallLocationAssessment folder = new InstallLocationSecurity().Assess(path);
        if (!folder.IsProtected)
        {
            error = $"The DTS client wasn't loaded: {folder.Describe()}";
            return null;
        }

        string? signatureProblem = AuthenticodeVerifier.Verify(path);
        if (signatureProblem is not null)
        {
            error = $"The DTS client wasn't loaded: {signatureProblem}";
            return null;
        }

        IntPtr module = NativeMethods.LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
        if (module == IntPtr.Zero)
        {
            error = $"The DTS client couldn't be loaded (error {Marshal.GetLastPInvokeError()}).";
            return null;
        }

        // The module stays loaded for the life of the process; the service's RPC runtime may keep threads in it.
        try
        {
            error = null;
            return new Exports(module);
        }
        catch (EntryPointNotFoundException ex)
        {
            error = $"This DTS version isn't supported: {ex.Message}";
            return null;
        }
    }

    private sealed class Exports
    {
        // x64 has one calling convention, so the C++ member functions take `this` as their first argument.
        public readonly delegate* unmanaged<IntPtr> Create;
        public readonly delegate* unmanaged<IntPtr, byte> InitializeConnection;
        public readonly delegate* unmanaged<IntPtr, int> GetOperatingMode;
        public readonly delegate* unmanaged<IntPtr, int, void> SetOperatingMode;
        public readonly delegate* unmanaged<IntPtr, byte*, long> GetApoExistsOnDefaultRenderEndpoint;
        public readonly delegate* unmanaged<IntPtr, void> TerminateConnection;
        public readonly delegate* unmanaged<IntPtr, void> Destroy;

        public Exports(IntPtr module)
        {
            Create = (delegate* unmanaged<IntPtr>)NativeLibrary.GetExport(module, "create_DtsApoInterface");
            InitializeConnection = (delegate* unmanaged<IntPtr, byte>)NativeLibrary.GetExport(
                module, "?InitializeConnection@DtsRpcInterface@DtsApoAppLib@@UEAA_NXZ");
            GetOperatingMode = (delegate* unmanaged<IntPtr, int>)NativeLibrary.GetExport(
                module, "?GetOperatingMode@DtsRpcInterface@DtsApoAppLib@@UEAA?AW4OperatingModeEnum@2@XZ");
            SetOperatingMode = (delegate* unmanaged<IntPtr, int, void>)NativeLibrary.GetExport(
                module, "?SetOperatingMode@DtsRpcInterface@DtsApoAppLib@@UEAAXW4OperatingModeEnum@2@@Z");
            GetApoExistsOnDefaultRenderEndpoint = (delegate* unmanaged<IntPtr, byte*, long>)NativeLibrary.GetExport(
                module, "?GetApoExistsOnDefaultRenderEndpoint@DtsRpcInterface@DtsApoAppLib@@UEAA_JPEAE@Z");
            TerminateConnection = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(
                module, "?TerminateConnection@DtsRpcInterface@DtsApoAppLib@@UEAAXXZ");
            Destroy = (delegate* unmanaged<IntPtr, void>)NativeLibrary.GetExport(
                module, "?Destroy@DtsRpcInterface@DtsApoAppLib@@UEAAXXZ");
        }
    }

    private sealed class Session : IDtsSession
    {
        private readonly Exports _exports;
        private IntPtr _self;

        public Session(Exports exports, IntPtr self)
        {
            _exports = exports;
            _self = self;
        }

        public int GetMode() => _exports.GetOperatingMode(Live());

        public void SetMode(int mode) => _exports.SetOperatingMode(Live(), mode);

        public long GetApoExistsOnDefaultOutput(out byte exists)
        {
            byte value = 0;
            long hr = _exports.GetApoExistsOnDefaultRenderEndpoint(Live(), &value);
            exists = value;
            return hr;
        }

        public void Dispose()
        {
            IntPtr self = _self;
            if (self == IntPtr.Zero)
            {
                return;
            }

            _self = IntPtr.Zero;
            _exports.TerminateConnection(self);
            _exports.Destroy(self);
        }

        private IntPtr Live() => _self != IntPtr.Zero ? _self : throw new ObjectDisposedException(nameof(Session));
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);
    }
}
