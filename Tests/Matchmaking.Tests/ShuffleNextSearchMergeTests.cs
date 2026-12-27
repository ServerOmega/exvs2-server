using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// ShuffleNextSearchMerge (Mix world 23): two solos may start a 2-human room. After that match,
// the next search merges them with two other searching humans into one 4-human 2v2. A room
// already answered by CheckMatching is never modified. Default off.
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
        double cooldown = 0, List<string>? log = null) =>
        new(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3,
            NoCpuPartner = noCpu, ShuffleHoldForMerge = shuffleHold, ShuffleNextSearchMerge = nextSearch,
            RematchCooldownSeconds = cooldown, Log = log == null ? null : log.Add,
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

    [Fact]
    public void Config_default_is_off_and_live_holds_stay_on()
    {
        Assert.False(new Matchmaker(3, true, 15, 1).ShuffleNextSearchMerge);
        var cfg = new ServerInfinite.Models.Config.OnlineMatchingConfigurations();
        Assert.False(cfg.ShuffleNextSearchMerge);
        Assert.True(cfg.NoCpuPartner);
        Assert.True(cfg.ShuffleHoldForMerge);
        Assert.False(cfg.CrossWorldTeamRooms);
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
        var second = RoomAt(mm, c, 12);
        Assert.NotNull(second);
        AssertTwoHumans(second!);
        Assert.NotEqual(first.RoomId, second!.RoomId);
        Assert.Equal(2, first.Humans);
        Assert.Equal(2, first.Clients.Count);
        Assert.Equal(firstIds, first.Clients.Select(x => x.Client.NodeId).OrderBy(n => n).ToArray());
        Assert.Same(first, mm.Check(a.Myclient.NodeId, 12).Room);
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
}
