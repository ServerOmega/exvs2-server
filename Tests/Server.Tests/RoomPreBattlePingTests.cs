using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Server.Tests;

// [2026-12-13 ping limit] POST /tag/room/ping "preRttMs": the game's pre-battle ping is remembered for pairing, not shown as a live ping.
public class RoomPreBattlePingTests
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
    public void Pre_battle_ping_is_kept_for_pairing_but_not_shown_live()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var logs = new List<string>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, Log = logs.Add };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(901, 70001), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(902, 70002), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var room = Json(c.Get("70001")).GetProperty("room");
        var roomId = room.GetProperty("roomId").GetUInt32();
        var me = room.GetProperty("seats").EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        var other = room.GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());

        var j = Json(c.Ping(new RoomPingBody
        {
            RoomId = roomId, Pk = me.GetProperty("pk").GetString(),
            Seats = new() { new RoomPingSeat { Sk = other.GetProperty("sk").GetString(), RttMs = 282, PreRttMs = 282 } },
        }));
        Assert.True(j.GetProperty("ok").GetBoolean());
        var after = Json(c.Get("70001")).GetProperty("room").GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        Assert.False(after.TryGetProperty("pingMs", out _));   // not a live ping
        Assert.Contains(logs, l => l.StartsWith("ROOM-PREPING", StringComparison.Ordinal) && l.Contains("worst=282 ms") && l.Contains("over the 260 ms cap"));
        foreach (var l in logs.Where(l => l.StartsWith("ROOM-PREPING", StringComparison.Ordinal))) Assert.DoesNotContain("198.51.100", l);
    }

    [Fact]
    public void The_ack_counts_only_the_samples_kept()
    {
        // [2026-12-21 ping filters] the ack used to echo the input count, so a dropped report looked delivered
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6 };
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(911, 70011), now));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(912, 70012), now));
        var c = new CurrentRoomController(mm) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var room = Json(c.Get("70011")).GetProperty("room");
        var roomId = room.GetProperty("roomId").GetUInt32();
        var me = room.GetProperty("seats").EnumerateArray().Single(s => s.GetProperty("you").GetBoolean());
        var other = room.GetProperty("seats").EnumerateArray().Single(s => !s.GetProperty("you").GetBoolean());
        var pk = me.GetProperty("pk").GetString();
        int N(string sk) => Json(c.Ping(new RoomPingBody { RoomId = roomId, Pk = pk, Seats = new() { new RoomPingSeat { Sk = sk, RttMs = 90, PreRttMs = 90 } } }))
            .GetProperty("n").GetInt32();
        Assert.Equal(0, N("0123456789abcdef"));   // no such seat
        Assert.Equal(1, N(other.GetProperty("sk").GetString()!));
    }

    [Fact]
    public void Config_default_is_260_and_binds()
    {
        Assert.Equal(260, new ServerInfinite.Models.Config.ConnectionFilterConfigurations().PingHardCapMs);
    }

    [Fact]
    public void Never_widen_ceiling_defaults_to_275_and_stays_apart_from_the_hard_cap()
    {
        var cfg = new ServerInfinite.Models.Config.ConnectionFilterConfigurations();
        Assert.Equal(275, cfg.NoWidenP2pCeilingMs);
        Assert.Equal(260, cfg.PingHardCapMs);
        Assert.Equal(275, new ServerInfinite.Matchmaking.Matchmaker().NoWidenP2pCeilingMs);
        Assert.Equal(60, cfg.PreBattleRefusalHoldSeconds);
        Assert.Equal(60, new ServerInfinite.Matchmaking.Matchmaker().PreBattleRefusalHoldSeconds);
        Assert.Equal(10, cfg.UnknownPingWaitSeconds);
        Assert.Equal(10, new ServerInfinite.Matchmaking.Matchmaker().UnknownPingWaitSeconds);
    }
}
