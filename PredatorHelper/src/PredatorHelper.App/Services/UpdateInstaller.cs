using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.App.Services;

/// <summary>How the running copy was published, which decides the release file to install.</summary>
public enum InstallFlavor
{
    /// <summary><c>PredatorHelper-&lt;v&gt;-win-x64.zip</c>: needs the .NET Desktop Runtime.</summary>
    FrameworkDependent,

    /// <summary><c>PredatorHelper-&lt;v&gt;-win-x64-self-contained.zip</c>: a single-file <c>.exe</c> plus WPF's native DLLs.</summary>
    SelfContained,
}

/// <summary>The release files needed to install one version.</summary>
public sealed record UpdatePackage(string Version, ReleaseAsset Archive, ReleaseAsset Checksums);

/// <summary>A problem the user should hear about; the message is written for people.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Installs a newer release over the running copy:
/// <list type="number">
/// <item><see cref="PrepareAsync"/> downloads the release zip, checks it against the release's
/// <c>SHA256SUMS.txt</c> and unpacks it into a staging folder. Nothing in the app folder changes yet.</item>
/// <item><see cref="Apply"/> renames each file it replaces to <c>*.update-old</c> (Windows allows renaming
/// files that are in use) and copies the new one in. If anything fails, every change is rolled back.</item>
/// <item><see cref="StartNewVersion"/> launches the new copy, which waits for this one to exit and then
/// calls <see cref="CleanUpAfterUpdate"/> to delete the leftovers.</item>
/// </list>
/// </summary>
public sealed class UpdateInstaller : IDisposable
{
    public const string BackupSuffix = ".update-old";
    public const string AfterExitArgument = "--after-exit";
    public const string UpdatedFromArgument = "--updated-from";
    public const string ChecksumsFileName = "SHA256SUMS.txt";
    public const string ExecutableName = "PredatorHelper.exe";

    private const long MaxArchiveBytes = 300L * 1024 * 1024;
    private const long MaxChecksumBytes = 64 * 1024;

    private readonly HttpClient _http;
    private readonly string _installDirectory;
    private readonly string _stagingRoot;

    public UpdateInstaller(string installDirectory, string stagingRoot, HttpMessageHandler? handler = null)
    {
        _installDirectory = Path.GetFullPath(installDirectory);
        _stagingRoot = Path.GetFullPath(stagingRoot);
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PredatorHelper", "update"));
    }

    public const string StagingFolderName = ".update";

    /// <summary>
    /// Where updates are downloaded and unpacked: inside the app folder, so the files that get installed
    /// are never easier for another program to tamper with than the app itself. A per-user folder such
    /// as %LocalAppData% would let any non-admin process swap them after the checksum check.
    /// </summary>
    public static string StagingRootFor(string installDirectory) => Path.Combine(installDirectory, StagingFolderName);

    /// <summary>A single-file bundle has no assembly path on disk; a normal publish does.</summary>
    public static InstallFlavor DetectFlavor() =>
        string.IsNullOrEmpty(typeof(UpdateInstaller).Assembly.Location) ? InstallFlavor.SelfContained : InstallFlavor.FrameworkDependent;

    public static string ArchiveName(string version, InstallFlavor flavor) => flavor == InstallFlavor.SelfContained
        ? $"PredatorHelper-{version}-win-x64-self-contained.zip"
        : $"PredatorHelper-{version}-win-x64.zip";

    /// <summary>Finds the zip for this kind of install plus the checksum file, or null if the release lacks either.</summary>
    public static UpdatePackage? SelectPackage(UpdateCheckResult result, InstallFlavor flavor)
    {
        if (result.LatestVersion is null)
        {
            return null;
        }

        string archiveName = ArchiveName(result.LatestVersion, flavor);
        ReleaseAsset? archive = result.Assets.FirstOrDefault(a => string.Equals(a.Name, archiveName, StringComparison.OrdinalIgnoreCase));
        ReleaseAsset? checksums = result.Assets.FirstOrDefault(a => string.Equals(a.Name, ChecksumsFileName, StringComparison.OrdinalIgnoreCase));
        return archive is null || checksums is null ? null : new UpdatePackage(result.LatestVersion, archive, checksums);
    }

