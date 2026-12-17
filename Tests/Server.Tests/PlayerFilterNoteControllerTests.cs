using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-12-15] POST /tag/players/filtered: names and profile keys of the listed players whose filters keep the caller's card apart, nothing else.</summary>
public class PlayerFilterNoteControllerTests
{
    private static (PlayerFilterNoteController Ctl, PlayerListStatus List) Rig(bool filterOn = true)
    {
        var presence = new PlayerPresenceStore();
        var conn = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = filterOn, RequireVerifiedWired = false, Probe = new LinkProbeConfigurations { Enabled = false } });
        var list = new PlayerListStatus(_ => (new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>()), presence, () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency, () => DateTime.UtcNow, "t", 0);
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        presence.Upsert(new PresenceReport { PilotId = 7001, Name = "VIEWER", Connection = "wifi" }, now);
        presence.Upsert(new PresenceReport { PilotId = 7002, Name = "STRICT", Connection = "wired", ConnFilter = "wired-only", Region = "EU", RegionFilter = "same" }, now);
        presence.Upsert(new PresenceReport { PilotId = 7003, Name = "EASY", Connection = "wired" }, now);
        return (new PlayerFilterNoteController(list, filterOn ? conn : null) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }, list);
    }

    private static string Body(IActionResult r) => JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(r).Value);

    [Fact]
    public void The_answer_names_the_blocking_player_and_nothing_about_the_filter()
    {
        var (ctl, list) = Rig();
        var json = Body(ctl.Post(new PlayerFilterNoteController.Ask { PilotId = 7001 }));
        Assert.Contains("\"enabled\":true", json);
        Assert.Contains("STRICT", json);
        Assert.DoesNotContain("EASY", json);
        foreach (var bad in new[] { "7001", "7002", "7003", "wired", "EU", "minBars", "pref", "region", "VIEWER" }) Assert.DoesNotContain(bad, json, StringComparison.OrdinalIgnoreCase);
        // the public list says nothing of it
        var pub = JsonSerializer.Serialize(list.Get());
        foreach (var bad in new[] { "wired-only", "filter", "sameRegion" }) Assert.DoesNotContain(bad, pub, StringComparison.OrdinalIgnoreCase);   // [2026-12-17 friend id] pilot ids are sent as Friend IDs
    }

    [Fact]
    public void A_bad_ask_a_server_without_the_filter_or_an_unknown_viewer_gets_no_answer()
    {
        var (ctl, _) = Rig();
        Assert.IsType<BadRequestResult>(ctl.Post(null));
        Assert.IsType<BadRequestResult>(ctl.Post(new PlayerFilterNoteController.Ask { PilotId = 0 }));
        Assert.Contains("\"enabled\":false", Body(ctl.Post(new PlayerFilterNoteController.Ask { PilotId = 9999 })));   // no presence
        var (off, _) = Rig(filterOn: false);
        Assert.Contains("\"enabled\":false", Body(off.Post(new PlayerFilterNoteController.Ask { PilotId = 7001 })));
    }
}
