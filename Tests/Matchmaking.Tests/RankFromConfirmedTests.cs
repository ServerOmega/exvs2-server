using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-11-24 security audit M2] Class / grade / rate on the boards move only with confirmed matches.</summary>
public sealed class RankFromConfirmedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rank-tests-" + Guid.NewGuid().ToString("n"));
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;
    private const uint Srv = 2012;
    private const string K = "0123456789abcdef0123456789abcdef";
    private const string K2 = "fedcba9876543210fedcba9876543210";
    private const string B = LeaderboardBoards.ClassSolo;
    private uint _room = 1;

    public RankFromConfirmedTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private ConfirmedLeaderboard Ledger(bool rank = true) =>
        // local matches not gated: a card server's own claim counts at once (what the VPSes run today)
        new(Path.Combine(_root, "ledger.json"), new ConfirmedLeaderboard.Options { RequireCross = true, RequireLocal = false, RankFromConfirmed = rank, MaxLevelStepPerMatch = 2 }, () => _t0);

    private static LeaderboardStats S(uint w, uint l, uint cls, uint grade, float rate) => new() { Wins = w, Losses = l, ClassId = cls, Grade = grade, Rate = rate, TopSuitId = 9 };

    private void Win(ConfirmedLeaderboard l, string key = K) => l.NoteClaim(_room++, $"home/{Srv}000001", "win", new LeaderboardRowRef(Srv, key, B));

    [Fact]
    public void Grandfathered_KeepsTodaysRank_ThenClimbsOnlyWithConfirmedMatches()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(10, 10, 2, 5, 1600)) });
        // the card says Extreme 1 / 2500 with no new confirmed match: the boards keep today's numbers
        var p = l.Publish(Srv, K, B, S(10, 10, 4, 1, 2500))!;
        Assert.Equal((2u, 5u, 1600f), (p.ClassId, p.Grade, p.Rate));
        Win(l);
        p = l.Publish(Srv, K, B, S(11, 10, 4, 1, 2500))!;
        Assert.Equal((2u, 3u, 1700f), (p.ClassId, p.Grade, p.Rate));   // two grades and 100 rate for one confirmed match
        Assert.Equal(11u, p.Wins);
        Assert.Equal(9u, p.TopSuitId);
        // reading again without a new match doesn't move it
        p = l.Publish(Srv, K, B, S(11, 10, 4, 1, 2500))!;
        Assert.Equal((2u, 3u, 1700f), (p.ClassId, p.Grade, p.Rate));
    }

    [Fact]
    public void RealProgress_IsShownInFull_WhenWithinTheSteps()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(10, 10, 2, 5, 1600)) });
        Win(l);
        var p = l.Publish(Srv, K, B, S(11, 10, 2, 4, 1630))!;
        Assert.Equal((2u, 4u, 1630f), (p.ClassId, p.Grade, p.Rate));
    }

    [Fact]
    public void Drops_AreShownAtOnce()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(10, 10, 3, 2, 1900)) });
        var p = l.Publish(Srv, K, B, S(10, 10, 2, 9, 1700))!;
        Assert.Equal((2u, 9u, 1700f), (p.ClassId, p.Grade, p.Rate));
    }

    [Fact]
    public void NewCard_StartsAtTheBottom_AndClimbsPerConfirmedMatch()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(1, 0, 1, 10, 1500)) });   // gate on (some other card)
        Win(l, K2);
        var p = l.Publish(Srv, K2, B, S(1, 0, 4, 1, 3000))!;
        Assert.Equal((1u, 8u, 1600f), (p.ClassId, p.Grade, p.Rate));
        Win(l, K2); Win(l, K2);
        p = l.Publish(Srv, K2, B, S(3, 0, 4, 1, 3000))!;
        Assert.Equal((1u, 4u, 1800f), (p.ClassId, p.Grade, p.Rate));
    }

    [Fact]
    public void ClassNotReported_KeepsTheAcceptedRank()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(10, 10, 3, 2, 1900)) });
        var p = l.Publish(Srv, K, B, S(10, 10, 0, 0, 0))!;
        Assert.Equal((3u, 2u, 1900f), (p.ClassId, p.Grade, p.Rate));
        Win(l);
        p = l.Publish(Srv, K, B, S(11, 10, 3, 1, 1950))!;
        Assert.Equal((3u, 1u, 1950f), (p.ClassId, p.Grade, p.Rate));   // never reset to the bottom
    }

    [Fact]
    public void Off_ShowsTheCardsOwnNumbers()
    {
        var l = Ledger(rank: false);
        l.Activate(new[] { (Srv, K, B, S(10, 10, 2, 5, 1600)) });
        var p = l.Publish(Srv, K, B, S(10, 10, 4, 1, 2500))!;
        Assert.Equal((4u, 1u, 2500f), (p.ClassId, p.Grade, p.Rate));
    }

    [Fact]
    public void AcceptedRank_SurvivesARestart()
    {
        var l = Ledger();
        l.Activate(new[] { (Srv, K, B, S(10, 10, 2, 5, 1600)) });
        Win(l);
        l.Publish(Srv, K, B, S(11, 10, 4, 1, 2500));
        l.Expire();   // saves
        var again = Ledger();
        var p = again.Publish(Srv, K, B, S(11, 10, 4, 1, 2500))!;
        Assert.Equal((2u, 3u, 1700f), (p.ClassId, p.Grade, p.Rate));
    }

    [Theory]
    [InlineData(1u, 10u, 1)]
    [InlineData(1u, 1u, 10)]
    [InlineData(2u, 10u, 11)]
    [InlineData(4u, 1u, 40)]
    [InlineData(3u, 0u, 21)]
    [InlineData(0u, 5u, 0)]
    public void Levels(uint cls, uint grade, int level) => Assert.Equal(level, ConfirmedLeaderboard.LevelOf(cls, grade));
}
