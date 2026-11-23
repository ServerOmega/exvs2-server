using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-11-23 release] Merged interaction of shared custom rooms, ping tiebreak, and the 20s pair-hold CPU fallback.
/// A room match stays exactly the room's members (ping must not pull in public searches); cross 1on1 stays FIFO
/// within a ping bucket; a held pair still gets a cross-server human team first, never consumes custom-room
/// members, and never fires while a cross offer is pending; teams are never matched with solos.
/// </summary>
public sealed class RoomsPingHoldInteractionTests : IDisposable
{
    private const uint RoomSolo = 6, RoomTeam = 7, OneOnOne = 20, ClassTeam = 14, ClassSolo = 13;
    private uint _node = 31000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rooms-ping-hold-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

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

    private Request.EntryMatching Entry(uint world, uint am, long attr2 = 0, uint? partner = null, long level = 0)
    {
        // leave a free node after each human so a CPU stand-in can use humanNode+1
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(_node += 2), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        if (partner is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(_node += 2), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static PlayerConn W(double? rtt) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = rtt is null ? 0 : 5, RttMs = rtt };

    private FedTicketIn Ticket(uint node, uint am, uint world, double waited, double rtt, uint? partner = null, long attr2 = 0)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(node), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        var conns = new List<PlayerConn> { W(rtt) };
        if (partner is uint p)
        {
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(node + 1), Player = new Player { BanapassportAmId = p } });
            conns.Add(W(rtt));
        }
        return new FedTicketIn(Guid.NewGuid().ToString("N"), e, waited, conns.ToArray(), Array.Empty<string>());
    }

    private Matchmaker Host(Dictionary<uint, PlayerConn> conns, Action<Matchmaker>? tweak = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 },
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            FedEnabled = true, FedSelfId = "la", FedRooms = true, FedRoomBlock = 101, CrossAfterSeconds = 10,
            PingTiebreak = true, PingTiebreakBucketMs = 20, PingTiebreakMaxWaitSeconds = 30,
            FedHopRttMs = h => h switch { "fr" => 150, "tw" => 10, _ => null },
        };
        tweak?.Invoke(mm);
        return mm;
    }

    // ---------------- ping + shared rooms ----------------

    [Fact]
    public async Task SharedRoomMatch_StaysExactlyTheRoomsMembers_PublicSearchersStayOut()
    {
        var w = new FedWorld();
        var sites = new List<(FedServer S, CustomRoomStore Store)>();
        foreach (var (name, block) in new[] { ("la", 101), ("fr", 202), ("tw", 303) })
        {
            var store = new CustomRoomStore(Path.Combine(_root, name, "custom_rooms.json"))
            {
                Zone = TimeZoneInfo.Utc, HomeBlock = () => (uint)block,
            };
            var st = store;
            var s = w.Add(name, block, crossAfter: 10, tweak: c => c.SharedRooms = true, mmTweak: mm =>
            {
                mm.PingTiebreak = true;
                mm.PingTiebreakBucketMs = 20;
                mm.CustomRoomFesRule = id => st.GetById(id)?.FesRuleType;
                mm.FedRoomOpenHere = id => st.GetById(id) != null;
            });
            sites.Add((s, store));
        }
        w.Start();
        var (la, laStore) = sites[0];
        var (fr, _) = sites[1];
        var (tw, _) = sites[2];
        foreach (var (s, store) in sites) _ = new ServerInfinite.Federation.FedRooms(store, s.Node, true);

        var room = laStore.Create((uint)(la.Block * 1_000_000 + 900_001), "owner").Room!;
        await w.Pump(1);

        // four room members, mixed pings (two far, two near) — the set must stay all four
        var far = new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 150 };
        var near = new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
        var a = w.Enter(la, RoomSolo, far, waited: 1, attr2: room.RoomId);
        var b = w.Enter(la, RoomSolo, far, waited: 1, attr2: room.RoomId);
        var c = w.Enter(tw, RoomSolo, near, waited: 1, attr2: room.RoomId);
        var d = w.Enter(fr, RoomSolo, near, waited: 1, attr2: room.RoomId);
        // public 1on1 and mix-match searchers with even better ping must not enter the room
        var p1 = w.Enter(la, OneOnOne, near, waited: 20);
        var p2 = w.Enter(fr, OneOnOne, near, waited: 20);
        var m1 = w.Enter(la, 23, near, waited: 20);
        var m2 = w.Enter(tw, 23, near, waited: 20);
        var m3 = w.Enter(fr, 23, near, waited: 20);
        var m4 = w.Enter(la, 23, near, waited: 20);
        await w.Pump(5);

        var rooms = new[] { (la, a.Node), (la, b.Node), (tw, c.Node), (fr, d.Node) }.Select(x => w.Room(x.Item1, x.Item2)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        Assert.Equal(4, rooms[0]!.Clients.Count);
        var roomNodes = rooms[0]!.Clients.Select(x => x.Client.NodeId).OrderBy(x => x).ToArray();
        Assert.Equal(new[] { a.Node, b.Node, c.Node, d.Node }.OrderBy(x => x), roomNodes);
        Assert.DoesNotContain(p1.Node, roomNodes);
        Assert.DoesNotContain(p2.Node, roomNodes);
        Assert.DoesNotContain(m1.Node, roomNodes);
        // the public 1on1 pair still matched each other
        var pr = w.Room(la, p1.Node);
        Assert.NotNull(pr);
        Assert.Equal(pr!.RoomId, w.Room(fr, p2.Node)!.RoomId);
        Assert.Equal(2, pr.Clients.Count);
    }

    [Fact]
    public void CrossOneOnOne_SamePingBucket_StaysFifo()
    {
        // fr waited longer (FIFO first) and is in the same ping bucket as tw (both hops scored as unknown/equal
        // when hop RTT is the same). With ping on, queue order must still win inside the bucket.
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20) };
        var mm = Host(conns, m => m.FedHopRttMs = h => 20);
        var a = Entry(OneOnOne, 101);
        mm.Entry(a, 0);
        mm.IngestTickets("fr", new[] { Ticket(8001, 2_000_001, OneOnOne, 8, 20) }, 5, 0);
        mm.IngestTickets("tw", new[] { Ticket(8002, 3_000_001, OneOnOne, 6, 20) }, 5, 0);
        mm.Check(a.Myclient.NodeId, 10.5);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.Equal(8001u, p.Remote.Single().LeaderNode);
        Assert.Equal(0, mm.PingTiebreakPicks);
    }

    // ---------------- pair-hold + rooms / cross fill ----------------

    private static void HoldPolicy(Matchmaker mm)
    {
        mm.NoCpuPartner = true;
        mm.PairNeverCpu = true;
        mm.PairHoldMaxSeconds = 20;
        mm.PairSearchLog = true;
        mm.CrossWorldTeamRooms = false;
        mm.LoneTeamVsCpu = false;
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu;
        mm.ContinuePairSeconds = 24;
    }

    [Fact]
    public void PairHold_PrefersACrossServerHumanTeamBeforeCpu()
    {
        var log = new List<string>();
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20), [102] = W(20) };
        var mm = Host(conns, m => { HoldPolicy(m); m.Log = log.Add; });
        var a = Entry(ClassTeam, 101, partner: 102);
        mm.Entry(a, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 19.5).Room);
        // a compatible remote team is already waiting: at 22s this must be a 4-human offer, not vs-CPU
        mm.IngestTickets("fr", new[] { Ticket(8100, 2_000_001, ClassTeam, 12, 20, partner: 2_000_002) }, 15, 0);
        var r = mm.Check(a.Myclient.NodeId, 22.0);
        Assert.Null(r.Room);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.Equal(4, p.Local.Sum(u => u.Clients.Count) + p.Remote.Sum(u => u.Clients.Count));
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }

    [Fact]
    public void PairHold_DoesNotFireWhileACrossOfferIsPending()
    {
        var log = new List<string>();
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20), [102] = W(20) };
        var mm = Host(conns, m => { HoldPolicy(m); m.Log = log.Add; });
        var a = Entry(ClassTeam, 101, partner: 102);
        mm.Entry(a, 0);
        mm.IngestTickets("fr", new[] { Ticket(8100, 2_000_001, ClassTeam, 8, 20, partner: 2_000_002) }, 10, 0);
        mm.Check(a.Myclient.NodeId, 10.5);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.NotNull(p);
        // offer is in flight (local unit reserved): later ticks must not convert this pair to a CPU room
        var r = mm.Check(a.Myclient.NodeId, 22.0);
        Assert.Null(r.Room);
        Assert.Empty(mm.TakeProposals().New);
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }

    [Fact]
    public void PairHold_DoesNotGrabCustomRoomMembers()
    {
        var log = new List<string>();
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20), [102] = W(20) };
        const long roomId = 101L << 19 | 1; // looks like a federated room id with block 101
        var mm = Host(conns, m =>
        {
            HoldPolicy(m);
            m.Log = log.Add;
            m.FedRoomOpenHere = id => id == roomId;
        });
        var a = Entry(RoomTeam, 101, attr2: roomId, partner: 102);
        mm.Entry(a, 0);
        // past the 20s hold: still waiting for the rest of the room, never a CPU fallback
        foreach (var t in new[] { 19.5, 22.0, 30.0 })
            Assert.Null(mm.Check(a.Myclient.NodeId, t).Room);
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }

    [Fact]
    public void PairHold_StillGivesTeamVsCpuWhenNoHumanTeamArrives_AndNeverAddsSolos()
    {
        var log = new List<string>();
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20), [102] = W(20), [201] = W(20), [202] = W(20) };
        var mm = Host(conns, m => { HoldPolicy(m); m.Log = log.Add; });
        var a = Entry(ClassTeam, 101, partner: 102);
        mm.Entry(a, 0);
        var s1 = Entry(ClassSolo, 201);
        var s2 = Entry(ClassSolo, 202);
        mm.Entry(s1, 1);
        mm.Entry(s2, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 19.5).Room);
        var r = mm.Check(a.Myclient.NodeId, 22.0);
        Assert.NotNull(r.Room);
        Assert.Equal(2, r.Room!.Humans);
        Assert.Equal(2, r.Room.Clients.Count(c => !Matchmaker.Unit.IsHuman(c.Client)));
        Assert.DoesNotContain(r.Room.Clients, c => c.Client.NodeId == s1.Myclient.NodeId || c.Client.NodeId == s2.Myclient.NodeId);
        Assert.Contains(log, l => l.StartsWith("PAIR-SEARCH vs-cpu"));
    }
}