    /// <summary>Downloads, verifies and unpacks the update. Returns the folder holding the new files.</summary>
    public async Task<string> PrepareAsync(UpdatePackage package, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        string versionFolder = Path.Combine(_stagingRoot, SafeFolderName(package.Version));
        string archivePath = Path.Combine(_stagingRoot, SafeFolderName(package.Archive.Name));
        try
        {
            Directory.CreateDirectory(_stagingRoot);
            string expectedHash = await ReadExpectedHashAsync(package, cancellationToken).ConfigureAwait(false);
            string actualHash = await DownloadAsync(package.Archive, archivePath, progress, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException("The downloaded file doesn't match the release's checksum, so it wasn't installed. Try again later.");
            }

            if (Directory.Exists(versionFolder))
            {
                Directory.Delete(versionFolder, recursive: true);
            }

            try
            {
                // ExtractToDirectory refuses entries that would land outside the target folder.
                ZipFile.ExtractToDirectory(archivePath, versionFolder);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                throw new UpdateException("The downloaded update couldn't be unpacked.", ex);
            }

            if (!File.Exists(Path.Combine(versionFolder, ExecutableName)))
            {
                throw new UpdateException($"The update doesn't contain {ExecutableName}, so it wasn't installed.");
            }

            return versionFolder;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteDirectory(versionFolder);
            throw;
        }
        catch (UpdateException)
        {
            TryDeleteDirectory(versionFolder);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            TryDeleteDirectory(versionFolder);
            throw new UpdateException($"Downloading the update failed ({ex.Message}).", ex);
        }
        finally
        {
            TryDeleteFile(archivePath);
        }
    }

