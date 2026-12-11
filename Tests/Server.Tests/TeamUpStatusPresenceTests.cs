using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using nue.protocol.mms;
using ServerInfinite.Controllers;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Server.Tests;

// [2026-12-10 team-up status] POST /tag/presence answers with two optional top-level words on BOTH return paths (the connection filter on
// and off): teamUp { state } while the card's unit is a team-up pair that is waiting, and updateNeeded { reason: "relay_unsupported" }.
// Absent otherwise, so older Clients and the existing fields are unchanged.
public class TeamUpStatusPresenceTests
{
    private static Client Cl(uint node)
    {
        var c = new Client { NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13, GlobalIpaddress = "203.0.113.9", GlobalPort = 50000 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Tag(uint pilot, uint partner)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(pilot + 100), MatchingTimeout = 90, Myplayer = new Player { BanapassportAmId = pilot },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Matchmaker.OnlineTagWorld }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = Math.Min(pilot, partner) });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 3, parameter = 0 });
        return e;
    }

    private static PresenceController Ctl(PlayerPresenceStore store, Matchmaker mm, bool filter) =>
        new(store, filter ? new ConnectionFilterService(store, new ConnectionFilterConfigurations { Enabled = true }) : null, mm)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    private static JsonElement Json(IActionResult r) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static Matchmaker Mm() => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6, NoCpuPartner = true };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_waiting_team_up_pair_gets_teamUp_on_both_return_paths(bool filter)
    {
        var store = new PlayerPresenceStore();
        var mm = Mm();
        mm.Entry(Tag(20, 10), Now());
        var j = Json(Ctl(store, mm, filter).Post(new PresenceReport { PilotId = 20 }));
        Assert.Equal("partner_not_searching", j.GetProperty("teamUp").GetProperty("state").GetString());
        Assert.False(j.TryGetProperty("updateNeeded", out _));
        // the old fields are all still there
        Assert.True(j.GetProperty("ok").GetBoolean());
        Assert.Equal("ok", j.GetProperty("netcodeCheck").GetProperty("state").GetString());
        Assert.Equal(filter, j.GetProperty("connFilter").GetProperty("enabled").GetBoolean());
        // only the state word: no ids, codes or addresses
        Assert.Equal(new[] { "state" }, j.GetProperty("teamUp").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.DoesNotContain("203.0.113", j.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_card_with_nothing_to_say_gets_neither_field(bool filter)
    {
        var store = new PlayerPresenceStore();
        var mm = Mm();
        var j = Json(Ctl(store, mm, filter).Post(new PresenceReport { PilotId = 5 }));
        Assert.False(j.TryGetProperty("teamUp", out _));
        Assert.False(j.TryGetProperty("updateNeeded", out _));
        // and without a matchmaker at all (a card server that only lists players)
        var k = Json(new PresenceController(store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }.Post(new PresenceReport { PilotId = 5 }));
        Assert.False(k.TryGetProperty("teamUp", out _));
        Assert.False(k.TryGetProperty("updateNeeded", out _));
    }

    [Fact]
    public void A_paired_card_gets_paired()
    {
        var store = new PlayerPresenceStore();
        var mm = Mm();
        var a = Tag(20, 10); var b = Tag(10, 20);
        mm.Entry(a, Now()); mm.Entry(b, Now());
        Assert.NotNull(mm.Check(a.Myclient.NodeId, Now()).Room);
        Assert.Equal("paired", Json(Ctl(store, mm, false).Post(new PresenceReport { PilotId = 10 })).GetProperty("teamUp").GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_cab_without_relay_support_gets_updateNeeded_on_both_return_paths_and_the_others_do_not(bool filter)
    {
        var store = new PlayerPresenceStore();
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, NoShowRelaySeconds = 20, RelayUnsupportedRememberSeconds = 900,
        };
        var hub = new RelayHub(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray(), new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));
        mm.Relay = hub;
        var es = Enumerable.Range(0, 4).Select(i => Solo((uint)(9000 + i))).ToList();
        // the presence reply reads the same clock as the controller (seconds of the process stopwatch)
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency - 22;
        foreach (var e in es) mm.Entry(e, t0);
        foreach (var e in es) Assert.NotNull(mm.Check(e.Myclient.NodeId, t0 + 1).Room);
        var room = mm.Check(es[0].Myclient.NodeId, t0 + 1).Room!;
        foreach (var e in es.Take(3))
        {
            var slot = room.Clients.ToList().FindIndex(c => c.Client.NodeId == e.Myclient.NodeId);
            var g = hub.GrantText(room.RoomId, e.Myclient.NodeId, t0 + 3)!;
            var session = ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
            var key = Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
            hub.Handle(RelayWire.Build(RelayWire.Hello, slot, RelayWire.CtrlSlot, session, 1, new byte[] { 0 }, key), new IPEndPoint(IPAddress.Parse("203.0.113." + (slot + 1)), 1000 + slot), t0 + 3);
        }
        mm.Check(es[0].Myclient.NodeId, t0 + 21);   // the relay rule judges the room
        var ghost = (uint)es[3].Myplayer.BanapassportAmId;
        var told = Json(Ctl(store, mm, filter).Post(new PresenceReport { PilotId = ghost }));
        Assert.Equal("relay_unsupported", told.GetProperty("updateNeeded").GetProperty("reason").GetString());
        Assert.Equal(new[] { "reason" }, told.GetProperty("updateNeeded").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.False(told.TryGetProperty("teamUp", out _));
        Assert.True(told.GetProperty("ok").GetBoolean());
        var other = Json(Ctl(store, mm, filter).Post(new PresenceReport { PilotId = (uint)es[0].Myplayer.BanapassportAmId }));
        Assert.False(other.TryGetProperty("updateNeeded", out _));
    }

    private static Request.EntryMatching Solo(uint node)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(node), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 }
        };
        e.Myclient.GlobalIpaddress = $"203.0.113.{node % 250}";
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static double _t = 1000;
    private static double Now() => _t += 0.1;
}
