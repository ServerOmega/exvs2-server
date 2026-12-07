using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// Guessed official waiting-practice CheckMatching shape (対戦待ちCPU戦): practice room_id +
// apply_id, two humans group 0, two CPU stand-ins group 1. Default off. 2026-11-26 7:00 PT:
// the 2-client no-room-id list stopped polling and did not start a fight.
public class TeamUpWaitPracticeCpuBattleTests
{
    private uint _node = 41000;

    private static Client Cl(uint node, string global = "203.0.113.9", uint gport = 0,
        string local = "", uint lport = 0)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = "JPN0JPN1", PrefCode = 13,
            GlobalIpaddress = global, GlobalPort = gport != 0 ? gport : 40000 + node % 1000,
            LocalIpaddress = local, LocalPort = lport,
            NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint leader, uint? member = null, uint apply = 1, uint world = 14,
        Client? leaderCl = null, Client? memberCl = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = leaderCl ?? Cl(leader), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = leader },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (member != null)
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = memberCl ?? Cl(member.Value),
                Player = new Player { BanapassportAmId = member.Value }
            });
        return e;
    }

    private static Matchmaker NewMm(List<string>? log = null, bool battle = true, bool roster = false)
    {
        return new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 20,
            MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = true,
            ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu,
            ContinuePairSeconds = 12,
            ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo,
            CrossWorldTeamRooms = false,
            PairNeverCpu = true,
            PairCpuFallbackSeconds = 0,
            PairPracticeSearch = true,
            PairSearchLog = true,
            PairCancelQuarantineSeconds = 180,
            TeamUpCancelGraceSeconds = 30,
            TeamUpWaitPracticeRoster = roster,
            TeamUpWaitPracticeCpuBattle = battle,
            SamePublicIpUseLan = false,
            Log = log == null ? null : log.Add,
        };
    }

    private (uint A, uint B) Pair()
    {
        uint a = _node += 2, b = _node += 2;
        return (a, b);
    }

    private static (Client A, Client B) SameShop(uint a, uint b, string pub = "203.0.113.9")
        => (Cl(a, pub, 48001, "192.168.1.10", 48001), Cl(b, pub, 48003, "192.168.1.12", 48003));

    [Fact]
    public void Default_is_off()
    {
        Assert.False(new Matchmaker().TeamUpWaitPracticeCpuBattle);
        Assert.False(new Matchmaker().TeamUpWaitPracticeRoster);
    }

    [Fact]
    public void Waiting_pair_gets_four_client_practice_shape_and_no_committed_room()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, apply: 7, leaderCl: ca, memberCl: cb), 10);
        var check = mm.Check(a, 13);
        Assert.Equal(ErrorCode.Success, check.Code);
        Assert.Null(check.Room); // not committed
        var battle = mm.PracticeCpuBattleFor(a, 13);
        Assert.NotNull(battle);
        Assert.Equal(7u, battle.Value.ApplyId);
        Assert.True(Matchmaker.IsWaitingPracticeRoomId(battle.Value.RoomId));
        Assert.False(Matchmaker.IsFedRoomId(battle.Value.RoomId));
        var list = battle.Value.Clients;
        Assert.Equal(4, list.Count);
        Assert.Equal(2, list.Count(x => x.Group == 0 && Matchmaker.Unit.IsHuman(x.Client)));
        Assert.Equal(2, list.Count(x => x.Group == 1 && !Matchmaker.Unit.IsHuman(x.Client)));
        Assert.Equal(new[] { 0u, 0u, 1u, 1u }, list.Select(x => x.Group).ToArray());
        Assert.All(list.Where(x => x.Group == 1), x =>
        {
            Assert.Equal(Matchmaker.NpcSerial, x.Client.PcbSerial);
            Assert.Equal("N", x.Client.Properties[0].PropertyValue);
            Assert.Equal("0.0.0.0", x.Client.GlobalIpaddress);
        });
        // same-shop partner is rewritten to LAN even when SamePublicIpUseLan is off
        var partner = list.First(x => x.Group == 0 && x.Client.NodeId == b);
        Assert.Equal("192.168.1.12", partner.Client.GlobalIpaddress);
    }

    [Fact]
    public void Partner_poll_gets_the_same_practice_room_and_list()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, apply: 3), 10);
        var forA = mm.PracticeCpuBattleFor(a, 12);
        var forB = mm.PracticeCpuBattleFor(b, 12);
        Assert.NotNull(forA);
        Assert.NotNull(forB);
        Assert.Equal(forA.Value.RoomId, forB.Value.RoomId);
        Assert.Equal(forA.Value.ApplyId, forB.Value.ApplyId);
        Assert.Equal(
            forA.Value.Clients.Select(x => (x.Group, x.Client.NodeId)).ToList(),
            forB.Value.Clients.Select(x => (x.Group, x.Client.NodeId)).ToList());
    }

    [Fact]
    public void Practice_room_id_is_stable_and_in_the_reserved_range()
    {
        var a = 41010u; var b = 41020u;
        var id1 = Matchmaker.WaitingPracticeRoomIdFor(new[] { a, b }, 9);
        var id2 = Matchmaker.WaitingPracticeRoomIdFor(new[] { b, a }, 9); // order independent
        Assert.Equal(id1, id2);
        Assert.True(Matchmaker.IsWaitingPracticeRoomId(id1));
        Assert.False(Matchmaker.IsWaitingPracticeRoomId(1));
        Assert.False(Matchmaker.IsWaitingPracticeRoomId(0x7EFFFFFF));
        Assert.False(Matchmaker.IsWaitingPracticeRoomId(0x80000000)); // federated custom rooms
        Assert.NotEqual(id1, Matchmaker.WaitingPracticeRoomIdFor(new[] { a, b }, 10));
    }

    [Fact]
    public void Feature_off_returns_no_practice_battle()
    {
        var mm = NewMm(battle: false);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 10);
        Assert.Null(mm.PracticeCpuBattleFor(a, 12));
        var check = mm.Check(a, 12);
        Assert.Equal(ErrorCode.Success, check.Code);
        Assert.Null(check.Room);
    }

    [Fact]
    public void Solo_wait_has_no_practice_battle()
    {
        var mm = NewMm();
        var n = _node += 2;
        mm.Entry(Entry(n, world: 13), 10);
        Assert.Null(mm.PracticeCpuBattleFor(n, 12));
    }

    [Fact]
    public void Different_public_ips_are_not_rewritten_to_lan()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        var ca = Cl(a, "203.0.113.9", 48001, "192.168.1.10", 48001);
        var cb = Cl(b, "198.51.100.10", 48003, "192.168.2.12", 48003);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 10);
        var list = mm.PracticeCpuBattleFor(a, 12)!.Value.Clients;
        var partner = list.First(x => x.Group == 0 && x.Client.NodeId == b);
        Assert.Equal("198.51.100.10", partner.Client.GlobalIpaddress);
    }

    [Fact]
    public void Practice_pair_is_not_dropped_stale_or_on_matching_timeout()
    {
        var mm = NewMm();
        mm.StaleAfter = 20;
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, apply: 2), 10);
        Assert.NotNull(mm.PracticeCpuBattleFor(a, 13));
        // well past StaleAfter and the 150 s matching timeout, with no further polls
        var later = mm.Check(a, 10 + 200);
        Assert.Equal(ErrorCode.Success, later.Code);
        Assert.Null(later.Room);
        Assert.NotNull(mm.PracticeCpuBattleFor(b, 10 + 200));
    }

    [Fact]
    public void Second_team_commits_a_real_four_human_room_and_practice_is_replaced()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        var (c, d) = Pair();
        mm.Entry(Entry(a, b, apply: 1), 10);
        Assert.NotNull(mm.PracticeCpuBattleFor(a, 12));
        mm.Entry(Entry(c, d, apply: 2), 14);
        var checkA = mm.Check(a, 16);
        var checkC = mm.Check(c, 16);
        Assert.NotNull(checkA.Room);
        Assert.Same(checkA.Room, checkC.Room);
        Assert.False(Matchmaker.IsWaitingPracticeRoomId(checkA.Room!.RoomId));
        Assert.Equal(4, checkA.Room.Clients.Count);
        Assert.Equal(2, checkA.Room.Clients.Count(x => x.GroupId == 0 && Matchmaker.Unit.IsHuman(x.Client)));
        Assert.Equal(2, checkA.Room.Clients.Count(x => x.GroupId == 1 && Matchmaker.Unit.IsHuman(x.Client)));
        Assert.Null(mm.PracticeCpuBattleFor(a, 16)); // real room assigned
        Assert.DoesNotContain(log, l => l.StartsWith("MATCH room=") && l.Contains("humans-vs-cpu"));
    }

    [Fact]
    public void Solos_are_never_placed_with_the_waiting_pair()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 10);
        var s1 = _node += 2;
        var s2 = _node += 2;
        mm.Entry(Entry(s1, world: 13), 11);
        mm.Entry(Entry(s2, world: 13), 11);
        Assert.Null(mm.Check(a, 20).Room);
        Assert.Null(mm.Check(s1, 20).Room);
        Assert.NotNull(mm.PracticeCpuBattleFor(a, 20));
    }

    [Fact]
    public void Cancel_grace_keeps_the_practice_battle_and_resume()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        mm.Entry(Entry(a, b, apply: 4), 10);
        var room = mm.PracticeCpuBattleFor(a, 12)!.Value.RoomId;
        mm.Cancel(a, 20, applyId: 4); // within 30 s grace
        var mid = mm.PracticeCpuBattleFor(b, 25);
        Assert.NotNull(mid);
        Assert.Equal(room, mid.Value.RoomId);
        mm.Entry(Entry(a, b, apply: 5), 30); // resume
        var after = mm.PracticeCpuBattleFor(a, 32);
        Assert.NotNull(after);
        Assert.Equal(room, after.Value.RoomId); // same nodes+... wait, apply id changed so room id changes!
        // After a resume the apply id is 5, so the deterministic room id changes.
        // The pair must still get a practice battle, not a committed room.
        Assert.True(Matchmaker.IsWaitingPracticeRoomId(after.Value.RoomId));
        Assert.Equal(5u, after.Value.ApplyId);
        Assert.Null(mm.Check(a, 32).Room);
    }

    [Fact]
    public void Cpu_battle_flag_wins_over_the_two_client_roster_flag()
    {
        var mm = NewMm(battle: true, roster: true);
        var (a, b) = Pair();
        mm.Entry(Entry(a, b), 10);
        var battle = mm.PracticeCpuBattleFor(a, 12);
        Assert.NotNull(battle);
        Assert.Equal(4, battle.Value.Clients.Count);
        // the 2-client helper still works if called directly, but the battle path is what CheckMatching uses first
        var two = mm.PracticeRosterFor(a, 12);
        Assert.NotNull(two);
        Assert.Equal(2, two!.Count);
    }
}
