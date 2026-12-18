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
    public void QueuedPairHasAdditiveBoundedAuthorization_AndCancellationRestoresLegacyNotInRoom()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var mm = new Matchmaker(allowPartial: false, seed: 1)
        {
            StaleAfter = 1000, CardIn = (_, _) => true, PairTransportEnabled = true, PairPracticeSearch = true,
            TeamUpCancelGraceSeconds = 0,
            Relay = new ServerInfinite.RelayFallback.RelayHub(new byte[32],
                new System.Net.IPEndPoint(System.Net.IPAddress.Parse("198.51.100.1"), 28093)) { ForwardData = false },
        };
        var a = Entry(901, 70001);
        var b = Entry(902, 70002);
        foreach (var e in new[] { a, b })
        {
            e.World.WorldId = 5;
            e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 70001 });
            mm.Entry(e, now);
        }
        Assert.NotNull(mm.Check(901, now).Room);
        Assert.NotNull(mm.Check(902, now).Room);
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var live = Json(c.Get("70001"));
        Assert.True(live.GetProperty("inRoom").GetBoolean());
        var originalGrant = live.GetProperty("relay").GetProperty("grant").GetString();
        a = Entry(901, 70001);
        a.World.WorldId = 23;
        a.ApplyId = 2;
        a.Groups.Add(new Request.EntryMatching.Group { Client = b.Myclient, Player = b.Myplayer });
        mm.Entry(a, now + 0.01);
        var queued = Json(c.Get("70001"));
        Assert.False(queued.GetProperty("inRoom").GetBoolean());
        Assert.False(queued.TryGetProperty("room", out _));
        Assert.False(queued.TryGetProperty("relay", out _));
        var transport = queued.GetProperty("pairTransport");
        Assert.Equal(1, transport.GetProperty("v").GetInt32());
        Assert.Equal("queued", transport.GetProperty("state").GetString());
        var relay = transport.GetProperty("relay");
        Assert.Equal(transport.GetProperty("roomId").GetUInt32(), relay.GetProperty("roomId").GetUInt32());
        Assert.Equal(transport.GetProperty("selfSk").GetString(), relay.GetProperty("sk").GetString());
        var grant = relay.GetProperty("grant").GetString()!;
        static string Binding(string text) => string.Join('\n', text.Split('\n').Where(l => !l.StartsWith("expires=")));
        Assert.Equal(Binding(originalGrant!), Binding(grant));
        var expires = long.Parse(grant.Split('\n').Single(l => l.StartsWith("expires="))[8..]);
        Assert.Equal(expires * 1000, transport.GetProperty("expiresAtUnixMs").GetInt64());
        Assert.InRange(expires, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Matchmaker.PairTransportRenewSeconds);
        mm.Cancel(901, now + 0.02, applyId: 2);
        var canceled = Json(c.Get("70001"));
        Assert.False(canceled.GetProperty("inRoom").GetBoolean());
        Assert.False(canceled.TryGetProperty("pairTransport", out _));
        Assert.Equal("no-store", c.Response.Headers.CacheControl.ToString());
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
        foreach (var bad in new[] { "PCBSERIAL", "198.51.100", "\"901\"", "\"902\"" }) Assert.DoesNotContain(bad, raw);
        // [2026-12-17 friend id] each seat carries its Friend ID
        Assert.All(seats.EnumerateArray().Where(s => !s.GetProperty("cpu").GetBoolean()), s => Assert.True(s.GetProperty("pilotId").GetUInt32() is 70001 or 70002));
        Assert.Equal("no-store", c.Response.Headers.CacheControl.ToString());

        Assert.False(Json(c.Get("70003")).GetProperty("inRoom").GetBoolean());
        Assert.IsType<BadRequestResult>(c.Get("0"));
        Assert.IsType<BadRequestResult>(c.Get("-1"));
        Assert.IsType<BadRequestResult>(c.Get("abc"));
    }


    [Fact]
    public void InRoom_LivePings_GameAndServer_ThenExpire()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var presence = new PlayerPresenceStore();
        presence.Upsert(new PresenceReport { PilotId = 70001, Name = "Setsuna", Connection = "wired" }, now);
        presence.Upsert(new PresenceReport { PilotId = 70002, Name = "Graham", Connection = "wifi" }, now);
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, LivePingTtl = 5 };
        mm.ProfileOf = (pilot, t) => presence.ProfileOf(pilot, t, 90);
        mm.ConnectionOf = am => new PlayerConn(am == 70001 ? LinkKind.Wired : LinkKind.Wifi, ConnPref.Anyone) { Bars = 4, RttMs = am == 70001 ? 18 : 120 };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(901, 70001), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(902, 70002), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var first = Json(c.Get("70001"));
        var room = first.GetProperty("room");
        var roomId = room.GetProperty("roomId").GetUInt32();
        var seats0 = room.GetProperty("seats");
        var me = seats0.EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        var other = seats0.EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        Assert.Equal(18, me.GetProperty("serverRttMs").GetInt32());
        Assert.Equal(120, other.GetProperty("serverRttMs").GetInt32());
        Assert.False(me.TryGetProperty("pingMs", out _));
        var skOther = other.GetProperty("sk").GetString()!;

        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(c.Ping(new RoomPingBody
        {
            RoomId = roomId,
            Seats = new() { new RoomPingSeat { Sk = skOther, RttMs = 320, MaxRttMs = 335 } },
        }));

        var after = Json(c.Get("70001"));
        var other2 = after.GetProperty("room").GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        Assert.Equal(320, other2.GetProperty("pingMs").GetInt32());
        Assert.Equal(335, other2.GetProperty("pingMaxMs").GetInt32());
        Assert.Equal("game", other2.GetProperty("pingSource").GetString());
        Assert.Equal(120, other2.GetProperty("serverRttMs").GetInt32());
        var raw = after.GetRawText();
        foreach (var bad in new[] { "PCBSERIAL", "198.51.100" }) Assert.DoesNotContain(bad, raw);   // [2026-12-17 friend id] pilot ids are sent as Friend IDs

        // expired report falls back to server RTT only
        mm.NoteRoomPings(roomId, new[] { (skOther, 320, (int?)335) }, now - 6);
        var expired = Json(c.Get("70001"));
        var other3 = expired.GetProperty("room").GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        Assert.False(other3.TryGetProperty("pingMs", out _));
        Assert.Equal(120, other3.GetProperty("serverRttMs").GetInt32());

        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestResult>(c.Ping(new RoomPingBody { RoomId = 0, Seats = new() { new RoomPingSeat { Sk = skOther, RttMs = 1 } } }));
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestResult>(c.Ping(null));
    }

    [Fact]
    public void Drop_report_marks_the_room_ended_and_the_seat_dropped()
    {
        // [2026-11-22 batch] POST /tag/room/drop
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6 };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(911, 71001), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(912, 71002), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var roomId = Json(c.Get("71001")).GetProperty("room").GetProperty("roomId").GetUInt32();
        Assert.IsType<BadRequestResult>(c.Drop(new RoomDropBody { RoomId = roomId, Pk = "short" }));
        var ok = Json(c.Drop(new RoomDropBody { RoomId = roomId, Pk = Matchmaker.SeatPilotKey(roomId, 71001), Dropped = new() { Matchmaker.SeatPilotKey(roomId, 71002) } }));
        Assert.True(ok.GetProperty("ok").GetBoolean());
        var room = Json(c.Get("71001")).GetProperty("room");
        Assert.Equal("drop", room.GetProperty("ended").GetString());
        var other = room.GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        Assert.True(other.GetProperty("dropped").GetBoolean());
        Assert.True(other.GetProperty("firstDrop").GetBoolean());
        var you = room.GetProperty("seats").EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        Assert.False(you.TryGetProperty("dropped", out _));
        Assert.False(you.TryGetProperty("firstDrop", out _));
    }

    // [2026-12-06 room data] POST /tag/room/report + GET /tag/room/reports/{roomId}: one Client shares, the other reads
    [Fact]
    public void Report_then_reports_for_another_seat_with_no_ids()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6 };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(911, 70011), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(912, 70012), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var room = Json(c.Get("70011")).GetProperty("room");
        var roomId = room.GetProperty("roomId").GetUInt32();
        var pkB = Matchmaker.SeatPilotKey(roomId, 70012);
        var pkA = Matchmaker.SeatPilotKey(roomId, 70011);
        var report = System.Text.Json.Nodes.JsonNode.Parse($"{{\"pk\":\"{pkB}\",\"suitId\":334,\"battle\":{{\"score\":800}},\"pilotId\":70012}}")!.AsObject();
        Assert.True(Json(c.Report(new RoomReportBody { RoomId = roomId, Pk = pkB, Report = report })).GetProperty("ok").GetBoolean());
        var j = Json(c.Reports(roomId.ToString(), pkA));
        Assert.True(j.GetProperty("known").GetBoolean());
        var one = Assert.Single(j.GetProperty("reports").EnumerateArray().ToList());
        Assert.Equal(800, one.GetProperty("battle").GetProperty("score").GetInt32());
        Assert.DoesNotContain("70012", j.GetRawText());
        // the room view carries it on B's seat too
        var seatB = Json(c.Get("70011")).GetProperty("room").GetProperty("seats").EnumerateArray().Single(s => s.GetProperty("pk").GetString() == pkB);
        Assert.Equal(334, seatB.GetProperty("shared").GetProperty("suitId").GetInt32());
        Assert.False(Json(c.Reports(roomId.ToString(), "0123456789abcdef")).GetProperty("known").GetBoolean());
        Assert.IsType<BadRequestResult>(c.Report(new RoomReportBody { RoomId = roomId, Pk = "short" }));
    }
}
