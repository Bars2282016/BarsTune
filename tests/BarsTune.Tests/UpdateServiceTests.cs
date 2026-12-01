using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>Проверка обновлений: сравнение версий и защита от чужой ссылки.</summary>
public sealed class UpdateServiceTests
{
    private const string ReleaseUrl = "https://github.com/Bars2282016/BarsTune/releases/tag/v0.3.0";

    [Fact]
    public void NewerReleaseIsOffered()
    {
        var update = UpdateService.FindNewer("0.2.1", "v0.3.0", ReleaseUrl, "BarsTune 0.3.0");

        Assert.NotNull(update);
        Assert.Equal(new Version(0, 3, 0), update!.Version);
        Assert.Equal(ReleaseUrl, update.Url);
    }

    [Theory]
    [InlineData("v0.2.1")]
    [InlineData("v0.2.0")]
    [InlineData("v0.1.9")]
    public void SameOrOlderReleaseIsNotOffered(string tag)
    {
        Assert.Null(UpdateService.FindNewer("0.2.1", tag, ReleaseUrl, "BarsTune"));
    }

    [Theory]
    [InlineData("not-a-version")]
    [InlineData("")]
    [InlineData("v")]
    public void BrokenTagIsIgnored(string tag)
    {
        Assert.Null(UpdateService.FindNewer("0.2.1", tag, ReleaseUrl, "BarsTune"));
    }

    [Fact]
    public void ForeignLinkIsIgnored()
    {
        var update = UpdateService.FindNewer(
            "0.2.1", "v0.3.0", "https://evil.example/BarsTune.exe", "BarsTune 0.3.0");

        Assert.Null(update);
    }

    [Fact]
    public void InsecureLinkIsIgnored()
    {
        var update = UpdateService.FindNewer(
            "0.2.1", "v0.3.0", "http://github.com/Bars2282016/BarsTune/releases/tag/v0.3.0", "BarsTune");

        Assert.Null(update);
    }

    [Fact]
    public void LinkToAnotherRepositoryIsIgnored()
    {
        var update = UpdateService.FindNewer(
            "0.2.1", "v0.3.0", "https://github.com/someone/Other/releases/tag/v0.3.0", "Other");

        Assert.Null(update);
    }
}
