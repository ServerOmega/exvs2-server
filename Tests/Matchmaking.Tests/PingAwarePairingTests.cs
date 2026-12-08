using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-29] Ping-aware pairing: a wait-relaxed worst-pair cap, peer RTT preferred, Mix / Class / CPU
// / CrossWorld rules unchanged, default off.
public class PingAwarePairingTests
{
    private uint _node = 8000;
    private const uint Mix = 23, OneOnOne = 20, ClassSolo = 13, ClassTeam = 14;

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

    private Request.EntryMatching Solo(uint world, uint am, long attr2 = 0, long level = 0)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        return e;
    }

    private Request.EntryMatching Team(uint world, uint am, uint mate, long attr2 = 0)
    {
        var e = Solo(world, am, attr2);
        e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = mate } });
        return e;
    }

    private static PlayerConn W(double? rtt) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = rtt is null ? 0 : 5, RttMs = rtt };
    private static readonly PlayerConn Hold = new(LinkKind.Wifi, ConnPref.WiredOnly) { Bars = 3, RttMs = 50 };

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns, Action<Matchmaker>? tweak = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 },
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            NoCpuPartner = true, CrossWorldTeamRooms = false,
            PingTiebreak = false,
        };
        tweak?.Invoke(mm);
        return mm;
    }

    private static void Aware(Matchmaker m, double start = 80, double relax = 4, double maxWait = 45, double maxMs = 0)
    {
        m.PingAwarePairing = true;
        m.PingAwareStartMs = start;
        m.PingAwareRelaxMsPerSecond = relax;
        m.PingAwareMaxWaitSeconds = maxWait;
        m.PingAwareMaxMs = maxMs;
    }

    /// <summary>Queue entries under a hold so no room forms, then release RTTs and Check at <paramref name="at"/>.</summary>
    private (List<Request.EntryMatching> Es, Matchmaker Mm) QueueSolos(uint world, double?[] rtts, double[]? enteredAt = null,
        Action<Matchmaker>? tweak = null, bool holdFirst = true)
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, tweak);
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < rtts.Length; i++)
        {
            var am = (uint)(100 + i);
            conns[am] = holdFirst ? Hold : W(rtts[i]);
            var e = Solo(world, am);
            Assert.Equal(ErrorCode.Success, mm.Entry(e, enteredAt?[i] ?? 0));
            es.Add(e);
        }
        if (holdFirst)
        {
            Assert.Null(mm.Check(es[0].Myclient.NodeId, enteredAt?.Max() ?? 0).Room);
            for (var i = 0; i < rtts.Length; i++) conns[(uint)(100 + i)] = W(rtts[i]);
        }
        return (es, mm);
    }

    private static HashSet<uint> NodesOf(IEnumerable<Request.EntryMatching> es) => es.Select(e => e.Myclient.NodeId).ToHashSet();
    private static HashSet<uint> RoomNodes(Matchmaker.Room room) => room.Clients.Select(c => c.Client.NodeId).ToHashSet();
    private static HashSet<uint> Pick(List<Request.EntryMatching> es, params int[] i) => i.Select(x => es[x].Myclient.NodeId).ToHashSet();

    [Fact]
    public void DefaultIsOff_HighPingRoomFormsAtOnce()
    {
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 150, 20 });
        Assert.False(mm.PingAwarePairing);
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(Pick(es, 0, 1, 2, 3), RoomNodes(room));
        Assert.Equal(0, mm.PingAwareDefers);
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void TightCap_DefersTheOnlyHighPingRoom()
    {
        // one far player: worst pair = 20+150 = 170, above the 80 ms start cap
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 20, 20 }, tweak: m => Aware(m, start: 80, relax: 4, maxWait: 45));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.True(mm.PingAwareDefers > 0);
        Assert.Equal(4, mm.QueueLength);
    }

    [Fact]
    public void CapRelaxesWithWait_ThenTheFourHumanRoomForms()
    {
        // worst pair = 20+150 = 170. Cap = 80 + 4*t, so t >= 22.5 s.
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 20, 20 }, tweak: m => Aware(m, start: 80, relax: 4, maxWait: 45));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 22).Room);
        var room = mm.Check(es[0].Myclient.NodeId, 23).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(Pick(es, 0, 1, 2, 3), RoomNodes(room));
    }

    [Fact]
    public void MaxWaitDropsTheCapEvenWhenRelaxIsZero()
    {
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 20, 20 },
            tweak: m => Aware(m, start: 80, relax: 0, maxWait: 10));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 9).Room);
        var room = mm.Check(es[0].Myclient.NodeId, 10).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void PrefersTheLowerPingGrouping_EvenWithTiebreakOff()
    {
        // FIFO would take 0,1,2,3 (worst 170, over the 80 ms cap). The near room 0,3,4,5 (worst 40) is under the cap.
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 150, 20, 20, 20 },
            tweak: m => Aware(m, start: 80, relax: 4, maxWait: 45));
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(Pick(es, 0, 3, 4, 5), RoomNodes(room!));
        Assert.True(mm.PingAwareDefers > 0);
        Assert.Equal(0, mm.PingTiebreakPicks);
    }

    [Fact]
    public void UnknownRttNeverBlocks()
    {
        var (es, mm) = QueueSolos(Mix, new double?[] { null, null, null, null },
            tweak: m => Aware(m, start: 80, relax: 4, maxWait: 45));
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(0, mm.PingAwareDefers);
    }

    [Fact]
    public void PeerRttPreferredOverServerSum()
    {
        // All four have a 20 ms server RTT (sum 40, under the 80 ms cap). A measured P2P of 200 ms between 0 and 1
        // makes the FIFO room {0,1,2,3} too far; {0,2,3,4} stays at the server estimate (40) and is picked.
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 20, 20, 20, 20 },
            tweak: m =>
            {
                Aware(m, start: 80, relax: 4, maxWait: 45);
                m.NotePeerRtt(100, 101, 200, 0);
            });
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(Pick(es, 0, 2, 3, 4), RoomNodes(room!));
        Assert.True(mm.PingAwarePeerHits > 0);
    }

    [Fact]
    public void Mix_DeferredRoomDoesNotBecome1v1OrCpuFill()
    {
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 20, 20 },
            tweak: m =>
            {
                Aware(m, start: 80, relax: 0, maxWait: 20);
                m.NoCpuPartner = true;
                m.CrossWorldTeamRooms = false;
            });
        // A short fill timer and allowPartial still must not invent a 1v1 / CPU room while the 4-human room is held.
        var room = mm.Check(es[0].Myclient.NodeId, 5).Room;
        Assert.Null(room);
        Assert.Equal(4, mm.QueueLength);
        var later = mm.Check(es[0].Myclient.NodeId, 20).Room;
        Assert.NotNull(later);
        Assert.Equal(4, later!.Humans);
        Assert.Equal(4, later.Clients.Count(c => Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(Pick(es, 0, 1, 2, 3), RoomNodes(later));
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void Class_PairedTeamsNeverMatchSolos()
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, m => Aware(m, start: 80, relax: 4, maxWait: 45));
        // A class-team pair and two class solos, all with excellent pings: they stay in separate worlds.
        foreach (var am in new uint[] { 1, 2, 3, 4 }) conns[am] = W(20);
        var team = Team(ClassTeam, 1, 2, attr2: 3);
        var s1 = Solo(ClassSolo, 3, attr2: 3, level: 3);
        var s2 = Solo(ClassSolo, 4, attr2: 3, level: 3);
        Assert.Equal(ErrorCode.Success, mm.Entry(team, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(s1, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(s2, 0));
        Assert.Null(mm.Check(team.Myclient.NodeId, 5).Room);
        Assert.Null(mm.Check(s1.Myclient.NodeId, 5).Room);
        Assert.Null(mm.Check(s2.Myclient.NodeId, 5).Room);
        Assert.Equal(3, mm.QueueLength); // team unit + 2 solos
    }

    [Fact]
    public void Class_TwoPairedTeamsFormAfterTheCapRelaxes()
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, m => Aware(m, start: 80, relax: 4, maxWait: 45));
        foreach (var am in new uint[] { 1, 2, 3, 4 }) conns[am] = W(am <= 2 ? 20 : 150);
        var t1 = Team(ClassTeam, 1, 2, attr2: 3);
        var t2 = Team(ClassTeam, 3, 4, attr2: 3);
        Assert.Equal(ErrorCode.Success, mm.Entry(t1, 0));
        Assert.Equal(ErrorCode.Success, mm.Entry(t2, 0));
        Assert.Null(mm.Check(t1.Myclient.NodeId, 1).Room);
        var room = mm.Check(t1.Myclient.NodeId, 23).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        var nodes = RoomNodes(room);
        Assert.Contains(t1.Myclient.NodeId, nodes);
        Assert.Contains(t2.Myclient.NodeId, nodes);
        Assert.Equal(4, room.Clients.Count(c => Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Fact]
    public void OneOnOne_DefersUntilTheCapRelaxes()
    {
        var (es, mm) = QueueSolos(OneOnOne, new double?[] { 20, 150 },
            tweak: m => Aware(m, start: 80, relax: 4, maxWait: 45));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var room = mm.Check(es[0].Myclient.NodeId, 23).Room;
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
        Assert.Equal(Pick(es, 0, 1), RoomNodes(room));
    }

    [Fact]
    public void MaxMsClampsTheRisingCap()
    {
        // worst = 170. Cap would reach 170 at t=22.5 with no ceiling, but MaxMs=120 keeps it blocked until max-wait.
        var (es, mm) = QueueSolos(Mix, new double?[] { 20, 150, 20, 20 },
            tweak: m => Aware(m, start: 80, relax: 4, maxWait: 30, maxMs: 120));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 25).Room);
        var room = mm.Check(es[0].Myclient.NodeId, 30).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void BurstArrivals_NearClusterFormsWithoutHold()
    {
        // N,F,N,F,N,F,N,F all enter with RTTs already set (like the live sim). The 4 near players must form at
        // once; the 4 far players stay queued (300 ms is over the 80 ms cap).
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, m => Aware(m, start: 80, relax: 4, maxWait: 45));
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < 8; i++)
        {
            var am = (uint)(100 + i);
            conns[am] = W(i % 2 == 0 ? 20 : 150);
            var e = Solo(Mix, am);
            Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
            es.Add(e);
        }
        var near = mm.Check(es[0].Myclient.NodeId, 0).Room;
        var far = mm.Check(es[1].Myclient.NodeId, 0).Room;
        Assert.NotNull(near);
        Assert.NotNull(far);
        Assert.Equal(Pick(es, 0, 2, 4, 6), RoomNodes(near!));
        Assert.Equal(Pick(es, 1, 3, 5, 7), RoomNodes(far!));
        Assert.Equal(0, mm.QueueLength);
    }

    [Fact]
    public void TwoBursts_NearRoomsFormAndFarsWait()
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, m => Aware(m, start: 80, relax: 4, maxWait: 45));
        var waiting = new Dictionary<uint, (double At, double Rtt)>();
        var rooms = new List<(double T, double Worst, int Humans)>();
        void Burst(double t, uint startAm)
        {
            // 4 near then 4 far
            for (var i = 0; i < 8; i++)
            {
                var am = startAm + (uint)i;
                var rtt = i < 4 ? 20.0 : 150.0;
                conns[am] = W(rtt);
                var e = Solo(Mix, am);
                Assert.Equal(ErrorCode.Success, mm.Entry(e, t));
                waiting[e.Myclient.NodeId] = (t, rtt);
            }
        }
        void Poll(double t)
        {
            foreach (var n in waiting.Keys.ToList())
            {
                if (!waiting.ContainsKey(n)) continue;
                var room = mm.Check(n, t).Room;
                if (room == null) continue;
                var members = room.Clients.Select(c => c.Client.NodeId).Where(waiting.ContainsKey).ToList();
                var r = members.Select(m => waiting[m].Rtt).ToList();
                double w = 0;
                for (var i = 0; i < r.Count; i++)
                    for (var j = i + 1; j < r.Count; j++)
                        w = Math.Max(w, r[i] + r[j]);
                rooms.Add((t, w, room.Humans));
                foreach (var m in members) waiting.Remove(m);
            }
        }
        Burst(0, 100); Poll(0);
        Burst(40, 200); Poll(40);
        Assert.Equal(4, rooms.Count);
        Assert.Contains(rooms, x => x.Worst <= 40 && x.T == 0);    // first burst, 4 near
        Assert.Contains(rooms, x => x.Worst >= 300 && x.T == 0);   // first burst, 4 far (2*RTT floor)
        Assert.Contains(rooms, x => x.Worst <= 40 && x.T == 40);   // second burst, 4 near, not mixed
        Assert.Contains(rooms, x => x.Worst >= 300 && x.T == 40);  // second burst, 4 far
        Assert.Empty(waiting);
    }

    [Fact]
    public void CapFormula()
    {
        var mm = new Matchmaker();
        Assert.Null(mm.PingAwareCap(0)); // off
        Aware(mm, start: 80, relax: 4, maxWait: 45, maxMs: 400);
        Assert.Equal(80, mm.PingAwareCap(0));
        Assert.Equal(80, mm.PingAwareCap(0, 20));          // 2*20 < start, floor stays 80
        Assert.Equal(300, mm.PingAwareCap(0, 150));        // 2*150 > start, same-cluster remotes allowed
        Assert.Equal(120, mm.PingAwareCap(10, 20));
        Assert.Equal(340, mm.PingAwareCap(10, 150));
        Assert.Equal(400, mm.PingAwareCap(40, 150));       // clamped
        Assert.Null(mm.PingAwareCap(45, 150));
    }
}
