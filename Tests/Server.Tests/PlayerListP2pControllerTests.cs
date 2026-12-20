using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-20 players list P2P ping] POST /tag/players/filtered carries the viewer's p2p list; the public list never does.</summary>
public class PlayerListP2pControllerTests
{
    private static (PlayerFilterNoteController Ctl, PlayerListStatus List, Matchmaker Mm) Rig(bool filterOn)
    {
        var presence = new PlayerPresenceStore();
        var conn = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = filterOn, RequireVerifiedWired = false, Probe = new LinkProbeConfigurations { Enabled = false } });
        var list = new PlayerListStatus(_ => (new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>()), presence, () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency, () => DateTime.UtcNow, "t", 0);
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        presence.Upsert(new PresenceReport { PilotId = 7001, Name = "VIEWER", Connection = "wifi" }, now);
        presence.Upsert(new PresenceReport { PilotId = 7002, Name = "PEER", Connection = "wired" }, now);
        var mm = new Matchmaker();
        mm.NotePeerRtt(7001, 7002, 48, now - 5);
        return (new PlayerFilterNoteController(list, filterOn ? conn : null, mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }, list, mm);
    }

    private static string Body(IActionResult r) => JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(r).Value);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_answer_carries_the_measured_p2p_ping_with_or_without_the_filter_note(bool filterOn)
    {
        var (ctl, list, _) = Rig(filterOn);
        using var doc = JsonDocument.Parse(Body(ctl.Post(new PlayerFilterNoteController.Ask { PilotId = 7001 })));
        var p2p = doc.RootElement.GetProperty("p2p");
        var e = Assert.Single(p2p.EnumerateArray());
        Assert.Equal("PEER", e.GetProperty("name").GetString());
        Assert.Equal(48, e.GetProperty("ms").GetInt32());
        Assert.True(e.GetProperty("measured").GetBoolean());
        Assert.InRange(e.GetProperty("ageSeconds").GetInt32(), 4, 7);
        var pub = JsonSerializer.Serialize(list.Get());
        Assert.DoesNotContain("p2p", pub, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("7002", pub);
    }

    [Fact]
    public void Without_a_matchmaker_the_reply_is_unchanged()
    {
        var presence = new PlayerPresenceStore();
        var list = new PlayerListStatus(_ => (new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>()), presence, () => 0, () => DateTime.UtcNow, "t", 0);
        var ctl = new PlayerFilterNoteController(list) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Assert.DoesNotContain("p2p", Body(ctl.Post(new PlayerFilterNoteController.Ask { PilotId = 7001 })));
    }
}
