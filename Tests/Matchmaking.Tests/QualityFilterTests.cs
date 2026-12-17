using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-20 quality] Connection bars, the "minimum bars" filter, widening steps, never-widen, pair RTT.
public class QualityFilterTests
{
    private uint _node = 900;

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

    private Request.EntryMatching Entry(uint world, uint am, uint? partnerAm = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns, double[]? steps = null, double maxPairRtt = 0) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = true, ConnFilterWidenSteps = steps ?? new double[] { 60, 120 },
            ConnFilterMaxPairRttMs = maxPairRtt, QualityFallback = false,
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
        };

    private const uint OneOnOne = 20, Mix = 23;
    private static readonly ConnectionBarsConfigurations B = new();

    private static PlayerConn P(LinkKind k, int bars, int minBars = 0, ConnPref pref = ConnPref.Anyone, double? rtt = null, bool noWiden = false) =>
        new(k, pref) { Bars = bars, MinBars = minBars, RttMs = rtt ?? (bars > 0 ? 20 : null), NoWiden = noWiden };

    private static LinkStats S(double rtt, double jitter = 1, double loss = 0, ProbeVerdict v = ProbeVerdict.WiredLike) =>
        new(100, 0, jitter, 2, loss, v, rtt);

    // ---------------- bars ----------------

    [Theory]
    [InlineData(15, 5)]
    [InlineData(40, 5)]
    [InlineData(41, 4)]
    [InlineData(80, 4)]
    [InlineData(120, 3)]
    [InlineData(180, 2)]
    [InlineData(260, 1)]
    public void BarsFromRtt(double rtt, int bars) => Assert.Equal(bars, ConnectionFilter.Bars(S(rtt), LinkKind.Wired, B));

    [Fact]
    public void JitterLossAndWirelessCostBars()
    {
        Assert.Equal(4, ConnectionFilter.Bars(S(20, jitter: 5), LinkKind.Wired, B));
        Assert.Equal(3, ConnectionFilter.Bars(S(20, jitter: 12), LinkKind.Wired, B));
        Assert.Equal(4, ConnectionFilter.Bars(S(20, loss: 2), LinkKind.Wired, B));
        Assert.Equal(1, ConnectionFilter.Bars(S(20, jitter: 12, loss: 5), LinkKind.Wired, B));   // never below 1
        Assert.Equal(3, ConnectionFilter.Bars(S(20, v: ProbeVerdict.WirelessLike), LinkKind.Wired, B));
        Assert.Equal(4, ConnectionFilter.Bars(S(20), LinkKind.Wifi, B));                          // a clean Wi-Fi still caps at 4
        Assert.Equal(5, ConnectionFilter.Bars(S(20), LinkKind.Unknown, B));                       // an old Client is judged by its numbers
    }

    [Fact]
    public void NoVerdictMeansUnknownBars()
    {
        Assert.Equal(0, ConnectionFilter.Bars(new LinkStats(0, 0, 0, 0, 0, ProbeVerdict.None), LinkKind.Wired, B));
        Assert.Equal(0, ConnectionFilter.Bars(new LinkStats(10, 0, 1, 1, 0, ProbeVerdict.Pending, 20), LinkKind.Wired, B));
    }

    [Fact]
    public void ThresholdsAreConfigurable()
    {
        var o = new ConnectionBarsConfigurations { Rtt5Ms = 10, Rtt4Ms = 20, Rtt3Ms = 30, Rtt2Ms = 40 };
        Assert.Equal(3, ConnectionFilter.Bars(S(25), LinkKind.Wired, o));
    }

    [Fact]
    public void MinBarsIsMutualAndUnknownFailsAnyMinimum()
    {
        Assert.True(ConnectionFilter.BarsAllowed(P(LinkKind.Wired, 5, 4), P(LinkKind.Wired, 4)));
        Assert.False(ConnectionFilter.BarsAllowed(P(LinkKind.Wired, 5, 4), P(LinkKind.Wired, 3)));
        Assert.False(ConnectionFilter.BarsAllowed(P(LinkKind.Wired, 3), P(LinkKind.Wired, 5, 4)));   // the other side's minimum counts too
        Assert.False(ConnectionFilter.BarsAllowed(P(LinkKind.Wired, 5, 3), P(LinkKind.Unknown, 0)));
        Assert.True(ConnectionFilter.BarsAllowed(P(LinkKind.Wired, 5), P(LinkKind.Unknown, 0)));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(3, 3)]
    [InlineData(5, 5)]
    [InlineData(9, 0)]
    public void MinBarsIsCleaned(int? v, int clean) => Assert.Equal(clean, ConnectionFilter.CleanMinBars(v));

    // ---------------- widening ----------------

    [Fact]
    public void WideningLoosensOneLevelPerStepThenDrops()
    {
        Assert.Equal((ConnPref.WiredOnly, 5), ConnectionFilter.Widen(ConnPref.WiredOnly, 5, 0, 2));
        Assert.Equal((ConnPref.WiredOrUnknown, 4), ConnectionFilter.Widen(ConnPref.WiredOnly, 5, 1, 2));
        Assert.Equal((ConnPref.Anyone, 0), ConnectionFilter.Widen(ConnPref.WiredOnly, 5, 2, 2));
        Assert.Equal((ConnPref.WiredOrUnknown, 0), ConnectionFilter.Widen(ConnPref.WiredOnly, 2, 1, 3));
        Assert.Equal(0, ConnectionFilter.WidenLevel(59.9, new double[] { 60, 120 }));
        Assert.Equal(1, ConnectionFilter.WidenLevel(60, new double[] { 60, 120 }));
        Assert.Equal(2, ConnectionFilter.WidenLevel(500, new double[] { 60, 120 }));
        Assert.Equal(0, ConnectionFilter.WidenLevel(500, Array.Empty<double>()));
    }

    [Fact]
    public void WiredOnlyWidensToWiredOrUnknownThenAnyone()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [2] = new(LinkKind.Unknown, ConnPref.Anyone),
            [3] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [4] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 59).Room);
        Assert.Equal((59.0, 0, 2), mm.SearchState(1, 59));
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 61).Room);           // step 1: wired or unknown

        var mm2 = New(conns);
        var c = Entry(OneOnOne, 3); var d = Entry(OneOnOne, 4);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.Null(mm2.Check(c.Myclient.NodeId, 61).Room);             // Wi-Fi still refused after step 1
        Assert.Equal(1, mm2.SearchState(3, 61)!.Value.Level);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 121).Room);         // step 2: anyone
        Assert.Null(mm2.SearchState(3, 122));                            // in a room: not searching
    }

    [Fact]
    public void MinBarsWidensOverTime()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = P(LinkKind.Wired, 5, 5), [2] = P(LinkKind.Wired, 4) };
        var mm = New(conns);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 30).Room);
        Assert.True(mm.ConnFilterBlocks > 0);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 60.5).Room);         // 5 only → 4+
    }

    [Fact]
    public void NeverWidenKeepsTheFilterButTheOtherSideStillWidens()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = P(LinkKind.Wired, 5, 5, noWiden: true), [2] = P(LinkKind.Wired, 3) };
        var mm = New(conns);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 1000).Room);

        // the reverse: a picky player who widens meets a never-widen player who accepts anyone
        var conns2 = new Dictionary<uint, PlayerConn> { [1] = P(LinkKind.Wired, 3, 0, noWiden: true), [2] = P(LinkKind.Wired, 5, 4) };
        var mm2 = New(conns2);
        var c = Entry(OneOnOne, 1); var d = Entry(OneOnOne, 2);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.Null(mm2.Check(c.Myclient.NodeId, 59).Room);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 121).Room);
    }

    [Fact]
    public void NoStepsMeansNoWidening()
    {
        var conns = new Dictionary<uint, PlayerConn> { [1] = P(LinkKind.Wired, 5, 5), [2] = P(LinkKind.Wired, 4) };
        var mm = New(conns, steps: Array.Empty<double>());
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 5000).Room);
    }

    // ---------------- teams ----------------

    [Fact]
    public void TeamIsItsWorstBarsAndStrictestMinimumAndWidensTogether()
    {
        var t = ConnectionFilter.Combine(new[] { P(LinkKind.Wired, 5, 4), P(LinkKind.Wired, 2, 0, rtt: 150) });
        Assert.Equal(2, t.Bars);
        Assert.Equal(4, t.MinBars);
        Assert.Equal(150, t.RttMs);
        var widened = ConnectionFilter.Combine(new[] { P(LinkKind.Wired, 5, 5), P(LinkKind.Wired, 5, 4, noWiden: true) }, 1, 2);
        Assert.Equal(4, widened.MinBars);   // 5 → 4, the never-widen member keeps 4
        var unknown = ConnectionFilter.Combine(new[] { P(LinkKind.Wired, 5), P(LinkKind.Unknown, 0) });
        Assert.Equal(0, unknown.Bars);
        Assert.Null(unknown.RttMs);
    }

    [Fact]
    public void PickyDuoMeetsLowBarsDuoOnlyAfterWidening()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = P(LinkKind.Wired, 5, 4), [2] = P(LinkKind.Wired, 5),
            [3] = P(LinkKind.Wired, 5), [4] = P(LinkKind.Wired, 3),
        };
        var mm = New(conns);
        var a = Entry(Mix, 1, 2); var b = Entry(Mix, 3, 4);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 59).Room);
        Assert.Equal(1, mm.SearchState(2, 61)!.Value.Level);     // the partner's widening level is the team's
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 61).Room);   // 4+ → 3+ for the whole duo
    }

    // ---------------- pair RTT ----------------

    [Fact]
    public void PairRttCapUsesTheSumAndDropsAtTheLastStep()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = P(LinkKind.Wired, 4, rtt: 70), [2] = P(LinkKind.Wired, 3, rtt: 110), [3] = P(LinkKind.Unknown, 0),
        };
        var mm = New(conns, maxPairRtt: 150);
        var a = Entry(OneOnOne, 1); var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 100).Room);     // 70 + 110 > 150
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 121).Room);

        var mm2 = New(conns, maxPairRtt: 150);
        var c = Entry(OneOnOne, 1); var d = Entry(OneOnOne, 3);
        mm2.Entry(c, 0); mm2.Entry(d, 0);
        Assert.NotNull(mm2.Check(c.Myclient.NodeId, 1).Room);   // unknown RTT never blocks
    }

    // ---------------- probe store + service ----------------

    private static readonly IPEndPoint Peer = new(IPAddress.Parse("203.0.113.20"), 40000);   // TEST-NET-3

    private static void Drive(LinkProbeStore st, string session, double start, double seconds, Func<int, double> rttMs)
    {
        var token = Convert.FromHexString(session);
        var i = 0;
        for (var t = start; t < start + seconds; t += 0.05)
        {
            if (Math.Abs((t - start) % 5) < 0.05) st.Receive(LinkProbeStore.Packet(LinkProbeStore.Hello, token, 0), Peer, t);
            foreach (var (_, packet) in st.DuePings(t))
            {
                LinkProbeStore.TryParse(packet, out _, out _, out var nonce);
                st.Receive(LinkProbeStore.Packet(LinkProbeStore.Pong, token, nonce), Peer, t + rttMs(i++) / 1000.0);
            }
        }
    }

    [Fact]
    public void StoreReportsMedianRtt()
    {
        var st = new LinkProbeStore();
        var s = st.NewSession(0);
        Drive(st, s, 0, 20, i => i % 10 == 0 ? 90 : 60);
        var stats = st.Stats(s, 20);
        Assert.InRange(stats.RttMs, 59, 61);
    }

    [Fact]
    public void PlayerRowsLeaveOutThePingWhenNotMeasured()
    {
        // [2026-11-22 batch] no probes yet: no bars, no rttMs key (older Clients never see it either way)
        var presence = new PlayerPresenceStore();
        var opts = new ConnectionFilterConfigurations { Enabled = true };
        _ = new ConnectionFilterService(presence, opts, clock: () => 0);
        presence.Upsert(new PresenceReport { PilotId = 8, Name = "B", Connection = "wired" }, 0);
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        var rows = presence.Build(mm.GetStatusCounts(1), mm.GetLiveCabinets(1), 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Null(rows.Players.Single().RttMs);
        Assert.DoesNotContain("rttMs", System.Text.Json.JsonSerializer.Serialize(rows));
    }

    [Fact]
    public void ServiceTurnsProbesIntoBarsAndHonorsServerSwitches()
    {
        var presence = new PlayerPresenceStore();
        var opts = new ConnectionFilterConfigurations { Enabled = true, Bars = { FilterEnabled = true }, AllowNeverWiden = false };
        var clock = 0.0;
        var svc = new ConnectionFilterService(presence, opts, clock: () => clock);
        presence.Upsert(new PresenceReport { PilotId = 7, Name = "A", Connection = "wired", MinBars = 4, NoWiden = true }, 0);
        var session = svc.BindSession(7, null, 0, null)!;
        presence.Upsert(new PresenceReport { PilotId = 7, Name = "A", Connection = "wired", MinBars = 4, NoWiden = true, ProbeSession = session }, 0);
        Drive(svc.Probes, session, 0, 20, _ => 60);
        clock = 20;
        var c = svc.Lookup(7, 20);
        Assert.Equal(4, c.Bars);
        Assert.Equal(4, c.MinBars);
        Assert.False(c.NoWiden);                                 // the server doesn't allow never-widen
        Assert.InRange(c.RttMs!.Value, 59, 61);
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        var rows = presence.Build(mm.GetStatusCounts(20), mm.GetLiveCabinets(20), 20, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal(4, rows.Players.Single().Bars);
        Assert.Equal("wired", rows.Players.Single().Connection);
        Assert.Equal(60, rows.Players.Single().RttMs);             // [2026-11-22 batch] the ping the bars come from
        Assert.Contains("\"rttMs\":60", System.Text.Json.JsonSerializer.Serialize(rows));

        opts.Bars.FilterEnabled = false;
        Assert.Equal(0, svc.Lookup(7, 20).MinBars);               // bars still shown, filter ignored
    }
}
