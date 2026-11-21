using System.Text.Json;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-20 player region] Players choose their own region (or None); the server's region is only the
// fallback for players who haven't picked (and old Clients). "Same region only" is an optional filter that widens.
public class PlayerRegionTests
{
    private uint _node = 5000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 20 }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker New(Func<uint, PlayerConn> of) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 }, ConnectionOf = of,
        };

    private static PlayerConn R(string? region, bool same = false, bool noWiden = false) =>
        new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, Region = region, SameRegion = same, NoWiden = noWiden };

    [Theory]
    [InlineData("jp", "JP")]
    [InlineData(" TWN ", "TWN")]
    [InlineData("none", RegionCodes.None)]
    [InlineData("None", RegionCodes.None)]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("Mars", "")]
    [InlineData("USA", "")]
    public void Player_choice_is_validated_against_the_fixed_list(string? input, string expected) =>
        Assert.Equal(expected, RegionCodes.CleanPlayer(input));

    [Fact]
    public void Resolve_own_pick_wins_none_hides_unset_falls_back()
    {
        Assert.Equal("JP", RegionCodes.Resolve("JP", "NA"));
        Assert.Null(RegionCodes.Resolve("none", "NA"));          // None never falls back
        Assert.Equal("NA", RegionCodes.Resolve("", "NA"));
        Assert.Equal("NA", RegionCodes.Resolve("Mars", "NA"));   // invalid = not set
        Assert.Null(RegionCodes.Resolve(null, null));
        Assert.Equal("", RegionCodes.Clean(RegionCodes.None));   // a server can't be "NONE"
    }

    private static PlayerListReply Build(PlayerPresenceStore s, IReadOnlyList<LiveCabinet>? live = null) =>
        s.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), live ?? Array.Empty<LiveCabinet>(), 5, 90, 200, "t", 5, DateTime.UtcNow);

    [Fact]
    public void Players_rows_carry_the_players_own_region_none_or_the_server_fallback()
    {
        var s = new PlayerPresenceStore { RegionCode = () => "NA" };
        s.Upsert(new PresenceReport { PilotId = 1, Name = "Own", Region = "jp" }, 1);
        s.Upsert(new PresenceReport { PilotId = 2, Name = "Hid", Region = "none" }, 1);
        s.Upsert(new PresenceReport { PilotId = 3, Name = "Old" }, 1);                    // old Client: no field
        s.Upsert(new PresenceReport { PilotId = 4, Name = "Bad", Region = "Atlantis" }, 1);
        var r = Build(s);
        Assert.Equal("NA", r.Region);                                                      // reply = the server's own tag
        var by = r.Players.ToDictionary(p => p.Name!, p => p.Region);
        Assert.Equal("JP", by["Own"]);
        Assert.Equal("none", by["Hid"]);
        Assert.Equal("NA", by["Old"]);
        Assert.Equal("NA", by["Bad"]);
        Assert.Contains("\"region\":\"none\"", JsonSerializer.Serialize(r));

        // a cab searching without presence still gets the server's region; with presence, the player's pick
        var live = Build(s, new[] { new LiveCabinet(1, "searching", "w", 0), new LiveCabinet(99, "searching", "w", 0) });
        Assert.Equal("JP", live.Players[0].Region);
        Assert.Equal("NA", live.Players[1].Region);

        // changing the pick back to "not set" falls back again (the field is sent on every presence)
        s.Upsert(new PresenceReport { PilotId = 1, Name = "Own", Region = "" }, 2);
        Assert.Equal("NA", Build(s).Players.Single(p => p.Name == "Own").Region);
    }

    [Fact]
    public void None_is_carried_even_when_the_server_has_no_region()
    {
        var s = new PlayerPresenceStore();
        s.Upsert(new PresenceReport { PilotId = 1, Name = "A", Region = "NONE" }, 1);
        s.Upsert(new PresenceReport { PilotId = 2, Name = "B" }, 1);
        var r = Build(s);
        Assert.Null(r.Region);
        Assert.Equal("none", r.Players.Single(p => p.Name == "A").Region);
        Assert.Null(r.Players.Single(p => p.Name == "B").Region);
    }

    [Fact]
    public void RegionOf_uses_the_pick_and_treats_none_as_unknown()
    {
        var s = new PlayerPresenceStore { RegionCode = () => "EU" };
        s.Upsert(new PresenceReport { PilotId = 1, Region = "KR", RegionFilter = "same" }, 0);
        s.Upsert(new PresenceReport { PilotId = 2, Region = "none", RegionFilter = "same" }, 0);
        s.Upsert(new PresenceReport { PilotId = 3 }, 0);
        Assert.Equal(("KR", true), s.RegionOf(1, 1, 90));
        Assert.Equal(((string?)null, true), s.RegionOf(2, 1, 90));
        Assert.Equal(("EU", false), s.RegionOf(3, 1, 90));
        Assert.Null(s.RegionOf(3, 500, 90));
    }

    [Fact]
    public void RegionAllowed_rules()
    {
        Assert.True(ConnectionFilter.RegionAllowed(R("NA"), R("JP")));                    // nobody asked
        Assert.False(ConnectionFilter.RegionAllowed(R("NA", true), R("JP")));
        Assert.False(ConnectionFilter.RegionAllowed(R("NA"), R("JP", true)));             // the other side's choice counts too
        Assert.True(ConnectionFilter.RegionAllowed(R("NA", true), R("NA")));
        Assert.True(ConnectionFilter.RegionAllowed(R("NA", true), R(null)));              // None / unknown = any
        Assert.True(ConnectionFilter.RegionAllowed(R(null, true), R("JP")));
    }

    [Fact]
    public void Team_region_is_common_or_unknown_and_same_region_widens_at_the_first_step()
    {
        Assert.Equal("JP", ConnectionFilter.Combine(new[] { R("JP"), R("JP") }).Region);
        Assert.Null(ConnectionFilter.Combine(new[] { R("JP"), R("KR") }).Region);
        Assert.Null(ConnectionFilter.Combine(new[] { R("JP"), R(null) }).Region);
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true), R("JP") }).SameRegion);
        Assert.False(ConnectionFilter.Combine(new[] { R("JP", true) }, 1, 2).SameRegion);
        Assert.True(ConnectionFilter.Combine(new[] { R("JP", true, noWiden: true) }, 2, 2).SameRegion);
    }

    [Fact]
    public void Same_region_only_keeps_other_regions_apart_until_widening()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = R("NA", true), [2] = R("JP"), [3] = R("NA"), [4] = R(null) };
        PlayerConn Of(uint am) => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default;

        var mm = New(Of);
        var a = Entry(1); var b = Entry(2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 30).Room);
        Assert.True(mm.ConnFilterBlocks > 0);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 61).Room);               // first widening step: any region

        var mm2 = New(Of);
        var c = Entry(1); var d = Entry(3);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 1).Room);               // same region at once

        var mm3 = New(Of);
        var e = Entry(1); var f = Entry(4);
        mm3.Entry(e, 0); mm3.Entry(f, 0);
        Assert.NotNull(mm3.Check(e.Myclient.NodeId, 1).Room);               // None counts as any
    }

    [Fact]
    public void Service_applies_the_player_region_and_the_server_switch()
    {
        var presence = new PlayerPresenceStore { RegionCode = () => "NA" };
        var opts = new ConnectionFilterConfigurations { Enabled = true };
        var svc = new ConnectionFilterService(presence, opts, clock: () => 1);
        presence.Upsert(new PresenceReport { PilotId = 7, Region = "eu", RegionFilter = "same" }, 0);
        var c = svc.Lookup(7, 1);
        Assert.Equal("EU", c.Region);
        Assert.True(c.SameRegion);
        var st = svc.Status(7, 1);
        Assert.Equal("EU", st.Region);
        Assert.True(st.SameRegion);
        opts.RegionFilter = false;
        Assert.False(svc.Lookup(7, 1).SameRegion);
        Assert.Equal("EU", svc.Lookup(7, 1).Region);
    }
}
