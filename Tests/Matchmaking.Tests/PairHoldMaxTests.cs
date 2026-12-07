using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// Black-screen fix (4-cab test 2026-11-23 12:10 PT): a held lone duo (PairNeverCpu) stalled its waiting practice at
// ~28 s, got the partner-lost popup and a black screen. PairHoldMaxSeconds gives it the team vs 2 CPU stand-ins room
// first; 4-human rooms still win, and a solo is never put with the pair.
public class PairHoldMaxTests
{
    private uint _node = 21000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"H{node}", LocId = "JPN0JPN1", PrefCode = 13, GlobalIpaddress = "203.0.113.1",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint leader, uint? member = null, uint apply = 1, uint world = 14)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(leader), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(member.Value), Player = new Player { BanapassportAmId = member.Value } });
        return e;
    }

    /// <summary>The VPS policy on 2026-11-23 (server.json): NoCpuPartner, PairNeverCpu, ContinuePairSeconds 24,
    /// CrossWorldTeamRooms off, LoneTeamVsCpu off.</summary>
    private static Matchmaker New(List<string> log, double holdMax)
    {
        return new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 24,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = false,
            LoneTeamVsCpu = false,
            PairNeverCpu = true,
            PairSearchLog = true,
            PairHoldMaxSeconds = holdMax,
            Log = log.Add,
        };
    }

    [Fact]
    public void Default_is_off_in_the_class_and_on_at_20s_in_the_config()
    {
        Assert.Equal(0, new Matchmaker(3, true, 15, 1).PairHoldMaxSeconds);
        Assert.Equal(20, new ServerInfinite.Models.Config.OnlineMatchingConfigurations().PairHoldMaxSeconds);
    }

    [Fact]
    public void A_held_duo_gets_team_vs_two_cpu_before_the_28s_stall()
    {
        var log = new List<string>();
        var mm = New(log, 20);
        uint a = _node += 2, b = _node += 2;
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b), 0));
        foreach (var t in new[] { 3.4, 6.8, 10.0, 13.3, 16.5, 19.7 })
            Assert.Null(mm.Check(a, t).Room);
        var r = mm.Check(a, 22.9);
        Assert.Equal(ErrorCode.Success, r.Code);
        Assert.NotNull(r.Room);
        Assert.Equal(2, r.Room!.Humans);
        Assert.Equal(2, r.Room.Clients.Count(c => !Matchmaker.Unit.IsHuman(c.Client)));
        // both humans on one side, the two CPU stand-ins on the other: no human gets a CPU partner
        var humanGroups = r.Room.Clients.Where(c => Matchmaker.Unit.IsHuman(c.Client)).Select(c => c.GroupId).Distinct().ToList();
        Assert.Single(humanGroups);
        Assert.All(r.Room.Clients.Where(c => !Matchmaker.Unit.IsHuman(c.Client)), c => Assert.NotEqual(humanGroups[0], c.GroupId));
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH vs-cpu") && l.Contains("answer=ROOM"));
        // the partner gets the same room
        Assert.Equal(r.Room.RoomId, mm.Check(b, 23.0).Room?.RoomId);
    }

    [Fact]
    public void Zero_keeps_the_old_hold()
    {
        var log = new List<string>();
        var mm = New(log, 0);
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a, b), 0);
        foreach (var t in new[] { 22.9, 30.0, 60.0 })
            Assert.Null(mm.Check(a, t).Room);
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }

    [Fact]
    public void A_second_duo_before_20s_still_makes_a_four_human_room()
    {
        var mm = New(new List<string>(), 20);
        uint a = _node += 2, b = _node += 2, c = _node += 2, d = _node += 2;
        mm.Entry(Entry(a, b), 0);
        Assert.Null(mm.Check(a, 10).Room);
        mm.Entry(Entry(c, d), 12);
        var room = mm.Check(a, 13).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void Class_solos_waiting_in_the_solo_world_are_never_put_with_the_pair()
    {
        var log = new List<string>();
        var mm = New(log, 20);
        uint a = _node += 2, b = _node += 2, s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(a, b), 0);
        mm.Entry(Entry(s1, world: 13), 1);
        mm.Entry(Entry(s2, world: 13), 1);
        var room = mm.Check(a, 22.9).Room;
        Assert.NotNull(room);
        Assert.DoesNotContain(room!.Clients, c => c.Client.NodeId == s1 || c.Client.NodeId == s2);
        Assert.Equal(2, room.Humans);
    }
}
