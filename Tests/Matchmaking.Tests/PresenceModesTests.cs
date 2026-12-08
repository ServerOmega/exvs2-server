using System.Text.Json;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

// [2026-12-08 presence] GET /players: a cab waiting in practice between two searches stays "searching"; idle rows say what the
// cab is doing; custom rooms are listed (public rooms with name and id, private rooms by kind only, never a code). Fake data.
public class PresenceModesTests
{
    private uint _node = 900;

    private Request.EntryMatching Entry(uint world, uint am, long attr2 = 0)
    {
        var me = ++_node;
        var c = new Client
        {
            NodeId = me, PcbSerial = $"P{me}", LocId = $"SHOP{me}", PrefCode = 13, GlobalIpaddress = "203.0.113.9",
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = 1, Myclient = c, MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = am },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = world }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = attr2 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 0 });
        return e;
    }

    private static Matchmaker New(double hold = 60) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1) { StaleAfter = 1e6, SearchHoldSeconds = hold };

    private static PlayerListReply List(Matchmaker mm, PlayerPresenceStore store, double now) =>
        store.Build(mm.GetStatusCounts(now), mm.GetLiveCabinets(now), now, 600, 200, "t", 5, DateTime.UtcNow);

    [Fact]
    public void CabBetweenTwoSearchesStaysSearchingInItsMode()
    {
        var mm = New();
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice" }, 0);
        var e = Entry(23, 1000001);
        mm.Entry(e, 1);
        Assert.Equal("searching", List(mm, store, 2).Players.Single().State);
        mm.Cancel(e.Myclient.NodeId, 10);   // practice round over: the game cancels, searches again later
        var row = List(mm, store, 20).Players.Single();
        Assert.Equal("searching", row.State);
        Assert.Equal("mix-match", row.Mode);
        Assert.True(row.Waiting);
        // the /status counts are unchanged by the hold
        Assert.Equal(0, mm.GetStatusCounts(20).Searching);
    }

    [Fact]
    public void HoldEndsAfterItsTime()
    {
        var mm = New(hold: 60);
        var store = new PlayerPresenceStore();
        var e = Entry(23, 1000001);
        mm.Entry(e, 1);
        mm.Cancel(e.Myclient.NodeId, 10);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice" }, 70);
        var row = List(mm, store, 75).Players.Single();
        Assert.Equal("idle", row.State);
        Assert.Null(row.Waiting);
    }

    [Fact]
    public void HoldEndsWhenTheClientSaysMainMenuAfterTheSearch()
    {
        var mm = New();
        var store = new PlayerPresenceStore();
        var e = Entry(23, 1000001);
        mm.Entry(e, 1);
        mm.Cancel(e.Myclient.NodeId, 10);
        // a menu report from before the last search keeps the hold
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice", Activity = "menu", ActivityAgeSeconds = 15 }, 15);
        Assert.Equal("searching", List(mm, store, 16).Players.Single().State);
        // back at the mode select after it (new credit)
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice", Activity = "menu", ActivityAgeSeconds = 1 }, 20);
        var row = List(mm, store, 21).Players.Single();
        Assert.Equal("idle", row.State);
        Assert.Equal("menu", row.Activity);
    }

    [Fact]
    public void HoldEndsWhenTheCardIsOut()
    {
        var mm = New();
        var store = new PlayerPresenceStore();
        mm.CardIn = (p, n) => store.CardIn(p, n);
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice" }, 0);
        var e = Entry(23, 1000001);
        mm.Entry(e, 1);
        mm.Cancel(e.Myclient.NodeId, 10);
        store.Leave(1000001, 12);
        Assert.Empty(List(mm, store, 13).Players);
    }

    [Fact]
    public void HoldOffKeepsTheOldIdleRow()
    {
        var mm = New(hold: 0);
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice" }, 0);
        var e = Entry(23, 1000001);
        mm.Entry(e, 1);
        mm.Cancel(e.Myclient.NodeId, 10);
        Assert.Equal("idle", List(mm, store, 11).Players.Single().State);
    }

    [Fact]
    public void ActivityWordsAreCleanedAndOnlyOnIdleRows()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "A", Activity = "MENU" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "B", Activity = "hacking" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000003, Name = "C", Activity = "offline" }, 1);
        var list = store.Build(new Matchmaker.StatusCounts(3, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal("menu", list.Players.Single(p => p.Name == "A").Activity);
        Assert.Null(list.Players.Single(p => p.Name == "B").Activity);
        Assert.Equal("offline", list.Players.Single(p => p.Name == "C").Activity);
        // an older Client (no activity) reads as before
        var json = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("\"activity\":null", json);
    }

    [Fact]
    public void CustomRoomRows_PublicHasNameAndId_PrivateHasKindOnly_NoCodes()
    {
        var rooms = new CustomRoomStore();
        var pub = rooms.Create(1000001, "Alice", new CustomRoomOptions { Name = "Open Lobby", TagType = 4, MatchingType = 3, MemberLimit = 8 }).Room!;
        var priv = rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Secret Club", TagType = 2, MatchingType = 1, MemberLimit = 8 }).Room!;
        var mm = New();
        var store = new PlayerPresenceStore
        {
            RoomLookup = rooms.FindAnyById,
            PublicRooms = () => rooms.PublicToday().Select(r => PlayerRoomRow.Of(r, DateTime.UtcNow)).ToList(),
        };
        mm.Entry(Entry(24, 1000001, pub.RoomId), 1);
        mm.Entry(Entry(6, 1000002, priv.RoomId), 1);
        var list = List(mm, store, 2);
        var a = list.Players.Single(p => p.Room?.Kind == "public");
        Assert.Equal(pub.RoomId, a.Room!.Id);
        Assert.Equal("Open Lobby", a.Room.Name);
        var b = list.Players.Single(p => p.Room?.Kind == "private");
        Assert.Null(b.Room!.Id);
        Assert.Null(b.Room.Name);
        Assert.Single(list.PublicRooms!);
        Assert.Equal(2, list.InCustom);   // [2026-12-08] counts for the Client's "In custom rooms" box
        Assert.Equal(0, list.AtMenu);
        var json = JsonSerializer.Serialize(list);
        Assert.DoesNotContain(pub.Code, json);
        Assert.DoesNotContain(priv.Code, json);
        // [2026-12-08 private rooms] the private room's name is now sent only in the separate redacted "privateRoom" field
        Assert.DoesNotContain("Secret Club", JsonSerializer.Serialize(b.Room));
        Assert.Equal("Secret Club", b.PrivateRoom?.Name);
    }

    [Fact]
    public void JoinPublicByIdWorksOnlyForPublicRooms()
    {
        var rooms = new CustomRoomStore();
        var pub = rooms.Create(1000001, "Alice", new CustomRoomOptions { Name = "Open", TagType = 4, MatchingType = 1, MemberLimit = 8 }).Room!;
        var priv = rooms.Create(1000002, "Bob", new CustomRoomOptions { Name = "Closed", TagType = 2, MatchingType = 1, MemberLimit = 8 }).Room!;
        Assert.True(rooms.JoinPublic(pub.RoomId, 1000003, "Carol").Ok);
        Assert.Contains(1000003u, rooms.GetById(pub.RoomId)!.Members);
        Assert.Equal(CustomRoomStatus.NotFound, rooms.JoinPublic(priv.RoomId, 1000003, "Carol").Status);
        Assert.DoesNotContain(1000003u, rooms.GetById(priv.RoomId)!.Members);
    }

    [Fact]
    public void OldReplyShapeStillReads()
    {
        // a Client from before this build reads the same fields; the new ones are optional and left out when empty
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice" }, 1);
        var json = JsonSerializer.Serialize(store.Build(new Matchmaker.StatusCounts(1, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "t", 5, DateTime.UtcNow));
        Assert.DoesNotContain("publicRooms", json);
        Assert.DoesNotContain("\"room\"", json);
        Assert.DoesNotContain("waiting", json);
        Assert.Contains("\"atMenu\":0", json);   // new counts are always sent; older Clients ignore them
    }

    [Fact]
    public void MainMenuCountComesFromTheClientsActivity()
    {
        var store = new PlayerPresenceStore();
        store.Upsert(new PresenceReport { PilotId = 1000001, Name = "Alice", Activity = "menu" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000002, Name = "Bob", Activity = "practice" }, 1);
        store.Upsert(new PresenceReport { PilotId = 1000003, Name = "Carol" }, 1);
        var list = store.Build(new Matchmaker.StatusCounts(3, 0, 0, 0), Array.Empty<LiveCabinet>(), 2, 90, 200, "t", 5, DateTime.UtcNow);
        Assert.Equal(1, list.AtMenu);
        Assert.Equal(0, list.InCustom);
    }
}
