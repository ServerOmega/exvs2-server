using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

public sealed class HumanFirstTests
{
    private static Request.EntryMatching Entry(uint node, uint world = 23, uint partner = 0, long rank = 0)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = FedWorld.Cl(node), Myplayer = new Player { BanapassportAmId = node + 100000 },
            World = new World { MuchaGameId = "synthetic", Version = 1, WorldId = world }, MatchingTimeout = 150,
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = world == 5 ? 100010 : rank });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = node == 10 ? 1 : 50 });
        if (partner != 0)
            e.Groups.Add(new Request.EntryMatching.Group { Client = FedWorld.Cl(partner), Player = new Player { BanapassportAmId = partner + 100000 } });
        return e;
    }

    private static Matchmaker New(bool enabled = true) => new(fillAfter: 500, allowPartial: true, softWait: 120, seed: 1)
    {
        MinimizeHumanWait = enabled, StaleAfter = 1000, NoCpuPartner = true, RoomEndLog = true,
        RematchCooldownSeconds = 600, PairPracticeSearch = true, PairPracticeDwellSeconds = 600,
        ClassMergeWhenThin = true, ClassMergeMaxDistance = 3, ClassMergeAfterSeconds = 300,
        ClassMergeWidenSeconds = 300,
    };

    // Strict filters that still widen on the normal schedule: the human-first pass may skip them.
    // "No Wi-Fi ever", "Same region only", and never-widen are not in here.
    private static PlayerConn Strict(uint _) => new(LinkKind.Wifi, ConnPref.WiredOnly)
    {
        MinBars = 5, Bars = 1, RttMs = 180,
    };

    private static void StrictQuality(Matchmaker mm)
    {
        mm.ConnFilterEnabled = true;
        mm.ConnectionOf = Strict;
        mm.ConnFilterWidenSteps = new double[] { 60, 120 };
        mm.PingAwarePairing = true;
        mm.PingAwareStartMs = 20;
        mm.PingAwareMaxWaitSeconds = 120;
    }

    [Theory]
    [InlineData(20u, 2)]
    [InlineData(23u, 4)]
    [InlineData(25u, 4)]
    [InlineData(13u, 4)]
    public void FullHumanRoomStartsImmediatelyAcrossQualityWideningAndSoftBands(uint world, int count)
    {
        var mm = New();
        StrictQuality(mm);
        var es = Enumerable.Range(0, count).Select(i => Entry((uint)(10 + i * 10), world)).ToArray();
        foreach (var e in es) Assert.Equal(ErrorCode.Success, mm.Entry(e, 100));
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(10, 100).Room);
        Assert.Equal(count, room.Humans);
        Assert.Equal(count, room.Clients.Count);
        Assert.All(room.Clients, rc => Assert.True(Matchmaker.Unit.IsHuman(rc.Client)));
    }

    [Theory]
    [InlineData(20u, 2)]
    [InlineData(23u, 4)]
    [InlineData(25u, 4)]
    public void CompletedRoomPlayersRematchImmediatelyWithoutServingAnOrdinaryCooldown(uint world, int count)
    {
        var mm = New();
        var es = Enumerable.Range(0, count).Select(i => Entry((uint)(10 + i * 10), world)).ToArray();
        foreach (var e in es) mm.Entry(e, 100);
        var first = mm.Check(10, 101).Room!;
        foreach (var e in es) mm.Check(e.Myclient.NodeId, 101);
        var pk = Matchmaker.SeatPilotKey(first.RoomId, es[0].Myplayer.BanapassportAmId);
        Assert.True(mm.NoteRoomReport(first.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 299));
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 300); }
        var next = Assert.IsType<Matchmaker.Room>(mm.Check(10, 300).Room);
        Assert.NotEqual(first.RoomId, next.RoomId);
        Assert.Equal(count, next.Humans);
        Assert.All(next.Clients, rc => Assert.True(Matchmaker.Unit.IsHuman(rc.Client)));
    }

    [Fact]
    public void ClassMergeUsesConfiguredMaximumImmediatelyButDoesNotCrossModeOrMergeDisable()
    {
        var mm = New();
        foreach (var (n, rank) in new[] { (10u, 2L), (20u, 2L), (30u, 3L), (40u, 3L) })
            mm.Entry(Entry(n, 13, rank: rank), 100);
        Assert.Equal(4, mm.Check(10, 100).Room!.Humans);
        var off = New();
        off.ClassMergeWhenThin = false;
        foreach (var (n, rank) in new[] { (10u, 2L), (20u, 2L), (30u, 3L), (40u, 3L) })
            off.Entry(Entry(n, 13, rank: rank), 100);
        Assert.Null(off.Check(10, 100).Room);
    }

    [Fact]
    public void IntactTeamsLeavePartnerPracticeDwellAsSoonAsFourHumansAreReady()
    {
        var mm = New();
        mm.Entry(Entry(10, 5), 100);
        mm.Entry(Entry(20, 5), 100);
        Assert.NotNull(mm.Check(10, 101).Room);
        Assert.NotNull(mm.Check(20, 101).Room);
        mm.Entry(Entry(10, 14, 20, rank: 2), 103);
        mm.Entry(Entry(30, 14, 40, rank: 2), 103);
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(10, 103).Room);
        Assert.Equal(4, room.Humans);
        Assert.Equal(2, room.Clients.Count(rc => rc.GroupId == room.Clients.First(c => c.Client.NodeId == 10).GroupId));
        Assert.Equal(room.Clients.First(c => c.Client.NodeId == 10).GroupId, room.Clients.First(c => c.Client.NodeId == 20).GroupId);
    }

    [Fact]
    public void FeatureOffRetainsNormalFilterAndCooldownBehavior()
    {
        var mm = New(false);
        StrictQuality(mm);
        mm.Entry(Entry(10, 20), 100); mm.Entry(Entry(20, 20), 100);
        Assert.Null(mm.Check(10, 100).Room);
        Assert.True(new OnlineMatchingConfigurations().MinimizeHumanWait);
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("netcode")]
    [InlineData("hook")]
    [InlineData("game-version")]
    [InlineData("mode")]
    [InlineData("measured-ping")]
    public void ScarcityNeverBypassesHardCompatibility(string block)
    {
        var mm = New();
        var a = Entry(10, 20); var b = Entry(20, 20);
        if (block == "blocked") a.BlBanapassportAmIds = new[] { b.Myplayer.BanapassportAmId };
        if (block == "netcode") mm.NetcodeStatusOf = _ => new NetcodeStatus { ExeOk = false };
        if (block == "hook")
        {
            mm.HookLockEnabled = true;
            mm.HookKeyOf = am => new string(am == a.Myplayer.BanapassportAmId ? 'a' : 'b', 64);
        }
        if (block == "game-version") b.World.Version++;
        if (block == "mode") b.World.WorldId = 23;
        if (block == "measured-ping") mm.NotePeerRtt(a.Myplayer.BanapassportAmId, b.Myplayer.BanapassportAmId, 300, 100);
        mm.Entry(a, 100); mm.Entry(b, 100);
        Assert.Null(mm.Check(10, 101).Room);
    }

    [Fact]
    public void ExpiredLocalPlayerDoesNotCompleteARoomAsAGhost()
    {
        var mm = New(); mm.StaleAfter = 5;
        foreach (var n in new uint[] { 10, 20, 30 }) mm.Entry(Entry(n), 100);
        mm.Entry(Entry(40), 106);
        Assert.Null(mm.Check(40, 106).Room);
    }

    [Fact]
    public void ExpiredSearchTimeoutIsNotAJoinableAlternativeEvenWhenTheCabinetKeptPolling()
    {
        var mm = New();
        var a = Entry(10, 20); a.MatchingTimeout = 2;
        mm.Entry(a, 100);
        mm.Entry(Entry(20, 20), 103);
        Assert.Null(mm.Check(20, 103).Room);
    }

    private static uint ReenterFailedPair(Matchmaker mm)
    {
        mm.DeadSeatReports = true; mm.FailedPairThreshold = 1; mm.FailedPairFallbackSeconds = 90;
        mm.FedEnabled = true; mm.FedSelfId = "local";
        var es = new uint[] { 10, 20, 30, 40 }.Select(n => Entry(n)).ToArray();
        foreach (var e in es.Take(3)) Assert.Equal(ErrorCode.Success, mm.Entry(e, 100));
        Assert.Equal(ErrorCode.Success, mm.Entry(es[3], 150));
        var first = Assert.IsType<Matchmaker.Room>(mm.Check(10, 151).Room);
        foreach (var e in es) mm.Check(e.Myclient.NodeId, 151);
        int Slot(uint n) => first.Clients.ToList().FindIndex(c => c.Client.NodeId == n);
        mm.ReportDeadSeats(new RelayDeadReport(first.RoomId, Slot(10), new[] { (Slot(20), 1) }, RelayWire.DeadWentSilent), 160);
        mm.ReportDeadSeats(new RelayDeadReport(first.RoomId, Slot(40), new[] { (Slot(20), 2) }, RelayWire.DeadWentSilent), 160);
        foreach (var e in es) { e.ApplyId++; Assert.Equal(ErrorCode.Success, mm.Entry(e, 161)); }
        return first.RoomId;
    }

    [Theory]
    [InlineData(true, 191, 191.001)]
    [InlineData(false, 250.999, 251)]
    public void KnownProblemPairWaitsForFreshSearchFallbackEvenWithRetryCredit(bool qualityFallback, double before, double ready)
    {
        var mm = New(); mm.QualityFallback = qualityFallback;
        var previous = ReenterFailedPair(mm);
        Assert.Null(mm.Check(10, 161).Room);
        Assert.Contains(mm.ExportTickets(161), t => t.Waited > mm.QualityFallbackSeconds &&
            t.SearchAge == 0 && t.FailedPairs.Length > 0);
        Assert.Null(mm.Check(10, before).Room);
        var next = Assert.IsType<Matchmaker.Room>(mm.Check(10, ready).Room);
        Assert.NotEqual(previous, next.RoomId);
        Assert.Equal(4, next.Humans);
    }

    [Fact]
    public void KnownProblemPairDoesNotDelayAHealthyAlternative()
    {
        var mm = New(); mm.QualityFallback = false;
        var previous = ReenterFailedPair(mm);
        Assert.Null(mm.Check(10, 161).Room);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(50), 162));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(60), 162));
        var next = Assert.IsType<Matchmaker.Room>(mm.Check(10, 162).Room);
        Assert.NotEqual(previous, next.RoomId);
        Assert.Equal(4, next.Humans);
        Assert.DoesNotContain(next.Clients, c => c.Client.NodeId == 20);
    }

    private static PlayerConn WifiAnyone() => new(LinkKind.Wifi, ConnPref.Anyone) { Bars = 3, RttMs = 60 };
    private static PlayerConn WiredAnyone(string? region = null) => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 4, RttMs = 30, Region = region };
    private static PlayerConn NoWifiEver() => new(LinkKind.Wired, ConnPref.WiredOnly) { StrictWired = true, Bars = 2, RttMs = 40 };

    private static Matchmaker WithConns(Dictionary<uint, PlayerConn> conns, List<string>? log = null)
    {
        var mm = New();
        mm.ConnFilterEnabled = true;
        mm.ConnFilterWidenSteps = new double[] { 60, 120 };
        mm.ConnectionOf = am => conns.TryGetValue(am, out var c) ? c : PlayerConn.Default;
        if (log != null) mm.Log = log.Add;
        return mm;
    }

    private static HashSet<uint> NodesOf(Matchmaker.Room r) => r.Clients.Select(c => c.Client.NodeId).ToHashSet();

    [Fact]
    public void NoWifiEver_IsNotRoomedWithWifi_InTheHumanFirstPass_OrAfterTheWaitFallback()
    {
        // Virginia 2026-12-19 03:40:12 UTC: conn-filter kept node A (wifi 3b, anyone) and node B (wired 2b, wired-only,
        // no Wi-Fi ever) apart, then the human-first relaxed pass put both in the same 4-human room in the same ms.
        var conns = new Dictionary<uint, PlayerConn>
        {
            [100010] = WifiAnyone(), [100020] = NoWifiEver(), [100030] = WiredAnyone(), [100040] = WiredAnyone(),
        };
        var log = new List<string>();
        var mm = WithConns(conns, log);
        foreach (var n in new uint[] { 10, 20, 30, 40 }) Assert.Equal(ErrorCode.Success, mm.Entry(Entry(n), 100));
        Assert.Null(mm.Check(10, 100).Room);
        Assert.Contains(log, l => l.Contains("conn-filter (never-widen)") && l.Contains("in human-first"));
        Assert.DoesNotContain(log, l => l.StartsWith("human-first:"));

        // After the 30 s wait fallback, and past every widening step, they still never share a room.
        foreach (var t in new double[] { 131, 200, 249 })
        {
            Assert.Null(mm.Check(10, t).Room);
            Assert.Null(mm.Check(20, t).Room);
        }

        // A fourth compatible player completes a room, but never one with both A and B.
        conns[100050] = WiredAnyone();
        mm.Entry(Entry(50), 249);
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(50, 249).Room);
        Assert.Equal(4, room.Humans);
        Assert.False(NodesOf(room).Contains(10u) && NodesOf(room).Contains(20u));
    }

    [Fact]
    public void NeverWiden_KeepsMinimumBarsAndSameRegion_InTheHumanFirstPass_AndAfterTheWait()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [100010] = new(LinkKind.Wired, ConnPref.Anyone) { NoWiden = true, SameRegion = true, Region = "NA", MinBars = 4, Bars = 5, RttMs = 20 },
            [100020] = WiredAnyone("NA"), [100030] = WiredAnyone("NA"),
            [100040] = WiredAnyone("JP"),                                                        // other region
        };
        var mm = WithConns(conns);
        foreach (var n in new uint[] { 10, 20, 30, 40 }) mm.Entry(Entry(n), 100);
        Assert.Null(mm.Check(10, 100).Room);
        Assert.Null(mm.Check(10, 140).Room);

        conns[100040] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 2, RttMs = 20, Region = "NA" };   // same region, too few bars
        var mm2 = WithConns(conns);
        foreach (var n in new uint[] { 10, 20, 30, 40 }) mm2.Entry(Entry(n), 100);
        Assert.Null(mm2.Check(10, 100).Room);
        Assert.Null(mm2.Check(10, 140).Room);

        // Without never-widen, minimum bars may relax, but "Same region only" still keeps the other region out.
        conns[100010] = conns[100010] with { NoWiden = false };
        conns[100040] = WiredAnyone("JP");
        var mm3 = WithConns(conns);
        foreach (var n in new uint[] { 10, 20, 30, 40 }) mm3.Entry(Entry(n), 100);
        Assert.Null(mm3.Check(10, 100).Room);
        Assert.Null(mm3.Check(10, 140).Room);

        // Same region, bars too low, never-widen off: the human-first pass may start the full human room.
        conns[100040] = new(LinkKind.Wired, ConnPref.Anyone) { Bars = 2, RttMs = 20, Region = "NA" };
        var mm4 = WithConns(conns);
        foreach (var n in new uint[] { 10, 20, 30, 40 }) mm4.Entry(Entry(n), 100);
        Assert.NotNull(mm4.Check(10, 100).Room);
    }

    [Fact]
    public void SameRegionOnly_WithoutNeverWiden_StaysInForceInTheHumanFirstPass()
    {
        var conns = new Dictionary<uint, PlayerConn>
        {
            [100010] = new(LinkKind.Wired, ConnPref.Anyone) { SameRegion = true, Region = "NA", Bars = 5, RttMs = 20 },
            [100020] = WiredAnyone("EU"),
        };
        var mm = WithConns(conns);
        mm.Entry(Entry(10, 20), 100);
        mm.Entry(Entry(20, 20), 100);
        Assert.Null(mm.Check(10, 100).Room);
        Assert.Null(mm.Check(10, 140).Room);
    }

    [Fact]
    public void NoWifiEver_StillYieldsToTagPartners()
    {
        var conns = new Dictionary<uint, PlayerConn> { [100010] = WifiAnyone(), [100020] = NoWifiEver() };
        var mm = WithConns(conns);
        mm.Entry(Entry(10, 5), 100);
        mm.Entry(Entry(20, 5), 100);
        Assert.NotNull(mm.Check(10, 101).Room);   // online tag partners chose each other
    }

    [Fact]
    public async Task NoWifiEver_IsNotProposedWithWifi_AcrossServers_InTheHumanFirstPass_OrAfterTheWait()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            mm.MinimizeHumanWait = true; mm.QualityFallback = true; mm.QualityFallbackSeconds = 30;
            mm.ConnFilterEnabled = true; mm.ConnFilterWidenSteps = new double[] { 60, 120 };
        }
        var paris = w.Add("paris", 101, crossAfter: 600, mmTweak: Tweak);
        var va = w.Add("va", 202, crossAfter: 600, mmTweak: Tweak);
        w.Start();
        var a = w.Enter(paris, 20, WifiAnyone(), waited: 0);
        var b = w.Enter(va, 20, NoWifiEver(), waited: 0);
        await w.Pump(4);
        Assert.Null(w.Room(va, b.Node));
        Assert.Null(w.Room(paris, a.Node));
        w.Offset += 31;
        await w.Pump(6);
        Assert.Null(w.Room(va, b.Node));
        Assert.Null(w.Room(paris, a.Node));
        Assert.True(paris.Mm.ConnFilterBlocks + va.Mm.ConnFilterBlocks > 0);
    }

    [Fact]
    public async Task ParisAndVirginiaCanProposeFreshFesPlayersWithoutLocalFirstOrWidenWait()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm) { mm.MinimizeHumanWait = true; StrictQuality(mm); }
        var paris = w.Add("paris", 101, crossAfter: 600, mmTweak: Tweak);
        var va = w.Add("va", 202, crossAfter: 600, mmTweak: Tweak);
        w.Start();
        var a = w.Enter(paris, 20, Strict(100010), waited: 0);
        var b = w.Enter(va, 20, Strict(100020), waited: 0);
        await w.Pump(4);
        var room = Assert.IsType<Matchmaker.Room>(w.Room(va, b.Node));
        Assert.Equal(room.RoomId, w.Room(paris, a.Node)!.RoomId);
        Assert.Equal(2, room.Humans);
    }

    [Fact]
    public async Task RemoteHumansAreUsedBeforeOverdueLocalDuoGetsCpuOpponents()
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            mm.MinimizeHumanWait = true; mm.NoCpuPartner = true; mm.ContinuePairSeconds = 1;
            mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu;
            mm.ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo;
        }
        var a = w.Add("a", 101, crossAfter: 600, mmTweak: Tweak);
        var b = w.Add("b", 202, crossAfter: 600, mmTweak: Tweak);
        w.Start();
        // Keep the new local team temporarily behind a hard gate while the remote tickets arrive.
        var held = true;
        a.Mm.NetcodeStatusOf = _ => held ? new NetcodeStatus { ExeOk = false } : null;
        var x = w.Enter(b, 23, team: true, waited: 0);
        await w.Pump(2);
        held = false;
        var y = w.Enter(a, 23, team: true, waited: 0);
        await w.Pump(4);
        var room = Assert.IsType<Matchmaker.Room>(w.Room(a, y.Node));
        Assert.Equal(4, room.Humans);
        Assert.All(room.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(room.RoomId, w.Room(b, x.Node)!.RoomId);
    }

    [Fact]
    public void LiveFullRoomAtAnotherElectedHostPreventsOverdueLocalCpuFallback()
    {
        var mm = New();
        mm.PairPracticeSearch = false;
        mm.NoCpuPartner = true; mm.ContinuePairSeconds = 1;
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu;
        mm.ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo;
        mm.FedEnabled = true; mm.FedSelfId = "local"; mm.FedRoomBlock = 101;
        mm.FedMayHostWith = _ => false; mm.FedReach = _ => true;
        var local = Entry(10, partner: 20);
        mm.Entry(local, 100);
        mm.IngestTickets("elected-host", new[] { new FedTicketIn("real-live-ticket", Entry(30, partner: 40),
            0, new[] { PlayerConn.Default, PlayerConn.Default }, Array.Empty<string>()) }, 100.5, 0);
        Assert.Null(mm.Check(10, 102).Room); // Not sent to CPU or dropped while the real human offer is possible.
        Assert.Equal(1, mm.QueueLength);
        var ticket = Assert.Single(mm.ExportTickets(102));
        Assert.Equal(ReserveAnswer.Ack, mm.ReserveTicket(ticket.TicketId, "offer-synthetic", "elected-host", 102));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("unreachable")]
    [InlineData("wrong-game")]
    public void NonjoinableTicketCannotKeepAnOverdueTeamWaitingForAHypotheticalHumanRoom(string reason)
    {
        var mm = New();
        mm.PairPracticeSearch = false; mm.ContinuePairSeconds = 1;
        mm.ContinuePairMode = Matchmaker.ContinuePairPolicy.VsCpu;
        mm.ContinuePairScope = Matchmaker.ContinuePairScopeKind.AnyDuo;
        mm.FedEnabled = true; mm.FedSelfId = "local"; mm.FedRoomBlock = 101;
        mm.FedMayHostWith = _ => false; mm.FedReach = _ => reason != "unreachable";
        mm.FedTicketTtl = reason == "expired" ? 1 : 20;
        // Give each cabinet a real unused sibling ID so CPU fallback itself is valid.
        mm.RegisterIssued(new uint[] { 10, 11 }); mm.RegisterIssued(new uint[] { 20, 21 });
        mm.Entry(Entry(10, partner: 20), 100);
        var remote = Entry(30, partner: 40);
        if (reason == "wrong-game") remote.World.Version++;
        mm.IngestTickets("elected-host", new[] { new FedTicketIn("old-ticket", remote, 0,
            new[] { PlayerConn.Default, PlayerConn.Default }, Array.Empty<string>()) }, 100.5, 0);
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(10, 102).Room);
        Assert.Equal(2, room.Humans);
        Assert.Equal(2, room.Clients.Count(rc => !Matchmaker.Unit.IsHuman(rc.Client)));
    }

    [Fact]
    // #31: the wait fallback matches regardless of connection quality, including the measured ping cap.
    public void MeasuredHardCapIsSkippedOnTheLaterLegacyQualityFallbackAsOnMain()
    {
        var mm = New();
        mm.QualityFallbackSeconds = 1;
        var a = Entry(10, 20); var b = Entry(20, 20);
        mm.NotePeerRtt(a.Myplayer.BanapassportAmId, b.Myplayer.BanapassportAmId, 300, 100);
        mm.Entry(a, 100); mm.Entry(b, 100);
        Assert.Null(mm.Check(10, 100.5).Room);   // before the fallback the cap still holds the pair
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(10, 110).Room);
        Assert.Equal(2, room.Humans);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("wrong-game")]
    [InlineData("nonhostable")]
    [InlineData("remote-netcode")]
    public void RemoteTicketMustActuallyBeLiveAndJoinableToCompleteRoom(string reason)
    {
        var mm = New();
        mm.FedEnabled = true; mm.FedSelfId = "local"; mm.FedRoomBlock = 101; mm.CrossAfterSeconds = 600;
        mm.FedMayHostWith = _ => reason != "nonhostable";
        mm.FedTicketTtl = 2;
        var remoteEntry = Entry(30, 20);
        if (reason == "wrong-game") remoteEntry.World.Version++;
        if (reason == "remote-netcode") mm.MinClientVersion = "1.0.0";
        var ticket = new FedTicketIn("ticket-synthetic", remoteEntry, 0,
            new[] { PlayerConn.Default }, Array.Empty<string>()) { ClientVersions = new[] { "0.1.0" } };
        mm.IngestTickets("remote", new[] { ticket }, 100, 0);
        var now = reason == "expired" ? 103 : 100;
        mm.Entry(Entry(10, 20), now);
        Assert.Null(mm.Check(10, now).Room);
        Assert.Empty(mm.TakeProposals().New);
    }

    [Fact]
    public void FullHumanPassDoesNotInventCpuSeatsWhenOnlyTwoMixedModeSolosWait()
    {
        var mm = New();
        mm.SoloPairVsCpuSeconds = 30;
        mm.SoloPairReturnWaitSeconds = 270;
        mm.SoloPairRegroupSeconds = 75;
        mm.Entry(Entry(10), 100); mm.Entry(Entry(20), 100);
        Assert.Null(mm.Check(10, 101).Room);
    }

    [Fact]
    public void RealRepeatBreakerBenchStillStopsAnOtherwiseCompleteHumanRoom()
    {
        var mm = New();
        mm.DeadSeatReports = true; mm.BenchSeconds = 60; mm.BenchStrikes = 3; mm.DeadSeatBenchReporters = 2;
        var es = new uint[] { 10, 20, 30, 40 }.Select(n => Entry(n)).ToArray();
        foreach (var e in es) mm.Entry(e, 100);
        var first = mm.Check(10, 101).Room!;
        foreach (var e in es) mm.Check(e.Myclient.NodeId, 101);
        int Slot(uint n) => first.Clients.ToList().FindIndex(c => c.Client.NodeId == n);
        mm.ReportDeadSeats(new RelayDeadReport(first.RoomId, Slot(10), new[] { (Slot(20), 1) }, RelayWire.DeadWentSilent), 110);
        mm.ReportDeadSeats(new RelayDeadReport(first.RoomId, Slot(30), new[] { (Slot(20), 2) }, RelayWire.DeadWentSilent), 110);
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 111); }
        Assert.Null(mm.Check(10, 111).Room);
        Assert.True(mm.BenchCount > 0);
    }

    [Fact]
    public void QualityLegalAlternativeStillWinsOverRelaxingTheFreshRoom()
    {
        var mm = New(false);
        StrictQuality(mm);
        // Stage six candidates while all quality filters reject each other.
        foreach (var n in new uint[] { 10, 20, 30, 40, 50, 60 }) mm.Entry(Entry(n), 100);
        mm.ConnectionOf = am => am is 100010 or 100020 ? Strict(am) : new PlayerConn(LinkKind.Wired, ConnPref.WiredOnly) { Bars = 5 };
        mm.MinimizeHumanWait = true;
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(30, 101).Room);
        Assert.Equal(new uint[] { 30, 40, 50, 60 }, room.Clients.Select(c => c.Client.NodeId).OrderBy(n => n).ToArray());
        Assert.Null(mm.Check(10, 101).Room);
    }
}
