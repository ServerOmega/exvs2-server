using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// 2026-11-26 6:16 PT: a results-screen Team Up pair stayed in phase 0 with no start-up handshake
// because CheckMatching WAIT returned an empty client list. TeamUpWaitPracticeRoster sends the
// two cabinets (LAN addresses for a same-shop pair) without committing a room.
public class TeamUpWaitPracticeRosterTests
{
    private uint _node = 31000;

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

    private static Matchmaker NewMm(List<string>? log = null, bool roster = true)
    {
        return new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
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
            SamePublicIpUseLan = false, // practice list rewrites LAN even when this is off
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
    public void Default_is_off_and_true_enables_it()
    {
        // Default false after the 2026-11-26 7:00 PT test showed the 2-client list is harmful.
        Assert.False(new Matchmaker(3, true, 15, 1).TeamUpWaitPracticeRoster);
        Assert.True(new Matchmaker(3, true, 15, 1) { TeamUpWaitPracticeRoster = true }.TeamUpWaitPracticeRoster);
    }

    [Fact]
    public void Waiting_team_up_pair_gets_a_two_client_list_and_no_room()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0));
        var check = mm.Check(a, 3);
        Assert.Equal(ErrorCode.Success, check.Code);
        Assert.Null(check.Room);
        var roster = mm.PracticeRosterFor(a, 3);
        Assert.NotNull(roster);
        Assert.Equal(2, roster!.Count);
        Assert.All(roster, x => Assert.Equal(0u, x.Group));
        Assert.Contains(roster, x => x.Client.NodeId == a);
        Assert.Contains(roster, x => x.Client.NodeId == b);
        var partner = roster.First(x => x.Client.NodeId == b).Client;
        Assert.Equal("192.168.1.12", partner.GlobalIpaddress);
        Assert.Equal(48003u, partner.GlobalPort);
        var self = roster.First(x => x.Client.NodeId == a).Client;
        Assert.Equal("203.0.113.9", self.GlobalIpaddress);
        Assert.DoesNotContain(log, l => l.Contains("XMATCH") || l.Contains("ROOM-END") || l.StartsWith("matchlog"));
        Assert.Contains(log, l => l.Contains("PRACTICE-ROSTER") && l.Contains($"for={a}"));
        // one log line even if we ask again
        mm.PracticeRosterFor(a, 6);
        Assert.Equal(1, log.Count(l => l.Contains("PRACTICE-ROSTER") && l.Contains($"for={a}")));
    }

    [Fact]
    public void Partner_poll_also_gets_the_list_with_the_other_cabinet_on_lan()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0);
        Assert.Null(mm.Check(b, 3).Room);
        var roster = mm.PracticeRosterFor(b, 3);
        Assert.NotNull(roster);
        var partner = roster!.First(x => x.Client.NodeId == a).Client;
        Assert.Equal("192.168.1.10", partner.GlobalIpaddress);
        Assert.Equal(48001u, partner.GlobalPort);
    }

    [Fact]
    public void Different_public_ips_are_not_rewritten_to_lan()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        var ca = Cl(a, "203.0.113.9", 48001, "192.168.1.10", 48001);
        var cb = Cl(b, "198.51.100.2", 48003, "10.0.0.8", 48003);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0);
        var roster = mm.PracticeRosterFor(a, 3);
        Assert.NotNull(roster);
        var partner = roster!.First(x => x.Client.NodeId == b).Client;
        Assert.Equal("198.51.100.2", partner.GlobalIpaddress);
        Assert.Equal(48003u, partner.GlobalPort);
    }

    [Fact]
    public void Off_leaves_wait_with_no_client_list()
    {
        var mm = NewMm(roster: false);
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0);
        Assert.Null(mm.Check(a, 3).Room);
        Assert.Null(mm.PracticeRosterFor(a, 3));
    }

    [Fact]
    public void Solo_wait_is_unchanged()
    {
        var mm = NewMm();
        var s = _node += 2;
        mm.Entry(Entry(s, world: 13, leaderCl: Cl(s, "203.0.113.9", 48001, "192.168.1.10", 48001)), 0);
        Assert.Equal(ErrorCode.Success, mm.Check(s, 3).Code);
        Assert.Null(mm.Check(s, 3).Room);
        Assert.Null(mm.PracticeRosterFor(s, 3));
    }

    [Fact]
    public void A_second_human_team_still_commits_a_four_human_room_not_a_practice_list()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        var (c, d) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0);
        Assert.Null(mm.Check(a, 10).Room);
        Assert.NotNull(mm.PracticeRosterFor(a, 10));
        mm.Entry(Entry(c, d), 12);
        var r = mm.Check(a, 13);
        Assert.NotNull(r.Room);
        Assert.Equal(4, r.Room!.Humans);
        Assert.DoesNotContain(r.Room.Clients, x => !Matchmaker.Unit.IsHuman(x.Client));
        Assert.Null(mm.PracticeRosterFor(a, 13));
        Assert.True(mm.CrossWorldTeamRooms == false);
    }

    [Fact]
    public void Solos_are_never_placed_with_the_waiting_pair()
    {
        var log = new List<string>();
        var mm = NewMm(log);
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, leaderCl: ca, memberCl: cb), 0);
        mm.Entry(Entry(_node += 2, world: 13), 1);
        mm.Entry(Entry(_node += 2, world: 13), 1);
        Assert.Null(mm.Check(a, 60).Room);
        Assert.NotNull(mm.PracticeRosterFor(a, 60));
        Assert.DoesNotContain(log, l => l.Contains("vs-cpu") || l.Contains("XMATCH"));
    }

    [Fact]
    public void Cancel_grace_keeps_the_practice_list_and_resumes_the_same_search()
    {
        var mm = NewMm();
        var (a, b) = Pair();
        var (ca, cb) = SameShop(a, b);
        mm.Entry(Entry(a, b, apply: 2, leaderCl: ca, memberCl: cb), 0);
        Assert.NotNull(mm.PracticeRosterFor(a, 3));
        mm.Cancel(a, 26, applyId: 2); // swallowed
        Assert.Null(mm.Check(a, 27).Room);
        Assert.NotNull(mm.PracticeRosterFor(a, 27));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(a, b, apply: 3, leaderCl: ca, memberCl: cb), 40));
        Assert.Null(mm.Check(a, 41).Room);
        Assert.NotNull(mm.PracticeRosterFor(a, 41));
    }
}
