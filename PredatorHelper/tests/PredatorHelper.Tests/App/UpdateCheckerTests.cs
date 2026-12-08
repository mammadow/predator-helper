using System.Net;
using System.Net.Http;
using System.Text;
using PredatorHelper.App.Services;

namespace PredatorHelper.Tests.App;

public sealed class UpdateCheckerTests
{
    private const string ReleaseUrl = "https://github.com/mammadow/predator-helper/releases/tag/v1.2.0";

    [Theory]
    [InlineData("1.2.0", "1.1.9", 1)]
    [InlineData("1.10.0", "1.9.0", 1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("v1.0.0", "1.0.0", 0)]
    [InlineData("1.0.0+abc", "1.0.0+def", 0)]
    [InlineData("1.0.0", "1.0.0-dev", 1)]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.1", 1)]
    [InlineData("1.0.0-beta.10", "1.0.0-beta.2", 1)]
    [InlineData("1.0.0-beta", "1.0.0-alpha", 1)]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha", 1)]
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1", 1)]
    public void SemanticVersion_FollowsSemVerPrecedence(string higherOrEqual, string lower, int expectedSign)
    {
        Assert.True(SemanticVersion.TryParse(higherOrEqual, out SemanticVersion a));
        Assert.True(SemanticVersion.TryParse(lower, out SemanticVersion b));
        Assert.Equal(expectedSign, Math.Sign(a.CompareTo(b)));
        Assert.Equal(-expectedSign, Math.Sign(b.CompareTo(a)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("1.-2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-beta..1")]
    public void SemanticVersion_RejectsMalformedVersions(string? text)
    {
        Assert.False(SemanticVersion.TryParse(text, out _));
    }

    [Fact]
    public async Task CheckAsync_NewerRelease_ReportsUpdateWithReleasePage()
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v1.2.0", ReleaseUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.1.0+3b5ef8b");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.0", result.LatestVersion);
        Assert.Equal("1.1.0", result.CurrentVersion);
        Assert.Equal(ReleaseUrl, result.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsync_SameVersion_IsUpToDate()
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v1.2.0", ReleaseUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.2.0");

        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync()).Status);
    }

    [Fact]
    public async Task CheckAsync_DevBuildOfReleasedVersion_OffersTheRelease()
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v1.2.0", ReleaseUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.2.0-dev+3b5ef8b");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, (await checker.CheckAsync()).Status);
    }

    [Fact]
    public async Task CheckAsync_NewerLocalBuild_IsUpToDate()
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v1.2.0", ReleaseUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.3.0-dev");

        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync()).Status);
    }

    [Fact]
    public async Task CheckAsync_NoPublishedRelease_ReportsNoReleases()
    {
        var handler = new StubHandler(HttpStatusCode.NotFound, "{\"message\":\"Not Found\"}");
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0-dev");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.NoReleases, result.Status);
        Assert.Equal(UpdateChecker.ReleasesPageUrl, result.ReleaseUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "limiting")]
    [InlineData(HttpStatusCode.InternalServerError, "500")]
    public async Task CheckAsync_ErrorStatus_FailsWithReason(HttpStatusCode status, string expectedText)
    {
        var handler = new StubHandler(status, "{}");
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains(expectedText, result.Error);
        Assert.Equal(UpdateChecker.ReleasesPageUrl, result.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsync_NetworkError_Fails()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("No such host is known."));
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("No such host", result.Error);
    }

    [Fact]
    public async Task CheckAsync_Timeout_Fails()
    {
        var handler = new StubHandler(_ => throw new TaskCanceledException("timed out"));
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("in time", result.Error);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"tag_name\":\"nightly\"}")]
    [InlineData("{}")]
    public async Task CheckAsync_UnexpectedReply_Fails(string body)
    {
        var handler = new StubHandler(HttpStatusCode.OK, body);
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0");

        Assert.Equal(UpdateCheckStatus.Failed, (await checker.CheckAsync()).Status);
    }

    [Theory]
    [InlineData("https://evil.example.com/mammadow/predator-helper/releases/tag/v9.0.0")]
    [InlineData("http://github.com/mammadow/predator-helper/releases/tag/v9.0.0")]
    [InlineData("https://github.com/someone-else/predator-helper/releases/tag/v9.0.0")]
    [InlineData("https://github.com.evil.example/mammadow/predator-helper/releases")]
    [InlineData("https://user@github.com/mammadow/predator-helper/releases")]
    [InlineData("https://github.com:8443/mammadow/predator-helper/releases")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    public async Task CheckAsync_UntrustedReleaseLink_FallsBackToReleasesPage(string htmlUrl)
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v9.0.0", htmlUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0");

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(UpdateChecker.ReleasesPageUrl, result.ReleaseUrl);
    }

    [Fact]
    public async Task CheckAsync_SendsOnlyAnIdentifyingUserAgent()
    {
        var handler = new StubHandler(HttpStatusCode.OK, ReleaseJson("v1.0.0", ReleaseUrl));
        using var checker = new UpdateChecker(handler, currentVersion: "1.0.0-dev+3b5ef8b");

        _ = await checker.CheckAsync();

        HttpRequestMessage request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.github.com/repos/mammadow/predator-helper/releases/latest", request.RequestUri!.AbsoluteUri);
        Assert.Equal("PredatorHelper/1.0.0-dev", request.Headers.UserAgent.ToString());
        Assert.Null(request.Headers.Authorization);
    }

    private static string ReleaseJson(string tag, string htmlUrl) =>
        $"{{\"tag_name\":\"{tag}\",\"html_url\":\"{htmlUrl}\",\"name\":\"PredatorHelper\"}}";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(HttpStatusCode status, string body)
            : this(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") })
        {
        }

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }
}
