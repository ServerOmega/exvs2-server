using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-10 cross-server rooms] A cab that is the no-show seat room after room is held like a repeat failure
/// (Taipei, Dec 10: one cab was the no-show of 12 rooms in 26 minutes and was matched again each time it polled).</summary>
public class NoShowStrikeTests
{
    private const uint Mix = 23;

    private static Client Cl(uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"P{node}", LocId = $"L{node}", PrefCode = 13, GlobalIpaddress = $"203.0.113.{node % 250}", GlobalPort = 50000,
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        return c;
    }

    private static Request.EntryMatching Entry(uint node, uint apply)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(node), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static Matchmaker New(List<string> log, double bench) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, NoCpuPartner = true, RoomEndLog = true, Log = log.Add, NoShowSeatSeconds = 8,
        BenchSeconds = bench, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60,
    };

    /// <summary>The three players search, the no-show cab searches and then never fetches the room; the room is dropped at +9 s.</summary>
    private static (Matchmaker.Room? Room, bool Dropped) Round(Matchmaker mm, List<string> log, uint[] present, uint ghost, uint apply, double t)
    {
        foreach (var n in present) Assert.Equal(ErrorCode.Success, mm.Entry(Entry(n, apply), t));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(ghost, apply), t));
        Matchmaker.Room? room = null;
        foreach (var n in present) room = mm.Check(n, t + 1).Room ?? room;
        if (room == null) return (null, false);
        var before = log.Count(l => l.StartsWith("NO-SHOW room="));
        mm.Check(present[0], t + 9);
        return (room, log.Count(l => l.StartsWith("NO-SHOW room=")) > before);
    }

    [Fact]
    public void Cab_that_never_shows_up_three_rooms_in_a_row_is_held_and_the_others_match_without_it()
    {
        var log = new List<string>();
        var mm = New(log, bench: 15);
        var present = new uint[] { 7001, 7002, 7003 };
        const uint ghost = 7004;
        for (uint i = 1; i <= 3; i++)
        {
            var (room, dropped) = Round(mm, log, present, ghost, i, i * 20);
            Assert.NotNull(room);
            Assert.True(dropped, string.Join("\n", log.TakeLast(10)));
        }
        var add = Assert.Single(log, l => l.StartsWith("BENCH add"));
        Assert.Contains($"node={ghost} ", add);
        Assert.Contains("never showed up", add);
        // held: the three keep waiting for a 4th human (no CPU fill, no room with the held cab)
        var (held, _) = Round(mm, log, present, ghost, 4, 80);
        Assert.Null(held);
        // a 4th player arrives: the three play with them, not with the held cab
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(7005, 1), 82));
        var r = mm.Check(7001, 83).Room;
        Assert.NotNull(r);
        Assert.DoesNotContain(r!.Clients, c => c.Client.NodeId == ghost);
        Assert.Equal(4, r.Clients.Count(c => Matchmaker.Unit.IsHuman(c.Client)));
    }

    [Fact]
    public void Bench_off_keeps_the_old_behavior()
    {
        var log = new List<string>();
        var mm = New(log, bench: 0);
        var present = new uint[] { 7001, 7002, 7003 };
        for (uint i = 1; i <= 4; i++)
            Assert.True(Round(mm, log, present, 7004, i, i * 20).Dropped);
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH"));
    }

    [Fact]
    public void A_room_played_in_between_ends_the_run()
    {
        var log = new List<string>();
        var mm = New(log, bench: 15);
        var present = new uint[] { 7001, 7002, 7003 };
        const uint ghost = 7004;
        Assert.True(Round(mm, log, present, ghost, 1, 20).Dropped);
        Assert.True(Round(mm, log, present, ghost, 2, 40).Dropped);
        // this time it shows up and the room plays through (~3 min)
        foreach (var n in present) mm.Entry(Entry(n, 3), 60);
        mm.Entry(Entry(ghost, 3), 60);
        foreach (var n in present.Append(ghost)) Assert.NotNull(mm.Check(n, 61).Room);
        foreach (var n in present.Append(ghost)) mm.Entry(Entry(n, 4), 260);
        foreach (var n in present) mm.Cancel(n, 261);
        mm.Cancel(ghost, 261);
        Assert.True(Round(mm, log, present, ghost, 5, 300).Dropped);
        Assert.DoesNotContain(log, l => l.StartsWith("BENCH add"));
    }
}
