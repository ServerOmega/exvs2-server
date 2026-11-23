using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-23] Ping tiebreak: among valid rooms prefer the lower worst-pair ping bucket, after all-human /
// same-flag (ranked: level fairness), before FIFO; starvation cap; unknown RTT neutral; cross-server candidates.
public class PingTiebreakTests
{
    private uint _node = 7000;
    private const uint Mix = 23, OneOnOne = 20, Ranked = 13;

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

    private Request.EntryMatching Entry(uint world, uint am, long attr2 = 0, long level = 0)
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

    private static PlayerConn W(double? rtt) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = rtt is null ? 0 : 5, RttMs = rtt };
    // Wi-Fi + "Wired only": two of these never meet, so a queue can be filled before any room forms
    private static readonly PlayerConn Hold = new(LinkKind.Wifi, ConnPref.WiredOnly) { Bars = 3, RttMs = 50 };

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns, Action<Matchmaker>? tweak = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = new double[] { 60, 120 },
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
        };
        tweak?.Invoke(mm);
        return mm;
    }

    /// <summary>Queues one entry per RTT (in order, at the given times) while every pair is held apart, then releases them
    /// with their real RTTs and runs one match pass at <paramref name="at"/>. Returns the node ids in the room of the first.</summary>
    private (List<uint> Nodes, HashSet<uint> InRoom, Matchmaker Mm) Run(uint world, double?[] rtts, double at = 1,
        double[]? enteredAt = null, long[]? levels = null, Action<Matchmaker>? tweak = null)
    {
        var conns = new Dictionary<uint, PlayerConn>();
        var mm = New(conns, tweak);
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < rtts.Length; i++)
        {
            var am = (uint)(100 + i);
            conns[am] = Hold;
            var e = Entry(world, am, attr2: world == Ranked ? 2 : 0, level: levels?[i] ?? 3);
            Assert.Equal(ErrorCode.Success, mm.Entry(e, enteredAt?[i] ?? 0));
            es.Add(e);
        }
        Assert.Null(mm.Check(es[0].Myclient.NodeId, enteredAt?.Max() ?? 0).Room);
        for (var i = 0; i < rtts.Length; i++) conns[(uint)(100 + i)] = W(rtts[i]);
        var room = mm.Check(es[0].Myclient.NodeId, at).Room;
        Assert.NotNull(room);
        var nodes = es.Select(e => e.Myclient.NodeId).ToList();
        return (nodes, room!.Clients.Select(c => c.Client.NodeId).ToHashSet(), mm);
    }

    private static HashSet<uint> Pick(List<uint> nodes, params int[] i) => i.Select(x => nodes[x]).ToHashSet();

    [Fact]
    public void Casual_PrefersTheLowerPingRoomOverFifo()
    {
        // 0 is the anchor; 1,2 are far (150 ms), 3,4,5 near (20 ms). FIFO would take 0,1,2,3 (worst pair 170 ms).
        var (n, room, mm) = Run(Mix, new double?[] { 20, 150, 150, 20, 20, 20 });
        Assert.Equal(Pick(n, 0, 3, 4, 5), room);
        Assert.Equal(1, mm.PingTiebreakPicks);
    }

    [Fact]
    public void Off_IsPlainFifo()
    {
        var (n, room, mm) = Run(Mix, new double?[] { 20, 150, 150, 20, 20, 20 }, tweak: m => m.PingTiebreak = false);
        Assert.Equal(Pick(n, 0, 1, 2, 3), room);
        Assert.Equal(0, mm.PingTiebreakPicks);
    }

    [Fact]
    public void DifferencesInsideOneBucketKeepFifo()
    {
        // pairs 0-1 = 45 ms, 0-3 = 41 ms: same 20 ms bucket (2), so queue order wins
        var (n, room, _) = Run(Mix, new double?[] { 20, 25, 21, 21, 20, 20 });
        Assert.Equal(Pick(n, 0, 1, 2, 3), room);
        // a wider gap crosses a bucket
        var (n2, room2, _) = Run(Mix, new double?[] { 20, 45, 21, 21, 20, 20 });
        Assert.Equal(Pick(n2, 0, 2, 3, 4), room2);
    }

    [Fact]
    public void StarvationCap_AnOverdueUnitGoesBackToFifo()
    {
        // the anchor has waited 31 s (cap 30): FIFO, even though a lower-ping room exists
        var (n, room, _) = Run(Mix, new double?[] { 20, 150, 150, 20, 20, 20 }, at: 31);
        Assert.Equal(Pick(n, 0, 1, 2, 3), room);
        // same at 29 s: still the tiebreak
        var (n2, room2, _) = Run(Mix, new double?[] { 20, 150, 150, 20, 20, 20 }, at: 29);
        Assert.Equal(Pick(n2, 0, 3, 4, 5), room2);
        // a configured longer cap keeps the tiebreak
        var (n3, room3, _) = Run(Mix, new double?[] { 20, 150, 150, 20, 20, 20 }, at: 31, tweak: m => m.PingTiebreakMaxWaitSeconds = 45);
        Assert.Equal(Pick(n3, 0, 3, 4, 5), room3);
    }

    [Fact]
    public void StarvationCap_AnOverdueCandidateIsNotSkipped()
    {
        // the anchor 0 is fresh; 1 is far but has searched 40 s (a ticket's wait can be older than its queue place).
        // Any room holding 1 scores bucket 0, so 1 is matched by plain FIFO instead of losing to the near room {0,2,3,4}.
        var (n, room, _) = Run(Mix, new double?[] { 20, 150, 20, 20, 20 }, at: 0, enteredAt: new double[] { -1, -40, -1, -1, -1 });
        Assert.Equal(Pick(n, 0, 1, 2, 3), room);
        var (n2, room2, _) = Run(Mix, new double?[] { 20, 150, 20, 20, 20 }, at: 0, enteredAt: new double[] { -1, -20, -1, -1, -1 });
        Assert.Equal(Pick(n2, 0, 2, 3, 4), room2);
    }

    [Fact]
    public void UnknownRttIsNeutral_NotWorst()
    {
        // 1 has no RTT (old Client / no probes). Rooms: {1,2,3}: 2 is far -> bucket 8; {1,3,4}: known pairs 40 ms -> bucket 2;
        // {2,3,4}: bucket 8. Unknown counted as worst would push 1 out; neutral keeps it in the near room.
        var (n, room, _) = Run(Mix, new double?[] { 20, null, 150, 20, 20 });
        Assert.Equal(Pick(n, 0, 1, 3, 4), room);
        // all unknown: no preference at all, FIFO
        var (n2, room2, _) = Run(Mix, new double?[] { null, null, null, null, null });
        Assert.Equal(Pick(n2, 0, 1, 2, 3), room2);
    }

    [Fact]
    public void Ranked_LevelFairnessComesFirst()
    {
        // band at 16 s allows a 1-level gap. {0,1,2,3} all level 3 (spread 0) but far; {0,3,4,5} near but spread 1.
        var (n, room, _) = Run(Ranked, new double?[] { 20, 150, 150, 20, 20, 20 }, at: 16, levels: new long[] { 3, 3, 3, 3, 4, 4 });
        Assert.Equal(Pick(n, 0, 1, 2, 3), room);
    }

    [Fact]
    public void Ranked_PingBreaksTiesAtTheSameLevelSpread()
    {
        var (n, room, _) = Run(Ranked, new double?[] { 20, 150, 150, 20, 20, 20 }, at: 16, levels: new long[] { 3, 3, 3, 3, 3, 3 });
        Assert.Equal(Pick(n, 0, 3, 4, 5), room);
    }

    [Fact]
    public void OneOnOne_PicksTheNearerOpponent()
    {
        var (n, room, mm) = Run(OneOnOne, new double?[] { 20, 150, 20 });
        Assert.Equal(Pick(n, 0, 2), room);
        Assert.Equal(1, mm.PingTiebreakPicks);
    }

    // ---------------- cross-server candidates ----------------

    private static FedTicketIn Ticket(uint node, uint am, uint world, double waited, double rtt)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(node), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return new FedTicketIn(Guid.NewGuid().ToString("N"), e, waited, new[] { W(rtt) }, Array.Empty<string>());
    }

    private Matchmaker Host(Dictionary<uint, PlayerConn> conns, bool ping = true) => New(conns, m =>
    {
        m.FedEnabled = true; m.FedSelfId = "la"; m.CrossAfterSeconds = 10; m.PingTiebreak = ping;
        m.FedHopRttMs = h => h switch { "fr" => 150, "tw" => 10, _ => null };
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cross_OneOnOne_PicksTheNearerRemote(bool ping)
    {
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20) };
        var mm = Host(conns, ping);
        var a = Entry(OneOnOne, 101);
        mm.Entry(a, 0);
        // fr's player waited longer (FIFO first) but is 20 + 150 + 20 = 190 ms away; tw's is 20 + 10 + 20 = 50 ms
        mm.IngestTickets("fr", new[] { Ticket(8001, 2_000_001, OneOnOne, 8, 20) }, 5, 0);
        mm.IngestTickets("tw", new[] { Ticket(8002, 3_000_001, OneOnOne, 6, 20) }, 5, 0);
        Assert.Empty(mm.TakeProposals().New);    // the local search is not cross-eligible before 10 s
        mm.Check(a.Myclient.NodeId, 10.5);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.Equal(ping ? 8002u : 8001u, p.Remote.Single().LeaderNode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cross_FullRoom_PicksTheNearerRemotes(bool ping)
    {
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20) };
        var mm = Host(conns, ping);
        var a = Entry(Mix, 101);
        mm.Entry(a, 0);
        mm.IngestTickets("fr", Enumerable.Range(1, 3).Select(i => Ticket((uint)(8100 + i), (uint)(2_000_000 + i), Mix, 8, 20)).ToList(), 5, 0);
        mm.IngestTickets("tw", Enumerable.Range(1, 3).Select(i => Ticket((uint)(8200 + i), (uint)(3_000_000 + i), Mix, 6, 20)).ToList(), 5, 0);
        mm.Check(a.Myclient.NodeId, 10.5);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.All(p.Remote, u => Assert.True(ping ? u.LeaderNode >= 8200 : u.LeaderNode < 8200));
    }

    [Fact]
    public void Cross_StarvationCap_AnOverdueRemoteKeepsItsFifoPlace()
    {
        var conns = new Dictionary<uint, PlayerConn> { [101] = W(20) };
        var mm = Host(conns);
        var a = Entry(OneOnOne, 101);
        mm.Entry(a, 0);
        // fr's player has searched 35 s in total (past the 30 s cap): it is not skipped for the nearer tw player
        mm.IngestTickets("fr", new[] { Ticket(8001, 2_000_001, OneOnOne, 30, 20) }, 5, 0);
        mm.IngestTickets("tw", new[] { Ticket(8002, 3_000_001, OneOnOne, 6, 20) }, 5, 0);
        mm.Check(a.Myclient.NodeId, 10.5);
        var p = Assert.Single(mm.TakeProposals().New);
        Assert.Equal(8001u, p.Remote.Single().LeaderNode);
    }
}
