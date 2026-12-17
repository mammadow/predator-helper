using System.Diagnostics;
using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.Services;

public sealed class QuickCleanupTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Old = Now.AddDays(-5);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "PredatorHelperTests", "cleanup-" + Guid.NewGuid().ToString("N"));

    public QuickCleanupTests()
    {
        Directory.CreateDirectory(_root);
    }

    private string LocalAppData => Path.Combine(_root, "LocalAppData");
    private string Temp => Path.Combine(LocalAppData, "Temp");
    private string Outside => Path.Combine(_root, "Outside");

    public void Dispose()
    {
        // Remove junctions first so deleting the tree can't reach through them.
        foreach (string dir in Directory.EnumerateDirectories(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                     .Where(d => new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint))
                     .ToList())
        {
            Directory.Delete(dir);
        }

        Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeRecycleBin : IRecycleBin
    {
        public RecycleBinContents Contents { get; set; } = new(5_000, 3);
        public int EmptyCalls { get; private set; }

        public HardwareResult<RecycleBinContents> Query() => HardwareResult<RecycleBinContents>.Ok(Contents);

        public HardwareResult Empty()
        {
            EmptyCalls++;
            Contents = new RecycleBinContents(0, 0);
            return HardwareResult.Ok();
        }
    }

    private sealed class FakeProcesses : IProcessSnapshotProvider
    {
        public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string> GetRunningProcessNames() => Running;
    }

    private QuickCleanup Cleanup(FakeProcesses? processes = null, FakeRecycleBin? bin = null) =>
        new(() => CleanupLocations.ForLocalAppData(LocalAppData), bin ?? new FakeRecycleBin(), processes ?? new FakeProcesses(), SafeFileDeleter.Instance, () => Now);

    private static string Write(string path, int length, DateTime lastWriteUtc, DateTime? createdUtc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
        File.SetCreationTimeUtc(path, createdUtc ?? lastWriteUtc);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    private static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        using Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        Assert.True(Directory.Exists(link) && new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint), "junction wasn't created");
    }

    [Fact]
    public void TemporaryFiles_OnlyOldFilesAreMeasuredAndDeleted()
    {
        Write(Path.Combine(Temp, "old.tmp"), 1000, Old);
        Write(Path.Combine(Temp, "sub", "old2.tmp"), 500, Old);
        string fresh = Write(Path.Combine(Temp, "fresh.tmp"), 300, Now.AddHours(-1));

        CleanupEstimate estimate = Cleanup().Measure(CleanupArea.TemporaryFiles);
        Assert.Equal(1500, estimate.Bytes);
        Assert.Equal(2, estimate.Items);

        CleanupResult result = Cleanup().Clean(CleanupArea.TemporaryFiles);

        Assert.Equal(1500, result.BytesFreed);
        Assert.Equal(2, result.ItemsDeleted);
        Assert.True(File.Exists(fresh));
        Assert.True(Directory.Exists(Temp));
    }

    [Fact]
    public void TemporaryFiles_JustUnpackedWithAnOldDate_Stay()
    {
        // An installer extracting its files keeps their original modified dates; only the creation time is new.
        string unpacked = Write(Path.Combine(Temp, "setup-1234", "engine.dll"), 700, lastWriteUtc: Old.AddYears(-2), createdUtc: Now.AddMinutes(-5));
        Write(Path.Combine(Temp, "old.tmp"), 1000, Old);

        CleanupEstimate estimate = Cleanup().Measure(CleanupArea.TemporaryFiles);
        CleanupResult result = Cleanup().Clean(CleanupArea.TemporaryFiles);

        Assert.Equal(1000, estimate.Bytes);
        Assert.Equal(1, result.ItemsDeleted);
        Assert.True(File.Exists(unpacked));
    }

    [Fact]
    public void TemporaryFiles_EmptyFoldersGo_ButNewOnesStay()
    {
        string oldDir = Path.Combine(Temp, "old-empty");
        string newDir = Path.Combine(Temp, "new-empty");
        Directory.CreateDirectory(oldDir);
        Directory.SetCreationTimeUtc(oldDir, Old);
        Directory.CreateDirectory(newDir);
        Directory.SetCreationTimeUtc(newDir, Now);

        Cleanup().Clean(CleanupArea.TemporaryFiles);

        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(newDir));
    }

    [Fact]
    public void AJunctionInsideTheTempFolder_IsNeverFollowed()
    {
        string precious = Write(Path.Combine(Outside, "precious.dll"), 4096, Old);
        Write(Path.Combine(Temp, "old.tmp"), 10, Old);
        CreateJunction(Path.Combine(Temp, "link"), Outside);

        CleanupEstimate estimate = Cleanup().Measure(CleanupArea.TemporaryFiles);
        CleanupResult result = Cleanup().Clean(CleanupArea.TemporaryFiles);

        Assert.Equal(10, estimate.Bytes);
        Assert.Equal(1, result.ItemsDeleted);
        Assert.True(File.Exists(precious));
        Assert.True(Directory.Exists(Path.Combine(Temp, "link")));
    }

    [Fact]
    public void ATempFolderThatIsItselfAJunction_IsLeftAlone()
    {
        string precious = Write(Path.Combine(Outside, "precious.dll"), 4096, Old);
        CreateJunction(Temp, Outside);

        Assert.Equal(0, Cleanup().Measure(CleanupArea.TemporaryFiles).Bytes);
        Assert.Equal(0, Cleanup().Clean(CleanupArea.TemporaryFiles).ItemsDeleted);
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public void FilesInUse_AreSkippedAndCounted()
    {
        string busy = Write(Path.Combine(Temp, "busy.tmp"), 100, Old);
        Write(Path.Combine(Temp, "free.tmp"), 100, Old);

        CleanupResult result;
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = Cleanup().Clean(CleanupArea.TemporaryFiles);
        }

        Assert.Equal(1, result.ItemsDeleted);
        Assert.Equal(1, result.ItemsSkipped);
        Assert.True(File.Exists(busy));
        Assert.Contains("1 file is in use", Assert.Single(result.Notes));
    }

    [Fact]
    public void BrowserCaches_CoverEveryProfile_AndSkipABrowserThatIsOpen()
    {
        string edgeData = Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data");
        Write(Path.Combine(edgeData, "Default", "Cache", "Cache_Data", "f_000001"), 200, Old);
        Write(Path.Combine(edgeData, "Profile 2", "Code Cache", "js", "index"), 300, Old);
        string history = Write(Path.Combine(edgeData, "Default", "History"), 999, Old);
        string chromeCache = Write(Path.Combine(LocalAppData, "Google", "Chrome", "User Data", "Default", "Cache", "Cache_Data", "f_1"), 50, Old);
        Write(Path.Combine(LocalAppData, "Mozilla", "Firefox", "Profiles", "abc.default", "cache2", "entries", "E1"), 70, Old);

        var processes = new FakeProcesses();
        processes.Running.Add("chrome");

        CleanupEstimate estimate = Cleanup(processes).Measure(CleanupArea.BrowserCaches);
        Assert.Equal(570, estimate.Bytes);
        Assert.Contains("Google Chrome is still running, maybe in the background; quit it fully to clear its cache.", estimate.Notes);

        CleanupResult result = Cleanup(processes).Clean(CleanupArea.BrowserCaches);

        Assert.Equal(570, result.BytesFreed);
        Assert.True(File.Exists(history));
        Assert.True(File.Exists(chromeCache));
        Assert.True(Directory.Exists(Path.Combine(edgeData, "Default", "Cache")));
    }

    [Fact]
    public void RecycleBin_IsMeasuredAndEmptied()
    {
        var bin = new FakeRecycleBin();

        CleanupEstimate estimate = Cleanup(bin: bin).Measure(CleanupArea.RecycleBin);
        CleanupResult result = Cleanup(bin: bin).Clean(CleanupArea.RecycleBin);

        Assert.Equal(5_000, estimate.Bytes);
        Assert.Equal(3, estimate.Items);
        Assert.Equal(5_000, result.BytesFreed);
        Assert.Equal(1, bin.EmptyCalls);
    }

    [Fact]
    public void EmptyCleanup_FindsNothing()
    {
        QuickCleanup none = QuickCleanup.CreateEmpty(new FakeProcesses());

        Assert.Equal(0, none.Measure(CleanupArea.TemporaryFiles).Bytes);
        Assert.Equal(0, none.Measure(CleanupArea.BrowserCaches).Bytes);
        Assert.Equal(0, none.Measure(CleanupArea.RecycleBin).Bytes);
        Assert.Equal(0, none.Clean(CleanupArea.TemporaryFiles).ItemsDeleted);
    }

    [Fact]
    public async Task ViewModel_AsksFirst_AndShowsWhatWasFreed()
    {
        Write(Path.Combine(Temp, "old.tmp"), 2048, Old);
        var bin = new FakeRecycleBin();
        ConfirmationRequestSpy spy = new() { Answer = false };
        using var vm = new QuickCleanupViewModel(Cleanup(bin: bin), () => spy.Ask, a => a());

        await vm.MeasureAsync();
        Assert.Contains("2 KB", vm.Areas[0].SizeText);
        Assert.Contains("3 items", vm.Areas[2].SizeText);

        Assert.Null(await vm.CleanAsync());
        Assert.True(File.Exists(Path.Combine(Temp, "old.tmp")));
        Assert.Contains("can't be restored", spy.Last!.Message);

        spy.Answer = true;
        vm.Areas[1].IsSelected = false;
        IReadOnlyList<PredatorHelper.Core.Services.CleanupResult>? results = await vm.CleanAsync();

        Assert.NotNull(results);
        Assert.Equal(2, results.Count);
        Assert.False(File.Exists(Path.Combine(Temp, "old.tmp")));
        Assert.StartsWith("Freed ", vm.SummaryText);
        Assert.StartsWith("0 bytes", vm.Areas[0].SizeText);
        Assert.False(vm.IsBusy);
    }

    [Theory]
    [InlineData(0L, "0 bytes")]
    [InlineData(1023L, "1,023 bytes")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(5L * 1024 * 1024 * 1024, "5 GB")]
    public void FormatBytes_IsShortAndReadable(long bytes, string expected)
    {
        Assert.Equal(expected, QuickCleanupViewModel.FormatBytes(bytes));
    }

    private sealed class ConfirmationRequestSpy
    {
        public bool Answer { get; set; }
        public PredatorHelper.App.Infrastructure.ConfirmationRequest? Last { get; private set; }

        public bool Ask(PredatorHelper.App.Infrastructure.ConfirmationRequest request)
        {
            Last = request;
            return Answer;
        }
    }
}

