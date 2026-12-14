using ServerInfinite.AutoUpdate;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-14] A release also carries Windows zips (and an ARM Linux archive) under one SHA256SUMS: the Linux updater
/// must pick exactly its own archive and never be confused by the others.</summary>
public sealed class ServerReleaseAssetsTests
{
    private const string Json = """
    [{ "tag_name": "v0.7.1", "prerelease": false, "draft": false, "html_url": "https://example.test/r", "assets": [
        { "name": "exvs2-server-linux-x64.tar.gz", "browser_download_url": "https://example.test/a", "size": 1 },
        { "name": "exvs2-server-linux-arm64.tar.gz", "browser_download_url": "https://example.test/b", "size": 1 },
        { "name": "exvs2-server-win-x64.zip", "browser_download_url": "https://example.test/c", "size": 1 },
        { "name": "exvs2-server-win-arm64.zip", "browser_download_url": "https://example.test/d", "size": 1 },
        { "name": "SHA256SUMS", "browser_download_url": "https://example.test/e", "size": 1 },
        { "name": "SHA256SUMS.sig", "browser_download_url": "https://example.test/f", "size": 1 } ] }]
    """;

    [Theory]
    [InlineData("linux-x64", "exvs2-server-linux-x64.tar.gz")]
    [InlineData("linux-arm64", "exvs2-server-linux-arm64.tar.gz")]
    public void LinuxUpdaterPicksOnlyItsOwnArchive(string rid, string expected)
    {
        var releases = ServerReleaseFeed.Parse(Json);
        var pick = ServerReleaseFeed.Pick(releases, "stable", ReleaseVersion.Parse("0.7.0"), rid);
        Assert.NotNull(pick);
        Assert.Equal(expected, ServerReleaseFeed.AssetFor(pick!, rid)!.Name);
    }

    [Theory]
    [InlineData("win-x64")]
    [InlineData("win-arm64")]
    public void WindowsZipsAreNeverAnUpdateTarget(string rid)
    {
        // the updater only runs on Linux (CurrentRid is null elsewhere); even if asked for a Windows rid it has no tar.gz to take
        var releases = ServerReleaseFeed.Parse(Json);
        Assert.Null(ServerReleaseFeed.Pick(releases, "stable", ReleaseVersion.Parse("0.7.0"), rid));
    }

    [Fact]
    public void WindowsOnlyOrExtraAssetsDoNotBreakTheLinuxPick()
    {
        const string noLinux = """
        [{ "tag_name": "v0.7.2", "assets": [
            { "name": "exvs2-server-win-x64.zip", "browser_download_url": "https://example.test/c", "size": 1 },
            { "name": "SHA256SUMS", "browser_download_url": "https://example.test/e", "size": 1 },
            { "name": "SHA256SUMS.sig", "browser_download_url": "https://example.test/f", "size": 1 } ] }]
        """;
        Assert.Null(ServerReleaseFeed.Pick(ServerReleaseFeed.Parse(noLinux), "stable", ReleaseVersion.Parse("0.7.1"), "linux-x64"));
    }
}
