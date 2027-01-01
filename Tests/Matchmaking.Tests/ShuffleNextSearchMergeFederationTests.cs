using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// ShuffleNextSearchMerge across federated matchmakers: two Mix solos on different servers may
// form a 2-human room. A 4-human room still wins. An in-session 2-human room holds later solos.
// Connection-filter rules stay in force.
public class ShuffleNextSearchMergeFederationTests
{
    private const uint Mix = 23, OneOnOne = 20;

    private static PlayerConn Wired(int bars = 5, ConnPref pref = ConnPref.Anyone, bool noWiden = false) =>
        new(LinkKind.Wired, pref) { Bars = bars, RttMs = 20, NoWiden = noWiden };

    private static PlayerConn Wifi() =>
        new(LinkKind.Wifi, ConnPref.Anyone) { Bars = 4, RttMs = 30 };

    private static void EnableMixOneVOne(Matchmaker mm)
    {
        mm.FillAfter = 3;
        mm.AllowPartial = true;
        mm.MaxFillWait = 3;
        mm.NoCpuPartner = true;
        mm.ShuffleHoldForMerge = true;
        mm.ShuffleNextSearchMerge = true;
        mm.MinimizeHumanWait = true;
        mm.QualityFallback = false;
        mm.MixCrossDiscoverSeconds = 30;
    }

