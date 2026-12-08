using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using PredatorHelper.App.Services;

namespace PredatorHelper.Tests.App;

public sealed class UpdateInstallerTests : IDisposable
{
    private const string BaseUrl = "https://github.com/mammadow/predator-helper/releases/download/v2.1.0/";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ph-update-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _install;
    private readonly string _staging;

    public UpdateInstallerTests()
    {
        _install = Path.Combine(_root, "app");
        _staging = Path.Combine(_root, "staging");
        Directory.CreateDirectory(_install);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---------- package selection and checksums ----------

    [Theory]
    [InlineData(InstallFlavor.FrameworkDependent, "PredatorHelper-2.1.0-win-x64.zip")]
    [InlineData(InstallFlavor.SelfContained, "PredatorHelper-2.1.0-win-x64-self-contained.zip")]
    public void SelectPackage_PicksTheZipForThisKindOfInstall(InstallFlavor flavor, string expected)
    {
        UpdateCheckResult result = Result(
            "PredatorHelper-2.1.0-win-x64.zip",
            "PredatorHelper-2.1.0-win-x64-self-contained.zip",
            "PredatorHelper.Probe-2.1.0-win-x64.zip",
            "SHA256SUMS.txt");

        UpdatePackage? package = UpdateInstaller.SelectPackage(result, flavor);

        Assert.NotNull(package);
        Assert.Equal(expected, package.Archive.Name);
        Assert.Equal("SHA256SUMS.txt", package.Checksums.Name);
        Assert.Equal("2.1.0", package.Version);
    }

    [Fact]
    public void SelectPackage_WithoutChecksumsOrZip_ReturnsNull()
    {
        Assert.Null(UpdateInstaller.SelectPackage(Result("PredatorHelper-2.1.0-win-x64.zip"), InstallFlavor.FrameworkDependent));
        Assert.Null(UpdateInstaller.SelectPackage(Result("SHA256SUMS.txt"), InstallFlavor.FrameworkDependent));
    }

    [Fact]
    public void FindHash_ReadsSha256sumOutput()
    {
        string a = new('a', 64);
        string b = new('B', 64);
        string text = $"{a}  PredatorHelper-2.1.0-win-x64.zip\r\n{b} *predator_i2ec-2.1.0-linux-x64.tar.gz\nnot a line\n";

        Assert.Equal(a, UpdateInstaller.FindHash(text, "PredatorHelper-2.1.0-win-x64.zip"));
        Assert.Equal(b, UpdateInstaller.FindHash(text, "predator_i2ec-2.1.0-linux-x64.tar.gz"));
        Assert.Null(UpdateInstaller.FindHash(text, "missing.zip"));
        Assert.Null(UpdateInstaller.FindHash($"{new string('z', 64)}  x.zip", "x.zip"));
    }

    [Theory]
    [InlineData("2.0.0-dev", true)]
    [InlineData("2.0.0-dev.5", true)]
    [InlineData("2.0.0", false)]
    [InlineData("2.0.0-beta.1", false)]
    public void IsDevelopmentBuild_OnlyForDevSuffix(string version, bool expected)
    {
        Assert.Equal(expected, UpdateInstaller.IsDevelopmentBuild(version));
    }

    // ---------- download and verification ----------

    [Fact]
    public async Task PrepareAsync_VerifiesAndUnpacks()
    {
        byte[] zip = BuildZip(("PredatorHelper.exe", "new exe"), ("PredatorHelper.dll", "new dll"), ("runtimes/win/x.dll", "nested"));
        var handler = new ReleaseServer(zip);
        using var installer = new UpdateInstaller(_install, _staging, handler);
        var progress = new List<double>();

        string prepared = await installer.PrepareAsync(handler.Package, new SyncProgress(progress.Add));

        Assert.Equal("new exe", File.ReadAllText(Path.Combine(prepared, "PredatorHelper.exe")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(prepared, "runtimes", "win", "x.dll")));
        Assert.False(File.Exists(Path.Combine(_staging, handler.Package.Archive.Name)), "the downloaded zip is removed after unpacking");
        Assert.NotEmpty(progress);
        Assert.Equal(1.0, progress[^1]);
    }

    [Fact]
    public async Task PrepareAsync_ChecksumMismatch_InstallsNothing()
    {
        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new")), checksumOverride: new string('0', 64));
        using var installer = new UpdateInstaller(_install, _staging, handler);

        UpdateException ex = await Assert.ThrowsAsync<UpdateException>(() => installer.PrepareAsync(handler.Package));

        Assert.Contains("checksum", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_staging, "2.1.0")));
    }

    [Fact]
    public async Task PrepareAsync_NoChecksumForTheZip_InstallsNothing()
    {
        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new")), checksumFileName: "something-else.zip");
        using var installer = new UpdateInstaller(_install, _staging, handler);

        UpdateException ex = await Assert.ThrowsAsync<UpdateException>(() => installer.PrepareAsync(handler.Package));
        Assert.Contains("no checksum", ex.Message);
    }

    [Fact]
    public async Task PrepareAsync_ZipWithoutTheApp_IsRejected()
    {
        var handler = new ReleaseServer(BuildZip(("README.txt", "hi")));
        using var installer = new UpdateInstaller(_install, _staging, handler);

        UpdateException ex = await Assert.ThrowsAsync<UpdateException>(() => installer.PrepareAsync(handler.Package));
        Assert.Contains("PredatorHelper.exe", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_staging, "2.1.0")));
    }

    [Fact]
    public async Task PrepareAsync_ZipEntryOutsideTheFolder_IsRejected()
    {
        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new"), ("../../evil.txt", "x")));
        using var installer = new UpdateInstaller(_install, _staging, handler);

        await Assert.ThrowsAsync<UpdateException>(() => installer.PrepareAsync(handler.Package));
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
    }

    [Fact]
    public async Task PrepareAsync_HttpError_IsReported()
    {
        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new"))) { ArchiveStatus = HttpStatusCode.NotFound };
        using var installer = new UpdateInstaller(_install, _staging, handler);

        UpdateException ex = await Assert.ThrowsAsync<UpdateException>(() => installer.PrepareAsync(handler.Package));
        Assert.Contains("Downloading the update failed", ex.Message);
    }

    [Fact]
    public async Task PrepareAsync_Cancelled_Throws()
    {
        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new")));
        using var installer = new UpdateInstaller(_install, _staging, handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => installer.PrepareAsync(handler.Package, cancellationToken: cts.Token));
    }

    // ---------- swapping files ----------

    [Fact]
    public void Apply_ReplacesFilesAndKeepsBackupsUntilCleanup()
    {
        File.WriteAllText(Path.Combine(_install, "PredatorHelper.exe"), "old exe");
        File.WriteAllText(Path.Combine(_install, "PredatorHelper.dll"), "old dll");
        File.WriteAllText(Path.Combine(_install, "notes.txt"), "user file");
        string prepared = Prepared(("PredatorHelper.exe", "new exe"), ("PredatorHelper.dll", "new dll"), ("runtimes/win/x.dll", "nested"));
        using var installer = new UpdateInstaller(_install, _staging);

        installer.Apply(prepared);

        Assert.Equal("new exe", File.ReadAllText(Path.Combine(_install, "PredatorHelper.exe")));
        Assert.Equal("new dll", File.ReadAllText(Path.Combine(_install, "PredatorHelper.dll")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(_install, "runtimes", "win", "x.dll")));
        Assert.Equal("user file", File.ReadAllText(Path.Combine(_install, "notes.txt")));
        Assert.Equal("old exe", File.ReadAllText(Path.Combine(_install, "PredatorHelper.exe" + UpdateInstaller.BackupSuffix)));
        Assert.False(Directory.Exists(prepared));

        UpdateInstaller.CleanUpAfterUpdate(_install, _staging);

        Assert.Empty(Directory.GetFiles(_install, "*" + UpdateInstaller.BackupSuffix, SearchOption.AllDirectories));
        Assert.Equal("new exe", File.ReadAllText(Path.Combine(_install, "PredatorHelper.exe")));
        Assert.Equal("user file", File.ReadAllText(Path.Combine(_install, "notes.txt")));
    }

    [Fact]
    public void Apply_FailureHalfway_PutsEverythingBack()
    {
        File.WriteAllText(Path.Combine(_install, "a.dll"), "old a");
        File.WriteAllText(Path.Combine(_install, "PredatorHelper.exe"), "old exe");
        // A folder where the update wants a file makes the copy of "z.dll" fail after the others moved.
        Directory.CreateDirectory(Path.Combine(_install, "z.dll"));
        string prepared = Prepared(("a.dll", "new a"), ("PredatorHelper.exe", "new exe"), ("b.dll", "new b"), ("z.dll", "new z"));
        using var installer = new UpdateInstaller(_install, _staging);

        UpdateException ex = Assert.Throws<UpdateException>(() => installer.Apply(prepared));

        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Equal("old a", File.ReadAllText(Path.Combine(_install, "a.dll")));
        Assert.Equal("old exe", File.ReadAllText(Path.Combine(_install, "PredatorHelper.exe")));
        Assert.False(File.Exists(Path.Combine(_install, "b.dll")));
        Assert.Empty(Directory.GetFiles(_install, "*" + UpdateInstaller.BackupSuffix));
    }

    [Fact]
    public void Apply_CanRenameAFileThatIsOpenLikeARunningApp()
    {
        string exe = Path.Combine(_install, "PredatorHelper.exe");
        File.WriteAllText(exe, "old exe");
        string prepared = Prepared(("PredatorHelper.exe", "new exe"));
        using var installer = new UpdateInstaller(_install, _staging);

        // Windows maps a running .exe with delete sharing, which allows renaming it but not overwriting it.
        using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            installer.Apply(prepared);
        }

        Assert.Equal("new exe", File.ReadAllText(exe));
    }

    [Fact]
    public async Task FullUpdate_StagedInsideTheAppFolder_LeavesNothingBehind()
    {
        File.WriteAllText(Path.Combine(_install, "PredatorHelper.exe"), "old exe");
        string staging = UpdateInstaller.StagingRootFor(_install);
        Assert.StartsWith(_install + Path.DirectorySeparatorChar, staging);

        var handler = new ReleaseServer(BuildZip(("PredatorHelper.exe", "new exe"), ("PredatorHelper.dll", "new dll")));
        using (var installer = new UpdateInstaller(_install, staging, handler))
        {
            string prepared = await installer.PrepareAsync(handler.Package);
            installer.Apply(prepared);
        }

        UpdateInstaller.CleanUpAfterUpdate(_install, staging);

        Assert.False(Directory.Exists(staging));
        Assert.Equal(
            ["PredatorHelper.dll", "PredatorHelper.exe"],
            Directory.GetFileSystemEntries(_install).Select(p => Path.GetFileName(p)!).Order().ToArray());
        Assert.Equal("new exe", File.ReadAllText(Path.Combine(_install, "PredatorHelper.exe")));
    }

    // ---------- restart handoff ----------

    [Fact]
    public void Arguments_AreParsedAndPassedOn()
    {
        string[] args = ["--after-exit", "1234", "--updated-from", "2.0.0", "--minimized"];

        Assert.Equal("2.0.0", UpdateInstaller.ReadUpdatedFrom(args));
        Assert.Null(UpdateInstaller.ReadUpdatedFrom(["--minimized"]));
        Assert.Equal(["--minimized"], UpdateInstaller.PassThroughArguments(args));
    }

    [Fact]
    public void WaitForPreviousInstance_WaitsForThatProcessToExit()
    {
        using Process shortLived = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 2 127.0.0.1 > nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        UpdateInstaller.WaitForPreviousInstance(["--after-exit", shortLived.Id.ToString()], TimeSpan.FromSeconds(20));

        Assert.True(shortLived.HasExited);
    }

    [Theory]
    [InlineData("--after-exit", "not-a-pid")]
    [InlineData("--after-exit", "999999")]
    [InlineData("--minimized", "")]
    public void WaitForPreviousInstance_ReturnsAtOnceWithoutAValidProcess(string name, string value)
    {
        var watch = Stopwatch.StartNew();
        UpdateInstaller.WaitForPreviousInstance([name, value], TimeSpan.FromSeconds(20));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    // ---------- helpers ----------

    private static UpdateCheckResult Result(params string[] assetNames) => new(
        UpdateCheckStatus.UpdateAvailable,
        "2.0.0",
        "2.1.0",
        UpdateChecker.ReleasesPageUrl,
        Assets: assetNames.Select(n => new ReleaseAsset(n, BaseUrl + n, 10)).ToList());

    private string Prepared(params (string Path, string Content)[] files)
    {
        string folder = Path.Combine(_staging, "2.1.0");
        foreach ((string path, string content) in files)
        {
            string full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return folder;
    }

    private static byte[] BuildZip(params (string Path, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, string content) in files)
            {
                ZipArchiveEntry entry = archive.CreateEntry(path);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Serves a fake GitHub release: the zip and its SHA256SUMS.txt.</summary>
    private sealed class ReleaseServer : HttpMessageHandler
    {
        private readonly byte[] _zip;
        private readonly string _checksums;

        public ReleaseServer(byte[] zip, string? checksumOverride = null, string? checksumFileName = null)
        {
            _zip = zip;
            const string zipName = "PredatorHelper-2.1.0-win-x64.zip";
            string hash = checksumOverride ?? Convert.ToHexString(SHA256.HashData(zip)).ToLowerInvariant();
            _checksums = $"{hash}  {checksumFileName ?? zipName}\n{new string('1', 64)}  predator_i2ec-2.1.0-linux-x64.tar.gz\n";
            Package = new UpdatePackage(
                "2.1.0",
                new ReleaseAsset(zipName, BaseUrl + zipName, zip.Length),
                new ReleaseAsset("SHA256SUMS.txt", BaseUrl + "SHA256SUMS.txt", _checksums.Length));
        }

        public UpdatePackage Package { get; }

        public HttpStatusCode ArchiveStatus { get; init; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string url = request.RequestUri!.AbsoluteUri;
            HttpResponseMessage response = url.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_checksums, Encoding.UTF8) }
                : new HttpResponseMessage(ArchiveStatus) { Content = new ByteArrayContent(_zip) };
            return Task.FromResult(response);
        }
    }
}
