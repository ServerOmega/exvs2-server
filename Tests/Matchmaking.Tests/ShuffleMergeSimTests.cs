using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// In-process timeline simulation of the three requested policies, against the 17ea295 behaviour.
// No VPS, no game, no cabinet. Evidence for the 1v1 hang is from hang-0034 / 0057 / 0114
// (official LM at 192.168.1.245; Fes 1on1 cleared, every 2-human Mix/Class room hung after SaveVsmOnResult).
public class ShuffleMergeSimTests
{
    private uint _node = 51000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"SIM{node}", LocId = "JPN0JPN1", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world, uint apply = 1)
    {
        var me = _node += 2;
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private Request.EntryMatching Team(uint world = 14, uint apply = 1)
    {
        var leader = _node += 2;
        var member = _node += 2;
        var e = Solo(world, apply);
        // Solo() already consumed two node ids in increments; rebuild a clean team entry.
        e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(leader), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Groups.Add(new Request.EntryMatching.Group
        {
            Client = Cl(member), Player = new Player { BanapassportAmId = member }
        });
        return e;
    }

    // VPS template policy as of 17ea295 (server.vps.json): short fill, NoCpuPartner, ContinuePair VsCpu at 18s.
    private static Matchmaker DeployedLike(List<string> log, bool practice = false, bool shuffleHold = false) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 18,
            ContinuePairAfterCpuSeconds = 2,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = false,
            PairNeverCpu = false,
            PairPracticeSearch = practice,
            PairHoldMaxSeconds = 20,
            ShuffleHoldForMerge = shuffleHold,
            SoloPairVsCpuSeconds = 0,
            PairSearchLog = true,
            Log = log.Add,
        };

    [Fact]
    public void Sim_deployed_class_team_gets_cpu_opponents_at_18s()
    {
        var log = new List<string>();
        var mm = DeployedLike(log);
        var team = Team(14);
        Assert.Equal(ErrorCode.Success, mm.Entry(team, 0));
        Assert.Null(mm.Check(team.Myclient.NodeId, 17.5).Room);
        var r = mm.Check(team.Myclient.NodeId, 18.5);
        Assert.NotNull(r.Room);
        Assert.Equal(2, r.Room!.Humans);
        Assert.Equal(2, r.Room.Clients.Count(c => !Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Contains(log, l => l.Contains("team vs 2 CPU"));
    }

    [Fact]
    public void Sim_PairPracticeSearch_keeps_the_class_team_queued_and_a_second_team_makes_a_2v2()
    {
        var log = new List<string>();
        var mm = DeployedLike(log, practice: true);
        var t1 = Team(14);
        mm.Entry(t1, 0);
        foreach (var t in new[] { 18.5, 22.9, 30.0, 60.0 })
            Assert.Null(mm.Check(t1.Myclient.NodeId, t).Room);
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("team vs 2 CPU"));
        var t2 = Team(14);
        mm.Entry(t2, 61);
        var room = mm.Check(t1.Myclient.NodeId, 62).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.All(room.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void Sim_deployed_NoCpuPartner_already_holds_two_mix_solos_and_merges_the_next_pair()
    {
        // With NoCpuPartner on (current VPS template) two Mix solos already wait; four become one 2v2.
        // ShuffleHoldForMerge is a safety net for the same rule if NoCpuPartner is turned off.
        var log = new List<string>();
        var mm = DeployedLike(log, shuffleHold: false);
        var a = Solo(23); var b = Solo(23);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 30).Room);
        var c = Solo(23); var d = Solo(23);
        mm.Entry(c, 31); mm.Entry(d, 32);
        var room = mm.Check(a.Myclient.NodeId, 33).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(log, l => l.StartsWith("NOCPU hold") && l.Contains("mix-match"));
    }

    [Fact]
    public void Sim_legacy_short_fill_makes_two_1v1s_that_never_merge_the_hang_shape()
    {
        // Pre-NoCpuPartner / short FillAfter (VPS template FillAfterSeconds=3): two Mix solos become a
        // 2-human room; the game adds CPU partners; results hang (hang-0057). A later 1v1 cannot join.
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, NoCpuPartner = false, ShuffleHoldForMerge = false, Log = log.Add,
        };
        var a = Solo(23); var b = Solo(23);
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = mm.Check(a.Myclient.NodeId, 5).Room;
        Assert.NotNull(first);
        Assert.Equal(2, first!.Humans);          // hang shape: game will add 2 CPUs
        var c = Solo(23); var d = Solo(23);
        mm.Entry(c, 6); mm.Entry(d, 7);
        var second = mm.Check(c.Myclient.NodeId, 12).Room;
        Assert.NotNull(second);
        Assert.Equal(2, second!.Humans);
        Assert.NotEqual(first.RoomId, second.RoomId);
    }

    [Fact]
    public void Sim_ShuffleHoldForMerge_saves_mix_solos_even_when_NoCpuPartner_is_off()
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, NoCpuPartner = false, ShuffleHoldForMerge = true, Log = log.Add,
        };
        var a = Solo(23); var b = Solo(23);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 20).Room);
        var c = Solo(23); var d = Solo(23);
        mm.Entry(c, 21); mm.Entry(d, 22);
        var room = mm.Check(a.Myclient.NodeId, 23).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(log, l => l.StartsWith("SHUFFLE hold"));
    }
}
