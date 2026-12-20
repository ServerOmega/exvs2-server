using System.Text.Json;
using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-20 VPN tag / filter] Clients say whether their game traffic goes through a VPN (vpn) and whether they exclude VPN users
// (excludeVpn). The list and the room view carry the tag; "Exclude VPN users" is strict like "Wired only, no Wi-Fi ever".
// Fake names and ids only.
public class VpnDetectionFilterTests
{
    private uint _node = 7000;
    private const uint Mix = 23, OneOnOne = 20;

    private Client Cl(uint node) => new()
    {
        NodeId = node, PcbSerial = "P" + node, LocId = "L" + node, PrefCode = 13,
        NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
    };

    private Request.EntryMatching Solo(uint world, uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static PlayerConn Plain(bool vpn = false, bool exclude = false) =>
        new(LinkKind.Wired, ConnPref.Anyone) { Bars = 4, RttMs = 40, Vpn = vpn, ExcludeVpn = exclude };

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns) =>
        new(fillAfter: 1, allowPartial: true, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, ConnFilterEnabled = true,
            ConnFilterWidenSteps = new double[] { 60, 120 },
            QualityFallback = true, QualityFallbackSeconds = 30,
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
        };

    [Fact]
    public void PairAllowed_keeps_vpn_users_apart_from_players_who_exclude_them()
    {
        Assert.True(ConnectionFilter.PairAllowed(Plain(), Plain(vpn: true)));
        Assert.False(ConnectionFilter.PairAllowed(Plain(exclude: true), Plain(vpn: true)));
        Assert.False(ConnectionFilter.PairAllowed(Plain(vpn: true), Plain(exclude: true)));
        Assert.True(ConnectionFilter.PairAllowed(Plain(exclude: true), Plain()));
        Assert.False(ConnectionFilter.PairAllowed(Plain(vpn: true, exclude: true), Plain(exclude: true)));
        Assert.False(ConnectionFilter.PairAllowed(Plain(vpn: true, exclude: true), Plain(vpn: true)));
    }

    [Fact]
    public void Combine_keeps_the_vpn_flags_through_every_widening_level_and_a_team_takes_any_members()
    {
        var team = ConnectionFilter.Combine(new[] { Plain(), Plain(vpn: true, exclude: true) });
        Assert.True(team.Vpn);
        Assert.True(team.ExcludeVpn);
        foreach (var level in new[] { 0, 1, 2, 5, 1 << 20 })
        {
            var c = ConnectionFilter.Combine(new[] { Plain(exclude: true) }, level, 2);
            Assert.True(c.ExcludeVpn);
            Assert.False(ConnectionFilter.PairAllowed(c, Plain(vpn: true)));
        }
    }

