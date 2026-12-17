using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Core.Services;

public enum CleanupArea
{
    /// <summary>The user's temporary folder, apart from files created or changed in the last day.</summary>
    TemporaryFiles,

    /// <summary>Web caches of Edge, Chrome, Brave and Firefox, and Windows' own internet cache.</summary>
    BrowserCaches,

    RecycleBin,
}

/// <summary>A browser (or Windows) cache: its folders, and the process that must not run while it's cleared.</summary>
public sealed record CacheOwner(string Name, string? ProcessName, IReadOnlyList<string> Folders);

/// <summary>How much an area holds now.</summary>
/// <param name="Notes">Why some of it can't be cleaned right now (for example a browser that's open).</param>
public sealed record CleanupEstimate(CleanupArea Area, long Bytes, long Items, IReadOnlyList<string> Notes);

public sealed record CleanupResult(CleanupArea Area, long BytesFreed, long ItemsDeleted, long ItemsSkipped, IReadOnlyList<string> Notes)
{
    public bool IsOk => Error is null;

    /// <summary>Set when the area couldn't be cleaned at all.</summary>
    public string? Error { get; init; }
}

/// <summary>Where the cleanup looks. Built from the signed-in user's local app data folder.</summary>
public sealed record CleanupLocations(string TemporaryFolder, IReadOnlyList<CacheOwner> BrowserCaches)
{
    /// <summary>Chromium keeps these per profile; all of them are rebuilt as pages are visited again.</summary>
    private static readonly string[] ChromiumProfileCaches = ["Cache", "Code Cache", "GPUCache"];

    /// <summary>Chromium keeps these once per installation.</summary>
    private static readonly string[] ChromiumSharedCaches = ["ShaderCache", "GrShaderCache", "GraphiteDawnCache"];

