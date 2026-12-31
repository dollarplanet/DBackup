using BackupManager.Contracts;
using Xunit;

namespace BackupManager.UnitTests;

public class AppVersionTests
{
    [Theory]
    [InlineData("0.1.0+abcdef123456", "0.1.0")]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("  2.0.0-beta+meta  ", "2.0.0-beta")]
    public void Format_StripsBuildMetadata(string input, string expected)
    {
        Assert.Equal(expected, AppVersion.Format(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+meta")]
    public void Format_ReturnsNull_WhenNoVersion(string? input)
    {
        Assert.Null(AppVersion.Format(input));
    }

    [Fact]
    public void GetDisplayVersion_ReturnsNonEmptyVersion()
    {
        var version = AppVersion.GetDisplayVersion(typeof(AppVersion).Assembly);

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain('+', version);
    }
}