    [Fact]
    public void Exclude_vpn_never_loosens_on_widening_or_the_wait_fallback()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = Plain(exclude: true),
            [2] = Plain(vpn: true), [3] = Plain(vpn: true), [4] = Plain(vpn: true),
        };
        var mm = New(conns);
        var a = Solo(Mix, 1);
        mm.Entry(a, 0);
        foreach (var am in new uint[] { 2, 3, 4 }) mm.Entry(Solo(Mix, am), 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Null(mm.Check(a.Myclient.NodeId, 31).Room);    // after the 30 s wait fallback
        Assert.Null(mm.Check(a.Myclient.NodeId, 125).Room);   // after every widening step
        Assert.Null(mm.Check(a.Myclient.NodeId, 149).Room);

        // the same four players match once nobody is on a VPN
        var conns2 = new Dictionary<uint, PlayerConn> { [1] = Plain(exclude: true), [2] = Plain(), [3] = Plain(), [4] = Plain() };
        var mm2 = New(conns2);
        var b = Solo(Mix, 1);
        mm2.Entry(b, 0);
        foreach (var am in new uint[] { 2, 3, 4 }) mm2.Entry(Solo(Mix, am), 0);
        Assert.NotNull(mm2.Check(b.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void A_vpn_user_who_excludes_vpns_still_matches_players_not_on_a_vpn()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = Plain(vpn: true),
            [2] = Plain(vpn: true, exclude: true), [3] = Plain(vpn: true), [4] = Plain(vpn: true),
        };
        var mm = New(conns);
        var a = Solo(Mix, 1);
        mm.Entry(a, 0);
        foreach (var am in new uint[] { 2, 3, 4 }) mm.Entry(Solo(Mix, am), 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 31).Room);
    }

    [Fact]
    public void Presence_vpn_reaches_the_player_list_and_older_clients_are_not_tagged()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 11, Name = "TUNNEL", Connection = "wired", Vpn = true, ExcludeVpn = true }, 1);
        store.Upsert(new PresenceReport { PilotId = 12, Name = "OLDER", Connection = "wired" }, 1);   // no vpn field
        var reply = store.Build(new Matchmaker.StatusCounts(2, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 60, 100, "t", 0, DateTime.UtcNow);
        var rows = reply.Players.ToDictionary(r => r.Name!);
        Assert.True(rows["TUNNEL"].Vpn);
        Assert.False(rows["OLDER"].Vpn);
        var json = JsonSerializer.Serialize(reply);
        Assert.Contains("\"vpn\":true", json);
        Assert.Equal((true, true), store.VpnOf(11, 2, 60));
        Assert.Equal((false, false), store.VpnOf(12, 2, 60));
        Assert.True(Assert.Single(store.OperatorSnapshot(2, 60), p => p.Name == "TUNNEL").Vpn);

        // the Client turns the VPN off: the next report clears it
        store.Upsert(new PresenceReport { PilotId = 11, Name = "TUNNEL", Connection = "wired" }, 3);
        Assert.Equal((false, false), store.VpnOf(11, 3, 60));
    }

    [Fact]
    public void An_older_clients_presence_json_without_vpn_reads_as_not_vpn()
    {
        var r = JsonSerializer.Deserialize<PresenceReport>("{\"pilotId\":5,\"name\":\"OLD\",\"connection\":\"wired\",\"vpnFuture\":1}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Null(r.Vpn);
        Assert.Null(r.ExcludeVpn);
        var n = JsonSerializer.Deserialize<PresenceReport>("{\"pilotId\":5,\"vpn\":true,\"excludeVpn\":true}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.True(n.Vpn);
        Assert.True(n.ExcludeVpn);
    }

    [Fact]
    public void Current_room_seats_carry_vpn()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101);
        w.Start();
        var a = w.Enter(la, OneOnOne, Plain(), waited: 1);
        w.Enter(la, OneOnOne, Plain(vpn: true), waited: 0);
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.False(Assert.Single(v.Seats, s => s.You).Vpn);
        Assert.True(Assert.Single(v.Seats, s => !s.You && !s.Cpu).Vpn);
        Assert.Contains("\"vpn\":true", JsonSerializer.Serialize(v));
    }

    [Fact]
    public void Federation_carries_the_vpn_flags_and_an_older_peer_reads_as_not_vpn()
    {
        var c = Plain(vpn: true, exclude: true);
        var back = ServerInfinite.Federation.FederationNode.ConnFrom(ServerInfinite.Federation.FederationNode.ConnTo(c));
        Assert.True(back.Vpn);
        Assert.True(back.ExcludeVpn);
        var older = ServerInfinite.Federation.FederationNode.ConnFrom(new JsonObject { ["k"] = "wired", ["p"] = "anyone" });
        Assert.False(older.Vpn);
        Assert.False(older.ExcludeVpn);
    }

    [Fact]
    public void Filter_note_tells_a_vpn_viewer_about_players_who_exclude_vpns()
    {
        var viewer = Plain(vpn: true);
        Assert.True(PlayerFilterNote.Blocks(viewer, Plain(exclude: true)));
        Assert.False(PlayerFilterNote.Blocks(viewer, Plain()));
        Assert.False(PlayerFilterNote.Blocks(Plain(), Plain(exclude: true)));
    }
}
