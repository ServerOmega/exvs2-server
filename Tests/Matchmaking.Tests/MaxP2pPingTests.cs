using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-18 max P2P ping] A player's own cab-to-cab ping limit (Any / 80 / 120 / 160 / 200 ms): every human pair must be at or under the
// strictest current limit in the room ([2026-12-21] every link, not only the strict player's own); measured samples beat the server estimate;
// [2026-12-21] unknown fails while a limit is in force, until UnknownPingWaitSeconds; the limit widens with the player's own
// wait; a strict player never blocks others; post-battle peer reports feed the same pair-RTT cache.
public class MaxP2pPingTests
{
    private uint _node = 9400;
    private const uint Mix = 23, OneOnOne = 20;

    private static Client Cl(uint node)
    {
        var c = new Client { NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world, uint am)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node), MatchingTimeout = 6000,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    /// <summary>Players 100.. with their minimum-bars choice (the cab-to-cab limit follows it: 5 = 80, 4 = 160, 3 = 260 ms) and RTT to the
    /// matchmaker (null = not measured). Bars widen at 60 s / 120 s like the server default.</summary>
    private (List<Request.EntryMatching> Es, Matchmaker Mm) Queue(uint world, int[] minBars, double?[]? rtt = null, Action<Matchmaker>? tweak = null, int[]? avoidLag = null, bool[]? noWiden = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e7, NoCpuPartner = true, CrossWorldTeamRooms = false, PingTiebreak = false, QualityFallback = false,
            PingAwarePeerTtlSeconds = 1e7,
            ConnFilterWidenSteps = new[] { 60.0, 120.0 },
        };
        mm.ConnectionOf = am =>
        {
            var i = (int)am - 100;
            return i < 0 || i >= minBars.Length ? PlayerConn.Default
                : PlayerConn.Default with { ChosenMinBars = minBars[i], NoWiden = noWiden is not null && noWiden[i], RttMs = rtt is null ? null : rtt[i], AvoidLag = avoidLag is null ? 0 : avoidLag[i] };
        };
        tweak?.Invoke(mm);
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < minBars.Length; i++)
        {
            var e = Solo(world, (uint)(100 + i));
            Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
            es.Add(e);
        }
        return (es, mm);
    }

    private static HashSet<uint> Nodes(Matchmaker.Room r) => r.Clients.Select(c => c.Client.NodeId).ToHashSet();
    private static HashSet<uint> Pick(List<Request.EntryMatching> es, params int[] i) => i.Select(x => es[x].Myclient.NodeId).ToHashSet();

    [Fact]
    public void Bars_map_to_the_pair_bar_ping_thresholds()
    {
        var t = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1).PairBarsRttMs;
        Assert.Equal(new double[] { 80, 160, 260, 400 }, t);
        Assert.Equal(80, ConnectionFilter.BarsP2pLimitMs(5, t));
        Assert.Equal(160, ConnectionFilter.BarsP2pLimitMs(4, t));
        Assert.Equal(260, ConnectionFilter.BarsP2pLimitMs(3, t));
        Assert.Equal(400, ConnectionFilter.BarsP2pLimitMs(2, t));
        Assert.Equal(0, ConnectionFilter.BarsP2pLimitMs(0, t));
        Assert.Equal(0, ConnectionFilter.BarsP2pLimitMs(1, t));
        // widening one bar at a time, dropped at the last step (same as the bars filter)
        Assert.Equal(4, ConnectionFilter.Widen(ConnPref.Anyone, 5, 1, 2).MinBars);
        Assert.Equal(0, ConnectionFilter.Widen(ConnPref.Anyone, 5, 2, 2).MinBars);
        // the separate maxP2pPingMs field (older test Clients) is parsed and, when set, is a ping limit of its own (the lower of it and the bars limit)
        Assert.Equal(120, ConnectionFilter.CleanMaxP2pMs(120));
    }

    [Fact]
    public void A_strict_player_does_not_block_the_others()
    {
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0, 0 }, tweak: m => { for (uint x = 101; x <= 104; x++) m.NotePeerRtt(100, x, 150, 0); });
        var room = mm.Check(es[1].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(Pick(es, 1, 2, 3, 4), Nodes(room!));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.True(mm.MaxP2pDefers > 0);
    }

    [Fact]
    public void The_stricter_of_the_two_limits_applies()
    {
        // [2026-12-21] every other link needs a known ping too: 20 + 20 ms estimates
        var rtt = new double?[] { 20, 20, 20, 20 };
        var (es, mm) = Queue(Mix, new[] { 3, 5, 0, 0 }, rtt, m => m.NotePeerRtt(100, 101, 150, 0));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var (es2, mm2) = Queue(Mix, new[] { 3, 4, 0, 0 }, rtt, m => m.NotePeerRtt(100, 101, 150, 0));
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void Without_a_measured_sample_the_server_estimate_is_used_and_the_limit_widens_with_the_bars()
    {
        // 60 + 60 ms to this matchmaker = ~120 ms pair estimate
        var rtt = new double?[] { 60, 60, 60, 60 };
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, rtt);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 59).Room);     // 5 only = 80 ms until the first bars step
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 61).Room);   // first bars step (60 s): 5 only → 4+ = 160 ms
    }

    [Fact]
    public void Never_widen_keeps_the_bars_limit_on_the_cab_to_cab_ping()
    {
        var rtt = new double?[] { 60, 60, 60, 60 };
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, rtt, noWiden: new[] { true, false, false, false });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 61).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 140).Room);    // still 80 ms after every widening step
    }

    [Fact]
    public void A_measured_sample_beats_the_estimate()
    {
        var rtt = new double?[] { 100, 100, 10, 10 };   // estimate 200 ms for 100–101
        var (es, mm) = Queue(Mix, new[] { 5, 5, 0, 0 }, rtt, m =>
        {
            m.NotePeerRtt(100, 101, 70, 0);
            foreach (var a in new uint[] { 100, 101 }) foreach (var b in new uint[] { 102, 103 }) m.NotePeerRtt(a, b, 60, 0);
        });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void Unknown_ping_fails_under_a_limit_and_old_clients_mean_any()
    {
        // [2026-12-21 ping filters] a limit with no measured or estimated ping cannot be met at first; after
        // UnknownPingWaitSeconds the unknown ping no longer blocks.
        var (es, mm) = Queue(Mix, new[] { 5, 5, 5, 5 });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.True(mm.MaxP2pDefers > 0);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 9).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 10).Room);
        var (es2, mm2) = Queue(Mix, new[] { 0, 0, 0, 0 }, new double?[] { 150, 150, 150, 150 });
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 1).Room);
        Assert.Equal(0, mm2.MaxP2pDefers);
    }

    [Fact]
    public void After_the_unknown_ping_wait_a_hop_estimate_still_decides()
    {
        // 60 + 60 ms estimate is over the 5-bar 80 ms limit. After the unknown wait the estimate still applies.
        var rtt = new double?[] { 60, 60, 60, 60 };
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, rtt, noWiden: new[] { true, false, false, false });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 10).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 30).Room);
    }

    [Fact]
    public void Unknown_ping_wait_is_a_config_value()
    {
        var (es, mm) = Queue(Mix, new[] { 5, 5, 5, 5 }, tweak: m => m.UnknownPingWaitSeconds = 4);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 3).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 4).Room);

        var (off, offMm) = Queue(Mix, new[] { 5, 5, 5, 5 }, tweak: m => m.UnknownPingWaitSeconds = 0);
        Assert.NotNull(offMm.Check(off[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void Off_ignores_the_choice()
    {
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, tweak: m => { m.MaxP2pPing = false; m.NotePeerRtt(100, 101, 150, 0); });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void The_limit_is_dropped_at_the_last_bars_widen_step()
    {
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, tweak: m => { m.PingHardCapMs = 0; m.NotePeerRtt(100, 101, 240, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 61).Room);     // 5 only → 4+ = 160 ms at 60 s; 240 still over
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 119).Room);    // → 3+ = 260 ms would pass, but not yet
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 121).Room); // dropped at the last step (120 s)
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_wait_fallback_drops_the_bars_limit_unless_never_widen(bool neverWiden)
    {
        var (es, mm) = Queue(Mix, new[] { 4, 0, 0, 0 }, tweak: m =>
        {
            m.QualityFallback = true; m.QualityFallbackSeconds = 30;
            m.NotePeerRtt(100, 101, 200, 0);   // over 4+ = 160 ms, under 3+ = 260 ms
        }, noWiden: new[] { neverWiden, false, false, false });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        Assert.Equal(!neverWiden, mm.Check(es[0].Myclient.NodeId, 35).Room is not null);   // fallback judges as fully widened
    }

    [Fact]
    public void Telemetry_counts_search_time_with_the_preference_on_and_off()
    {
        var logs = new List<string>();
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, new double?[] { 20, 20, 20, 20 }, m => { m.Log = logs.Add; m.NotePeerRtt(100, 101, 150, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 44).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 59).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 61).Room);   // 5 only → 4+ = 160 ms at the first bars step
        var st = mm.MaxP2pStats;
        Assert.Equal(1, st.SearchesOn);
        Assert.Equal(3, st.SearchesOff);
        Assert.Equal(61, st.WaitOnAvg, 3);
        Assert.Equal(61, st.WaitOffAvg, 3);
        Assert.Contains(logs, l => l.StartsWith("max-p2p: node="));
        Assert.Contains(logs, l => l.StartsWith("max-p2p: room"));
    }

    [Fact]
    public void A_post_battle_peer_report_is_validated_and_feeds_the_limit()
    {
        var (es, mm) = Queue(OneOnOne, new[] { 5, 0 }, new double?[] { 20, 20 }, m => m.PingHardCapMs = 0);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);   // ~40 ms estimate: matched
        var view = mm.CurrentRoomOf(100, 1);
        Assert.NotNull(view);
        var pkA = Matchmaker.SeatPilotKey(view!.RoomId, 100);
        var skB = view.Seats.Single(s => s.PilotKey != pkA && s.SerialKey is not null).SerialKey!;

        (string?, int?, int?, double?) P(int p50, int n, double age) => (skB, p50, n, age);
        Assert.Equal(0, mm.NoteRoomPeerRtt(view.RoomId, "0123456789abcdef", new[] { P(150, 50, 5) }, 10));   // not a seat
        Assert.Equal(0, mm.NoteRoomPeerRtt(view.RoomId, pkA, new[] { P(150, 3, 5) }, 10));                  // too few samples
        Assert.Equal(0, mm.NoteRoomPeerRtt(view.RoomId, pkA, new[] { P(150, 50, 9999) }, 10));              // too old
        Assert.Equal(0, mm.NoteRoomPeerRtt(view.RoomId, pkA, new[] { P(0, 50, 5) }, 10));                   // out of range
        Assert.Equal(1, mm.NoteRoomPeerRtt(view.RoomId, pkA, new[] { P(150, 50, 5) }, 10));

        // both search again: the measured 150 ms is over player 100's 5 only limit (80 ms)
        var a2 = Solo(OneOnOne, 100); var b2 = Solo(OneOnOne, 101);
        mm.Entry(a2, 40); mm.Entry(b2, 40);
        Assert.Null(mm.Check(a2.Myclient.NodeId, 41).Room);
        Assert.True(mm.MaxP2pDefers > 0);
    }

    [Fact]
    public void An_older_sample_never_replaces_a_newer_one()
    {
        var (es, mm) = Queue(Mix, new[] { 5, 0, 0, 0 }, tweak: m =>
        {
            m.NotePeerRtt(100, 101, 150, 10);   // newer, over the limit
            m.NotePeerRtt(100, 101, 70, 5);     // measured earlier (e.g. a post-battle report with its age): ignored
        });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 11).Room);
    }

    [Fact]
    public void The_choice_crosses_federation_and_old_peers_mean_any()
    {
        var back = FederationNode.ConnFrom(FederationNode.ConnTo(PlayerConn.Default with { MaxP2pMs = 120 }));
        Assert.Equal(120, back.MaxP2pMs);
        var old = new JsonObject { ["k"] = "wired", ["p"] = "anyone" };
        Assert.Equal(0, FederationNode.ConnFrom(old).MaxP2pMs);
        Assert.Equal(0, FederationNode.ConnFrom(old).AvoidLag);
        Assert.Equal(2, FederationNode.ConnFrom(FederationNode.ConnTo(PlayerConn.Default with { AvoidLag = 2 })).AvoidLag);
        Assert.Equal(4, FederationNode.ConnFrom(FederationNode.ConnTo(PlayerConn.Default with { ChosenMinBars = 4 })).ChosenMinBars);
        // a peer from before the bars field: its bars-filter minimum is used
        Assert.Equal(3, FederationNode.ConnFrom(new JsonObject { ["k"] = "wired", ["p"] = "anyone", ["mb"] = 3 }).ChosenMinBars);
    }
    // ---- [2026-12-19 lag separation] a pair whose battle p50 was over 290 ms is remembered for 60 min; kept apart while either chose "Avoid laggy players" ----

    [Fact]
    public void Separation_defaults_are_290_ms_p50_60_min_soft()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1);
        var cfg = new ServerInfinite.Models.Config.ConnectionFilterConfigurations();
        Assert.Equal(290, mm.PairSeparateRttMs); Assert.Equal(290, cfg.PairSeparateRttMs);
        Assert.Equal("p50", cfg.PairSeparateMetric);
        Assert.Equal(3600, cfg.PairSeparateCooldownSeconds);
        Assert.Equal(30, cfg.PairSeparateHoldSeconds);
        Assert.True(cfg.PairSeparateAllowAlways);
        Assert.Equal(0, ConnectionFilter.ParseAvoidLag(null));
        Assert.Equal(1, ConnectionFilter.ParseAvoidLag("on"));
        Assert.Equal(2, ConnectionFilter.ParseAvoidLag("ALWAYS"));
        Assert.Equal(0, ConnectionFilter.ParseAvoidLag("maybe"));
    }

    [Fact]
    public void A_four_player_room_splits_a_separated_pair_when_an_alternative_exists()
    {
        var logs = new List<string>();
        var (es, mm) = Queue(Mix, new[] { 0, 0, 0, 0, 0 }, tweak: m => { m.Log = logs.Add; m.NotePairSeparation(100, 101, 320, 0); },
            avoidLag: new[] { 0, 1, 0, 0, 0 });   // only one of the two chose it: the stricter choice applies
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        var nodes = Nodes(room!);
        Assert.Equal(4, nodes.Count);
        Assert.False(nodes.Contains(es[0].Myclient.NodeId) && nodes.Contains(es[1].Myclient.NodeId));
        Assert.True(mm.PairSeparationHolds > 0);
        Assert.Equal(0, mm.PairSeparationFallbacks);
        Assert.Contains(logs, l => l.StartsWith("pair-separate: pair=") && l.Contains("kept apart"));
        foreach (var l in logs.Where(l => l.StartsWith("pair-separate"))) Assert.DoesNotContain("100", l.Replace("room=0", ""));
    }

    [Theory]
    [InlineData(1, true, true)]     // on: only room after the 30 s hold
    [InlineData(2, true, false)]    // always: never during the cooldown
    [InlineData(2, false, true)]    // always not allowed by the server: acts as on
    [InlineData(0, true, true)]     // nobody chose it: the pair meets at once
    public void Only_room_after_the_hold_follows_the_choice(int choice, bool allowAlways, bool roomAfter30s)
    {
        var (es, mm) = Queue(Mix, new[] { 0, 0, 0, 0 }, tweak: m =>
        {
            m.QualityFallback = true; m.QualityFallbackSeconds = 30; m.PairSeparateAllowAlways = allowAlways;
            m.NotePairSeparation(100, 101, 320, 0);
        }, avoidLag: new[] { choice, 0, 0, 0 });
        if (choice == 0) { Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room); return; }
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        Assert.Equal(roomAfter30s, mm.Check(es[0].Myclient.NodeId, 31).Room is not null);
        Assert.Equal(roomAfter30s ? 1 : 0, mm.PairSeparationFallbacks);
    }

    [Fact]
    public void A_separation_ends_after_its_cooldown()
    {
        var (es, mm) = Queue(Mix, new[] { 0, 0, 0, 0 }, tweak: m => { m.PairSeparateCooldownSeconds = 100; m.NotePairSeparation(100, 101, 320, -150); },
            avoidLag: new[] { 2, 2, 0, 0 });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Theory]
    [InlineData(290, null, "p50", false)]
    [InlineData(291, null, "p50", true)]
    [InlineData(200, 400, "p50", false)]
    [InlineData(200, 400, "p95", true)]
    [InlineData(291, null, "p95", true)]   // no p95 from the Client: p50 is used
    public void A_post_battle_report_over_the_threshold_records_a_separation(int p50, int? p95, string metric, bool separated)
    {
        var logs = new List<string>();
        var (es, mm) = Queue(OneOnOne, new[] { 0, 0 }, tweak: m => { m.PingHardCapMs = 0; m.PairSeparateMetric = metric; m.Log = logs.Add; },
            avoidLag: new[] { 1, 0 });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var view = mm.CurrentRoomOf(100, 1)!;
        var pkA = Matchmaker.SeatPilotKey(view.RoomId, 100);
        var skB = view.Seats.Single(s => s.PilotKey != pkA && s.SerialKey is not null).SerialKey!;
        Assert.Equal(1, mm.NoteRoomPeerRtt(view.RoomId, pkA, new (string?, int?, int?, int?, double?)[] { (skB, p50, p95, 600, 5) }, 10));
        Assert.Equal(separated ? 1 : 0, mm.PairSeparations);
        var line = Assert.Single(logs, l => l.StartsWith("ROOM-PEERRTT"));
        Assert.Contains($"p50={p50} p95={(p95?.ToString() ?? "-")} n=600 age=5s kept", line);
        Assert.DoesNotContain("PPER", line);   // no serials

        // both search again: kept apart only when separated (and no other room exists, so nothing forms)
        var a2 = Solo(OneOnOne, 100); var b2 = Solo(OneOnOne, 101);
        mm.Entry(a2, 40); mm.Entry(b2, 40);
        Assert.Equal(!separated, mm.Check(a2.Myclient.NodeId, 41).Room is not null);
    }

    [Fact]
    public void A_room_using_a_cached_measured_sample_logs_it()
    {
        var logs = new List<string>();
        var (es, mm) = Queue(Mix, new[] { 0, 0, 0, 0 }, tweak: m => { m.Log = logs.Add; m.NotePeerRtt(100, 101, 90, 0); });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Contains(logs, l => l.StartsWith("peer-rtt: room [") && l.Contains("=90ms"));
    }
}