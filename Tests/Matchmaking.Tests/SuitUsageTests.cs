using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>2026-12-13: suit and burst usage on the matchmaker (counts summed over the cards' snapshots, GET /leaderboard/usage).</summary>
public class SuitUsageTests
{
    private DateTime _now = new(2026, 12, 13, 20, 0, 0, DateTimeKind.Utc);
    private long NowMs => new DateTimeOffset(_now).ToUnixTimeMilliseconds();
    private LeaderboardStore Store(string? path = null) => new(path) { UtcNow = () => _now, MinMatches = 5, MinSubmitInterval = TimeSpan.Zero };
    private static string Key(int i) => i.ToString("x").PadLeft(32, '0');

    private static LeaderboardEntryIn Card(int i, long[][]? suits, long[][]? bursts, string name = "") => new()
    {
        Key = Key(i), Name = string.IsNullOrEmpty(name) ? "P" + i : name,
        Mix = new LeaderboardStats { Wins = 3, Losses = 3 },
        Usage = suits is null && bursts is null ? null : new LeaderboardUsageIn { Suits = suits?.ToList(), Bursts = bursts?.ToList() },
    };

    private LeaderboardSubmission Sub(uint server, params LeaderboardEntryIn[] e) => new() { ServerId = server, GeneratedUnixMs = NowMs, Entries = e.ToList() };

    private LeaderboardStore ThreeCards(LeaderboardStore s)
    {
        Assert.True(s.Submit(Sub(1,
            Card(1, new[] { new long[] { 10, 4, 3 }, new long[] { 20, 2, 0 } }, new[] { new long[] { 1, 6, 3 } }),
            Card(2, new[] { new long[] { 10, 6, 3 } }, new[] { new long[] { 1, 4, 2 }, new long[] { 2, 2, 1 } }),
            Card(3, new[] { new long[] { 30, 1, 1 } }, new[] { new long[] { 0, 1, 1 } }))).Ok);
        return s;
    }

    [Fact]
    public void SumsSuitsAndBurstsAcrossCards()
    {
        var u = ThreeCards(Store()).Usage();
        Assert.True(u.Available);
        Assert.Equal(3, u.Cards);
        Assert.Equal(13, u.Battles);   // bursts: 6 + 4 + 2 + 1
        Assert.Equal(new uint[] { 10, 20, 30 }, u.Suits.Select(x => x.Id));
        Assert.Equal(10, u.Suits[0].Battles);
        Assert.Equal(6, u.Suits[0].Wins);
        Assert.Equal(60.0, u.Suits[0].WinRate);
        Assert.Equal(new uint[] { 1, 2, 0 }, u.Bursts.Select(x => x.Id));
        Assert.Equal(10, u.Bursts[0].Battles);
        Assert.Equal(5, u.Bursts[0].Wins);
    }

    [Fact]
    public void FewerThanTheMinimumCardsShowsNothing()
    {
        var s = Store();
        s.Submit(Sub(1, Card(1, new[] { new long[] { 10, 4, 3 } }, null), Card(2, new[] { new long[] { 10, 6, 3 } }, null)));
        var u = s.Usage();
        Assert.False(u.Available);
        Assert.Equal(0, u.Cards);
        Assert.Empty(u.Suits);
        Assert.False(string.IsNullOrWhiteSpace(u.Reason));
        s.UsageMinCards = 2;
        Assert.True(s.Usage().Available);
    }

    [Fact]
    public void NoUsageSentIsNotCountedAndOldClientsStillSubmit()
    {
        var s = ThreeCards(Store());
        Assert.True(s.Submit(Sub(2, Card(4, null, null))).Ok);
        Assert.Equal(3, s.Usage().Cards);
        Assert.Equal(4, s.Count);
    }

    [Fact]
    public void RowsAreCleanedAndCapped()
    {
        var s = Store(); s.UsageMinCards = 1;
        var junk = new[] { new long[] { 0, 5, 5 }, new long[] { 100_000, 5, 5 }, new long[] { 10, -4, 2 }, new long[] { 11, 5 }, new long[] { 12, 9, 50 }, new long[] { 12, 1, 1 }, new long[] { 13, 99_999_999, 0 } };
        s.Submit(Sub(1, Card(1, junk, new[] { new long[] { 9, 3, 1 }, new long[] { 2, 3, 1 } })));
        var u = s.Usage();
        Assert.Equal(new uint[] { 13, 12 }, u.Suits.Select(x => x.Id));   // ids 0, 100000, a negative count and a short row are dropped; a repeated id keeps the first
        Assert.Equal(10_000_000, u.Suits[0].Battles);
        Assert.Equal(9, u.Suits[1].Wins);                                 // wins never above battles
        Assert.Equal(new uint[] { 2 }, u.Bursts.Select(x => x.Id));       // burst type 9 is not a burst type
        var many = Enumerable.Range(1, 900).Select(i => new long[] { i, 1, 0 }).ToArray();
        var s2 = Store(); s2.UsageMinCards = 1;
        s2.Submit(Sub(1, Card(1, many, null)));
        Assert.Equal(LeaderboardStore.MaxUsageSuits, s2.Usage().Suits.Count);
    }

    [Fact]
    public void ACardUnderTwoServerIdsCountsOnce_AndStaleCardsAreLeftOut()
    {
        var s = ThreeCards(Store());
        s.Submit(Sub(2, Card(1, new[] { new long[] { 10, 4, 3 } }, new[] { new long[] { 1, 4, 3 } })));   // same card key under another server id
        var u = s.Usage();
        Assert.Equal(3, u.Cards);
        Assert.Equal(13, u.Battles);   // the larger record of card 1 (6 battles) is the one counted
        _now = _now.AddDays(31);
        s.EntryTtl = null;
        s.UsageMaxAge = TimeSpan.FromDays(30);
        Assert.False(s.Usage().Available);
        s.UsageMaxAge = null;
        Assert.True(s.Usage().Available);
    }

    [Fact]
    public void HiddenCardsCountButNothingNamesThem_AndTheStateFileKeepsUsage()
    {
        var path = Path.Combine(Path.GetTempPath(), "usage-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var s = Store(path);
            var hidden = Card(1, new[] { new long[] { 10, 4, 3 } }, new[] { new long[] { 1, 4, 3 } }, "SECRET-NAME");
            hidden.Hidden = true;
            s.Submit(Sub(1, hidden, Card(2, new[] { new long[] { 10, 6, 3 } }, new[] { new long[] { 1, 6, 3 } }), Card(3, new[] { new long[] { 10, 1, 1 } }, new[] { new long[] { 1, 1, 1 } })));
            var again = Store(path);   // loaded from the state file
            var u = again.Usage();
            Assert.True(u.Available);
            Assert.Equal(11, u.Battles);
            var json = JsonSerializer.Serialize(u, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.DoesNotContain("SECRET-NAME", json);
            Assert.DoesNotContain(Key(1), json);
            Assert.DoesNotContain("p1-", json);
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    [Fact]
    public void ASnapshotWithUsageRowsParsesFromJson()
    {
        const string body = "{\"serverId\":1,\"generatedUnixMs\":0,\"full\":true,\"entries\":[{\"key\":\"00000000000000000000000000000001\",\"name\":\"A\",\"mix\":{\"wins\":3,\"losses\":3},\"usage\":{\"suits\":[[10,4,3]],\"bursts\":[[1,4,3]]}}]}";
        var sub = JsonSerializer.Deserialize<LeaderboardSubmission>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.NotNull(sub);
        sub!.GeneratedUnixMs = NowMs;
        var s = Store(); s.UsageMinCards = 1;
        Assert.True(s.Submit(sub).Ok);
        Assert.Equal(4, s.Usage().Suits[0].Battles);
    }
}
