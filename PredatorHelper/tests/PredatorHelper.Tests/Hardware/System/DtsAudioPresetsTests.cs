using System.Runtime.InteropServices;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.Hardware.System;

public sealed class DtsAudioPresetsTests
{
    private sealed class FakeSession : IDtsSession
    {
        private readonly Queue<int> _reads;

        public FakeSession(params int[] reads) => _reads = new Queue<int>(reads);

        public List<int> Sets { get; } = [];
        public bool Disposed { get; private set; }
        public ManualResetEventSlim? BlockReads { get; init; }
        public Exception? ThrowOnRead { get; init; }
        public long ExistsHr { get; init; }
        public byte Exists { get; init; } = 1;

        public int GetMode()
        {
            BlockReads?.Wait();
            if (ThrowOnRead is not null)
            {
                throw ThrowOnRead;
            }

            return _reads.Count > 1 ? _reads.Dequeue() : _reads.Peek();
        }

        public void SetMode(int mode) => Sets.Add(mode);

        public long GetApoExistsOnDefaultOutput(out byte exists)
        {
            exists = Exists;
            return ExistsHr;
        }

        public void Dispose() => Disposed = true;
    }

    private static DtsAudioPresetController Controller(FakeSession session, TimeSpan? timeout = null) =>
        new(() => HardwareResult<IDtsSession>.Ok(session), timeout ?? TimeSpan.FromSeconds(5), _ => { });

    [Theory]
    [InlineData(0, AudioPreset.Music)]
    [InlineData(5, AudioPreset.Shooter)]
    [InlineData(6, AudioPreset.CustomAudio)]
    [InlineData(10, AudioPreset.Automatic)]
    public void GetPreset_MapsTheServiceNumbers(int raw, AudioPreset expected)
    {
        var session = new FakeSession(raw);

        HardwareResult<AudioPreset> result = Controller(session).GetPreset();

        Assert.True(result.IsOk);
        Assert.Equal(expected, result.Value);
        Assert.True(session.Disposed);
    }

    [Theory]
    [InlineData(DtsAudioPresetController.ModeReadFailed)]
    [InlineData(42)]
    public void GetPreset_ReadFailureOrUnknownNumber_IsUnavailable(int raw)
    {
        HardwareResult<AudioPreset> result = Controller(new FakeSession(raw)).GetPreset();

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
    }

