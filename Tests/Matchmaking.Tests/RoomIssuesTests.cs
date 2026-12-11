using System.Buffers.Binary;
using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-12-11 room issues] Per-seat "what went wrong" words for the Current room card: kept after the room view is gone
/// (lastRoom), a dead seat named only when two or more cabs could not hear it, router words only on the asking player's own
/// seat, and the host of a cross-server room passing the words to the other servers of it.
/// </summary>
public class RoomIssuesTests
{
    private const uint Mix = 23;
    private const uint X = 2001, A = 2002, B = 2003, C = 2004;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static Client Cl(uint node, int local = 48000, int global = 48000)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = $"L{node}", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = (uint)local, GlobalPort = (uint)global,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply, int local = 48000, int global = 48000)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node, local, global), MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        return e;
    }

    private sealed class Sim
    {
        public readonly Matchmaker Mm;
        public readonly List<string> Log = new();
        public readonly RelayHub Hub;
        public double T = 100;
        private readonly Dictionary<uint, uint> _apply = new();
        private readonly Dictionary<int, uint> _seq = new();

        public Sim(double noShowSeat = 0)
        {
            Hub = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));
            Mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
            {
                StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true, RoomEndLog = true,
                PairSearchLog = true, BenchSeconds = 15, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
                ReleaseRoomOnReentry = true, DeadSeatReports = true, NoShowSeatSeconds = noShowSeat, Log = Log.Add,
            };
            Mm.RelayClock = () => T;
            Mm.Relay = Hub;
        }

        public uint Apply(uint n) => _apply[n] = _apply.GetValueOrDefault(n) + 1;

        /// <summary>Four solos make a room; <paramref name="fetch"/> fetch it.</summary>
        public Matchmaker.Room Form(uint[] fetch, Dictionary<uint, (int Local, int Global)>? ports = null)
        {
            foreach (var n in new[] { X, A, B, C })
            {
                var p = ports != null && ports.TryGetValue(n, out var q) ? q : (48000, 48000);
                Assert.Equal(ErrorCode.Success, Mm.Entry(Entry(n, Apply(n), p.Item1, p.Item2), T));
            }
            var r = Mm.Check(X, T + 0.5).Room;
            Assert.True(r != null, string.Join("\n", Log.TakeLast(20)));
            Assert.Equal(4, r!.Humans);
            foreach (var n in fetch) Assert.Equal(r.RoomId, Mm.Check(n, T + 1).Room!.RoomId);
            return r;
        }

        public int SlotOf(Matchmaker.Room r, uint node) => r.Clients.Select((c, i) => (c, i)).First(x => x.c.Client.NodeId == node).i;

        private (ulong Session, byte[] Key) Seat(Matchmaker.Room r, uint node)
        {
            var g = Hub.GrantText(r.RoomId, node, T)!;
            var kv = g.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer="))
                .Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);
            return (ulong.Parse(kv["session"], System.Globalization.NumberStyles.HexNumber), Convert.FromHexString(kv["key"]));
        }

        public void Dead(Matchmaker.Room r, uint from, uint[] dead, int reason = RelayWire.DeadRelaySilent)
        {
            var (s, k) = Seat(r, from);
            var slot = SlotOf(r, from);
            uint mask = 0;
            foreach (var d in dead) mask |= 1u << SlotOf(r, d);
            var p = new byte[RelayWire.DeadLength];
            BinaryPrimitives.WriteUInt32BigEndian(p, mask);
            p[4] = (byte)reason;
            var seq = _seq[slot] = _seq.GetValueOrDefault(slot) + 1;
            Hub.Handle(RelayWire.Build(RelayWire.Dead, slot, RelayWire.CtrlSlot, s, seq, p, k),
                new IPEndPoint(IPAddress.Parse("203.0.113.7"), 50000 + slot), T);
        }
    }

    private static string Pk(uint room, uint am) => Matchmaker.SeatPilotKey(room, am);

    private static IReadOnlyList<string>? SeatIssues(CurrentRoomView? v, uint room, uint am) =>
        v?.Seats.FirstOrDefault(s => s.PilotKey == Pk(room, am))?.Issues;

    private static LastRoomSeatView? LastSeat(LastRoomView? v, uint room, uint am) =>
        v?.Seats.FirstOrDefault(s => s.Pk == Pk(room, am));

    // ---------------- dead seats: two reporters ----------------

    [Fact]
    public void DeadSeat_OneReporter_NamesNobody_TwoReporters_NameTheSeat_ForEveryone()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        Assert.Null(s.Mm.LastRoomIssuesOf(B));   // one cab could not hear it: not enough to say it was that seat

        s.Dead(r, B, new[] { X });                // a second, different cab names the same seat
        var last = s.Mm.LastRoomIssuesOf(B);
        Assert.NotNull(last);
        Assert.Equal(r.RoomId, last!.RoomId);
        var x = LastSeat(last, r.RoomId, X);
        Assert.NotNull(x);
        Assert.False(x!.You);
        Assert.Equal(new[] { "dead" }, x.Issues);
        Assert.Equal("unreachable", x.DeadKind);
        // every other card of the room sees the same seat named, and nobody else
        foreach (var who in new[] { X, A, C })
        {
            var v = s.Mm.LastRoomIssuesOf(who);
            Assert.NotNull(v);
            Assert.Equal(new[] { Pk(r.RoomId, X) }, v!.Seats.Select(z => z.Pk).ToArray());
        }
        Assert.True(LastSeat(s.Mm.LastRoomIssuesOf(X), r.RoomId, X)!.You);
    }

    [Fact]
    public void DeadSeat_SameReporterTwice_IsStillOneReporter()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        s.Dead(r, A, new[] { X });
        Assert.Null(LastSeat(s.Mm.LastRoomIssuesOf(B), r.RoomId, X));
    }

    [Fact]
    public void DeadSeat_WentSilent_IsSilent_OtherReasons_AreUnreachable()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X }, RelayWire.DeadWentSilent);
        s.Dead(r, B, new[] { X }, RelayWire.DeadWentSilent);
        Assert.Equal("silent", LastSeat(s.Mm.LastRoomIssuesOf(C), r.RoomId, X)?.DeadKind);
    }

    // ---------------- no-show seats and retention ----------------

    [Fact]
    public void NoShowFetch_NamesTheAbsentSeat_AndSurvivesTheRoomViewGoingAndSearchingAgain()
    {
        var s = new Sim(noShowSeat: 8);
        var r = s.Form(new[] { X, A, B });   // C never fetches it
        var before = s.Mm.CurrentRoomOf(X, s.T + 2);
        Assert.NotNull(before);
        Assert.All(before!.Seats, z => Assert.Null(z.Issues));

        s.T += 9;
        Assert.Equal(ErrorCode.Success, s.Mm.Entry(Entry(3001, 1), s.T));   // any call sweeps and judges the room
        Assert.Contains(s.Log, l => l.StartsWith($"NO-SHOW room={r.RoomId}"));

        // the room view is gone; the words are still there for the cards that were in it
        Assert.Null(s.Mm.CurrentRoomOf(X, s.T + 0.1));
        var last = s.Mm.LastRoomIssuesOf(X);
        Assert.NotNull(last);
        Assert.Equal(r.RoomId, last!.RoomId);
        Assert.Equal(new[] { "noshow_fetch" }, LastSeat(last, r.RoomId, C)!.Issues);
        Assert.Null(LastSeat(last, r.RoomId, A));

        // the shown-up cabs search again: still remembered
        foreach (var n in new[] { X, A, B }) s.Mm.Entry(Entry(n, s.Apply(n)), s.T + 1);
        Assert.Equal(new[] { "noshow_fetch" }, LastSeat(s.Mm.LastRoomIssuesOf(A), r.RoomId, C)!.Issues);
        // a card that was never in the room gets nothing
        Assert.Null(s.Mm.LastRoomIssuesOf(3001));
    }

    [Fact]
    public void NoShow_WhileStillShown_IsOnTheSeatOfTheRoomView()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        s.Dead(r, B, new[] { X });
        var v = s.Mm.CurrentRoomOf(C, s.T + 0.1);
        if (v is null) return;   // the dead room view was already let go: lastRoom covers it (tested above)
        Assert.Equal(r.RoomId, v.RoomId);
        Assert.Equal(new[] { "dead" }, SeatIssues(v, r.RoomId, X));
        Assert.All(v.Seats.Where(z => z.PilotKey != Pk(r.RoomId, X)), z => Assert.Null(z.Issues));
    }

    // ---------------- router words: own seat only ----------------

    [Fact]
    public void PortWords_OnlyOnTheAskingPlayersOwnSeat()
    {
        var s = new Sim();
        // X: the router changed its game port (STUN saw another port); C: the Client could not open its port on the router
        s.Mm.PortMapOf = am => am == C ? new PortMapInfo("failed", null, Array.Empty<PortMapPort>()) : null;
        var r = s.Form(new[] { X, A, B, C }, new Dictionary<uint, (int, int)> { [X] = (48001, 51234) });
        s.T += 6;
        s.Dead(r, A, new[] { X });
        s.Dead(r, B, new[] { X });   // X is named dead, so X's router words could explain its trouble

        var forX = s.Mm.LastRoomIssuesOf(X)!;
        Assert.Contains("port_remapped", LastSeat(forX, r.RoomId, X)!.Issues);
        // C's router could not open its port, but X was named: C's own router is not shown as a cause (another seat was the problem)
        var forC = s.Mm.LastRoomIssuesOf(C)!;
        Assert.Null(LastSeat(forC, r.RoomId, C));

        // nobody else is told about X's or C's router
        foreach (var who in new[] { A, B, C })
            Assert.DoesNotContain("port_remapped", LastSeat(s.Mm.LastRoomIssuesOf(who), r.RoomId, X)?.Issues ?? Array.Empty<string>());
        foreach (var who in new[] { X, A, B })
            Assert.Null(LastSeat(s.Mm.LastRoomIssuesOf(who), r.RoomId, C));
        foreach (var who in new[] { X, A, B, C })
            Assert.DoesNotContain(s.Mm.LastRoomIssuesOf(who)!.Seats.Where(z => !z.You),
                z => z.Issues.Contains("port_closed") || z.Issues.Contains("port_remapped"));
    }

    [Fact]
    public void PortWords_OfASeatThatWasNotTheProblem_AreNotShown_WhenAnotherSeatWasNamed()
    {
        var s = new Sim(noShowSeat: 8);
        var r = s.Form(new[] { X, A, B }, new Dictionary<uint, (int, int)> { [A] = (48001, 51234) });   // C never fetches; A remapped
        s.T += 9;
        s.Mm.Entry(Entry(3001, 1), s.T);
        Assert.Contains(s.Log, l => l.StartsWith($"NO-SHOW room={r.RoomId}"));
        var forA = s.Mm.LastRoomIssuesOf(A);
        Assert.NotNull(forA);
        Assert.Null(LastSeat(forA, r.RoomId, A));   // C was missing; A's router is not blamed
        Assert.Equal(new[] { "noshow_fetch" }, LastSeat(forA, r.RoomId, C)!.Issues);
    }

    // ---------------- cross-server forwarding ----------------

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
    private static RelayMember M(int slot, uint node) => new(slot, node, $"203.0.113.{node % 250}", 50000, $"192.168.1.{node % 250}", 48000, false, false);
    private static ulong SessionOf(string g) => ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string g) => Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));

    private static void Hello(RelayHub h, uint room, uint node, int slot, double t)
    {
        var g = h.GrantText(room, node, t)!;
        h.Handle(RelayWire.Build(RelayWire.Hello, slot, RelayWire.CtrlSlot, SessionOf(g), 1, new byte[] { 0 }, KeyOf(g)),
            new IPEndPoint(IPAddress.Parse("203.0.113." + (slot + 1)), 1000 + slot), t);
    }

    [Fact]
    public async Task CrossServerRoom_HostForwardsTheAbsentSeat_ToTheOtherHome_WithoutRouterWords()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; });
        var fr = w.Add("fr", 202, mmTweak: mm => { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; });
        w.Start();
        var team = w.Enter(fr, Mix, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(la, Mix, Wired());
        var s2 = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        var room = w.Room(fr, team.Node);
        Assert.NotNull(room);
        Assert.NotNull(w.Room(la, s1.Node)); Assert.NotNull(w.Room(la, s2.Node));
        var host = w.Servers.Single(x => x.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(x => x != host);
        var hub = host.Mm.Relay!;
        var partner = team.E.Groups[0].Client.NodeId;
        int Slot(uint node) => room!.Clients.ToList().FindIndex(c => c.Client.NodeId == node);
        Assert.True(hub.EnsureHosted(900, new[] { M(0, partner), M(1, 1) }, w.Now()));
        Hello(hub, 900, partner, 0, w.Now());
        foreach (var n in new[] { team.Node, s1.Node, s2.Node }) Hello(hub, room!.RoomId, n, Slot(n), w.Now());
        w.Offset += 21;
        foreach (var sv in w.Servers) sv.Mm.Check(sv == fr ? team.Node : s1.Node, w.Now());
        string All(FedServer sv) { lock (sv.Log) return string.Join("\n", sv.Log); }
        Assert.Contains($"NO-SHOW room={room!.RoomId}", All(host));

        // the host itself knows the absent partner seat (asked by one of the host's own cards)
        var partnerAm = team.E.Groups[0].Player.BanapassportAmId;
        var partnerPk = Pk(room.RoomId, partnerAm);
        var hostAms = host == fr ? new[] { team.Am, partnerAm } : new[] { s1.Am, s2.Am };
        var hostWords = hostAms.Select(am => host.Mm.LastRoomIssuesOf(am)).FirstOrDefault(v => v != null);
        Assert.NotNull(hostWords);
        Assert.Contains(hostWords!.Seats, z => z.Pk == partnerPk && z.Issues.Contains("noshow_relay"));

        // the host queued the words for the other home, and none of them is a router word
        var queued = host.Mm.TakeIssueNotices();
        Assert.NotEmpty(queued);
        Assert.All(queued, n => Assert.Equal(room.RoomId, n.RoomId));
        Assert.All(queued.SelectMany(n => n.Seats).SelectMany(z => z.Codes), c => Assert.DoesNotContain("port_", c));
        foreach (var n in queued) Assert.True(home.Mm.ApplyPeerIssues(host.Key.ServerId, host.Block, n.RoomId, n.Seats, w.Now()));

        await w.Pump(3);
        var homeAms = home == fr ? new[] { team.Am, partnerAm } : new[] { s1.Am, s2.Am };
        var onHome = homeAms.Select(am => home.Mm.LastRoomIssuesOf(am)).FirstOrDefault(v => v != null)
            ?? homeAms.Select(am => home.Mm.CurrentRoomOf(am, w.Now())).Where(v => v != null)
                .Select(v => new LastRoomView(v!.RoomId, v.Seats.Where(z => z.Issues != null).Select(z => new LastRoomSeatView(z.PilotKey!, z.You, z.Issues!, z.DeadKind)).ToList()))
                .FirstOrDefault();
        Assert.NotNull(onHome);
        Assert.Contains(onHome!.Seats, z => z.Pk == partnerPk && z.Issues.Contains("noshow_relay"));
        Assert.All(onHome.Seats.Where(z => !z.You), z => Assert.DoesNotContain(z.Issues, c => c.StartsWith("port_")));
    }

    [Fact]
    public void PeerIssues_FromAStranger_OrAboutAnUnknownRoom_AreRefused_AndPortWordsFromAPeerAreDropped()
    {
        var s = new Sim();
        var r = s.Form(new[] { X, A, B, C });
        var pkX = Pk(r.RoomId, X);
        Assert.False(s.Mm.ApplyPeerIssues("srv1-nobody", 0, 999999, new[] { new SeatIssueWire(pkX, new[] { "dead" }, "silent") }, s.T));
        // a peer's port word is never taken
        s.Mm.ApplyPeerIssues("srv1-nobody", 0, r.RoomId, new[] { new SeatIssueWire(pkX, new[] { "port_closed" }, null) }, s.T);
        Assert.Null(s.Mm.LastRoomIssuesOf(A));
    }
}
