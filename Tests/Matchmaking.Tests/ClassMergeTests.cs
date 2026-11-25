using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// ClassMergeWhenThin: Class Match (13 solo / 14 team) keeps each class apart until the queue is thin; then the
// adjacent class (and, over time, further classes up to ClassMergeMaxDistance) may meet. Same-class rooms first,
// solo and team never mix, unknown class never merges, CrossWorldTeamRooms stays false.
public class ClassMergeTests
{
    private uint _node = 52000;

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

    private Request.EntryMatching Entry(long cls, uint world = 13, bool team = false, long level = 0)
    {
        var me = _node += 2;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        if (team)
        {
            var mate = _node += 2;
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(mate), Player = new Player { BanapassportAmId = mate } });
        }
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = cls });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = level });
        return e;
    }

    private static Matchmaker New(bool merge = true, List<string>? log = null, int maxDist = 1, double after = 20, double widen = 30) =>
        new(fillAfter: 3, allowPartial: false, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 0, NoCpuPartner = true, ShuffleHoldForMerge = true,
            ClassMergeWhenThin = merge, ClassMergeAfterSeconds = after, ClassMergeWidenSeconds = widen,
            ClassMergeMaxDistance = maxDist, Log = log == null ? null : log.Add,
        };

    private static Matchmaker.Room? RoomAt(Matchmaker mm, Request.EntryMatching e, double t) => mm.Check(e.Myclient.NodeId, t).Room;

    private static void Poll(Matchmaker mm, double t, params Request.EntryMatching[] es)
    {
        foreach (var e in es) mm.Check(e.Myclient.NodeId, t);
    }

    [Fact]
    public void Defaults_are_off_and_conservative()
    {
        var mm = new Matchmaker(3, true, 15, 1);
        Assert.False(mm.ClassMergeWhenThin);
        var cfg = new ServerInfinite.Models.Config.OnlineMatchingConfigurations();
        Assert.False(cfg.ClassMergeWhenThin);
        Assert.Equal(20, cfg.ClassMergeAfterSeconds);
        Assert.Equal(30, cfg.ClassMergeWidenSeconds);
        Assert.Equal(1, cfg.ClassMergeMaxDistance);
        Assert.False(cfg.CrossWorldTeamRooms);
    }

    [Fact]
    public void Distance_widens_over_time_up_to_the_max()
    {
        var mm = New(maxDist: 3, after: 20, widen: 30);
        Assert.Equal(0, mm.ClassMergeDistance(0));
        Assert.Equal(0, mm.ClassMergeDistance(19.9));
        Assert.Equal(1, mm.ClassMergeDistance(20));
        Assert.Equal(1, mm.ClassMergeDistance(49));
        Assert.Equal(2, mm.ClassMergeDistance(50));
        Assert.Equal(3, mm.ClassMergeDistance(80));
        Assert.Equal(3, mm.ClassMergeDistance(500));
        Assert.Equal(0, New(merge: false).ClassMergeDistance(500));
        Assert.Equal(0, New(maxDist: 0).ClassMergeDistance(500));
        Assert.Equal(3, New(maxDist: 3, widen: 0).ClassMergeDistance(20));
    }

    [Fact]
    public void Off_never_mixes_classes()
    {
        var mm = New(merge: false);
        var es = new[] { Entry(3), Entry(3), Entry(2), Entry(2) };
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var t in new[] { 1.0, 25, 60, 120 }) Assert.Null(RoomAt(mm, es[0], t));
        Assert.Equal(0, mm.ClassMergeRooms);
    }

    [Fact]
    public void Adjacent_classes_merge_only_after_the_wait()
    {
        var log = new List<string>();
        var mm = New(log: log);
        var es = new[] { Entry(3), Entry(3), Entry(2), Entry(2) };
        foreach (var e in es) mm.Entry(e, 0);
        Poll(mm, 10, es);
        Assert.Null(RoomAt(mm, es[0], 19));
        var room = RoomAt(mm, es[0], 21);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Same(room, RoomAt(mm, es[3], 21));
        Assert.Equal(1, mm.ClassMergeRooms);
        Assert.Contains(log, l => l.StartsWith("CLASS merge: class-solo"));
    }

    [Fact]
    public void Two_classes_apart_wait_for_the_widening_and_never_past_the_max()
    {
        var mm = New(maxDist: 1);
        var es = new[] { Entry(4), Entry(4), Entry(2), Entry(2) };
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var t in new[] { 21.0, 60, 140 }) Assert.Null(RoomAt(mm, es[0], t));

        var mm2 = New(maxDist: 2, after: 20, widen: 30);
        var fs = new[] { Entry(4), Entry(4), Entry(2), Entry(2) };
        foreach (var e in fs) mm2.Entry(e, 0);
        Poll(mm2, 25, fs);
        Assert.Null(RoomAt(mm2, fs[0], 45));
        Assert.NotNull(RoomAt(mm2, fs[0], 51));
    }

    [Fact]
    public void Same_class_room_is_preferred_over_a_merge()
    {
        var mm = New();
        // Valiants and an Ace waited past the merge time; when a 4-Ace room becomes possible it wins over a merge
        var v1 = Entry(2); var v2 = Entry(2);
        mm.Entry(v1, 0); mm.Entry(v2, 0);
        var a1 = Entry(3); mm.Entry(a1, 0);
        Poll(mm, 10, v1, v2, a1);
        var a2 = Entry(3); var a3 = Entry(3); var a4 = Entry(3);
        mm.Entry(a2, 15); mm.Entry(a3, 15);                // 3 Aces + 2 Valiants, merge not allowed yet
        mm.Entry(a4, 30);                                  // now both a merge and a 4-Ace room are possible
        var room = RoomAt(mm, a1, 30);
        Assert.NotNull(room);
        var nodes = room!.Clients.Select(c => c.Client.NodeId).ToHashSet();
        Assert.Contains(a2.Myclient.NodeId, nodes);
        Assert.Contains(a3.Myclient.NodeId, nodes);
        Assert.Contains(a4.Myclient.NodeId, nodes);
        Assert.DoesNotContain(v1.Myclient.NodeId, nodes);
        Assert.Equal(0, mm.ClassMergeRooms);
    }

    [Fact]
    public void Solo_and_team_never_mix_even_when_merging()
    {
        var mm = New(maxDist: 3, widen: 0);
        var s1 = Entry(3, world: 13); var s2 = Entry(2, world: 13);
        var t1 = Entry(3, world: 14, team: true);
        mm.Entry(s1, 0); mm.Entry(s2, 0); mm.Entry(t1, 0);
        foreach (var t in new[] { 25.0, 60, 140 })
        {
            var r = RoomAt(mm, t1, t);
            if (r != null) Assert.DoesNotContain(r.Clients, c => c.Client.NodeId == s1.Myclient.NodeId || c.Client.NodeId == s2.Myclient.NodeId);
        }
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void Teams_of_adjacent_classes_merge_in_class_team()
    {
        var mm = New();
        var t1 = Entry(3, world: 14, team: true); var t2 = Entry(4, world: 14, team: true);
        mm.Entry(t1, 0); mm.Entry(t2, 0);
        Assert.Null(RoomAt(mm, t1, 5));
        Poll(mm, 15, t1, t2);
        var room = RoomAt(mm, t1, 21);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        Assert.Equal(2, room.Clients.Count(c => c.GroupId == 0));
    }

    [Fact]
    public void Unknown_class_never_merges()
    {
        var mm = New(maxDist: 3, widen: 0);
        var es = new[] { Entry(0), Entry(0), Entry(1), Entry(1) };
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var t in new[] { 25.0, 60, 140 }) Assert.Null(RoomAt(mm, es[0], t));
    }

    [Fact]
    public void Level_band_still_applies_to_merged_rooms()
    {
        var mm = New();
        var es = new[] { Entry(3, level: 1), Entry(3, level: 1), Entry(2, level: 5), Entry(2, level: 5) };
        foreach (var e in es) mm.Entry(e, 0);
        Poll(mm, 15, es);
        Assert.Null(RoomAt(mm, es[0], 25));   // classes may merge but the level band (1 at 15 s) keeps them apart
        Poll(mm, 45, es);
        Assert.NotNull(RoomAt(mm, es[0], 61)); // band opens at 60 s
    }

    [Fact]
    public void Non_class_worlds_are_untouched()
    {
        var mm = New(maxDist: 3, widen: 0);
        // Mix Match (23) soft key and instore (15) hard key: attr2 still keys exactly as before
        var es = new[] { Entry(3, world: 15), Entry(3, world: 15), Entry(2, world: 15), Entry(2, world: 15) };
        foreach (var e in es) mm.Entry(e, 0);
        foreach (var t in new[] { 25.0, 60 }) Assert.Null(RoomAt(mm, es[0], t));
    }
}
