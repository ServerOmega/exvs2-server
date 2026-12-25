using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-21 ping filters] Cross-server rooms: a peer that hosts the room must honour what each home knows (refused starts, separated
// pairs, measured pings) and every player's limit on every link. New wire fields are gated on Matchmaker.PairEvidenceCap.
public class PingFiltersFederationTests
{
    private const uint OneOnOne = 20, Mix = 23;

    private static PlayerConn Wired(int minBars = 0, bool noWiden = false, int avoidLag = 0, double rtt = 20) =>
        new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = rtt, ChosenMinBars = minBars, MinBars = minBars, NoWiden = noWiden, AvoidLag = avoidLag };

    private static (FedWorld W, FedServer La, FedServer Fr, Dictionary<uint, SeatProfile> P) Two()
    {
        var w = new FedWorld();
        var profiles = new Dictionary<uint, SeatProfile>();
        Action<Matchmaker> tweak = mm => { mm.ProfileOf = (am, _) => profiles.TryGetValue(am, out var p) ? p : null; mm.PingAwarePeerTtlSeconds = 1e7; };
        var la = w.Add("la", 101, mmTweak: tweak);
        var fr = w.Add("fr", 202, mmTweak: tweak);
        w.Start();
        w.Latency(la, fr, 10);
        return (w, la, fr, profiles);
    }

    private static string K(uint am) => Matchmaker.PeerRttKey(am);

    [Fact]
    public async Task A_pre_battle_ping_to_a_peer_servers_seat_is_kept_on_both_homes()
    {
        var (w, la, fr, p) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        p[a.Am] = new SeatProfile("A", false, 0, 0, 0, "stable") { PilotId = a.Am };
        p[b.Am] = new SeatProfile("B", false, 0, 0, 0, "stable") { PilotId = b.Am };
        await w.Pump(4);
        var room = w.Room(la, a.Node);
        Assert.NotNull(room);
        Assert.Equal(room!.RoomId, w.Room(fr, b.Node)?.RoomId);
        // one of the two is the host (its peer's seat has a card id), the other only knows the peer seat from the host's seat list
        foreach (var (srv, me) in new[] { (la, a.Am), (fr, b.Am) })
        {
            var sk = srv.Mm.CurrentRoomOf(me, w.Now())!.Seats.Single(s => !s.You).SerialKey!;
            Assert.Equal(1, srv.Mm.NoteRoomPreBattle(room.RoomId, Matchmaker.SeatPilotKey(room.RoomId, me), new[] { (sk, 320) }, w.Now()));
        }
        Assert.Equal(1, la.Mm.PreBattleRefusals);
        Assert.Equal(1, fr.Mm.PreBattleRefusals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_start_known_to_one_home_keeps_the_pair_apart_whoever_hosts(bool laKnows)
    {
        var (w, la, fr, _) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        (laKnows ? la : fr).Mm.NotePreBattleRefusal(a.Am, b.Am, 320, w.Now());
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        // the other home learned it from the ticket evidence (or the veto), so it cannot host the room either
        Assert.Equal(1, (laKnows ? fr : la).Mm.PreBattleRefusals);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("ping")]
    [InlineData("separation")]
    public async Task Only_a_LA_player_has_the_filter_and_the_bad_link_is_between_two_France_players(string bad)
    {
        // LA: A (5 bars + never widen = 80 ms, Avoid laggy players "always"), B. France: C, D. Every estimate (5 + 5 + the measured
        // server hop) is well under 80 ms, so a slow test machine's hop sample does not decide the "none" case.
        var (w, la, fr, _) = Two();
        var a = w.Enter(la, Mix, Wired(minBars: 5, noWiden: true, avoidLag: 2, rtt: 5));
        var b = w.Enter(la, Mix, Wired(rtt: 5));
        var c = w.Enter(fr, Mix, Wired(rtt: 5));
        var d = w.Enter(fr, Mix, Wired(rtt: 5));
        if (bad == "ping") fr.Mm.NotePeerRtt(c.Am, d.Am, 150, w.Now());            // France measured C–D; LA never saw it
        if (bad == "separation") fr.Mm.NotePairSeparation(c.Am, d.Am, 320, w.Now());
        await w.Pump(6);
        Matchmaker.Room?[] Rooms() => new[] { w.Room(la, a.Node), w.Room(la, b.Node), w.Room(fr, c.Node), w.Room(fr, d.Node) };
        for (var extra = 0; bad == "none" && extra < 6 && Rooms().Any(r => r is null); extra++) await w.Pump(1);
        var rooms = Rooms();
        if (bad == "none") Assert.All(rooms, Assert.NotNull);
        else Assert.All(rooms, Assert.Null);
    }

    [Fact]
    public void A_home_refuses_an_offer_whose_roster_has_a_link_it_knows_is_bad_and_old_hosts_still_get_an_ack()
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, FedEnabled = true, FedSelfId = "srv1-bbhome00000000000000", CrossAfterSeconds = 0, Log = log.Add,
        };
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(3101), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = 3101 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        Assert.Equal(ErrorCode.Success, mm.Entry(e, 100));
        var ticket = Assert.Single(mm.ExportTickets(100)).TicketId;
        mm.NotePreBattleRefusal(3101, 9101, 320, 100);

        var roster = new OfferRoster(new[] { (K(3101), 0), (K(9101), 1) }, 0, 0, false);
        Assert.Equal(ReserveAnswer.Refused, mm.ReserveTicket(ticket, "offer-veto-01", "srv1-zzhost0000000000000", 100.1, roster, out var veto));
        var v = Assert.Single(veto);
        Assert.Equal("r", v.Kind);
        Assert.Equal(320, v.Ms);
        Assert.Contains(log, l => l.StartsWith("XMATCH-VETO"));
        // an unrelated pair and a team's own link are not judged
        var ok = new OfferRoster(new[] { (K(3101), 0), (K(9101), 0), (K(9102), 1) }, 0, 0, false);
        Assert.Equal(ReserveAnswer.Ack, mm.ReserveTicket(ticket, "offer-veto-02", "srv1-zzhost0000000000000", 100.2, ok, out var none));
        Assert.Empty(none);
        // an older host sends no roster: the home answers as before
        var mm2 = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, FedEnabled = true, FedSelfId = "srv1-bbhome00000000000000", CrossAfterSeconds = 0,
        };
        Assert.Equal(ErrorCode.Success, mm2.Entry(e, 100));
        var t2 = Assert.Single(mm2.ExportTickets(100)).TicketId;
        mm2.NotePreBattleRefusal(3101, 9101, 320, 100);
        Assert.Equal(ReserveAnswer.Ack, mm2.ReserveTicket(t2, "offer-old-01", "srv1-zzhost0000000000000", 100.1));
    }

    [Fact]
    public void Ticket_evidence_latches_the_pair_on_the_host_and_only_for_the_tickets_own_seats()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, FedEnabled = true, FedSelfId = "srv1-aahost0000000000000", CrossAfterSeconds = 0,
        };
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(9101), MatchingTimeout = 600, Myplayer = new Player { BanapassportAmId = 9101 },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = OneOnOne },
        };
        var ev = new[]
        {
            new PairEvidence(0, K(3101), 320, "r", 300),
            new PairEvidence(1, K(3102), 320, "r", 300),   // no seat 1 on this ticket: dropped
        };
        mm.IngestTickets("srv1-bbpeer0000000000000", new[] { new FedTicketIn("t1", e, 30, new[] { PlayerConn.Default }, Array.Empty<string>()) { PairEvidence = ev } }, 100, 0);
        Assert.Equal(1, mm.PreBattleRefusals);
    }

    [Fact]
    public void Wire_round_trips_and_drops_bad_entries()
    {
        var ev = new[] { new PairEvidence(1, K(5), 312, "r", 590), new PairEvidence(0, K(6), 140, "m", 30) };
        var back = FederationNode.ReadPairEvidence(FederationNode.PairEvidenceTo(ev));
        Assert.Equal(ev, back);
        var junk = new JsonArray(
            new JsonObject { ["s"] = 9, ["p"] = K(5), ["ms"] = 1, ["k"] = "r", ["t"] = 1 },          // seat out of range
            new JsonObject { ["s"] = 0, ["p"] = "NOT-A-KEY", ["ms"] = 1, ["k"] = "r", ["t"] = 1 },
            new JsonObject { ["s"] = 0, ["p"] = K(5), ["ms"] = 1, ["k"] = "x", ["t"] = 1 },           // unknown kind
            new JsonObject { ["s"] = 0, ["p"] = K(5), ["ms"] = 99999, ["k"] = "m", ["t"] = 1 },
            new JsonObject { ["s"] = 0, ["p"] = K(5), ["ms"] = 1, ["k"] = "m", ["t"] = -1 });
        Assert.Empty(FederationNode.ReadPairEvidence(junk));

        var roster = new OfferRoster(new[] { (K(1), 0), (K(2), 1) }, 160, 2, true);
        var r = FederationNode.ReadOfferRoster(FederationNode.OfferRosterTo(roster))!;
        Assert.Equal(roster.Seats, r.Seats);
        Assert.Equal((160, 2, true), (r.LimitMs, r.AvoidLag, r.SeparationFallback));
        Assert.Null(FederationNode.ReadOfferRoster(new JsonObject()));   // older hosts: no roster

        var veto = FederationNode.ReadVeto(new JsonArray(
            new JsonObject { ["a"] = K(1), ["b"] = K(2), ["ms"] = 320, ["k"] = "r", ["t"] = 600 },
            new JsonObject { ["a"] = "x", ["b"] = K(2), ["ms"] = 320, ["k"] = "r", ["t"] = 600 }));
        Assert.Equal((K(1), K(2), 320.0, "r", 600.0), Assert.Single(veto));
    }
}
