using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

// [2026-12-18 max P2P ping] presence "maxP2pPingMs" + the "p2pPing" capability block, and POST /tag/room/peer-rtt.
public class MaxP2pPingServerTests
{
    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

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
    public void Presence_keeps_the_choice_and_replies_with_the_capability_even_with_the_filter_off()
    {
        var store = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(store, new ConnectionFilterConfigurations());
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        var c = new PresenceController(store, svc, mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var j = Json(c.Post(new PresenceReport { PilotId = 4, MaxP2pPingMs = 120 }));
        var cap = j.GetProperty("p2pPing");
        Assert.Equal(1, cap.GetProperty("v").GetInt32());
        Assert.True(cap.GetProperty("enabled").GetBoolean());
        Assert.True(cap.GetProperty("peerRtt").GetBoolean());
        Assert.Equal(new[] { 80, 120, 160, 200 }, cap.GetProperty("choicesMs").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(120, svc.Lookup(4).MaxP2pMs);
        Assert.Equal(new[] { "off", "on", "always" }, cap.GetProperty("avoidLag").GetProperty("choices").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(290, cap.GetProperty("avoidLag").GetProperty("thresholdMs").GetDouble());
        c.Post(new PresenceReport { PilotId = 4, MaxP2pPingMs = 120, AvoidLagPairs = "on" });
        Assert.Equal(1, svc.Lookup(4).AvoidLag);

        c.Post(new PresenceReport { PilotId = 4, MaxP2pPingMs = 100 });   // not a choice = Any
        Assert.Equal(0, svc.Lookup(4).MaxP2pMs);
        c.Post(new PresenceReport { PilotId = 4 });                      // old Client = Any
        Assert.Equal(0, svc.Lookup(4).MaxP2pMs);
    }

    [Fact]
    public void Peer_rtt_report_is_kept_for_pairing_without_ids()
    {
        var now = Now();
        var logs = new List<string>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, Log = logs.Add };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(901, 70001), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(902, 70002), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var room = Json(c.Get("70001")).GetProperty("room");
        var roomId = room.GetProperty("roomId").GetUInt32();
        var me = room.GetProperty("seats").EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        var other = room.GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());

        Assert.IsType<BadRequestResult>(c.PeerRtt(new RoomPeerRttBody { RoomId = roomId, Pk = me.GetProperty("pk").GetString() }));
        var j = Json(c.PeerRtt(new RoomPeerRttBody
        {
            V = 1, RoomId = roomId, Pk = me.GetProperty("pk").GetString(),
            Peers = new()
            {
                new RoomPeerRttPeer { Sk = other.GetProperty("sk").GetString(), P50Ms = 142, N = 600, AgeSeconds = 8 },
                new RoomPeerRttPeer { Sk = other.GetProperty("sk").GetString(), P50Ms = 142, N = 2, AgeSeconds = 8 },   // too few samples
            },
        }));
        Assert.True(j.GetProperty("ok").GetBoolean());
        Assert.Equal(1, j.GetProperty("n").GetInt32());
        Assert.Contains(logs, l => l.StartsWith("ROOM-PEERRTT", StringComparison.Ordinal) && l.Contains("host=self") && l.Contains("p50=142") && l.Contains("p95=-") && l.EndsWith(" kept"));
        Assert.Contains(logs, l => l.StartsWith("ROOM-PEERRTT", StringComparison.Ordinal) && l.EndsWith("dropped (too few samples)"));
        foreach (var l in logs.Where(l => l.StartsWith("ROOM-PEERRTT", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain("198.51.100", l);
            Assert.DoesNotContain("7000", l);
        }
    }
}
