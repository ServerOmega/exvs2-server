using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

/// <summary>[2026-11-22 profiles] POST /tag/presence with a profile summary, GET /tag/profile/{key}, opt-out, limits.</summary>
public class ProfileControllerTests
{
    private const string Key = "00112233445566778899aabbccddeeff";

    private static (PresenceController Presence, ProfileController Profile, PlayerProfileStore Store) New()
    {
        var store = new PlayerProfileStore();
        var presence = new PlayerPresenceStore { ProfileKeyOf = store.KeyOf };
        var pc = new PresenceController(presence, profiles: store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        return (pc, new ProfileController(store), store);
    }

    private static PresenceReport Report(bool? share, int level = 50) => new()
    {
        PilotId = 77, Name = "Erin", ShareProfile = share,
        Profile = share == true ? new ProfileSummaryIn { Key = Key, Level = level, Title = "Rookie" } : null,
    };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Shared_profile_is_served_by_key_and_an_old_opt_out_keeps_it()
    {
        var (pc, prof, _) = New();
        Assert.IsType<OkObjectResult>(pc.Post(Report(true)));
        var ok = Assert.IsType<OkObjectResult>(await prof.Get(Key.ToUpperInvariant(), CancellationToken.None));
        var j = Json(ok);
        Assert.Equal(50, j.GetProperty("profile").GetProperty("level").GetInt32());
        Assert.Equal("self", j.GetProperty("home").GetString());
        // an older card server (no share field) changes nothing
        pc.Post(new PresenceReport { PilotId = 77, Name = "Erin" });
        Assert.IsType<OkObjectResult>(await prof.Get(Key, CancellationToken.None));
        // [2026-12-08] an older Client's opt out is ignored: still served
        pc.Post(Report(false));
        Assert.IsType<OkObjectResult>(await prof.Get(Key, CancellationToken.None));
    }

    [Fact]
    public async Task Shared_profile_carries_the_players_friend_id_beside_the_profile()
    {
        // [2026-12-17 friend id] pilotId (the Friend ID) sits next to the profile, never inside it
        var (pc, prof, store) = New();
        pc.Post(Report(true));
        var j = Json(Assert.IsType<OkObjectResult>(await prof.Get(Key, CancellationToken.None)));
        Assert.Equal(77u, j.GetProperty("pilotId").GetUInt32());
        Assert.DoesNotContain("pilot", j.GetProperty("profile").GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(77u, store.PilotOf(Key, 0));
        Assert.Equal(0u, store.PilotOf("ff112233445566778899aabbccddeeff", 0));
    }

    [Fact]
    public async Task Bad_keys_are_refused()
    {
        var (_, prof, _) = New();
        Assert.IsType<BadRequestObjectResult>(await prof.Get("1234", CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await prof.Get("zz112233445566778899aabbccddeeff", CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await prof.Get(Key, CancellationToken.None));
    }

    [Fact]
    public void Oversized_presence_bodies_are_refused()
    {
        var (pc, _, store) = New();
        pc.ControllerContext.HttpContext.Request.ContentLength = PresenceController.MaxBodyBytes + 1;
        var r = Assert.IsType<StatusCodeResult>(pc.Post(Report(true)));
        Assert.Equal(413, r.StatusCode);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Leave_keeps_the_profile_and_a_hidden_flag_no_longer_drops_it()
    {
        var (pc, _, store) = New();
        pc.Post(Report(true));
        pc.Post(new PresenceReport { PilotId = 77, Leave = true });
        Assert.Equal(1, store.Count);   // card out: still openable from a just-finished match for a while
        pc.Post(Report(true));
        var hidden = Report(true); hidden.Hidden = true;
        pc.Post(hidden);
        Assert.Equal(1, store.Count);   // hide flag is ignored; share still on
        pc.Post(Report(false));
        Assert.Equal(1, store.Count);   // [2026-12-08] share flag ignored
    }
}
