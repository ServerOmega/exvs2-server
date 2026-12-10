using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-10 team partner] A team partner never polls or fetches (only its leader does), so it is judged on its own seat by its relay
/// registration: the partner is struck, never its leader. A paired team whose room did not start is kept off other servers for a short time
/// (it still matches on its own server at once). NOTE: written without a build; see the report.</summary>
public class TeamPartnerAndHoldTests
{
    private const uint Mix = 23;
    private uint _node = 8500;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static Client Cl(uint node, string loc)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = loc, PrefCode = 13, GlobalIpaddress = $"203.0.113.{node % 250}", GlobalPort = 50000,
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint apply = 1)
    {
        var me = ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me, $"L{me}"), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    /// <summary>A team entry: the leader (the entry's own cab) and its partner (a group member on the same connection).</summary>
    private static Request.EntryMatching WithPartner(Request.EntryMatching leader, uint partnerNode, uint apply)
    {
        leader.ApplyId = apply;
        leader.Groups.Clear();
        leader.Groups.Add(new Request.EntryMatching.Group { Client = Cl(partnerNode, leader.Myclient.LocId), Player = new Player { BanapassportAmId = partnerNode } });
        return leader;
    }

    private static uint N(Request.EntryMatching e) => e.Myclient.NodeId;

    private static ulong SessionOf(string g) => ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string g) => Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
    private static IPEndPoint Ep(int seat) => new(IPAddress.Parse("203.0.113." + (seat + 1)), 1000 + seat);
    private static void Hello(RelayHub h, uint room, uint node, int slot, double t)
    {
        var g = h.GrantText(room, node, t)!;
        h.Handle(RelayWire.Build(RelayWire.Hello, slot, RelayWire.CtrlSlot, SessionOf(g), 1, new byte[] { 0 }, KeyOf(g)), Ep(slot), t);
    }
    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));
    private static int SlotOf(Matchmaker.Room room, uint node) => room.Clients.ToList().FindIndex(c => c.Client.NodeId == node);

    private static Matchmaker Relayed(List<string> log) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add, NoShowSeatSeconds = 0, NoShowRelaySeconds = 20,
        RelayUnsupportedRememberSeconds = 0,   // the partner rule does not need the relay-support marking
        BenchSeconds = 15, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, TeamCrossHoldSeconds = 30,
    };

    /// <summary>A team (leader polls, partner does not) + two solos get a room. The leader and the solos register at the relay at 3 s;
    /// the partner registers only when <paramref name="partnerRegisters"/>. The room is judged at 21 s.</summary>
    private (Request.EntryMatching Team, uint Partner, List<Request.EntryMatching> Solos, uint Room) Round(Matchmaker mm, RelayHub hub, Request.EntryMatching team, uint partner,
        double t, bool partnerRegisters = false, bool leaderRegisters = true)
    {
        var solos = new List<Request.EntryMatching> { Solo(), Solo() };
        mm.Entry(team, t);
        foreach (var s in solos) mm.Entry(s, t);
        var room = mm.Check(N(team), t + 1).Room;
        Assert.NotNull(room);
        foreach (var s in solos) Assert.NotNull(mm.Check(N(s), t + 1).Room);   // the partner never polls
        if (leaderRegisters) Hello(hub, room!.RoomId, N(team), SlotOf(room, N(team)), t + 3);
        foreach (var s in solos) Hello(hub, room!.RoomId, N(s), SlotOf(room, N(s)), t + 3);
        if (partnerRegisters) Hello(hub, room!.RoomId, partner, SlotOf(room, partner), t + 3);
        mm.Check(N(solos[0]), t + 22);   // any call sweeps
        return (team, partner, solos, room!.RoomId);
    }

    [Fact]
    public void A_team_partner_whose_seat_never_registered_is_a_no_show_and_only_the_partner_is_struck()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var leader = Solo();
        var partner = ++_node;
        double t = 0;
        for (var i = 0; i < 3; i++)
        {
            t += 100;
            var team = WithPartner(leader, partner, (uint)i + 1);
            var r = Round(mm, hub, team, partner, t);
            Assert.Contains(log, l => l.StartsWith($"NO-SHOW room={r.Room}") && l.Contains($"seats=[{partner}]") && l.Contains("team partner"));
            foreach (var e in r.Solos.Append(team)) mm.Cancel(N(e), t + 23);
        }
        Assert.Equal(3, log.Count(l => l.StartsWith("NO-SHOW room=")));
        // three in a row: the partner's cab is held for the bench time, the leader never is
        var add = Assert.Single(log, l => l.StartsWith("BENCH add"));
        Assert.Contains($"node={partner} ", add);
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH add") && l.Contains($"node={N(leader)} "));
        Assert.Contains("held out of matching for 15s", add);
    }

    [Fact]
    public void A_partner_is_not_judged_when_its_leaders_seat_did_not_register_either()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var leader = Solo();
        var partner = ++_node;
        var team = WithPartner(leader, partner, 1);
        Round(mm, hub, team, partner, 100, partnerRegisters: false, leaderRegisters: false);
        // two seats registered (the solos): not enough to say it is the partner and not the whole team
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
    }

    [Fact]
    public void A_partner_that_registered_is_not_a_no_show()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var leader = Solo();
        var partner = ++_node;
        Round(mm, hub, WithPartner(leader, partner, 1), partner, 100, partnerRegisters: true);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
    }

    // ---------------- team hold ----------------

    [Fact]
    public void A_team_whose_partner_never_showed_up_is_kept_off_other_servers_but_a_solo_is_not()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var leader = Solo();
        var partner = ++_node;
        var r = Round(mm, hub, WithPartner(leader, partner, 1), partner, 100);
        var hold = Assert.Single(log, l => l.StartsWith("TEAM-HOLD"));
        Assert.Contains("not sent to other servers for 30s", hold);
        Assert.Contains("it still matches here", hold);
        Assert.Equal(1, mm.TeamCrossHoldCount);
        Assert.DoesNotContain(log, l => l.StartsWith("TEAM-HOLD") && r.Solos.Any(s => l.Contains($"nodes=[{N(s)}]")));
    }

    [Fact]
    public void A_team_that_leaves_a_failed_room_within_a_minute_is_held_a_solo_that_does_is_not()
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add,
            BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, TeamCrossHoldSeconds = 30,
        };
        var leader = Solo();
        var partner = ++_node;
        var team = WithPartner(leader, partner, 1);
        var solos = new List<Request.EntryMatching> { Solo(), Solo() };
        mm.Entry(team, 100);
        foreach (var s in solos) mm.Entry(s, 100);
        Assert.NotNull(mm.Check(N(team), 101).Room);
        foreach (var s in solos) Assert.NotNull(mm.Check(N(s), 101).Room);
        mm.Check(N(team), 102);
        // the team searches again 30 s later: the room did not start
        WithPartner(team, partner, 2);
        mm.Entry(team, 130);
        Assert.Contains(log, l => l.StartsWith("TEAM-HOLD") && l.Contains(N(team).ToString()));

        // the same early leave by two solos only: no team, no hold
        var log2 = new List<string>();
        var mm2 = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log2.Add,
            BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, TeamCrossHoldSeconds = 30,
        };
        var es = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        foreach (var e in es) mm2.Entry(e, 100);
        foreach (var e in es) Assert.NotNull(mm2.Check(N(e), 101).Room);
        foreach (var e in es.Take(2)) { e.ApplyId = 2; mm2.Entry(e, 130); }
        Assert.DoesNotContain(log2, l => l.StartsWith("TEAM-HOLD"));
    }

    [Fact]
    public void Off_in_code_and_30_seconds_in_config()
    {
        Assert.Equal(0, new Matchmaker().TeamCrossHoldSeconds);
        Assert.Equal(30, new OnlineMatchingConfigurations().TeamCrossHoldSeconds);
    }

    // ---------------- cross-server rooms ----------------

    [Fact]
    public async Task CrossServerRoom_PartnerSeatNeverRegisters_TheTeamIsHeldOnItsHome()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm) { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; mm.TeamCrossHoldSeconds = 30; }
        var la = w.Add("la", 101, mmTweak: Tweak);
        var fr = w.Add("fr", 202, mmTweak: Tweak);
        w.Start();
        PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
        var team = w.Enter(fr, Mix, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(la, Mix, Wired());
        var s2 = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        var room = w.Room(fr, team.Node);
        Assert.NotNull(room);
        var host = w.Servers.Single(x => x.Mm.FedCounters().Committed == 1);
        var hub = host.Mm.Relay!;
        var partner = team.E.Groups[0].Client.NodeId;
        int Slot(uint node) => room!.Clients.ToList().FindIndex(c => c.Client.NodeId == node);
        // the leader and the two solos register; the partner (never used this relay) does not
        foreach (var n in new[] { team.Node, s1.Node, s2.Node }) Hello(hub, room!.RoomId, n, Slot(n), w.Now());
        w.Offset += 21;
        foreach (var sv in w.Servers) sv.Mm.Check(sv == fr ? team.Node : s1.Node, w.Now());
        await w.Pump(3);
        string All(FedServer sv) { lock (sv.Log) return string.Join("\n", sv.Log); }
        Assert.Contains($"seats=[{partner}]", All(host));
        Assert.Contains("team partner", All(host));
        // the team's home holds it, whether it hosted the room or not; the solos' home does not
        Assert.Contains("TEAM-HOLD", All(fr));
        Assert.DoesNotContain("TEAM-HOLD", All(la));
    }

    // ---------------- [2026-12-10 room outcome] ----------------

    [Fact]
    public void A_no_show_room_ends_with_reason_noshow_for_every_local_card()
    {
        var log = new List<string>();
        var mm = Relayed(log);
        var hub = Hub();
        mm.Relay = hub;
        var leader = Solo();
        var partner = ++_node;
        var r = Round(mm, hub, WithPartner(leader, partner, 1), partner, 100);
        Assert.Equal((r.Room, "noshow"), mm.LastRoomOutcome((uint)leader.Myplayer.BanapassportAmId));
        Assert.Equal((r.Room, "noshow"), mm.LastRoomOutcome((uint)r.Solos[0].Myplayer.BanapassportAmId));
    }

    [Fact]
    public void A_room_left_within_a_minute_ends_with_reason_failed_and_the_card_still_knows_after_searching_again()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
        };
        var es = Enumerable.Range(0, 4).Select(_ => Solo()).ToList();
        foreach (var e in es) mm.Entry(e, 100);
        uint roomId = 0;
        foreach (var e in es) roomId = mm.Check(N(e), 101).Room!.RoomId;
        foreach (var e in es.Take(2)) { e.ApplyId = 2; mm.Entry(e, 130); }
        Assert.Equal((roomId, "failed"), mm.LastRoomOutcome((uint)es[0].Myplayer.BanapassportAmId));
    }

    [Fact]
    public void QueueCount_is_the_searching_cards_compatible_humans_out_of_four_and_null_when_not_searching()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1) { StaleAfter = 1e6, NoCpuPartner = true };
        var es = Enumerable.Range(0, 3).Select(_ => Solo()).ToList();
        foreach (var e in es) mm.Entry(e, 100);
        Assert.Equal((3, 4), mm.QueueCount((uint)es[0].Myplayer.BanapassportAmId, 101));
        Assert.Null(mm.QueueCount(999_999, 101));
        Assert.Null(mm.QueueCount(0, 101));
    }
}
