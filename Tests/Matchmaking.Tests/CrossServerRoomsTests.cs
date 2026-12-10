using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-10 cross-server rooms] Dec 10, 4:00-8:05 AM PT on three federated servers: cross-server Mix rooms played 16 of 87.
// Two US cabs were in 41 of them with players from Asia and Europe (1 played) and were matched with the same players again and
// again: on their host the relay hid every failure from the bench and the rematch cooldown, a lone local cab was never judged,
// and the cooldown did not recognize the cab once it came back with a new node id. A Taipei class team held its cross-server
// room for 42-65 s although Paris had let it go at 24 s (the partner cab never polls). One cab was the no-show seat of 12 rooms
// in a row and was never held. These tests drive the host side directly with Mix Match's 4-human rule.
public class CrossServerRoomsTests
{
    private const uint Mix = 23;
    private const string Home = "srv1-zzpeer000000000000";

    private static Client Cl(uint node, string? serial = null, string? ip = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial ?? $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1,
            GlobalIpaddress = ip ?? $"203.0.113.{node % 250}", LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48001, GlobalPort = 48001,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply, uint? partner = null, string? serial = null, string? ip = null, uint? am = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node, serial, ip), MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = am ?? node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        if (partner is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(p), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private sealed class Host
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        private int _ticket;

        public Host(double bench = 15, int release = 3, double cooldown = 30, bool countRelayed = true)
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, RematchCooldownSeconds = cooldown,
                BenchSeconds = bench, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, LogRoomFailNet = true,
                BenchRemoteCabs = true, CrossRoomReleaseReentries = release, BenchCountsRelayedRooms = countRelayed,
                FedEnabled = true, FedSelfId = "srv1-aahost00000000000000", CrossAfterSeconds = 0,
                Log = Log.Add,
            };
        }

        public uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        public void Search(Request.EntryMatching e, double at)
        {
            e.ApplyId = Apply(e.Myclient.NodeId);
            Assert.Equal(ErrorCode.Success, Mm.Entry(e, at));
        }

        public void Remote(double at, params uint[] nodes) =>
            Mm.IngestTickets(Home, nodes.Select(n => new FedTicketIn($"t{++_ticket}", Entry(n, 1), 30, new[] { PlayerConn.Default }, Array.Empty<string>())).ToList(), at, 0);

        /// <summary>The local entries search, the remote tickets arrive, and the host offers and commits one room.</summary>
        public Matchmaker.Room? Cross(IReadOnlyList<Request.EntryMatching> locals, params uint[] remotes)
        {
            T += 100;
            foreach (var e in locals) Mm.Cancel(e.Myclient.NodeId, T);
            foreach (var e in locals) Search(e, T);
            Remote(T, remotes);
            Mm.Check(locals[0].Myclient.NodeId, T + 0.5);
            var (offers, _) = Mm.TakeProposals();
            if (offers.Count == 0) return null;
            var p = Assert.Single(offers);
            Assert.True(Mm.HostPrepareCommit(p.OfferId, T + 0.6));
            var room = Mm.HostCommit(p.OfferId, T + 0.8);
            Assert.NotNull(room);
            Assert.Equal(4, room!.Humans);
            foreach (var e in locals) Mm.Check(e.Myclient.NodeId, T + 1);
            return room;
        }

        /// <summary>The load never finishes: the local cabs search again ~35 s after the match.</summary>
        public void Fail(IReadOnlyList<Request.EntryMatching> locals, params uint[] remotes)
        {
            Assert.True(Cross(locals, remotes) != null, string.Join("\n", Log.TakeLast(20)));
            T += 35;
            foreach (var e in locals) Search(e, T);
        }
    }

    [Fact]
    public void Config_defaults()
    {
        Assert.True(new OnlineMatchingConfigurations().BenchCountsRelayedRooms);
        Assert.False(new Matchmaker(3, true, 15, 1).BenchCountsRelayedRooms);
    }

    // ---------------- a team's partner never polls: the room is still let go ----------------

    [Fact]
    public void Cross_room_with_a_local_team_is_let_go_after_the_leader_and_the_solo_searched_again_three_times()
    {
        var h = new Host(bench: 0);
        var team = Entry(3001, 1, partner: 3002);
        var solo = Entry(3003, 1);
        var room = h.Cross(new[] { team, solo }, 9001);
        Assert.NotNull(room);
        var t = h.T;
        foreach (var dt in new[] { 9.0, 16.0 })
            foreach (var e in new[] { team, solo }) h.Search(e, t + dt);
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
        foreach (var e in new[] { team, solo }) h.Search(e, t + 23);
        // the partner (3002) never searched itself: it counts with its leader
        var line = Assert.Single(h.Log, l => l.Contains("release-dead-room"));
        Assert.Contains($"room={room!.RoomId}", line);
    }

    // ---------------- a lone local cab on the host ----------------

    [Fact]
    public void Lone_local_cab_that_fails_every_cross_room_with_different_remote_players_is_held()
    {
        var h = new Host();
        var us = new[] { Entry(4001, 1) };
        h.Fail(us, 9001, 9002, 9003);
        h.Fail(us, 9004, 9005, 9006);
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add"));
        h.Fail(us, 9001, 9005, 9007);      // its run 3; the remote cabs are at 2 or less
        var add = Assert.Single(h.Log, l => l.StartsWith("BENCH add cab="));
        Assert.Contains("node=4001 ", add);
        Assert.Contains("the only cab here in cross-server rooms", add);
        Assert.Equal(0, h.Mm.RemoteBenchCount);
        // held: no new offer with it while the hold lasts (it keeps searching, no CPU fill)
        h.T += 1;
        h.Remote(h.T, 9008, 9009, 9010);
        h.Mm.Check(4001, h.T);
        Assert.Empty(h.Mm.TakeProposals().New);
        // after the 15 s hold it is offered again
        h.T += 16;
        h.Remote(h.T, 9008, 9009, 9010);
        h.Mm.Check(4001, h.T);
        Assert.Single(h.Mm.TakeProposals().New);
    }

    [Fact]
    public void Lone_local_cab_failing_with_the_same_three_remote_cabs_is_not_blamed()
    {
        var h = new Host(cooldown: 0);
        var us = new[] { Entry(4001, 1) };
        for (var i = 0; i < 4; i++) h.Fail(us, 9001, 9002, 9003);   // the same four fail together: no clear common factor
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add"));
        Assert.Contains(h.Log, l => l.StartsWith("BENCH skip") && l.Contains("node=4001 "));
    }

    [Fact]
    public void Remote_cab_in_failed_rooms_with_a_lone_local_cab_is_judged_against_its_real_run()
    {
        // the remote cab 9001 is in every failed room; the local cab plays local rooms in between (its run resets)
        var h = new Host();
        var us = Entry(4001, 1);
        h.Fail(new[] { us }, 9001, 9002, 9003);
        h.Fail(new[] { us }, 9001, 9004, 9005);
        h.Fail(new[] { us }, 9001, 9006, 9007);   // 9001 at 3, the local cab at 3 too: nobody is the clear factor
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add"));
        h.Mm.Cancel(4001, h.T + 1);                            // that player leaves
        h.Fail(new[] { Entry(4002, 1) }, 9001, 9008, 9009);   // another local cab: 9001 at 4, the local cab at 1
        var add = Assert.Single(h.Log, l => l.StartsWith("BENCH add"));
        Assert.StartsWith("BENCH add remote", add);
        Assert.Contains("node=9001 ", add);
    }

    // ---------------- relayed rooms count ----------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_relayed_cross_room_counts_for_the_cooldown_only_when_relayed_rooms_count(bool countRelayed)
    {
        var h = new Host(bench: 0, countRelayed: countRelayed);
        h.Mm.RelayedInRoom = (_, _) => true;   // every seat's traffic went through the relay
        var locals = new[] { Entry(2001, 1), Entry(2002, 1), Entry(2003, 1) };
        h.Fail(locals, 9001);
        h.Remote(h.T + 2, 9001);
        h.Mm.Check(2001, h.T + 2);
        var again = h.Mm.TakeProposals().New;
        if (countRelayed)
        {
            Assert.Empty(again);
            Assert.Contains(h.Log, l => l.StartsWith("ROOM-FAIL"));
            Assert.Contains(h.Log, l => l.StartsWith("REMATCH-COOLDOWN defer") && l.Contains("failed-cross"));
        }
        else
        {
            Assert.Single(again);   // Dec 9 behavior: the same four are put together again at once
            Assert.DoesNotContain(h.Log, l => l.StartsWith("ROOM-FAIL"));
        }
    }

    // ---------------- the cooldown knows the cab, not just the node ----------------

    [Fact]
    public void Cooldown_recognizes_the_local_cab_after_a_new_credit_gives_it_a_new_node_id()
    {
        var h = new Host(bench: 0);
        var first = Entry(4001, 1, serial: "PCBUS1", ip: "198.51.100.20");
        h.Fail(new[] { first }, 9001, 9002, 9003);
        h.Mm.Cancel(4001, h.T + 1);
        // the same cab (same serial, same public address) searches again with a new node id
        var again = Entry(4003, 1, serial: "PCBUS1", ip: "198.51.100.20", am: 4001);
        h.Search(again, h.T + 2);
        h.Remote(h.T + 2, 9001, 9002, 9003);
        h.Mm.Check(4003, h.T + 2);
        Assert.Empty(h.Mm.TakeProposals().New);
        Assert.Contains(h.Log, l => l.StartsWith("REMATCH-COOLDOWN defer") && l.Contains("failed-cross") && l.Contains("4003+9001"));
        // after the cooldown they may meet again
        h.Remote(h.T + 33, 9001, 9002, 9003);
        h.Mm.Check(4003, h.T + 33);
        Assert.Single(h.Mm.TakeProposals().New);
    }
}
