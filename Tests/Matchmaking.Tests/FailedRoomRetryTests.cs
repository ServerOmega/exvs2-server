using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

public sealed class FailedRoomRetryTests
{
    private static Request.EntryMatching Entry(uint node, uint apply = 1) => new()
    {
        ApplyId = apply, Myclient = FedWorld.Cl(node), Myplayer = new Player { BanapassportAmId = node + 100000 },
        World = new World { MuchaGameId = "synthetic", Version = 1, WorldId = 23 }, MatchingTimeout = 150,
    };

    private static Matchmaker New() => new(allowPartial: false, seed: 1)
    {
        StaleAfter = 1000, DeadSeatReports = true, RoomEndLog = true, RematchCooldownSeconds = 30, QualityFallback = false,
        ReleaseRoomOnReentry = true,
        FedEnabled = true, FedSelfId = "local", CrossAfterSeconds = 0, FailedPairThreshold = 0,
    };

    private static Matchmaker.Room Form(Matchmaker mm, Request.EntryMatching[] es, double at)
    {
        for (var i = 0; i < es.Length; i++) Assert.Equal(ErrorCode.Success, mm.Entry(es[i], at - 30 + i * 10));
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(es[0].Myclient.NodeId, at + 1).Room);
        foreach (var e in es) Assert.Equal(room.RoomId, mm.Check(e.Myclient.NodeId, at + 1).Room!.RoomId);
        return room;
    }

    private static int Slot(Matchmaker.Room room, uint node) =>
        room.Clients.ToList().FindIndex(c => c.Client.NodeId == node);

    private static void Dead(Matchmaker mm, Matchmaker.Room room, uint reporter, uint target, double now)
    {
        var slot = Slot(room, target);
        mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, reporter),
            new[] { (slot, 1) }, RelayWire.DeadWentSilent), now);
        var humans = room.Clients.Count(c => Matchmaker.Unit.IsHuman(c.Client));
        if (humans < 4) return;
        var other = room.Clients.Select(c => c.Client.NodeId).LastOrDefault(n => n != reporter && n != target && n != 0);
        if (other != 0)
            mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, other),
                new[] { (slot, 2) }, RelayWire.DeadWentSilent), now);
    }

    private static uint Node(FedTicketOut ticket)
    {
        using var stream = new MemoryStream(ticket.Entry);
        return ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(stream).Myclient.NodeId;
    }

    [Fact]
    public void Failed_mix_room_preserves_places_for_a_game_reentering_fifty_two_seconds_later()
    {
        var mm = New();
        mm.MixCompletedMatchPriority = true;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var failed = Form(mm, es, 130);
        Dead(mm, failed, 10, 13, 140);
        foreach (var e in es.Take(3)) mm.Entry(Entry(e.Myclient.NodeId, 2), 141);
        mm.Entry(Entry(20), 142);
        Assert.Null(mm.Check(10, 191).Room);
        mm.Entry(Entry(13, 2), 192);
        var room = mm.Check(10, 192.1).Room!;
        Assert.Equal(new uint[] { 10, 11, 12, 13 }, room.Clients.Select(c => c.Client.NodeId).Order());
    }

    [Fact]
    public void Failed_room_retries_get_a_bounded_reentry_window_before_new_players_take_the_room()
    {
        var mm = New();
        mm.MinimizeHumanWait = true;
        mm.ShuffleNextSearchMerge = true;
        mm.MixCompletedMatchPriority = true;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var failed = Form(mm, es, 130);
        Dead(mm, failed, 10, 11, 140);
        mm.Entry(Entry(12, 2), 141);
        mm.Entry(Entry(20), 141.1);
        mm.Entry(Entry(21), 141.2);
        mm.Entry(Entry(22), 141.3);
        Assert.Null(mm.Check(12, 141.9).Room);
        mm.Entry(Entry(13, 2), 141.95);
        Assert.Null(mm.Check(12, 143.1).Room);
        var room = mm.Check(12, 200.1).Room!;
        Assert.Contains(room.Clients, x => x.Client.NodeId == 13);
        Assert.DoesNotContain(room.Clients, x => x.Client.NodeId == 22);
    }

    [Fact]
    public void Reported_connection_target_recovers_earned_wait_on_the_same_cabinet_after_a_new_node()
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var failed = Form(mm, es, 130);
        Dead(mm, failed, 10, 11, 140);
        var retry = Entry(11, 2);
        retry.Myclient.NodeId = 90;
        mm.Entry(retry, 141);
        Assert.True(Assert.Single(mm.ExportTickets(145)).Waited >= 20);
    }

    [Fact]
    public void DeadRoomInnocentKeepsWaitAcrossReentryAndExportsImmediatelyWithoutRestartingSearchTimeout()
    {
        var mm = New();
        mm.CrossAfterSeconds = 30;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 140);
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 141); }
        // All four could immediately rematch, so inspect a separate one-person retry instead.
        Assert.NotEqual(room.RoomId, mm.Check(12, 142).Room?.RoomId);
        var other = New();
        var second = Form(other, es, 300);
        Dead(other, second, 10, 11, 310);
        var retry = Entry(12, 3);
        other.CrossAfterSeconds = 15;
        other.Entry(retry, 311);
        var ticket = Assert.Single(other.ExportTickets(312), t => Node(t) == 12);
        Assert.InRange(ticket.Waited, 21, 23);
        Assert.Equal(1, ticket.SearchAge);
        other.Entry(Entry(11, 3), 311); // A failed route is not proof that its target caused the failure.
        Assert.Contains(other.ExportTickets(312), t => Node(t) == 11);
        other.Entry(Entry(10, 3), 311);
        Assert.Contains(other.ExportTickets(312), t => Node(t) == 10); // The first-hand reporter recovers its earned wait.
    }

    [Fact]
    public void UnfetchedCancelReturnsInnocentPlayersAheadOfNewArrivalsInTheVeryNextMatch()
    {
        var mm = New();
        var old = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        foreach (var e in old) mm.Entry(e, 100);
        foreach (var n in new uint[] { 20, 21, 22 }) mm.Entry(Entry(n), 105);
        mm.Cancel(10, 106, applyId: 1);
        var room = Assert.IsType<Matchmaker.Room>(mm.Check(11, 106).Room);
        var nodes = room.Clients.Select(c => c.Client.NodeId).ToArray();
        Assert.All(new uint[] { 11, 12, 13 }, n => Assert.Contains(n, nodes));
        Assert.Contains(20u, nodes);
        Assert.DoesNotContain(10u, nodes);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("pilot")]
    [InlineData("mode")]
    [InlineData("expired")]
    public void CreditIsOneShotAndBoundToExactCabinetPlayerModeAndLifetime(string change)
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 140);
        var retry = Entry(12, 2);
        switch (change)
        {
            case "source": retry.Myclient.GlobalIpaddress = "198.51.100.90"; break;
            case "pilot": retry.Myplayer.BanapassportAmId = 123456; break;
            case "node": retry.Myclient.NodeId = 90; break;
            case "mode": retry.World.WorldId = 25; break;
        }
        var now = change == "expired" ? 231 : 141;
        mm.Entry(retry, now);
        Assert.InRange(Assert.Single(mm.ExportTickets(now + 1)).Waited, 0, 2);
    }

    [Theory]
    [InlineData("played")]
    [InlineData("late")]
    [InlineData("passed-on")]
    public void CompletedLateOrSecondHandFailuresDoNotMintPriority(string kind)
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        if (kind == "played")
        {
            var pk = Matchmaker.SeatPilotKey(room.RoomId, es[0].Myplayer.BanapassportAmId);
            Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 135));
        }
        var now = kind == "late" ? 195 : 140;
        if (kind == "passed-on")
        {
            mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, 10),
                new[] { (Slot(room, 11), 1) }, RelayWire.DeadPeerSaid), now);
            mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, 13),
                new[] { (Slot(room, 11), 1) }, RelayWire.DeadPeerSaid), now);
        }
        else Dead(mm, room, 10, 11, now);
        mm.Entry(Entry(12, 2), now + 1);
        Assert.InRange(Assert.Single(mm.ExportTickets(now + 2)).Waited, 0, 2);
    }

    [Fact]
    public void RepeatedProblemPairSoftlyAvoidedButAlternativeWinsEvenAfterFallbackWait()
    {
        var mm = New();
        mm.FailedPairThreshold = 2;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var first = Form(mm, es, 130);
        Dead(mm, first, 10, 11, 140);
        foreach (var e in es) e.ApplyId++;
        var second = Form(mm, es, 200);
        Dead(mm, second, 10, 11, 210);
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 220); }
        Assert.Null(mm.Check(10, 221).Room);
        // A different player can fill the room: a/b are a relationship, neither is globally banned.
        mm.Entry(Entry(30), 311);
        var room = mm.Check(12, 312).Room!;
        Assert.NotNull(room);
        var ids = room.Clients.Select(c => c.Client.NodeId).ToArray();
        Assert.Contains(30u, ids);
        Assert.False(ids.Contains(10u) && ids.Contains(11u));
    }

    [Fact]
    public void NoAlternativeAllowsPairAfterFreshSearchWaitAndDuplicateReportsDoNotMeetThreshold()
    {
        var mm = New();
        mm.FailedPairThreshold = 2;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var first = Form(mm, es, 130);
        Dead(mm, first, 10, 11, 140);
        Dead(mm, first, 10, 11, 141);
        foreach (var e in es) e.ApplyId++;
        var second = Form(mm, es, 200); // Duplicate same-room reports did not trigger avoidance.
        Dead(mm, second, 10, 11, 210);
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 220); }
        Assert.Null(mm.Check(10, 309).Room);
        Assert.NotNull(mm.Check(10, 311).Room);
    }

    [Fact]
    public void RetryCreditCannotAccumulateThroughEndlessFailedRooms()
    {
        var mm = New();
        mm.RematchCooldownSeconds = 0; // Isolate the retry budget from the independent ordinary rematch delay.
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var at = 140 + attempt * 10;
            Dead(mm, room, 10, 11, at);
            foreach (var e in es) e.ApplyId++;
            mm.Entry(es[2], at + 1);
            var ticket = Assert.Single(mm.ExportTickets(at + 2), t => Node(t) == 12);
            if (attempt < 2) Assert.True(ticket.Waited >= 20);
            else Assert.InRange(ticket.Waited, 0, 2);
            foreach (var e in new[] { es[0], es[1], es[3] }) mm.Entry(e, at + 2);
            room = Assert.IsType<Matchmaker.Room>(mm.Check(12, at + 3).Room);
            foreach (var e in es) mm.Check(e.Myclient.NodeId, at + 3);
        }
    }

    [Fact]
    public void ExplicitEarlyDropRestoresOtherSeatsButNotTheReportedSeat()
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Assert.True(mm.NoteRoomDrop(room.RoomId, new[] { Matchmaker.SeatPilotKey(room.RoomId, es[0].Myplayer.BanapassportAmId) },
            Matchmaker.SeatPilotKey(room.RoomId, es[1].Myplayer.BanapassportAmId), 140));
        mm.Entry(Entry(12, 2), 141);
        Assert.True(Assert.Single(mm.ExportTickets(142), t => Node(t) == 12).Waited >= 20);
        mm.Entry(Entry(10, 2), 141);
        Assert.InRange(Assert.Single(mm.ExportTickets(142), t => Node(t) == 10).Waited, 0, 2);
    }

    [Fact]
    public void AQueuedRetryExpiresWithoutExtendingFreshMatchingTimeout()
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 140);
        mm.Entry(Entry(12, 2), 141);
        Assert.True(Assert.Single(mm.ExportTickets(142)).Waited >= 20);
        var afterExpiry = Assert.Single(mm.ExportTickets(231));
        Assert.Equal(90, afterExpiry.SearchAge);
        Assert.Equal(90, afterExpiry.Waited);
        Assert.Null(mm.Check(12, 250).Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(12, 292).Code);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(110, false, false)]
    [InlineData(110, true, false)]
    [InlineData(110, true, true)]
    public async Task SignedThreeHomeFailureExportsPairAvoidanceButOnlyEarlyFailuresRestorePriority(double age, bool reentered, bool drop)
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm) { mm.DeadSeatReports = true; mm.RoomEndLog = true; mm.FailedPairThreshold = 1; }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: Tweak);
        var va = w.Add("va", 202, crossAfter: 0, mmTweak: Tweak);
        var taipei = w.Add("taipei", 303, crossAfter: 0, mmTweak: Tweak);
        w.Start();
        var a = w.Enter(la, 23, waited: 40);
        var b = w.Enter(va, 23, waited: 40);
        var c = w.Enter(taipei, 23, waited: 40);
        var d = w.Enter(va, 23, waited: 40);
        await w.Pump(6);
        var entries = new[] { (Server: la, Entry: a), (Server: va, Entry: b), (Server: taipei, Entry: c), (Server: va, Entry: d) };
        var room = Assert.IsType<Matchmaker.Room>(w.Room(la, a.Node));
        foreach (var e in entries) Assert.Equal(room.RoomId, w.Room(e.Server, e.Entry.Node)!.RoomId);
        var host = Assert.Single(w.Servers, s => s.Mm.FedCounters().Committed == 1);
        var actualHostRoom = host.Mm.Check(entries.First(e => e.Server == host).Entry.Node, w.Now()).Room!;
        w.Offset += age;
        if (reentered)
            for (var i = 0; i < entries.Length; i++)
            {
                entries[i].Entry.E.ApplyId++;
                entries[i].Entry.E.World.Version = (uint)(i + 2);
                Assert.Equal(ErrorCode.Success, entries[i].Server.Mm.Entry(entries[i].Entry.E, w.Now()));
            }
        if (drop)
            Assert.True(la.Mm.NoteRoomDrop(room.RoomId, new[] { Matchmaker.SeatPilotKey(room.RoomId, b.Am) },
                Matchmaker.SeatPilotKey(room.RoomId, a.Am), w.Now()));
        else Dead(host.Mm, actualHostRoom, a.Node, b.Node, w.Now());
        await w.Pump(4);
        if (!reentered)
            foreach (var e in entries)
            {
                e.Entry.E.ApplyId++;
                Assert.Equal(ErrorCode.Success, e.Server.Mm.Entry(e.Entry.E, w.Now()));
            }
        var ct = Assert.Single(taipei.Mm.ExportTickets(w.Now() + 1), t => Node(t) == c.Node);
        if (age == 0) Assert.True(ct.Waited >= 39);
        else Assert.InRange(ct.Waited, 0, 2);
        Assert.InRange(ct.SearchAge!.Value, 0, 2);
        var aticket = Assert.Single(la.Mm.ExportTickets(w.Now() + 1), t => Node(t) == a.Node);
        Assert.NotEmpty(aticket.FailedPairs);
        await w.Pump(3);
        // Every host now knows this relationship either locally or from authenticated home tickets.
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(va, b.Node));
        if (reentered)
        {
            var pk = Matchmaker.SeatPilotKey(room.RoomId, a.Am);
            Assert.True(la.Mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, w.Now()));
            await w.Pump(3);
            Assert.All(w.Servers, s => Assert.All(s.Mm.ExportTickets(w.Now()), t => Assert.Empty(t.FailedPairs)));
        }
    }

    [Theory]
    [InlineData(61)]
    [InlineData(110)]
    public void LateDeadRecordsOnlyTheObservedPairAndDoesNotRestartAnExistingSearch(double age)
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        var now = room.At + age;
        mm.Entry(Entry(12, 2), now - 5);
        Dead(mm, room, 10, 11, now);
        Dead(mm, room, 10, 11, now + 1);
        var waiting = Assert.Single(mm.ExportTickets(now + 2));
        Assert.Equal(7, waiting.SearchAge);
        Assert.InRange(waiting.Waited, 6, 8);
        Assert.Empty(waiting.FailedPairs);
        mm.Entry(Entry(10, 2), now + 2);
        mm.Entry(Entry(11, 2), now + 2);
        var tickets = mm.ExportTickets(now + 3);
        Assert.Single(Assert.Single(tickets, t => Node(t) == 10).FailedPairs);
        Assert.NotEmpty(Assert.Single(tickets, t => Node(t) == 11).FailedPairs);
        Assert.Empty(Assert.Single(tickets, t => Node(t) == 12).FailedPairs);
    }

    [Theory]
    [InlineData("dead")]
    [InlineData("drop")]
    public void ExplicitFailureAfterAllHumansReenterUsesTheExactOldRosterWithoutChangingTheirSearches(string signal)
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        for (var i = 0; i < es.Length; i++)
        {
            es[i].ApplyId++;
            es[i].World.Version = (uint)(i + 2); // Keep the new searches separate from each other.
            mm.Entry(es[i], 220);
        }
        Assert.All(mm.ExportTickets(221), t => Assert.Empty(t.FailedPairs));
        if (signal == "dead") Dead(mm, room, 10, 11, 225);
        else Assert.True(mm.NoteRoomDrop(room.RoomId,
            new[] { Matchmaker.SeatPilotKey(room.RoomId, 100011) },
            Matchmaker.SeatPilotKey(room.RoomId, 100010), 225));
        var tickets = mm.ExportTickets(226);
        Assert.Equal(4, tickets.Count);
        Assert.All(tickets, t => Assert.Equal(6, t.SearchAge));
        Assert.NotEmpty(Assert.Single(tickets, t => Node(t) == 10).FailedPairs);
        Assert.NotEmpty(Assert.Single(tickets, t => Node(t) == 11).FailedPairs);
        if (signal == "dead")
            Assert.Empty(Assert.Single(tickets, t => Node(t) == 12).FailedPairs);
        var pk = Matchmaker.SeatPilotKey(room.RoomId, 100010);
        Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 227));
        Assert.All(mm.ExportTickets(228), t => Assert.Empty(t.FailedPairs));
    }

    [Theory]
    [InlineData("played")]
    [InlineData("second-hand")]
    [InlineData("expired")]
    public void LateDeadCannotInventFailureForCompletedUnobservedOrExpiredRelationships(string kind)
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        var now = kind == "expired" ? room.At + mm.CurrentRoomMaxAge + 1 : 240;
        if (kind == "played")
        {
            var pk = Matchmaker.SeatPilotKey(room.RoomId, 100010);
            Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 230));
        }
        mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, 10),
            new[] { (Slot(room, 11), 1) },
            kind == "second-hand" ? RelayWire.DeadPeerSaid : RelayWire.DeadWentSilent), now);
        mm.ReportDeadSeats(new RelayDeadReport(room.RoomId, Slot(room, 13),
            new[] { (Slot(room, 11), 1) },
            kind == "second-hand" ? RelayWire.DeadPeerSaid : RelayWire.DeadWentSilent), now);
        mm.Entry(Entry(10, 2), now + 1);
        Assert.Empty(Assert.Single(mm.ExportTickets(now + 2)).FailedPairs);
    }

    [Fact]
    public void AResultAfterLateDeadRetractsTheProvisionalPairEvidence()
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 240);
        mm.Entry(Entry(10, 2), 241);
        Assert.NotEmpty(Assert.Single(mm.ExportTickets(242)).FailedPairs);
        var pk = Matchmaker.SeatPilotKey(room.RoomId, 100011);
        Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 245));
        Assert.Empty(Assert.Single(mm.ExportTickets(246)).FailedPairs);
    }

    [Fact]
    public void TwoDistinctLateFailuresAvoidTheObservedPairButDuplicateReportsAndOtherSeatsDoNot()
    {
        var mm = New();
        mm.RematchCooldownSeconds = 0;
        mm.FailedPairThreshold = 2;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var first = Form(mm, es, 130);
        Dead(mm, first, 10, 11, 240);
        Dead(mm, first, 10, 11, 241);
        foreach (var e in es) e.ApplyId++;
        var second = Form(mm, es, 340);
        Dead(mm, second, 10, 11, 450);
        foreach (var e in es) { e.ApplyId++; mm.Entry(e, 460); }
        Assert.Null(mm.Check(10, 461).Room);
        mm.Entry(Entry(30), 462);
        var next = Assert.IsType<Matchmaker.Room>(mm.Check(12, 463).Room);
        var ids = next.Clients.Select(c => c.Client.NodeId).ToArray();
        Assert.Contains(30u, ids);
        Assert.False(ids.Contains(10u) && ids.Contains(11u));
    }

    [Theory]
    [InlineData("unknown-room")]
    [InlineData("unknown-reporter")]
    [InlineData("expired")]
    public void RetainedRosterDoesNotAuthorizeUnknownOrExpiredDropClaims(string kind)
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        for (var i = 0; i < es.Length; i++)
        {
            es[i].ApplyId++;
            es[i].World.Version = (uint)(i + 2);
            mm.Entry(es[i], 220);
        }
        var now = kind == "expired" ? room.At + mm.CurrentRoomMaxAge + 1 : 225;
        Assert.False(mm.NoteRoomDrop(kind == "unknown-room" ? room.RoomId + 1 : room.RoomId,
            new[] { Matchmaker.SeatPilotKey(room.RoomId, 100011) },
            Matchmaker.SeatPilotKey(room.RoomId, kind == "unknown-reporter" ? 999999u : 100010u), now));
        Assert.All(mm.ExportTickets(now + 1), t => Assert.Empty(t.FailedPairs));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("outside-window")]
    public void AvoidanceCanBeDisabledExpiresAndDoesNotCountOldFailures(string change)
    {
        var mm = New();
        mm.RematchCooldownSeconds = 0;
        mm.FailedPairThreshold = change == "outside-window" ? 2 : 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var first = Form(mm, es, 130);
        Dead(mm, first, 10, 11, 140);
        var next = change == "expired" ? 1941 : change == "outside-window" ? 800 : 220;
        if (change == "disabled") mm.FailedPairThreshold = 0;
        foreach (var e in es) e.ApplyId++;
        var second = Form(mm, es, next);
        if (change == "outside-window")
        {
            Dead(mm, second, 10, 11, next + 1);
            foreach (var e in es) { e.ApplyId++; mm.Entry(e, next + 2); }
            Assert.NotNull(mm.Check(10, next + 3).Room);
        }
    }

    [Fact]
    public void ExplicitLaterAbortedRoomRecordsPairEvidenceButNeverAwardsOldBattleWait()
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        var target = Matchmaker.SeatPilotKey(room.RoomId, es[0].Myplayer.BanapassportAmId);
        var reporter = Matchmaker.SeatPilotKey(room.RoomId, es[1].Myplayer.BanapassportAmId);
        Assert.True(mm.NoteRoomDrop(room.RoomId, new[] { target }, reporter, 260));
        mm.Entry(Entry(12, 2), 261);
        Assert.InRange(Assert.Single(mm.ExportTickets(262)).Waited, 0, 2);
        mm.Entry(Entry(11, 2), 261);
        Assert.NotEmpty(Assert.Single(mm.ExportTickets(262), t => Node(t) == 11).FailedPairs);
    }

    [Fact]
    public async Task AnotherPeerOrWrongRoomCannotAwardRetryCreditOrInvalidateCommittedRoom()
    {
        var w = new FedWorld();
        var a = w.Add("a", 101, crossAfter: 0);
        var b = w.Add("b", 202, crossAfter: 0);
        w.Start();
        var x = w.Enter(a, 23);
        var y = w.Enter(a, 23);
        var z = w.Enter(b, 23);
        var q = w.Enter(b, 23);
        var ticketIds = w.Servers.ToDictionary(s => s, s => s.Mm.ExportTickets(w.Now()).ToArray());
        await w.Pump(5);
        var host = Assert.Single(w.Servers, s => s.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(s => s != host);
        var node = home == a ? x.Node : z.Node;
        var room = w.Room(home, node)!;
        var localTicket = ticketIds[home].Single(t => Node(t) == node);
        var offer = room.FedOffer!;
        home.Mm.NoteFailedRoomRetry(localTicket.TicketId, offer, "not-the-host", room.RoomId, false, Array.Empty<FailedPairNotice>(), w.Now(), true);
        home.Mm.NoteFailedRoomRetry(localTicket.TicketId, offer, host.Key.ServerId, room.RoomId + 1, false, Array.Empty<FailedPairNotice>(), w.Now(), true);
        Assert.Equal(room.RoomId, w.Room(home, node)!.RoomId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidatedHomeRoomCancelsPollingInsteadOfWaitingForTheOriginalSearchTimeout(bool reentered)
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            mm.DeadSeatReports = true;
            mm.CrossRoomReleaseReentries = 3;
        }
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: Tweak);
        var b = w.Add("b", 202, crossAfter: 0, mmTweak: Tweak);
        w.Start();
        var entries = new[] { (Server: a, Entry: w.Enter(a, 23)), (Server: a, Entry: w.Enter(a, 23)),
            (Server: b, Entry: w.Enter(b, 23)), (Server: b, Entry: w.Enter(b, 23)) };
        await w.Pump(5);
        var host = Assert.Single(w.Servers, s => s.Mm.FedCounters().Committed == 1);
        var home = w.Servers.Single(s => s != host);
        var local = entries.Where(e => e.Server == home).ToArray();
        var room = Assert.IsType<Matchmaker.Room>(w.Room(home, local[0].Entry.Node));
        foreach (var e in entries) Assert.Equal(room.RoomId, w.Room(e.Server, e.Entry.Node)!.RoomId);
        w.Offset += 24;
        if (reentered)
        {
            local[0].Entry.E.ApplyId++;
            Assert.Equal(ErrorCode.Success, home.Mm.Entry(local[0].Entry.E, w.Now()));
            Assert.Equal(room.RoomId, w.Room(home, local[0].Entry.Node)!.RoomId);
        }
        var hostEntry = entries.First(e => e.Server == host);
        var hostRoom = Assert.IsType<Matchmaker.Room>(w.Room(host, hostEntry.Entry.Node));
        Dead(host.Mm, hostRoom, local[0].Entry.Node, hostEntry.Entry.Node, w.Now());
        await w.Pump(3);

        foreach (var e in local)
        {
            var poll = home.Mm.Check(e.Entry.Node, w.Now());
            Assert.Equal(ErrorCode.MatchCanceled, poll.Code);
            Assert.Null(poll.Room);
            Assert.Equal(ErrorCode.MatchCanceled, home.Mm.Check(e.Entry.Node, w.Now()).Code);
        }
        local[0].Entry.E.ApplyId++;
        Assert.Equal(ErrorCode.Success, home.Mm.Entry(local[0].Entry.E, w.Now()));
        var ticket = Assert.Single(home.Mm.ExportTickets(w.Now() + 1), t => Node(t) == local[0].Entry.Node);
        Assert.InRange(ticket.SearchAge!.Value, 0, 1);
        Assert.NotEqual(room.RoomId, home.Mm.Check(local[0].Entry.Node, w.Now()).Room?.RoomId);
    }

    [Fact]
    public void InvalidatedLocalRoomAlsoCancelsAnAlreadyFetchedSeat()
    {
        var mm = New();
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 140);
        var poll = mm.Check(12, 141);
        Assert.Equal(ErrorCode.MatchCanceled, poll.Code);
        Assert.Null(poll.Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(12, 142).Code);
    }

    [Fact]
    public void BattleThatRecoversAndReportsAResultRetractsItsProvisionalFailureAndRetryCredit()
    {
        var mm = New();
        mm.FailedPairThreshold = 1;
        var es = Enumerable.Range(10, 4).Select(n => Entry((uint)n)).ToArray();
        var room = Form(mm, es, 130);
        Dead(mm, room, 10, 11, 140);
        var pk = Matchmaker.SeatPilotKey(room.RoomId, es[0].Myplayer.BanapassportAmId);
        Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 250));
        mm.Entry(Entry(10, 2), 251);
        var ticket = Assert.Single(mm.ExportTickets(252));
        Assert.Empty(ticket.FailedPairs);
        Assert.InRange(ticket.Waited, 0, 2);
    }
}
