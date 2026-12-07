using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// EXPERIMENTAL: message shapes follow static analysis of vsac29, not a live capture.
public class MatchmakerTests
{
    private uint _node = 100;

    private static Client Cl(uint node, bool human = true, string loc = "LOC1")
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"P{node}" : Matchmaker.NpcSerial, LocId = loc, PrefCode = 13,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    private Request.EntryMatching Entry(uint world, string sortie = "S", long attr2 = 0, long level = 0, uint timeout = 150)
    {
        var me = ++_node;
        var loc = $"L{me}";
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me, true, loc), MatchingTimeout = timeout,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        if (sortie == "T")
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node, true, loc), Player = new Player { BanapassportAmId = 9000 + me } });
        if (sortie == "TN")
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(++_node, false, loc), Player = new Player() });
        return e;
    }

    // StaleAfter is raised because these tests jump the clock without the other cabinets polling.
    private static Matchmaker New() => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };

    [Fact]
    public void FourSolosAreShuffledIntoTwoPairs()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23)).ToList();
        es.ForEach(e => Assert.Equal(ErrorCode.Success, mm.Entry(e, 0)));
        var (code, room, _) = mm.Check(es[0].Myclient.NodeId, 1);
        Assert.Equal(ErrorCode.Success, code);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Clients.Count);
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 0));
        foreach (var e in es) Assert.Same(room, mm.Check(e.Myclient.NodeId, 1).Room);
    }

    [Fact]
    public void FixedPairIsNeverSplit()
    {
        var mm = New();
        var team = Entry(18, "T");
        mm.Entry(team, 0);
        mm.Entry(Entry(18), 0);
        mm.Entry(Entry(18), 0);
        var room = mm.Check(team.Myclient.NodeId, 1).Room!;
        var g = room.Clients.First(c => c.Client.NodeId == team.Myclient.NodeId).GroupId;
        Assert.Equal(g, room.Clients.First(c => c.Client.NodeId == team.Groups[0].Client.NodeId).GroupId);
        // the partner cabinet polls with its own node id and sees the same room
        Assert.Same(room, mm.Check(team.Groups[0].Client.NodeId, 1).Room);
    }

    [Fact]
    public void TwoTeamsWithCpuPartnersMatch()
    {
        var mm = New();
        var a = Entry(23, "TN");
        var b = Entry(23, "TN");
        mm.Entry(a, 0);
        mm.Entry(b, 0);
        var room = mm.Check(a.Myclient.NodeId, 1).Room!;
        Assert.Equal(4, room.Clients.Count);
        Assert.Equal(2, room.Humans);
    }

    [Fact]
    public void DifferentModesNeverMix()
    {
        var mm = New();
        mm.Entry(Entry(18), 0); mm.Entry(Entry(18), 0);
        var x = Entry(23); mm.Entry(x, 0); mm.Entry(Entry(23), 0);
        Assert.Null(mm.Check(x.Myclient.NodeId, 1).Room);
        Assert.Equal(4, mm.QueueLength);
    }

    [Fact]
    public void RankedKeepsClassesApart()
    {
        var mm = New();
        var c2 = Enumerable.Range(0, 2).Select(_ => Entry(13, "S", attr2: 2, level: 3)).ToList();
        var c3 = Enumerable.Range(0, 2).Select(_ => Entry(13, "S", attr2: 3, level: 3)).ToList();
        foreach (var e in c2.Concat(c3)) mm.Entry(e, 0);
        Assert.Null(mm.Check(c2[0].Myclient.NodeId, 1).Room);
        mm.Entry(Entry(13, "S", attr2: 2, level: 3), 1);
        mm.Entry(Entry(13, "S", attr2: 2, level: 3), 1);
        var room = mm.Check(c2[0].Myclient.NodeId, 2).Room!;
        Assert.Equal(4, room.Clients.Count);
        Assert.DoesNotContain(room.Clients, c => c3.Any(e => e.Myclient.NodeId == c.Client.NodeId));
    }

    [Fact]
    public void RankedLevelBandWidensWithTime()
    {
        var mm = new Matchmaker(fillAfter: 1000, allowPartial: false, seed: 1) { StaleAfter = 1e6 };
        var es = new[] { Entry(13, "S", 2, 1), Entry(13, "S", 2, 1), Entry(13, "S", 2, 3), Entry(13, "S", 2, 3) };
        foreach (var e in es) mm.Entry(e, 0);
        Assert.Null(mm.Check(es[0].Myclient.NodeId, 10).Room);   // |1-3| = 2 > band 0/1
        Assert.NotNull(mm.Check(es[0].Myclient.NodeId, 36).Room); // after 35 s the band is 2
    }

    [Fact]
    public void FullMixedSoftRoomDoesNotWaitSoftWait()
    {
        // 4 solos, two veteran flags: a complete room starts at once; SoftWait only delayed this before.
        var mm = New();
        var es = new[] { Entry(23, attr2: 1), Entry(23, attr2: 0), Entry(23, attr2: 1), Entry(23, attr2: 0) };
        foreach (var e in es) mm.Entry(e, 0);
        var r = mm.Check(es[0].Myclient.NodeId, 0).Room;
        Assert.NotNull(r);
        Assert.Equal(4, r!.Humans);
    }

    [Fact]
    public void SoftWaitStillKeepsDifferentFlagsApartInAShortRoom()
    {
        // two solos, different mix veteran flags: still not a short room until SoftWait AND FillAfter
        var mm = New();
        var a = Entry(23, attr2: 0);
        var b = Entry(23, attr2: 1);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 14).Room);   // SoftWait not elapsed
        Assert.Null(mm.Check(a.Myclient.NodeId, 16).Room);   // SoftWait ok, FillAfter 30 not yet
        var r = mm.Check(a.Myclient.NodeId, 31).Room;
        Assert.NotNull(r);
        Assert.Equal(2, r!.Humans);
    }

    [Fact]
    public void ShortHandedRoomOnlyAfterFillTimer()
    {
        var mm = New();
        var a = Entry(23); var b = Entry(23);
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 10).Room);
        var room = mm.Check(a.Myclient.NodeId, 31).Room!;
        var humans = room.Clients.Where(c => Matchmaker.Unit.IsHuman(c.Client)).ToList();
        Assert.Equal(2, humans.Count);
        Assert.NotEqual(humans[0].GroupId, humans[1].GroupId);  // 1v1
    }

    // ---- CPU stand-ins for empty seats (results-screen hang test, 2026-11-13) ----

    private static Request.EntryMatching Solo(uint node, uint world = 23)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(node, true, $"L{node}"), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        return e;
    }

    [Fact]
    public void OneVsOneGetsACpuStandInPerSideOnTheCabinetsSecondNodeId()
    {
        var mm = New(); mm.CpuStandIns = true;
        mm.RegisterIssued(new uint[] { 1100, 1101 });
        mm.RegisterIssued(new uint[] { 1102, 1103 });
        var a = Solo(1100); var b = Solo(1102);
        mm.Entry(a, 0); mm.Entry(b, 0);
        var room = mm.Check(1100, 31).Room!;
        Assert.Equal(4, room.Clients.Count);
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 1));
        foreach (var (human, npc) in new[] { (1100u, 1101u), (1102u, 1103u) })
        {
            var h = room.Clients.Single(c => c.Client.NodeId == human);
            var n = room.Clients.Single(c => c.Client.NodeId == npc);
            Assert.Equal(h.GroupId, n.GroupId);
            Assert.Equal(Matchmaker.NpcSerial, n.Client.PcbSerial);
            Assert.Equal("N", n.Client.Properties[0].PropertyValue);
            Assert.Equal(h.Client.LocId, n.Client.LocId);
            Assert.False(Matchmaker.Unit.IsHuman(n.Client));
            // listed right after its owner
            var i = room.Clients.ToList().FindIndex(c => c.Client.NodeId == human);
            Assert.Equal(npc, room.Clients[i + 1].Client.NodeId);
        }
        Assert.Equal(2, room.Humans);
        Assert.Same(room, mm.Check(1102, 31).Room);   // both cabinets see the same 4-entry room
    }

    [Fact]
    public void CpuStandInsAreOffByDefault()
    {
        var mm = New();
        mm.RegisterIssued(new uint[] { 1100, 1101 });
        mm.RegisterIssued(new uint[] { 1102, 1103 });
        mm.Entry(Solo(1100), 0); mm.Entry(Solo(1102), 0);
        Assert.Equal(2, mm.Check(1100, 31).Room!.Clients.Count);
    }

    [Fact]
    public void TeamWithItsOwnCpuIsNotFilledAgainAndFullRoomsGetNoStandIns()
    {
        var mm = New(); mm.CpuStandIns = true;
        var tn = Entry(23, "TN"); var s = Entry(23);
        mm.Entry(tn, 0); mm.Entry(s, 0);
        var room = mm.Check(s.Myclient.NodeId, 31).Room!;
        Assert.Equal(4, room.Clients.Count);                       // TN = 2 + solo + 1 stand-in
        Assert.Equal(2, room.Clients.Count(c => c.Client.PcbSerial == Matchmaker.NpcSerial));
        var sg = room.Clients.Single(c => c.Client.NodeId == s.Myclient.NodeId).GroupId;
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == sg));

        var full = New(); full.CpuStandIns = true;
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23)).ToList();
        es.ForEach(e => full.Entry(e, 0));
        var r4 = full.Check(es[0].Myclient.NodeId, 1).Room!;
        Assert.Equal(4, r4.Clients.Count);
        Assert.All(r4.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Fact]
    public void StandInNeverReusesAHumanNodeId()
    {
        // unknown batch (e.g. server restarted after IssueNodeId): id + 1 is used only if no human holds it
        var mm = New(); mm.CpuStandIns = true;
        mm.Entry(Solo(2000), 0); mm.Entry(Solo(2001), 0);
        var room = mm.Check(2000, 31).Room!;
        var ids = room.Clients.Select(c => c.Client.NodeId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Contains(2002u, ids);                               // 2001's fallback
        Assert.DoesNotContain(room.Clients, c => c.Client.NodeId == 2001 && c.Client.PcbSerial == Matchmaker.NpcSerial);
    }

    [Fact]
    public void CancelAndTimeout()
    {
        var mm = New();
        var a = Entry(23, timeout: 90);
        mm.Entry(a, 0);
        mm.Cancel(a.Myclient.NodeId);
        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(a.Myclient.NodeId, 1).Code);
        var b = Entry(23, timeout: 90);
        mm.Entry(b, 0);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(b.Myclient.NodeId, 91).Code);
    }

    [Fact]
    public void BlacklistedCardIsNotMatched()
    {
        var mm = new Matchmaker(fillAfter: 0, allowPartial: true, seed: 1) { StaleAfter = 1e6 };
        var a = Entry(23); var b = Entry(23);
        a.BlBanapassportAmIds = new[] { b.Myplayer.BanapassportAmId };
        mm.Entry(a, 0); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 100).Room);
    }

    [Fact]
    public void LocalRoomIds_StartFromTheClockSeed_SoARestartDoesNotReuseThem()
    {
        // [2026-11-23 fed-release] lab CONF C11: after a restart local rooms were 1, 2, 3 again (claims keyed by room)
        uint First(uint seed)
        {
            var mm = new Matchmaker(fillAfter: 1000, allowPartial: false, seed: 1) { StaleAfter = 1e6, FirstRoomId = seed };
            var es = new[] { Entry(23), Entry(23), Entry(23), Entry(23) };
            foreach (var e in es) mm.Entry(e, 0);
            return mm.Check(es[0].Myclient.NodeId, 1).Room!.RoomId;
        }
        var boot1 = Matchmaker.LocalRoomSeed(1_795_000_000);
        var boot2 = Matchmaker.LocalRoomSeed(1_795_000_060);   // a minute later
        Assert.Equal(boot1, First(boot1));
        Assert.Equal(boot2, First(boot2));
        Assert.NotEqual(boot1, boot2);
        Assert.False(Matchmaker.IsFedRoomId(boot1));
        Assert.All(new long[] { 0, 1, 0x7E000000L - 1, long.MaxValue / 2 }, t => Assert.False(Matchmaker.IsFedRoomId(Matchmaker.LocalRoomSeed(t) + 100_000)));
        Assert.Equal(1u, First(0));   // unset/invalid: as before
    }

    // ---- regressions found by server-sketch/loadtest (2026-11-13) ----

    [Fact]
    public void PartnerOfTimedOutPairGetsMatchCanceledNotNoEntry()
    {
        var mm = New();
        var pair = Entry(14, "T", attr2: 3, timeout: 60);
        var partner = pair.Groups[0].Client.NodeId;
        mm.Entry(pair, 0);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(partner, 61).Code);              // partner polls first
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(pair.Myclient.NodeId, 62).Code);  // was ERR_MATCH_NOENTRY
        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(pair.Myclient.NodeId, 63).Code);
    }

    [Fact]
    public void PartnerOfCancelledPairGetsMatchCanceled()
    {
        var mm = New();
        mm.TeamUpCancelGraceSeconds = 0;   // this test is the cancel tombstone, not the early-cancel grace
        var pair = Entry(23, "T");
        mm.Entry(pair, 0);
        mm.Cancel(pair.Myclient.NodeId, 5);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(pair.Groups[0].Client.NodeId, 6).Code);
        Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(pair.Myclient.NodeId, 6).Code);
    }

    [Fact]
    public void CabinetThatStoppedPollingIsNotMatched()
    {
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1);   // default StaleAfter 20 s
        var gone = Entry(23);
        mm.Entry(gone, 0);                                     // never polls again
        var es = Enumerable.Range(0, 3).Select(_ => Entry(23)).ToList();
        foreach (var e in es) mm.Entry(e, 25);
        foreach (var e in es) Assert.Null(mm.Check(e.Myclient.NodeId, 26).Room);   // no room with the ghost
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(gone.Myclient.NodeId, 27).Code);
        var fourth = Entry(23);
        mm.Entry(fourth, 27);
        var room = mm.Check(es[0].Myclient.NodeId, 28).Room;
        Assert.NotNull(room);
        Assert.DoesNotContain(room!.Clients, c => c.Client.NodeId == gone.Myclient.NodeId);
    }

    [Fact]
    public void ForeignCabinetCannotTakeOverANodeId()
    {
        var mm = New();
        var victim = Entry(23, "T");
        mm.Entry(victim, 0);
        var evil = Entry(23);
        evil.Myclient.NodeId = victim.Myclient.NodeId;        // guessed node id, different pcb_serial
        evil.Myclient.PcbSerial = "EVIL";
        Assert.Equal(ErrorCode.ErrDuplicateEntry, mm.Entry(evil, 1));
        Assert.Equal(1, mm.QueueLength);
        var es = Enumerable.Range(0, 2).Select(_ => Entry(23)).ToList();
        foreach (var e in es) mm.Entry(e, 2);
        var room = mm.Check(victim.Myclient.NodeId, 3).Room;
        Assert.NotNull(room);                                  // victim's pair still matched normally
        Assert.Contains(room!.Clients, c => c.Client.NodeId == victim.Groups[0].Client.NodeId);
        Assert.DoesNotContain(room.Clients, c => c.Client.PcbSerial == "EVIL");
    }

    [Fact]
    public void SameCabinetReEntryAndPartnerEntryStillWork()
    {
        var mm = New();
        var pair = Entry(23, "T");
        mm.Entry(pair, 0);
        var own = new Request.EntryMatching
        {
            ApplyId = 2, Myclient = pair.Groups[0].Client, Myplayer = pair.Groups[0].Player,
            World = pair.World, MatchingTimeout = 150
        };
        own.Groups.Add(new Request.EntryMatching.Group { Client = pair.Myclient, Player = pair.Myplayer });
        Assert.Equal(ErrorCode.Success, mm.Entry(own, 1));     // partner's own entry merges
        Assert.Equal(ErrorCode.Success, mm.Entry(pair, 2));    // duplicate entry from the same cabinet
        Assert.Equal(1, mm.QueueLength);
    }

    [Fact]
    public void DuplicateEntryAfterMatchDoesNotCreateASecondRoom()
    {
        var mm = New();
        var es = Enumerable.Range(0, 4).Select(_ => Entry(23)).ToList();
        foreach (var e in es) mm.Entry(e, 0);
        var room = mm.Check(es[0].Myclient.NodeId, 1).Room;
        Assert.NotNull(room);
        Assert.Equal(ErrorCode.Success, mm.Entry(es[0], 2));   // retried / duplicated entry
        Assert.Equal(0, mm.QueueLength);
        var more = Enumerable.Range(0, 3).Select(_ => Entry(23)).ToList();
        foreach (var e in more) mm.Entry(e, 3);
        Assert.Same(room, mm.Check(es[0].Myclient.NodeId, 4).Room);
        Assert.Null(mm.Check(more[0].Myclient.NodeId, 4).Room);
    }

    [Fact]
    public void NewEntryFromSameCabinetReplacesItsOldWait()
    {
        var mm = New();
        var old = Entry(15, attr2: 7);
        mm.Entry(old, 0);                                       // left the in-store queue without cancelling
        var again = Entry(23);
        again.Myclient.PcbSerial = old.Myclient.PcbSerial;      // same cabinet, new node ids, other mode
        mm.Entry(again, 5);
        Assert.Equal(1, mm.QueueLength);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(old.Myclient.NodeId, 6).Code);
        var mate = Entry(15, attr2: 7);
        mm.Entry(mate, 7);
        Assert.Null(mm.Check(mate.Myclient.NodeId, 100).Room);  // the old wait can no longer be matched
    }

    [Fact]
    public void EntryWithNodeIdZeroIsRejected()
    {
        var mm = New();
        var e = Entry(23);
        e.Myclient.NodeId = 0;
        Assert.Equal(ErrorCode.ErrNodeid, mm.Entry(e, 0));
        Assert.Equal(0, mm.QueueLength);
    }

    [Fact]
    public void NodeIdsAreUniqueAndPersisted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nodeids-{Guid.NewGuid():n}.json");
        try
        {
            var first = new FileNodeIdAllocator(path, 1000).Take(2);
            var second = new FileNodeIdAllocator(path, 1000).Take(2);
            Assert.Equal(new uint[] { 1000, 1001 }, first);
            Assert.Equal(new uint[] { 1002, 1003 }, second);
        }
        finally { File.Delete(path); }
    }

    // ---- disconnect test 2026-11-13 ----

    [Fact]
    public void SameNodeReEntryWithNewApplyIdReplacesTheOldEntry()
    {
        var mm = New();
        var a = Entry(23);
        mm.Entry(a, 0);                                         // dropped, came back, picked another mode
        var again = Entry(18);
        again.Myclient = a.Myclient; again.Myplayer = a.Myplayer; again.ApplyId = 2;
        mm.Entry(again, 5);
        Assert.Equal(1, mm.QueueLength);
        foreach (var e in Enumerable.Range(0, 3).Select(_ => Entry(23)).ToList()) mm.Entry(e, 6);
        Assert.Null(mm.Check(a.Myclient.NodeId, 7).Room);       // not in the old mode any more
        foreach (var e in Enumerable.Range(0, 3).Select(_ => Entry(18)).ToList()) mm.Entry(e, 8);
        var room = mm.Check(a.Myclient.NodeId, 9).Room;
        Assert.NotNull(room);
        Assert.Equal(18u, room!.World);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PairIsDroppedWhenOneCabinetStopsPolling(bool leaderVanishes)
    {
        var mm = new Matchmaker(fillAfter: 1000, allowPartial: true, softWait: 15, seed: 1);   // StaleAfter 20 s
        var pair = Entry(23, "T");
        mm.Entry(pair, 0);
        uint lead = pair.Myclient.NodeId, mate = pair.Groups[0].Client.NodeId;
        var (alive, gone) = leaderVanishes ? (mate, lead) : (lead, mate);
        mm.Check(lead, 1); mm.Check(mate, 1);
        for (var t = 4; t <= 19; t += 3) Assert.Equal(ErrorCode.Success, mm.Check(alive, t).Code);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(alive, 22).Code);   // gone > 20 s: told, not matched
        foreach (var e in Enumerable.Range(0, 2).Select(_ => Entry(23)).ToList()) mm.Entry(e, 23);
        Assert.Equal(2, mm.QueueLength);                          // the pair is no longer matchable
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(gone, 30).Code);
    }

    [Fact]
    public void LeaderIsToldCanceledWhenPartnerReEntersSolo()
    {
        var mm = New();
        var pair = Entry(23, "T");
        mm.Entry(pair, 0);
        var solo = Entry(23);
        solo.Myclient = pair.Groups[0].Client; solo.Myplayer = pair.Groups[0].Player; solo.ApplyId = 5;
        mm.Entry(solo, 3);                                      // same node, now alone
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(pair.Myclient.NodeId, 4).Code);
        Assert.Equal(ErrorCode.Success, mm.Check(solo.Myclient.NodeId, 4).Code);
        Assert.Equal(1, mm.QueueLength);
    }

    [Fact]
    public void RetriedPollAfterTimeoutStillGetsMatchCanceled()
    {
        var mm = New();
        var a = Entry(23, timeout: 60);
        mm.Entry(a, 0);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a.Myclient.NodeId, 61).Code);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a.Myclient.NodeId, 62).Code);   // response was lost: retry
    }

    [Fact]
    public void LateCancelOfAnOlderAttemptIsIgnored()
    {
        var mm = New();
        var a = Entry(23);
        mm.Entry(a, 0);
        var again = Entry(23);
        again.Myclient = a.Myclient; again.Myplayer = a.Myplayer; again.ApplyId = 2;
        mm.Entry(again, 1);
        mm.Cancel(a.Myclient.NodeId, 2, applyId: 1);            // arrives after the new entry
        Assert.Equal(1, mm.QueueLength);
        mm.Cancel(a.Myclient.NodeId, 3, applyId: 2);            // the current attempt's cancel still works
        Assert.Equal(0, mm.QueueLength);
    }

    [Fact]
    public void NodeFromBeforeARestartGetsMatchCanceled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nodeids-{Guid.NewGuid():n}.json");
        try
        {
            var before = new FileNodeIdAllocator(path, 1000);
            Assert.Equal(0u, before.FirstThisRun);                // fresh install: nothing issued earlier
            var old = before.Take(2)[0];
            var after = new FileNodeIdAllocator(path, 1000);     // server restarted, queue lost
            var mm = new Matchmaker(seed: 1) { FirstNodeThisRun = after.FirstThisRun };
            Assert.Equal(ErrorCode.MatchCanceled, mm.Check(old, 0).Code);
            Assert.Equal(ErrorCode.ErrMatchNoentry, mm.Check(after.Take(2)[0], 0).Code);
        }
        finally { File.Delete(path); }
    }

    // ---- network diagnostics (networking-issues.md §6) ----

    private static Client Net(uint node, string global, string local, uint gport = 48000)
    {
        var c = Cl(node);
        c.GlobalIpaddress = global; c.GlobalPort = gport; c.LocalIpaddress = local; c.LocalPort = 48000;
        return c;
    }

    [Fact]
    public void NetClassesAndMismatch()
    {
        Assert.Equal(("no-nat", false), NetDiag.Classify(Net(1, "26.1.2.3", "26.1.2.3"), "26.1.2.3"));
        Assert.Equal(("nat", false), NetDiag.Classify(Net(1, "203.0.113.5", "192.168.1.5"), "203.0.113.5"));
        Assert.Equal(("nat", true), NetDiag.Classify(Net(1, "203.0.113.5", "192.168.1.5"), "26.9.9.9"));
        Assert.Equal(("stun-missing", false), NetDiag.Classify(Net(1, "", "192.168.1.5"), "26.9.9.9"));
        Assert.Equal(("nat", false), NetDiag.Classify(Net(1, "203.0.113.5", "192.168.1.5"), "127.0.0.1"));
        Assert.Equal(("nat", false), NetDiag.Classify(Net(1, "203.0.113.5", "192.168.1.5"), "::ffff:203.0.113.5"));
    }

    [Fact]
    public void DialPathFollowsTheExeRule()
    {
        Client a = Net(1, "203.0.113.5", "192.168.1.5"), b = Net(2, "203.0.113.5", "192.168.1.6", 50001),
               d = Net(3, "198.51.100.7", "10.0.0.2", 61000);
        Assert.Equal(("local", "192.168.1.6:48000"), NetDiag.DialAddr(a, b));   // same global -> peer's local
        Assert.Equal(("global", "198.51.100.7:61000"), NetDiag.DialAddr(a, d));
    }

    [Fact]
    public void EntryLogsNetLineAndWarnsOncePerAddressPair()
    {
        var logs = new List<string>(); var warns = new List<string>();
        var mm = New(); mm.Log = logs.Add; mm.Warn = warns.Add;
        for (var i = 0; i < 2; i++)
        {
            var e = Entry(23);
            e.Myclient.GlobalIpaddress = "203.0.113.5"; e.Myclient.LocalIpaddress = "192.168.1.5";
            mm.Entry(e, 0, "26.4.4.4");
        }
        Assert.Single(warns);
        Assert.Contains("NET-WARN", warns[0]);
        var nets = logs.Where(l => l.StartsWith("NET entry")).ToList();
        Assert.Equal(2, nets.Count);
        Assert.Contains("src=26.4.4.4", nets[0]);
        Assert.Contains("MISMATCH", nets[0]);
        Assert.DoesNotContain(logs, l => l.Contains("P10"));                    // pcb_serial values never logged
    }

    [Fact]
    public void MatchLogsWhichAddressEachPairUses()
    {
        var logs = new List<string>(); var warns = new List<string>();
        var mm = New(); mm.Log = logs.Add; mm.Warn = warns.Add;
        for (var i = 0; i < 4; i++)
        {
            var e = Entry(23);
            var pub = i < 2 ? "203.0.113.5" : "203.0.113.9";
            e.Myclient.GlobalIpaddress = pub; e.Myclient.LocalIpaddress = $"192.168.1.{10 + i}";
            mm.Entry(e, 0, pub);
        }
        var line = Assert.Single(logs, l => l.StartsWith("MATCH-NET"));
        Assert.Equal(2, line.Split("same-NAT").Length - 1);                     // the two pairs sharing a public IP
        Assert.Empty(warns);
        Assert.DoesNotContain(logs, l => l.StartsWith("check "));               // not verbose: no per-poll lines
        mm.Verbose = true;
        mm.Check(101, 1);
        Assert.Contains(logs, l => l.StartsWith("check node=101"));
    }

    // ---- one universal server: LM-store players, standalone players, many LMs (analysis/lm-and-online.md) ----

    private Request.EntryMatching At(string serial, string loc, string global, string local, string sortie = "S",
        string? partnerSerial = null, string? partnerLocal = null)
    {
        var e = Entry(23, sortie);
        e.Myclient.PcbSerial = serial; e.Myclient.LocId = loc; e.Myclient.GlobalIpaddress = global; e.Myclient.LocalIpaddress = local;
        if (partnerSerial != null)
        {
            var p = e.Groups[0].Client;
            p.PcbSerial = partnerSerial; p.LocId = loc; p.GlobalIpaddress = global; p.LocalIpaddress = partnerLocal ?? local;
        }
        return e;
    }

    [Fact]
    public void RealmsAndSameCabinet()
    {
        Assert.Equal("radmin", NetDiag.Realm("26.1.2.3"));
        Assert.Equal("cgnat-overlay", NetDiag.Realm("100.100.1.1"));
        Assert.Equal("lan", NetDiag.Realm("192.168.1.5"));
        Assert.Equal("internet", NetDiag.Realm("203.0.113.5"));
        Assert.Equal("unknown", NetDiag.Realm("0.0.0.0"));
        Assert.Null(NetDiag.ParseRealms("off"));
        Assert.Equal("vpn", NetDiag.Realm("10.8.0.2", NetDiag.ParseRealms("vpn=10.8.0.0/16")));
        Client A(string g) { var c = Cl(1); c.PcbSerial = "S0001"; c.GlobalIpaddress = g; return c; }
        Assert.True(NetDiag.SameCabinet(A("203.0.113.10"), A("203.0.113.10")));
        Assert.False(NetDiag.SameCabinet(A("203.0.113.10"), A("198.51.100.20")));    // same serial, other store
        Assert.True(NetDiag.SameCabinet(A("203.0.113.10"), A("")));                  // no STUN: serial only
    }

    [Fact]
    public void DefaultSerialAtEveryHomeStillMatches()
    {
        var mm = New();
        for (var i = 1; i <= 4; i++)
            Assert.Equal(ErrorCode.Success, mm.Entry(At("S0001", "JPN1", $"198.51.100.{i}", "192.168.1.10"), 0));
        Assert.Equal(0, mm.QueueLength);                                         // one full room, nobody dropped
    }

    [Fact]
    public void StorePairPlusPlayersFromTwoOtherLms()
    {
        var mm = New();
        var pair = At("S0001", "STOREA", "203.0.113.10", "192.168.10.1", "T", "S0002", "192.168.10.2");
        mm.Entry(pair, 0);
        mm.Entry(At("S0001", "STOREB", "198.51.100.20", "192.168.20.1"), 0);
        mm.Entry(At("S0001", "STOREC", "198.51.100.30", "192.168.30.1"), 0);
        var room = mm.Check(pair.Myclient.NodeId, 1).Room!;
        Assert.Equal(4, room.Clients.Count);
        var g = room.Clients.First(c => c.Client.NodeId == pair.Myclient.NodeId).GroupId;
        Assert.Equal(g, room.Clients.First(c => c.Client.NodeId == pair.Groups[0].Client.NodeId).GroupId);
    }

    [Fact]
    public void OverlayAndInternetPlayersNeverShareARoom()
    {
        var mm = New();
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < 2; i++) es.Add(At($"R{i}", "L", $"26.0.0.{5 + i}", $"26.0.0.{5 + i}"));
        for (var i = 0; i < 2; i++) es.Add(At($"I{i}", "L", $"198.51.100.{5 + i}", $"192.168.1.{i}"));
        es.ForEach(e => mm.Entry(e, 0));
        Assert.Equal(4, mm.QueueLength);                                         // no cross-realm 2v2
        var r0 = mm.Check(es[0].Myclient.NodeId, 31).Room!;                      // fill timer: 1v1 per realm
        var r2 = mm.Check(es[2].Myclient.NodeId, 31).Room!;
        Assert.Equal(es[1].Myclient.NodeId, r0.Clients.Single(c => Matchmaker.Unit.IsHuman(c.Client) && c.Client.NodeId != es[0].Myclient.NodeId).Client.NodeId);
        Assert.Equal(es[3].Myclient.NodeId, r2.Clients.Single(c => Matchmaker.Unit.IsHuman(c.Client) && c.Client.NodeId != es[2].Myclient.NodeId).Client.NodeId);

        var off = New(); off.Realms = null;                                      // realm matching off: one pool
        foreach (var e in es) { e.Myclient.NodeId += 1000; off.Entry(e, 0); }
        Assert.Equal(0, off.QueueLength);
    }

    // ---- in-store match stays inside one shop although every POC install sends loc JPN1 ----

    private Request.EntryMatching InStore(uint world, string global, string local)
    {
        var e = Entry(world, attr2: 0x4e31);
        e.Myclient.LocId = "JPN1"; e.Myclient.GlobalIpaddress = global; e.Myclient.LocalIpaddress = local;
        return e;
    }

    [Fact]
    public void ShopSiteOrder()
    {
        var keys = NetDiag.ParseShopKeys("SHOPA=203.0.113.10/32 203.0.113.11/32");
        Client C(string g) { var c = Cl(1); c.GlobalIpaddress = g; return c; }
        Assert.Equal("ip:203.0.113.10", NetDiag.ShopSite(C("203.0.113.10"), null, NetDiag.DefaultRealms, keys.Take(0).ToList()));
        Assert.Equal("shop:SHOPA", NetDiag.ShopSite(C("203.0.113.11"), null, NetDiag.DefaultRealms, keys));
        Assert.Equal("realm:radmin", NetDiag.ShopSite(C("26.0.0.5"), null, NetDiag.DefaultRealms, keys));
        Assert.Equal("src:198.51.100.9", NetDiag.ShopSite(C(""), "198.51.100.9", NetDiag.DefaultRealms, keys));
    }

    [Theory]
    [InlineData(15u, 2, 2)]   // in-store: two 1v1s, one per store (after FillAfter)
    [InlineData(23u, 1, 4)]   // online mix: the two stores meet in one 2v2
    public void TwoStoresWithTheSameShopCode(uint world, int rooms, int humansPerRoom)
    {
        var mm = New();
        var es = new List<Request.EntryMatching>();
        for (var i = 0; i < 2; i++) es.Add(InStore(world, "203.0.113.10", $"192.168.10.{i}"));
        for (var i = 0; i < 2; i++) es.Add(InStore(world, "198.51.100.20", $"192.168.20.{i}"));
        es.ForEach(e => mm.Entry(e, 0));
        var got = es.Select(e => mm.Check(e.Myclient.NodeId, 31).Room).Where(r => r != null).Distinct().ToList();
        Assert.Equal(rooms, got.Count);
        Assert.All(got, r => Assert.Equal(humansPerRoom, r!.Clients.Count(c => Matchmaker.Unit.IsHuman(c.Client))));
    }

    [Fact]
    public void OneStoreFillsAnInStoreRoomAndShopKeysJoinTwoIps()
    {
        var mm = New();
        for (var i = 0; i < 4; i++) mm.Entry(InStore(15, "203.0.113.10", $"192.168.10.{i}"), 0);
        Assert.Equal(0, mm.QueueLength);
        var keyed = New(); keyed.ShopKeys = NetDiag.ParseShopKeys("SHOPA=203.0.113.10/32 203.0.113.11/32");
        for (var i = 0; i < 4; i++) keyed.Entry(InStore(15, $"203.0.113.1{i % 2}", $"192.168.10.{i}"), 0);
        Assert.Equal(0, keyed.QueueLength);
        var code = New(); code.InStoreScope = "ShopCode";
        for (var i = 0; i < 4; i++) code.Entry(InStore(15, $"203.0.113.{20 + i}", "192.168.1.10"), 0);
        Assert.Equal(0, code.QueueLength);
    }

    [Theory]
    [InlineData(6u)]
    [InlineData(7u)]
    [InlineData(26u)]
    public void CustomRooms_DifferentRoomIdsNeverPair(uint world)
    {
        // the cabinet sends attr2 = matching_tag.id (room id) in the tag worlds; Policy.Hard keys on it
        var mm = New();
        var sortie = world == 7 ? "T" : "S";
        var a = Entry(world, sortie, attr2: 11); mm.Entry(a, 0);
        var b = Entry(world, sortie, attr2: 12); mm.Entry(b, 0);
        Assert.Null(mm.Check(a.Myclient.NodeId, 100).Room);
        var c = Entry(world, sortie, attr2: 11); mm.Entry(c, 100);
        var room = mm.Check(a.Myclient.NodeId, 101).Room;
        Assert.NotNull(room);
        Assert.Contains(room!.Clients, x => x.Client.NodeId == c.Myclient.NodeId);
        Assert.DoesNotContain(room.Clients, x => x.Client.NodeId == b.Myclient.NodeId);
    }

    [Fact]
    public void CustomRooms_SameRoomPairs_EvenWithDifferentAttr3()
    {
        var mm = New();
        var a = Entry(6, attr2: 77); a.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 3, parameter = 1 });
        var b = Entry(6, attr2: 77); b.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 3, parameter = 2 });
        mm.Entry(a, 0); mm.Entry(b, 0);
        var room = mm.Check(a.Myclient.NodeId, 40).Room;
        Assert.NotNull(room);
        Assert.Contains(room!.Clients, x => x.Client.NodeId == b.Myclient.NodeId);
    }

    [Fact]
    public void CustomRooms_RoomIdDoesNotLeakIntoOtherWorlds()
    {
        Assert.True(Matchmaker.IsCustomRoomWorld(6));
        Assert.True(Matchmaker.IsCustomRoomWorld(33));
        Assert.False(Matchmaker.IsCustomRoomWorld(5));   // online tag pair key
        Assert.False(Matchmaker.IsCustomRoomWorld(13));  // ranked class
        Assert.False(Matchmaker.IsCustomRoomWorld(23));  // casual
    }

    // ---- custom rooms 2026-11-17: a 1on1 fes rule makes the room a real 1v1 (2 humans, no CPU, no NOCPU hold) ----

    private static Matchmaker NoCpu(Func<long, uint?>? fes) =>
        new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
        { StaleAfter = 1e6, NoCpuPartner = true, PairNeverCpu = true, CustomRoomFesRule = fes };

    [Theory]
    [InlineData(10u)]
    [InlineData(14u)]
    [InlineData(20u)]
    [InlineData(24u)]
    public void CustomRooms_OneOnOneFes_PairsTwoSolosAtOnce_NoCpu(uint fes)
    {
        var mm = NoCpu(id => id == 2 ? fes : null);
        var a = Entry(26, attr2: 2); var b = Entry(26, attr2: 2);
        mm.Entry(a, 0); mm.Entry(b, 3);
        var room = mm.Check(a.Myclient.NodeId, 4).Room;
        Assert.NotNull(room);
        Assert.Equal(2, room!.Clients.Count);
        Assert.Equal(2, room.Humans);
        Assert.Equal(new[] { 0u, 1u }, room.Clients.Select(c => c.GroupId).OrderBy(x => x));
        Assert.Same(room, mm.Check(b.Myclient.NodeId, 5).Room);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]   // Dual Select: still 2v2 (each player picks 2 MS, uses 1)
    [InlineData(5u)]
    public void CustomRooms_TwoVsTwoFes_StillWaitsForFourHumans(uint fes)
    {
        var mm = NoCpu(id => id == 2 ? fes : null);
        var a = Entry(26, attr2: 2); var b = Entry(26, attr2: 2);
        mm.Entry(a, 0); mm.Entry(b, 3);
        Assert.Null(mm.Check(a.Myclient.NodeId, 120).Room);
    }

    [Fact]
    public void CustomRooms_OneOnOneFes_OnlyThatRoom_AndLookupFailuresAreHarmless()
    {
        var mm = NoCpu(id => id switch { 2 => 10u, 3 => throw new InvalidOperationException("x"), _ => null });
        var a = Entry(26, attr2: 3); var b = Entry(26, attr2: 3);   // lookup throws -> normal 2v2 rules
        var c = Entry(26, attr2: 4); var d = Entry(26, attr2: 4);   // unknown room -> normal 2v2 rules
        foreach (var x in new[] { a, b, c, d }) Assert.Equal(ErrorCode.Success, mm.Entry(x, 0));
        Assert.Null(mm.Check(a.Myclient.NodeId, 120).Room);
        Assert.Null(mm.Check(c.Myclient.NodeId, 120).Room);
        // a 1on1 room never takes a 2-cab team entry
        var team = Entry(27, "T", attr2: 2);
        if (team.Groups.Count > 0) Assert.Equal(ErrorCode.ErrMatchCondition, mm.Entry(team, 121));
    }
}
