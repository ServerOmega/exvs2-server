using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// PairPracticeSearch (default off): after a pair forms, never fill a CPU stand-in room. The duo stays queued
// (cabinets can sit in waiting practice with only the teammate) until a human team arrives. 4-human rooms from
// leftover Find-a-Partner pairs wait PairPracticeDwellSeconds (default 30). Direct Team Up searches still
// form a 4-human room immediately. Solos are never placed with the pair. CrossWorldTeamRooms stays false.
public class PairPracticeSearchTests
{
    private uint _node = 31000;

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

    private static Matchmaker New(List<string> log, bool practice = true, bool crossWorld = false)
    {
        return new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 18,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = crossWorld,
            LoneTeamVsCpu = false,
            PairNeverCpu = false,
            PairPracticeSearch = practice,
            PairSearchLog = true,
            PairHoldMaxSeconds = 20,
            Log = log.Add,
        };
    }

    [Fact]
    public void Default_is_off()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.False(mm.PairPracticeSearch);
        Assert.Equal(30, mm.PairPracticeDwellSeconds);
        var cfg = new ServerInfinite.Models.Config.OnlineMatchingConfigurations();
        Assert.False(cfg.PairPracticeSearch);
        Assert.Equal(30, cfg.PairPracticeDwellSeconds);
        Assert.False(cfg.CrossWorldTeamRooms);
    }

    [Fact]
    public void A_lone_pair_is_never_sent_to_a_cpu_room_even_after_the_hold_cap()
    {
        var log = new List<string>();
        var mm = New(log);
        uint a = _node += 2, b = _node += 2;
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b), 0));
        foreach (var t in new[] { 3.0, 10.0, 18.0, 22.9, 30.0, 60.0 })
            Assert.Null(mm.Check(a, t).Room);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("CPU stand-in") || l.Contains("team vs 2 CPU"));
        Assert.Contains(log, l => l.Contains("PAIR-SEARCH practice-search") && l.Contains("answer=WAIT") && l.Contains("no CPU fill"));
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void A_second_human_team_still_makes_a_four_human_room()
    {
        var mm = New(new List<string>());
        uint a = _node += 2, b = _node += 2, c = _node += 2, d = _node += 2;
        mm.Entry(Entry(a, b), 0);
        Assert.Null(mm.Check(a, 10).Room);
        mm.Entry(Entry(c, d), 12);
        var room = mm.Check(a, 13).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.DoesNotContain(room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
    }

    [Fact]
    public void Class_solos_are_never_put_with_the_pair()
    {
        var log = new List<string>();
        var mm = New(log);
        uint a = _node += 2, b = _node += 2, s1 = _node += 2, s2 = _node += 2;
        mm.Entry(Entry(a, b), 0);
        mm.Entry(Entry(s1, world: 13), 1);
        mm.Entry(Entry(s2, world: 13), 1);
        Assert.Null(mm.Check(a, 22.9).Room);
        Assert.Null(mm.Check(s1, 23.0).Room);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu"));
        // even well past the hold cap, the pair is still only the two humans, not mixed with the solos
        Assert.Null(mm.Check(a, 60.0).Room);
    }

    [Fact]
    public void Off_leaves_the_existing_20s_cpu_fill_in_place()
    {
        var log = new List<string>();
        var mm = New(log, practice: false);
        mm.PairNeverCpu = true;   // same as the current PairHoldMax policy
        uint a = _node += 2, b = _node += 2;
        mm.Entry(Entry(a, b), 0);
        Assert.Null(mm.Check(a, 19.7).Room);
        var r = mm.Check(a, 22.9);
        Assert.NotNull(r.Room);
        Assert.Equal(2, r.Room!.Humans);
        Assert.Equal(2, r.Room.Clients.Count(c => !Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }
}
