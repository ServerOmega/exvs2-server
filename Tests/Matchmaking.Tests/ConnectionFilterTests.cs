using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [exvs2-lobbies 2026-11-20] Connection filter: rules, server-side link probes, and the matchmaker honoring both sides.
public class ConnectionFilterTests
{
    private uint _node = 700;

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
        var me = ++_node;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 600,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (partnerAm is uint p)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = p } });
        return e;
    }

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns, bool enabled = true, double widen = 0) =>
        new(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, ConnFilterEnabled = enabled, ConnFilterWidenAfter = widen, QualityFallback = false,
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
        };

    private const uint OneOnOne = 20, Mix = 23;

    // ---------------- rules ----------------

    [Theory]
    [InlineData(ConnPref.Anyone, LinkKind.Wifi, true)]
    [InlineData(ConnPref.Anyone, LinkKind.Unknown, true)]
    [InlineData(ConnPref.WiredOrUnknown, LinkKind.Wifi, false)]
    [InlineData(ConnPref.WiredOrUnknown, LinkKind.Unknown, true)]
    [InlineData(ConnPref.WiredOrUnknown, LinkKind.Wired, true)]
    [InlineData(ConnPref.WiredOnly, LinkKind.Unknown, false)]
    [InlineData(ConnPref.WiredOnly, LinkKind.Wifi, false)]
    [InlineData(ConnPref.WiredOnly, LinkKind.Wired, true)]
    public void AllowsMatrix(ConnPref pref, LinkKind other, bool ok) => Assert.Equal(ok, ConnectionFilter.Allows(pref, other));

    [Fact]
    public void PairRuleIsSymmetric()
    {
        var picky = new PlayerConn(LinkKind.Wired, ConnPref.WiredOnly);
        var wifi = new PlayerConn(LinkKind.Wifi, ConnPref.Anyone);
        Assert.False(ConnectionFilter.PairAllowed(picky, wifi));
        Assert.False(ConnectionFilter.PairAllowed(wifi, picky));
        Assert.True(ConnectionFilter.PairAllowed(picky, new PlayerConn(LinkKind.Wired, ConnPref.Anyone)));
    }

    [Fact]
    public void ProbesCanOnlyDowngradeAReportedWired()
    {
        Assert.Equal(LinkKind.Unknown, ConnectionFilter.Effective(LinkKind.Wired, ProbeVerdict.WirelessLike, false));
        Assert.Equal(LinkKind.Wired, ConnectionFilter.Effective(LinkKind.Wired, ProbeVerdict.WiredLike, true));
        Assert.Equal(LinkKind.Unknown, ConnectionFilter.Effective(LinkKind.Wired, ProbeVerdict.Pending, true));
        Assert.Equal(LinkKind.Wired, ConnectionFilter.Effective(LinkKind.Wired, ProbeVerdict.Pending, false));
        Assert.Equal(LinkKind.Wifi, ConnectionFilter.Effective(LinkKind.Wifi, ProbeVerdict.WiredLike, true));      // never upgraded
        Assert.Equal(LinkKind.Unknown, ConnectionFilter.Effective(LinkKind.Unknown, ProbeVerdict.WiredLike, true));
    }

    [Fact]
    public void TeamIsItsWorstMemberAndStrictestFilter()
    {
        var c = ConnectionFilter.Combine(new[]
        {
            new PlayerConn(LinkKind.Wired, ConnPref.WiredOrUnknown), new PlayerConn(LinkKind.Wifi, ConnPref.Anyone),
        });
        Assert.Equal(LinkKind.Wifi, c.Kind);
        Assert.Equal(ConnPref.WiredOrUnknown, c.Pref);
        Assert.Equal(PlayerConn.Default, ConnectionFilter.Combine(Array.Empty<PlayerConn>()));
    }

    [Theory]
    [InlineData("wired-only", ConnPref.WiredOnly)]
    [InlineData("Wired_Only", ConnPref.WiredOnly)]
    [InlineData("wired-or-unknown", ConnPref.WiredOrUnknown)]
    [InlineData("wiredOrUnknown", ConnPref.WiredOrUnknown)]
    [InlineData("anyone", ConnPref.Anyone)]
    [InlineData(null, ConnPref.Anyone)]
    [InlineData("<junk>", ConnPref.Anyone)]
    public void ParsesFilterNames(string? s, ConnPref want) => Assert.Equal(want, ConnectionFilter.ParsePref(s));

    // ---------------- probe statistics ----------------

    private static readonly LinkProbeConfigurations Opt = new() { MinSamples = 20, MaxJitterMs = 5, MaxSpikeMs = 30, MaxLossPercent = 2 };

    [Fact]
    public void StableRttsAreWiredLike()
    {
        var rtts = Enumerable.Range(0, 100).Select(i => 30.0 + (i % 3) * 0.5).ToList();
        var s = LinkProbeStore.Evaluate(rtts, 0, Opt);
        Assert.Equal(ProbeVerdict.WiredLike, s.Verdict);
        Assert.True(s.JitterMs < 1);
    }

    [Fact]
    public void JitterSpikesOrLossAreWirelessLike()
    {
        var rnd = new Random(4);
        var jittery = Enumerable.Range(0, 100).Select(_ => 30.0 + rnd.NextDouble() * 20).ToList();
        Assert.Equal(ProbeVerdict.WirelessLike, LinkProbeStore.Evaluate(jittery, 0, Opt).Verdict);

        var spiky = Enumerable.Range(0, 100).Select(i => i % 10 == 0 ? 120.0 : 30.0).ToList();   // Wi-Fi retry bursts
        Assert.Equal(ProbeVerdict.WirelessLike, LinkProbeStore.Evaluate(spiky, 0, Opt).Verdict);

        var steady = Enumerable.Range(0, 95).Select(_ => 30.0).ToList();
        Assert.Equal(ProbeVerdict.WirelessLike, LinkProbeStore.Evaluate(steady, 5, Opt).Verdict); // 5% loss
    }

    [Fact]
    public void TooFewSamplesIsPending()
    {
        Assert.Equal(ProbeVerdict.Pending, LinkProbeStore.Evaluate(new double[] { 30, 31, 30 }, 0, Opt).Verdict);
    }

    // ---------------- probe store (fake clock, no sockets) ----------------

    private static readonly IPEndPoint PeerA = new(IPAddress.Parse("203.0.113.10"), 40000);   // TEST-NET-3
    private static readonly IPEndPoint PeerB = new(IPAddress.Parse("203.0.113.11"), 40001);

    private static byte[] TokenOf(string session) => Convert.FromHexString(session);

    /// <summary>Runs <paramref name="seconds"/> of probing; <paramref name="rttMs"/> decides each echo (null = lost).</summary>
    private static void Drive(LinkProbeStore st, string session, IPEndPoint peer, double start, double seconds, Func<int, double?> rttMs)
    {
        var token = TokenOf(session);
        st.Receive(LinkProbeStore.Packet(LinkProbeStore.Hello, token, 0), peer, start);
        var i = 0;
        for (var t = start; t < start + seconds; t += 0.05)
        {
            if (Math.Abs((t - start) % 5) < 0.05) st.Receive(LinkProbeStore.Packet(LinkProbeStore.Hello, token, 0), peer, t);
            foreach (var (to, packet) in st.DuePings(t))
            {
                Assert.Equal(peer, to);
                Assert.Equal(LinkProbeStore.PacketSize, packet.Length);   // never bigger than the hello
                Assert.True(LinkProbeStore.TryParse(packet, out var type, out var s, out var nonce));
                Assert.Equal(LinkProbeStore.Ping, type);
                Assert.Equal(session, s);
                if (rttMs(i++) is double r)
                    st.Receive(LinkProbeStore.Packet(LinkProbeStore.Pong, token, nonce), peer, t + r / 1000.0);
            }
        }
    }

    [Fact]
    public void StoreVerdictFromOwnTimedEchoes()
    {
        var st = new LinkProbeStore(new LinkProbeConfigurations { IntervalMs = 200, MinSamples = 50, WindowSeconds = 30 });
        var wired = st.NewSession(0);
        var wifi = st.NewSession(0);
        Assert.Equal(ProbeVerdict.None, st.Stats(wired, 0).Verdict);   // no hello yet
        var rnd = new Random(7);
        Drive(st, wired, PeerA, 0, 20, _ => 25 + rnd.NextDouble());
        Drive(st, wifi, PeerB, 0, 20, i => i % 13 == 0 ? null : 25 + rnd.NextDouble() * 40);
        Assert.Equal(ProbeVerdict.WiredLike, st.Stats(wired, 21).Verdict);
        Assert.Equal(ProbeVerdict.WirelessLike, st.Stats(wifi, 21).Verdict);
    }

    [Fact]
    public void StoreIgnoresUnknownTokensForeignPongsAndGuessedNonces()
    {
        var st = new LinkProbeStore(new LinkProbeConfigurations { IntervalMs = 200, MinSamples = 5 });
        var s = st.NewSession(0);
        var token = TokenOf(s);
        st.Receive(LinkProbeStore.Packet(LinkProbeStore.Hello, new byte[16], 0), PeerA, 0);   // unknown token: nothing
        Assert.Empty(st.DuePings(0));
        st.Receive(LinkProbeStore.Packet(LinkProbeStore.Hello, token, 0), PeerA, 0);
        for (var t = 0.0; t < 3; t += 0.2)
        {
            foreach (var (_, p) in st.DuePings(t))
            {
                LinkProbeStore.TryParse(p, out _, out _, out var nonce);
                st.Receive(LinkProbeStore.Packet(LinkProbeStore.Pong, token, nonce), PeerB, t + 0.001);       // other endpoint: ignored
                st.Receive(LinkProbeStore.Packet(LinkProbeStore.Pong, token, nonce + 1), PeerA, t + 0.001);   // guessed nonce: ignored
            }
        }
        var stats = st.Stats(s, 3);
        Assert.Equal(0, stats.Answered);
        Assert.True(stats.Lost > 5);
        Assert.Equal(ProbeVerdict.WirelessLike, stats.Verdict);   // a peer that doesn't echo looks lossy, never wired
        Assert.False(LinkProbeStore.TryParse(new byte[10], out _, out _, out _));
    }

    [Fact]
    public void IdleSessionsAreForgotten()
    {
        var st = new LinkProbeStore(new LinkProbeConfigurations { SessionIdleSeconds = 10 });
        var s = st.NewSession(0);
        Assert.True(st.Has(s));
        st.NewSession(30);   // sweeps
        Assert.False(st.Has(s));
    }

    // ---------------- service: presence + probes ----------------

    [Fact]
    public void ServiceDowngradesAWiredClaimThatProbesAsWireless()
    {
        var presence = new PlayerPresenceStore();
        var opts = new ConnectionFilterConfigurations { Enabled = true, Probe = new LinkProbeConfigurations { MinSamples = 50 } };
        var svc = new ConnectionFilterService(presence, opts, clock: () => 0);
        presence.Upsert(new PresenceReport { PilotId = 11, Connection = "wired", ConnFilter = "wired-only" }, 0);
        presence.Upsert(new PresenceReport { PilotId = 12, Connection = "wired" }, 0);
        var s11 = svc.BindSession(11, null, 0)!;
        var s12 = svc.BindSession(12, null, 0)!;
        Assert.Equal(s11, svc.BindSession(11, s11, 0));                  // kept while known
        Assert.Equal(LinkKind.Unknown, svc.Lookup(11, 0).Kind);          // not verified yet
        Assert.Equal(ConnPref.WiredOnly, svc.Lookup(11, 0).Pref);
        var rnd = new Random(3);
        Drive(svc.Probes, s11, PeerA, 0, 20, _ => 20 + rnd.NextDouble());
        Drive(svc.Probes, s12, PeerB, 0, 20, _ => 20 + rnd.NextDouble() * 50);
        presence.Upsert(new PresenceReport { PilotId = 11, Connection = "wired", ConnFilter = "wired-only" }, 20);
        presence.Upsert(new PresenceReport { PilotId = 12, Connection = "wired" }, 20);
        Assert.Equal(LinkKind.Wired, svc.Lookup(11, 21).Kind);
        Assert.Equal(LinkKind.Unknown, svc.Lookup(12, 21).Kind);         // claimed wired, measured like Wi-Fi
        var st = svc.Status(12, 21);
        Assert.Equal("wired", st.Reported);
        Assert.Equal("unknown", st.Effective);
        Assert.Equal("wireless-like", st.Probe);
        Assert.Equal(PlayerConn.Default, svc.Lookup(11, 500));           // presence expired
    }

    [Fact]
    public void HelloFromAnotherIpThanThePresenceIsRefused()
    {
        // [live fix 2026-11-20] a helper machine elsewhere holding the token can't answer the probes for a Wi-Fi player
        var presence = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = true, Probe = new LinkProbeConfigurations { MinSamples = 20, RequireSameIp = true } }, clock: () => 0);
        presence.Upsert(new PresenceReport { PilotId = 21, Connection = "wired" }, 0);
        var s = svc.BindSession(21, null, 0, IPAddress.Parse("198.51.100.7"))!;
        var helper = new IPEndPoint(IPAddress.Parse("203.0.113.50"), 40000);
        Drive(svc.Probes, s, helper, 0, 10, _ => 20);
        Assert.True(svc.Probes.RejectedHellos > 0);
        Assert.Equal(ProbeVerdict.None, svc.Probes.Stats(s, 10).Verdict);
        Assert.Equal(LinkKind.Unknown, svc.Lookup(21, 10).Kind);
        // the same IP (any port, IPv4-mapped too) is fine
        var own = new IPEndPoint(IPAddress.Parse("198.51.100.7").MapToIPv6(), 40001);
        Drive(svc.Probes, s, own, 10, 10, _ => 20);
        Assert.Equal(LinkKind.Wired, svc.Lookup(21, 20).Kind);
    }

    [Fact]
    public void SessionsAreNotSharedAcrossPilotsOrIps()
    {
        var presence = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = true, Probe = new() { RequireSameIp = true } }, clock: () => 0);
        var ip = IPAddress.Parse("198.51.100.7");
        var a = svc.BindSession(31, null, 0, ip)!;
        Assert.Equal(a, svc.BindSession(31, a, 1, ip));                                   // same pilot, same IP: kept
        Assert.NotEqual(a, svc.BindSession(32, a, 1, ip));                                // another pilot asking for it: new one
        Assert.NotEqual(a, svc.BindSession(31, a, 2, IPAddress.Parse("203.0.113.9")));    // moved network: fresh session
    }

    [Fact]
    public void DefaultAcceptsProbesFromAnotherEgressIp()
    {
        // [live fix 2026-11-20] some networks send TCP (presence) and UDP (probes) from different public IPs
        Assert.False(new LinkProbeConfigurations().RequireSameIp);
        var presence = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = true, Probe = new LinkProbeConfigurations { MinSamples = 20 } }, clock: () => 0);
        presence.Upsert(new PresenceReport { PilotId = 41, Connection = "wired" }, 0);
        var s = svc.BindSession(41, null, 0, IPAddress.Parse("198.51.100.7"))!;
        Drive(svc.Probes, s, new IPEndPoint(IPAddress.Parse("203.0.113.50"), 40000), 0, 10, _ => 20);
        Assert.Equal(LinkKind.Wired, svc.Lookup(41, 10).Kind);
        Assert.Equal(s, svc.BindSession(41, s, 11, IPAddress.Parse("203.0.113.99")));   // TCP egress changed: same session
        Assert.NotEqual(s, svc.BindSession(42, s, 11, IPAddress.Parse("198.51.100.7")));  // still never shared across pilots
    }

    [Fact]
    public void OneOrTwoEarlyLossesDoNotFlipAStableLink()
    {
        var o = new LinkProbeConfigurations { MinSamples = 50, MaxLossPercent = 2, MinLostForVerdict = 3 };
        var rtts = Enumerable.Repeat(20.0, 88).ToList();
        Assert.Equal(ProbeVerdict.WiredLike, LinkProbeStore.Evaluate(rtts, 2, o).Verdict);   // 2.2 % but only 2 lost
        Assert.Equal(ProbeVerdict.WirelessLike, LinkProbeStore.Evaluate(rtts, 3, o).Verdict);
        Assert.Equal(ProbeVerdict.WirelessLike, LinkProbeStore.Evaluate(new List<double>(), 60, o).Verdict);   // silent peer
    }

    [Fact]
    public void ProbesOffTrustsReportedKind()
    {
        var presence = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = true, Probe = new() { Enabled = false } });
        presence.Upsert(new PresenceReport { PilotId = 5, Connection = "wired" }, 0);
        Assert.Null(svc.BindSession(5, null, 0));
        Assert.Equal(LinkKind.Wired, svc.Lookup(5, 1).Kind);
    }

    // ---------------- matchmaker ----------------

    [Fact]
    public void WiredOnlyNeverMeetsWifiEitherWay()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [2] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns);
        var a = Entry(OneOnOne, 1);
        var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Null(mm.Check(b.Myclient.NodeId, 2).Room);
        Assert.True(mm.ConnFilterBlocks > 0);

        // b's own filter blocks too: wired-or-unknown b won't meet a Wi-Fi a
        var conns2 = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wifi, ConnPref.Anyone),
            [2] = new(LinkKind.Wired, ConnPref.WiredOrUnknown),
        };
        var mm2 = New(conns2);
        var c = Entry(OneOnOne, 1);
        var d = Entry(OneOnOne, 2);
        mm2.Entry(c, 0); mm2.Entry(d, 1);
        Assert.Null(mm2.Check(c.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void OnlineTagPartnersPairDespiteFilters()
    {
        // [live fix 2026-11-20] two friends who picked each other (world 5 pair key) must not be stranded by the filter
        var conns = new Dictionary<uint, PlayerConn>
        {
            [10] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [20] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns);
        Request.EntryMatching Tag(uint pilot, uint partner)
        {
            var e = Entry(Matchmaker.OnlineTagWorld, pilot);
            e.Myplayer.Parameters[1].parameter = Math.Min(pilot, partner);
            return e;
        }
        var a = Tag(20, 10);
        var b = Tag(10, 20);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.ConnFilterBlocks);
    }

    [Fact]
    public void RecruitPartnersStillHonorFilters()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [10] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [20] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns);
        var a = Entry(Matchmaker.CasualRecruitWorld, 20);
        var b = Entry(Matchmaker.CasualRecruitWorld, 10);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.True(mm.ConnFilterBlocks > 0);
    }

    [Fact]
    public void AllowedPairsStillMeet()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOrUnknown),
            [2] = new(LinkKind.Unknown, ConnPref.Anyone),
        };
        var mm = New(conns);
        var a = Entry(OneOnOne, 1);
        var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Equal(0, mm.ConnFilterBlocks);
    }

    [Fact]
    public void FeatureOffIgnoresFilters()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [2] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns, enabled: false);
        var a = Entry(OneOnOne, 1);
        var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 2).Room);
    }

    [Fact]
    public void WidensAfterTheConfiguredWait()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [2] = new(LinkKind.Wifi, ConnPref.Anyone),
        };
        var mm = New(conns, widen: 45);
        var a = Entry(OneOnOne, 1);
        var b = Entry(OneOnOne, 2);
        mm.Entry(a, 0); mm.Entry(b, 10);
        Assert.Null(mm.Check(a.Myclient.NodeId, 44).Room);
        Assert.NotNull(mm.Check(a.Myclient.NodeId, 46).Room);
    }

    [Fact]
    public void TeamCountsAsItsWorstMember()
    {
        // Mix: a duo (wired + Wi-Fi) and two wired-or-unknown solos. The duo is "wifi", so the solos refuse it.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.Anyone),
            [2] = new(LinkKind.Wifi, ConnPref.Anyone),
            [3] = new(LinkKind.Wired, ConnPref.WiredOrUnknown),
            [4] = new(LinkKind.Unknown, ConnPref.Anyone),
        };
        var mm = New(conns);
        var duo = Entry(Mix, 1, 2);
        var s3 = Entry(Mix, 3);
        var s4 = Entry(Mix, 4);
        mm.Entry(duo, 0); mm.Entry(s3, 0); mm.Entry(s4, 0);
        Assert.Null(mm.Check(duo.Myclient.NodeId, 1).Room);

        // Same shape with the Wi-Fi member on unknown: the room forms.
        conns[2] = new(LinkKind.Unknown, ConnPref.Anyone);
        var mm2 = New(conns);
        var duo2 = Entry(Mix, 1, 2);
        var t3 = Entry(Mix, 3);
        var t4 = Entry(Mix, 4);
        mm2.Entry(duo2, 0); mm2.Entry(t3, 0); mm2.Entry(t4, 0);
        Assert.NotNull(mm2.Check(duo2.Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void FourMixedPlayersSplitByFilter()
    {
        // Two wired-only players and two Wi-Fi players in 1on1: wired pair with wired, Wi-Fi with Wi-Fi.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.WiredOnly),
            [2] = new(LinkKind.Wifi, ConnPref.Anyone),
            [3] = new(LinkKind.Wifi, ConnPref.Anyone),
            [4] = new(LinkKind.Wired, ConnPref.WiredOnly),
        };
        var mm = New(conns);
        var es = new[] { Entry(OneOnOne, 1), Entry(OneOnOne, 2), Entry(OneOnOne, 3), Entry(OneOnOne, 4) };
        for (var i = 0; i < es.Length; i++) mm.Entry(es[i], i);
        var r1 = mm.Check(es[0].Myclient.NodeId, 5).Room!;
        var r2 = mm.Check(es[1].Myclient.NodeId, 5).Room!;
        Assert.Equal(new[] { es[0].Myclient.NodeId, es[3].Myclient.NodeId }.OrderBy(x => x), r1.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
        Assert.Equal(new[] { es[1].Myclient.NodeId, es[2].Myclient.NodeId }.OrderBy(x => x), r2.Clients.Select(c => c.Client.NodeId).OrderBy(x => x));
    }

    [Fact]
    public void PresenceKeepsTheFilterAndOldReportsMeanAnyone()
    {
        var p = new PlayerPresenceStore();
        p.Upsert(new PresenceReport { PilotId = 9, Connection = "wifi", ConnFilter = "wired-or-unknown" }, 0);
        Assert.Equal((LinkKind.Wifi, ConnPref.WiredOrUnknown, (string?)null), p.ConnOf(9, 1, 90));
        p.Upsert(new PresenceReport { PilotId = 9, Connection = "wifi" }, 2);   // older Client: no filter field
        Assert.Equal(ConnPref.Anyone, p.ConnOf(9, 3, 90)!.Value.Pref);
        Assert.Null(p.ConnOf(9, 200, 90));
        Assert.Null(p.ConnOf(10, 0, 90));
    }

    // ---------------- [2026-11-22] the shown word (player list / room view) ----------------

    [Theory]
    [InlineData(LinkKind.Wired, ProbeVerdict.None, LinkKind.Wired)]
    [InlineData(LinkKind.Wired, ProbeVerdict.Pending, LinkKind.Wired)]
    [InlineData(LinkKind.Wired, ProbeVerdict.WiredLike, LinkKind.Wired)]
    [InlineData(LinkKind.Wired, ProbeVerdict.WirelessLike, LinkKind.Unknown)]
    [InlineData(LinkKind.Wifi, ProbeVerdict.WiredLike, LinkKind.Wifi)]
    [InlineData(LinkKind.Unknown, ProbeVerdict.WiredLike, LinkKind.Unknown)]
    public void ShownWord(LinkKind reported, ProbeVerdict verdict, LinkKind want) =>
        Assert.Equal(want, ConnectionFilter.Shown(reported, verdict));

    [Fact]
    public void PlayerListShowsReportedWiredWhileProbesAreStillChecking()
    {
        var presence = new PlayerPresenceStore();
        var svc = new ConnectionFilterService(presence, new ConnectionFilterConfigurations { Enabled = true, RequireVerifiedWired = true, Probe = new LinkProbeConfigurations { MinSamples = 50 } }, clock: () => 0);
        presence.Upsert(new PresenceReport { PilotId = 51, Name = "A", Connection = "wired" }, 0);
        presence.Upsert(new PresenceReport { PilotId = 52, Name = "B", Connection = "wired" }, 0);
        var s51 = svc.BindSession(51, null, 0)!;
        var s52 = svc.BindSession(52, null, 0)!;
        // no verdict yet: the filter still treats them as unverified, the list shows what the Client detected
        Assert.Equal(LinkKind.Unknown, svc.Lookup(51, 1).Kind);
        Assert.Equal(LinkKind.Wired, svc.Lookup(51, 1).Shown);
        var live = new[] { new LiveCabinet(51, "searching", "mix-match", 0) };
        var list = presence.Build(new Matchmaker.StatusCounts(2, 1, 0, 0), live, 1, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.All(list.Players, p => Assert.Equal("wired", p.Connection));
        Assert.Equal("wired", svc.Status(51, 1).Shown);
        Assert.Equal("unknown", svc.Status(51, 1).Effective);
        // a steady link verifies; a jittery one is shown as Unknown
        var rnd = new Random(5);
        Drive(svc.Probes, s51, PeerA, 0, 20, _ => 20 + rnd.NextDouble());
        Drive(svc.Probes, s52, PeerB, 0, 20, _ => 20 + rnd.NextDouble() * 50);
        presence.Upsert(new PresenceReport { PilotId = 51, Name = "A", Connection = "wired" }, 20);
        presence.Upsert(new PresenceReport { PilotId = 52, Name = "B", Connection = "wired" }, 20);
        list = presence.Build(new Matchmaker.StatusCounts(2, 0, 0, 0), Array.Empty<LiveCabinet>(), 21, 90, 200, "test", 5, DateTime.UtcNow);
        Assert.Equal("wired", list.Players.Single(p => p.Name == "A").Connection);
        Assert.Equal("unknown", list.Players.Single(p => p.Name == "B").Connection);
        Assert.Equal(LinkKind.Wired, svc.Lookup(51, 21).Kind);
    }

    [Fact]
    public void FederationCarriesTheShownWord()
    {
        var c = new PlayerConn(LinkKind.Unknown, ConnPref.Anyone) { ShownKind = LinkKind.Wired, Bars = 0 };
        var back = ServerInfinite.Federation.FederationNode.ConnFrom(ServerInfinite.Federation.FederationNode.ConnTo(c));
        Assert.Equal(LinkKind.Unknown, back.Kind);
        Assert.Equal(LinkKind.Wired, back.Shown);
        // an older peer without "s": shown = kind
        var old = new System.Text.Json.Nodes.JsonObject { ["k"] = "wired", ["p"] = "anyone" };
        Assert.Equal(LinkKind.Wired, ServerInfinite.Federation.FederationNode.ConnFrom(old).Shown);
    }
}
