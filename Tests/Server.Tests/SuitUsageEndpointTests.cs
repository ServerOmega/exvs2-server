using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>2026-12-13: GET /leaderboard/usage (public, counts only).</summary>
public sealed class SuitUsageEndpointTests
{
    private static LeaderboardStore Filled()
    {
        var s = new LeaderboardStore { MinSubmitInterval = TimeSpan.Zero };
        var entries = Enumerable.Range(1, 3).Select(i => new LeaderboardEntryIn
        {
            Key = i.ToString("x").PadLeft(32, '0'), Name = "NAME" + i, Mix = new LeaderboardStats { Wins = 3, Losses = 3 },
            Usage = new LeaderboardUsageIn { Suits = new() { new long[] { 10, 4, 2 } }, Bursts = new() { new long[] { 2, 4, 2 } } },
        }).ToList();
        Assert.True(s.Submit(new LeaderboardSubmission { ServerId = 1, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Entries = entries }).Ok);
        return s;
    }

    private static PublicLeaderboardController Controller(LeaderboardStore s, bool enabled = true, bool publicPage = true)
    {
        var cfg = new CardServerConfig();
        cfg.Leaderboard.Enabled = enabled;
        cfg.Leaderboard.PublicPage = publicPage;
        return new PublicLeaderboardController(s, Options.Create(cfg)) { ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
    }

    [Fact]
    public void UsageAnswersCountsOnly()
    {
        var c = Controller(Filled());
        var ok = Assert.IsType<OkObjectResult>(c.Usage());
        var page = Assert.IsType<LeaderboardUsagePage>(ok.Value);
        Assert.True(page.Available);
        Assert.Equal(3, page.Cards);
        Assert.Equal(12, page.Suits[0].Battles);
        Assert.Equal(6, page.Suits[0].Wins);
        var json = System.Text.Json.JsonSerializer.Serialize(page);
        Assert.DoesNotContain("NAME", json);
        Assert.Contains("max-age", c.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void UsageIs404WhenBoardsAreOffOrNotPublic()
    {
        Assert.IsType<NotFoundResult>(Controller(Filled(), enabled: false).Usage());
        Assert.IsType<NotFoundResult>(Controller(Filled(), publicPage: false).Usage());
    }

    [Fact]
    public void TooFewCardsAnswerNotAvailableWithAReason()
    {
        var s = new LeaderboardStore();
        var page = Assert.IsType<LeaderboardUsagePage>(Assert.IsType<OkObjectResult>(Controller(s).Usage()).Value);
        Assert.False(page.Available);
        Assert.False(string.IsNullOrWhiteSpace(page.Reason));
    }
}
