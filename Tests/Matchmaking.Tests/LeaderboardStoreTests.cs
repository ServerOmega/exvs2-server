using System.Net;
using ServerInfinite.Lobbies;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>exvs2-lobbies 2026-11-16: global leaderboard store on the matchmaker (/tag/leaderboard) and its access rule.</summary>
public class LeaderboardStoreTests
{
    private DateTime _now = new(2026, 11, 16, 20, 0, 0, DateTimeKind.Utc);
    private long NowMs => new DateTimeOffset(_now).ToUnixTimeMilliseconds();

    private LeaderboardStore Store(string? path = null) => new(path)
    {
        UtcNow = () => _now,
        MinMatches = 5,
        MinSubmitInterval = TimeSpan.FromSeconds(20),
    };

    private static string Key(int i) => i.ToString("x").PadLeft(32, '0');

    private static LeaderboardEntryIn Mix(int i, string name, uint w, uint l, uint suit = 0) =>
        new() { Key = Key(i), Name = name, Mix = new LeaderboardStats { Wins = w, Losses = l, TopSuitId = suit } };

    private static LeaderboardEntryIn Cls(int i, string name, uint cls, float rate, uint w, uint l, bool team = false)
    {
        var s = new LeaderboardStats { Wins = w, Losses = l, ClassId = cls, Rate = rate, Grade = 5 };
        return team ? new() { Key = Key(i), Name = name, ClassTeam = s } : new() { Key = Key(i), Name = name, ClassSolo = s };
    }

    private LeaderboardSubmission Sub(uint server, params LeaderboardEntryIn[] e) =>
        new() { ServerId = server, GeneratedUnixMs = NowMs, Entries = e.ToList() };

    [Fact]
    public void ClassBoardRanksByClassThenRate()
    {
        var s = Store();
        Assert.True(s.Submit(Sub(1, Cls(1, "LOW", 1, 1700, 9, 1), Cls(2, "ACE", 3, 1400, 5, 5), Cls(3, "ACE2", 3, 1600, 3, 7))).Ok);
        var b = s.Board("class-solo");
        Assert.Equal(new[] { "ACE2", "ACE", "LOW" }, b.Rows.Select(r => r.Name));
        Assert.Equal(new[] { 1, 2, 3 }, b.Rows.Select(r => r.Rank));
        Assert.Equal(3u, b.Rows[0].ClassId);
        Assert.Equal(1600f, b.Rows[0].Rate);
        Assert.Equal(30.0, b.Rows[0].WinRate);
        Assert.Empty(s.Board("class-team").Rows);
    }

    [Fact]
    public void MixBoardUsesWilsonSoSmallSamplesDoNotTopTheBoard()
    {
        var s = Store();
        s.Submit(Sub(1, Mix(1, "NINE-ONE", 9, 1), Mix(2, "BIG", 45, 5), Mix(3, "FIVE-ZERO", 5, 0), Mix(4, "LOSER", 1, 9)));
        var names = s.Board("mix").Rows.Select(r => r.Name).ToList();
        Assert.Equal(new[] { "BIG", "NINE-ONE", "FIVE-ZERO", "LOSER" }, names);
        Assert.True(LeaderboardStore.Wilson(45, 50) > LeaderboardStore.Wilson(9, 10));
        Assert.Equal(0, LeaderboardStore.Wilson(0, 0));
    }

    [Fact]
    public void MinimumMatchesAndRowLimit()
    {
        var s = Store();
        s.Submit(Sub(1, Mix(1, "FOUR", 4, 0), Mix(2, "FIVE", 3, 2), Mix(3, "SIX", 3, 3)));
        var b = s.Board("mix");
        Assert.Equal(2, b.Ranked);
        Assert.DoesNotContain(b.Rows, r => r.Name == "FOUR");
        Assert.Single(s.Board("mix", limit: 1).Rows);
        Assert.Equal(5, b.MinMatches);
    }

    [Fact]
    public void StaleSnapshotsAreIgnored()
    {
        var s = Store();
        var first = Sub(1, Mix(1, "A", 5, 0));
        Assert.True(s.Submit(first).Ok);
        _now = _now.AddMinutes(1);
        var older = Sub(1, Mix(1, "A", 0, 9));
        older.GeneratedUnixMs = first.GeneratedUnixMs; // same time = not newer
        var r = s.Submit(older);
        Assert.True(r.Ok);
        Assert.True(r.Stale);
        Assert.Equal(5u, s.Board("mix").Rows.Single().Wins);

        var ancient = Sub(2, Mix(2, "OLD", 5, 0));
        ancient.GeneratedUnixMs = NowMs - (long)TimeSpan.FromHours(25).TotalMilliseconds;
        Assert.True(s.Submit(ancient).Stale);
        Assert.Single(s.Board("mix").Rows);
    }

