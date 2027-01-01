using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// ShuffleNextSearchMerge (Mix world 23): two solos may start a 2-human room. While that room
// is in session, two later solos are held instead of starting a second 1v1. After the first
// pair re-enters, those four humans get one 2v2. A fetched room is never modified. Default off.
public class ShuffleNextSearchMergeTests
{
    private uint _node = 71000;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"S{node}", LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private Request.EntryMatching Entry(uint world = 23, uint apply = 1, uint? node = null)
    {
        var me = node ?? (_node += 2);
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker New(bool nextSearch = true, bool noCpu = true, bool shuffleHold = true,
        double cooldown = 0, List<string>? log = null, bool recall = false) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = noCpu, ShuffleHoldForMerge = shuffleHold, ShuffleNextSearchMerge = nextSearch,
            ShuffleInSessionRecall = recall, RematchCooldownSeconds = cooldown, Log = log == null ? null : log.Add,
        };

    private static Matchmaker.Room? RoomAt(Matchmaker mm, Request.EntryMatching e, double t) =>
        mm.Check(e.Myclient.NodeId, t).Room;

    private static void Fetch(Matchmaker mm, Matchmaker.Room room, double t)
    {
        foreach (var c in room.Clients.Where(x => Matchmaker.Unit.IsHuman(x.Client)))
            Assert.Same(room, mm.Check(c.Client.NodeId, t).Room);
    }

