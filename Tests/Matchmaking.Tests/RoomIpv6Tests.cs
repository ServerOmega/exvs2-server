using System.Text.Json;
using System.Text.Json.Nodes;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-13 room ipv6 tag] Each player's Client says whether its PC has usable IPv6 (a yes / no flag for its own cabs);
/// the room view carries it on that seat for every Client of the room, so Current room can tag players without IPv6.
/// Absent = not reported (older Client or hook), which shows nothing.</summary>
public class RoomIpv6Tests
{
    private const uint OneOnOne = 20;
    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private static JsonObject V6(string sk, bool has) => new() { ["sk"] = sk, ["kind"] = "v6", ["ipv6"] = has };

    [Fact]
    public void Whitelist_keeps_a_yes_or_no_and_nothing_else()
    {
        var yes = Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "v6", ["ipv6"] = true, ["ip"] = "2001:db8::1", ["addr"] = "198.51.100.7", ["delay"] = 3 })!;
        Assert.True((bool)yes["ipv6"]!);
        Assert.Equal(new[] { "ipv6", "kind", "sk" }, yes.Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.False((bool)Matchmaker.CleanSharedLive(V6("0123456789abcdef", false))!["ipv6"]!);
        // unknown is never sent; anything that is not a boolean, or has no seat key, is dropped
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "v6" }));
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "v6", ["ipv6"] = "2001:db8::1" }));
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "0123456789abcdef", ["kind"] = "v6", ["ipv6"] = 1 }));
        Assert.Null(Matchmaker.CleanSharedLive(new JsonObject { ["sk"] = "zz", ["kind"] = "v6", ["ipv6"] = true }));
    }

    [Fact]
    public void Every_seat_of_the_room_carries_the_flag_and_an_unreported_seat_carries_none()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        var v0 = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.All(v0.Seats, s => Assert.Null(s.Ipv6));
        Assert.DoesNotContain("ipv6", JsonSerializer.Serialize(v0));   // an older Client's view is unchanged

        var mine = Assert.Single(v0.Seats, s => s.You);
        var other = Assert.Single(v0.Seats, s => !s.You);
        la.Mm.NoteRoomLive(room.RoomId, new[] { V6(other.SerialKey!, false) }, w.Now());   // only the other player's Client has reported so far
        var v1 = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.Null(Assert.Single(v1.Seats, s => s.You).Ipv6);
        Assert.False(Assert.Single(v1.Seats, s => !s.You).Ipv6);
        Assert.Contains("\"ipv6\":false", JsonSerializer.Serialize(v1));

        la.Mm.NoteRoomLive(room.RoomId, new[] { V6(mine.SerialKey!, true) }, w.Now());
        var b = Assert.Single(v1.Seats, s => !s.You);
        var v2 = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        Assert.True(Assert.Single(v2.Seats, s => s.You).Ipv6);
        Assert.False(Assert.Single(v2.Seats, s => !s.You).Ipv6);

        // the PC got IPv6 meanwhile: the newer word wins
        la.Mm.NoteRoomLive(room.RoomId, new[] { V6(other.SerialKey!, true) }, w.Now());
        Assert.True(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => !s.You).Ipv6);
        Assert.NotNull(b);
    }

    [Fact]
    public void The_flag_is_not_a_live_number_it_outlives_the_live_window_and_expires_with_the_room_data()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        var other = Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => !s.You);
        la.Mm.Ipv6ReportTtl = 100;
        la.Mm.NoteRoomLive(room.RoomId, new[] { V6(other.SerialKey!, false) }, w.Now());
        w.Offset += 60;   // far past the 6 s live window
        Assert.False(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => !s.You).Ipv6);
        w.Offset += 100;
        Assert.Null(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => !s.You).Ipv6);
    }

    [Fact]
    public async Task A_cross_server_room_shows_each_homes_flag_on_both_servers_and_ignores_claims_about_seats_of_another_home()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101);
        var fr = w.Add("fr", 202);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var room = w.Room(la, a.Node)!.RoomId;
        Assert.NotNull(w.Room(fr, b.Node));
        var va = la.Mm.CurrentRoomOf(a.Am, w.Now())!;
        var skA = Assert.Single(va.Seats, s => s.You).SerialKey!;
        var skB = Assert.Single(va.Seats, s => !s.You).SerialKey!;

        // each Client reports its own cab; the claims about the other home's seat are ignored
        la.Mm.NoteRoomLive(room, new[] { V6(skA, true), V6(skB, true) }, w.Now());
        fr.Mm.NoteRoomLive(room, new[] { V6(skB, false), V6(skA, false) }, w.Now());
        await w.Pump(3);
        foreach (var (mm, am) in new[] { (la.Mm, a.Am), (fr.Mm, b.Am) })
        {
            var v = mm.CurrentRoomOf(am, w.Now())!;
            Assert.True(Assert.Single(v.Seats, s => s.SerialKey == skA).Ipv6);
            Assert.False(Assert.Single(v.Seats, s => s.SerialKey == skB).Ipv6);
        }

        // a peer server may not speak for a seat homed here, and a stranger may not send room data at all
        Assert.True(la.Mm.ApplyPeerRoomData(fr.Mm.FedSelfId!, 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { V6(skA, false) }, w.Now()));
        Assert.True(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.SerialKey == skA).Ipv6);
        Assert.False(la.Mm.ApplyPeerRoomData("nobody", 0, room, Array.Empty<string>(), Array.Empty<JsonObject>(), new[] { V6(skB, true) }, w.Now()));
        Assert.False(Assert.Single(la.Mm.CurrentRoomOf(a.Am, w.Now())!.Seats, s => s.SerialKey == skB).Ipv6);
    }
}
