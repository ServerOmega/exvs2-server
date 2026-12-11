using System.Text.Json;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-08 private rooms] GET /players: private custom rooms listed redacted (room id handle, name if set, counts, mode,
// class range, open) for callers that ask (?privateRooms=1), and the same redacted room on the row of a player in one.
// Never the code, member ids or names, or IPs. Without the flag the reply keeps the older shape. Fake data.
public class PrivateRoomsListTests
{
    private static PlayerListReply List(PlayerPresenceStore store, Matchmaker mm, double now) =>
        store.Build(mm.GetStatusCounts(now), mm.GetLiveCabinets(now), now, 600, 200, "t", 5, DateTime.UtcNow);

    private static nue.protocol.mms.Request.EntryMatching Entry(uint world, uint am, long room)
    {
        var c = new nue.protocol.mms.Client { NodeId = am + 5000, PcbSerial = $"P{am}", LocId = $"SHOP{am}", PrefCode = 13, GlobalIpaddress = "203.0.113.9" };
        c.Properties.Add(new nue.protocol.mms.Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new nue.protocol.mms.Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new nue.protocol.mms.Player { BanapassportAmId = am },
            World = new nue.protocol.mms.World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new nue.protocol.mms.Player.Parameter { AttributeId = 2, parameter = room });
        return e;
    }

    [Fact]
    public void PrivateTodayListsOnlyPrivateRoomsWithoutCodesOrMembers()
    {
        var rooms = new CustomRoomStore();
        var pub = rooms.Create(1000001, "Alice", new CustomRoomOptions { Name = "Open Lobby", TagType = 4, MemberLimit = 8 }).Room!;
        var priv = rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Secret Club", TagType = 2, MatchingType = 2, MemberLimit = 4 }).Room!;
        rooms.Join(priv.Code, 1000003, "Carol");
        var list = rooms.PrivateToday();
        var r = Assert.Single(list);
        Assert.Equal(priv.RoomId, r.RoomId);
        Assert.Equal(2, r.MemberCount);
        Assert.Empty(r.Members);
        Assert.Empty(r.MemberNames);
        var row = PlayerRoomRow.Locked(r, DateTime.UtcNow);
        var json = JsonSerializer.Serialize(row);
        Assert.Equal("private", row.Kind);
        Assert.Equal(priv.RoomId, row.Id);
        Assert.Equal("Secret Club", row.Name);
        Assert.Equal("team", row.Mode);
        Assert.Equal(4, row.Limit);
        Assert.DoesNotContain(priv.Code, json);
        Assert.DoesNotContain("Bob", json);
        Assert.DoesNotContain("Carol", json);
        Assert.DoesNotContain("203.0.113", json);
        Assert.NotEqual(pub.RoomId, row.Id);
    }

    [Fact]
    public void PlayerInAPrivateRoomGetsTheRedactedHandleBesideTheOldKindOnlyRoom()
    {
        var rooms = new CustomRoomStore();
        var priv = rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Secret Club", TagType = 2, MemberLimit = 4 }).Room!;
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };
        var store = new PlayerPresenceStore { RoomLookup = rooms.FindAnyById };
        mm.Entry(Entry(6, 1000002, priv.RoomId), 1);
        var row = Assert.Single(List(store, mm, 2).Players);
        // older Clients read "room": still the kind only
        Assert.Equal("private", row.Room!.Kind);
        Assert.Null(row.Room.Id);
        // newer Clients read "privateRoom": the handle
        Assert.NotNull(row.PrivateRoom);
        Assert.Equal(priv.RoomId, row.PrivateRoom!.Id);
        Assert.Equal("Secret Club", row.PrivateRoom.Name);
        var json = JsonSerializer.Serialize(row);
        Assert.Contains("\"privateRoom\"", json);
        Assert.DoesNotContain(priv.Code, json);
    }

    [Fact]
    public void PlayerInAPublicRoomHasNoPrivateHandle()
    {
        var rooms = new CustomRoomStore();
        var pub = rooms.Create(1000001, "Alice", new CustomRoomOptions { Name = "Open Lobby", TagType = 4, MemberLimit = 8 }).Room!;
        var mm = new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6 };
        var store = new PlayerPresenceStore { RoomLookup = rooms.FindAnyById };
        mm.Entry(Entry(24, 1000001, pub.RoomId), 1);
        var row = Assert.Single(List(store, mm, 2).Players);
        Assert.Equal("public", row.Room!.Kind);
        Assert.Null(row.PrivateRoom);
    }

    [Fact]
    public void PrivateRoomListIsOnlyAddedWhenAsked()
    {
        var rooms = new CustomRoomStore();
        rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Secret Club", TagType = 2, MemberLimit = 4 });
        var store = new PlayerPresenceStore
        {
            RoomLookup = rooms.FindAnyById,
            PrivateRooms = () => rooms.PrivateToday().Select(r => PlayerRoomRow.Locked(r, DateTime.UtcNow)).ToList(),
        };
        var reply = store.Build(new Matchmaker.StatusCounts(0, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "t", 5, DateTime.UtcNow);
        // the cached reply (what a caller without the flag gets) has no private room list
        Assert.Null(reply.PrivateRooms);
        Assert.DoesNotContain("privateRooms", JsonSerializer.Serialize(reply));
        var asked = reply with { PrivateRooms = store.PrivateRoomList() };
        var json = JsonSerializer.Serialize(asked);
        Assert.Contains("\"privateRooms\"", json);
        Assert.Contains("Secret Club", json);
        Assert.Single(asked.PrivateRooms!);
    }

    [Fact]
    public void JoinByIdStillRefusesPrivateRooms()
    {
        var rooms = new CustomRoomStore();
        var priv = rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Closed", TagType = 2, MemberLimit = 4 }).Room!;
        Assert.Equal(CustomRoomStatus.NotFound, rooms.JoinPublic(priv.RoomId, 1000009, "Dave").Status);
        Assert.True(rooms.Join(priv.Code, 1000009, "Dave").Ok);
    }
}