    [Fact]
    public void SetPreset_WritesThenReadsBackUntilTheServiceAgrees()
    {
        var session = new FakeSession(6, 6, 5);

        HardwareResult result = Controller(session).SetPreset(AudioPreset.Shooter);

        Assert.True(result.IsOk);
        Assert.Equal([5], session.Sets);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void SetPreset_ServiceKeepsAnotherMode_IsRejected()
    {
        HardwareResult result = Controller(new FakeSession(1)).SetPreset(AudioPreset.Music);

        Assert.Equal(HardwareStatus.RejectedByFirmware, result.Status);
        Assert.Contains("Movie", result.Message);
    }

    [Fact]
    public void SetPreset_UnknownPreset_IsRefusedWithoutTalkingToDts()
    {
        bool opened = false;
        var controller = new DtsAudioPresetController(
            () =>
            {
                opened = true;
                return HardwareResult<IDtsSession>.Ok(new FakeSession(0));
            },
            TimeSpan.FromSeconds(5));

        HardwareResult result = controller.SetPreset((AudioPreset)7);

        Assert.Equal(HardwareStatus.InvalidArgument, result.Status);
        Assert.False(opened);
    }

    [Fact]
    public void ConnectionFailure_IsPassedOn()
    {
        var controller = new DtsAudioPresetController(
            () => HardwareResult<IDtsSession>.Fail(HardwareStatus.Unavailable, "The DTS audio service (DtsApo4Service) isn't running."),
            TimeSpan.FromSeconds(5));

        HardwareResult<AudioPreset> result = controller.GetPreset();

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
        Assert.Contains("DtsApo4Service", result.Message);
    }

    [Fact]
    public void NativeCrash_IsATransportError()
    {
        var session = new FakeSession(0) { ThrowOnRead = new SEHException("boom") };

        HardwareResult<AudioPreset> result = Controller(session).GetPreset();

        Assert.Equal(HardwareStatus.TransportError, result.Status);
        Assert.True(session.Disposed);
    }

    [Fact]
    public void ServiceThatStopsAnswering_FailsTheRequest_AndLaterRequestsUntilItAnswers()
    {
        using var gate = new ManualResetEventSlim(false);
        var hung = new FakeSession(3) { BlockReads = gate };
        var sessions = new Queue<FakeSession>([hung, new FakeSession(4)]);
        var controller = new DtsAudioPresetController(
            () => HardwareResult<IDtsSession>.Ok(sessions.Dequeue()),
            TimeSpan.FromMilliseconds(100));

        HardwareResult<AudioPreset> first = controller.GetPreset();
        Assert.Equal(HardwareStatus.Unavailable, first.Status);
        Assert.Contains("didn't answer", first.Message);

        HardwareResult<AudioPreset> whileHung = controller.GetPreset();
        Assert.Contains("hasn't answered an earlier request", whileHung.Message);

        gate.Set();
        SpinWait.SpinUntil(() => hung.Disposed, TimeSpan.FromSeconds(5));
        HardwareResult<AudioPreset> afterwards = default;
        Assert.True(SpinWait.SpinUntil(
            () => (afterwards = controller.GetPreset()).IsOk,
            TimeSpan.FromSeconds(5)));
        Assert.Equal(AudioPreset.Rpg, afterwards.Value);
    }

    [Theory]
    [InlineData(0L, (byte)1, true)]
    [InlineData(0L, (byte)0, false)]
    public void IsOnDefaultOutput_ReportsWhatDtsSays(long hr, byte exists, bool expected)
    {
        HardwareResult<bool> result = Controller(new FakeSession(0) { ExistsHr = hr, Exists = exists }).IsOnDefaultOutput();

        Assert.True(result.IsOk);
        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public void IsOnDefaultOutput_ErrorHresult_IsUnavailable()
    {
        HardwareResult<bool> result = Controller(new FakeSession(0) { ExistsHr = unchecked((int)0x80070005) }).IsOnDefaultOutput();

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
    }

    [Fact]
    public void Unavailable_ControllerFailsEverything()
    {
        IAudioPresetController none = UnavailableAudioPresetController.Instance;

        Assert.Equal(HardwareStatus.Unavailable, none.GetPreset().Status);
        Assert.Equal(HardwareStatus.Unavailable, none.SetPreset(AudioPreset.Music).Status);
        Assert.Equal(HardwareStatus.Unavailable, none.IsOnDefaultOutput().Status);
    }

    [Fact]
    public void DisplayNames_MatchPredatorSense_AndEveryPresetIsListedOnce()
    {
        Assert.Equal("RPG", AudioPreset.Rpg.ToDisplayName());
        Assert.Equal("Custom Audio", AudioPreset.CustomAudio.ToDisplayName());
        Assert.Equal(Enum.GetValues<AudioPreset>().OrderBy(p => p), AudioPresetExtensions.All.OrderBy(p => p));
    }

    [Fact]
    public void FindLibrary_PicksTheNewestAcerPackage_AndIgnoresOthers()
    {
        string repo = Path.Combine(Path.GetTempPath(), "PredatorHelperTests", "dts-" + Guid.NewGuid().ToString("N"));
        try
        {
            string older = WriteLibrary(repo, "predatorservice.inf_amd64_0001", DateTime.UtcNow.AddDays(-30));
            string newer = WriteLibrary(repo, "predatorservice.inf_amd64_0002", DateTime.UtcNow.AddDays(-1));
            WriteLibrary(repo, "someotherdriver.inf_amd64_0003", DateTime.UtcNow);
            Directory.CreateDirectory(Path.Combine(repo, "predatorservice.inf_amd64_0004"));

            Assert.Equal(newer, DtsClientLibrary.FindLibrary(repo));
            Assert.NotEqual(older, DtsClientLibrary.FindLibrary(repo));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [Fact]
    public void FindLibrary_NoDriverStore_ReturnsNull()
    {
        Assert.Null(DtsClientLibrary.FindLibrary(Path.Combine(Path.GetTempPath(), "PredatorHelperTests", "missing-" + Guid.NewGuid().ToString("N"))));
    }

    private static string WriteLibrary(string repo, string package, DateTime writeTimeUtc)
    {
        string dir = Path.Combine(repo, package);
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, DtsClientLibrary.LibraryName);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        File.SetLastWriteTimeUtc(path, writeTimeUtc);
        return path;
    }
}

public sealed class AuthenticodeVerifierTests
{
    [Fact]
    public void WindowsFileSignedThroughACatalog_IsTrusted()
    {
        // kernel32.dll carries no signature of its own; a Windows catalog vouches for it.
        Assert.Null(AuthenticodeVerifier.Verify(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
    }

    [Fact]
    public void FileWithItsOwnSignature_IsTrusted()
    {
        Assert.Null(AuthenticodeVerifier.Verify(typeof(object).Assembly.Location));
    }

    [Fact]
    public void UnsignedFile_IsNotTrusted()
    {
        string path = Path.Combine(Path.GetTempPath(), "PredatorHelperTests", $"unsigned-{Guid.NewGuid():N}.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllBytes(path, [0x4D, 0x5A, 0x90, 0x00]);
            Assert.NotNull(AuthenticodeVerifier.Verify(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingFile_IsNotTrusted()
    {
        Assert.NotNull(AuthenticodeVerifier.Verify(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll")));
    }
}
