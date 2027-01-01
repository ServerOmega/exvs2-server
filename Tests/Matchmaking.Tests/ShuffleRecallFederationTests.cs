using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

public class ShuffleRecallFederationTests
{
    private static void EnableMix(Matchmaker mm)
    {
        mm.NoCpuPartner = true;
        mm.ShuffleHoldForMerge = true;
        mm.ShuffleNextSearchMerge = true;
        mm.AllowPartial = true;
        mm.FillAfter = 3;
        mm.MaxFillWait = 3;
    }

    [Fact]
    public async Task Four_human_room_with_two_local_members_is_not_recalled_for_later_solos()
    {
        var w = new FedWorld();
        void EnableRecall(Matchmaker mm)
        {
            mm.NoCpuPartner = true;
            mm.ShuffleHoldForMerge = true;
            mm.ShuffleNextSearchMerge = true;
            mm.ShuffleInSessionRecall = true;
        }
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: EnableRecall);
        var b = w.Add("b", 202, crossAfter: 0, mmTweak: EnableRecall);
        w.Start();
        var members = new[]
        {
            (a, w.Enter(a, 23, waited: 0)),
            (a, w.Enter(a, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
        };
        await w.Pump(8);
        var room = w.Room(a, members[0].Item2.Node);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        foreach (var (home, member) in members)
            Assert.Equal(room.RoomId, w.Room(home, member.Node)!.RoomId);

        w.Enter(a, 23, waited: 0);
        w.Enter(a, 23, waited: 0);
        await w.Pump(4);

        foreach (var (home, member) in members)
        {
            Assert.Null(home.Mm.ShuffleRecallFor(member.Am, w.Now()));
            Assert.Equal(room.RoomId, w.Room(home, member.Node)!.RoomId);
        }
        Assert.DoesNotContain(a.Log.Concat(b.Log), l => l.StartsWith("SHUFFLE recall"));
    }

    [Fact]
    public async Task Four_human_federated_room_in_session_does_not_hold_later_solos_as_a_1v1()
    {
        var w = new FedWorld();
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: EnableMix);
        var b = w.Add("b", 202, crossAfter: 0, mmTweak: EnableMix);
        w.Start();
        var members = new[]
        {
            (a, w.Enter(a, 23, waited: 0)),
            (a, w.Enter(a, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
        };
        await w.Pump(8);
        var room = w.Room(a, members[0].Item2.Node);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        foreach (var (home, member) in members)
            Assert.Equal(room.RoomId, w.Room(home, member.Node)!.RoomId);

        w.Offset += 5;
        var later = new[] { w.Enter(a, 23, waited: 0), w.Enter(a, 23, waited: 0) };
        w.Offset += 5;
        await w.Pump(6);
        var laterRoom = w.Room(a, later[0].Node);
        Assert.NotNull(laterRoom);
        Assert.Equal(2, laterRoom!.Humans);
        Assert.Equal(laterRoom.RoomId, w.Room(a, later[1].Node)!.RoomId);
        Assert.NotEqual(room.RoomId, laterRoom.RoomId);
        foreach (var (home, member) in members)
            Assert.Equal(room.RoomId, w.Room(home, member.Node)!.RoomId);
        Assert.DoesNotContain(a.Log, l => l.Contains("already in session"));
    }

    [Fact]
    public async Task Local_two_human_room_in_session_still_holds_later_solos_on_a_federated_home()
    {
        var w = new FedWorld();
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: EnableMix);
        w.Add("b", 202, crossAfter: 0, mmTweak: EnableMix);
        w.Start();
        await w.Pump(1);
        var left = w.Enter(a, 23, waited: 5);
        var right = w.Enter(a, 23, waited: 5);
        await w.Pump(4);
        var room = w.Room(a, left.Node);
        Assert.NotNull(room);
        Assert.Equal(2, room!.Humans);
        Assert.Equal(room.RoomId, w.Room(a, right.Node)!.RoomId);

        w.Offset += 5;
        var later = new[] { w.Enter(a, 23, waited: 0), w.Enter(a, 23, waited: 0) };
        w.Offset += 5;
        await w.Pump(6);
        Assert.Null(w.Room(a, later[0].Node));
        Assert.Null(w.Room(a, later[1].Node));
        Assert.Equal(room.RoomId, w.Room(a, left.Node)!.RoomId);
        Assert.Contains(a.Log, l => l.StartsWith("SHUFFLE next-search") && l.Contains("already in session"));
    }

    [Fact]
    public async Task Unfetched_four_human_federated_room_is_not_dissolved_for_later_solos()
    {
        var w = new FedWorld();
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: EnableMix);
        var b = w.Add("b", 202, crossAfter: 0, mmTweak: EnableMix);
        w.Start();
        var members = new[]
        {
            (a, w.Enter(a, 23, waited: 0)),
            (a, w.Enter(a, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
            (b, w.Enter(b, 23, waited: 0)),
        };
        await w.Pump(8);

        w.Offset += 5;
        w.Enter(a, 23, waited: 0);
        w.Enter(a, 23, waited: 0);
        await w.Pump(6);

        var room = w.Room(a, members[0].Item2.Node);
        Assert.NotNull(room);
        Assert.Equal(4, room!.Humans);
        foreach (var (home, member) in members)
            Assert.Equal(room.RoomId, w.Room(home, member.Node)!.RoomId);
        Assert.DoesNotContain(a.Log.Concat(b.Log), l => l.Contains("unfetched 2-human room dissolved"));
    }

    [Fact]
    public async Task Unfetched_local_two_human_room_is_still_replaced_when_two_more_solos_wait()
    {
        var w = new FedWorld();
        var a = w.Add("a", 101, crossAfter: 0, mmTweak: EnableMix);
        w.Add("b", 202, crossAfter: 0, mmTweak: EnableMix);
        w.Start();
        await w.Pump(1);
        var left = w.Enter(a, 23, waited: 5);
        var right = w.Enter(a, 23, waited: 5);
        await w.Pump(4);

        w.Offset += 5;
        var later = new[] { w.Enter(a, 23, waited: 0), w.Enter(a, 23, waited: 0) };
        await w.Pump(4);

        var rooms = new[]
        {
            w.Room(a, left.Node),
            w.Room(a, right.Node),
            w.Room(a, later[0].Node),
            w.Room(a, later[1].Node),
        };
        Assert.All(rooms, Assert.NotNull);
        Assert.Single(rooms.Select(r => r!.RoomId).Distinct());
        Assert.Equal(4, rooms[0]!.Humans);
        Assert.Contains(a.Log, l => l.Contains("unfetched 2-human room dissolved"));
    }
}