public sealed class SafeFileDeleterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PredatorHelperTests", "deleter-" + Guid.NewGuid().ToString("N"));

    public SafeFileDeleterTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "inside"));
        Directory.CreateDirectory(Path.Combine(_root, "outside"));
    }

    public void Dispose()
    {
        string link = Path.Combine(_root, "inside", "link");
        if (Directory.Exists(link))
        {
            Directory.Delete(link);
        }

        Directory.Delete(_root, recursive: true);
    }

    private string Inside(string name) => Path.Combine(_root, "inside", name);

    private string ResolvedInside => SafeFileDeleter.Instance.ResolveRoot(Path.Combine(_root, "inside"))!;

    [Fact]
    public void FileInside_IsDeleted_EvenWhenReadOnly()
    {
        string file = Inside("a.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Assert.Equal(DeleteOutcome.Deleted, SafeFileDeleter.Instance.Delete(file, ResolvedInside, isDirectory: false));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void FileOutside_IsRefused()
    {
        string file = Path.Combine(_root, "outside", "b.txt");
        File.WriteAllText(file, "x");

        Assert.Equal(DeleteOutcome.Refused, SafeFileDeleter.Instance.Delete(file, ResolvedInside, isDirectory: false));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void FileReachedThroughAJunction_IsRefused()
    {
        string target = Path.Combine(_root, "outside", "c.txt");
        File.WriteAllText(target, "x");
        string link = Inside("link");
        using (Process p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(_root, "outside")}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
        {
            p.WaitForExit();
        }

        Assert.Equal(DeleteOutcome.Refused, SafeFileDeleter.Instance.Delete(Path.Combine(link, "c.txt"), ResolvedInside, isDirectory: false));
        Assert.Equal(DeleteOutcome.Refused, SafeFileDeleter.Instance.Delete(link, ResolvedInside, isDirectory: true));
        Assert.True(File.Exists(target));
        Assert.Null(SafeFileDeleter.Instance.ResolveRoot(link));
    }

    [Fact]
    public void Folders_AreDeletedOnlyWhenEmpty_AndTheRootItselfNever()
    {
        string full = Inside("full");
        Directory.CreateDirectory(full);
        File.WriteAllText(Path.Combine(full, "f.txt"), "x");
        string empty = Inside("empty");
        Directory.CreateDirectory(empty);

        Assert.Equal(DeleteOutcome.NotEmpty, SafeFileDeleter.Instance.Delete(full, ResolvedInside, isDirectory: true));
        Assert.Equal(DeleteOutcome.Deleted, SafeFileDeleter.Instance.Delete(empty, ResolvedInside, isDirectory: true));
        Assert.Equal(DeleteOutcome.Refused, SafeFileDeleter.Instance.Delete(Path.Combine(_root, "inside"), ResolvedInside, isDirectory: true));
        Assert.Equal(DeleteOutcome.Refused, SafeFileDeleter.Instance.Delete(full, ResolvedInside, isDirectory: false));
    }

    [Fact]
    public void FileHeldOpenWithoutDeleteSharing_IsInUse_AndMissingFileIsNotFound()
    {
        string file = Inside("busy.txt");
        File.WriteAllText(file, "x");

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(DeleteOutcome.InUse, SafeFileDeleter.Instance.Delete(file, ResolvedInside, isDirectory: false));
        }

        Assert.Equal(DeleteOutcome.NotFound, SafeFileDeleter.Instance.Delete(Inside("missing.txt"), ResolvedInside, isDirectory: false));
    }

    [Theory]
    [InlineData(@"\\?\C:\a\b\c.txt", @"\\?\C:\a\b", true)]
    [InlineData(@"\\?\C:\A\B\c.txt", @"\\?\c:\a\b\", true)]
    [InlineData(@"\\?\C:\a\b", @"\\?\C:\a\b", false)]
    [InlineData(@"\\?\C:\a\bc\d.txt", @"\\?\C:\a\b", false)]
    [InlineData(@"\\?\C:\Windows\x.dll", @"\\?\C:\a\b", false)]
    public void IsStrictlyInside_ComparesWholeFolderNames(string path, string root, bool expected)
    {
        Assert.Equal(expected, SafeFileDeleter.IsStrictlyInside(path, root));
    }
}
