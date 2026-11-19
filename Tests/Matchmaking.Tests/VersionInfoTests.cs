using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// exvs2-lobbies 2026-11-19: version reporting (server version in /status + /players, client + game version per
// player). Fake data only.
public class VersionInfoTests
{
    [Fact]
    public void BuildVersionIsSemverPlusOptionalShortCommit()
    {
        Assert.StartsWith(BuildInfo.SemVer, BuildInfo.Version);
        var rest = BuildInfo.Version[BuildInfo.SemVer.Length..];
        Assert.True(rest.Length == 0 || (rest.Length == 8 && rest[0] == '+' && rest[1..].All(Uri.IsHexDigit)), BuildInfo.Version);
        Assert.Equal("server-infinite/" + BuildInfo.Version, BuildInfo.ClientVersion);
        Assert.Equal(BuildInfo.Version, MatchmakerStatus.BuiltInVersion);
    }

    [Theory]
    [InlineData("0f850d1e3ad8c1b25e0bb20c48d34d1c62f7c7a1", "0f850d1")]
    [InlineData("0F850D1", "0f850d1")]
    [InlineData("abc", "")]
    [InlineData("not-a-sha", "")]
    [InlineData(null, "")]
    public void ShortCommit(string? input, string expected) => Assert.Equal(expected, BuildInfo.ShortCommit(input));

    [Fact]
    public void ReadCommitPrefersTheAssemblyThenTheBuildCommitFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bc-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal("", BuildInfo.ReadCommit("0.7.0", dir));
            File.WriteAllText(Path.Combine(dir, "BUILD_COMMIT"), "e2715a0\n");
            Assert.Equal("0f850d1", BuildInfo.ReadCommit("0.7.0+0f850d1e3ad8c1b25e0bb20c48d34d1c62f7c7a1", dir));
            Assert.Equal("e2715a0", BuildInfo.ReadCommit("0.7.0", dir));
            Assert.Equal("e2715a0", BuildInfo.ReadCommit(null, dir));
            Assert.Equal("", BuildInfo.ReadCommit(null, null));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("exvs2-client/0.1.0+abc1234", "exvs2-client/0.1.0+abc1234")]
    [InlineData("  v29 ", "v29")]
    [InlineData("v29<script>", "v29script")]
    [InlineData("1.2.3 (beta)", "1.2.3beta")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("<>!!", null)]
    [InlineData(null, null)]
    public void CleanVersionKeepsOnlySafeCharacters(string? input, string? expected) => Assert.Equal(expected, BuildInfo.CleanVersion(input));

    [Fact]
    public void CleanVersionCapsLength()
    {
        var v = BuildInfo.CleanVersion(new string('a', 200));
        Assert.Equal(BuildInfo.MaxVersionLength, v!.Length);
    }

    [Fact]
    public void StatusReplyCarriesTheBuildVersionUnlessConfigured()
    {
        var st = new MatchmakerStatus(_ => new Matchmaker.StatusCounts(1, 0, 0, 0), () => 0, version: "");
        Assert.Equal(BuildInfo.Version, st.Get().Version);
        var custom = new MatchmakerStatus(_ => new Matchmaker.StatusCounts(1, 0, 0, 0), () => 0, version: "custom-1");
        Assert.Equal("custom-1", custom.Get().Version);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(st.Get()));
        Assert.Equal(BuildInfo.Version, doc.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public void PresenceVersionsShowOnThePlayerListAndMissingOnesAreUnknown()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "New", ClientVersion = "exvs2-client/0.1.0+abc1234", GameVersion = "v29" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Old" }, 1); // an older card server: no versions
        store.Upsert(new PresenceReport { PilotId = 1000003, Name = "Junk", ClientVersion = "<b>", GameVersion = "   " }, 1);
        var list = store.Build(new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "test", 5, DateTime.UtcNow);
        var n = list.Players.Single(p => p.Name == "New");
        Assert.Equal("exvs2-client/0.1.0+abc1234", n.ClientVersion);
        Assert.Equal("v29", n.GameVersion);
        var o = list.Players.Single(p => p.Name == "Old");
        Assert.Equal("unknown", o.ClientVersion);
        Assert.Equal("unknown", o.GameVersion);
        var j = list.Players.Single(p => p.Name == "Junk");
        Assert.Equal("b", j.ClientVersion);
        Assert.Equal("unknown", j.GameVersion);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(list));
        var rows = doc.RootElement.GetProperty("players").EnumerateArray().ToList();
        Assert.Contains(rows, r => r.GetProperty("clientVersion").GetString() == "exvs2-client/0.1.0+abc1234" && r.GetProperty("gameVersion").GetString() == "v29");
        Assert.All(rows, r => Assert.True(r.TryGetProperty("clientVersion", out _) && r.TryGetProperty("gameVersion", out _)));
    }

    [Fact]
    public void ALaterReportWithoutVersionsKeepsTheLastKnownOnes()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "A", ClientVersion = "exvs2-client/0.1.0", GameVersion = "v29" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "A" }, 2);
        var list = store.Build(new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>(), 3, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal("exvs2-client/0.1.0", list.Players[0].ClientVersion);
        Assert.Equal("v29", list.Players[0].GameVersion);
    }

    [Fact]
    public void LiveCabinetWithoutPresenceShowsUnknownVersions()
    {
        var store = new PlayerPresenceStore();
        var live = new[] { new LiveCabinet(0, "searching", "mix-match", 0) };
        var list = store.Build(new Matchmaker.StatusCounts(1, 1, 0, 0), live, 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal("unknown", list.Players[0].ClientVersion);
        Assert.Equal("unknown", list.Players[0].GameVersion);
    }

    [Fact]
    public void PresenceJsonFromAnOldCardServerStillBinds()
    {
        var r = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"name":"x","connection":"wired"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(r.ClientVersion);
        Assert.Null(r.GameVersion);
        var n = JsonSerializer.Deserialize<PresenceReport>("""{"pilotId":5,"clientVersion":"exvs2-client/0.1.0","gameVersion":"v29"}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("exvs2-client/0.1.0", n.ClientVersion);
        Assert.Equal("v29", n.GameVersion);
    }
}
