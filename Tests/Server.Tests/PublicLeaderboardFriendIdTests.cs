using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-17 friend id] The public GET /leaderboard/data (readable from the internet without auth) carries no
/// Friend IDs; the tag-secret GET /tag/leaderboard/{board} does.</summary>
public sealed class PublicLeaderboardFriendIdTests
{
    private const uint Srv = 7;

    private static LeaderboardStore Filled()
    {
        var s = new LeaderboardStore { MinSubmitInterval = TimeSpan.Zero };
        var r = s.Submit(new LeaderboardSubmission
        {
            ServerId = Srv, GeneratedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Full = true,
            Entries = new()
            {
                new LeaderboardEntryIn { Key = "a".PadLeft(32, '0'), PilotId = 7_000_001, Name = "Alpha", Mix = new LeaderboardStats { Wins = 6, Losses = 1 } },
                new LeaderboardEntryIn { Key = "b".PadLeft(32, '0'), PilotId = 7_000_002, Name = "Bravo", Mix = new LeaderboardStats { Wins = 5, Losses = 2 } },
            },
        });
        Assert.True(r.Ok);
        return s;
    }

    [Fact]
    public void Public_board_data_has_no_friend_id_and_the_tag_board_does()
    {
        var store = Filled();
        var cfg = new CardServerConfig();
        cfg.Leaderboard.Enabled = true;
        cfg.Leaderboard.PublicPage = true;
        var pub = new PublicLeaderboardController(store, Options.Create(cfg)) { ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
        var pubJson = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(pub.Data("mix", 100)).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("Alpha", pubJson);
        Assert.DoesNotContain("pilotId", pubJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("7000001", pubJson);

        var tag = new LeaderboardTagController(store, Options.Create(cfg)) { ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() } };
        var tagPage = Assert.IsType<LeaderboardPage>(Assert.IsType<OkObjectResult>(tag.Board("mix", 100)).Value);
        Assert.Contains(tagPage.Rows, r => r.PilotId == 7_000_001);
        // the public answer did not strip the stored board for later tag reads
        Assert.Contains(store.Board("mix", 100).Rows, r => r.PilotId == 7_000_001);
    }
}
