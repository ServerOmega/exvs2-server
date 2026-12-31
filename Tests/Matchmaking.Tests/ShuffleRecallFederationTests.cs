using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

public class ShuffleRecallFederationTests
{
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
}
