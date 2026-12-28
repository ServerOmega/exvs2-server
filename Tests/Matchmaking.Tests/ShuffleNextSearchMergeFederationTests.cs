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
