using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// ShuffleHoldForMerge (Mix world 23 / free-mixed 25): waiting 1v1 groups stay queued and merge into one
// 4-human 2v2. A 2-human room that has already been answered cannot be merged (the game starts 1+CPU vs
// 1+CPU, which hangs on results: hang-0034 / 0057 / 0114). Fes 1on1 is unchanged. CrossWorldTeamRooms stays false.
public class ShuffleMergeTests
{
    private uint _node = 41000;

    private static Client Cl(uint node, bool human = true)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"S{node}" : Matchmaker.NpcSerial, LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    private Request.EntryMatching Entry(uint world = 23)
    {
        var me = _node += 2;
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = Cl(me), MatchingTimeout = 150,
            Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        return e;
    }

    private static Matchmaker New(bool shuffleHold = true, bool noCpu = false, List<string>? log = null,
        double fillAfter = 3, double maxFill = 3) =>
        new(fillAfter: fillAfter, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = maxFill, InStoreFillAfter = fillAfter, InStoreMaxFillWait = maxFill,
            NoCpuPartner = noCpu, ShuffleHoldForMerge = shuffleHold, Log = log == null ? null : log.Add,
        };

    private static Matchmaker.Room? RoomAt(Matchmaker mm, Request.EntryMatching e, double t) =>
        mm.Check(e.Myclient.NodeId, t).Room;

    private static void AssertFourHumans(Matchmaker.Room r)
    {
        Assert.Equal(4, r.Clients.Count);
        Assert.Equal(4, r.Humans);
        Assert.All(r.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(2, r.Clients.Count(c => c.GroupId == 0));
        Assert.Equal(2, r.Clients.Count(c => c.GroupId == 1));
    }

    [Fact]
    public void Config_default_is_on_matchmaker_default_is_off_cross_world_stays_false()
    {
        Assert.False(new Matchmaker(3, true, 15, 1).ShuffleHoldForMerge);
        Assert.True(new ServerInfinite.Models.Config.OnlineMatchingConfigurations().ShuffleHoldForMerge);
        Assert.False(new ServerInfinite.Models.Config.OnlineMatchingConfigurations().CrossWorldTeamRooms);
        Assert.True(Matchmaker.IsShuffleWorld(23));
        Assert.True(Matchmaker.IsShuffleWorld(25));
        Assert.False(Matchmaker.IsShuffleWorld(13));
        Assert.False(Matchmaker.IsShuffleWorld(20));
    }

    [Theory]
    [InlineData(23u)]
    [InlineData(25u)]
    public void Two_shuffle_solos_wait_past_the_fill_timer(uint world)
    {
        var log = new List<string>();
        var mm = New(log: log);
        var a = Entry(world); var b = Entry(world);
        mm.Entry(a, 0); mm.Entry(b, 1);
        foreach (var t in new[] { 3.0, 10, 30, 90, 149 })
        {
            Assert.Null(RoomAt(mm, a, t));
            Assert.Null(RoomAt(mm, b, t));
        }
        Assert.Contains(log, l => l.StartsWith("SHUFFLE hold") && l.Contains("compatible-humans=2/4"));
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(a.Myclient.NodeId, 151).Code);
    }

    [Theory]
    [InlineData(23u)]
    [InlineData(25u)]
    public void Two_then_two_more_shuffle_solos_merge_into_one_2v2(uint world)
    {
        var mm = New();
        var a = Entry(world); var b = Entry(world);
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(RoomAt(mm, a, 20));
        var c = Entry(world); var d = Entry(world);
        mm.Entry(c, 21); mm.Entry(d, 22);
        var room = RoomAt(mm, a, 23);
        Assert.NotNull(room);
        AssertFourHumans(room!);
        Assert.Same(room, RoomAt(mm, c, 23));
        Assert.False(mm.CrossWorldTeamRooms);
    }

    [Fact]
    public void Four_shuffle_solos_match_at_once()
    {
        var mm = New();
        var es = new[] { Entry(), Entry(), Entry(), Entry() };
        foreach (var e in es) mm.Entry(e, 0);
        AssertFourHumans(RoomAt(mm, es[0], 0)!);
    }

    [Fact]
    public void Hold_does_not_apply_to_class_solo_when_NoCpuPartner_is_off()
    {
        // ShuffleHoldForMerge is Mix / free-mixed only. Class solo still uses NoCpuPartner.
        var mm = New(shuffleHold: true, noCpu: false, fillAfter: 3, maxFill: 3);
        var a = Entry(13); var b = Entry(13);
        mm.Entry(a, 0); mm.Entry(b, 1);
        var room = RoomAt(mm, a, 5);
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
    }

    [Fact]
    public void Fes_1on1_still_matches_two_solos_at_once()
    {
        var mm = New();
        mm.OneOnOneWorlds = new HashSet<uint> { 20 };
        var a = Entry(20); var b = Entry(20);
        mm.Entry(a, 0); mm.Entry(b, 0);
        var room = RoomAt(mm, a, 0);
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
        Assert.Equal(2, room.Clients.Count);
        Assert.DoesNotContain(room.Clients, c => !Matchmaker.Unit.IsHuman(c.Client));
    }

    [Fact]
    public void Off_and_NoCpuPartner_off_still_forms_the_old_short_1v1()
    {
        var mm = New(shuffleHold: false, noCpu: false, fillAfter: 3, maxFill: 3);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var room = RoomAt(mm, a, 5);
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
        Assert.Equal(2, room.Clients.Count);
    }

    [Fact]
    public void A_committed_1v1_is_never_merged_with_a_later_1v1()
    {
        // Documents the live bug: once CheckMatching has answered a 2-human room the game starts the
        // match (CPU partners, then a results hang). Later solos cannot join that room; they get their own 1v1.
        var mm = New(shuffleHold: false, noCpu: false, fillAfter: 3, maxFill: 3);
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        var first = RoomAt(mm, a, 5);
        Assert.NotNull(first);
        Assert.Equal(2, first!.Humans);
        var c = Entry(); var d = Entry();
        mm.Entry(c, 6); mm.Entry(d, 7);
        var second = RoomAt(mm, c, 12);
        Assert.NotNull(second);
        Assert.Equal(2, second!.Humans);
        Assert.NotEqual(first.RoomId, second.RoomId);
        Assert.Equal(2, first.Humans);   // first room is unchanged
    }

    [Fact]
    public void SoloPairVsCpu_does_not_override_the_shuffle_hold()
    {
        var log = new List<string>();
        var mm = New(log: log, noCpu: true);
        mm.SoloPairVsCpuSeconds = 12;
        var a = Entry(); var b = Entry();
        mm.Entry(a, 0); mm.Entry(b, 1);
        Assert.Null(RoomAt(mm, a, 20));
        Assert.DoesNotContain(log, l => l.Contains("CPU stand-in") || l.Contains("teammates vs 2 CPU"));
    }
}