    public static CleanupLocations ForCurrentUser() =>
        ForLocalAppData(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    public static CleanupLocations ForLocalAppData(string localAppData) => new(
        Path.Combine(localAppData, "Temp"),
        [
            Chromium("Microsoft Edge", "msedge", Path.Combine(localAppData, "Microsoft", "Edge", "User Data")),
            Chromium("Google Chrome", "chrome", Path.Combine(localAppData, "Google", "Chrome", "User Data")),
            Chromium("Brave", "brave", Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")),
            Firefox(Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles")),
            new CacheOwner("Windows internet cache", null, [Path.Combine(localAppData, "Microsoft", "Windows", "INetCache")]),
        ]);

    private static CacheOwner Chromium(string name, string process, string userData)
    {
        var folders = new List<string>();
        folders.AddRange(ChromiumSharedCaches.Select(c => Path.Combine(userData, c)));
        foreach (string profile in SafeDirectories(userData).Where(IsChromiumProfile))
        {
            folders.AddRange(ChromiumProfileCaches.Select(c => Path.Combine(profile, c)));
        }

        return new CacheOwner(name, process, folders);
    }

    private static bool IsChromiumProfile(string directory)
    {
        string name = Path.GetFileName(directory);
        return name is "Default" or "Guest Profile" || name.StartsWith("Profile ", StringComparison.Ordinal);
    }

    private static CacheOwner Firefox(string profiles) =>
        new("Firefox", "firefox", [.. SafeDirectories(profiles).Select(p => Path.Combine(p, "cache2"))]);

    private static IEnumerable<string> SafeDirectories(string parent)
    {
        try
        {
            return Directory.Exists(parent)
                ? Directory.EnumerateDirectories(parent, "*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

/// <summary>
/// PredatorSense's Quick Cleanup: measures and clears temporary files, browser caches and the Recycle Bin.
/// Nothing is followed through links, files in use are skipped, and every deletion goes through
/// <see cref="ISafeFileDeleter"/>, which checks the item is really inside the folder being cleaned.
/// </summary>
public sealed class QuickCleanup
{
    /// <summary>Temporary files newer than this may belong to an installer or app that is still working.</summary>
    public static readonly TimeSpan TemporaryFileMinimumAge = TimeSpan.FromHours(24);

    private static readonly EnumerationOptions WalkOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private readonly Func<CleanupLocations> _locations;
    private readonly IRecycleBin _recycleBin;
    private readonly IProcessSnapshotProvider _processes;
    private readonly ISafeFileDeleter _deleter;
    private readonly Func<DateTime> _utcNow;

    public QuickCleanup(
        Func<CleanupLocations> locations,
        IRecycleBin recycleBin,
        IProcessSnapshotProvider processes,
        ISafeFileDeleter deleter,
        Func<DateTime>? utcNow = null)
    {
        _locations = locations ?? throw new ArgumentNullException(nameof(locations));
        _recycleBin = recycleBin ?? throw new ArgumentNullException(nameof(recycleBin));
        _processes = processes ?? throw new ArgumentNullException(nameof(processes));
        _deleter = deleter ?? throw new ArgumentNullException(nameof(deleter));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static QuickCleanup CreateForCurrentUser(IProcessSnapshotProvider processes) =>
        new(CleanupLocations.ForCurrentUser, new WindowsRecycleBin(), processes, SafeFileDeleter.Instance);

    /// <summary>Finds and deletes nothing. Used where no real user folders may be touched (tests).</summary>
    public static QuickCleanup CreateEmpty(IProcessSnapshotProvider processes) =>
        new(() => new CleanupLocations(string.Empty, []), EmptyRecycleBin.Instance, processes, SafeFileDeleter.Instance);

    public CleanupEstimate Measure(CleanupArea area, CancellationToken ct = default)
    {
        if (area == CleanupArea.RecycleBin)
        {
            HardwareResult<RecycleBinContents> bin = _recycleBin.Query();
            return bin.IsOk
                ? new CleanupEstimate(area, bin.Value.Bytes, bin.Value.Items, [])
                : new CleanupEstimate(area, 0, 0, [bin.Message ?? "Windows couldn't read the Recycle Bin."]);
        }

        long bytes = 0, items = 0;
        var notes = new List<string>();
        foreach ((string folder, DateTime? olderThan) in Targets(area, notes))
        {
            foreach (FileInfo file in Files(folder, ct))
            {
                if (olderThan is null || LastTouchedUtc(file) < olderThan)
                {
                    bytes += file.Length;
                    items++;
                }
            }
        }

        return new CleanupEstimate(area, bytes, items, notes);
    }

    public CleanupResult Clean(CleanupArea area, CancellationToken ct = default)
    {
        if (area == CleanupArea.RecycleBin)
        {
            HardwareResult<RecycleBinContents> before = _recycleBin.Query();
            HardwareResult emptied = _recycleBin.Empty();
            return emptied.IsOk
                ? new CleanupResult(area, before.IsOk ? before.Value.Bytes : 0, before.IsOk ? before.Value.Items : 0, 0, [])
                : new CleanupResult(area, 0, 0, 0, []) { Error = emptied.Message ?? "Windows couldn't empty the Recycle Bin." };
        }

        long freed = 0, deleted = 0, skipped = 0;
        var notes = new List<string>();
        foreach ((string folder, DateTime? olderThan) in Targets(area, notes))
        {
            string? root = _deleter.ResolveRoot(folder);
            if (root is null)
            {
                continue;
            }

            foreach (FileInfo file in Files(folder, ct))
            {
                if (olderThan is not null && LastTouchedUtc(file) >= olderThan)
                {
                    continue;
                }

                long length = file.Length;
                switch (_deleter.Delete(file.FullName, root, isDirectory: false))
                {
                    case DeleteOutcome.Deleted:
                        freed += length;
                        deleted++;
                        break;
                    case DeleteOutcome.NotFound:
                        break;
                    default:
                        skipped++;
                        break;
                }
            }

            RemoveEmptyFolders(folder, root, olderThan, ct);
        }

        if (skipped > 0)
        {
            notes.Add(skipped == 1 ? "1 file is in use and was left alone." : $"{skipped:N0} files are in use and were left alone.");
        }

        return new CleanupResult(area, freed, deleted, skipped, notes);
    }

    /// <summary>The folders an area covers, with the age limit for files in them.</summary>
    private IEnumerable<(string Folder, DateTime? OlderThan)> Targets(CleanupArea area, List<string> notes)
    {
        CleanupLocations locations = _locations();
        if (area == CleanupArea.TemporaryFiles)
        {
            return string.IsNullOrEmpty(locations.TemporaryFolder)
                ? []
                : [(locations.TemporaryFolder, _utcNow() - TemporaryFileMinimumAge)];
        }

        IReadOnlySet<string> running = RunningProcesses();
        var targets = new List<(string, DateTime?)>();
        foreach (CacheOwner owner in locations.BrowserCaches)
        {
            List<string> existing = owner.Folders.Where(Directory.Exists).ToList();
            if (existing.Count == 0)
            {
                continue;
            }

            if (owner.ProcessName is { } process && running.Contains(process))
            {
                // Edge's Startup boost and Chrome's "continue running background apps" keep the browser running
                // with no window open, so say so rather than just "close it".
                notes.Add($"{owner.Name} is still running, maybe in the background; quit it fully to clear its cache.");
                continue;
            }

            targets.AddRange(existing.Select(folder => (folder, (DateTime?)null)));
        }

        return targets;
    }

    private IReadOnlySet<string> RunningProcesses()
    {
        try
        {
            return new HashSet<string>(_processes.GetRunningProcessNames(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// When a file last changed or arrived. Installers and archive tools keep each file's original modified date
    /// when they unpack it, so a file extracted a minute ago can look years old; its creation time is the moment
    /// it was written here.
    /// </summary>
    internal static DateTime LastTouchedUtc(FileInfo file) =>
        file.CreationTimeUtc > file.LastWriteTimeUtc ? file.CreationTimeUtc : file.LastWriteTimeUtc;

    private static IEnumerable<FileInfo> Files(string folder, CancellationToken ct)
    {
        IEnumerable<FileInfo> files;
        try
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                yield break;
            }

            files = dir.EnumerateFiles("*", WalkOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        using IEnumerator<FileInfo> e = files.GetEnumerator();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!e.MoveNext())
                {
                    yield break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                yield break;
            }

            yield return e.Current;
        }
    }

    /// <summary>
    /// Deletes folders left empty, deepest first. The cleaned folder itself stays, and so do folders created
    /// after <paramref name="createdBefore"/> (an app may have just made one to work in).
    /// </summary>
    private void RemoveEmptyFolders(string folder, string root, DateTime? createdBefore, CancellationToken ct)
    {
        List<string> directories;
        try
        {
            directories = new DirectoryInfo(folder).EnumerateDirectories("*", WalkOptions)
                .Where(d => createdBefore is null || d.CreationTimeUtc < createdBefore)
                .Select(d => d.FullName)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string directory in directories.OrderByDescending(d => d.Length))
        {
            ct.ThrowIfCancellationRequested();
            _ = _deleter.Delete(directory, root, isDirectory: true);
        }
    }
}
