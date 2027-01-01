using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// Wait fallback: after 30 s, connection-quality limits no longer keep a full room from forming, except the
// preferences that never loosen (Wired only with no Wi-Fi ever; same region only; never-widen bars).
// Player-created rooms ignore all of those limits immediately. The original live case was Wired only against
// unknown, which counted one compatible human and sat until the 150 s timeout.
public class QualityFallbackTests
{
    private uint _node = 4000;
    private const uint Mix = 23, Custom = 6;
    private const uint WiredPilot = 2093252720;

    private Client Cl(uint node, string? ip = null)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = "P" + node, LocId = "L" + node, PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent,
            GlobalIpaddress = ip ?? "",
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Solo(uint world, uint am, long room = 0, uint? ban = null, string? ip = null)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(++_node, ip), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world },
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = room });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        if (ban is uint b) e.BlBanapassportAmIds = new[] { b };
        return e;
    }

    private Request.EntryMatching Team(uint world, uint am, uint partner, long room = 0)
    {
        var e = Solo(world, am, room);
        e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node), Player = new Player { BanapassportAmId = partner } });
        return e;
    }

    // strict: "Wired only, no Wi-Fi ever" + never widen, which the fallback never overrides.
    private static PlayerConn WiredOnly(int bars = 2, bool strict = false) =>
        new(LinkKind.Wired, ConnPref.WiredOnly) { Bars = bars, MinBars = 0, RttMs = 40, NoWiden = strict, StrictWired = strict };

    private static PlayerConn Unknown(int bars = 3) =>
        new(LinkKind.Unknown, ConnPref.Anyone) { Bars = bars, MinBars = 0, RttMs = 50 };

    private static Matchmaker New(Dictionary<uint, PlayerConn> conns, bool fallback = true, List<string>? log = null) =>
        new(fillAfter: 1, allowPartial: true, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, ConnFilterEnabled = true,
            ConnFilterWidenSteps = new double[] { 60, 120 },
            QualityFallback = fallback, QualityFallbackSeconds = 30,
            ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default,
            Log = log == null ? null : log.Add,
        };

    private static HashSet<uint> Nodes(Matchmaker.Room r) => r.Clients.Select(c => c.Client.NodeId).ToHashSet();

    [Fact]
    public void WiredOnly_VersusUnknown_MatchesAfterTheWait_OnBothSides()
    {
        // Live shape: wired 1-2 bars, wired-only, min 0, against unknown / anyone / min 0.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [WiredPilot] = WiredOnly(1),
            [2] = Unknown(4), [3] = Unknown(2), [4] = Unknown(),
        };
        var log = new List<string>();
        var mm = New(conns, log: log);
        var a = Solo(Mix, WiredPilot, ip: "203.0.113.50");
        var others = new[] { Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        mm.Entry(a, 0);
        foreach (var e in others) mm.Entry(e, 0);

        Assert.Null(mm.Check(a.Myclient.NodeId, 2).Room);
        Assert.Contains(log, l => l.Contains("nodes=[" + a.Myclient.NodeId + "]") && l.Contains("compatible-humans=1/4"));
        Assert.Contains(log, l => l.Contains("conn-filter:") && l.Contains("wired-only") && l.Contains("unknown"));
        Assert.Null(mm.Check(a.Myclient.NodeId, 30).Room);   // not yet: the wait is strictly longer than 30 s

        var room = mm.Check(a.Myclient.NodeId, 31).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Contains(a.Myclient.NodeId, Nodes(room));
        Assert.Equal(1, mm.QualityFallbackRooms);
        var line = Assert.Single(log, l => l.StartsWith("quality-fallback:"));
        Assert.Contains(WiredPilot.ToString(), line);
        Assert.DoesNotContain("203.0.113.50", line);
        Assert.DoesNotContain("203.0.113.50", string.Join("\n", log.Where(l => l.StartsWith("quality-fallback:"))));

        // The other side's filter counts too: the long waiter is unknown, the three who just arrived are strict wired-only.
        var conns2 = new Dictionary<uint, PlayerConn>
        {
            [WiredPilot] = Unknown(1),
            [2] = WiredOnly(5), [3] = WiredOnly(4), [4] = WiredOnly(2),
        };
        var mm2 = New(conns2);
        var u = Solo(Mix, WiredPilot);
        mm2.Entry(u, 0);
        Assert.Null(mm2.Check(u.Myclient.NodeId, 29).Room);
        var late = new[] { Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in late) mm2.Entry(e, 31);
        var room2 = mm2.Check(u.Myclient.NodeId, 31).Room;
        Assert.NotNull(room2);
        Assert.Equal(4, room2!.Humans);
    }

    [Fact]
    public void WithoutTheFallback_StrictWiredOnly_StillTimesOutAgainstUnknown()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [WiredPilot] = WiredOnly(2, strict: true),
            [2] = Unknown(), [3] = Unknown(), [4] = Unknown(),
        };
        var mm = New(conns, fallback: false);
        var a = Solo(Mix, WiredPilot);
        foreach (var am in new uint[] { WiredPilot, 2, 3, 4 })
            if (am == WiredPilot) mm.Entry(a, 0); else mm.Entry(Solo(Mix, am), 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 153).Room);
        Assert.Equal(0, mm.QualityFallbackRooms);
    }

    [Fact]
    public void NotEnoughPlayers_StaySearching()
    {
        var conns = new Dictionary<uint, PlayerConn> { [WiredPilot] = WiredOnly(), [2] = Unknown(), [3] = Unknown() };
        var mm = New(conns);
        var a = Solo(Mix, WiredPilot);
        mm.Entry(a, 0); mm.Entry(Solo(Mix, 2), 0); mm.Entry(Solo(Mix, 3), 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 31).Room);
        Assert.Equal(0, mm.QualityFallbackRooms);
    }

    [Fact]
    public void GoodPlayers_AreNotHeldForAPoorConnection()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 4, RttMs = 20 },
            [2] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 4, RttMs = 20 },
            [3] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 4, RttMs = 22 },
            [4] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 4, RttMs = 18 },
            [WiredPilot] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 1, MinBars = 0, RttMs = 180 },
        };
        var mm = New(conns);
        var good = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        var poor = Solo(Mix, WiredPilot);
        foreach (var e in good) mm.Entry(e, 0);
        mm.Entry(poor, 0);
        var room = mm.Check(good[0].Myclient.NodeId, 0).Room;
        Assert.NotNull(room);
        Assert.Equal(good.Select(e => e.Myclient.NodeId).ToHashSet(), Nodes(room!));
        Assert.DoesNotContain(poor.Myclient.NodeId, Nodes(room));
        Assert.Equal(0, mm.QualityFallbackRooms);
        Assert.Null(mm.Check(poor.Myclient.NodeId, 31).Room);
    }

    [Fact]
    public void TeamWeakestLink_AndStrictestFilter_AreOverriddenAfterTheWait()
    {
        // The team counts as unknown because one member is unknown, so a wired-only opponent refuses the whole team.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [11] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 },
            [12] = Unknown(2),
            [13] = WiredOnly(5),
            [14] = WiredOnly(4),
        };
        var mm = New(conns);
        var team = Team(Mix, 11, 12);
        var s1 = Solo(Mix, 13);
        var s2 = Solo(Mix, 14);
        mm.Entry(team, 0); mm.Entry(s1, 0); mm.Entry(s2, 0);
        Assert.Null(mm.Check(team.Myclient.NodeId, 29).Room);
        var room = mm.Check(team.Myclient.NodeId, 31).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);

        // The team's strictest member is wired-only and never widens; the opponents are unknown.
        var conns2 = new Dictionary<uint, PlayerConn>
        {
            [21] = WiredOnly(5),
            [22] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 },
            [23] = Unknown(), [24] = Unknown(1),
        };
        var mm2 = New(conns2);
        var team2 = Team(Mix, 21, 22);
        mm2.Entry(team2, 0); mm2.Entry(Solo(Mix, 23), 0); mm2.Entry(Solo(Mix, 24), 0);
        Assert.Null(mm2.Check(team2.Myclient.NodeId, 29).Room);
        Assert.NotNull(mm2.Check(team2.Myclient.NodeId, 31).Room);
    }

    [Fact]
    public void MinimumBars_AndMeasuredPing_WaitForTheFallback()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 5, RttMs = 20, Region = "NA" },
            [2] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 1, MinBars = 0, RttMs = 20, Region = "JP" },
            [3] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 1, MinBars = 0, RttMs = 20, Region = "JP" },
            [4] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 2, MinBars = 0, RttMs = 20, Region = "JP" },
        };
        var mm = New(conns);
        mm.PingHardCapMs = 260;
        mm.NotePeerRtt(1, 2, 280, 0);
        var es = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in es) mm.Entry(e, 0);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 31).Room);
    }

    [Fact]
    public void SameRegionOnly_StaysOnPastTheQualityFallback_WithoutNeverWiden()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 0, RttMs = 20, Region = "NA", SameRegion = true },
            [2] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 0, RttMs = 20, Region = "JP" },
            [3] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 0, RttMs = 20, Region = "JP" },
            [4] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 0, RttMs = 20, Region = "JP" },
        };
        var mm = New(conns);
        var es = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in es) mm.Entry(e, 0);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 29).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 31).Room);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 140).Room);
        Assert.Equal(0, mm.QualityFallbackRooms);
    }

    [Fact]
    public void DifferentNetworkRealms_MatchAfterTheWait_WhenThatFillsTheRoom()
    {
        var conns = new Dictionary<uint, PlayerConn>();
        for (var i = 1; i <= 4; i++)
            conns[(uint)i] = new PlayerConn(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
        var mm = New(conns);
        var radmin = new[] { Solo(Mix, 1, ip: "26.0.0.5"), Solo(Mix, 2, ip: "26.0.0.6") };
        var internet = new[] { Solo(Mix, 3, ip: "198.51.100.5"), Solo(Mix, 4, ip: "198.51.100.6") };
        foreach (var e in radmin.Concat(internet)) mm.Entry(e, 0);
        Assert.Null(mm.Check(radmin[0].Myclient.NodeId, 29).Room);
        var room = mm.Check(radmin[0].Myclient.NodeId, 31).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
    }

    [Fact]
    public void CustomRoom_IgnoresConnectionFiltersImmediately_AndKeepsBans()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [11] = WiredOnly(1, strict: true),
            [12] = Unknown(1),
            [13] = WiredOnly(5, strict: true),
            [14] = Unknown(4),
        };
        var mm = New(conns, fallback: false);   // custom rooms do not depend on the wait fallback
        var es = new[] { Solo(Custom, 11, 42), Solo(Custom, 12, 42), Solo(Custom, 13, 42), Solo(Custom, 14, 42) };
        foreach (var e in es) mm.Entry(e, 0);
        var room = mm.Check(es[0].Myclient.NodeId, 0).Room;
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(0, mm.QualityFallbackRooms);

        // A team whose weakest member is unknown still sits with a wired-only opponent in the same room, at once.
        var connsT = new Dictionary<uint, PlayerConn>
        {
            [21] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5 },
            [22] = Unknown(),
            [23] = WiredOnly(strict: true),
            [24] = WiredOnly(4, strict: true),
        };
        var mmT = New(connsT, fallback: false);
        var team = Team(Custom, 21, 22, 7);
        mmT.Entry(team, 0); mmT.Entry(Solo(Custom, 23, 7), 0); mmT.Entry(Solo(Custom, 24, 7), 0);
        Assert.NotNull(mmT.Check(team.Myclient.NodeId, 0).Room);

        // Different rooms do not mix, and a blocked player stays out.
        var connsB = new Dictionary<uint, PlayerConn>();
        for (uint i = 31; i <= 35; i++) connsB[i] = Unknown();
        var mmB = New(connsB, fallback: false);
        var banned = Solo(Custom, 31, 9, ban: 32);
        var partner = Solo(Custom, 32, 9);
        var rest = new[] { Solo(Custom, 33, 9), Solo(Custom, 34, 9), Solo(Custom, 35, 9) };
        mmB.Entry(banned, 0); mmB.Entry(partner, 0);
        foreach (var e in rest) mmB.Entry(e, 0);
        var kept = mmB.Check(rest[0].Myclient.NodeId, 0).Room;
        Assert.NotNull(kept);
        var ids = kept!.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.Contains(rest[0].Myclient.NodeId, ids);
        Assert.False(ids.Contains(banned.Myclient.NodeId) && ids.Contains(partner.Myclient.NodeId));
    }

    [Fact]
    public void NeverLoosenedPreferences_SurviveTheWaitFallback()
    {
        // "Wired only, no Wi-Fi ever" against unknown: still apart after 30 s and past every widening step.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [WiredPilot] = WiredOnly(2, strict: true),
            [2] = Unknown(), [3] = Unknown(), [4] = Unknown(),
        };
        var log = new List<string>();
        var mm = New(conns, log: log);
        var a = Solo(Mix, WiredPilot);
        mm.Entry(a, 0);
        foreach (var am in new uint[] { 2, 3, 4 }) mm.Entry(Solo(Mix, am), 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 31).Room);
        Assert.Null(mm.Check(a.Myclient.NodeId, 140).Room);
        Assert.Equal(0, mm.QualityFallbackRooms);
        Assert.Contains(log, l => l.Contains("conn-filter (never-widen)") && l.Contains("in quality-fallback"));

        // Never widen keeps minimum bars and same region past the fallback as well.
        var conns2 = new Dictionary<uint, PlayerConn>
        {
            [1] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, MinBars = 3, NoWiden = true, RttMs = 20, Region = "NA", SameRegion = true },
            [2] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, Region = "NA" },
            [3] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, Region = "NA" },
            [4] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20, Region = "JP" },
        };
        var mm2 = New(conns2);
        var es = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in es) mm2.Entry(e, 0);
        Assert.Null(mm2.Check(es[0].Myclient.NodeId, 31).Room);
        Assert.Null(mm2.Check(es[0].Myclient.NodeId, 140).Room);
        conns2[4] = conns2[4] with { Region = "NA", Bars = 2 };
        var mm3 = New(conns2);
        es = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in es) mm3.Entry(e, 0);
        Assert.Null(mm3.Check(es[0].Myclient.NodeId, 140).Room);
        conns2[4] = conns2[4] with { Bars = 3 };
        var mm4 = New(conns2);
        es = new[] { Solo(Mix, 1), Solo(Mix, 2), Solo(Mix, 3), Solo(Mix, 4) };
        foreach (var e in es) mm4.Entry(e, 0);
        Assert.NotNull(mm4.Check(es[0].Myclient.NodeId, 0).Room);
    }

    [Fact]
    public async Task CrossServer_NoWifiEver_StaysApartFromUnknownAfterTheWait()
    {
        var w = new FedWorld();
        void On(Matchmaker m)
        {
            m.QualityFallback = true;
            m.QualityFallbackSeconds = 30;
            m.ConnFilterWidenSteps = new double[] { 60, 120 };
        }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: On);
        var fr = w.Add("fr", 202, crossAfter: 0, mmTweak: On);
        w.Start();
        var a = w.Enter(la, 20, WiredOnly(2, strict: true), waited: 0);
        var b = w.Enter(fr, 20, Unknown(), waited: 0);
        w.Offset += 31;
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        w.Offset += 100;
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        Assert.Equal(0, la.Mm.QualityFallbackRooms + fr.Mm.QualityFallbackRooms);
    }

    [Fact]
    public async Task CrossServer_WiredOnly_MatchesUnknownAfterTheWait()
    {
        var w = new FedWorld();
        void On(Matchmaker m)
        {
            m.QualityFallback = true;
            m.QualityFallbackSeconds = 30;
            m.ConnFilterWidenSteps = new double[] { 60, 120 };
        }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: On);
        var fr = w.Add("fr", 202, crossAfter: 0, mmTweak: On);
        w.Start();
        var a = w.Enter(la, 20, WiredOnly(2), waited: 0);
        var b = w.Enter(fr, 20, Unknown(), waited: 0);
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        w.Offset += 31;
        await w.Pump(6);
        var room = w.Room(la, a.Node);
        Assert.NotNull(room);
        Assert.Equal(room!.RoomId, w.Room(fr, b.Node)!.RoomId);
        Assert.True(la.Mm.QualityFallbackRooms + fr.Mm.QualityFallbackRooms >= 1);
    }

    [Fact]
    public void FailedPair_IsNotRepeatedWhileAnotherRoomExists_AndIsAllowedWhenItIsTheOnlyRoom()
    {
        var mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, DeadSeatReports = true, RoomEndLog = true,
            RematchCooldownSeconds = 0, FailedPairThreshold = 2, QualityFallback = true, QualityFallbackSeconds = 30,
            FedEnabled = true, FedSelfId = "local", CrossAfterSeconds = 0,
        };
        Request.EntryMatching E(uint n)
        {
            var e = Solo(Mix, 100000 + n);
            e.Myclient.NodeId = n;
            return e;
        }
        int Slot(Matchmaker.Room room, uint node) => room.Clients.ToList().FindIndex(c => c.Client.NodeId == node);
        var es = new[] { E(10), E(11), E(12), E(13) };
        void Wave(double at, uint apply)
        {
            foreach (var e in es) { e.ApplyId = apply; Assert.Equal(ErrorCode.Success, mm.Entry(e, at)); }
        }
        Wave(100, 1);
        var first = mm.Check(10, 101).Room;
        Assert.NotNull(first);
        // Every cabinet must fetch the room before a dead-seat report counts as a failed Mix room.
        foreach (var e in es) Assert.Equal(first!.RoomId, mm.Check(e.Myclient.NodeId, 101).Room!.RoomId);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(first!.RoomId, Slot(first, 10),
            new[] { (Slot(first, 11), 1) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 110);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(first.RoomId, Slot(first, 13),
            new[] { (Slot(first, 11), 2) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 110);
        Wave(140, 2);
        var second = mm.Check(10, 141).Room;
        Assert.NotNull(second);
        foreach (var e in es) Assert.Equal(second!.RoomId, mm.Check(e.Myclient.NodeId, 141).Room!.RoomId);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(second!.RoomId, Slot(second, 10),
            new[] { (Slot(second, 11), 1) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 150);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(second.RoomId, Slot(second, 13),
            new[] { (Slot(second, 11), 2) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 150);
        Wave(220, 3);
        Assert.Null(mm.Check(10, 221).Room);
        Assert.Null(mm.Check(10, 249).Room);
        var only = mm.Check(10, 251).Room;
        Assert.NotNull(only);
        Assert.Equal(es.Select(e => e.Myclient.NodeId).ToHashSet(), Nodes(only!));

        // Another full room is preferred over repeating the failed pair.
        var alt = E(30);
        alt.ApplyId = 1;
        mm = new Matchmaker(fillAfter: 1e6, allowPartial: false, softWait: 0, seed: 1)
        {
            StaleAfter = 1e6, NoCpuPartner = true, DeadSeatReports = true, RoomEndLog = true,
            RematchCooldownSeconds = 0, FailedPairThreshold = 2, QualityFallback = true,
            FedEnabled = true, FedSelfId = "local",
        };
        es = new[] { E(10), E(11), E(12), E(13) };
        Wave(100, 1);
        first = mm.Check(10, 101).Room!;
        foreach (var e in es) Assert.Equal(first.RoomId, mm.Check(e.Myclient.NodeId, 101).Room!.RoomId);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(first.RoomId, Slot(first, 10),
            new[] { (Slot(first, 11), 1) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 110);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(first.RoomId, Slot(first, 13),
            new[] { (Slot(first, 11), 2) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 110);
        Wave(140, 2);
        second = mm.Check(10, 141).Room!;
        foreach (var e in es) Assert.Equal(second.RoomId, mm.Check(e.Myclient.NodeId, 141).Room!.RoomId);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(second.RoomId, Slot(second, 10),
            new[] { (Slot(second, 11), 1) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 150);
        mm.ReportDeadSeats(new ServerInfinite.RelayFallback.RelayDeadReport(second.RoomId, Slot(second, 13),
            new[] { (Slot(second, 11), 2) }, ServerInfinite.RelayFallback.RelayWire.DeadWentSilent), 150);
        Wave(220, 3);
        mm.Entry(alt, 221);
        var mixed = mm.Check(12, 222).Room;
        Assert.NotNull(mixed);
        var ids = Nodes(mixed!);
        Assert.Contains(30u, ids);
        Assert.False(ids.Contains(10u) && ids.Contains(11u));
    }
}
