using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Matchmaking.Tests;

// Taipei / Paris, Dec 8: three Taipei cabs and one Paris cab were matched in 12 cross-server rooms hosted on Taipei; 7 failed
// (the cabs searched again every ~7 s while the room was kept as loading, then it ended ~34 s after the match) and the same
// four were matched again each time. The bench never judged the Paris cab: it is not a local cab on the host, and alone on
// its home. These tests drive the host side directly (offer, commit, re-entries) with Mix Match's 4-human rule.
public class CrossRoomFailureTests
{
    private const uint Mix = 23;
    private const uint A = 2001, B = 2002, C = 2003, D = 2004, E = 2005;
    private const uint X = 9001;          // another server's cab (node id of its home)
    private const string Home = "srv1-zzpeer000000000000";

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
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

    private sealed class Host
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        private int _ticket;

        public Host(double bench = 600, int release = 3, double cooldown = 30)
        {
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true,
                RoomEndLog = true, RematchCooldownSeconds = cooldown,
                BenchSeconds = bench, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, LogRoomFailNet = true,
                BenchRemoteCabs = true, CrossRoomReleaseReentries = release,
                FedEnabled = true, FedSelfId = "srv1-aahost00000000000000", CrossAfterSeconds = 0,
                Log = Log.Add,
            };
        }

        public uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        public void Search(uint node, double at) => Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(node, Apply(node)), at));

        /// <summary>The home re-sends its cab's ticket (tickets live ~6 s on the host).</summary>
        public void Remote(double at, uint node = X, string? serial = null)
        {
            var e = Entry(node, 1);
            if (serial != null) e.Myclient.PcbSerial = serial;
            Mm.IngestTickets(Home, new[] { new FedTicketIn($"t{++_ticket}", e, 30, new[] { PlayerConn.Default }, Array.Empty<string>()) }, at, 0);
        }

        /// <summary>Three local cabs search, the remote ticket arrives, and the host offers and commits the room.</summary>
        public Matchmaker.Room? Cross(uint[] locals, uint remote = X, string? serial = null)
        {
            T += 100;
            foreach (var n in new[] { A, B, C, D, E }) Mm.Cancel(n, T);
            foreach (var n in locals) Search(n, T);
            Remote(T, remote, serial);
            Mm.Check(locals[0], T + 0.5);
            var (offers, _) = Mm.TakeProposals();
            if (offers.Count == 0) return null;
            var p = Assert.Single(offers);
            Assert.True(Mm.HostPrepareCommit(p.OfferId, T + 0.6));
            var room = Mm.HostCommit(p.OfferId, T + 0.8);
            Assert.NotNull(room);
            Assert.Equal(4, room!.Humans);
            foreach (var n in locals) Mm.Check(n, T + 1);
            return room;
        }

        /// <summary>The load never finishes: the local cabs search again ~35 s after the match.</summary>
        public void Fail(uint[] locals)
        {
            Assert.NotNull(Cross(locals));
            T += 35;
            foreach (var n in locals) Search(n, T);
        }

        /// <summary>The local cabs play a local room through (their own bench runs end).</summary>
        public void PlayLocal()
        {
            T += 100;
            foreach (var n in new[] { A, B, C, D }) Mm.Cancel(n, T);
            foreach (var n in new[] { A, B, C, D }) Search(n, T);
            var r = Mm.Check(A, T + 0.5).Room;
            Assert.True(r != null, string.Join("\n", Log.TakeLast(20)));
            foreach (var n in new[] { A, B, C, D }) Mm.Check(n, T + 1);
            T += 200;
            foreach (var n in new[] { A, B, C, D }) Search(n, T);
        }
    }

    [Fact]
    public void Config_defaults()
    {
        var cfg = new OnlineMatchingConfigurations();
        Assert.True(cfg.BenchRemoteCabs);
        Assert.Equal(3, cfg.CrossRoomReleaseReentries);
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.False(mm.BenchRemoteCabs);
        Assert.Equal(0, mm.CrossRoomReleaseReentries);
    }

    [Fact]
    public void Remote_cab_is_benched_when_its_run_grows_while_the_local_runs_reset()
    {
        var h = new Host();
        var locals = new[] { A, B, C };
        h.Fail(locals);              // X 1, locals 1
        h.PlayLocal();               // locals back to 0
        h.Fail(locals);              // X 2, locals 1
        h.PlayLocal();
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add"));
        h.Fail(locals);              // X 3, locals 1: X is the common factor
        var add = Assert.Single(h.Log.Where(l => l.StartsWith("BENCH add remote")));
        Assert.Contains($"node={X} ", add);
        Assert.Contains("3 failed cross-server rooms in a row", add);
        Assert.Equal(1, h.Mm.RemoteBenchCount);
        Assert.Equal(0, h.Mm.BenchCount);   // no local cab is blamed

        // held out of offers from here: the three locals keep waiting for a 4th human (no CPU fill, no short room)
        Assert.Null(h.Cross(locals));
        Assert.DoesNotContain(h.Log.TakeLast(10), l => l.StartsWith("MATCH room="));

        // after the hold it is offered again
        h.T += 700;
        Assert.NotNull(h.Cross(locals));
        Assert.Contains(h.Log, l => l.StartsWith("BENCH release remote"));
    }

    [Fact]
    public void Same_four_failing_together_benches_nobody()
    {
        var h = new Host();
        var locals = new[] { A, B, C };
        for (var i = 0; i < 4; i++) h.Fail(locals);   // everyone's run grows together: no clear common factor
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add"));
    }

    [Fact]
    public void Failed_cross_room_is_not_formed_again_until_the_cooldown_has_passed()
    {
        var h = new Host(bench: 0);
        var locals = new[] { A, B, C };
        h.Fail(locals);
        // the same four, 2 s after they searched again: held by the cooldown
        h.Remote(h.T + 2);
        h.Mm.Check(A, h.T + 2);
        Assert.Empty(h.Mm.TakeProposals().New);
        Assert.Contains(h.Log, l => l.StartsWith("REMATCH-COOLDOWN defer") && l.Contains("failed-cross"));
        // 31 s later they may meet again
        h.Remote(h.T + 31);
        h.Mm.Check(A, h.T + 31);
        Assert.Single(h.Mm.TakeProposals().New);
    }

    [Fact]
    public void Room_is_let_go_once_every_local_cab_searched_again_three_times()
    {
        var h = new Host(bench: 0);
        var locals = new[] { A, B, C };
        var room = h.Cross(locals);
        Assert.NotNull(room);
        var t = h.T;
        // two rounds of searching again while loading: kept (rooms with 1-2 tries usually still played on Dec 8)
        foreach (var dt in new[] { 6.0, 13.5 })
            foreach (var n in locals) h.Search(n, t + dt);
        Assert.Equal(6, h.Log.Count(l => l.StartsWith("PAIR-SEARCH reject-reentry")));
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
        // third round: the last cab to try again releases the room and searches normally, then the others do too
        foreach (var n in locals) h.Search(n, t + 21);
        Assert.Single(h.Log.Where(l => l.Contains("release-dead-room")));
        Assert.Equal(8, h.Log.Count(l => l.StartsWith("PAIR-SEARCH reject-reentry")));
        foreach (var n in locals.Take(2)) h.Search(n, t + 27);
        Assert.Equal(3, h.Log.Count(l => l.StartsWith("ROOM-END room=" + room!.RoomId)));
    }

    [Fact]
    public void Cabs_still_attached_when_the_room_is_let_go_are_cancelled_on_their_next_poll()
    {
        var h = new Host(bench: 0);
        var locals = new[] { A, B, C };
        var room = h.Cross(locals);
        Assert.NotNull(room);
        var t = h.T;
        foreach (var dt in new[] { 6.0, 13.5 })
            foreach (var n in locals) h.Search(n, t + dt);
        h.Search(A, t + 21);
        h.Search(B, t + 21);
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
        Assert.Equal(room!.RoomId, h.Mm.Check(A, t + 21.2).Room?.RoomId);
        // the last cab's third search lets the room go: A and B only poll, and are told at once (not handed the dead room again)
        h.Search(C, t + 21.5);
        Assert.Single(h.Log.Where(l => l.Contains("release-dead-room")));
        Assert.Equal(ErrorCode.MatchCanceled, h.Mm.Check(A, t + 22).Code);
        var b = h.Mm.Check(B, t + 22);
        Assert.Equal(ErrorCode.MatchCanceled, b.Code);
        Assert.Null(b.Room);
    }

    [Fact]
    public void Release_off_keeps_the_old_hold()
    {
        var h = new Host(bench: 0, release: 0);
        var locals = new[] { A, B, C };
        Assert.NotNull(h.Cross(locals));
        var t = h.T;
        foreach (var dt in new[] { 6.0, 13.5, 21.0, 26.0 })
            foreach (var n in locals) h.Search(n, t + dt);
        Assert.Equal(12, h.Log.Count(l => l.StartsWith("PAIR-SEARCH reject-reentry")));
        Assert.DoesNotContain(h.Log, l => l.Contains("release-dead-room"));
    }

    // Taipei, Dec 8 (rooms after the 7:59 PM local restart): one Paris cab and changing groups of Taipei players. The local-only
    // judge benched two Taipei players (runs 3 vs 2) while the Paris cab, in all four failed rooms, kept being matched.
    private static void TaipeiRotation(Host h)
    {
        h.Fail(new[] { A, B, C });   // X 1; A 1, B 1, C 1
        h.Fail(new[] { D, B, A });   // X 2; D 1, B 2, A 2
        h.Fail(new[] { C, E, B });   // X 3; C 2, E 1, B 3: B is not longer than X
        h.Fail(new[] { D, E, C });   // X 4; D 2, E 2, C 3: X is the clear common factor
    }

    [Fact]
    public void Local_cab_is_not_blamed_when_the_remote_cab_failed_more_rooms_here()
    {
        var h = new Host();
        TaipeiRotation(h);
        Assert.DoesNotContain(h.Log, l => l.StartsWith("BENCH add cab="));
        Assert.Equal(0, h.Mm.BenchCount);
        Assert.Contains(h.Log, l => l.StartsWith("BENCH skip") && l.Contains($"node={B} "));
        Assert.Contains(h.Log, l => l.StartsWith("BENCH skip") && l.Contains($"node={C} "));
        var add = Assert.Single(h.Log, l => l.StartsWith("BENCH add remote"));
        Assert.Contains($"node={X} ", add);
        Assert.Equal(1, h.Mm.RemoteBenchCount);
        // the remote cab is not offered from here; the local players are not held
        Assert.Null(h.Cross(new[] { A, B, C }));
        Assert.DoesNotContain(h.Log.TakeLast(12), l => l.StartsWith("BENCH hold"));
    }

    [Fact]
    public void Remote_bench_off_keeps_the_local_only_judge()
    {
        var h = new Host();
        h.Mm.BenchRemoteCabs = false;
        TaipeiRotation(h);
        Assert.Contains(h.Log, l => l.StartsWith("BENCH add cab=") && l.Contains($"node={B} "));
        Assert.Equal(0, h.Mm.RemoteBenchCount);
    }

    [Fact]
    public void Another_player_with_the_same_cab_serial_is_not_held_with_the_benched_one()
    {
        var h = new Host();
        TaipeiRotation(h);
        Assert.Equal(1, h.Mm.RemoteBenchCount);
        // same home, same cab serial, another public address (Dec 8: one serial was used by three players)
        Assert.NotNull(h.Cross(new[] { A, B, C }, remote: 9002, serial: $"PCB{X}"));
    }

    // Taipei, Dec 8 (7:49-8:05 PM local): four Taipei players searching, three of them just out of a failed room with the Paris
    // cab. The local four were held by the rematch cooldown, and the cooldown skipped remote units, so ~10 s later the same
    // three were put with the same Paris cab again. Now neither forms during the cooldown, and then the local four do.
    [Fact]
    public void After_a_failed_cross_room_the_four_local_players_match_each_other_not_the_same_remote_cab()
    {
        var h = new Host(bench: 0);
        h.Fail(new[] { A, B, C });
        var t = h.T;
        h.Search(D, t + 1);
        h.Remote(t + 10);
        var r = h.Mm.Check(A, t + 10);
        Assert.Null(r.Room);
        Assert.Empty(h.Mm.TakeProposals().New);
        h.Remote(t + 31);
        r = h.Mm.Check(A, t + 31);
        Assert.Empty(h.Mm.TakeProposals().New);
        Assert.True(r.Room != null, string.Join("\n", h.Log.TakeLast(15)));
        Assert.Equal(4, r.Room!.Humans);
        Assert.Null(r.Room.FedOffer);
    }
}