    private static void AssertFourHumans(Matchmaker.Room r)
    {
        Assert.Equal(4, r.Clients.Count);
        Assert.Equal(4, r.Humans);
        Assert.All(r.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(2, r.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(2, r.Clients.Count(c => c.GroupId == 1));
    }

    private static void AssertTwoHumans(Matchmaker.Room r)
    {
        Assert.Equal(2, r.Humans);
        Assert.Equal(2, r.Clients.Count);
        Assert.All(r.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(1, r.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(1, r.Clients.Count(c => c.GroupId == 1));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Completed_full_Mix_winners_stay_and_remaining_seats_go_to_oldest_waiters(int players)
    {
        var mm = New(nextSearch: false);
        mm.MixCompletedMatchPriority = true;
        var recent = new[] { Entry(), Entry(), Entry(), Entry() };
        foreach (var e in recent) mm.Entry(e, 0);
        var first = RoomAt(mm, recent[0], 0)!;
        Fetch(mm, first, 0);
        var winners = first.Clients.Where(c => c.GroupId == 0).Select(c => c.Client.NodeId).ToHashSet();
        var waiting = Enumerable.Range(0, players - 4).Select(_ => Entry()).ToArray();
        mm.NetcodeProfileOf = am => "n1-" + am.ToString("x16");
        foreach (var e in waiting) mm.Entry(e, 80);
        var pk = Matchmaker.SeatPilotKey(first.RoomId, winners.First());
        Assert.True(mm.NoteRoomReport(first.RoomId, pk, new System.Text.Json.Nodes.JsonObject
            { ["pk"] = pk, ["suitId"] = 1, ["win"] = true }, 100));
        foreach (var e in recent.OrderBy(e => winners.Contains(e.Myclient.NodeId) ? 1 : 0))
            mm.Entry(Entry(apply: 2, node: e.Myclient.NodeId), 101);
        mm.NetcodeProfileOf = null;
        var second = RoomAt(mm, recent[0], 102) ?? RoomAt(mm, waiting[0], 102)!;
        AssertFourHumans(second);
        Assert.All(winners, n => Assert.Contains(second.Clients, c => c.Client.NodeId == n));
        Assert.All(waiting, e => Assert.Contains(second.Clients, c => c.Client.NodeId == e.Myclient.NodeId));
        Assert.Equal(6 - players, second.Clients.Count(c => !winners.Contains(c.Client.NodeId) &&
            recent.Any(e => e.Myclient.NodeId == c.Client.NodeId)));
        mm.FedEnabled = true; mm.FedSelfId = "home"; mm.CrossAfterSeconds = 0;
        Fetch(mm, second, 102);
        foreach (var e in recent.Where(e => winners.Contains(e.Myclient.NodeId)))
            mm.Entry(Entry(apply: 3, node: e.Myclient.NodeId), 103);
        Assert.All(mm.ExportTickets(104), t => Assert.Equal(0u, t.WinnerRoom));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("draw")]
    [InlineData("conflict")]
    [InlineData("drop")]
    public void Missing_draw_conflicting_or_dropped_Mix_result_uses_longest_wait_only(string result)
    {
        var mm = New(nextSearch: false);
        mm.MixCompletedMatchPriority = true;
        var recent = new[] { Entry(), Entry(), Entry(), Entry() };
        foreach (var e in recent) mm.Entry(e, 0);
        var first = RoomAt(mm, recent[0], 0)!;
        Fetch(mm, first, 0);
        mm.FedEnabled = true; mm.FedSelfId = "home"; mm.CrossAfterSeconds = 0;
        mm.NetcodeProfileOf = am => "n1-" + am.ToString("x16");
        foreach (var c in first.Clients)
        {
            var pk = Matchmaker.SeatPilotKey(first.RoomId, c.Client.NodeId);
            var report = new System.Text.Json.Nodes.JsonObject { ["pk"] = pk, ["suitId"] = 1 };
            if (result != "missing") report["win"] = result == "conflict" || result == "drop" && c.GroupId == 0;
            Assert.True(mm.NoteRoomReport(first.RoomId, pk, report, 100));
        }
        if (result == "drop")
        {
            var pk = Matchmaker.SeatPilotKey(first.RoomId, recent[0].Myclient.NodeId);
            Assert.True(mm.NoteRoomDrop(first.RoomId, Array.Empty<string>(), pk, 100));
        }
        foreach (var e in recent) mm.Entry(Entry(apply: 2, node: e.Myclient.NodeId), 101);
        Assert.All(mm.ExportTickets(102), t => Assert.Equal(0u, t.WinnerRoom));
    }

    [Fact]
    public void Config_default_is_off_and_live_holds_stay_on()
    {
        Assert.False(new Matchmaker(3, true, 15, 1).ShuffleNextSearchMerge);
        Assert.False(new Matchmaker(3, true, 15, 1).ShuffleInSessionRecall);
        var cfg = new ServerInfinite.Models.Config.OnlineMatchingConfigurations();
        Assert.False(cfg.ShuffleNextSearchMerge);
        Assert.False(cfg.ShuffleInSessionRecall);
        Assert.True(cfg.NoCpuPartner);
        Assert.True(cfg.ShuffleHoldForMerge);
        Assert.False(cfg.CrossWorldTeamRooms);

        var shipped = File.ReadAllText(Path.Combine(RepoRoot(), "Server-Infinite", "Configurations", "server.json"));
        Assert.Contains("\"ShuffleNextSearchMerge\": false", shipped);
        Assert.Contains("\"ShuffleInSessionRecall\": false", shipped);
        Assert.DoesNotContain("\"ShuffleNextSearchMerge\": true", shipped);
        Assert.DoesNotContain("\"ShuffleInSessionRecall\": true", shipped);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Server-Infinite", "Configurations", "server.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repo root with Server-Infinite/Configurations/server.json");
    }

    [Fact]
    public void Off_keeps_two_mix_solos_holding_for_four_humans()
    {
        var mm = New(nextSearch: false);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(RoomAt(mm, a, 30));
        Assert.Null(RoomAt(mm, b, 30));
    }

    [Fact]
    public void Two_solos_start_a_2_human_mix_room_when_enabled()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(RoomAt(mm, a, 2));
        var room = RoomAt(mm, a, 5);
        Assert.NotNull(room);
        AssertTwoHumans(room!);
        Assert.Same(room, RoomAt(mm, b, 5));
    }

    [Fact]
    public void Four_humans_already_waiting_still_get_a_4_human_room()
    {
        var mm = New();
        var es = new[] { Entry(), Entry(), Entry(), Entry() };
        foreach (var e in es) mm.Entry(e, 0);
        var room = RoomAt(mm, es[0], 0);
        Assert.NotNull(room);
        AssertFourHumans(room!);
        foreach (var e in es.Skip(1)) Assert.Same(room, RoomAt(mm, e, 0));
    }

    [Fact]
    public void After_a_2_human_room_the_two_plus_two_other_searchers_get_one_4_human_room()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        AssertTwoHumans(first!);
        Fetch(mm, first!, 5);

        var c = Entry(); var d = Entry();
        mm.Entry(c, 180); mm.Entry(d, 180.2);
        Assert.Null(RoomAt(mm, c, 180.4));
        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 180.5);
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 180.6);
        var merged = mm.Check(a.Myclient.NodeId, 180.7).Room;
        Assert.NotNull(merged);
        AssertFourHumans(merged!);
        Assert.NotEqual(first!.RoomId, merged.RoomId);
        Assert.Same(merged, mm.Check(b.Myclient.NodeId, 180.7).Room);
        Assert.Same(merged, RoomAt(mm, c, 180.7));
        Assert.Same(merged, RoomAt(mm, d, 180.7));
        AssertTwoHumans(first);
    }

    [Fact]
    public void After_a_2_human_room_the_two_alone_can_get_another_2_human_room()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        Fetch(mm, first!, 5);

        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 180);
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 181);
        var again = mm.Check(a.Myclient.NodeId, 185).Room;
        Assert.NotNull(again);
        AssertTwoHumans(again!);
        Assert.NotEqual(first!.RoomId, again.RoomId);
        Assert.Same(again, mm.Check(b.Myclient.NodeId, 185).Room);
    }

    [Fact]
    public void A_room_already_returned_is_not_modified()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        AssertTwoHumans(first!);
        Fetch(mm, first!, 5);
        var firstIds = first!.Clients.Select(c => c.Client.NodeId).OrderBy(n => n).ToArray();

        var c = Entry(); var d = Entry();
        mm.Entry(c, 6); mm.Entry(d, 7);
        Assert.Null(RoomAt(mm, c, 12));
        Assert.Null(RoomAt(mm, d, 12));
        Assert.Equal(2, first.Humans);
        Assert.Equal(2, first.Clients.Count);
        Assert.Equal(firstIds, first.Clients.Select(x => x.Client.NodeId).OrderBy(n => n).ToArray());
        Assert.Same(first, mm.Check(a.Myclient.NodeId, 12).Room);
    }

    [Fact]
    public void Two_more_solos_during_an_in_session_1v1_are_not_given_a_second_2_human_room()
    {
        var log = new List<string>();
        var mm = New(log: log);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        AssertTwoHumans(first!);
        Fetch(mm, first!, 5);

        // Morning local-test shape: two more Mix solos enter while the first 1v1 is underway.
        var c = Entry(); var d = Entry();
        mm.Entry(c, 83); mm.Entry(d, 83.2);
        foreach (var t in new[] { 83.5, 87.0, 90.0, 120.0 })
        {
            Assert.Null(RoomAt(mm, c, t));
            Assert.Null(RoomAt(mm, d, t));
        }
        Assert.Equal(2, first!.Humans);
        Assert.Equal(2, first.Clients.Count);
        Assert.Contains(log, l => l.StartsWith("SHUFFLE next-search") && l.Contains("already in session"));
        Assert.DoesNotContain(log, l => l.StartsWith("MATCH") && l.Contains($"S[{c.Myclient.NodeId}]"));
    }

    [Fact]
    public void Held_later_pair_joins_the_in_session_pair_in_a_2v2_after_that_pair_reenters()
    {
        var mm = New();
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        Fetch(mm, first!, 5);

        var c = Entry(); var d = Entry();
        mm.Entry(c, 83); mm.Entry(d, 83.2);
        Assert.Null(RoomAt(mm, c, 90));

        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 160);
        Assert.Null(RoomAt(mm, c, 161));
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 162);
        var merged = mm.Check(a.Myclient.NodeId, 162.2).Room;
        Assert.NotNull(merged);
        AssertFourHumans(merged!);
        Assert.NotEqual(first!.RoomId, merged.RoomId);
        Assert.Same(merged, RoomAt(mm, c, 162.2));
        Assert.Same(merged, RoomAt(mm, d, 162.2));
        AssertTwoHumans(first);
    }

    [Fact]
    public void Unfetched_2_human_room_is_replaced_by_a_2v2_when_two_more_solos_enter()
    {
        var mm = New();
        var a = Entry();
        mm.Entry(a, 0);
        var b = Entry();
        mm.Entry(b, 5);   // fill is ready, so the 2-human room is made here and not yet fetched
        var c = Entry(); var d = Entry();
        mm.Entry(c, 5.1); mm.Entry(d, 5.2);
        var room = RoomAt(mm, a, 5.3);
        Assert.NotNull(room);
        AssertFourHumans(room!);
        Assert.Same(room, RoomAt(mm, b, 5.3));
        Assert.Same(room, RoomAt(mm, c, 5.3));
        Assert.Same(room, RoomAt(mm, d, 5.3));
    }

    [Fact]
    public void Three_waiting_mix_solos_do_not_form_a_2v1()
    {
        var mm = New();
        var a = Entry(); var b = Entry(); var c = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1); mm.Entry(c, 2);
        Assert.Null(RoomAt(mm, a, 10));
        Assert.Null(RoomAt(mm, b, 10));
        Assert.Null(RoomAt(mm, c, 10));
        var d = Entry();
        mm.Entry(d, 11);
        AssertFourHumans(RoomAt(mm, a, 11)!);
    }

    [Fact]
    public void Class_solo_and_free_mixed_are_unchanged()
    {
        var mm = New();
        var a = Entry(13); var b = Entry(13);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(RoomAt(mm, a, 10));

        var c = Entry(25); var d = Entry(25);
        mm.Entry(c, 0); mm.Entry(d, 1);
        Assert.Null(RoomAt(mm, c, 10));
    }

    [Fact]
    public void Rematch_cooldown_is_unchanged_and_does_not_split_a_waiting_four()
    {
        // Cooldown still keeps the same two cabinets apart until 30 s after the first re-entry.
        // While four humans are waiting, the fill timer does not split them into short rooms.
        var log = new List<string>();
        var mm = New(cooldown: 30, log: log);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        Fetch(mm, first!, 5);

        var c = Entry(); var d = Entry();
        mm.Entry(c, 180); mm.Entry(d, 180.2);
        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 180.5);
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 180.6);
        Assert.Null(mm.Check(a.Myclient.NodeId, 181).Room);
        Assert.Null(RoomAt(mm, c, 185));
        Assert.Contains(log, l => l.StartsWith("REMATCH-COOLDOWN defer"));
        var merged = mm.Check(a.Myclient.NodeId, 210.6).Room;
        Assert.NotNull(merged);
        AssertFourHumans(merged!);
    }

    [Fact]
    public void Full_mix_room_prioritizes_players_since_their_last_completed_2v2()
    {
        var mm = New();
        mm.MixCompletedMatchPriority = true;
        var recent = new[] { Entry(), Entry(), Entry(), Entry() };
        foreach (var e in recent) mm.Entry(e, 0);
        var first = RoomAt(mm, recent[0], 0)!;
        Fetch(mm, first, 0);
        var waiting = new[] { Entry(), Entry() };
        mm.NetcodeProfileOf = am => "n1-" + am.ToString("x16");
        foreach (var e in waiting) mm.Entry(e, 80);
        var pk = Matchmaker.SeatPilotKey(first.RoomId, recent[0].Myplayer.BanapassportAmId);
        Assert.True(mm.NoteRoomReport(first.RoomId, pk,
            new System.Text.Json.Nodes.JsonObject { ["pk"] = pk, ["suitId"] = 1 }, 100));
        foreach (var e in recent.Take(3)) mm.Entry(Entry(apply: 2, node: e.Myclient.NodeId), 101);
        foreach (var e in waiting) mm.Cancel(e.Myclient.NodeId, 102, applyId: 1);
        foreach (var e in waiting) mm.Entry(Entry(apply: 2, node: e.Myclient.NodeId), 103);
        mm.NetcodeProfileOf = null;
        var room = RoomAt(mm, recent[0], 104)!;
        AssertFourHumans(room);
        Assert.All(waiting, e => Assert.Contains(room.Clients, c => c.Client.NodeId == e.Myclient.NodeId));
    }

    [Fact]
    public void Two_human_room_does_not_reset_completed_match_priority_and_credit_is_bounded()
    {
        var mm = New();
        mm.MixCompletedMatchPriority = true;
        mm.FedEnabled = true;
        mm.FedSelfId = "home";
        mm.CrossAfterSeconds = 0;
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5)!;
        Fetch(mm, first, 5);
        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 40);
        var ticket = Assert.Single(mm.ExportTickets(41));
        Assert.Equal(41, ticket.Waited);
        Assert.Equal(1, ticket.SearchAge);
        mm.Cancel(a.Myclient.NodeId, 42, applyId: 2);
        mm.Entry(Entry(apply: 3, node: a.Myclient.NodeId), 1000);
        Assert.Equal(900, Assert.Single(mm.ExportTickets(1001)).Waited);
    }

    [Fact]
    public void Recall_keeps_its_waiting_solos_for_the_returning_pair()
    {
        var mm = New(recall: true);
        mm.MinimizeHumanWait = true;
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5)!;
        Fetch(mm, first, 5);
        var c = Entry(); var d = Entry(); var e = Entry(); var f = Entry();
        mm.Entry(c, 83); mm.Entry(d, 83.2);
        Assert.NotNull(mm.ShuffleRecallFor((uint)a.Myplayer.BanapassportAmId, 84));
        mm.Entry(e, 84); mm.Entry(f, 84.1);
        Assert.Null(RoomAt(mm, c, 85));
        Assert.Null(RoomAt(mm, d, 85));

        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 86);
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 87);
        var merged = RoomAt(mm, a, 87.1)!;
        AssertFourHumans(merged);
        Assert.Equal(new[] { a, b, c, d }.Select(x => x.Myclient.NodeId).Order(),
            merged.Clients.Select(x => x.Client.NodeId).Order());
    }

    [Fact]
    public void Recall_hold_expires_when_the_pair_does_not_return()
    {
        var mm = New(recall: true);
        mm.MinimizeHumanWait = true;
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        Fetch(mm, RoomAt(mm, a, 5)!, 5);
        var c = Entry(); var d = Entry(); var e = Entry(); var f = Entry();
        mm.Entry(c, 83); mm.Entry(d, 83.2);
        mm.Entry(e, 84); mm.Entry(f, 84.1);
        Assert.Null(RoomAt(mm, c, 85));
        AssertFourHumans(RoomAt(mm, c, 114)!);
    }

    [Fact]
    public void Recall_off_does_not_signal_the_in_session_pair()
    {
        var mm = New(recall: false);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Fetch(mm, first!, 5);
        mm.Entry(Entry(), 83); mm.Entry(Entry(), 83.2);
        mm.Check(a.Myclient.NodeId, 84);
        Assert.Null(mm.ShuffleRecallFor((uint)a.Myplayer.BanapassportAmId, 84));
    }

    [Fact]
    public void Recall_on_signals_the_in_session_pair_and_forms_a_2v2_after_they_reenter()
    {
        var log = new List<string>();
        var mm = New(log: log, recall: true);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        Fetch(mm, first!, 5);

        var c = Entry(); var d = Entry();
        mm.Entry(c, 83); mm.Entry(d, 83.2);
        Assert.Null(RoomAt(mm, c, 84));
        var ra = mm.ShuffleRecallFor((uint)a.Myplayer.BanapassportAmId, 84);
        var rb = mm.ShuffleRecallFor((uint)b.Myplayer.BanapassportAmId, 84);
        Assert.NotNull(ra);
        Assert.NotNull(rb);
        Assert.Equal(first!.RoomId, ra!.RoomId);
        Assert.Equal("leave-room-and-search", ra.Action);
        Assert.Equal(23u, ra.World);
        Assert.Equal("mix-merge", ra.Reason);
        Assert.Null(mm.ShuffleRecallFor((uint)c.Myplayer.BanapassportAmId, 84));
        Assert.Contains(log, l => l.StartsWith("SHUFFLE recall") && l.Contains("leave the room and search again"));
        Assert.Equal(2, first.Humans);

        mm.Entry(Entry(apply: 2, node: a.Myclient.NodeId), 90);
        Assert.Null(RoomAt(mm, c, 90.2));
        mm.Entry(Entry(apply: 2, node: b.Myclient.NodeId), 90.4);
        var merged = mm.Check(a.Myclient.NodeId, 90.6).Room;
        Assert.NotNull(merged);
        AssertFourHumans(merged!);
        Assert.NotEqual(first.RoomId, merged.RoomId);
        Assert.Same(merged, RoomAt(mm, c, 90.6));
        Assert.Same(merged, RoomAt(mm, d, 90.6));
        Assert.Null(mm.ShuffleRecallFor((uint)a.Myplayer.BanapassportAmId, 90.6));
        Assert.Contains(log, l => l.Contains("both in-session cabinets are searching again"));
    }

    [Fact]
    public void Relay_shuffle_recall_payload_is_room_world_and_action()
    {
        var payload = ServerInfinite.RelayFallback.RelayWire.ShuffleRecallPayload(1798382371, 23, 1);
        Assert.Equal(6, payload.Length);
        Assert.Equal(1798382371u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload));
        Assert.Equal(23, payload[4]);
        Assert.Equal(1, payload[5]);
        Assert.Equal(14, ServerInfinite.RelayFallback.RelayWire.ShuffleRecall);
    }
}