    /// <summary>
    /// Moves the new files into the app folder. Files being replaced are renamed to <c>*.update-old</c>
    /// first; on any failure everything is put back the way it was.
    /// </summary>
    public void Apply(string preparedFolder)
    {
        string source = Path.GetFullPath(preparedFolder);
        string installRoot = Path.TrimEndingDirectorySeparator(_installDirectory) + Path.DirectorySeparatorChar;
        var backups = new List<(string Target, string Backup)>();
        var added = new List<string>();
        try
        {
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(source, file);
                string target = Path.GetFullPath(Path.Combine(_installDirectory, relative));
                if (!target.StartsWith(installRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UpdateException("The update contains a file outside the app folder, so it wasn't installed.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target))
                {
                    string backup = target + BackupSuffix;
                    if (File.Exists(backup))
                    {
                        File.Delete(backup);
                    }

                    File.Move(target, backup);
                    backups.Add((target, backup));
                }

                File.Copy(file, target);
                added.Add(target);
            }
        }
        catch (Exception ex)
        {
            Rollback(added, backups);
            if (ex is UpdateException)
            {
                throw;
            }

            throw new UpdateException(
                ex is UnauthorizedAccessException
                    ? "PredatorHelper isn't allowed to change its own folder. Nothing was changed."
                    : $"Installing the update failed ({ex.Message}). Nothing was changed.",
                ex);
        }

        TryDeleteDirectory(source);
    }

    /// <summary>
    /// Starts the newly installed copy. It waits for this process to exit before it takes over the
    /// hardware, so the two never run at the same time.
    /// </summary>
    public void StartNewVersion(string previousVersion, IEnumerable<string> passThroughArguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(_installDirectory, ExecutableName))
        {
            UseShellExecute = false,
            WorkingDirectory = _installDirectory,
        };

        startInfo.ArgumentList.Add(AfterExitArgument);
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(UpdatedFromArgument);
        startInfo.ArgumentList.Add(previousVersion);
        foreach (string argument in passThroughArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using Process? started = Process.Start(startInfo);
            if (started is not null)
            {
                return;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            CrashLog.Write("Update", ex, "Starting the new version failed");
        }

        throw new UpdateException("The new version was installed but couldn't be started. Exit PredatorHelper from the tray menu and start it again.");
    }

    /// <summary>Builds made outside a release (<c>-dev</c>) never replace themselves.</summary>
    public static bool IsDevelopmentBuild(string version) =>
        SemanticVersion.TryParse(version, out SemanticVersion parsed) &&
        parsed.Prerelease.StartsWith("dev", StringComparison.OrdinalIgnoreCase);

    /// <summary>Discards a prepared update that won't be installed.</summary>
    public void DiscardPrepared(string preparedFolder) => TryDeleteDirectory(preparedFolder);

    /// <summary>
    /// Called by the new copy at startup: waits (up to <paramref name="timeout"/>) for the previous copy
    /// to exit, so the two don't drive the hardware at once.
    /// </summary>
    public static void WaitForPreviousInstance(IReadOnlyList<string> args, TimeSpan timeout)
    {
        int index = IndexOf(args, AfterExitArgument);
        if (index < 0 || index + 1 >= args.Count ||
            !int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            pid == Environment.ProcessId)
        {
            return;
        }

        try
        {
            using Process previous = Process.GetProcessById(pid);
            _ = previous.WaitForExit(timeout);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>The version this copy was updated from, if it was started by an update.</summary>
    public static string? ReadUpdatedFrom(IReadOnlyList<string> args)
    {
        int index = IndexOf(args, UpdatedFromArgument);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }

    /// <summary>Arguments this copy should pass on to the next one (everything but the update bookkeeping).</summary>
    public static List<string> PassThroughArguments(IReadOnlyList<string> args)
    {
        var result = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], AfterExitArgument, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(args[i], UpdatedFromArgument, StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            result.Add(args[i]);
        }

        return result;
    }

    /// <summary>Deletes the <c>*.update-old</c> files and staging folder an earlier update left behind.</summary>
    public static void CleanUpAfterUpdate(string installDirectory, string stagingRoot)
    {
        try
        {
            foreach (string leftover in Directory.GetFiles(installDirectory, "*" + BackupSuffix, SearchOption.AllDirectories))
            {
                TryDeleteFile(leftover);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the next update overwrites them anyway.
        }

        TryDeleteDirectory(stagingRoot);
    }

    public void Dispose() => _http.Dispose();

    private async Task<string> ReadExpectedHashAsync(UpdatePackage package, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(package.Checksums.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxChecksumBytes)
        {
            throw new UpdateException("The release's checksum file is unexpectedly large, so the update wasn't installed.");
        }

        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string? hash = FindHash(text, package.Archive.Name);
        return hash ?? throw new UpdateException($"The release has no checksum for {package.Archive.Name}, so the update wasn't installed.");
    }

    /// <summary>Reads <c>sha256sum</c> output: <c>&lt;64 hex&gt;  &lt;file name&gt;</c> (a <c>*</c> before the name marks binary mode).</summary>
    internal static string? FindHash(string checksums, string fileName)
    {
        foreach (string rawLine in checksums.Split('\n'))
        {
            string line = rawLine.Trim();
            int space = line.IndexOf(' ');
            if (space != 64)
            {
                continue;
            }

            string hash = line[..64];
            string name = line[space..].Trim().TrimStart('*');
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase) && hash.All(Uri.IsHexDigit))
            {
                return hash;
            }
        }

        return null;
    }

    private async Task<string> DownloadAsync(ReleaseAsset asset, string destination, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? length = response.Content.Headers.ContentLength ?? (asset.Size > 0 ? asset.Size : null);
        if (length > MaxArchiveBytes)
        {
            throw new UpdateException("The update is unexpectedly large, so it wasn't installed.");
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        byte[] buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxArchiveBytes)
            {
                throw new UpdateException("The update is unexpectedly large, so it wasn't installed.");
            }

            sha.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (length > 0)
            {
                progress?.Report(Math.Min(1.0, (double)total / length.Value));
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static void Rollback(List<string> added, List<(string Target, string Backup)> backups)
    {
        foreach (string file in added)
        {
            TryDeleteFile(file);
        }

        for (int i = backups.Count - 1; i >= 0; i--)
        {
            (string target, string backup) = backups[i];
            try
            {
                if (!File.Exists(target))
                {
                    File.Move(backup, target);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CrashLog.Write("Update", ex, $"Couldn't restore {target} from {backup}");
            }
        }
    }

    private static int IndexOf(IReadOnlyList<string> args, string name)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string SafeFolderName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(safe) || safe is "." or ".." ? "_" : safe;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