    [Fact]
    public void FutureSnapshotsAndBadInputAreRefused()
    {
        var s = Store();
        var future = Sub(1, Mix(1, "A", 5, 0));
        future.GeneratedUnixMs = NowMs + (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        Assert.Equal(400, s.Submit(future).Status);
        Assert.Equal(400, s.Submit(null).Status);
        Assert.Equal(400, s.Submit(new LeaderboardSubmission { ServerId = 0, GeneratedUnixMs = NowMs }).Status);
        Assert.Equal(400, s.Submit(new LeaderboardSubmission { ServerId = 1, GeneratedUnixMs = 0 }).Status);
        s.MaxEntriesPerSubmit = 2;
        Assert.Equal(400, s.Submit(Sub(1, Mix(1, "A", 5, 0), Mix(2, "B", 5, 0), Mix(3, "C", 5, 0))).Status);
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void BadKeysAndDuplicatesAreRejectedPerRow()
    {
        var s = Store();
        var r = s.Submit(Sub(1,
            new LeaderboardEntryIn { Key = "NOT-HEX!", Name = "X", Mix = new() { Wins = 5 } },
            new LeaderboardEntryIn { Key = "abc", Name = "SHORT", Mix = new() { Wins = 5 } },
            Mix(1, "OK", 5, 0),
            Mix(1, "DUP", 9, 0)));
        Assert.Equal(1, r.Accepted);
        Assert.Equal(3, r.Rejected);
        Assert.Equal("OK", s.Board("mix").Rows.Single().Name);
    }

    [Fact]
    public void FullSnapshotReplacesTheServersRowsOnly()
    {
        var s = Store();
        s.Submit(Sub(1, Mix(1, "A", 5, 0), Mix(2, "B", 5, 0)));
        s.Submit(Sub(2, Mix(1, "OTHER-SERVER-SAME-KEY", 5, 0)));
        _now = _now.AddMinutes(1);
        var r = s.Submit(Sub(1, Mix(2, "B", 6, 0)));
        Assert.Equal(1, r.Removed);
        var names = s.Board("mix").Rows.Select(x => x.Name).ToHashSet();
        Assert.Equal(new HashSet<string?> { "B", "OTHER-SERVER-SAME-KEY" }, names);

        _now = _now.AddMinutes(1);
        var partial = Sub(1, Mix(3, "C", 5, 0));
        partial.Full = false;
        Assert.Equal(0, s.Submit(partial).Removed);
        Assert.Equal(3, s.Board("mix").Ranked);
    }

    [Fact]
    public void OneSnapshotPerServerPerInterval()
    {
        var s = Store();
        Assert.True(s.Submit(Sub(1, Mix(1, "A", 5, 0))).Ok);
        _now = _now.AddSeconds(5);
        var r = s.Submit(Sub(1, Mix(1, "A", 6, 0)));
        Assert.Equal(429, r.Status);
        Assert.True(s.Submit(Sub(2, Mix(1, "B", 5, 0))).Ok); // other servers are not affected
        _now = _now.AddSeconds(20);
        Assert.True(s.Submit(Sub(1, Mix(1, "A", 6, 0))).Ok);
        Assert.Equal(6u, s.Board("mix").Rows.Single(x => x.Name == "A").Wins);
    }

    [Fact]
    public void CapsOnRowsAndServers()
    {
        var s = Store();
        s.MaxEntriesPerServer = 2;
        s.MaxServers = 2;
        var r = s.Submit(Sub(1, Mix(1, "A", 5, 0), Mix(2, "B", 5, 0), Mix(3, "C", 5, 0)));
        Assert.Equal(2, r.Accepted);
        Assert.Equal(1, r.Rejected);
        Assert.True(s.Submit(Sub(2, Mix(1, "D", 5, 0))).Ok);
        Assert.Equal(507, s.Submit(Sub(3, Mix(1, "E", 5, 0))).Status);
        s.MaxTotalEntries = 3;
        _now = _now.AddMinutes(1);
        Assert.Equal(0, s.Submit(new LeaderboardSubmission { ServerId = 2, GeneratedUnixMs = NowMs, Full = false,
            Entries = { Mix(9, "F", 5, 0) } }).Accepted);
    }

    [Fact]
    public void NamesAreShownEvenWhenMarkedHiddenAndCleaned()
    {
        var s = Store();
        s.Submit(Sub(1,
            new LeaderboardEntryIn { Key = Key(1), Name = "SECRET NAME", Hidden = true, Mix = new() { Wins = 5 } },
            new LeaderboardEntryIn { Key = Key(2), Name = "  " + new string('Z', 80) + "\u0007", Mix = new() { Wins = 5 } },
            new LeaderboardEntryIn { Key = Key(3), Name = "WEIRD", ClassSolo = new() { Wins = 5, ClassId = 99, Grade = 50, Rate = float.NaN } }));
        var mix = s.Board("mix").Rows;
        // [2026-12-13 show names] a row sent as hidden with a name keeps and shows that name
        Assert.DoesNotContain(mix, r => r.Hidden);
        Assert.Equal("SECRET NAME", mix.Single(r => r.Name == "SECRET NAME").Name);
        Assert.Equal(LeaderboardStore.MaxNameLength, mix.Single(r => r.Name != "SECRET NAME").Name!.Length);
        var weird = s.Board("class-solo").Rows.Single();
        Assert.Equal(0u, weird.ClassId);
        Assert.Equal(0u, weird.Grade);
        Assert.Equal(0f, weird.Rate);
    }

    [Fact]
    public void PersistsWithoutKeysInPublicRowsAndExpires()
    {
        var path = Path.Combine(Path.GetTempPath(), "lb-" + Guid.NewGuid().ToString("n") + ".json");
        try
        {
            var s = Store(path);
            s.EntryTtl = TimeSpan.FromDays(2);
            s.Submit(Sub(1, Mix(1, "A", 5, 0)));
            var reloaded = Store(path);
            reloaded.EntryTtl = TimeSpan.FromDays(2);
            var row = reloaded.Board("mix").Rows.Single();
            Assert.Equal("A", row.Name);
            var json = System.Text.Json.JsonSerializer.Serialize(reloaded.Board("mix"));
            Assert.DoesNotContain(Key(1), json);
            Assert.DoesNotContain("serverId", json, StringComparison.OrdinalIgnoreCase);

            // stale protection survives a restart
            Assert.True(reloaded.Submit(Sub(1, Mix(1, "A", 9, 0))).Stale);

            _now = _now.AddDays(3);
            Assert.Empty(reloaded.Board("mix").Rows);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SubmissionsOffAnswers404()
    {
        var s = Store();
        s.AcceptSubmissions = false;
        Assert.Equal(404, s.Submit(Sub(1, Mix(1, "A", 5, 0))).Status);
    }

    [Theory]
    [InlineData("class-solo", "class-solo")]
    [InlineData("CLASS_TEAM", "class-team")]
    [InlineData("mix", "mix")]
    [InlineData("free", "mix")]
    [InlineData("fes", null)]
    [InlineData(null, null)]
    public void BoardNames(string? input, string? expected) => Assert.Equal(expected, LeaderboardBoards.Normalize(input));

    [Fact]
    public void PublicLeaderboardPathOnlyWhenEnabled()
    {
        var internet = IPAddress.Parse("203.0.113.9");
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/leaderboard", internet));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/leaderboard", internet, null, publicLeaderboard: true));
        Assert.True(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/leaderboard/data", internet, null, publicLeaderboard: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/leaderboards", internet, null, publicLeaderboard: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.PublicMatchmaker, "/ui/leaderboard/board/mix", internet, null, publicLeaderboard: true));
        Assert.False(NetworkAccess.IsAllowed(AccessMode.LanOnly, "/leaderboard", internet, null, publicLeaderboard: true));
        Assert.True(NetworkAccess.IsLeaderboardPath("/leaderboard"));
        Assert.False(NetworkAccess.IsTagPath("/leaderboard"));
        Assert.True(NetworkAccess.IsTagPath("/tag/leaderboard/submit"));
    }

    [Fact]
    public void ProvisionalRowsShowUnderMinMatches_AndRankedRowsStayTheSame()
    {
        var s = Store();
        s.Submit(Sub(1, Mix(1, "FOUR", 4, 0), Mix(2, "FIVE", 3, 2), Mix(3, "SIX", 3, 3)));
        var b = s.Board("mix");
        Assert.True(b.ShowProvisional);
        Assert.Equal(2, b.Ranked);
        Assert.DoesNotContain(b.Rows, r => r.Name == "FOUR");
        Assert.Equal(1, b.ProvisionalCount);
        Assert.Equal(new[] { "FOUR" }, b.Provisional.Select(r => r.Name));
        Assert.Equal(4u, b.Provisional[0].Matches);
        s.ShowProvisional = false;
        var hidden = s.Board("mix");
        Assert.False(hidden.ShowProvisional);
        Assert.Empty(hidden.Provisional);
        Assert.Equal(2, hidden.Ranked);
    }

}
