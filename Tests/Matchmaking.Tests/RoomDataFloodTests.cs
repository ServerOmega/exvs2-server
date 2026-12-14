using System.Text.Json.Nodes;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using nue.protocol.mms;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-13 room data flood] Room data between servers must not bounce: peer data is never re-sent by a
/// non-origin server every second, old values coming back are echoes, and a round sends one message per peer and room.</summary>
public class RoomDataFloodTests
{
    private const uint OneOnOne = 20;
    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };
    private static JsonObject Self(string sk, int delay) => new() { ["sk"] = sk, ["delay"] = delay };

    private static async Task<(FedWorld W, FedServer La, FedServer Fr, uint Room, string SkA, string SkB)> TwoHomes()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var room = w.Room(la, a.Node)!;
        Assert.NotNull(w.Room(fr, b.Node));
        var v = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        return (w, la, fr, room.RoomId, Assert.Single(v.Seats, s => s.You).SerialKey!, Assert.Single(v.Seats, s => !s.You).SerialKey!);
    }

    [Fact]
    public async Task TheEverySecondSend_CarriesOnlyThisServersOwnNumbers_NotWhatAPeerSent()
    {
        var (w, la, fr, room, skA, skB) = await TwoHomes();
        fr.Mm.NoteRoomLive(room, new[] { Self(skB, 3) }, w.Now());
        await w.Pump(3);
        la.Mm.TakeRoomData(w.Now());   // drain
        w.Offset += 2;
        la.Mm.NoteRoomLive(room, new[] { Self(skA, 2) }, w.Now());
        var notes = la.Mm.TakeRoomData(w.Now());
        Assert.NotEmpty(notes);
        Assert.All(notes.SelectMany(n => n.Live), l => Assert.Equal(skA, (string?)l["sk"]));
    }

    [Fact]
    public async Task AnOldValueBouncedBack_IsAnEcho_NotStoredOrPassedOn()
    {
        var (w, la, fr, room, skA, skB) = await TwoHomes();
        var from = fr.Mm.FedSelfId!;
        Assert.True(la.Mm.ApplyPeerRoomData(from, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Self(skB, 3) }, w.Now()));
        Assert.True(la.Mm.ApplyPeerRoomData(from, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Self(skB, 5) }, w.Now()));
        var before = la.Mm.RoomDataEchoes;
        Assert.True(la.Mm.ApplyPeerRoomData(from, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Self(skB, 3) }, w.Now()));
        Assert.Equal(before + 1, la.Mm.RoomDataEchoes);
        // the same value again is just "fresher", never news
        Assert.True(la.Mm.ApplyPeerRoomData(from, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Self(skB, 5) }, w.Now()));
        Assert.Equal(before + 1, la.Mm.RoomDataEchoes);
        // data a host already passed on is never passed on again
        var fwdBefore = la.Mm.RoomDataForwarded;
        Assert.True(la.Mm.ApplyPeerRoomData(from, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { Self(skB, 9) }, w.Now(), forwarded: true));
        Assert.Equal(fwdBefore, la.Mm.RoomDataForwarded);
        Assert.DoesNotContain(la.Mm.TakeRoomData(w.Now()), n => n.Forwarded);
    }

    [Fact]
    public void ARound_SendsOneMessagePerPeerAndRoom_WithTheNewestNumbers()
    {
        var notes = new List<RoomDataNotice>();
        for (var i = 0; i < 50; i++)
            notes.Add(new RoomDataNotice("p1", 7, new[] { "a" }, Array.Empty<JsonObject>(), new[] { Self("0123456789abcdef", i) }));
        notes.Add(new RoomDataNotice("p2", 7, new[] { "a" }, Array.Empty<JsonObject>(), new[] { Self("0123456789abcdef", 1) }));
        var c = FederationNode.CoalesceRoomData(notes);
        Assert.Equal(2, c.Count);
        var p1 = Assert.Single(c, n => n.To == "p1");
        Assert.Equal(49, (int)Assert.Single(p1.Live)["delay"]!);
    }
}
