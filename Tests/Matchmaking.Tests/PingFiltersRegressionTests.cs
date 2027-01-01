using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-21 ping filters] FatSheep: "Never widen my search and Avoid laggy players don't work; I keep getting 300+ ms players, and a
// refused start holds the whole room". Every case failed on 8af4ba4. Only public APIs that existed there are used, so this file also
// builds against the old code (PingFiltersFederationTests covers the new wire pieces).
public class PingFiltersRegressionTests
{
    private uint _node = 9800;
    private const uint Mix = 23, OneOnOne = 20;

    private static Client Cl(uint node)
    {
        var c = new Client { NodeId = node, PcbSerial = $"R{node}", LocId = $"L{node}", PrefCode = 13 };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, uint am, uint partnerAm = 0)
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
        if (partnerAm != 0)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = partnerAm } });
        return e;
    }

    private static PlayerConn C(int bars = 0, bool noWiden = false, double? rtt = 20, int maxP2p = 0, int avoidLag = 0) =>
        PlayerConn.Default with { ChosenMinBars = bars, NoWiden = noWiden, RttMs = rtt, MaxP2pMs = maxP2p, AvoidLag = avoidLag };

    /// <summary>Players 100.. with these connections; <paramref name="teams"/> pairs 100+101 and 102+103 as two-player units.</summary>
    private (List<Request.EntryMatching> Es, Matchmaker Mm, List<string> Log) Queue(uint world, PlayerConn[] conns, Action<Matchmaker>? tweak = null, bool teams = false)
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e7, NoCpuPartner = true, CrossWorldTeamRooms = false, PingTiebreak = false, QualityFallback = false,
            PingAwarePeerTtlSeconds = 1e7, ConnFilterWidenSteps = new[] { 60.0, 120.0 }, Log = log.Add,
        };
        mm.ConnectionOf = am => { var i = (int)am - 100; return i < 0 || i >= conns.Length ? PlayerConn.Default : conns[i]; };
        tweak?.Invoke(mm);
        var es = new List<Request.EntryMatching>();
        if (teams)
            for (var i = 0; i + 1 < conns.Length; i += 2) es.Add(Entry(world, (uint)(100 + i), (uint)(101 + i)));
        else
            for (var i = 0; i < conns.Length; i++) es.Add(Entry(world, (uint)(100 + i)));
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        return (es, mm, log);
    }

    private static Matchmaker.Room? RoomOf(Matchmaker mm, Request.EntryMatching e, double t) => mm.Check(e.Myclient.NodeId, t).Room;

    private static string SerialKeyOf(Matchmaker mm, uint roomId, uint viewerAm, uint am, double t) =>
        mm.CurrentRoomOf(viewerAm, t)!.Seats.Single(s => s.PilotKey == Matchmaker.SeatPilotKey(roomId, am)).SerialKey!;

    // ---- the owner's rule: one player's limit applies to every link of the room they would join ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_A_has_a_ping_limit_yet_the_link_between_C_and_D_is_held_to_it(bool cAndDAreTeammates)
    {
        // A: 5 bars only + never widen (80 ms cab-to-cab). B, C, D: no limit. Every estimate is 40 ms; C–D measured 150 ms.
        PlayerConn[] Conns() => new[] { C(bars: 5, noWiden: true), C(), C(), C() };
        (List<Request.EntryMatching> Es, Matchmaker Mm, List<string> Log) Make(double cd) => cAndDAreTeammates
            ? QueueMixed(Conns(), m => m.NotePeerRtt(102, 103, cd, 0))
            : Queue(Mix, Conns(), m => m.NotePeerRtt(102, 103, cd, 0));

        var (es, mm, _) = Make(150);
        Assert.Null(RoomOf(mm, es[0], 1));
        Assert.Null(RoomOf(mm, es[0], 500));   // never widen: still held
        Assert.True(mm.MaxP2pDefers > 0);

        var (ok, okMm, _) = Make(40);
        Assert.NotNull(RoomOf(okMm, ok[0], 1));
    }

    /// <summary>A and B solo, C+D one team (2 vs 2 in Mix).</summary>
    private (List<Request.EntryMatching> Es, Matchmaker Mm, List<string> Log) QueueMixed(PlayerConn[] conns, Action<Matchmaker> tweak)
    {
        var (_, mm, log) = Queue(Mix, Array.Empty<PlayerConn>(), m => m.ConnectionOf = am => { var i = (int)am - 100; return i < 0 || i >= conns.Length ? PlayerConn.Default : conns[i]; });
        tweak(mm);
        var es = new List<Request.EntryMatching> { Entry(Mix, 100), Entry(Mix, 101), Entry(Mix, 102, 103) };
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        return (es, mm, log);
    }

    [Fact]
    public void Avoid_laggy_players_of_one_player_keeps_every_separated_pair_of_the_room_apart()
    {
        // only A chose "always"; C and D (who chose nothing) had a laggy battle together
        var (es, mm, log) = Queue(Mix, new[] { C(avoidLag: 2), C(), C(), C() }, m => m.NotePairSeparation(102, 103, 320, 0));
        Assert.Null(RoomOf(mm, es[0], 1));
        Assert.Null(RoomOf(mm, es[0], 200));
        Assert.Contains(log, l => l.Contains("another player of the room chose Avoid laggy players"));

        var (ok, okMm, _) = Queue(Mix, new[] { C(), C(), C(), C() }, m => m.NotePairSeparation(102, 103, 320, 0));
        Assert.NotNull(RoomOf(okMm, ok[0], 1));
    }

    [Fact]
    public void One_measured_good_link_does_not_hide_an_unmeasured_bad_one()
    {
        // two teams: 100+101 vs 102+103. 103 is 200 ms from this server, so every link to 103 is ~220 ms; only 100–102 was measured (30 ms).
        var conns = new[] { C(bars: 4, noWiden: true), C(), C(), C(rtt: 200) };
        var (es, mm, _) = Queue(Mix, conns, m => m.NotePeerRtt(100, 102, 30, 0), teams: true);
        Assert.Null(RoomOf(mm, es[0], 1));
    }

    // ---- never widen and the max P2P ping choice ----

    [Fact]
    public void Never_widen_without_bars_still_sets_a_ping_ceiling()
    {
        var (es, mm, _) = Queue(OneOnOne, new[] { C(noWiden: true, rtt: 150), C(rtt: 150) });   // ~300 ms
        Assert.Null(RoomOf(mm, es[0], 1));
        Assert.Null(RoomOf(mm, es[0], 500));

        var (ok, okMm, _) = Queue(OneOnOne, new[] { C(noWiden: true, rtt: 100), C(rtt: 100) });   // ~200 ms
        Assert.NotNull(RoomOf(okMm, ok[0], 1));
    }

    [Theory]
    [InlineData(134, true)]    // ~268 ms: under the 275 ms default ceiling (it was 260)
    [InlineData(139, false)]   // ~278 ms: over it
    public void The_never_widen_ceiling_defaults_to_275_ms(double rtt, bool matches)
    {
        var (es, mm, _) = Queue(OneOnOne, new[] { C(noWiden: true, rtt: rtt), C(rtt: rtt) });
        Assert.Equal(matches, RoomOf(mm, es[0], 1) is not null);
        if (!matches) Assert.Null(RoomOf(mm, es[0], 500));   // and never widened
    }

    [Fact]
    public void The_max_P2P_ping_choice_is_honoured()
    {
        var (es, mm, _) = Queue(OneOnOne, new[] { C(maxP2p: 200, noWiden: true, rtt: 115), C(rtt: 115) });   // ~230 ms
        Assert.Null(RoomOf(mm, es[0], 1));

        var (ok, okMm, _) = Queue(OneOnOne, new[] { C(maxP2p: 200, noWiden: true, rtt: 90), C(rtt: 90) });   // ~180 ms
        Assert.NotNull(RoomOf(okMm, ok[0], 1));
    }

    [Fact]
    public void The_human_first_relaxed_pass_keeps_ping_limits_from_second_zero()
    {
        // 4+ bars (160 ms) without never widen; the estimate is ~320 ms. The relaxed pass used to judge it as fully widened at once.
        var (es, mm, _) = Queue(OneOnOne, new[] { C(bars: 4, rtt: 160), C(rtt: 160) }, m => m.MinimizeHumanWait = true);
        Assert.Null(RoomOf(mm, es[0], 1));
        Assert.Null(RoomOf(mm, es[0], 59));
    }

    // ---- a refused pre-battle start ----

    private static void ReenterAll(Matchmaker mm, IEnumerable<Request.EntryMatching> es, double t)
    {
        foreach (var e in es) { e.ApplyId++; Assert.Equal(ErrorCode.Success, mm.Entry(e, t)); }
    }

    [Fact]
    public void A_refused_start_keeps_the_pair_apart_through_the_fallback_and_human_first_passes_until_the_hold_ends()
    {
        var (es, mm, _) = Queue(OneOnOne, new[] { C(), C() }, m =>
        {
            m.MinimizeHumanWait = true; m.QualityFallback = true; m.QualityFallbackSeconds = 30;
            m.RematchCooldownSeconds = 0;
        });
        var room = RoomOf(mm, es[0], 1);
        Assert.NotNull(room);
        RoomOf(mm, es[1], 1);
        var sk = SerialKeyOf(mm, room!.RoomId, 100, 101, 1);
        Assert.Equal(1, mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, 100), new[] { (sk, 320) }, 2));

        ReenterAll(mm, es, 3);
        Assert.Null(RoomOf(mm, es[0], 3));
        Assert.Null(RoomOf(mm, es[0], 40));    // past the 30 s quality fallback (the measured cap is exempt there)
        Assert.Null(RoomOf(mm, es[0], 50));
        Assert.NotNull(RoomOf(mm, es[0], 2 + 60 + 1));   // the default hold (60 s) is over
    }

    [Fact]
    public void The_refused_start_hold_is_a_config_value()
    {
        var (es, mm, _) = Queue(OneOnOne, new[] { C(), C() }, m =>
        {
            m.PreBattleRefusalHoldSeconds = 15;
            m.PingHardCapMs = 0;   // isolate the hold from the measured hard cap
        });
        var room = RoomOf(mm, es[0], 1);
        Assert.NotNull(room);
        RoomOf(mm, es[1], 1);
        var sk = SerialKeyOf(mm, room!.RoomId, 100, 101, 1);
        Assert.Equal(1, mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, 100), new[] { (sk, 320) }, 2));
        ReenterAll(mm, es, 3);
        Assert.Null(RoomOf(mm, es[0], 10));
        Assert.NotNull(RoomOf(mm, es[0], 2 + 15 + 1));
    }

    [Fact]
    public void A_later_low_pre_battle_sample_does_not_erase_the_worst_one()
    {
        // A: 4+ bars (160 ms) and never widen. The game's pre-battle check saw 200 ms, then 40 ms a few seconds later.
        var (es, mm, _) = Queue(OneOnOne, new[] { C(bars: 4, noWiden: true), C() });
        var room = RoomOf(mm, es[0], 1)!;
        RoomOf(mm, es[1], 1);
        Assert.Equal(1, mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, 100), new[] { (SerialKeyOf(mm, room.RoomId, 100, 101, 2), 200) }, 2));
        Assert.Equal(1, mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, 101), new[] { (SerialKeyOf(mm, room.RoomId, 101, 100, 10), 40) }, 10));
        ReenterAll(mm, es, 11);
        Assert.Null(RoomOf(mm, es[0], 12));
    }

    [Fact]
    public void A_refused_four_human_room_is_let_go_at_once_instead_of_held_while_loading()
    {
        var (es, mm, log) = Queue(Mix, new[] { C(), C(), C(), C() });
        var room = RoomOf(mm, es[0], 1)!;
        Assert.Equal(4, room.Humans);
        foreach (var e in es.Skip(1)) RoomOf(mm, e, 1);
        mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, 100), new[] { (SerialKeyOf(mm, room.RoomId, 100, 101, 2), 320) }, 2);

        es[0].ApplyId++;
        Assert.Equal(ErrorCode.Success, mm.Entry(es[0], 3));
        Assert.DoesNotContain(log, l => l.StartsWith("PAIR-SEARCH reject-reentry"));
        Assert.NotEqual(room.RoomId, RoomOf(mm, es[0], 3)?.RoomId);
    }
}
