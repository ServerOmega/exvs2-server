using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-18 max P2P ping] A player's own cab-to-cab ping limit (Any / 80 / 120 / 160 / 200 ms): every human pair must be at or under the
// stricter side's current limit; measured samples beat the server estimate; unknown never blocks; the limit widens with the player's own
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

    /// <summary>Players 100.. with their max P2P choice and RTT to the matchmaker (null = not measured).</summary>
    private (List<Request.EntryMatching> Es, Matchmaker Mm) Queue(uint world, int[] maxP2p, double?[]? rtt = null, Action<Matchmaker>? tweak = null)
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e7, NoCpuPartner = true, CrossWorldTeamRooms = false, PingTiebreak = false, QualityFallback = false,
            PingAwarePeerTtlSeconds = 1e7,
        };
        mm.ConnectionOf = am =>
        {
            var i = (int)am - 100;
            return i < 0 || i >= maxP2p.Length ? PlayerConn.Default
                : PlayerConn.Default with { MaxP2pMs = maxP2p[i], RttMs = rtt is null ? null : rtt[i] };
        };
        tweak?.Invoke(mm);
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < maxP2p.Length; i++)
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
    public void Choices_are_cleaned_and_widen_one_step_at_a_time()
    {
        Assert.Equal(0, ConnectionFilter.CleanMaxP2pMs(null));
        Assert.Equal(0, ConnectionFilter.CleanMaxP2pMs(100));
        Assert.Equal(120, ConnectionFilter.CleanMaxP2pMs(120));
        Assert.Equal(80, ConnectionFilter.WidenMaxP2p(80, 0, 3));
        Assert.Equal(120, ConnectionFilter.WidenMaxP2p(80, 1, 3));
        Assert.Equal(160, ConnectionFilter.WidenMaxP2p(80, 2, 3));
        Assert.Equal(0, ConnectionFilter.WidenMaxP2p(80, 3, 3));     // dropped at the last step
        Assert.Equal(0, ConnectionFilter.WidenMaxP2p(200, 1, 3));    // past 200 = Any
        Assert.Equal(0, ConnectionFilter.WidenMaxP2p(0, 1, 3));
    }

    [Fact]
    public void A_strict_player_does_not_block_the_others()
    {
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0, 0 }, tweak: m => { for (uint x = 101; x <= 104; x++) m.NotePeerRtt(100, x, 150, 0); });
        var room = mm.Check(es[1].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(Pick(es, 1, 2, 3, 4), Nodes(room!));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.True(mm.MaxP2pDefers > 0);
    }

    [Fact]
    public void The_stricter_of_the_two_limits_applies()
    {
        var (es, mm) = Queue(Mix, new[] { 200, 80, 0, 0 }, tweak: m => m.NotePeerRtt(100, 101, 150, 0));
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var (es2, mm2) = Queue(Mix, new[] { 200, 160, 0, 0 }, tweak: m => m.NotePeerRtt(100, 101, 150, 0));
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void Without_a_measured_sample_the_server_estimate_is_used_and_the_limit_widens_with_wait()
    {
        // 60 + 60 ms to this matchmaker = ~120 ms pair estimate
        var rtt = new double?[] { 60, 60, 60, 60 };
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, rtt);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 31).Room);   // first step (30 s): 80 → 120
    }

    [Fact]
    public void A_measured_sample_beats_the_estimate()
    {
        var rtt = new double?[] { 100, 100, 10, 10 };   // estimate 200 ms for 100–101
        var (es, mm) = Queue(Mix, new[] { 80, 80, 0, 0 }, rtt, m =>
        {
            m.NotePeerRtt(100, 101, 70, 0);
            foreach (var a in new uint[] { 100, 101 }) foreach (var b in new uint[] { 102, 103 }) m.NotePeerRtt(a, b, 60, 0);
        });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void Unknown_ping_never_blocks_and_old_clients_mean_any()
    {
        var (es, mm) = Queue(Mix, new[] { 80, 80, 80, 80 });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
        var (es2, mm2) = Queue(Mix, new[] { 0, 0, 0, 0 }, new double?[] { 150, 150, 150, 150 });
        Assert.NotNull(mm2.Check(es2[0].Myclient.NodeId, 1).Room);
        Assert.Equal(0, mm2.MaxP2pDefers);
    }

    [Fact]
    public void Off_ignores_the_choice()
    {
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, tweak: m => { m.MaxP2pPing = false; m.NotePeerRtt(100, 101, 150, 0); });
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void The_limit_is_dropped_at_the_last_widen_step()
    {
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, tweak: m => { m.PingHardCapMs = 0; m.NotePeerRtt(100, 101, 240, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 46).Room);    // 80 → 160 after two steps; 240 still over
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 61).Room); // dropped at 60 s
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Quality_fallback_policy_is_configurable(bool pastFallback, bool roomAt35s)
    {
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, tweak: m =>
        {
            m.QualityFallback = true; m.QualityFallbackSeconds = 30; m.MaxP2pPastQualityFallback = pastFallback;
            m.NotePeerRtt(100, 101, 150, 0);
        });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 1).Room);
        Assert.Equal(roomAt35s, mm.Check(es[0].Myclient.NodeId, 35).Room is not null);   // 120 ms limit at 35 s; 150 measured
    }

    [Fact]
    public void Telemetry_counts_search_time_with_the_preference_on_and_off()
    {
        var logs = new List<string>();
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, tweak: m => { m.Log = logs.Add; m.NotePeerRtt(100, 101, 150, 0); });
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 44).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 46).Room);   // 80 → 120 at 30 s, → 160 at 45 s
        var st = mm.MaxP2pStats;
        Assert.Equal(1, st.SearchesOn);
        Assert.Equal(3, st.SearchesOff);
        Assert.Equal(46, st.WaitOnAvg, 3);
        Assert.Equal(46, st.WaitOffAvg, 3);
        Assert.Contains(logs, l => l.StartsWith("max-p2p: node="));
        Assert.Contains(logs, l => l.StartsWith("max-p2p: room"));
    }

    [Fact]
    public void A_post_battle_peer_report_is_validated_and_feeds_the_limit()
    {
        var (es, mm) = Queue(OneOnOne, new[] { 80, 0 }, tweak: m => m.PingHardCapMs = 0);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 1).Room);   // unknown ping: matched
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

        // both search again: the measured 150 ms is over player 100's 80 ms limit
        var a2 = Solo(OneOnOne, 100); var b2 = Solo(OneOnOne, 101);
        mm.Entry(a2, 40); mm.Entry(b2, 40);
        Assert.Null(mm.Check(a2.Myclient.NodeId, 41).Room);
        Assert.True(mm.MaxP2pDefers > 0);
    }

    [Fact]
    public void An_older_sample_never_replaces_a_newer_one()
    {
        var (es, mm) = Queue(Mix, new[] { 80, 0, 0, 0 }, tweak: m =>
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
    }
}
