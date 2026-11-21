using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

// [exvs2-lobbies 2026-11-20 current room] GET /tag/room/{pilotId}
public class CurrentRoomControllerTests
{
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static Request.EntryMatching Entry(uint node, uint am)
    {
        var c = new Client { NodeId = node, PcbSerial = $"PCBSERIAL{node}", LocId = "L", GlobalIpaddress = "198.51.100.7", GlobalPort = 50000 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        return e;
    }

    [Fact]
    public void InRoom_SeatsWithNamesAndKeys_NoIdsOrAddresses()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var presence = new PlayerPresenceStore();
        presence.Upsert(new PresenceReport { PilotId = 70001, Name = "Setsuna", Connection = "wired", FavMsId = 4321, ClassId = 2, Grade = 5 }, now);
        presence.Upsert(new PresenceReport { PilotId = 70002, Name = "Graham", Connection = "wifi" }, now);
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6 };
        mm.ProfileOf = (pilot, t) => presence.ProfileOf(pilot, t, 90);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(901, 70001), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(902, 70002), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var j = Json(c.Get("70001"));
        Assert.True(j.GetProperty("inRoom").GetBoolean());
        var seats = j.GetProperty("room").GetProperty("seats");
        Assert.Equal(2, seats.GetArrayLength());
        var me = seats.EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        Assert.Equal("Setsuna", me.GetProperty("name").GetString());
        Assert.Equal(4321u, me.GetProperty("favMsId").GetUInt32());
        Assert.Equal(16, me.GetProperty("pk").GetString()!.Length);
        Assert.Contains(seats.EnumerateArray(), s => s.GetProperty("name").GetString() == "Graham");
        var raw = j.GetRawText();
        foreach (var bad in new[] { "70001", "70002", "PCBSERIAL", "198.51.100", "\"901\"", "\"902\"" }) Assert.DoesNotContain(bad, raw);
        Assert.Equal("no-store", c.Response.Headers.CacheControl.ToString());

        Assert.False(Json(c.Get("70003")).GetProperty("inRoom").GetBoolean());
        Assert.IsType<BadRequestResult>(c.Get("0"));
        Assert.IsType<BadRequestResult>(c.Get("-1"));
        Assert.IsType<BadRequestResult>(c.Get("abc"));
    }
}
