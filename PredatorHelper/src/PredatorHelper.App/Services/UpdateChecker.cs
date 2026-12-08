using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.App.Services;

public enum UpdateCheckStatus
{
    UpdateAvailable,
    UpToDate,
    NoReleases,
    Failed,
}

/// <summary>A file attached to a GitHub release.</summary>
public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size);

/// <param name="ReleaseUrl">Always a GitHub page of this repository, safe to open.</param>
/// <param name="Assets">Release files whose download URL is on this repository's GitHub page.</param>
public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    string? LatestVersion,
    string ReleaseUrl,
    string? Error = null,
    IReadOnlyList<ReleaseAsset>? Assets = null)
{
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = Assets ?? [];
}

/// <summary>
/// Asks GitHub for the latest published release and compares it with the running build.
/// Runs only when the user asks; nothing is sent except a plain request with a
/// <c>PredatorHelper/&lt;version&gt;</c> User-Agent.
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    public const string ReleasesPageUrl = "https://github.com/mammadow/predator-helper/releases";
    private const string RepositoryPathPrefix = "/mammadow/predator-helper/";
    private static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/mammadow/predator-helper/releases/latest");

    private readonly HttpClient _http;
    private readonly string _currentVersion;

    public UpdateChecker(HttpMessageHandler? handler = null, string? currentVersion = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _currentVersion = StripBuildMetadata(currentVersion ?? AppInfo.InformationalVersion);
    }

    public string CurrentVersion => _currentVersion;

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            request.Headers.UserAgent.Add(BuildUserAgent(_currentVersion));

            using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // GitHub answers 404 for /releases/latest until the first non-prerelease is published.
                return new UpdateCheckResult(UpdateCheckStatus.NoReleases, _currentVersion, null, ReleasesPageUrl);
            }

            if (!response.IsSuccessStatusCode)
            {
                string reason = response.StatusCode == HttpStatusCode.Forbidden
                    ? "GitHub is limiting requests from this network right now. Try again in an hour."
                    : $"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.";
                return Failed(reason);
            }

            await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            JsonElement root = json.RootElement;
            string? tag = root.TryGetProperty("tag_name", out JsonElement tagElement) ? tagElement.GetString() : null;
            string? htmlUrl = root.TryGetProperty("html_url", out JsonElement urlElement) ? urlElement.GetString() : null;

            if (!SemanticVersion.TryParse(tag, out SemanticVersion latest))
            {
                return Failed($"The latest release has an unexpected tag ({tag ?? "none"}).");
            }

            string releaseUrl = IsRepositoryPage(htmlUrl) ? htmlUrl! : ReleasesPageUrl;
            bool newer = !SemanticVersion.TryParse(_currentVersion, out SemanticVersion current) || latest.CompareTo(current) > 0;
            return new UpdateCheckResult(
                newer ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                _currentVersion,
                latest.ToString(),
                releaseUrl,
                Assets: ReadAssets(root));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed("GitHub didn't answer in time.");
        }
        catch (HttpRequestException ex)
        {
            return Failed($"Couldn't reach GitHub ({ex.Message}).");
        }
        catch (JsonException)
        {
            return Failed("GitHub sent a reply PredatorHelper couldn't read.");
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// The app runs elevated and opens this URL, so only pages of this repository on github.com
    /// are accepted; anything else falls back to the releases page.
    /// </summary>
    internal static bool IsRepositoryPage(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith(RepositoryPathPrefix, StringComparison.OrdinalIgnoreCase);

    private static List<ReleaseAsset> ReadAssets(JsonElement release)
    {
        var assets = new List<ReleaseAsset>();
        if (!release.TryGetProperty("assets", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            return assets;
        }

        foreach (JsonElement item in list.EnumerateArray())
        {
            string? name = item.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
            string? url = item.TryGetProperty("browser_download_url", out JsonElement u) ? u.GetString() : null;
            long size = item.TryGetProperty("size", out JsonElement s) && s.TryGetInt64(out long value) ? value : 0;
            if (!string.IsNullOrWhiteSpace(name) && IsRepositoryPage(url))
            {
                assets.Add(new ReleaseAsset(name, url!, size));
            }
        }

        return assets;
    }

    private UpdateCheckResult Failed(string error) =>
        new(UpdateCheckStatus.Failed, _currentVersion, null, ReleasesPageUrl, error);

    private static string StripBuildMetadata(string version)
    {
        string value = version.Trim();
        int plus = value.IndexOf('+');
        return plus < 0 ? value : value[..plus];
    }

    private static ProductInfoHeaderValue BuildUserAgent(string version)
    {
        try
        {
            return new ProductInfoHeaderValue("PredatorHelper", version);
        }
        catch (FormatException)
        {
            return new ProductInfoHeaderValue("PredatorHelper", "0");
        }
    }
}

/// <summary>Minimal SemVer 2.0 version (major.minor.patch[-prerelease][+build]) with precedence ordering.</summary>
public readonly record struct SemanticVersion(int Major, int Minor, int Patch, string Prerelease) : IComparable<SemanticVersion>
{
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        int plus = value.IndexOf('+');
        if (plus >= 0)
        {
            value = value[..plus];
        }

        string prerelease = string.Empty;
        int dash = value.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..];
            value = value[..dash];
            if (prerelease.Length == 0 || prerelease.Split('.').Any(part => part.Length == 0))
            {
                return false;
            }
        }

        string[] parts = value.Split('.');
        if (parts.Length != 3 ||
            !TryParseNumber(parts[0], out int major) ||
            !TryParseNumber(parts[1], out int minor) ||
            !TryParseNumber(parts[2], out int patch))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, prerelease);
        return true;
    }

    public int CompareTo(SemanticVersion other)
    {
        int result = Major.CompareTo(other.Major);
        if (result == 0)
        {
            result = Minor.CompareTo(other.Minor);
        }

        if (result == 0)
        {
            result = Patch.CompareTo(other.Patch);
        }

        if (result != 0)
        {
            return result;
        }

        // A release outranks any pre-release of the same version (1.0.0 > 1.0.0-dev).
        bool thisRelease = Prerelease.Length == 0;
        bool otherRelease = other.Prerelease.Length == 0;
        if (thisRelease || otherRelease)
        {
            return thisRelease == otherRelease ? 0 : thisRelease ? 1 : -1;
        }

        string[] mine = Prerelease.Split('.');
        string[] theirs = other.Prerelease.Split('.');
        for (int i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            bool mineNumeric = TryParseNumber(mine[i], out int mineNumber);
            bool theirsNumeric = TryParseNumber(theirs[i], out int theirsNumber);
            int part = (mineNumeric, theirsNumeric) switch
            {
                (true, true) => mineNumber.CompareTo(theirsNumber),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(mine[i], theirs[i]),
            };

            if (part != 0)
            {
                return Math.Sign(part);
            }
        }

        return mine.Length.CompareTo(theirs.Length);
    }

    public override string ToString() =>
        Prerelease.Length == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{Prerelease}";

    private static bool TryParseNumber(string text, out int number) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number);
}