    private static (FedWorld W, FedServer La, FedServer Fr) Two(Action<Matchmaker>? extra = null)
    {
        var w = new FedWorld();
        void Tweak(Matchmaker mm)
        {
            EnableMixOneVOne(mm);
            extra?.Invoke(mm);
        }
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: Tweak);
        var fr = w.Add("fr", 202, crossAfter: 0, mmTweak: Tweak);
        w.Start();
        return (w, la, fr);
    }

    private static void AssertTwoHumans(Matchmaker.Room r)
    {
        Assert.Equal(2, r.Humans);
        Assert.Equal(2, r.Clients.Count);
        Assert.All(r.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(1, r.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(1, r.Clients.Count(c => c.GroupId == 1));
        Assert.DoesNotContain(r.Clients, c => c.Client.PcbSerial == Matchmaker.NpcSerial);
    }

    private static void AssertFourHumans(Matchmaker.Room r)
    {
        Assert.Equal(4, r.Humans);
        Assert.Equal(4, r.Clients.Count);
        Assert.All(r.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Winners_on_different_homes_keep_both_seats_before_a_local_full_room(int players)
    {
        var (w, la, fr) = Two(mm =>
        {
            mm.ShuffleNextSearchMerge = false;
            mm.MixCompletedMatchPriority = true;
        });
        var original = new[]
        {
            (Home: la, Seat: w.Enter(la, Mix, Wired())),
            (Home: fr, Seat: w.Enter(fr, Mix, Wired())),
            (Home: fr, Seat: w.Enter(fr, Mix, Wired())),
            (Home: fr, Seat: w.Enter(fr, Mix, Wired())),
        };
        await w.Pump(8);
        var first = w.Room(la, original[0].Seat.Node)!;
        AssertFourHumans(first);
        foreach (var p in original) Assert.Equal(first.RoomId, w.Room(p.Home, p.Seat.Node)!.RoomId);
        var winnerGroup = first.Clients.Single(c => c.Client.NodeId == original[0].Seat.Node).GroupId;
        var winners = first.Clients.Where(c => c.GroupId == winnerGroup).Select(c => c.Client.NodeId).ToHashSet();
        w.Offset += 200;
        foreach (var home in new[] { la, fr }) home.Mm.NetcodeProfileOf = am => "n1-" + am.ToString("x16");
        var waiting = Enumerable.Range(0, players - 4).Select(i =>
        {
            var home = i == 0 ? la : fr;
            return (Home: home, Seat: w.Enter(home, Mix, Wired(), waited: 80));
        }).ToArray();
        var pk = Matchmaker.SeatPilotKey(first.RoomId, original[0].Seat.Am);
        Assert.True(la.Mm.NoteRoomReport(first.RoomId, pk, new System.Text.Json.Nodes.JsonObject
            { ["pk"] = pk, ["suitId"] = 1, ["win"] = true }, w.Now()));
        await w.Pump(6);
        foreach (var p in original.OrderBy(p => winners.Contains(p.Seat.Node) ? 1 : 0))
            p.Home.Mm.Entry(Reentry(p.Seat), w.Now());
        await w.Pump(4);
        Assert.Equal(2, new[] { la, fr }.SelectMany(h => h.Mm.ExportTickets(w.Now()))
            .Count(t => t.WinnerRoom == first.RoomId));
        var searches = original.Concat(waiting).ToArray();
        foreach (var home in new[] { la, fr })
        {
            foreach (var ticket in home.Mm.ExportTickets(w.Now()))
                (home == la ? fr : la).Mm.ForgetRemote(home.Key.ServerId, ticket.TicketId);
            home.Mm.NetcodeProfileOf = null;
        }
        foreach (var p in searches) p.Home.Mm.Cancel(p.Seat.Node, w.Now(), applyId: p.Seat.E.ApplyId == 1 &&
            original.Any(o => o.Seat.Node == p.Seat.Node) ? 2u : 1u);
        foreach (var p in searches.OrderBy(p => winners.Contains(p.Seat.Node) ? 0 : 1))
        {
            var reentry = Reentry(p.Seat);
            reentry.ApplyId = 3;
            p.Home.Mm.Entry(reentry, w.Now());
        }
        w.Offset += 2;
        await w.Pump(10);
        var second = w.Room(la, original[0].Seat.Node)!;
        Assert.NotNull(second);
        AssertFourHumans(second);
        Assert.NotEqual(first.RoomId, second.RoomId);
        Assert.All(winners, node => Assert.Contains(second.Clients, c => c.Client.NodeId == node));
        Assert.All(waiting, p => Assert.Contains(second.Clients, c => c.Client.NodeId == p.Seat.Node));
        Assert.Equal(second.RoomId, w.Room(fr, original.Single(p => p.Home == fr && winners.Contains(p.Seat.Node)).Seat.Node)!.RoomId);
    }

    [Fact]
    public async Task Recall_reserves_waiters_split_between_homes_before_interrupting_the_local_pair()
    {
        var (w, la, fr) = Two(mm => mm.ShuffleInSessionRecall = true);
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(la, Mix, Wired());
        await w.Pump(4);
        w.Offset += 31;
        await w.Pump(6);
        var first = w.Room(la, a.Node)!;
        AssertTwoHumans(first);
        Assert.Equal(first.RoomId, w.Room(la, b.Node)!.RoomId);
        var c = w.Enter(la, Mix, Wired());
        var d = w.Enter(fr, Mix, Wired());
        await w.Pump(8);
        Assert.NotNull(la.Mm.ShuffleRecallFor(a.Am, w.Now()));
        Assert.NotNull(la.Mm.ShuffleRecallFor(b.Am, w.Now()));
        var e = w.Enter(fr, Mix, Wired());
        var f = w.Enter(fr, Mix, Wired());
        await w.Pump(4);
        Assert.Null(w.Room(la, c.Node));
        Assert.Null(w.Room(fr, d.Node));
        la.Mm.Entry(Reentry(a), w.Now());
        la.Mm.Entry(Reentry(b), w.Now());
        await w.Pump(8);
        var merged = w.Room(la, a.Node)!;
        AssertFourHumans(merged);
        Assert.Equal(new[] { a.Node, b.Node, c.Node, d.Node }.Order(),
            merged.Clients.Select(x => x.Client.NodeId).Order());
        Assert.Equal(merged.RoomId, w.Room(fr, d.Node)!.RoomId);
    }

    [Fact]
    public async Task Foreign_member_leaving_releases_a_stale_local_1v1_after_thirty_seconds()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(fr, Mix, Wired());
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(6);
        var first = w.Room(la, a.Node)!;
        Assert.Equal(first.RoomId, w.Room(fr, b.Node)!.RoomId);
        fr.Mm.Cancel(b.Node, w.Now(), applyId: b.E.ApplyId);
        await w.Pump(3);
        Assert.True(la.Mm.LocalMixOneVOneInSession(w.Now()));
        w.Offset += 31;
        await w.Pump(3);
        Assert.False(la.Mm.LocalMixOneVOneInSession(w.Now()));
        Assert.Null(w.Room(la, a.Node));
    }

    [Fact]
    public async Task Two_mix_solos_on_different_servers_form_a_2_human_room()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(fr, Mix, Wired());
        await w.Pump(6);
        Assert.Null(w.Room(la, a.Node));   // discovery window: a 4-human room can still arrive
        w.Offset += 31;
        await w.Pump(6);
        var ra = w.Room(la, a.Node);
        var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra);
        Assert.NotNull(rb);
        Assert.Equal(ra!.RoomId, rb!.RoomId);
        AssertTwoHumans(ra);
        Assert.Equal(ra.Clients.Select(c => (c.GroupId, c.Client.NodeId)),
            rb.Clients.Select(c => (c.GroupId, c.Client.NodeId)));
    }

    [Fact]
    public async Task Four_compatible_humans_across_servers_still_form_a_2v2()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, crossAfter: 0, mmTweak: EnableMixOneVOne);
        var fr = w.Add("fr", 202, crossAfter: 0, mmTweak: EnableMixOneVOne);
        var tp = w.Add("tp", 303, crossAfter: 0, mmTweak: EnableMixOneVOne);
        var va = w.Add("va", 404, crossAfter: 0, mmTweak: EnableMixOneVOne);
        w.Start();
        var units = new[]
        {
            (la, w.Enter(la, Mix, Wired())),
            (fr, w.Enter(fr, Mix, Wired())),
            (tp, w.Enter(tp, Mix, Wired())),
            (va, w.Enter(va, Mix, Wired())),
        };
        await w.Pump(8);
        var rooms = units.Select(u => w.Room(u.Item1, u.Item2.Node)).ToList();
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        AssertFourHumans(rooms[0]!);
    }

    [Fact]
    public async Task In_session_2_human_mix_room_does_not_start_a_second_cross_server_1v1()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(fr, Mix, Wired());
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(6);
        var first = w.Room(la, a.Node);
        Assert.NotNull(first);
        AssertTwoHumans(first!);
        Assert.Equal(first!.RoomId, w.Room(fr, b.Node)!.RoomId);
        await w.Pump(2);   // ticket batches carry the in-session flag

        var c = w.Enter(la, Mix, Wired(), waited: 5);
        var d = w.Enter(fr, Mix, Wired(), waited: 5);
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(4);
        Assert.Null(w.Room(la, c.Node));
        Assert.Null(w.Room(fr, d.Node));
        Assert.Equal(2, first.Humans);
        Assert.Contains(la.Log.Concat(fr.Log), l => l.Contains("already in session"));

        // First pair searches again: the held solos join them in one 2v2, including across servers.
        la.Mm.Entry(Reentry(a), w.Now());
        fr.Mm.Entry(Reentry(b), w.Now());
        await w.Pump(8);
        var merged = w.Room(la, a.Node);
        Assert.NotNull(merged);
        AssertFourHumans(merged!);
        Assert.NotEqual(first.RoomId, merged!.RoomId);
        Assert.Equal(merged.RoomId, w.Room(fr, b.Node)!.RoomId);
        Assert.Equal(merged.RoomId, w.Room(la, c.Node)!.RoomId);
        Assert.Equal(merged.RoomId, w.Room(fr, d.Node)!.RoomId);
    }

    [Fact]
    public async Task Four_human_room_with_two_local_members_is_not_recalled_for_later_solos()
    {
        var (w, la, fr) = Two(mm => mm.ShuffleInSessionRecall = true);
        var members = new[]
        {
            (la, w.Enter(la, Mix, Wired(), waited: 0)),
            (la, w.Enter(la, Mix, Wired(), waited: 0)),
            (fr, w.Enter(fr, Mix, Wired(), waited: 0)),
            (fr, w.Enter(fr, Mix, Wired(), waited: 0)),
        };
        await w.Pump(8);
        var first = w.Room(la, members[0].Item2.Node);
        Assert.NotNull(first);
        AssertFourHumans(first!);
        foreach (var (home, member) in members)
            Assert.Equal(first!.RoomId, w.Room(home, member.Node)!.RoomId);

        w.Enter(la, Mix, Wired(), waited: 0);
        w.Enter(la, Mix, Wired(), waited: 0);
        await w.Pump(4);

        foreach (var (home, member) in members)
        {
            Assert.Null(home.Mm.ShuffleRecallFor(member.Am, w.Now()));
            Assert.Equal(first!.RoomId, w.Room(home, member.Node)!.RoomId);
        }
        Assert.DoesNotContain(la.Log.Concat(fr.Log), l => l.StartsWith("SHUFFLE recall"));
    }

    [Fact]
    public async Task Two_human_cross_server_room_can_recall_its_single_local_member()
    {
        var (w, la, fr) = Two(mm => mm.ShuffleInSessionRecall = true);
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(fr, Mix, Wired());
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(6);
        var first = w.Room(la, a.Node);
        Assert.NotNull(first);
        AssertTwoHumans(first!);
        Assert.Equal(first!.RoomId, w.Room(fr, b.Node)!.RoomId);

        var c = w.Enter(la, Mix, Wired(), waited: 0);
        var d = w.Enter(la, Mix, Wired(), waited: 0);
        Assert.Null(w.Room(la, c.Node));
        Assert.Null(w.Room(la, d.Node));

        var recall = la.Mm.ShuffleRecallFor(a.Am, w.Now());
        Assert.NotNull(recall);
        Assert.Equal(first.RoomId, recall!.RoomId);
        Assert.Equal(Matchmaker.ShuffleRecallAction, recall.Action);
        Assert.Null(la.Mm.ShuffleRecallFor(c.Am, w.Now()));
        Assert.Null(la.Mm.ShuffleRecallFor(d.Am, w.Now()));
    }

    [Fact]
    public async Task Connection_filter_still_keeps_wired_only_and_wifi_apart()
    {
        var (w, la, fr) = Two();
        var strict = Wired(pref: ConnPref.WiredOnly, noWiden: true) with { StrictWired = true };
        var a = w.Enter(la, Mix, strict);
        var b = w.Enter(fr, Mix, Wifi());
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
        w.Offset += 300;
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(fr, b.Node));
    }

    [Fact]
    public async Task Three_waiting_mix_humans_across_servers_keep_waiting_for_four()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, Mix, Wired());
        var b = w.Enter(la, Mix, Wired());
        var c = w.Enter(fr, Mix, Wired());
        await w.Pump(6);
        w.Offset += 31;
        await w.Pump(4);
        Assert.Null(w.Room(la, a.Node));
        Assert.Null(w.Room(la, b.Node));
        Assert.Null(w.Room(fr, c.Node));
    }

    [Fact]
    public async Task Event_1on1_across_servers_is_unchanged()
    {
        var (w, la, fr) = Two();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(6);
        var ra = w.Room(la, a.Node);
        Assert.NotNull(ra);
        Assert.Equal(2, ra!.Clients.Count);
        Assert.Equal(ra.RoomId, w.Room(fr, b.Node)!.RoomId);
        Assert.All(ra.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
    }

    private static nue.protocol.mms.Request.EntryMatching Reentry(
        (uint Node, uint Am, nue.protocol.mms.Request.EntryMatching E) u)
    {
        var e = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 2, Myclient = u.E.Myclient, MatchingTimeout = 600, Myplayer = u.E.Myplayer, World = u.E.World,
        };
        return e;
    }
}
