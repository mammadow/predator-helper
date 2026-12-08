using PredatorHelper.App.Infrastructure;

namespace PredatorHelper.Tests.App;

public sealed class AppInfoTests
{
    [Theory]
    [InlineData("1.2.0", "1.2.0")]
    [InlineData("1.2.0-dev", "1.2.0-dev")]
    [InlineData("1.2.0+3b5ef8b0c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f6", "1.2.0 (3b5ef8b)")]
    [InlineData("1.2.0-dev+abc12", "1.2.0-dev (abc12)")]
    [InlineData("1.2.0+", "1.2.0")]
    [InlineData(" 1.2.0 ", "1.2.0")]
    public void FormatDisplayVersion_ShortensCommitMetadata(string informational, string expected)
    {
        Assert.Equal(expected, AppInfo.FormatDisplayVersion(informational));
    }

    [Fact]
    public void DisplayVersion_ComesFromTheBuild()
    {
        Assert.False(string.IsNullOrWhiteSpace(AppInfo.InformationalVersion));
        Assert.StartsWith(AppInfo.DisplayVersion.Split(' ')[0], AppInfo.InformationalVersion);
        Assert.Matches(@"^\d+\.\d+\.\d+", AppInfo.DisplayVersion);
    }
}
