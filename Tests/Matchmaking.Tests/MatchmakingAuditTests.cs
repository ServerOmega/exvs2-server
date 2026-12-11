using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-11 matchmaking audit] Fixes from the LA / Paris / Taipei logs of Dec 10-11:
// 1. a home server tracked a cross-server room with the first local ticket's cab only (63 Taipei rooms, 11 Paris rooms);
// 2. a host abort after the commit judged "fetched" for the whole room, so an unfetched sibling ticket stayed on the dead room;
// 3. one cab was benched 24 times for 15 s each (76 failed rooms in ~3 hours), and its local and remote runs were kept apart;
// 4. two servers raced for the same players (5 offers in 6 s, each yielded to a lower-id host);
// 5. REMATCH-COOLDOWN placed .. after Ns held counted the normal wait after the 30 s cooldown (up to 89 s logged).
public class MatchmakingAuditTests
{
    private const uint Mix = 23;

    private static Client Cl(uint node, string? serial = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = serial ?? $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48001, GlobalPort = 48001,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node), MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        return e;
    }

    // ------------------------------------------------------------------ 1 + 2: home side, one ticket per local cab

    private const string HostId = "srv1-zzhost0000000000000";
    private const string Offer = "offer-audit-01";
    private const uint RoomId = 0x80000020u;
    private const uint HA = 3101, HB = 3102, HX1 = 9101, HX2 = 9102;

    private sealed class Home
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        public readonly Dictionary<uint, string> TicketOf = new();
        private readonly Dictionary<uint, uint> _apply = new();

        public Home()
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, BenchSeconds = 0, RoomFailSeconds = 60,
                FedEnabled = true, FedSelfId = "srv1-bbhome00000000000000", CrossAfterSeconds = 0,
                Log = Log.Add,
            };
        }

        public void Search(uint node, double at)
        {
            _apply[node] = _apply.GetValueOrDefault(node) + 1;
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(node, _apply[node]), at));
        }

        /// <summary>HA and HB search; the host reserves and commits one ticket each (one Room object per ticket). Only
        /// <paramref name="fetch"/> poll the room.</summary>
        public void Commit(params uint[] fetch)
        {
            Search(HA, T);
            Search(HB, T);
            var tickets = Mm.ExportTickets(T);
            Assert.Equal(2, tickets.Count);
            foreach (var t in tickets)
            {
                Assert.Equal(ReserveAnswer.Ack, Mm.ReserveTicket(t.TicketId, Offer, HostId, T + 0.2));
                var line = Log.Last(l => l.StartsWith("XMATCH-RESERVE"));
                TicketOf[line.Contains($"[{HA}]") ? HA : HB] = t.TicketId;
            }
            Assert.Equal(2, TicketOf.Count);
            var roster = new List<Matchmaker.RoomClient> { new(0, Cl(HA)), new(0, Cl(HB)), new(1, Cl(HX1)), new(1, Cl(HX2)) };
            foreach (var t in tickets) Assert.True(Mm.CommitTicket(t.TicketId, Offer, HostId, RoomId, roster, T + 0.4));
            foreach (var n in fetch) Assert.Equal(RoomId, Mm.Check(n, T + 1).Room?.RoomId);
        }
    }

    [Fact]
    public void Home_side_room_tracks_every_local_ticket_cab_once()
    {
        var h = new Home();
        h.Commit(HA, HB);
        // both cabs search again after the room played (past the 30 s loading dwell and RoomFailSeconds)
        h.Search(HA, h.T + 90);
        h.Search(HB, h.T + 91);
        var ends = h.Log.Where(l => l.StartsWith($"ROOM-END room={RoomId} ")).ToList();
        Assert.Equal(2, ends.Count);
        var b = Assert.Single(ends, l => l.Contains($"node={HB} "));
        Assert.DoesNotContain("fetched=never", b);   // the second ticket's fetch was counted
        Assert.Contains("order=2/2", b);
        Assert.Contains(ends, l => l.Contains($"node={HA} ") && l.Contains("order=1/2"));
        Assert.Single(h.Log, l => l.StartsWith($"ROOM-SUMMARY room={RoomId} ") && l.Contains("humans=2"));
    }

    [Fact]
    public void Host_abort_frees_the_unfetched_sibling_ticket_even_when_another_local_cab_fetched()
    {
        var h = new Home();
        h.Commit(HA);   // only HA fetched the room
        // the host aborts: HB never fetched, so it searches again at once (before: "already fetched", it sat on the dead room)
        h.Mm.AbortTicket(h.TicketOf[HB], Offer, HostId, h.T + 2);
        Assert.Contains(h.Log, l => l.StartsWith($"XMATCH-ABORT room={RoomId} (home)") && l.Contains("not fetched yet") &&
                                    l.Contains("another local seat of the room is still attached"));
        Assert.NotEqual(RoomId, h.Mm.Check(HB, h.T + 2.5).Room?.RoomId);
        // HA fetched it: kept (the old rule for a fetched seat), and the tracked room is still there for it
        h.Mm.AbortTicket(h.TicketOf[HA], Offer, HostId, h.T + 3);
        Assert.Contains(h.Log, l => l.StartsWith($"XMATCH-ABORT room={RoomId} (home)") && l.Contains("already fetched"));
        Assert.Equal(RoomId, h.Mm.Check(HA, h.T + 3.5).Room?.RoomId);
        h.Search(HA, h.T + 90);
        var end = Assert.Single(h.Log, l => l.StartsWith($"ROOM-END room={RoomId} "));
        Assert.Contains($"node={HA} ", end);
        Assert.Contains("order=1/1", end);   // HB left the tracked room with its ticket
    }

    [Fact]
    public void Host_abort_with_no_fetch_frees_both_tickets_and_forgets_the_room_with_the_last_one()
    {
        var h = new Home();
        h.Commit();   // nobody fetched
        h.Mm.AbortTicket(h.TicketOf[HA], Offer, HostId, h.T + 2);
        Assert.Contains(h.Log, l => l.Contains("not fetched yet") && l.Contains("still attached"));
        h.Mm.AbortTicket(h.TicketOf[HB], Offer, HostId, h.T + 2.1);
        var last = h.Log.Last(l => l.StartsWith($"XMATCH-ABORT room={RoomId} (home)"));
        Assert.Contains("not fetched yet", last);
        Assert.DoesNotContain("still attached", last);
        Assert.NotEqual(RoomId, h.Mm.Check(HA, h.T + 2.5).Room?.RoomId);
        Assert.NotEqual(RoomId, h.Mm.Check(HB, h.T + 2.5).Room?.RoomId);
    }

    // ------------------------------------------------------------------ 3: bench steps + one history per cab

    private const uint X = 1001, A = 1002, B = 1003, C = 1004, D = 1005, E = 1006, F = 1007;

    private sealed class Sim
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();

        public Sim(double bench = 15, double max = 60)
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, BenchSeconds = bench, BenchMaxSeconds = max, BenchStrikes = 3, BenchWindowSeconds = 1800,
                RoomFailSeconds = 60, Log = Log.Add,
            };
        }

        private uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        public void Form(uint[] nodes)
        {
            T += 100;
            foreach (var n in new[] { X, A, B, C, D, E, F }) Mm.Cancel(n, T);
            foreach (var n in nodes) Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(n, Apply(n)), T));
            var r = Mm.Check(nodes[0], T + 0.5).Room;
            Assert.True(r != null, "no room for " + string.Join(",", nodes) + "\n" + string.Join("\n", Log.TakeLast(20)));
            foreach (var n in nodes) Mm.Check(n, T + 1);
        }

        public void Fail(uint[] nodes)
        {
            Form(nodes);
            T += 35;
            Mm.Entry(Entry(nodes[0], Apply(nodes[0])), T);
            Mm.Entry(Entry(nodes[1], Apply(nodes[1])), T + 1);
        }

        public void Play(uint[] nodes)
        {
            Form(nodes);
            T += 200;
            foreach (var n in nodes) Mm.Entry(Entry(n, Apply(n)), T);
        }

        /// <summary>X is the clear common factor of three failed rooms; then the others play rooms through (their runs end).</summary>
        public void BreakThreeRooms()
        {
            Fail(new[] { X, A, B, C });
            Fail(new[] { X, A, D, E });
            Fail(new[] { X, B, D, F });
            Play(new[] { A, B, C, D });
            Play(new[] { C, D, E, F });
        }

        public List<string> Adds => Log.Where(l => l.StartsWith("BENCH add ")).ToList();
    }

    [Fact]
    public void Bench_hold_steps_are_15_30_60_and_capped()
    {
        var mm = new Matchmaker(3, true, 15, 1) { BenchSeconds = 15 };
        Assert.Equal(60, mm.BenchMaxSeconds);
        Assert.Equal(new double[] { 15, 30, 60, 60, 60 }, Enumerable.Range(1, 5).Select(mm.BenchHoldFor).ToArray());
        mm.BenchMaxSeconds = 15;   // the same hold every time
        Assert.Equal(new double[] { 15, 15, 15 }, Enumerable.Range(1, 3).Select(mm.BenchHoldFor).ToArray());
        mm.BenchSeconds = 600; mm.BenchMaxSeconds = 60;   // never below BenchSeconds
        Assert.Equal(new double[] { 600, 600, 600 }, Enumerable.Range(1, 3).Select(mm.BenchHoldFor).ToArray());
        var cfg = new OnlineMatchingConfigurations();
        Assert.Equal(15, cfg.BenchSeconds);
        Assert.Equal(60, cfg.BenchMaxSeconds);
    }

    [Fact]
    public void A_cab_benched_again_and_again_is_held_longer_each_time_until_it_plays_a_room()
    {
        var s = new Sim();
        for (var i = 0; i < 4; i++) s.BreakThreeRooms();
        var adds = s.Adds;
        Assert.Equal(4, adds.Count);
        Assert.All(adds, l => Assert.Contains($"node={X} ", l));
        Assert.Contains("held out of matching for 15s", adds[0]);
        Assert.DoesNotContain("in a row)", adds[0]);
        Assert.Contains("held out of matching for 30s (bench 2 in a row)", adds[1]);
        Assert.Contains("held out of matching for 60s (bench 3 in a row)", adds[2]);
        Assert.Contains("held out of matching for 60s (bench 4 in a row)", adds[3]);
        var rel = s.Log.Where(l => l.StartsWith("BENCH release ")).ToList();
        Assert.Contains(rel, l => l.Contains("reason=expired after 30s"));

        // X plays a room through: its steps start over
        s.Play(new[] { X, A, B, C });
        s.Play(new[] { A, D, E, F });   // the others' runs end too
        s.BreakThreeRooms();
        Assert.Contains("held out of matching for 15s", s.Adds.Last());
        Assert.DoesNotContain("in a row)", s.Adds.Last());
    }

    [Fact]
    public void Bench_steps_are_forgotten_after_the_window()
    {
        var s = new Sim();
        s.BreakThreeRooms();
        s.BreakThreeRooms();
        Assert.Contains("for 30s", s.Adds.Last());
        s.T += 2000;   // longer than BenchWindowSeconds without a failed room
        s.BreakThreeRooms();
        Assert.Contains("held out of matching for 15s", s.Adds.Last());
    }

    // host side: three local cabs and another server's cab (same harness shape as CrossRoomFailureTests)
    private const uint LA = 2101, LB = 2102, LC = 2103, LD = 2104;
    private const uint RX = 9201;
    private const string Peer = "srv1-zzpeer000000000000";

    private sealed class Host
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        private int _ticket;

        public Host(double raceMin = 0, double raceMax = 0)
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, BenchSeconds = 15, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
                BenchRemoteCabs = true, CrossRoomReleaseReentries = 3,
                FedEnabled = true, FedSelfId = "srv1-aahost00000000000000", CrossAfterSeconds = 0,
                OfferRaceBackoffMinSeconds = raceMin, OfferRaceBackoffMaxSeconds = raceMax, OfferRaceRandom = () => 0.5,
                Log = Log.Add,
            };
        }

        public void Search(uint node, double at)
        {
            _apply[node] = _apply.GetValueOrDefault(node) + 1;
            Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(node, _apply[node]), at));
        }

        public void Remote(double at, string? ticket = null) =>
            Mm.IngestTickets(Peer, new[] { new FedTicketIn(ticket ?? $"t{++_ticket}", Entry(RX, 1), 30, new[] { PlayerConn.Default }, Array.Empty<string>()) }, at, 0);

        public void Fail()
        {
            T += 100;
            var locals = new[] { LA, LB, LC };
            foreach (var n in new[] { LA, LB, LC, LD, RX }) Mm.Cancel(n, T);
            foreach (var n in locals) Search(n, T);
            Remote(T);
            Mm.Check(locals[0], T + 0.5);
            var (offers, _) = Mm.TakeProposals();
            var p = Assert.Single(offers);
            Assert.True(Mm.HostPrepareCommit(p.OfferId, T + 0.6));
            Assert.NotNull(Mm.HostCommit(p.OfferId, T + 0.8));
            foreach (var n in locals) Mm.Check(n, T + 1);
            T += 35;
            foreach (var n in locals) Search(n, T);
        }

        public void PlayLocal()
        {
            T += 100;
            var four = new[] { LA, LB, LC, LD };
            foreach (var n in four) Mm.Cancel(n, T);
            foreach (var n in four) Search(n, T);
            Assert.NotNull(Mm.Check(LA, T + 0.5).Room);
            foreach (var n in four) Mm.Check(n, T + 1);
            T += 200;
            foreach (var n in four) Search(n, T);
        }
    }

    [Fact]
    public void A_cab_benched_as_another_servers_cab_is_held_when_it_searches_here_too()
    {
        var h = new Host();
        h.Fail(); h.PlayLocal();
        h.Fail(); h.PlayLocal();
        h.Fail();
        Assert.Single(h.Log, l => l.StartsWith("BENCH add remote ") && l.Contains($"node={RX} ") && l.Contains("for 15s"));
        var t = h.T;
        foreach (var n in new[] { LA, LB, LC, LD }) h.Mm.Cancel(n, t + 1);
        // the same cab (same pcb serial and public address) now searches on this server: the same history holds it
        foreach (var n in new[] { RX, LA, LB, LC }) h.Search(n, t + 2);
        Assert.Contains(h.Log, l => l.StartsWith("BENCH hold ") && l.Contains($"node={RX} "));
        Assert.Null(h.Mm.Check(RX, t + 5).Room);
        Assert.Null(h.Mm.Check(LA, t + 5).Room);
        // released after its 15 s, and the release line says it was benched as another server's cab
        Assert.NotNull(h.Mm.Check(RX, t + 16).Room ?? h.Mm.Check(LA, t + 16.5).Room);
        Assert.Contains(h.Log, l => l.StartsWith("BENCH release remote ") && l.Contains("expired after 15s"));
    }

    // ------------------------------------------------------------------ 4: offer race backoff

    private static string StartOffer(Host h, string ticket, out string localTicket)
    {
        h.Search(LA, h.T); h.Search(LB, h.T); h.Search(LC, h.T);
        localTicket = h.Mm.ExportTickets(h.T).First().TicketId;
        h.Remote(h.T, ticket);
        h.Mm.Check(LA, h.T + 0.2);
        var (offers, _) = h.Mm.TakeProposals();
        return Assert.Single(offers).OfferId;
    }

    [Fact]
    public void After_yielding_to_a_lower_id_host_the_same_remote_ticket_waits_before_it_is_offered_again()
    {
        var h = new Host(raceMin: 1, raceMax: 3);   // random 0.5: 2 s
        var offer = StartOffer(h, "t-race", out var local);
        // a lower-id host wants one of our cabs at the same moment: we yield
        Assert.Equal(ReserveAnswer.Ack, h.Mm.ReserveTicket(local, "offer-low-01", "srv1-00low000000000000000", h.T + 0.3));
        Assert.Contains(h.Log, l => l.StartsWith($"XMATCH-ABORT offer={offer[..8]}") && l.Contains("yielded to lower-id host"));
        Assert.Contains(h.Log, l => l.StartsWith("XMATCH-BACKOFF ") && l.Contains("wait=2"));
        Assert.Equal(1, h.Mm.OfferRaceBackoffs);
        // the lower-id host gives up too: our cab is free, but the remote ticket is not offered from here for 2 s
        h.Mm.AbortTicket(local, "offer-low-01", "srv1-00low000000000000000", h.T + 0.5);
        h.Mm.TakeProposals();
        h.Remote(h.T + 1, "t-race");
        h.Mm.Check(LA, h.T + 1.5);
        Assert.Empty(h.Mm.TakeProposals().New);
        h.Remote(h.T + 2.4, "t-race");
        h.Mm.Check(LA, h.T + 2.5);
        Assert.Single(h.Mm.TakeProposals().New);
    }

    [Fact]
    public void A_reserved_answer_backs_off_and_other_aborts_do_not()
    {
        var h = new Host(raceMin: 1, raceMax: 3);
        var offer = StartOffer(h, "t-res", out _);
        h.Mm.HostAbort(offer, h.T + 0.5, "offer refused: zzpeer reserved");
        Assert.Single(h.Log, l => l.StartsWith("XMATCH-BACKOFF "));
        h.Remote(h.T + 1, "t-res");
        h.Mm.Check(LA, h.T + 1);
        Assert.Empty(h.Mm.TakeProposals().New);

        var h2 = new Host(raceMin: 1, raceMax: 3);
        var o2 = StartOffer(h2, "t-gone", out _);
        h2.Mm.HostAbort(o2, h2.T + 0.5, "offer refused: zzpeer gone");
        Assert.DoesNotContain(h2.Log, l => l.StartsWith("XMATCH-BACKOFF "));

        var off = new Host();   // off by default here
        var o3 = StartOffer(off, "t-off", out _);
        off.Mm.HostAbort(o3, off.T + 0.5, "offer refused: zzpeer reserved");
        Assert.DoesNotContain(off.Log, l => l.StartsWith("XMATCH-BACKOFF "));
        var cfg = new FederationConfigurations();
        Assert.Equal(1, cfg.OfferRaceBackoffMinSeconds);
        Assert.Equal(3, cfg.OfferRaceBackoffMaxSeconds);
    }

    // ------------------------------------------------------------------ 5: REMATCH-COOLDOWN held time

    [Fact]
    public void Cooldown_placed_line_counts_only_the_time_the_cooldown_held()
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
            RematchCooldownSeconds = 30, RoomEndLog = true, Log = log.Add,
        };
        var nodes = new uint[] { 1406, 1400, 1402, 1404 };
        foreach (var n in nodes) Assert.Equal(ErrorCode.Success, mm.Entry(Entry(n, 1), 0));
        Assert.NotNull(mm.Check(nodes[0], 0.5).Room);
        foreach (var n in nodes) mm.Check(n, 1);
        foreach (var n in nodes) mm.Entry(Entry(n, 2), 188);   // held until 218
        Assert.Contains(log, l => l.StartsWith("REMATCH-COOLDOWN defer "));
        // nobody polls until 250: the room forms then, 30 s of it was the cooldown
        var r = mm.Check(1406, 250).Room;
        Assert.NotNull(r);
        var placed = Assert.Single(log, l => l.StartsWith($"REMATCH-COOLDOWN placed room={r!.RoomId} "));
        Assert.Contains("after 30s held", placed);
        Assert.Contains("(+32s normal wait after the cooldown)", placed);
    }
}
