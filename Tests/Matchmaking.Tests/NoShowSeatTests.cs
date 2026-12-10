using System.Net;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-10 no-show seat] A committed room whose seat never shows up is dropped early; the seats that showed up search
/// again first with the wait they had, the no-show searches again behind them.</summary>
public class NoShowSeatTests
{
    private const uint Mix = 23;
    private uint _node = 7000;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private static Client Cl(uint node, string loc)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = loc, PrefCode = 13, GlobalIpaddress = $"203.0.113.{node % 250}", GlobalPort = 50000,
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(bool team = false)
    {
        var me = ++_node;
        var loc = $"L{me}";
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me, loc), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        if (team)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node, loc), Player = new Player { BanapassportAmId = 9000 + me } });
        return e;
    }

    private static Matchmaker New(List<string> log, double seat = 8, double relay = 0) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add, NoShowSeatSeconds = seat, NoShowRelaySeconds = relay,
    };

    private static uint N(Request.EntryMatching e) => e.Myclient.NodeId;

    [Fact]
    public void FourSolos_OneNeverFetches_RoomDropped_ShownUpGoFirst_NoShowSearchesBehind()
    {
        var log = new List<string>();
        var mm = New(log);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        var ghost = es[3];
        var present = es.Take(3).ToList();
        uint roomId = 0;
        foreach (var e in present) roomId = mm.Check(N(e), 1).Room!.RoomId;   // three cabs fetch; the fourth is signing in to its card

        // nothing yet before the threshold
        mm.Check(N(present[0]), 7);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));

        // the other three cabs load and do not poll; the next call into the matchmaker (here a stranger's entry) judges the room
        var stranger = Entry();
        Assert.Equal(ErrorCode.Success, mm.Entry(stranger, 9));
        Assert.Contains(log, l => l.StartsWith($"NO-SHOW room={roomId}") && l.Contains($"seats=[{N(ghost)}]"));
        Assert.Equal(1, mm.NoShowRoomCount);

        // they search again on their own (game side) a moment later: fresh searches, in front, with their wait
        foreach (var e in present) { e.ApplyId = 2; Assert.Equal(ErrorCode.Success, mm.Entry(e, 10)); }
        Assert.Equal(3, log.Count(l => l.StartsWith("NO-SHOW priority")));
        // the no-show's cab polls again (card login finished): it searches, behind them
        var g = mm.Check(N(ghost), 10.5);
        Assert.Equal(ErrorCode.Success, g.Code);
        Assert.Null(g.Room);

        // 4th person for the three arrives: the room is theirs + the newcomer or the stranger; the first three are always in it
        var r = mm.Check(N(present[0]), 11).Room;
        Assert.NotNull(r);
        var ids = r!.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.Equal(4, ids.Count);
        foreach (var e in present) Assert.Contains(N(e), ids);
        Assert.DoesNotContain(N(ghost), ids);
        Assert.NotEqual(roomId, r.RoomId);
        Assert.Contains(N(stranger), ids);   // the only other human who was searching and polling
    }

    [Fact]
    public void NoShowIsNotMatchedAgainUntilItsCabPolls()
    {
        var log = new List<string>();
        var mm = New(log);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        foreach (var e in es.Take(3)) mm.Check(N(e), 1);
        // three more people are searching: the held no-show must not be put into their room as a ghost
        var more = Enumerable.Range(0, 3).Select(_ => Entry()).ToList();
        foreach (var e in more) Assert.Equal(ErrorCode.Success, mm.Entry(e, 9));
        Assert.Contains(log, l => l.StartsWith("NO-SHOW room="));
        var room = mm.Check(N(more[0]), 9.5).Room;
        Assert.Null(room);   // 3 humans searching + a held no-show: no room
        var back = mm.Check(N(es[3]), 10);                // its cab polls: it counts again and the four are matched
        Assert.NotNull(back.Room);
        Assert.Contains(back.Room!.Clients, c => c.Client.NodeId == N(es[3]));
        Assert.Equal(4, back.Room.Clients.Count);
    }

    [Fact]
    public void AllSeatsFetch_NothingDropped()
    {
        var log = new List<string>();
        var mm = New(log);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var e in es) Assert.NotNull(mm.Check(N(e), 2).Room);
        mm.Check(N(es[0]), 9);
        mm.Check(N(es[0]), 40);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW"));
    }

    [Fact]
    public void ASeatThatPollsAtTheJudgingMomentIsNotANoShow()
    {
        var log = new List<string>();
        var mm = New(log);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var e in es.Take(3)) mm.Check(N(e), 1);
        Assert.NotNull(mm.Check(N(es[3]), 9).Room);   // its first poll comes at 9 s: the sweep inside this call must not judge it
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW"));
    }

    [Fact]
    public void Off_ByDefaultInCodeAndWhenZero()
    {
        var log = new List<string>();
        var mm = New(log, seat: 0);
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var e in es.Take(3)) mm.Check(N(e), 1);
        mm.Check(N(es[0]), 30);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW"));
    }

    [Fact]
    public void TeamWhoseLeaderFetched_IsNotJudgedByTheFetchRule_AndNeverGetsCpuFill()
    {
        var log = new List<string>();
        var mm = New(log);
        var team = Entry(team: true);   // the partner cab never polls (only the leader does)
        var s1 = Entry(); var s2 = Entry();
        foreach (var e in new[] { team, s1, s2 }) Assert.Equal(ErrorCode.Success, mm.Entry(e, 0));
        var r = mm.Check(N(team), 1).Room;
        Assert.NotNull(r);
        mm.Check(N(s1), 1); mm.Check(N(s2), 1);
        mm.Check(N(s1), 9); mm.Check(N(s1), 30);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW"));
        Assert.All(r!.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Fact]
    public void NoShowTeam_LeaderNeverFetched_WholeTeamSearchesAgain_NeverSplit_NoCpuFill()
    {
        var log = new List<string>();
        var mm = New(log);
        var team = Entry(team: true);
        var s1 = Entry(); var s2 = Entry();
        foreach (var e in new[] { team, s1, s2 }) mm.Entry(e, 0);
        mm.Check(N(s1), 1); mm.Check(N(s2), 1);   // the solos fetched, the team's leader did not
        mm.Check(N(s1), 9);
        Assert.Contains(log, l => l.StartsWith("NO-SHOW room=") && l.Contains(N(team).ToString()));
        // the pair is still one unit, queued, waiting for 4 humans (no CPU partner, no solo merged into the team)
        var t = mm.Check(N(team), 10);
        Assert.Equal(ErrorCode.Success, t.Code);
        Assert.Null(t.Room);
        s1.ApplyId = 2; s2.ApplyId = 2;
        mm.Entry(s1, 10); mm.Entry(s2, 10);
        var again = mm.Check(N(s1), 11).Room;    // 2 solos (first in line) + the team that polled again = 4 humans, the team still together
        Assert.NotNull(again);
        Assert.Equal(4, again!.Clients.Count);
        Assert.All(again.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Single(again.Clients.Where(c => c.Client.NodeId == N(team) || team.Groups.Any(g => g.Client.NodeId == c.Client.NodeId)).Select(c => c.GroupId).Distinct());
    }

    // ---------------- relay rule ----------------

    private static RelayMember M(int slot, uint node) => new(slot, node, $"203.0.113.{node % 250}", 50000, $"192.168.1.{node % 250}", 48000, false, false);
    private static ulong SessionOf(string g) => ulong.Parse(g.Split('\n').First(l => l.StartsWith("session=")).Split('=')[1], System.Globalization.NumberStyles.HexNumber);
    private static byte[] KeyOf(string g) => Convert.FromHexString(g.Split('\n').First(l => l.StartsWith("key=")).Split('=')[1]);
    private static IPEndPoint Ep(int seat) => new(IPAddress.Parse("203.0.113." + (seat + 1)), 1000 + seat);

    private static void Hello(RelayHub h, uint room, uint node, int slot, double t)
    {
        var g = h.GrantText(room, node, t)!;
        h.Handle(RelayWire.Build(RelayWire.Hello, slot, RelayWire.CtrlSlot, SessionOf(g), 1, new byte[] { 0 }, KeyOf(g)), Ep(slot), t);
    }

    private static RelayHub Hub() => new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093));

    [Fact]
    public void RelayRule_SeatThatNeverRegistered_ButUsedTheRelayBefore_IsDropped_AHookWithoutRelayIsNot()
    {
        var log = new List<string>();
        var mm = New(log, seat: 0, relay: 20);
        var hub = Hub();
        mm.Relay = hub;
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        // an earlier room: seat es[3]'s hook registered at this relay then (es[2]'s never did)
        Assert.True(hub.EnsureHosted(900, new[] { M(0, N(es[3])), M(1, 1) }, 0));
        Hello(hub, 900, N(es[3]), 0, 0);
        Assert.True(hub.HasEverRegistered(N(es[3])));
        Assert.False(hub.HasEverRegistered(N(es[2])));

        foreach (var e in es) mm.Entry(e, 0);
        uint roomId = 0;
        foreach (var e in es) roomId = mm.Check(N(e), 1).Room!.RoomId;
        // two seats register (slots 0 and 1); seats 2 (never used the relay) and 3 (used it before) do not
        var room = mm.Check(N(es[0]), 1).Room!;
        int Slot(Request.EntryMatching e) => room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(e));
        Hello(hub, roomId, N(es[0]), Slot(es[0]), 3);
        Hello(hub, roomId, N(es[1]), Slot(es[1]), 3);
        mm.Check(N(es[0]), 19);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
        var stranger = Entry();
        mm.Entry(stranger, 21);
        Assert.Contains(log, l => l.StartsWith($"NO-SHOW room={roomId}") && l.Contains($"seats=[{N(es[3])}]"));
        var judged = Assert.Single(log, l => l.StartsWith("NO-SHOW room="));
        Assert.Contains($"seats=[{N(es[3])}] ", judged);   // only the seat whose hook used the relay before; the one that never did is not judged
    }

    [Fact]
    public void RelayRule_NeedsTwoOtherSeatsRegistered()
    {
        var log = new List<string>();
        var mm = New(log, seat: 0, relay: 20);
        var hub = Hub();
        mm.Relay = hub;
        var es = Enumerable.Range(0, 4).Select(_ => Entry()).ToList();
        Assert.True(hub.EnsureHosted(900, new[] { M(0, N(es[3])), M(1, 1) }, 0));
        Hello(hub, 900, N(es[3]), 0, 0);
        foreach (var e in es) mm.Entry(e, 0);
        uint roomId = 0;
        foreach (var e in es) roomId = mm.Check(N(e), 1).Room!.RoomId;
        var room = mm.Check(N(es[0]), 1).Room!;
        Hello(hub, roomId, N(es[0]), room.Clients.ToList().FindIndex(c => c.Client.NodeId == N(es[0])), 3);   // only one other seat registered: not enough to say who is missing
        mm.Check(N(es[0]), 21);
        Assert.DoesNotContain(log, l => l.StartsWith("NO-SHOW room="));
    }

    // ---------------- cross-server rooms ----------------

    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    [Fact]
    public async Task CrossServerRoom_PartnerSeatNeverReachesTheRelay_HostDropsRoom_HomesSearchAgain_ShownUpGoFirst()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; });
        var fr = w.Add("fr", 202, mmTweak: mm => { mm.Relay = Hub(); mm.NoShowRelaySeconds = 20; mm.NoCpuPartner = true; });
        w.Start();
        var team = w.Enter(fr, Mix, Wired(), team: true, partnerConn: Wired());
        var s1 = w.Enter(la, Mix, Wired());
        var s2 = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        var room = w.Room(fr, team.Node);                  // the leader's cab fetches on its home
        Assert.NotNull(room);
        Assert.NotNull(w.Room(la, s1.Node)); Assert.NotNull(w.Room(la, s2.Node));
        var host = w.Servers.Single(x => x.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(x => x != host);
        var hub = host.Mm.Relay!;
        var partner = team.E.Groups[0].Client.NodeId;
        int Slot(uint node) => room!.Clients.ToList().FindIndex(c => c.Client.NodeId == node);
        // the partner's hook used this relay in an earlier room
        Assert.True(hub.EnsureHosted(900, new[] { M(0, partner), M(1, 1) }, w.Now()));
        Hello(hub, 900, partner, 0, w.Now());
        // the other three seats register; the partner (still signing in to its card) does not
        foreach (var n in new[] { team.Node, s1.Node, s2.Node }) Hello(hub, room!.RoomId, n, Slot(n), w.Now());
        w.Offset += 21;
        foreach (var sv in w.Servers) sv.Mm.Check(sv == fr ? team.Node : s1.Node, w.Now());   // any call sweeps
        await w.Pump(3);
        string All(FedServer sv) { lock (sv.Log) return string.Join("\n", sv.Log); }
        Assert.Contains($"NO-SHOW room={room!.RoomId}", All(host));
        Assert.Contains($"seats=[{partner}]", All(host));
        Assert.Contains("(home): the host dropped the room", All(home));
        // the team (its unit holds the no-show seat) searches again, held until its cab polls; the solos went first and are removed
        var teamServer = fr;
        var soloServer = la;
        Assert.Contains("NO-SHOW requeue", All(teamServer));
        Assert.Contains("NO-SHOW release", All(soloServer));
        // the solos search again with the wait they had
        s1.E.ApplyId = 2; s2.E.ApplyId = 2;
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(s1.E, w.Now()));
        Assert.Equal(ErrorCode.Success, la.Mm.Entry(s2.E, w.Now()));
        Assert.Contains("NO-SHOW priority", All(la));
    }
}
